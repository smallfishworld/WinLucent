using System.Diagnostics;
using WinLucent.Core.Diagnostics;
using WinLucent.Core.Telemetry;
using WinLucent.Platform.Windows.Diagnostics;
using Xunit;

namespace WinLucent.Tests.Diagnostics;

public sealed class DiagnosticsEngineTests
{
    private readonly DiagnosticRuleEvaluator _evaluator = new(currentSessionId: 1, currentProcessId: 9999);

    [Fact]
    public void SustainedSystemCpu_TriggersOn9Of10Frames_AndIgnores2Of10Spikes()
    {
        var procA = MakeProcess(200, "VideoEncoder", "encoder.exe", cpu: 32.0, isForeground: true, hwnd: 100);

        var highFrames = Enumerable.Range(0, 10)
            .Select(i => MakeFrame(i + 1, cpu: i == 5 ? 78.0 : 90.0, procs: [procA]))
            .ToList();

        var findings = _evaluator.EvaluateWindow(highFrames, "test");
        var cpuFinding = Assert.Single(findings, f => f.RuleId == DiagnosticRuleId.SustainedSystemCpu);
        Assert.Equal(DiagnosticSeverity.Critical, cpuFinding.Severity);
        Assert.Contains(cpuFinding.Culprits, c => c.Pid == 200);

        // 仅 2 帧达到 90% 时不触发
        var transientFrames = Enumerable.Range(0, 10)
            .Select(i => MakeFrame(i + 1, cpu: i < 2 ? 90.0 : 20.0, procs: [procA]))
            .ToList();

        var transientFindings = _evaluator.EvaluateWindow(transientFrames, "test");
        Assert.DoesNotContain(transientFindings, f => f.RuleId == DiagnosticRuleId.SustainedSystemCpu);
        Assert.Contains(transientFindings, f => f.RuleId == DiagnosticRuleId.NoAnomaly);
    }

    [Fact]
    public void BackgroundSingleCoreSpin_Detects16CoreBackgroundSpin_AndExcludesForeground()
    {
        // 16 核设备，单核满载约 6.25%，0.9 核阈值 = 5.625%
        var bgSpin = MakeProcess(300, "RunawayIndexer", "indexer.exe", cpu: 6.2, isForeground: false, hwnd: 500);
        var fgApp = MakeProcess(400, "Game", "game.exe", cpu: 6.2, isForeground: true, hwnd: 600);

        var frames = Enumerable.Range(0, 10)
            .Select(i => MakeFrame(i + 1, cpu: 12.0, logicalCores: 16, foregroundPid: 400, procs: [bgSpin, fgApp]))
            .ToList();

        var findings = _evaluator.EvaluateWindow(frames, "test");
        var spin = Assert.Single(findings, f => f.RuleId == DiagnosticRuleId.BackgroundSingleCoreSpin);
        Assert.Single(spin.Culprits);
        Assert.Equal(300, spin.Culprits[0].Pid);
        Assert.True(spin.Culprits[0].CanGracefulClose);
    }

    [Fact]
    public void MemoryRules_DistinguishHealthyCacheFromSwapPressure_AndDetectCommitLimit()
    {
        // 场景 A：可用物理内存 7% 但缺页率仅 4/s -> 正常缓存，不误报
        var cacheFrames = Enumerable.Range(0, 10)
            .Select(i => MakeFrame(i + 1, availMemPct: 7.0, commitPct: 65.0, pagesInput: 4.0, pageReads: 1.0))
            .ToList();

        var cacheFindings = _evaluator.EvaluateWindow(cacheFrames, "test");
        Assert.DoesNotContain(cacheFindings, f => f.RuleId == DiagnosticRuleId.MemorySwapPressure);
        Assert.Contains(cacheFindings, f => f.RuleId == DiagnosticRuleId.MemoryHealthyCache);

        // 场景 B：可用物理内存 14% 但提交内存 93% -> 独立触发提交上限告急
        var commitFrames = Enumerable.Range(0, 10)
            .Select(i => MakeFrame(i + 1, availMemPct: 14.0, commitPct: i == 0 ? 85.0 : 93.0, pagesInput: 2.0, pageReads: 1.0))
            .ToList();

        var commitFindings = _evaluator.EvaluateWindow(commitFrames, "test");
        Assert.Contains(commitFindings, f => f.RuleId == DiagnosticRuleId.CommitLimitCritical);
    }

