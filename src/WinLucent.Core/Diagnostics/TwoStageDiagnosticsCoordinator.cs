using WinLucent.Core.Telemetry;

namespace WinLucent.Core.Diagnostics;

/// <summary>
/// 阶段一：零等待 60 秒历史尖峰即时回放；阶段二：带 15 秒硬超时与随时取消的 10 秒实时复核。
/// </summary>
public sealed class TwoStageDiagnosticsCoordinator
{
    private readonly DiagnosticRuleEvaluator _evaluator;
    private readonly IFileSystemProbe? _fileSystemProbe;
    private readonly INetworkDriveProbe? _networkDriveProbe;

    public TwoStageDiagnosticsCoordinator(
        DiagnosticRuleEvaluator evaluator,
        IFileSystemProbe? fileSystemProbe = null,
        INetworkDriveProbe? networkDriveProbe = null)
    {
        _evaluator = evaluator ?? throw new ArgumentNullException(nameof(evaluator));
        _fileSystemProbe = fileSystemProbe;
        _networkDriveProbe = networkDriveProbe;
    }

    public DiagnosticReport RunInstantReplay(TelemetryRingBuffer ringBuffer)
    {
        ArgumentNullException.ThrowIfNull(ringBuffer);

        var recent60 = ringBuffer.GetRecentWindow(TimeSpan.FromSeconds(60));
        var trailing1s = ringBuffer.GetTrailingContiguous1sFrames(DiagnosticRuleEvaluator.RequiredWindowSamples);
        var probeResult = _fileSystemProbe?.RunOnce();
        var disconnectedDrives = _networkDriveProbe?.DetectDisconnectedDrives();

        var spikeNotes = new List<string>();
        if (recent60.Count > 0)
        {
            var latestFrame = recent60[^1];

            // 1. CPU 尖峰回放
            var peakCpuFrame = recent60.MaxBy(f => f.System.CpuUsagePercent)!;
            var cpuSecAgo = Math.Max(0, (int)(latestFrame.TimestampUtc - peakCpuFrame.TimestampUtc).TotalSeconds);
            if (peakCpuFrame.System.CpuUsagePercent >= DiagnosticRuleEvaluator.SystemCpuHighThresholdPercent &&
                latestFrame.System.CpuUsagePercent < 50.0 &&
                cpuSecAgo >= 3)
            {
                var topProc = peakCpuFrame.AppGroups.FirstOrDefault();
                var culpritText = topProc is not null
                    ? $"（主要占用：{topProc.DisplayName} {topProc.TotalCpuPercent:F1}%）"
                    : string.Empty;
                spikeNotes.Add($"约 {cpuSecAgo} 秒前出现 CPU 峰值 {peakCpuFrame.System.CpuUsagePercent:F1}%{culpritText}，当前已回落至 {latestFrame.System.CpuUsagePercent:F1}%。");
            }

            // 2. 磁盘 I/O 高延迟尖峰回放
            var peakDiskFrame = recent60
                .Where(f => f.System.EffectiveDiskLatencyMs.IsAvailable)
                .MaxBy(f => f.System.EffectiveDiskLatencyMs.Value);

            if (peakDiskFrame is not null && peakDiskFrame.System.EffectiveDiskLatencyMs.Value >= DiagnosticRuleEvaluator.DiskLatencySevereMs)
            {
                var ioSecAgo = Math.Max(0, (int)(latestFrame.TimestampUtc - peakDiskFrame.TimestampUtc).TotalSeconds);
                var currentLat = latestFrame.System.EffectiveDiskLatencyMs.IsAvailable ? latestFrame.System.EffectiveDiskLatencyMs.Value : 0.0;
                if (ioSecAgo >= 2 && currentLat < DiagnosticRuleEvaluator.DiskLatencyWarningMs)
                {
                    var topIoGroup = peakDiskFrame.AppGroups
                        .OrderByDescending(g => (g.TotalDiskReadBytesPerSec + g.TotalDiskWriteBytesPerSec) + (g.TotalIoOpsPerSec * 4096.0))
                        .FirstOrDefault();
                    var ioCulprit = topIoGroup is not null ? $"（主要 I/O：{topIoGroup.DisplayName}）" : string.Empty;
                    spikeNotes.Add($"约 {ioSecAgo} 秒前出现磁盘高延迟峰值 {peakDiskFrame.System.EffectiveDiskLatencyMs.Value:F1} ms{ioCulprit}，当前已回落至 {currentLat:F1} ms。");
                }
            }

            // 3. 文件管理器卡顿事件回放
            var explorerStallFrame = recent60.LastOrDefault(f =>
                f.System.ExplorerHealth is { IsRunning: true } eh &&
                (eh.IsAnyWindowHung || eh.MaxResponseLatencyMs >= DiagnosticRuleEvaluator.ExplorerSlowResponseMs));
            if (explorerStallFrame is not null)
            {
                var expSecAgo = Math.Max(0, (int)(latestFrame.TimestampUtc - explorerStallFrame.TimestampUtc).TotalSeconds);
                spikeNotes.Add($"约 {expSecAgo} 秒前探测到文件管理器响应阻塞（{explorerStallFrame.System.ExplorerHealth!.MaxResponseLatencyMs:F0} ms）。");
            }
        }

        var windowToEvaluate = trailing1s;
        var windowLabel = trailing1s.Count >= DiagnosticRuleEvaluator.RequiredWindowSamples
            ? "即时回放（最近连续 10 秒窗口）"
            : "即时回放（过去 60 秒缓冲）";

        var findings = _evaluator.EvaluateWindow(windowToEvaluate, windowLabel, probeResult, disconnectedDrives);
        var needsLive = trailing1s.Count < DiagnosticRuleEvaluator.RequiredWindowSamples;

        return new DiagnosticReport(
            Phase: DiagnosticPhase.InstantReplay,
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Valid1sSampleCount: trailing1s.Count,
            NeedsLiveVerification: needsLive,
            HistoricalSpikeNote: spikeNotes.Count > 0 ? string.Join("\n", spikeNotes) : null,
            Findings: findings,
            FileSystemProbe: probeResult,
            DisconnectedDrives: disconnectedDrives);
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

        var probeResult = _fileSystemProbe?.RunOnce();
        var disconnectedDrives = _networkDriveProbe?.DetectDisconnectedDrives();
        var findings = _evaluator.EvaluateWindow(snapshot, "实时复核（10 秒连续采样）", probeResult, disconnectedDrives);
        return new DiagnosticReport(
            Phase: DiagnosticPhase.LiveVerification,
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Valid1sSampleCount: snapshot.Count,
            NeedsLiveVerification: false,
            HistoricalSpikeNote: null,
            Findings: findings,
            FileSystemProbe: probeResult,
            DisconnectedDrives: disconnectedDrives);
    }
}
