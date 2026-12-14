using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;
using DeskMateAssistant.Configuration;
using DeskMateAssistant.Security;
using DeskMateAssistant.Services;

namespace DeskMateAssistant;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly SettingsStore _settingsStore;
    private bool _defaultMicrophoneIsLoopback;
    private sealed record AudioDeviceOption(int? Index, string DisplayName);

    public SettingsWindow(AppSettings settings, SettingsStore settingsStore)
    {
        InitializeComponent();
        _settings = settings;
        _settingsStore = settingsStore;
        TextEndpointBox.Text = settings.TextModelEndpoint;
        VisionEndpointBox.Text = settings.VisionModelEndpoint;
        TextModelBox.Text = settings.TextModelName;
        VisionModelBox.Text = settings.VisionModelName;
        LanAddressesBox.Text = string.Join(", ", settings.AuthorizedLanAddresses);
        ExcludedProcessesBox.Text = string.Join(", ", settings.ExcludedProcessNames);
        DisplayTargetBox.ItemsSource = ScreenCaptureService.GetDisplayOptions();
        DisplayTargetBox.DisplayMemberPath = nameof(DisplayOption.DisplayName);
        DisplayTargetBox.SelectedValuePath = nameof(DisplayOption.DeviceName);
        DisplayTargetBox.SelectedValue = settings.SelectedDisplayDevice;
        if (DisplayTargetBox.SelectedIndex < 0) DisplayTargetBox.SelectedIndex = 0;
        TextApiTokenBox.Password = settings.TextApiToken;
        VisionApiTokenBox.Password = settings.VisionApiToken;
        PythonPathBox.Text = settings.PythonExecutablePath;
        WhisperPathBox.Text = settings.WhisperModelPath;
        CosyVoiceEndpointBox.Text = settings.CosyVoiceEndpoint;
        CosyVoiceAudioBox.Text = settings.CosyVoiceReferenceAudioPath;
        CosyVoiceTranscriptBox.Text = settings.CosyVoiceReferenceTranscript;
        CosyVoiceTokenBox.Password = settings.CosyVoiceToken;
        MicrophoneDeviceBox.ItemsSource = CreateUnrefreshedDeviceOptions(settings.MicrophoneDeviceIndex, "系统默认麦克风");
        MicrophoneDeviceBox.DisplayMemberPath = nameof(AudioDeviceOption.DisplayName);
        MicrophoneDeviceBox.SelectedValuePath = nameof(AudioDeviceOption.Index);
        MicrophoneDeviceBox.SelectedValue = settings.MicrophoneDeviceIndex;
        if (MicrophoneDeviceBox.SelectedIndex < 0) MicrophoneDeviceBox.SelectedIndex = 0;
        SpeakerDeviceBox.ItemsSource = CreateUnrefreshedDeviceOptions(settings.SpeakerDeviceIndex, "系统默认扬声器");
        SpeakerDeviceBox.DisplayMemberPath = nameof(AudioDeviceOption.DisplayName);
        SpeakerDeviceBox.SelectedValuePath = nameof(AudioDeviceOption.Index);
        SpeakerDeviceBox.SelectedValue = settings.SpeakerDeviceIndex;
        if (SpeakerDeviceBox.SelectedIndex < 0) SpeakerDeviceBox.SelectedIndex = 0;
    }

    private void BrowsePython_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 Python 虚拟环境解释器",
            Filter = "Python 解释器 (python.exe)|python.exe",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true) PythonPathBox.Text = dialog.FileName;
    }

    private void BrowseWhisperModel_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择 Faster-Whisper 本机模型目录",
            InitialDirectory = Directory.Exists(WhisperPathBox.Text) ? WhisperPathBox.Text : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        if (dialog.ShowDialog(this) == true) WhisperPathBox.Text = dialog.FolderName;
    }

    private void BrowseReferenceAudio_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 CosyVoice 参考 WAV 音频",
            Filter = "WAV 音频 (*.wav)|*.wav",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true) CosyVoiceAudioBox.Text = dialog.FileName;
    }

    private async void RefreshAudioDevices_Click(object sender, RoutedEventArgs e)
    {
        var pythonPath = PythonPathBox.Text.Trim();
        var scriptPath = Path.Combine(AppContext.BaseDirectory, "voice", "audio_devices.py");
        if (!Path.IsPathFullyQualified(pythonPath) || !File.Exists(pythonPath) || !File.Exists(scriptPath))
        {
            AudioDevicesStatus.Text = "请先选择已安装语音依赖的 Python 环境。";
            return;
        }

        RefreshAudioDevicesButton.IsEnabled = false;
        AudioDevicesStatus.Text = "正在枚举本机音频设备…";
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = pythonPath,
                WorkingDirectory = Path.GetDirectoryName(scriptPath)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            startInfo.ArgumentList.Add("-I");
            startInfo.ArgumentList.Add("-X");
            startInfo.ArgumentList.Add("utf8");
            startInfo.ArgumentList.Add("-u");
            startInfo.ArgumentList.Add(scriptPath);
            foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" })
                startInfo.Environment.Remove(name);
            startInfo.Environment["HF_HUB_OFFLINE"] = "1";
            startInfo.Environment["TRANSFORMERS_OFFLINE"] = "1";

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start()) throw new InvalidOperationException("无法启动音频设备枚举进程。");
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                _ = await outputTask;
                _ = await errorTask;
                throw new InvalidOperationException("音频设备枚举超时。");
            }

            var output = await outputTask;
            var error = await errorTask;
            if (process.ExitCode != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "无法读取本机音频设备。" : error.Trim());
            using var document = JsonDocument.Parse(output);
            _defaultMicrophoneIsLoopback = document.RootElement.GetProperty("default_input_loopback").GetBoolean();
            MicrophoneDeviceBox.ItemsSource = ReadAudioDevices(document.RootElement.GetProperty("input"), "系统默认麦克风", includeDefault: !_defaultMicrophoneIsLoopback);
            SpeakerDeviceBox.ItemsSource = ReadAudioDevices(document.RootElement.GetProperty("output"), "系统默认扬声器");
            MicrophoneDeviceBox.SelectedValuePath = nameof(AudioDeviceOption.Index);
            SpeakerDeviceBox.SelectedValuePath = nameof(AudioDeviceOption.Index);
            MicrophoneDeviceBox.SelectedValue = _settings.MicrophoneDeviceIndex;
            SpeakerDeviceBox.SelectedValue = _settings.SpeakerDeviceIndex;
            var microphoneMissing = MicrophoneDeviceBox.SelectedIndex < 0;
            var speakerMissing = SpeakerDeviceBox.SelectedIndex < 0;
            if (microphoneMissing && !_defaultMicrophoneIsLoopback && MicrophoneDeviceBox.Items.Count > 0) MicrophoneDeviceBox.SelectedIndex = 0;
            if (speakerMissing && SpeakerDeviceBox.Items.Count > 0) SpeakerDeviceBox.SelectedIndex = 0;
            var warning = microphoneMissing || speakerMissing ? "；原先选择的设备未找到，请确认列表选择" : string.Empty;
            if (_defaultMicrophoneIsLoopback) warning += "；检测到系统默认输入为回环设备，已从麦克风列表排除，请选择真实麦克风";
            if (MicrophoneDeviceBox.Items.Count == 0) warning += "；没有可选麦克风设备";
            AudioDevicesStatus.Text = "已枚举设备；只读取设备清单，未打开麦克风音频流" + warning + "。";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException or System.ComponentModel.Win32Exception)
        {
            AudioDevicesStatus.Text = ex.Message;
        }
        finally { RefreshAudioDevicesButton.IsEnabled = true; }
    }

    private static List<AudioDeviceOption> CreateUnrefreshedDeviceOptions(int? selectedIndex, string defaultName)
    {
        var options = new List<AudioDeviceOption> { new(null, defaultName) };
        if (selectedIndex.HasValue)
            options.Add(new AudioDeviceOption(selectedIndex, $"已保存设备索引 {selectedIndex}（刷新列表以确认）"));
        return options;
    }

    private static List<AudioDeviceOption> ReadAudioDevices(JsonElement devices, string defaultName, bool includeDefault = true)
    {
        var options = new List<AudioDeviceOption>();
        if (includeDefault) options.Add(new AudioDeviceOption(null, defaultName));
        foreach (var device in devices.EnumerateArray())
        {
            var index = device.GetProperty("index").GetInt32();
            var name = device.GetProperty("name").GetString() ?? $"设备 {index}";
            var host = device.GetProperty("host_api").GetString();
            options.Add(new AudioDeviceOption(index, string.IsNullOrWhiteSpace(host) ? name : $"{name} · {host}"));
        }
        return options;
    }

    private async void CheckConnections_Click(object sender, RoutedEventArgs e)
    {
        var authorizedAddresses = LanAddressesBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
        foreach (var address in authorizedAddresses)
        {
            if (!IPAddress.TryParse(address, out var ip) || !EndpointPolicy.IsPrivateLanAddress(ip))
            {
                ConnectionStatusText.Text = "局域网授权列表包含无效地址。";
                return;
            }
        }

        var probeSettings = new AppSettings
        {
            AuthorizedLanAddresses = authorizedAddresses,
            TextApiToken = TextApiTokenBox.Password,
            VisionApiToken = VisionApiTokenBox.Password,
            CosyVoiceToken = CosyVoiceTokenBox.Password
        };
        var endpoints = new[]
        {
            (Name: "Qwen", Url: TextEndpointBox.Text.Trim(), HasToken: !string.IsNullOrWhiteSpace(probeSettings.TextApiToken)),
            (Name: "Qwen3-VL", Url: VisionEndpointBox.Text.Trim(), HasToken: !string.IsNullOrWhiteSpace(probeSettings.VisionApiToken)),
            (Name: "CosyVoice", Url: CosyVoiceEndpointBox.Text.Trim(), HasToken: !string.IsNullOrWhiteSpace(probeSettings.CosyVoiceToken))
        };
        foreach (var endpoint in endpoints)
        {
            if (!EndpointPolicy.TryValidate(endpoint.Url, probeSettings, endpoint.HasToken, out _, out var error))
            {
                ConnectionStatusText.Text = error;
                return;
            }
        }

        SettingsContent.IsEnabled = false;
        CheckConnectionsButton.IsEnabled = false;
        SaveButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        ConnectionStatusText.Text = "正在检查 TCP 端口和本机语音环境…";
        try
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var reachableTask = Task.WhenAll(endpoints.Select(endpoint => CanConnectAsync(endpoint.Url, cancellation.Token)));
            var pythonPath = PythonPathBox.Text.Trim();
            var voiceRuntimeTask = CheckVoiceRuntimeAsync(pythonPath);
            var reachable = await reachableTask;
            var voiceRuntimeAvailable = await voiceRuntimeTask;
            var results = endpoints.Select((endpoint, index) =>
                $"{endpoint.Name} {(reachable[index] ? "端口可达" : "不可达")}").ToList();
            results.Add($"Pipecat 环境 {(voiceRuntimeAvailable ? "可用" : "缺失或不可用")}");
            results.Add($"Faster-Whisper 模型 {(IsFasterWhisperModelDirectory(WhisperPathBox.Text) ? "文件完整" : "未配置或文件不完整")}");
            results.Add($"参考 WAV {(File.Exists(CosyVoiceAudioBox.Text) && IsWaveFile(CosyVoiceAudioBox.Text) ? "可用" : "未配置或无效")}");
            ConnectionStatusText.Text = string.Join("  ·  ", results);
        }
        finally
        {
            CheckConnectionsButton.IsEnabled = true;
        }
    }

    private static async Task<bool> CanConnectAsync(string endpointText, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(endpointText, UriKind.Absolute, out var endpoint) ||
            !IPAddress.TryParse(endpoint.DnsSafeHost, out var address)) return false;
        using var client = new TcpClient(address.AddressFamily);
        try
        {
            await client.ConnectAsync(address, endpoint.Port, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException)
        {
            return false;
        }
    }

    private static async Task<bool> CheckVoiceRuntimeAsync(string pythonPath)
    {
        if (!Path.IsPathFullyQualified(pythonPath) || !File.Exists(pythonPath) ||
            !string.Equals(Path.GetFileName(pythonPath), "python.exe", StringComparison.OrdinalIgnoreCase)) return false;

        var startInfo = new ProcessStartInfo
        {
            FileName = pythonPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-I");
        startInfo.ArgumentList.Add("-X");
        startInfo.ArgumentList.Add("utf8");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("import aiohttp, faster_whisper, pyaudio; from pipecat.audio.vad.silero import SileroVADAnalyzer; from pipecat.frames.frames import Frame, InterruptionFrame, TTSAudioRawFrame, TTSSpeakFrame, TranscriptionFrame, VADUserStartedSpeakingFrame; from pipecat.pipeline.pipeline import Pipeline; from pipecat.pipeline.worker import PipelineWorker, ProcessorUnusablePolicy; from pipecat.processors.audio.vad_processor import VADProcessor; from pipecat.processors.frame_processor import FrameDirection, FrameProcessor; from pipecat.services.tts_service import TTSService, TextAggregationMode; from pipecat.services.whisper.stt import WhisperSTTService; from pipecat.transports.local.audio import LocalAudioTransport, LocalAudioTransportParams; from pipecat.workers.runner import WorkerRunner");
        foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" })
            startInfo.Environment.Remove(name);
        startInfo.Environment["HF_HUB_OFFLINE"] = "1";
        startInfo.Environment["TRANSFORMERS_OFFLINE"] = "1";

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start()) return false;
            var stdoutDrain = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            var stderrDrain = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                await Task.WhenAll(stdoutDrain, stderrDrain);
                return false;
            }
            await Task.WhenAll(stdoutDrain, stderrDrain);
            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static bool IsFasterWhisperModelDirectory(string path)
    {
        if (!Directory.Exists(path)) return false;
        return File.Exists(Path.Combine(path, "model.bin")) &&
               File.Exists(Path.Combine(path, "config.json")) &&
               File.Exists(Path.Combine(path, "preprocessor_config.json")) &&
               File.Exists(Path.Combine(path, "tokenizer.json")) &&
               Directory.EnumerateFiles(path, "vocabulary.*").Any();
    }

    private static bool IsWaveFile(string path)
    {
        Span<byte> header = stackalloc byte[12];
        using var stream = File.OpenRead(path);
        return stream.Read(header) == header.Length &&
               header[..4].SequenceEqual("RIFF"u8) &&
               header[8..12].SequenceEqual("WAVE"u8);
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var candidate = new AppSettings
        {
            TextModelEndpoint = TextEndpointBox.Text.Trim(),
            VisionModelEndpoint = VisionEndpointBox.Text.Trim(),
            TextModelName = TextModelBox.Text.Trim(),
            VisionModelName = VisionModelBox.Text.Trim(),
            TextApiToken = TextApiTokenBox.Password,
            VisionApiToken = VisionApiTokenBox.Password,
            PythonExecutablePath = PythonPathBox.Text.Trim(),
            MicrophoneDeviceIndex = MicrophoneDeviceBox.SelectedValue as int?,
            SpeakerDeviceIndex = SpeakerDeviceBox.SelectedValue as int?,
            WhisperModelPath = WhisperPathBox.Text.Trim(),
            CosyVoiceEndpoint = CosyVoiceEndpointBox.Text.Trim(),
            CosyVoiceReferenceAudioPath = CosyVoiceAudioBox.Text.Trim(),
            CosyVoiceReferenceTranscript = CosyVoiceTranscriptBox.Text.Trim(),
            CosyVoiceToken = CosyVoiceTokenBox.Password,
            AuthorizedLanAddresses = LanAddressesBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList(),
            ExcludedProcessNames = ExcludedProcessesBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            SelectedDisplayDevice = DisplayTargetBox.SelectedValue as string ?? string.Empty
        };

        foreach (var address in candidate.AuthorizedLanAddresses)
        {
            if (!IPAddress.TryParse(address, out var ip) || !EndpointPolicy.IsPrivateLanAddress(ip))
            {
                ErrorText.Text = $"“{address}”不是允许授权的局域网 IP 地址。";
                return;
            }
        }
        if (candidate.ExcludedProcessNames.Any(name => Path.GetFileName(name) != name || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
        {
            ErrorText.Text = "排除列表只接受应用进程名，不要填写路径。";
            return;
        }
        if (!EndpointPolicy.TryValidate(candidate.TextModelEndpoint, candidate, !string.IsNullOrWhiteSpace(candidate.TextApiToken), out _, out var error) ||
            !EndpointPolicy.TryValidate(candidate.VisionModelEndpoint, candidate, !string.IsNullOrWhiteSpace(candidate.VisionApiToken), out _, out error) ||
            !EndpointPolicy.TryValidate(candidate.CosyVoiceEndpoint, candidate, !string.IsNullOrWhiteSpace(candidate.CosyVoiceToken), out _, out error))
        {
            ErrorText.Text = error;
            return;
        }
        if (!candidate.CosyVoiceEndpoint.EndsWith("/inference_zero_shot", StringComparison.OrdinalIgnoreCase))
        {
            ErrorText.Text = "CosyVoice 地址必须指向 /inference_zero_shot。";
            return;
        }
        if (_defaultMicrophoneIsLoopback && candidate.MicrophoneDeviceIndex is null)
        {
            ErrorText.Text = "系统默认录音设备是回环输入，请刷新设备列表并选择真实麦克风。";
            return;
        }
        if (candidate.PythonExecutablePath.Length > 0 && (!Path.IsPathFullyQualified(candidate.PythonExecutablePath) || !File.Exists(candidate.PythonExecutablePath) || !string.Equals(Path.GetFileName(candidate.PythonExecutablePath), "python.exe", StringComparison.OrdinalIgnoreCase)))
        {
            ErrorText.Text = "Python 路径必须指向已安装语音依赖的 python.exe。";
            return;
        }
        if (candidate.WhisperModelPath.Length > 0 && (!Path.IsPathFullyQualified(candidate.WhisperModelPath) || !IsFasterWhisperModelDirectory(candidate.WhisperModelPath)))
        {
            ErrorText.Text = "模型目录必须包含 model.bin、config.json、preprocessor_config.json、tokenizer.json 和 vocabulary 文件。";
            return;
        }
        if (candidate.CosyVoiceReferenceAudioPath.Length > 0 && (!File.Exists(candidate.CosyVoiceReferenceAudioPath) || !IsWaveFile(candidate.CosyVoiceReferenceAudioPath)))
        {
            ErrorText.Text = "参考音频必须是有效的 RIFF/WAVE 文件。";
            return;
        }
        if (string.IsNullOrWhiteSpace(candidate.TextModelName) || string.IsNullOrWhiteSpace(candidate.VisionModelName))
        {
            ErrorText.Text = "请填写两个模型服务使用的模型标识。";
            return;
        }

        _settings.TextModelEndpoint = candidate.TextModelEndpoint;
        _settings.VisionModelEndpoint = candidate.VisionModelEndpoint;
        _settings.TextModelName = candidate.TextModelName;
        _settings.VisionModelName = candidate.VisionModelName;
        _settings.PythonExecutablePath = candidate.PythonExecutablePath;
        _settings.MicrophoneDeviceIndex = candidate.MicrophoneDeviceIndex;
        _settings.SpeakerDeviceIndex = candidate.SpeakerDeviceIndex;
        _settings.WhisperModelPath = candidate.WhisperModelPath;
        _settings.CosyVoiceEndpoint = candidate.CosyVoiceEndpoint;
        _settings.CosyVoiceReferenceAudioPath = candidate.CosyVoiceReferenceAudioPath;
        _settings.CosyVoiceReferenceTranscript = candidate.CosyVoiceReferenceTranscript;
        _settings.CosyVoiceToken = candidate.CosyVoiceToken;
        _settings.AuthorizedLanAddresses = candidate.AuthorizedLanAddresses;
        _settings.ExcludedProcessNames = candidate.ExcludedProcessNames;
        _settings.SelectedDisplayDevice = candidate.SelectedDisplayDevice;
        _settings.TextApiToken = candidate.TextApiToken;
        _settings.VisionApiToken = candidate.VisionApiToken;
        _settingsStore.Save(_settings);
        DialogResult = true;
    }
}

