using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using WinLucent.Core.Cleanup;
using WinLucent.Core.Diagnostics;
using WinLucent.Core.Journal;
using WinLucent.Core.Startup;
using WinLucent.Core.Telemetry;

namespace WinLucent.App.ViewModels;

public sealed class CleanupCategoryItemViewModel : ObservableObject
{
    private bool _isSelected;

    public CleanupCategoryScanSummary Summary { get; }

    public CleanupCategoryKind Kind => Summary.Kind;
    public string DisplayName => Summary.DisplayName;
    public string Description => Summary.Description;
    public long CandidateFileCount => Summary.CandidateFileCount;
    public string CandidateSizeText => $"{ByteFormatHelper.FormatBytes(Summary.CandidateTotalBytes)}（永久删除）";
    public string SkipSummaryText => Summary.SkippedByReason.Count == 0
        ? "无跳过项"
        : string.Join("；", Summary.SkippedByReason.Select(kv => $"{FormatSkipReason(kv.Key)}: {kv.Value}"));

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public CleanupCategoryItemViewModel(CleanupCategoryScanSummary summary)
    {
        Summary = summary;
        _isSelected = summary.DefaultSelected;
    }

    public static string FormatSkipReason(CleanupSkipReason reason) => reason switch
    {
        CleanupSkipReason.QuietPeriodNotMet => "未满静默期",
        CleanupSkipReason.ReparsePointSkipped => "重解析点跳过",
        CleanupSkipReason.MultipleHardLinks => "多硬链接跳过",
        CleanupSkipReason.InUseOrLocked => "正被程序占用",
        CleanupSkipReason.IdentityMismatch => "文件并发变更跳过",
        CleanupSkipReason.AccessDenied => "权限不足",
        _ => "其他跳过"
    };
}

public sealed class MainViewModel : ObservableObject
{
    private readonly TelemetrySamplerService _sampler;
    private readonly TwoStageDiagnosticsCoordinator _diagnostics;
    private readonly ICleanupService _cleanupService;
    private readonly IStartupManager _startupManager;
    private readonly IProcessActionService _processActionService;
    private readonly ActionCoordinator _actionCoordinator;
    private readonly Dispatcher _dispatcher;
    private readonly Func<ActionPreview, bool> _confirmPreviewCallback;
    private readonly Func<nint> _ownerHwndProvider;

    private CancellationTokenSource? _liveVerifyCts;
    private CleanupScanReport? _lastCleanupScan;

    private int _selectedTabIndex;
    private bool _isMinimized;
    private bool _isAppGroupedView = true;

    // 概览指标属性
    private string _cpuText = "--";
    private string _memoryText = "--";
    private string _commitText = "--";
    private string _pageFaultText = "--";
    private string _diskSpaceText = "--";
    private string _diskThroughputText = "--";
    private string _samplingStatusText = "正在初始化采样...";

    // 听诊属性
    private string _diagnosticsStatusText = "点击「性能听诊」即可零等待回放最近 60 秒采样证据。";
    private string? _historicalSpikeNote;
    private bool _isLiveVerifying;

    // 清理属性
    private string _cleanupStatusText = "点击「扫描可清理空间」检查当前用户目录内的安全可清理项目。";

    // 状态栏提示
    private string _bannerMessage = "就绪（标准用户权限运行，无 UAC 提权）";

    private IReadOnlyList<AppProcessGroup> _appGroups = Array.Empty<AppProcessGroup>();
    private IReadOnlyList<ProcessSample> _flatProcesses = Array.Empty<ProcessSample>();

    public IReadOnlyList<AppProcessGroup> AppGroups
    {
        get => _appGroups;
        private set => SetProperty(ref _appGroups, value);
    }

    public IReadOnlyList<ProcessSample> FlatProcesses
    {
        get => _flatProcesses;
        private set => SetProperty(ref _flatProcesses, value);
    }

