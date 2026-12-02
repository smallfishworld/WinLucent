using WinLucent.Core.Telemetry;

namespace WinLucent.Core.Diagnostics;

/// <summary>
/// 基于实测采样证据的性能听诊判定引擎（8/10 分位防抖规则）。
/// </summary>
public sealed class DiagnosticRuleEvaluator
{
    public const int RequiredWindowSamples = 10;
    public const int QuorumFrames = 8;
    public const double SystemCpuHighThresholdPercent = 80.0;
    public const double SingleCoreFractionThreshold = 0.90;
    public const double LowAvailableMemoryThresholdPercent = 10.0;
    public const double PagesInputThresholdPerSec = 50.0;
    public const double PageReadsThresholdPerSec = 20.0;
    public const double CommitCriticalThresholdPercent = 90.0;
    public const double DiskLatencyWarningMs = 25.0;
    public const double DiskLatencySevereMs = 50.0;
    public const double DiskQueueCongestionThreshold = 2.0;
    public const double DiskActiveHighPercent = 80.0;
    public const double BackgroundHighIopsThreshold = 500.0;
    public const double ExplorerSlowResponseMs = 150.0;
    public const double ProbeSyncWriteSlowMs = 80.0;
    public const double ProbeDirEnumSlowMs = 150.0;
    public const ulong SystemDriveLowFreeBytes = 10UL * 1024 * 1024 * 1024; // 10 GiB
    public const double SystemDriveLowFreePercent = 5.0;

    private readonly uint _currentSessionId;
    private readonly int _currentProcessId;

    public DiagnosticRuleEvaluator(uint currentSessionId, int currentProcessId)
    {
        _currentSessionId = currentSessionId;
        _currentProcessId = currentProcessId;
    }

    public IReadOnlyList<DiagnosticFinding> EvaluateWindow(
        IReadOnlyList<TelemetryFrame> windowFrames,
        string windowLabel,
        FileSystemProbeResult? probeResult = null,
        IReadOnlyList<DisconnectedDriveInfo>? disconnectedDrives = null)
    {
        var findings = new List<DiagnosticFinding>();
        if (windowFrames.Count == 0)
        {
            EvaluateFileSystemProbe(probeResult, windowLabel, findings);
            EvaluateDisconnectedDrives(disconnectedDrives, windowLabel, findings);
            findings.Add(new DiagnosticFinding(
                DiagnosticRuleId.InsufficientSamples,
                DiagnosticSeverity.InsufficientData,
                "数据不足",
                "尚未采集到任何系统采样帧。",
                windowLabel,
                "需要至少 10 个连续有效 1 秒采样间隔",
                "请保持窗口在前台运行 10 秒后重新听诊。",
                DiagnosticSuggestedAction.None,
                Array.Empty<DiagnosticProcessEvidence>()));
            return findings;
        }

        // 系统卷空间、文件系统微探针与失效网络盘只需当前快照即可判定
        EvaluateSystemDriveSpace(windowFrames[^1], windowLabel, findings);
        EvaluateFileSystemProbe(probeResult, windowLabel, findings);
        EvaluateDisconnectedDrives(disconnectedDrives, windowLabel, findings);

        if (windowFrames.Count < RequiredWindowSamples)
        {
            findings.Add(new DiagnosticFinding(
                DiagnosticRuleId.InsufficientSamples,
                DiagnosticSeverity.InsufficientData,
                "数据不足（连续 1 秒样本未满 10 个）",
                $"当前仅有 {windowFrames.Count}/{RequiredWindowSamples} 个连续有效 1 秒采样间隔。",
                windowLabel,
                "连续 10 个 0.75~1.25 秒前台有效采样间隔",
                "请点击「实时复核 10 秒」采集完整连续样本。",
                DiagnosticSuggestedAction.None,
                Array.Empty<DiagnosticProcessEvidence>()));
            return findings;
        }

        var evalSlice = windowFrames.Count == RequiredWindowSamples
            ? windowFrames
            : windowFrames.Skip(windowFrames.Count - RequiredWindowSamples).ToList();

        var systemCpuTriggered = EvaluateSystemCpu(evalSlice, windowLabel, findings);
        if (!systemCpuTriggered)
        {
            EvaluateBackgroundSingleCoreSpin(evalSlice, windowLabel, findings);
        }

        EvaluateMemoryAndSwap(evalSlice, windowLabel, findings);
        EvaluateCommitLimit(evalSlice, windowLabel, findings);

        var diskStutterTriggered = EvaluateDiskIoStutter(evalSlice, windowLabel, findings);
        if (!diskStutterTriggered)
        {
            EvaluateHighIopsBackgroundStorm(evalSlice, windowLabel, findings);
        }
        EvaluateExplorerUiStall(evalSlice, windowLabel, findings);

        var hasWarningOrCritical = findings.Any(f => f.Severity is DiagnosticSeverity.Warning or DiagnosticSeverity.Critical);
        if (!hasWarningOrCritical)
        {
            var avgCpu = evalSlice.Average(f => f.System.CpuUsagePercent);
            var avgAvailMem = evalSlice.Average(f => f.System.AvailablePhysicalPercent);
            var latencySamples = evalSlice.Where(f => f.System.EffectiveDiskLatencyMs.IsAvailable).Select(f => f.System.EffectiveDiskLatencyMs.Value).ToList();
            var latencyText = latencySamples.Count > 0 ? $"，平均磁盘延迟 {latencySamples.Average():F1} ms" : string.Empty;
            findings.Add(new DiagnosticFinding(
                DiagnosticRuleId.NoAnomaly,
                DiagnosticSeverity.Info,
                "未检测到性能或 I/O 异常",
                $"窗口内平均 CPU {avgCpu:F1}%，可用物理内存 {avgAvailMem:F1}%{latencyText}，各项指标正常。",
                windowLabel,
                "所有 CPU / 内存 / I/O 延迟与文件管理器响应规则均未触发",
                "当前系统与磁盘响应正常。",
                DiagnosticSuggestedAction.None,
                Array.Empty<DiagnosticProcessEvidence>()));
        }

        return findings;
    }

