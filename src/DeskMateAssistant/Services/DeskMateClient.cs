using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;

namespace DeskMateAssistant.Services;

public sealed class DeskMateClient : IDisposable
{
    private static readonly Uri BaseAddress = new("http://127.0.0.1:3030/");
    private const int MaximumResponseBytes = 64 * 1024;
    private readonly HttpClient _httpClient;

    public DeskMateClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(2),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1)
        };
        _httpClient = new HttpClient(handler) { BaseAddress = BaseAddress, Timeout = TimeSpan.FromSeconds(8) };
    }

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.GetAsync("health", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException) { return false; }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
    }

    public async Task<string?> SearchAsync(string query, CancellationToken cancellationToken)
    {
        var path = "search?q=" + Uri.EscapeDataString(query);
        using var response = await _httpClient.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"DeskMate 本机查询失败（HTTP {(int)response.StatusCode}）。");

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var count = await input.ReadAsync(buffer, cancellationToken);
            if (count == 0) break;
            if (output.Length + count > MaximumResponseBytes)
                throw new InvalidOperationException("DeskMate 返回内容超过 64 KB，已停止读取。");
            await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
        }
        var result = Encoding.UTF8.GetString(output.ToArray());
        return string.IsNullOrWhiteSpace(result) || result is "[]" or "{}" ? null : result;
    }

    public void Dispose() => _httpClient.Dispose();
}
