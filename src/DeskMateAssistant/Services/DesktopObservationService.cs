using DeskMateAssistant.Configuration;

namespace DeskMateAssistant.Services;

public sealed class DesktopObservationService : IAsyncDisposable
{
    private readonly AppSettings _settings;
    private readonly LocalModelClient _modelClient;
    private readonly ScreenCaptureService _captureService;
    private readonly ScreenChangeDetector _changeDetector = new();
    private readonly object _lifecycleGate = new();
    private CancellationTokenSource? _cancellation;
    private Task? _worker;

    public event Action<string>? InsightAvailable;
    public event Action<string>? ObservationFailed;
    public event Action<bool>? CaptureAvailabilityChanged;

    public DesktopObservationService(AppSettings settings, LocalModelClient modelClient, ScreenCaptureService captureService)
    {
        _settings = settings;
        _modelClient = modelClient;
        _captureService = captureService;
    }

    public void Start()
    {
        lock (_lifecycleGate)
        {
            if (_worker is not null) return;
            _changeDetector.Reset();
            _cancellation = new CancellationTokenSource();
            _worker = ObserveAsync(_cancellation.Token);
        }
    }

    public Task StopAsync()
    {
        lock (_lifecycleGate)
        {
            if (_worker is null) return Task.CompletedTask;
            var worker = _worker;
            var cancellation = _cancellation!;
            cancellation.Cancel();
            return FinishStoppingAsync(worker, cancellation);
        }
    }

    private async Task FinishStoppingAsync(Task worker, CancellationTokenSource cancellation)
    {
        try { await worker; }
        finally
        {
            lock (_lifecycleGate)
            {
                if (ReferenceEquals(_cancellation, cancellation)) { cancellation.Dispose(); _cancellation = null; _worker = null; _changeDetector.Reset(); }
            }
        }
    }

    private async Task ObserveAsync(CancellationToken cancellationToken)
    {
        try
        {
            var changePending = false;
            bool? captureAllowed = null;
            var lastAnalysis = DateTimeOffset.MinValue;
            void SetCaptureAvailability(bool allowed)
            {
                if (captureAllowed == allowed) return;
                captureAllowed = allowed;
                CaptureAvailabilityChanged?.Invoke(allowed);
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var preview = await Task.Run(() => _captureService.CaptureVirtualDesktopPng(512), cancellationToken);
                SetCaptureAvailability(preview is not null);
                if (preview is null)
                {
                    changePending = false;
                    _changeDetector.Reset();
                }
                else if (_changeDetector.HasMaterialChange(preview))
                {
                    changePending = true;
                }

                if (_captureService.IsForegroundExcluded())
                {
                    SetCaptureAvailability(false);
                    changePending = false;
                    _changeDetector.Reset();
                }
                else if (captureAllowed == false)
                {
                    SetCaptureAvailability(true);
                }

                if (changePending && DateTimeOffset.UtcNow - lastAnalysis >= TimeSpan.FromSeconds(30))
                {
                    var frame = await Task.Run(() => _captureService.CaptureVirtualDesktopPng(), cancellationToken);
                    if (frame is not null && _captureService.IsForegroundExcluded()) frame = null;
                    if (frame is null)
                    {
                        SetCaptureAvailability(false);
                        changePending = false;
                        _changeDetector.Reset();
                    }
                    else
                    {
                        changePending = false;
                        lastAnalysis = DateTimeOffset.UtcNow;
                        var insight = await _modelClient.CompleteAsync(_settings,
                            "Describe one useful, visible change on the screen in a short sentence. If there is no useful change to mention, reply exactly with [NO_COMMENT]. Do not infer private facts.",
                            frame, cancellationToken, rememberInConversation: true);
                        if (!string.Equals(insight.Trim(), "[NO_COMMENT]", StringComparison.OrdinalIgnoreCase))
                            InsightAvailable?.Invoke(insight);
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) { ObservationFailed?.Invoke(ex.Message); }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