    public ObservableCollection<DiagnosticFinding> DiagnosticFindings { get; } = [];
    public ObservableCollection<CleanupCategoryItemViewModel> CleanupCategories { get; } = [];
    public ObservableCollection<StartupItem> StartupItems { get; } = [];
    public ObservableCollection<ActionJournalRecord> HistoryRecords { get; } = [];

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set => SetProperty(ref _selectedTabIndex, value);
    }

    public bool IsAppGroupedView
    {
        get => _isAppGroupedView;
        set
        {
            if (SetProperty(ref _isAppGroupedView, value))
            {
                OnPropertyChanged(nameof(IsFlatProcessView));
                if (_sampler.RingBuffer.Latest is { } latest)
                {
                    ApplyFrameToUi(latest);
                }
            }
        }
    }

    public bool IsFlatProcessView => !IsAppGroupedView;

    public string CpuText { get => _cpuText; private set => SetProperty(ref _cpuText, value); }
    public string MemoryText { get => _memoryText; private set => SetProperty(ref _memoryText, value); }
    public string CommitText { get => _commitText; private set => SetProperty(ref _commitText, value); }
    public string PageFaultText { get => _pageFaultText; private set => SetProperty(ref _pageFaultText, value); }
    public string DiskSpaceText { get => _diskSpaceText; private set => SetProperty(ref _diskSpaceText, value); }
    public string DiskThroughputText { get => _diskThroughputText; private set => SetProperty(ref _diskThroughputText, value); }
    public string SamplingStatusText { get => _samplingStatusText; private set => SetProperty(ref _samplingStatusText, value); }

    public string DiagnosticsStatusText { get => _diagnosticsStatusText; private set => SetProperty(ref _diagnosticsStatusText, value); }
    public string? HistoricalSpikeNote { get => _historicalSpikeNote; private set => SetProperty(ref _historicalSpikeNote, value); }
    public bool IsLiveVerifying
    {
        get => _isLiveVerifying;
        private set
        {
            if (SetProperty(ref _isLiveVerifying, value))
            {
                CancelLiveVerifyCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string CleanupStatusText { get => _cleanupStatusText; private set => SetProperty(ref _cleanupStatusText, value); }
    public string BannerMessage { get => _bannerMessage; private set => SetProperty(ref _bannerMessage, value); }

    public RelayCommand RunInstantReplayCommand { get; }
    public AsyncRelayCommand RunLiveVerifyCommand { get; }
    public RelayCommand CancelLiveVerifyCommand { get; }
    public RelayCommand NavigateToCleanupCommand { get; }
    public AsyncRelayCommand GracefulCloseProcessCommand { get; }
    public RelayCommand OpenProcessLocationCommand { get; }
    public AsyncRelayCommand ScanCleanupCommand { get; }
    public AsyncRelayCommand ExecuteCleanupCommand { get; }
    public RelayCommand RefreshStartupCommand { get; }
    public AsyncRelayCommand ToggleStartupCommand { get; }
    public RelayCommand OpenWindowsStartupSettingsCommand { get; }
    public RelayCommand RefreshHistoryCommand { get; }
    public AsyncRelayCommand UndoHistoryCommand { get; }

    public MainViewModel(
        TelemetrySamplerService sampler,
        TwoStageDiagnosticsCoordinator diagnostics,
        ICleanupService cleanupService,
        IStartupManager startupManager,
        IProcessActionService processActionService,
        ActionCoordinator actionCoordinator,
        Dispatcher dispatcher,
        Func<ActionPreview, bool> confirmPreviewCallback,
        Func<nint> ownerHwndProvider)
    {
        _sampler = sampler;
        _diagnostics = diagnostics;
        _cleanupService = cleanupService;
        _startupManager = startupManager;
        _processActionService = processActionService;
        _actionCoordinator = actionCoordinator;
        _dispatcher = dispatcher;
        _confirmPreviewCallback = confirmPreviewCallback;
        _ownerHwndProvider = ownerHwndProvider;

        RunInstantReplayCommand = new RelayCommand(ExecuteInstantReplay);
        RunLiveVerifyCommand = new AsyncRelayCommand(ExecuteLiveVerifyAsync);
        CancelLiveVerifyCommand = new RelayCommand(CancelLiveVerify, () => IsLiveVerifying);
        NavigateToCleanupCommand = new RelayCommand(() => SelectedTabIndex = 2);
        GracefulCloseProcessCommand = new AsyncRelayCommand(ExecuteGracefulCloseAsync);
        OpenProcessLocationCommand = new RelayCommand(ExecuteOpenProcessLocation);
        ScanCleanupCommand = new AsyncRelayCommand(ExecuteCleanupScanAsync);
        ExecuteCleanupCommand = new AsyncRelayCommand(ExecuteCleanupRunAsync);
        RefreshStartupCommand = new RelayCommand(LoadStartupItems);
        ToggleStartupCommand = new AsyncRelayCommand(ExecuteToggleStartupAsync);
        OpenWindowsStartupSettingsCommand = new RelayCommand(OpenWindowsStartupSettings);
        RefreshHistoryCommand = new RelayCommand(LoadHistory);
        UndoHistoryCommand = new AsyncRelayCommand(ExecuteUndoHistoryAsync);

        _sampler.FrameCaptured += OnTelemetryFrameCaptured;

        LoadStartupItems();
        LoadHistory();
    }

    public void SetWindowMinimized(bool minimized)
    {
        _isMinimized = minimized;
        _sampler.SetMinimized(minimized);

        if (minimized)
        {
            _dispatcher.BeginInvoke(() =>
            {
                AppGroups = Array.Empty<AppProcessGroup>();
                FlatProcesses = Array.Empty<ProcessSample>();
            });
        }
        else if (_sampler.RingBuffer.Latest is { } latest)
        {
            _dispatcher.BeginInvoke(() => ApplyFrameToUi(latest));
        }
    }

    private void OnTelemetryFrameCaptured(TelemetryFrame frame)
    {
        // 最小化期间挂起高频 UI 集合绑定刷新，降低内存与 CPU 开销
        if (_isMinimized)
        {
            return;
        }

        _dispatcher.BeginInvoke(() => ApplyFrameToUi(frame), DispatcherPriority.Background);
    }

    private void ApplyFrameToUi(TelemetryFrame frame)
    {
        var s = frame.System;
        CpuText = $"{s.CpuUsagePercent:F1}% ({s.LogicalProcessorCount} 逻辑核)";
        MemoryText = $"可用 {ByteFormatHelper.FormatBytes(s.AvailablePhysicalBytes)} / 共 {ByteFormatHelper.FormatBytes(s.TotalPhysicalBytes)} ({s.AvailablePhysicalPercent:F1}%)";
        CommitText = $"{ByteFormatHelper.FormatBytes(s.CommitTotalBytes)} / {ByteFormatHelper.FormatBytes(s.CommitLimitBytes)} ({s.CommitUsagePercent:F1}%)";
        PageFaultText = $"输入 {s.PagesInputPerSec.Format(v => $"{v:F1}/s")} | 读取 {s.PageReadsPerSec.Format(v => $"{v:F1}/s")}";
        DiskSpaceText = $"{s.SystemDriveName} 剩余 {ByteFormatHelper.FormatBytes(s.SystemDriveFreeBytes)} / {ByteFormatHelper.FormatBytes(s.SystemDriveTotalBytes)} ({s.SystemDriveFreePercent:F1}%)";
        DiskThroughputText = $"读 {s.SystemDriveReadBytesPerSec.Format(ByteFormatHelper.FormatBytesPerSec)} | 写 {s.SystemDriveWriteBytesPerSec.Format(ByteFormatHelper.FormatBytesPerSec)}";
        SamplingStatusText = $"缓冲 {_sampler.RingBuffer.Count}/{_sampler.RingBuffer.Capacity} 帧 | 间隔 {frame.ElapsedMs:F0} ms | 模式 {frame.Mode}";

        if (SelectedTabIndex == 0)
        {
            if (IsAppGroupedView)
            {
                AppGroups = frame.AppGroups.Count <= 60 ? frame.AppGroups : frame.AppGroups.Take(60).ToList();
            }
            else
            {
                FlatProcesses = frame.Processes.Count <= 80 ? frame.Processes : frame.Processes.Take(80).ToList();
            }
        }
    }

    private void ExecuteInstantReplay()
    {
        var report = _diagnostics.RunInstantReplay(_sampler.RingBuffer);
        ApplyDiagnosticReport(report);
    }

    private async Task ExecuteLiveVerifyAsync()
    {
        _liveVerifyCts?.Cancel();
        _liveVerifyCts = new CancellationTokenSource();
        IsLiveVerifying = true;
        DiagnosticsStatusText = "正在实时复核（0 / 10 秒）...";

        try
        {
            var progress = new Progress<int>(count =>
                DiagnosticsStatusText = $"正在实时复核（{count} / 10 秒有效前台采样，可随时取消）...");

            var report = await _diagnostics.RunLiveVerificationAsync(
                _sampler,
                timeout: TimeSpan.FromSeconds(15),
                progress: progress,
                cancellationToken: _liveVerifyCts.Token);

            ApplyDiagnosticReport(report);
        }
        catch (OperationCanceledException)
        {
            DiagnosticsStatusText = "已取消实时复核，保留已有回放结果。";
        }
        finally
        {
            IsLiveVerifying = false;
        }
    }

    private void CancelLiveVerify()
    {
        _liveVerifyCts?.Cancel();
    }

    private void ApplyDiagnosticReport(DiagnosticReport report)
    {
        HistoricalSpikeNote = report.HistoricalSpikeNote;
        DiagnosticsStatusText = report.Phase == DiagnosticPhase.InstantReplay
            ? $"即时回放完成（连续 1 秒有效样本 {report.Valid1sSampleCount}/10）"
            : $"实时复核完成（有效样本 {report.Valid1sSampleCount}/10）";

        DiagnosticFindings.Clear();
        foreach (var f in report.Findings)
        {
            DiagnosticFindings.Add(f);
        }
    }

    private async Task ExecuteGracefulCloseAsync(object? parameter)
    {
        if (parameter is not DiagnosticProcessEvidence evidence || !evidence.CanGracefulClose)
        {
            return;
        }

        var preview = new ActionPreview(
            ActionId: Guid.NewGuid(),
            Kind: ActionKind.GracefulCloseApp,
            Title: "温和请求关闭应用窗口",
            Summary: $"向 {evidence.DisplayName} (PID {evidence.Pid}) 发送正常关闭请求",
            IsReversible: false,
            RiskDisclosure: "若该应用包含尚未保存的文档，系统会允许其弹出保存确认框；WinLucent 绝不会调用强制结束进程（TerminateProcess）。",
            Items: [new ActionPreviewItem(evidence.Pid.ToString(), $"{evidence.DisplayName} (PID {evidence.Pid})", "发送 WM_CLOSE 窗口关闭消息")],
            CreatedAtUtc: DateTimeOffset.UtcNow);

        var confirmed = _confirmPreviewCallback(preview);
        var outcome = await _actionCoordinator.ExecuteConfirmedAsync(
            new ActionExecutionRequest(
                preview,
                PreVerifyAsync: _ => Task.FromResult(evidence.MainWindowHandle != 0),
                ExecuteAsync: async ct =>
                {
                    var res = await _processActionService.RequestGracefulCloseAsync(evidence.Pid, evidence.MainWindowHandle, ct);
                    return new ActionExecutionOutcome(
                        preview.ActionId,
                        res.RequestSent ? ActionStatus.Completed : ActionStatus.Failed,
                        res.Message,
                        CanUndo: false);
                }),
            confirmed);

        BannerMessage = outcome.Summary;
        LoadHistory();
    }

    private void ExecuteOpenProcessLocation(object? parameter)
    {
        if (parameter is DiagnosticProcessEvidence evidence && !string.IsNullOrWhiteSpace(evidence.ExecutablePath))
        {
            if (!_processActionService.OpenFileLocation(evidence.ExecutablePath))
            {
                BannerMessage = "无法打开目标文件位置（文件可能已移动或无权访问）。";
            }
        }
    }

    private async Task ExecuteCleanupScanAsync()
    {
        CleanupStatusText = "正在安全扫描当前用户目录（跳过重解析点与活跃文件）...";
        _lastCleanupScan = await _cleanupService.ScanAsync();

        CleanupCategories.Clear();
        foreach (var cat in _lastCleanupScan.Categories)
        {
            CleanupCategories.Add(new CleanupCategoryItemViewModel(cat));
        }

        var totalBytes = _lastCleanupScan.Categories
            .Where(c => c.DefaultSelected)
            .Aggregate(0UL, (acc, c) => acc + c.CandidateTotalBytes);

        CleanupStatusText = $"扫描完成：默认勾选分类预计可释放 {ByteFormatHelper.FormatBytes(totalBytes)}（均为永久删除，请先预览确认）。";
    }

    private async Task ExecuteCleanupRunAsync()
    {
        if (_lastCleanupScan is null)
        {
            BannerMessage = "请先点击「扫描可清理空间」。";
            return;
        }

        var selectedSet = CleanupCategories.Where(c => c.IsSelected).Select(c => c.Kind).ToHashSet();
        if (selectedSet.Count == 0)
        {
            BannerMessage = "请至少勾选一个清理分类。";
            return;
        }

        var previewItems = CleanupCategories
            .Where(c => c.IsSelected)
            .Select(c => new ActionPreviewItem(
                c.Kind.ToString(),
                c.DisplayName,
                $"约 {c.CandidateFileCount} 项，{c.CandidateSizeText}",
                c.Kind == CleanupCategoryKind.RecycleBin ? "回收站清空后不可恢复" : "过期文件将永久删除，按句柄身份核验"))
            .ToList();

        var totalSelectedBytes = CleanupCategories
            .Where(c => c.IsSelected)
            .Aggregate(0UL, (acc, c) => acc + c.Summary.CandidateTotalBytes);

        var preview = new ActionPreview(
            ActionId: Guid.NewGuid(),
            Kind: ActionKind.Cleanup,
            Title: "确认执行空间清理",
            Summary: $"清理 {selectedSet.Count} 个分类（预计 {ByteFormatHelper.FormatBytes(totalSelectedBytes)}）",
            IsReversible: false,
            RiskDisclosure: "空间清理属于永久删除，不可撤销。执行过程采用句柄级 128 位 FileId 校验与重解析点隔离，正被占用的文件将自动跳过。",
            Items: previewItems,
            CreatedAtUtc: DateTimeOffset.UtcNow);

        var confirmed = _confirmPreviewCallback(preview);
        var ownerHwnd = _ownerHwndProvider();

        var outcome = await _actionCoordinator.ExecuteConfirmedAsync(
            new ActionExecutionRequest(
                preview,
                PreVerifyAsync: _ => Task.FromResult(true),
                ExecuteAsync: async ct =>
                {
                    var report = await _cleanupService.ExecuteAsync(_lastCleanupScan, selectedSet, ownerHwnd, ct);
                    var skipDesc = report.SkippedByReason.Count == 0
                        ? "无跳过"
                        : string.Join("、", report.SkippedByReason.Select(kv => $"{CleanupCategoryItemViewModel.FormatSkipReason(kv.Key)} {kv.Value}"));
                    var summary = $"实删 {report.DeletedFileCount} 个文件（{ByteFormatHelper.FormatBytes(report.DeletedLogicalBytes)}），回收 {report.RemovedEmptyDirectoryCount} 个过期空目录，跳过统计：{skipDesc}。";
                    return new ActionExecutionOutcome(preview.ActionId, ActionStatus.Completed, summary, CanUndo: false);
                }),
            confirmed);

        CleanupStatusText = outcome.Summary;
        BannerMessage = outcome.UsedEmergencySlot ? $"[满盘紧急槽模式] {outcome.Summary}" : outcome.Summary;
        LoadHistory();
    }

    private void LoadStartupItems()
    {
        StartupItems.Clear();
        foreach (var item in _startupManager.EnumerateAll())
        {
            StartupItems.Add(item);
        }
    }

    private async Task ExecuteToggleStartupAsync(object? parameter)
    {
        if (parameter is not StartupItem item || !item.IsUserManageable)
        {
            return;
        }

        var targetEnable = !item.IsEnabled;
        var actionKind = targetEnable ? ActionKind.StartupEnable : ActionKind.StartupDisable;
        var verb = targetEnable ? "启用" : "禁用";

        var preview = new ActionPreview(
            ActionId: Guid.NewGuid(),
            Kind: actionKind,
            Title: $"确认{verb}启动项",
            Summary: $"{verb}「{item.Name}」({item.SourceDisplayName})",
            IsReversible: true,
            RiskDisclosure: "仅修改 Windows 原生 StartupApproved 注册表状态位，不删除原 Run 值、不移动快捷方式，与任务管理器完全同步且支持撤销。",
            Items: [new ActionPreviewItem(item.Id, item.Name, $"{(item.IsEnabled ? "已启用" : "已禁用")} → {(targetEnable ? "已启用" : "已禁用")}", item.TargetStatusText)],
            CreatedAtUtc: DateTimeOffset.UtcNow);

        var confirmed = _confirmPreviewCallback(preview);
        var pendingMeta = new Dictionary<string, string>
        {
            ["startupSource"] = item.Source.ToString(),
            ["entryName"] = item.Name,
            ["executablePath"] = item.ExecutablePath,
            ["previousApprovedHex"] = StartupApprovedCodec.EncodeSnapshot(item.ApprovedBytesSnapshot)
        };

        var outcome = await _actionCoordinator.ExecuteConfirmedAsync(
            new ActionExecutionRequest(
                preview,
                PreVerifyAsync: _ => Task.FromResult(_startupManager.VerifyEntryMatchesSnapshot(item.Source, item.Name, item.ApprovedBytesSnapshot)),
                ExecuteAsync: _ =>
                {
                    var res = _startupManager.SetEnabled(item, targetEnable);
                    var meta = new Dictionary<string, string>(pendingMeta)
                    {
                        ["targetApprovedHex"] = StartupApprovedCodec.EncodeSnapshot(res.WrittenBytes)
                    };
                    var status = res.Succeeded
                        ? ActionStatus.Completed
                        : (res.IsConflict ? ActionStatus.ConflictAborted : ActionStatus.Failed);
                    return Task.FromResult(new ActionExecutionOutcome(preview.ActionId, status, res.Message, CanUndo: res.Succeeded, Metadata: meta));
                },
                PendingMetadata: pendingMeta),
            confirmed);

        BannerMessage = outcome.Summary;
        LoadStartupItems();
        LoadHistory();
    }

    private static void OpenWindowsStartupSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:startupapps") { UseShellExecute = true });
        }
        catch
        {
            // ignore
        }
    }

    private void LoadHistory()
    {
        HistoryRecords.Clear();
        foreach (var rec in _actionCoordinator.GetLatestHistory())
        {
            HistoryRecords.Add(rec);
        }
    }

    private async Task ExecuteUndoHistoryAsync(object? parameter)
    {
        if (parameter is not ActionJournalRecord record || !record.CanUndo || record.Metadata is null)
        {
            return;
        }

        if (!record.Metadata.TryGetValue("startupSource", out var sourceStr) ||
            !Enum.TryParse<StartupSourceKind>(sourceStr, out var source) ||
            !record.Metadata.TryGetValue("entryName", out var entryName) ||
            !record.Metadata.TryGetValue("targetApprovedHex", out var expectedHex))
        {
            BannerMessage = "该记录缺少撤销所需的状态指纹，无法安全撤销。";
            return;
        }

        record.Metadata.TryGetValue("previousApprovedHex", out var prevHex);
        var originalBytes = StartupApprovedCodec.DecodeSnapshot(prevHex);
        var expectedCurrentBytes = StartupApprovedCodec.DecodeSnapshot(expectedHex);
        if (expectedCurrentBytes is null)
        {
            BannerMessage = "目标状态指纹为空，无法安全撤销。";
            return;
        }

        var preview = new ActionPreview(
            ActionId: Guid.NewGuid(),
            Kind: ActionKind.StartupUndo,
            Title: "确认撤销启动项修改",
            Summary: $"撤销对「{entryName}」的启动项状态变更",
            IsReversible: false,
            RiskDisclosure: "撤销前将核对当前注册表 12 字节状态指纹；若您已在任务管理器更改过状态或软件已卸载，系统会自动中止保护。",
            Items: [new ActionPreviewItem(entryName, entryName, "恢复至修改前的原生 StartupApproved 状态")],
            CreatedAtUtc: DateTimeOffset.UtcNow);

        var confirmed = _confirmPreviewCallback(preview);
        var outcome = await _actionCoordinator.ExecuteConfirmedAsync(
            new ActionExecutionRequest(
                preview,
                PreVerifyAsync: _ => Task.FromResult(true),
                ExecuteAsync: _ =>
                {
                    var res = _startupManager.UndoChange(source, entryName, originalBytes, expectedCurrentBytes);
                    var status = res.Succeeded
                        ? ActionStatus.Completed
                        : (res.IsConflict ? ActionStatus.ConflictAborted : ActionStatus.Failed);
                    return Task.FromResult(new ActionExecutionOutcome(preview.ActionId, status, res.Message, CanUndo: false));
                }),
            confirmed);

        BannerMessage = outcome.Summary;
        LoadStartupItems();
        LoadHistory();
    }
}
