using System.Diagnostics;

namespace WinLucent.Core.Telemetry;

/// <summary>
/// 自适应采样调度器：前台 1s、最小化 5s，并自动识别休眠/切回断层。
/// </summary>
public sealed class TelemetrySamplerService : IDisposable
{
    private readonly ITelemetryProvider _provider;
    private readonly TelemetryRingBuffer _ringBuffer;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loopTask;

    private volatile bool _isMinimized;
    private volatile bool _modeJustChanged;
    private long _sequence;

    public event Action<TelemetryFrame>? FrameCaptured;

    public TelemetryRingBuffer RingBuffer => _ringBuffer;
    public bool IsMinimized => _isMinimized;

    public TelemetrySamplerService(ITelemetryProvider provider, TelemetryRingBuffer? ringBuffer = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _ringBuffer = ringBuffer ?? new TelemetryRingBuffer();
    }

    public void Start()
    {
        if (_loopTask is not null)
        {
            return;
        }

        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token), _cts.Token);
    }

    public void SetMinimized(bool minimized)
    {
        if (_isMinimized != minimized)
        {
            _isMinimized = minimized;
            _modeJustChanged = true;
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        var lastTick = Stopwatch.GetTimestamp();

        // 预热基线帧，建立 CPU 与 I/O 增量起点
        try
        {
            var initial = _provider.CaptureFrame(SamplingMode.DiscontinuityAfterSleep, 0, Interlocked.Increment(ref _sequence));
            _ringBuffer.Add(initial);
            FrameCaptured?.Invoke(initial);
        }
        catch
        {
            // 启动首帧容错
        }

        while (!ct.IsCancellationRequested)
        {
            var intervalMs = _isMinimized ? 5000 : 1000;
            try
            {
                await Task.Delay(intervalMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var nowTick = Stopwatch.GetTimestamp();
            var elapsedMs = Stopwatch.GetElapsedTime(lastTick, nowTick).TotalMilliseconds;
            lastTick = nowTick;

            SamplingMode mode;
            if (_modeJustChanged)
            {
                _modeJustChanged = false;
                mode = SamplingMode.DiscontinuityAfterSleep;
            }
            else if (elapsedMs > (intervalMs * 3.0))
            {
                // 系统休眠或长时间阻塞，显式标记断层
                mode = SamplingMode.DiscontinuityAfterSleep;
            }
            else
            {
                mode = _isMinimized ? SamplingMode.Minimized5s : SamplingMode.Foreground1s;
            }

            try
            {
                var frame = _provider.CaptureFrame(mode, elapsedMs, Interlocked.Increment(ref _sequence));
                _ringBuffer.Add(frame);
                FrameCaptured?.Invoke(frame);
            }
            catch
            {
                // 单帧异常不终止后台采样循环
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _loopTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // ignore cancellation wait errors
        }
        _cts.Dispose();
        _provider.Dispose();
    }
}