    [Fact]
    public void InstantReplay_ReportsHistoricalSpikeWhenLoadSubsided()
    {
        var buffer = new TelemetryRingBuffer(120);
        var now = DateTimeOffset.UtcNow;

        for (var i = 0; i < 40; i++)
        {
            var isSpike = i is >= 10 and <= 15;
            var ts = now.AddSeconds(-(40 - i));
            buffer.Add(MakeFrame(i + 1, cpu: isSpike ? 92.0 : 12.0, timestamp: ts));
        }

        var coordinator = new TwoStageDiagnosticsCoordinator(_evaluator);
        var report = coordinator.RunInstantReplay(buffer);

        Assert.Equal(DiagnosticPhase.InstantReplay, report.Phase);
        Assert.False(report.NeedsLiveVerification);
        Assert.NotNull(report.HistoricalSpikeNote);
        Assert.Contains("峰值", report.HistoricalSpikeNote);
    }

    [Fact]
    public void ProcessCloseGuard_BlocksProtectedAndSystemProcesses()
    {
        var explorer = MakeProcess(1000, "Windows Explorer", "explorer.exe", cpu: 20, isForeground: false, hwnd: 111);
        var defender = MakeProcess(1001, "Defender", "MsMpEng.exe", cpu: 20, isForeground: false, hwnd: 112);
        var crossSession = MakeProcess(1002, "Service", "svc.exe", cpu: 20, isForeground: false, hwnd: 113, sessionId: 0);
        var self = MakeProcess(9999, "WinLucent", "WinLucent.exe", cpu: 1, isForeground: true, hwnd: 114);
        var normal = MakeProcess(1003, "Notepad", "notepad.exe", cpu: 20, isForeground: false, hwnd: 115);

        Assert.False(ProcessCloseGuard.Evaluate(explorer, 1, 9999).CanClose);
        Assert.False(ProcessCloseGuard.Evaluate(defender, 1, 9999).CanClose);
        Assert.False(ProcessCloseGuard.Evaluate(crossSession, 1, 9999).CanClose);
        Assert.False(ProcessCloseGuard.Evaluate(self, 1, 9999).CanClose);
        Assert.True(ProcessCloseGuard.Evaluate(normal, 1, 9999).CanClose);
    }

    [Fact]
    public void DiskIoStutter_DetectsHighLatencyAndAttributesTopIoProcess()
    {
        var heavyIo = MakeProcess(501, "SearchIndexer", "SearchIndexer.exe", cpu: 3.0, isForeground: false, hwnd: 0, diskWriteBytes: 4_000_000, ioOps: 1200);
        var idleProc = MakeProcess(502, "IdleApp", "idle.exe", cpu: 1.0, isForeground: false, hwnd: 700);

        var frames = Enumerable.Range(0, 10)
            .Select(i => MakeFrame(i + 1, diskLatencyMs: i < 4 ? 68.0 : 12.0, diskQueue: i < 4 ? 3.5 : 0.2, procs: [heavyIo, idleProc]))
            .ToList();

        var findings = _evaluator.EvaluateWindow(frames, "io-test");
        var stutter = Assert.Single(findings, f => f.RuleId == DiagnosticRuleId.DiskIoStutter);
        Assert.Equal(DiagnosticSeverity.Critical, stutter.Severity);
        Assert.NotEmpty(stutter.Culprits);
        Assert.Equal(501, stutter.Culprits[0].Pid);
        Assert.True(stutter.Culprits[0].AverageIoOpsPerSec >= 1000);
    }

