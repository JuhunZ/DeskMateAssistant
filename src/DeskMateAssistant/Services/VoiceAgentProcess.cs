using System.IO;
using System.Diagnostics;
using System.Text.Json;
using DeskMateAssistant.Configuration;

namespace DeskMateAssistant.Services;

public sealed class VoiceAgentProcess : IAsyncDisposable
{
    private readonly string _pythonPath;
    private readonly string _scriptPath;
    private Process? _process;
    private Task? _stdoutWorker;
    private Task? _stderrWorker;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _inputGate = new(1, 1);
    private bool _intentionalStop;

    public event Action<string, string>? EventReceived;

    public VoiceAgentProcess(string pythonPath, string scriptPath)
    {
        _pythonPath = pythonPath;
        _scriptPath = scriptPath;
    }

    public async Task StartAsync(AppSettings settings, VoiceBridgeServer bridge, CancellationToken cancellationToken)
    {
        if (_process is not null) return;
        ValidatePythonPath(_pythonPath);
        if (!File.Exists(_scriptPath)) throw new FileNotFoundException("找不到本地 Pipecat 语音服务文件。", _scriptPath);
        var whisperPath = Path.GetFullPath(settings.WhisperModelPath);
        var referencePath = Path.GetFullPath(settings.CosyVoiceReferenceAudioPath);
        if (!Directory.Exists(whisperPath)) throw new DirectoryNotFoundException("Faster-Whisper 本机模型目录不存在。");
        if (!File.Exists(referencePath)) throw new FileNotFoundException("CosyVoice 参考音频文件不存在。", referencePath);

        var start = new ProcessStartInfo
        {
            FileName = _pythonPath,
            WorkingDirectory = Path.GetDirectoryName(_scriptPath)!,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new System.Text.UTF8Encoding(false),
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("-I");
        start.ArgumentList.Add("-X");
        start.ArgumentList.Add("utf8");
        start.ArgumentList.Add("-u");
        start.ArgumentList.Add(_scriptPath);
        start.Environment["HF_HUB_OFFLINE"] = "1";
        start.Environment["TRANSFORMERS_OFFLINE"] = "1";
        start.Environment["HF_DATASETS_OFFLINE"] = "1";
        foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" }) start.Environment.Remove(name);
        start.Environment["NO_PROXY"] = "*";
        start.Environment["no_proxy"] = "*";

        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        try { process.Start(); }
        catch
        {
            process.Dispose();
            throw;
        }
        _process = process;
        _stdoutWorker = ReadEventsAsync(process);
        _stderrWorker = DrainErrorsAsync(process);
        var configuration = new
        {
            bridge_url = $"http://127.0.0.1:{bridge.Port}/",
            bridge_token = bridge.Token,
            audio_in_device_index = settings.MicrophoneDeviceIndex,
            audio_out_device_index = settings.SpeakerDeviceIndex,
            whisper_model_path = whisperPath,
            tts_endpoint = settings.CosyVoiceEndpoint,
            tts_token = settings.CosyVoiceToken,
            reference_audio_path = referencePath,
            reference_transcript = settings.CosyVoiceReferenceTranscript,
            authorized_lan_addresses = settings.AuthorizedLanAddresses
        };
        await WriteCommandAsync(process, JsonSerializer.Serialize(configuration), cancellationToken);
        await _ready.Task.WaitAsync(TimeSpan.FromSeconds(120), cancellationToken);
    }

    public async Task SpeakProactivelyAsync(string text)
    {
        var process = _process;
        if (process is null || process.HasExited || _intentionalStop) return;
        var message = text.Trim();
        if (message.Length == 0 || message.Length > 1000) return;
        try { await WriteCommandAsync(process, JsonSerializer.Serialize(new { type = "speak", text = message }), CancellationToken.None); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            EventReceived?.Invoke("error", "无法向 Pipecat 语音服务发送主动播报。");
        }
    }

    private async Task WriteCommandAsync(Process process, string command, CancellationToken cancellationToken, bool allowDuringStop = false)
    {
        await _inputGate.WaitAsync(cancellationToken);
        try
        {
            if (_process != process || process.HasExited || (_intentionalStop && !allowDuringStop)) return;
            await process.StandardInput.WriteLineAsync(command);
            await process.StandardInput.FlushAsync(cancellationToken);
        }
        finally { _inputGate.Release(); }
    }

    private static void ValidatePythonPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || !string.Equals(Path.GetFileName(path), "python.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请在服务设置中填写已安装 Pipecat 依赖的 python.exe 绝对路径。");
    }

    private async Task ReadEventsAsync(Process process)
    {
        while (true)
        {
            var line = await process.StandardOutput.ReadLineAsync();
            if (line is null)
            {
                if (!_intentionalStop && process.HasExited) EventReceived?.Invoke("error", "Pipecat 语音服务已退出。");
                break;
            }
            try
            {
                using var json = JsonDocument.Parse(line);
                var root = json.RootElement;
                if (!root.TryGetProperty("type", out var typeElement)) continue;
                var type = typeElement.GetString() ?? "event";
                if (type == "ready")
                {
                    _ready.TrySetResult();
                    continue;
                }
                if (type == "error")
                {
                    var message = root.TryGetProperty("message", out var errorText) ? errorText.GetString() ?? "语音服务启动失败。" : "语音服务启动失败。";
                    _ready.TrySetException(new InvalidOperationException(message));
                    EventReceived?.Invoke(type, message);
                    continue;
                }
                if (root.TryGetProperty("text", out var text)) EventReceived?.Invoke(type, text.GetString() ?? string.Empty);
            }
            catch (JsonException) { }
        }
        if (!_ready.Task.IsCompleted) _ready.TrySetException(new InvalidOperationException("Pipecat 语音服务在就绪前退出。"));
    }

    private static async Task DrainErrorsAsync(Process process)
    {
        while (await process.StandardError.ReadLineAsync() is not null) { }
    }

    public async Task StopAsync()
    {
        if (_process is null) return;
        var process = _process;
        _intentionalStop = true;
        try
        {
            if (!process.HasExited)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await WriteCommandAsync(process, JsonSerializer.Serialize(new { type = "stop" }), timeout.Token, allowDuringStop: true);
                await process.WaitForExitAsync(timeout.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception killError) when (killError is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            await process.WaitForExitAsync();
        }
        finally
        {
            _process = null;
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                await process.WaitForExitAsync();
            }
            if (_stdoutWorker is not null) await _stdoutWorker;
            if (_stderrWorker is not null) await _stderrWorker;
            process.Dispose();
            _stdoutWorker = null;
            _stderrWorker = null;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}





