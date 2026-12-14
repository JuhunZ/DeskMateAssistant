using System.Text.Json.Serialization;

namespace DeskMateAssistant.Configuration;

public sealed class AppSettings
{
    public string TextModelEndpoint { get; set; } = "http://127.0.0.1:8000/v1/chat/completions";
    public string VisionModelEndpoint { get; set; } = "http://127.0.0.1:8001/v1/chat/completions";
    public string TextModelName { get; set; } = "Qwen";
    public string VisionModelName { get; set; } = "Qwen3-VL";
    public string PythonExecutablePath { get; set; } = string.Empty;
    public int? MicrophoneDeviceIndex { get; set; }
    public int? SpeakerDeviceIndex { get; set; }
    public string WhisperModelPath { get; set; } = string.Empty;
    public string CosyVoiceEndpoint { get; set; } = "http://127.0.0.1:50000/inference_zero_shot";
    public string CosyVoiceReferenceAudioPath { get; set; } = string.Empty;
    public string CosyVoiceReferenceTranscript { get; set; } = string.Empty;
    public List<string> AuthorizedLanAddresses { get; set; } = [];
    public List<string> ExcludedProcessNames { get; set; } = [];
    public string SelectedDisplayDevice { get; set; } = string.Empty;
    public string ProtectedTextApiToken { get; set; } = string.Empty;
    public string ProtectedVisionApiToken { get; set; } = string.Empty;
    public string ProtectedCosyVoiceToken { get; set; } = string.Empty;

    [JsonIgnore]
    public string TextApiToken { get; set; } = string.Empty;
    [JsonIgnore]
    public string VisionApiToken { get; set; } = string.Empty;
    [JsonIgnore]
    public string CosyVoiceToken { get; set; } = string.Empty;
}
