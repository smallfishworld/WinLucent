using WinLucent.Core.Telemetry;

namespace WinLucent.Core.Diagnostics;

/// <summary>
/// 阶段一：零等待 60 秒历史尖峰即时回放；阶段二：带 15 秒硬超时与随时取消的 10 秒实时复核。
/// </summary>
public sealed class TwoStageDiagnosticsCoordinator
{
    private readonly DiagnosticRuleEvaluator _evaluator;

    public TwoStageDiagnosticsCoordinator(DiagnosticRuleEvaluator evaluator)
    {
        _evaluator = evaluator ?? throw new ArgumentNullException(nameof(evaluator));
    }

    public DiagnosticReport RunInstantReplay(TelemetryRingBuffer ringBuffer)
    {
        ArgumentNullException.ThrowIfNull(ringBuffer);

        var recent60 = ringBuffer.GetRecentWindow(TimeSpan.FromSeconds(60));
        var trailing1s = ringBuffer.GetTrailingContiguous1sFrames(DiagnosticRuleEvaluator.RequiredWindowSamples);

        string? spikeNote = null;
        if (recent60.Count > 0)
        {
            var peakFrame = recent60.MaxBy(f => f.System.CpuUsagePercent)!;
            var latestFrame = recent60[^1];
            var secondsAgo = Math.Max(0, (int)(latestFrame.TimestampUtc - peakFrame.TimestampUtc).TotalSeconds);

            if (peakFrame.System.CpuUsagePercent >= DiagnosticRuleEvaluator.SystemCpuHighThresholdPercent &&
                latestFrame.System.CpuUsagePercent < 50.0 &&
                secondsAgo >= 3)
            {
                var topProc = peakFrame.AppGroups.FirstOrDefault();
                var culpritText = topProc is not null
                    ? $"，主要占用为 {topProc.DisplayName}（{topProc.TotalCpuPercent:F1}%）"
                    : string.Empty;
                spikeNote = $"约 {secondsAgo} 秒前曾出现 CPU 峰值 {peakFrame.System.CpuUsagePercent:F1}%{culpritText}，当前实时负载已回落至 {latestFrame.System.CpuUsagePercent:F1}%。";
            }
        }

        // 若尾部有完整 10 个连续 1s 帧直接评估，否则尝试从过去 60 秒里找到最近一段连续 10 帧或评估尾部
        var windowToEvaluate = trailing1s;
        var windowLabel = trailing1s.Count >= DiagnosticRuleEvaluator.RequiredWindowSamples
            ? "即时回放（最近连续 10 秒实时窗口）"
            : "即时回放（过去 60 秒滚动缓冲）";

        var findings = _evaluator.EvaluateWindow(windowToEvaluate, windowLabel);
        var needsLive = trailing1s.Count < DiagnosticRuleEvaluator.RequiredWindowSamples;

        return new DiagnosticReport(
            Phase: DiagnosticPhase.InstantReplay,
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Valid1sSampleCount: trailing1s.Count,
            NeedsLiveVerification: needsLive,
            HistoricalSpikeNote: spikeNote,
            Findings: findings);
    }

    public async Task<DiagnosticReport> RunLiveVerificationAsync(
        TelemetrySamplerService sampler,
        TimeSpan? timeout = null,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sampler);

        var hardTimeout = timeout ?? TimeSpan.FromSeconds(15);
        var collected = new List<TelemetryFrame>(DiagnosticRuleEvaluator.RequiredWindowSamples);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnFrame(TelemetryFrame frame)
        {
            lock (collected)
            {
                if (!frame.IsValid1sForegroundSample)
                {
                    collected.Clear();
                    progress?.Report(0);
                    return;
                }

                collected.Add(frame);
                progress?.Report(collected.Count);

                if (collected.Count >= DiagnosticRuleEvaluator.RequiredWindowSamples)
                {
                    tcs.TrySetResult(true);
                }
            }
        }

        sampler.FrameCaptured += OnFrame;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(hardTimeout);

            using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled(timeoutCts.Token));
            try
            {
                await tcs.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // 15 秒硬超时，按已采集样本返回「数据不足」而非抛异常
            }
        }
        finally
        {
            sampler.FrameCaptured -= OnFrame;
        }

        IReadOnlyList<TelemetryFrame> snapshot;
        lock (collected)
        {
            snapshot = collected.ToList();
        }

        var findings = _evaluator.EvaluateWindow(snapshot, "实时复核（10 秒连续前台采样）");
        return new DiagnosticReport(
            Phase: DiagnosticPhase.LiveVerification,
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Valid1sSampleCount: snapshot.Count,
            NeedsLiveVerification: false,
            HistoricalSpikeNote: null,
            Findings: findings);
    }
}