    private bool EvaluateSystemCpu(
        IReadOnlyList<TelemetryFrame> frames,
        string windowLabel,
        List<DiagnosticFinding> findings)
    {
        var highCount = frames.Count(f => f.System.CpuUsagePercent >= SystemCpuHighThresholdPercent);
        if (highCount < QuorumFrames)
        {
            return false;
        }

        var avgCpu = frames.Average(f => f.System.CpuUsagePercent);
        var maxCpu = frames.Max(f => f.System.CpuUsagePercent);
        var logicalCores = Math.Max(1, frames[^1].System.LogicalProcessorCount);

        var culprits = AggregateTopCpuProcesses(frames, logicalCores)
            .Where(p => p.AverageCpuPercent >= 15.0)
            .Take(5)
            .ToList();

        findings.Add(new DiagnosticFinding(
            DiagnosticRuleId.SustainedSystemCpu,
            DiagnosticSeverity.Critical,
            "持续整机 CPU 高负载",
            $"10 个间隔中有 {highCount} 个达到 ≥ 80%（平均 {avgCpu:F1}%，峰值 {maxCpu:F1}%）。",
            windowLabel,
            "10 个连续有效 1 秒间隔中至少 8 个整机 CPU ≥ 80%",
            "请查看下方平均占用 ≥ 15% 的主要应用，确认是否正在编译、渲染或异常循环；普通应用可通过温和关闭窗口释放负载。",
            culprits.Any(c => c.CanGracefulClose) ? DiagnosticSuggestedAction.GracefulCloseProcess : DiagnosticSuggestedAction.None,
            culprits));

        return true;
    }