    [Fact]
    public void ExplorerUiStall_DistinguishesShellBlockFromDiskCongestion()
    {
        var hungExplorer = new ExplorerHealthSnapshot(IsRunning: true, OpenExplorerWindowCount: 2, IsAnyWindowHung: true, MaxResponseLatencyMs: 250.0);
        var normalExplorer = new ExplorerHealthSnapshot(IsRunning: true, OpenExplorerWindowCount: 2, IsAnyWindowHung: false, MaxResponseLatencyMs: 4.0);

        // 磁盘非常空闲 (3ms)，但 Explorer 无响应 -> 应准确指出“非磁盘硬件瓶颈”
        var frames = Enumerable.Range(0, 10)
            .Select(i => MakeFrame(i + 1, diskLatencyMs: 3.0, diskQueue: 0.1, explorerHealth: i < 3 ? hungExplorer : normalExplorer))
            .ToList();

        var findings = _evaluator.EvaluateWindow(frames, "explorer-test");
        var stall = Assert.Single(findings, f => f.RuleId == DiagnosticRuleId.ExplorerUiBlocked);
        Assert.Contains("非磁盘硬件瓶颈", stall.Title);
        Assert.Contains("Shell 扩展", stall.Recommendation);
    }

    [Fact]
    public void InstantReplay_CapturesHistoricalDiskLatencySpikeAfterSubsided()
    {
        var buffer = new TelemetryRingBuffer(120);
        var now = DateTimeOffset.UtcNow;
        var heavyIo = MakeProcess(601, "CloudSync", "sync.exe", cpu: 2.0, isForeground: false, hwnd: 800, diskReadBytes: 8_000_000, ioOps: 900);

        for (var i = 0; i < 30; i++)
        {
            var isSpike = i is >= 8 and <= 10;
            buffer.Add(MakeFrame(
                i + 1,
                diskLatencyMs: isSpike ? 95.0 : 2.0,
                diskQueue: isSpike ? 4.0 : 0.1,
                procs: isSpike ? [heavyIo] : [],
                timestamp: now.AddSeconds(-(30 - i))));
        }

        var coordinator = new TwoStageDiagnosticsCoordinator(_evaluator);
        var report = coordinator.RunInstantReplay(buffer);

        Assert.NotNull(report.HistoricalSpikeNote);
        Assert.Contains("磁盘高延迟峰值", report.HistoricalSpikeNote);
        Assert.Contains("CloudSync", report.HistoricalSpikeNote);
    }

    [Fact]
    public void IoPriorityGuard_AllowsHeadlessUserWorker_AndBlocksProtectedProcesses()
    {
        var bgWorker = MakeProcess(701, "SyncWorker", "sync-worker.exe", cpu: 4, isForeground: false, hwnd: 0, sessionId: 1);
        var explorer = MakeProcess(702, "Explorer", "explorer.exe", cpu: 4, isForeground: false, hwnd: 10, sessionId: 1);
        var crossSession = MakeProcess(703, "SearchIndexer", "SearchIndexer.exe", cpu: 4, isForeground: false, hwnd: 0, sessionId: 0);

        Assert.True(ProcessCloseGuard.EvaluateIoPriorityThrottle(bgWorker, 1, 9999).CanLower);
        Assert.False(ProcessCloseGuard.EvaluateIoPriorityThrottle(explorer, 1, 9999).CanLower);
        Assert.False(ProcessCloseGuard.EvaluateIoPriorityThrottle(crossSession, 1, 9999).CanLower);
    }

    [Fact]
    public void DisconnectedNetworkDrive_EmitsWarningFinding()
    {
        var frames = Enumerable.Range(0, 10).Select(i => MakeFrame(i + 1)).ToList();
        var disconnected = new List<DisconnectedDriveInfo>
        {
            new("Z:", @"\\192.168.99.99\archive", "连接超时")
        };

        var findings = _evaluator.EvaluateWindow(frames, "net-test", disconnectedDrives: disconnected);
        var finding = Assert.Single(findings, f => f.RuleId == DiagnosticRuleId.DisconnectedNetworkDrive);
        Assert.Equal(DiagnosticSeverity.Warning, finding.Severity);
        Assert.Contains("Z:", finding.EvidenceSummary);
    }

