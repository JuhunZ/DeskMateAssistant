using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeskMateAssistant.Configuration;

namespace DeskMateAssistant.Services;

public sealed class VoiceBridgeServer : IAsyncDisposable
{
    private readonly AppSettings _settings;
    private readonly LocalModelClient _modelClient;
    private readonly Func<bool> _includeScreen;
    private readonly Func<CancellationToken, Task<byte[]?>> _captureFrame;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cancellation = new();
    private Task? _worker;

    public int Port { get; private set; }
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public VoiceBridgeServer(AppSettings settings, LocalModelClient modelClient, Func<bool> includeScreen, Func<CancellationToken, Task<byte[]?>> captureFrame)
    {
        _settings = settings;
        _modelClient = modelClient;
        _includeScreen = includeScreen;
        _captureFrame = captureFrame;
    }

    public void Start()
    {
        if (_worker is not null) return;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _worker = ListenAsync(_cancellation.Token);
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            using var client = await _listener.AcceptTcpClientAsync(cancellationToken);
            client.NoDelay = true;
            try { await HandleClientAsync(client, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or JsonException) { }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        var stream = client.GetStream();
        using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        headerTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        var requestToken = headerTimeout.Token;
        var requestLine = await ReadHttpLineAsync(stream, requestToken);
        var requestParts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestParts.Length != 3 || requestParts[0] != "POST" || requestParts[1] != "/complete" || requestParts[2] != "HTTP/1.1")
        {
            await WriteHttpResponseAsync(stream, 404, "Not Found", "{\"error\":\"not_found\"}", requestToken);
            return;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var headerBytes = 0;
        while (true)
        {
            var line = await ReadHttpLineAsync(stream, requestToken);
            headerBytes += line.Length;
            if (headerBytes > 16 * 1024)
            {
                await WriteHttpResponseAsync(stream, 431, "Request Header Fields Too Large", "{\"error\":\"headers_too_large\"}", requestToken);
                return;
            }
            if (line.Length == 0) break;
            var separator = line.IndexOf(':');
            if (separator <= 0) throw new InvalidDataException("Invalid HTTP header.");
            headers[line[..separator].Trim()] = line[(separator + 1)..].Trim();
        }

        if (headers.ContainsKey("Transfer-Encoding") ||
            !headers.TryGetValue("Content-Length", out var contentLengthText) ||
            !int.TryParse(contentLengthText, out var contentLength) || contentLength is < 1 or > 64 * 1024)
        {
            await WriteHttpResponseAsync(stream, 400, "Bad Request", "{\"error\":\"invalid_request\"}", requestToken);
            return;
        }

        var body = new byte[contentLength];
        await stream.ReadExactlyAsync(body, requestToken);
        if (!headers.TryGetValue("Authorization", out var authorization) ||
            !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            !TokensMatch(authorization[7..]))
        {
            await WriteHttpResponseAsync(stream, 401, "Unauthorized", "{\"error\":\"unauthorized\"}", requestToken);
            return;
        }

        var request = JsonSerializer.Deserialize<VoiceBridgeRequest>(body);
        if (request is null || string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > 8000)
        {
            await WriteHttpResponseAsync(stream, 400, "Bad Request", "{\"error\":\"invalid_request\"}", requestToken);
            return;
        }

        headerTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
        try
        {
            if (cancellationToken.IsCancellationRequested) return;
            var includeScreen = await System.Windows.Application.Current.Dispatcher.InvokeAsync(_includeScreen);
            if (cancellationToken.IsCancellationRequested) return;
            byte[]? frame = includeScreen
                ? await _captureFrame(cancellationToken)
                : null;
            var screenSkipped = includeScreen && frame is null;
            using var modelCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var disconnectCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var modelTask = _modelClient.CompleteAsync(_settings, request.Text, frame, modelCancellation.Token);
            var disconnectTask = WaitForDisconnectAsync(client.Client, disconnectCancellation.Token);
            try
            {
                var completedTask = await Task.WhenAny(modelTask, disconnectTask);
                if (completedTask == disconnectTask)
                {
                    modelCancellation.Cancel();
                    try { await modelTask; }
                    catch (OperationCanceledException) when (modelCancellation.IsCancellationRequested) { }
                    return;
                }

                var reply = await modelTask;
                if (client.Client.Poll(0, SelectMode.SelectRead) && client.Client.Available == 0) return;
                await WriteHttpResponseAsync(stream, 200, "OK", JsonSerializer.Serialize(new VoiceBridgeResponse(reply, null, screenSkipped)), cancellationToken);
            }
            finally
            {
                disconnectCancellation.Cancel();
                try { await disconnectTask; }
                catch (OperationCanceledException) when (disconnectCancellation.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception)
        {
            try { await WriteHttpResponseAsync(stream, 500, "Internal Server Error", "{\"error\":\"model_request_failed\"}", cancellationToken); }
            catch (IOException) { }
            catch (SocketException) { }
        }
    }

    private static async Task WaitForDisconnectAsync(Socket socket, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
            if (socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0) return;
        }
    }

    private static async Task<string> ReadHttpLineAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        using var line = new MemoryStream();
        var oneByte = new byte[1];
        while (line.Length <= 8192)
        {
            var count = await stream.ReadAsync(oneByte, cancellationToken);
            if (count == 0) throw new EndOfStreamException("Unexpected end of local HTTP request.");
            if (oneByte[0] == '\n')
            {
                var bytes = line.ToArray();
                var length = bytes.Length > 0 && bytes[^1] == '\r' ? bytes.Length - 1 : bytes.Length;
                return Encoding.ASCII.GetString(bytes, 0, length);
            }
            line.WriteByte(oneByte[0]);
        }
        throw new InvalidDataException("Local HTTP line exceeds 8 KB.");
    }

    private static async Task WriteHttpResponseAsync(NetworkStream stream, int status, string reason, string json, CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\nCache-Control: no-store\r\n\r\n");
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private bool TokensMatch(string provided)
    {
        var expectedBytes = Encoding.UTF8.GetBytes(Token);
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        return expectedBytes.Length == providedBytes.Length && CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    public async Task StopAsync()
    {
        if (_worker is null) return;
        _cancellation.Cancel();
        _listener.Stop();
        try { await _worker; }
        catch (OperationCanceledException) { }
        catch (SocketException) when (_cancellation.IsCancellationRequested) { }
        _worker = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _cancellation.Dispose();
    }

    private sealed record VoiceBridgeRequest([property: JsonPropertyName("text")] string Text);
    private sealed record VoiceBridgeResponse(
        [property: JsonPropertyName("reply")] string Reply,
        [property: JsonPropertyName("error")] string? Error,
        [property: JsonPropertyName("screen_skipped")] bool ScreenSkipped);
}