    private void EvaluateBackgroundSingleCoreSpin(
        IReadOnlyList<TelemetryFrame> frames,
        string windowLabel,
        List<DiagnosticFinding> findings)
    {
        var logicalCores = Math.Max(1, frames[^1].System.LogicalProcessorCount);
        var singleCoreThresholdPercent = (100.0 / logicalCores) * SingleCoreFractionThreshold;

        // 按 (Pid, CreateTimeTicks) 统计非前台焦点进程高占用帧数
        var hitCounts = new Dictionary<(int Pid, long CreateTime), List<ProcessSample>>();
        foreach (var frame in frames)
        {
            var fgGroupKey = frame.AppGroups.FirstOrDefault(g => g.Category == ProcessCategory.ForegroundApp)?.GroupKey;

            foreach (var proc in frame.Processes)
            {
                if (proc.IsForeground || proc.Pid == frame.ForegroundPid)
                {
                    continue;
                }

                if (fgGroupKey is not null &&
                    !string.IsNullOrEmpty(proc.ExecutablePath) &&
                    string.Equals(proc.ExecutablePath, fgGroupKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (proc.CpuPercent >= singleCoreThresholdPercent)
                {
                    var key = (proc.Pid, proc.CreateTimeTicks);
                    if (!hitCounts.TryGetValue(key, out var list))
                    {
                        list = [];
                        hitCounts[key] = list;
                    }
                    list.Add(proc);
                }
            }
        }

        var offenders = new List<DiagnosticProcessEvidence>();
        foreach (var (_, samples) in hitCounts)
        {
            if (samples.Count < QuorumFrames)
            {
                continue;
            }

            var latest = samples[^1];
            var avgCpu = samples.Average(s => s.CpuPercent);
            var equivCores = avgCpu / (100.0 / logicalCores);
            var (canClose, reason) = ProcessCloseGuard.Evaluate(latest, _currentSessionId, _currentProcessId);
            var (canLowerIo, ioBlockReason) = ProcessCloseGuard.EvaluateIoPriorityThrottle(latest, _currentSessionId, _currentProcessId);

            offenders.Add(new DiagnosticProcessEvidence(
                latest.Pid,
                latest.DisplayName,
                latest.ProcessName,
                latest.ExecutablePath,
                avgCpu,
                equivCores,
                latest.PrivateWorkingSetBytes,
                latest.MainWindowHandle,
                canClose,
                reason,
                AverageDiskBytesPerSec: latest.DiskReadBytesPerSec + latest.DiskWriteBytesPerSec,
                AverageIoOpsPerSec: latest.IoOpsPerSec,
                CreateTimeTicks: latest.CreateTimeTicks,
                CanLowerIoPriority: canLowerIo,
                IoPriorityBlockReason: ioBlockReason));
        }

        if (offenders.Count == 0)
        {
            return;
        }

        offenders.Sort((a, b) => b.AverageCpuPercent.CompareTo(a.AverageCpuPercent));
        var top = offenders[0];

        findings.Add(new DiagnosticFinding(
            DiagnosticRuleId.BackgroundSingleCoreSpin,
            DiagnosticSeverity.Warning,
            "后台单进程持续高占用",
            $"后台进程 {top.DisplayName} (PID {top.Pid}) 持续满载约 {top.EquivalentLogicalCores:F1} 个逻辑核（占整机 {top.AverageCpuPercent:F1}%），易导致风扇啸叫与电池发热耗电。",
            windowLabel,
            $"非前台焦点进程在至少 8/10 间隔内持续占用 ≥ 0.9 个逻辑处理器（当前设备阈值 ≥ {singleCoreThresholdPercent:F1}%）",
            top.CanGracefulClose
                ? "如该应用当前无需后台运算，可尝试温和请求关闭其窗口，或打开所在位置排查。"
                : $"该进程受系统保护（{top.CloseBlockReason}），建议结合官方组件状态排查。",
            top.CanGracefulClose ? DiagnosticSuggestedAction.GracefulCloseProcess : DiagnosticSuggestedAction.None,
            offenders.Take(5).ToList()));
    }

    private void EvaluateMemoryAndSwap(
        IReadOnlyList<TelemetryFrame> frames,
        string windowLabel,
        List<DiagnosticFinding> findings)
    {
        var lowMemFrames = frames.Count(f => f.System.AvailablePhysicalPercent < LowAvailableMemoryThresholdPercent);
        if (lowMemFrames < QuorumFrames)
        {
            return;
        }

        var avgAvailPercent = frames.Average(f => f.System.AvailablePhysicalPercent);
        var pagesInputAvail = frames.Where(f => f.System.PagesInputPerSec.IsAvailable).Select(f => f.System.PagesInputPerSec.Value).ToList();
        var pageReadsAvail = frames.Where(f => f.System.PageReadsPerSec.IsAvailable).Select(f => f.System.PageReadsPerSec.Value).ToList();

        if (pagesInputAvail.Count == 0 && pageReadsAvail.Count == 0)
        {
            findings.Add(new DiagnosticFinding(
                DiagnosticRuleId.InsufficientSamples,
                DiagnosticSeverity.InsufficientData,
                "物理内存偏紧（缺页计数器不可用）",
                $"10 个间隔中有 {lowMemFrames} 个可用物理内存低于 10%（平均 {avgAvailPercent:F1}%），但系统缺页性能计数器不可用，无法确认是否存在磁盘交换抖动。",
                windowLabel,
                "可用物理内存 < 10% 需结合 Pages Input/sec 或 Page Reads/sec 交叉判定",
                "请结合下方提交内存占比与进程私有工作集判断是否需要关闭大型应用。",
                DiagnosticSuggestedAction.None,
                AggregateTopMemoryProcesses(frames).Take(5).ToList()));
            return;
        }

        var avgPagesInput = pagesInputAvail.Count > 0 ? pagesInputAvail.Average() : 0.0;
        var avgPageReads = pageReadsAvail.Count > 0 ? pageReadsAvail.Average() : 0.0;

        if ((pagesInputAvail.Count > 0 && avgPagesInput >= PagesInputThresholdPerSec) ||
            (pageReadsAvail.Count > 0 && avgPageReads >= PageReadsThresholdPerSec))
        {
            findings.Add(new DiagnosticFinding(
                DiagnosticRuleId.MemorySwapPressure,
                DiagnosticSeverity.Critical,
                "疑似物理内存交换压力",
                $"10 个间隔中有 {lowMemFrames} 个可用物理内存低于 10%（平均 {avgAvailPercent:F1}%），且伴随高硬缺页读取（Pages Input/sec 平均 {avgPagesInput:F1}，Page Reads/sec 平均 {avgPageReads:F1}）。",
                windowLabel,
                "至少 8/10 间隔可用物理内存 < 10%，且 Pages Input/sec ≥ 50 或 Page Reads/sec ≥ 20",
                "系统正在频繁从页面文件换入数据，建议关闭不再使用的高内存桌面应用或浏览器标签页。",
                DiagnosticSuggestedAction.GracefulCloseProcess,
                AggregateTopMemoryProcesses(frames).Take(5).ToList()));
        }
        else
        {
            findings.Add(new DiagnosticFinding(
                DiagnosticRuleId.MemoryHealthyCache,
                DiagnosticSeverity.Info,
                "系统内存正用于高速缓存，当前无交换抖动",
                $"平均可用物理内存为 {avgAvailPercent:F1}%，但窗口内硬缺页速率较低（Pages Input/sec 平均 {avgPagesInput:F1}，Page Reads/sec 平均 {avgPageReads:F1}）。",
                windowLabel,
                "可用物理内存 < 10% 但硬缺页率低于压力阈值",
                "这是 Windows 正常利用空闲内存做文件缓存的表现，无需强行清理工作集。",
                DiagnosticSuggestedAction.None,
                Array.Empty<DiagnosticProcessEvidence>()));
        }
    }

    private void EvaluateCommitLimit(
        IReadOnlyList<TelemetryFrame> frames,
        string windowLabel,
        List<DiagnosticFinding> findings)
    {
        var highCommitFrames = frames.Count(f => f.System.CommitUsagePercent >= CommitCriticalThresholdPercent);
        if (highCommitFrames < QuorumFrames)
        {
            return;
        }

        var avgCommitPct = frames.Average(f => f.System.CommitUsagePercent);
        var latest = frames[^1].System;
        var totalGiB = latest.CommitTotalBytes / (1024.0 * 1024 * 1024);
        var limitGiB = latest.CommitLimitBytes / (1024.0 * 1024 * 1024);

        findings.Add(new DiagnosticFinding(
            DiagnosticRuleId.CommitLimitCritical,
            DiagnosticSeverity.Critical,
            "虚拟内存提交上限告急",
            $"10 个间隔中有 {highCommitFrames} 个已提交内存占比 ≥ 90%（平均 {avgCommitPct:F1}%，当前 {totalGiB:F1} / {limitGiB:F1} GiB）。",
            windowLabel,
            "至少 8/10 间隔 Commit Charge / Commit Limit ≥ 90%",
            "请立即保存当前文档以防程序因内存分配失败闪退，并关闭占用私有内存最高的应用。",
            DiagnosticSuggestedAction.GracefulCloseProcess,
            AggregateTopMemoryProcesses(frames).Take(5).ToList()));
    }

    private static void EvaluateSystemDriveSpace(
        TelemetryFrame latestFrame,
        string windowLabel,
        List<DiagnosticFinding> findings)
    {
        var sys = latestFrame.System;
        if (sys.SystemDriveTotalBytes == 0)
        {
            return;
        }

        if (sys.SystemDriveFreeBytes < SystemDriveLowFreeBytes || sys.SystemDriveFreePercent < SystemDriveLowFreePercent)
        {
            var freeGiB = sys.SystemDriveFreeBytes / (1024.0 * 1024 * 1024);
            var totalGiB = sys.SystemDriveTotalBytes / (1024.0 * 1024 * 1024);

            findings.Add(new DiagnosticFinding(
                DiagnosticRuleId.SystemDriveSpaceLow,
                DiagnosticSeverity.Warning,
                "系统卷空间告急",
                $"系统盘 {sys.SystemDriveName} 当前仅剩 {freeGiB:F2} GiB（占总容量 {totalGiB:F1} GiB 的 {sys.SystemDriveFreePercent:F1}%）。",
                windowLabel,
                "系统卷可用空间 < 10 GiB 或 < 总容量的 5%",
                "磁盘余量过低会影响页面文件扩展与文件写入性能，建议前往「空间清理」释放过期临时文件。",
                DiagnosticSuggestedAction.OpenCleanupPreview,
                Array.Empty<DiagnosticProcessEvidence>()));
        }
    }

    private bool EvaluateDiskIoStutter(
        IReadOnlyList<TelemetryFrame> frames,
        string windowLabel,
        List<DiagnosticFinding> findings)
    {
        var latencyFrames = frames.Where(f => f.System.EffectiveDiskLatencyMs.IsAvailable).ToList();
        if (latencyFrames.Count < 5)
        {
            return false;
        }

        var severeCount = latencyFrames.Count(f => f.System.EffectiveDiskLatencyMs.Value >= DiskLatencySevereMs);
        var congestedCount = latencyFrames.Count(f =>
        {
            var lat = f.System.EffectiveDiskLatencyMs.Value;
            var queueHigh = f.System.EffectiveDiskQueueLength.IsAvailable && f.System.EffectiveDiskQueueLength.Value >= DiskQueueCongestionThreshold;
            var activeHigh = f.System.SystemDriveActivePercent.IsAvailable && f.System.SystemDriveActivePercent.Value >= DiskActiveHighPercent;
            return lat >= DiskLatencyWarningMs && (queueHigh || activeHigh);
        });

        if (severeCount < 3 && congestedCount < 6)
        {
            return false;
        }

        var avgLat = latencyFrames.Average(f => f.System.EffectiveDiskLatencyMs.Value);
        var maxLat = latencyFrames.Max(f => f.System.EffectiveDiskLatencyMs.Value);
        var queueVals = frames.Where(f => f.System.EffectiveDiskQueueLength.IsAvailable).Select(f => f.System.EffectiveDiskQueueLength.Value).ToList();
        var avgQueue = queueVals.Count > 0 ? queueVals.Average() : 0.0;
        var culprits = AggregateTopIoProcesses(frames).Take(5).ToList();

        var severity = severeCount >= 3 || maxLat >= 100.0 ? DiagnosticSeverity.Critical : DiagnosticSeverity.Warning;
        findings.Add(new DiagnosticFinding(
            DiagnosticRuleId.DiskIoStutter,
            severity,
            "磁盘 I/O 拥堵（导致文件操作卡顿）",
            $"窗口内磁盘平均响应延迟 {avgLat:F1} ms（峰值 {maxLat:F1} ms），平均等待队列 {avgQueue:F1}，高延迟帧数 {Math.Max(severeCount, congestedCount)}/10。",
            windowLabel,
            "单次 I/O 延迟 ≥ 50 ms 持续 ≥ 3/10 帧，或延迟 ≥ 25 ms 且队列 ≥ 2 / 活跃度 ≥ 80% 达 6/10 帧",
            "请检查下方磁盘读写与 IOPS 最高的进程（常见原因：杀毒全盘扫描、搜索索引、云盘同步、大文件下载或慢速外接存储）。",
            culprits.Any(c => c.CanGracefulClose) ? DiagnosticSuggestedAction.GracefulCloseProcess : DiagnosticSuggestedAction.None,
            culprits));

        return true;
    }

    private void EvaluateHighIopsBackgroundStorm(
        IReadOnlyList<TelemetryFrame> frames,
        string windowLabel,
        List<DiagnosticFinding> findings)
    {
        var elevatedLatencyFrames = frames.Count(f =>
            f.System.EffectiveDiskLatencyMs.IsAvailable && f.System.EffectiveDiskLatencyMs.Value >= 15.0);
        if (elevatedLatencyFrames < 5)
        {
            return;
        }

        var topIo = AggregateTopIoProcesses(frames)
            .Where(p => p.AverageIoOpsPerSec >= BackgroundHighIopsThreshold)
            .Take(5)
            .ToList();

        if (topIo.Count == 0)
        {
            return;
        }

        var top = topIo[0];
        findings.Add(new DiagnosticFinding(
            DiagnosticRuleId.HighIopsBackgroundStorm,
            DiagnosticSeverity.Warning,
            "后台高频小文件读写（高 IOPS）",
            $"进程 {top.DisplayName} (PID {top.Pid}) 持续发起约 {top.AverageIoOpsPerSec:F0} 次/秒 I/O 操作，伴随磁盘延迟升高。",
            windowLabel,
            "磁盘延迟 ≥ 15 ms 达 5/10 帧且进程平均 IOPS ≥ 500 次/秒",
            "大量随机小文件读写会明显拖慢文件管理器目录加载，建议暂停后台扫描、索引或云同步任务。",
            top.CanGracefulClose ? DiagnosticSuggestedAction.GracefulCloseProcess : DiagnosticSuggestedAction.None,
            topIo));
    }

    private void EvaluateExplorerUiStall(
        IReadOnlyList<TelemetryFrame> frames,
        string windowLabel,
        List<DiagnosticFinding> findings)
    {
        var explorerSamples = frames.Where(f => f.System.ExplorerHealth is { IsRunning: true }).ToList();
        if (explorerSamples.Count == 0)
        {
            return;
        }

        var slowCount = explorerSamples.Count(f =>
            f.System.ExplorerHealth!.IsAnyWindowHung || f.System.ExplorerHealth.MaxResponseLatencyMs >= ExplorerSlowResponseMs);

        if (slowCount < 2)
        {
            return;
        }

        var maxRespMs = explorerSamples.Max(f => f.System.ExplorerHealth!.MaxResponseLatencyMs);
        var anyHung = explorerSamples.Any(f => f.System.ExplorerHealth!.IsAnyWindowHung);

        var diskLatencies = frames.Where(f => f.System.EffectiveDiskLatencyMs.IsAvailable).Select(f => f.System.EffectiveDiskLatencyMs.Value).ToList();
        var avgDiskLat = diskLatencies.Count > 0 ? diskLatencies.Average() : 0.0;
        var maxDiskLat = diskLatencies.Count > 0 ? diskLatencies.Max() : 0.0;
        var diskIsSlow = diskLatencies.Count > 0 && (avgDiskLat >= DiskLatencyWarningMs || maxDiskLat >= DiskLatencySevereMs);

        if (diskIsSlow)
        {
            findings.Add(new DiagnosticFinding(
                DiagnosticRuleId.ExplorerUiBlocked,
                DiagnosticSeverity.Warning,
                "文件管理器响应迟缓（受磁盘拥堵拖慢）",
                $"探测到文件管理器窗口 {slowCount}/10 次响应缓慢（峰值 {maxRespMs:F0} ms{(anyHung ? "，出现无响应" : string.Empty)}），同期磁盘延迟高达 {maxDiskLat:F1} ms。",
                windowLabel,
                "文件管理器窗口响应 ≥ 150 ms 或无响应，且同期存在高磁盘延迟",
                "主因为底层磁盘 I/O 拥堵，建议先处理下方占用磁盘最高的后台进程。",
                DiagnosticSuggestedAction.None,
                AggregateTopIoProcesses(frames).Take(5).ToList()));
        }
        else
        {
            findings.Add(new DiagnosticFinding(
                DiagnosticRuleId.ExplorerUiBlocked,
                DiagnosticSeverity.Warning,
                "文件管理器界面线程阻塞（非磁盘硬件瓶颈）",
                $"探测到文件管理器窗口 {slowCount}/10 次响应缓慢（峰值 {maxRespMs:F0} ms{(anyHung ? "，出现无响应" : string.Empty)}），但同期磁盘平均延迟仅 {avgDiskLat:F1} ms。",
                windowLabel,
                "文件管理器窗口响应 ≥ 150 ms 或无响应，且磁盘平均延迟 < 25 ms",
                "磁盘本身空闲，卡顿通常源于断开的网络映射盘/SMB 共享、第三方右键菜单 Shell 扩展或缩略图解码器阻塞；可先尝试安全重启文件管理器恢复响应。",
                DiagnosticSuggestedAction.RestartExplorer,
                Array.Empty<DiagnosticProcessEvidence>()));
        }
    }

    private static void EvaluateDisconnectedDrives(
        IReadOnlyList<DisconnectedDriveInfo>? disconnectedDrives,
        string windowLabel,
        List<DiagnosticFinding> findings)
    {
        if (disconnectedDrives is null || disconnectedDrives.Count == 0)
        {
            return;
        }

        var listText = string.Join("、", disconnectedDrives.Select(d => $"{d.DriveLetter} ({d.RemotePath})"));
        findings.Add(new DiagnosticFinding(
            DiagnosticRuleId.DisconnectedNetworkDrive,
            DiagnosticSeverity.Warning,
            "检测到已断开的网络映射驱动器",
            $"发现 {disconnectedDrives.Count} 个无法连通的持久化网络映射盘：{listText}。",
            windowLabel,
            "注册表 HKCU\\Network 存在映射盘且超时未响应",
            "失效的网络映射盘会导致打开「此电脑」、右键菜单或保存对话框时触发 SMB 超时卡顿 5~20 秒；建议在「此电脑」中断开不再使用的网络驱动器。",
            DiagnosticSuggestedAction.None,
            Array.Empty<DiagnosticProcessEvidence>()));
    }

    private static void EvaluateFileSystemProbe(
        FileSystemProbeResult? probeResult,
        string windowLabel,
        List<DiagnosticFinding> findings)
    {
        if (probeResult is not { Succeeded: true })
        {
            return;
        }

        if (probeResult.SyncWriteLatencyMs >= ProbeSyncWriteSlowMs || probeResult.DirectoryEnumLatencyMs >= ProbeDirEnumSlowMs)
        {
            findings.Add(new DiagnosticFinding(
                DiagnosticRuleId.FileSystemProbeSlow,
                DiagnosticSeverity.Warning,
                "文件系统实测响应偏慢",
                $"4 KiB 同步落盘耗时 {probeResult.SyncWriteLatencyMs:F1} ms，目录元数据枚举耗时 {probeResult.DirectoryEnumLatencyMs:F1} ms。",
                windowLabel,
                $"同步写入 ≥ {ProbeSyncWriteSlowMs:F0} ms 或目录枚举 ≥ {ProbeDirEnumSlowMs:F0} ms",
                "文件创建或目录打开响应显著偏慢，可能存在防病毒实时扫描拦截、磁盘队列拥堵或存储介质老化。",
                DiagnosticSuggestedAction.None,
                Array.Empty<DiagnosticProcessEvidence>()));
        }
    }

    private List<DiagnosticProcessEvidence> AggregateTopIoProcesses(IReadOnlyList<TelemetryFrame> frames)
    {
        var logicalCores = Math.Max(1, frames[^1].System.LogicalProcessorCount);
        var byKey = new Dictionary<(int Pid, long CreateTime), List<ProcessSample>>();
        foreach (var frame in frames)
        {
            foreach (var p in frame.Processes)
            {
                if (p.DiskReadBytesPerSec <= 0 && p.DiskWriteBytesPerSec <= 0 && p.IoOpsPerSec <= 0)
                {
                    continue;
                }
                var key = (p.Pid, p.CreateTimeTicks);
                if (!byKey.TryGetValue(key, out var list))
                {
                    list = [];
                    byKey[key] = list;
                }
                list.Add(p);
            }
        }

        var result = new List<DiagnosticProcessEvidence>(byKey.Count);
        foreach (var (_, list) in byKey)
        {
            var avgDiskBytes = list.Sum(s => s.DiskReadBytesPerSec + s.DiskWriteBytesPerSec) / frames.Count;
            var avgOps = list.Sum(s => s.IoOpsPerSec) / frames.Count;
            var avgCpu = list.Sum(s => s.CpuPercent) / frames.Count;
            var latest = list[^1];
            var (canClose, reason) = ProcessCloseGuard.Evaluate(latest, _currentSessionId, _currentProcessId);
            var (canLowerIo, ioBlockReason) = ProcessCloseGuard.EvaluateIoPriorityThrottle(latest, _currentSessionId, _currentProcessId);

            result.Add(new DiagnosticProcessEvidence(
                latest.Pid,
                latest.DisplayName,
                latest.ProcessName,
                latest.ExecutablePath,
                avgCpu,
                avgCpu / (100.0 / logicalCores),
                latest.PrivateWorkingSetBytes,
                latest.MainWindowHandle,
                canClose,
                reason,
                AverageDiskBytesPerSec: avgDiskBytes,
                AverageIoOpsPerSec: avgOps,
                CreateTimeTicks: latest.CreateTimeTicks,
                CanLowerIoPriority: canLowerIo,
                IoPriorityBlockReason: ioBlockReason));
        }

        // 综合字节速率与 IOPS 排序（1 IOPS 按 4 KiB 等效权重，避免漏掉高频小文件进程）
        result.Sort((a, b) =>
        {
            var scoreB = b.AverageDiskBytesPerSec + (b.AverageIoOpsPerSec * 4096.0);
            var scoreA = a.AverageDiskBytesPerSec + (a.AverageIoOpsPerSec * 4096.0);
            return scoreB.CompareTo(scoreA);
        });
        return result;
    }

    private List<DiagnosticProcessEvidence> AggregateTopCpuProcesses(IReadOnlyList<TelemetryFrame> frames, int logicalCores)
    {
        var byKey = new Dictionary<(int Pid, long CreateTime), List<ProcessSample>>();
        foreach (var frame in frames)
        {
            foreach (var p in frame.Processes)
            {
                var key = (p.Pid, p.CreateTimeTicks);
                if (!byKey.TryGetValue(key, out var list))
                {
                    list = [];
                    byKey[key] = list;
                }
                list.Add(p);
            }
        }

        var result = new List<DiagnosticProcessEvidence>(byKey.Count);
        foreach (var (_, list) in byKey)
        {
            var avgCpu = list.Sum(s => s.CpuPercent) / frames.Count;
            var latest = list[^1];
            var (canClose, reason) = ProcessCloseGuard.Evaluate(latest, _currentSessionId, _currentProcessId);
            var (canLowerIo, ioBlockReason) = ProcessCloseGuard.EvaluateIoPriorityThrottle(latest, _currentSessionId, _currentProcessId);
            result.Add(new DiagnosticProcessEvidence(
                latest.Pid,
                latest.DisplayName,
                latest.ProcessName,
                latest.ExecutablePath,
                avgCpu,
                avgCpu / (100.0 / logicalCores),
                latest.PrivateWorkingSetBytes,
                latest.MainWindowHandle,
                canClose,
                reason,
                AverageDiskBytesPerSec: latest.DiskReadBytesPerSec + latest.DiskWriteBytesPerSec,
                AverageIoOpsPerSec: latest.IoOpsPerSec,
                CreateTimeTicks: latest.CreateTimeTicks,
                CanLowerIoPriority: canLowerIo,
                IoPriorityBlockReason: ioBlockReason));
        }

        result.Sort((a, b) => b.AverageCpuPercent.CompareTo(a.AverageCpuPercent));
        return result;
    }

    private List<DiagnosticProcessEvidence> AggregateTopMemoryProcesses(IReadOnlyList<TelemetryFrame> frames)
    {
        var latestFrame = frames[^1];
        var logicalCores = Math.Max(1, latestFrame.System.LogicalProcessorCount);

        return latestFrame.Processes
            .OrderByDescending(p => p.PrivateWorkingSetBytes)
            .Take(8)
            .Select(p =>
            {
                var (canClose, reason) = ProcessCloseGuard.Evaluate(p, _currentSessionId, _currentProcessId);
                var (canLowerIo, ioBlockReason) = ProcessCloseGuard.EvaluateIoPriorityThrottle(p, _currentSessionId, _currentProcessId);
                return new DiagnosticProcessEvidence(
                    p.Pid,
                    p.DisplayName,
                    p.ProcessName,
                    p.ExecutablePath,
                    p.CpuPercent,
                    p.CpuPercent / (100.0 / logicalCores),
                    p.PrivateWorkingSetBytes,
                    p.MainWindowHandle,
                    canClose,
                    reason,
                    AverageDiskBytesPerSec: p.DiskReadBytesPerSec + p.DiskWriteBytesPerSec,
                    AverageIoOpsPerSec: p.IoOpsPerSec,
                    CreateTimeTicks: p.CreateTimeTicks,
                    CanLowerIoPriority: canLowerIo,
                    IoPriorityBlockReason: ioBlockReason);
            })
            .ToList();
    }
}