    [Fact]
    public void WindowsProcessActionService_LowersAndRestoresIoPriorityAsStandardUser()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var child = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c ping -n 6 127.0.0.1 >nul",
            CreateNoWindow = true,
            UseShellExecute = false
        });
        Assert.NotNull(child);

        try
        {
            var svc = new WindowsProcessActionService();
            var lower = svc.SetProcessIoPriority(child!.Id, expectedCreateTimeTicks: 0, WindowsProcessActionService.IoPriorityVeryLow);
            Assert.True(lower.Succeeded, lower.Message);
            Assert.Equal(WindowsProcessActionService.IoPriorityVeryLow, lower.AppliedPriority);

            var restore = svc.SetProcessIoPriority(child.Id, expectedCreateTimeTicks: 0, lower.PreviousPriority);
            Assert.True(restore.Succeeded, restore.Message);
            Assert.Equal(lower.PreviousPriority, restore.AppliedPriority);
        }
        finally
        {
            if (!child!.HasExited)
            {
                child.Kill();
            }
        }
    }

    private static ProcessSample MakeProcess(
        int pid,
        string display,
        string exeName,
        double cpu,
        bool isForeground,
        nint hwnd,
        uint sessionId = 1,
        double diskReadBytes = 0,
        double diskWriteBytes = 0,
        double ioOps = 0) =>
        new(
            Pid: pid,
            ParentPid: 1,
            SessionId: sessionId,
            CreateTimeTicks: pid * 100L,
            ProcessName: exeName,
            DisplayName: display,
            ExecutablePath: $@"C:\Apps\{exeName}",
            IsProtected: false,
            IsForeground: isForeground,
            Category: isForeground ? ProcessCategory.ForegroundApp : ProcessCategory.BackgroundProcess,
            CpuPercent: cpu,
            PrivateWorkingSetBytes: 128UL * 1024 * 1024,
            DiskReadBytesPerSec: diskReadBytes,
            DiskWriteBytesPerSec: diskWriteBytes,
            MainWindowHandle: hwnd,
            IoOpsPerSec: ioOps);

    private static TelemetryFrame MakeFrame(
        long seq,
        double cpu = 15.0,
        int logicalCores = 8,
        double availMemPct = 40.0,
        double commitPct = 50.0,
        double pagesInput = 2.0,
        double pageReads = 1.0,
        ulong driveFreeGiB = 50,
        int foregroundPid = 1,
        IReadOnlyList<ProcessSample>? procs = null,
        DateTimeOffset? timestamp = null,
        double diskLatencyMs = 2.0,
        double diskQueue = 0.1,
        double diskActivePct = 5.0,
        ExplorerHealthSnapshot? explorerHealth = null)
    {
        const ulong totalMem = 16UL * 1024 * 1024 * 1024;
        const ulong commitLimit = 24UL * 1024 * 1024 * 1024;
        var list = procs ?? Array.Empty<ProcessSample>();

        return new TelemetryFrame(
            SequenceId: seq,
            TimestampUtc: timestamp ?? DateTimeOffset.UtcNow.AddSeconds(seq),
            MonotonicTimestamp: seq * 1000,
            ElapsedMs: 1000.0,
            Mode: SamplingMode.Foreground1s,
            System: new SystemMetricsSnapshot(
                CpuUsagePercent: cpu,
                LogicalProcessorCount: logicalCores,
                AvailablePhysicalBytes: (ulong)(totalMem * (availMemPct / 100.0)),
                TotalPhysicalBytes: totalMem,
                CommitTotalBytes: (ulong)(commitLimit * (commitPct / 100.0)),
                CommitLimitBytes: commitLimit,
                PagesInputPerSec: MetricValue<double>.Available(pagesInput),
                PageReadsPerSec: MetricValue<double>.Available(pageReads),
                SystemDriveName: @"C:\",
                SystemDriveFreeBytes: driveFreeGiB * 1024UL * 1024 * 1024,
                SystemDriveTotalBytes: 256UL * 1024 * 1024 * 1024,
                SystemDriveReadBytesPerSec: MetricValue<double>.Available(1024),
                SystemDriveWriteBytesPerSec: MetricValue<double>.Available(1024),
                SystemDriveAvgLatencyMs: MetricValue<double>.Available(diskLatencyMs),
                SystemDriveQueueLength: MetricValue<double>.Available(diskQueue),
                SystemDriveActivePercent: MetricValue<double>.Available(diskActivePct),
                TotalDiskAvgLatencyMs: MetricValue<double>.Available(diskLatencyMs),
                TotalDiskQueueLength: MetricValue<double>.Available(diskQueue),
                ExplorerHealth: explorerHealth ?? new ExplorerHealthSnapshot(true, 1, false, 3.0)),
            ForegroundPid: foregroundPid,
            Processes: list,
            AppGroups: ProcessAggregator.GroupByApplication(list));
    }
}
