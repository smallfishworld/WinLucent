using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using WinLucent.Core.Cleanup;
using WinLucent.Core.Diagnostics;
using WinLucent.Core.Journal;
using WinLucent.Core.Optimization;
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
    public string CandidateSizeText => ByteFormatHelper.FormatBytes(Summary.CandidateTotalBytes);
    public string SkipSummaryText => Summary.SkippedByReason.Count == 0
        ? "无"
        : string.Join(" · ", Summary.SkippedByReason.Select(kv => $"{FormatSkipReason(kv.Key)} {kv.Value}"));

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
        CleanupSkipReason.ReparsePointSkipped => "重解析点",
        CleanupSkipReason.MultipleHardLinks => "多硬链接",
        CleanupSkipReason.InUseOrLocked => "文件占用",
        CleanupSkipReason.IdentityMismatch => "并发变更",
        CleanupSkipReason.AccessDenied => "无权限",
        _ => "其他"
    };
}

public sealed class MainViewModel : ObservableObject
{
    private readonly TelemetrySamplerService _sampler;
    private readonly TwoStageDiagnosticsCoordinator _diagnostics;
    private readonly ICleanupService _cleanupService;
    private readonly IStartupManager _startupManager;
    private readonly IProcessActionService _processActionService;
    private readonly IWindowsServiceManager _serviceManager;
    private readonly IScheduledTaskManager _scheduledTaskManager;
    private readonly ISystemOptimizer _systemOptimizer;
    private readonly ActionCoordinator _actionCoordinator;
    private readonly Dispatcher _dispatcher;
    private readonly Func<ActionPreview, bool> _confirmPreviewCallback;
    private readonly Func<nint> _ownerHwndProvider;

    private CancellationTokenSource? _liveVerifyCts;
    private CleanupScanReport? _lastCleanupScan;

    private int _selectedTabIndex;
    private bool _isMinimized;
    private bool _isAppGroupedView = true;
    private string _processSearchText = string.Empty;

    // 概览仪表盘指标
    private double _cpuPercentValue;
    private string _cpuHeadline = "--";
    private string _cpuSubtext = "等待采样";
    private PointCollection _cpuSparklinePoints = new();

    private double _memoryUsedPercentValue;
    private string _memoryHeadline = "--";
    private string _memorySubtext = "等待采样";

    private string _diskLatencyHeadline = "--";
    private string _diskLatencySubtext = "等待采样";
    private string _diskHealthLevel = "Normal";
    private double _diskUsedPercentValue;
    private string _diskSpaceSubtext = "--";

    private string _explorerHeadline = "检测中";
    private string _explorerSubtext = "--";
    private string _explorerHealthLevel = "Normal";

    private string _samplingModeText = "1s 采样";
    private string _bufferStatusText = "缓冲 0/120";

    // 听诊属性
    private string _diagnosticsStatusText = "点击「立即听诊」分析最近 60 秒 CPU、内存与磁盘 I/O 记录。";
    private string? _historicalSpikeNote;
    private string? _probeSummaryText;
    private bool _isLiveVerifying;
    private int _liveVerifyProgress;

    // 清理属性
    private string _cleanupStatusText = "点击「扫描」查看可清理空间。";

    // 轻量结果提示条（默认隐藏）
    private string _bannerMessage = string.Empty;

    // v0.2 系统服务与系统优化状态
    private IReadOnlyList<WindowsServiceItem> _allServices = Array.Empty<WindowsServiceItem>();
    private IReadOnlyList<WindowsServiceItem> _filteredServices = Array.Empty<WindowsServiceItem>();
    private int _serviceFilterIndex; // 0=第三方, 1=可选白名单, 2=运行中, 3=全部
    private string _serviceSearchText = string.Empty;
    private string _servicesStatusText = "点击「刷新」加载系统服务（标准权限只读枚举，修改时按需请求单次管理员授权）。";
    private bool _servicesLoadedOnce;

    private string _hibernateStatusText = "检测中...";
    private string _hibernateToggleText = "关闭休眠";
    private bool _isHibernateEnabled;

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

    public IReadOnlyList<WindowsServiceItem> FilteredServices
    {
        get => _filteredServices;
        private set => SetProperty(ref _filteredServices, value);
    }

    public ObservableCollection<DiagnosticFinding> DiagnosticFindings { get; } = [];
    public ObservableCollection<CleanupCategoryItemViewModel> CleanupCategories { get; } = [];
    public ObservableCollection<StartupItem> StartupItems { get; } = [];
    public ObservableCollection<PowerPlanItem> PowerPlans { get; } = [];
    public ObservableCollection<SystemTweakItem> SystemTweaks { get; } = [];
    public ObservableCollection<ScheduledTaskItem> ScheduledTasks { get; } = [];
    public ObservableCollection<ActionJournalRecord> HistoryRecords { get; } = [];

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            if (SetProperty(ref _selectedTabIndex, value))
            {
                if (value == 0 && _sampler.RingBuffer.Latest is { } latest)
                {
                    ApplyProcessLists(latest);
                }
                else if (value == 4 && !_servicesLoadedOnce)
                {
                    _servicesLoadedOnce = true;
                    RefreshServicesCommand.Execute(null);
                }
            }
        }
    }

    public int ServiceFilterIndex
    {
        get => _serviceFilterIndex;
        set
        {
            if (SetProperty(ref _serviceFilterIndex, value))
            {
                ApplyServiceFilter();
            }
        }
    }

    public string ServiceSearchText
    {
        get => _serviceSearchText;
        set
        {
            if (SetProperty(ref _serviceSearchText, value))
            {
                ApplyServiceFilter();
            }
        }
    }

    public string ServicesStatusText { get => _servicesStatusText; private set => SetProperty(ref _servicesStatusText, value); }
    public string HibernateStatusText { get => _hibernateStatusText; private set => SetProperty(ref _hibernateStatusText, value); }
    public string HibernateToggleText { get => _hibernateToggleText; private set => SetProperty(ref _hibernateToggleText, value); }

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
                    ApplyProcessLists(latest);
                }
            }
        }
    }

    public bool IsFlatProcessView
    {
        get => !_isAppGroupedView;
        set
        {
            if (value == _isAppGroupedView)
            {
                IsAppGroupedView = !value;
            }
        }
    }

    public string ProcessSearchText
    {
        get => _processSearchText;
        set
        {
            if (SetProperty(ref _processSearchText, value) && _sampler.RingBuffer.Latest is { } latest)
            {
                ApplyProcessLists(latest);
            }
        }
    }

    public double CpuPercentValue { get => _cpuPercentValue; private set => SetProperty(ref _cpuPercentValue, value); }
    public string CpuHeadline { get => _cpuHeadline; private set => SetProperty(ref _cpuHeadline, value); }
    public string CpuSubtext { get => _cpuSubtext; private set => SetProperty(ref _cpuSubtext, value); }
    public PointCollection CpuSparklinePoints { get => _cpuSparklinePoints; private set => SetProperty(ref _cpuSparklinePoints, value); }

    public double MemoryUsedPercentValue { get => _memoryUsedPercentValue; private set => SetProperty(ref _memoryUsedPercentValue, value); }
    public string MemoryHeadline { get => _memoryHeadline; private set => SetProperty(ref _memoryHeadline, value); }
    public string MemorySubtext { get => _memorySubtext; private set => SetProperty(ref _memorySubtext, value); }

    public string DiskLatencyHeadline { get => _diskLatencyHeadline; private set => SetProperty(ref _diskLatencyHeadline, value); }
    public string DiskLatencySubtext { get => _diskLatencySubtext; private set => SetProperty(ref _diskLatencySubtext, value); }
    public string DiskHealthLevel { get => _diskHealthLevel; private set => SetProperty(ref _diskHealthLevel, value); }
    public double DiskUsedPercentValue { get => _diskUsedPercentValue; private set => SetProperty(ref _diskUsedPercentValue, value); }
    public string DiskSpaceSubtext { get => _diskSpaceSubtext; private set => SetProperty(ref _diskSpaceSubtext, value); }

    public string ExplorerHeadline { get => _explorerHeadline; private set => SetProperty(ref _explorerHeadline, value); }
    public string ExplorerSubtext { get => _explorerSubtext; private set => SetProperty(ref _explorerSubtext, value); }
    public string ExplorerHealthLevel { get => _explorerHealthLevel; private set => SetProperty(ref _explorerHealthLevel, value); }

    public string SamplingModeText { get => _samplingModeText; private set => SetProperty(ref _samplingModeText, value); }
    public string BufferStatusText { get => _bufferStatusText; private set => SetProperty(ref _bufferStatusText, value); }

    public string DiagnosticsStatusText { get => _diagnosticsStatusText; private set => SetProperty(ref _diagnosticsStatusText, value); }
    public string? HistoricalSpikeNote { get => _historicalSpikeNote; private set => SetProperty(ref _historicalSpikeNote, value); }
    public string? ProbeSummaryText { get => _probeSummaryText; private set => SetProperty(ref _probeSummaryText, value); }
    public int LiveVerifyProgress { get => _liveVerifyProgress; private set => SetProperty(ref _liveVerifyProgress, value); }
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

    public RelayCommand DismissBannerCommand { get; }
    public AsyncRelayCommand RunInstantReplayCommand { get; }
    public AsyncRelayCommand RunLiveVerifyCommand { get; }
    public RelayCommand CancelLiveVerifyCommand { get; }
    public RelayCommand NavigateToCleanupCommand { get; }
    public AsyncRelayCommand GracefulCloseProcessCommand { get; }
    public AsyncRelayCommand LowerIoPriorityCommand { get; }
    public AsyncRelayCommand RestartExplorerCommand { get; }
    public RelayCommand OpenIndexingOptionsCommand { get; }
    public RelayCommand OpenDiskOptimizeCommand { get; }
    public RelayCommand OpenSecurityCenterCommand { get; }
    public RelayCommand OpenProcessLocationCommand { get; }
    public AsyncRelayCommand ScanCleanupCommand { get; }
    public AsyncRelayCommand ExecuteCleanupCommand { get; }
    public RelayCommand RefreshStartupCommand { get; }
    public AsyncRelayCommand ToggleStartupCommand { get; }
    public RelayCommand OpenWindowsStartupSettingsCommand { get; }
    public RelayCommand RefreshHistoryCommand { get; }
    public AsyncRelayCommand UndoHistoryCommand { get; }

    // v0.2 服务与系统优化命令
    public AsyncRelayCommand RefreshServicesCommand { get; }
    public AsyncRelayCommand SetServiceManualCommand { get; }
    public AsyncRelayCommand SetServiceDisabledCommand { get; }
    public AsyncRelayCommand SetServiceAutoCommand { get; }
    public RelayCommand RefreshOptimizationCommand { get; }
    public AsyncRelayCommand ActivatePowerPlanCommand { get; }
    public AsyncRelayCommand ToggleSystemTweakCommand { get; }
    public AsyncRelayCommand ToggleScheduledTaskCommand { get; }
    public AsyncRelayCommand ToggleHibernateCommand { get; }

    public MainViewModel(
        TelemetrySamplerService sampler,
        TwoStageDiagnosticsCoordinator diagnostics,
        ICleanupService cleanupService,
        IStartupManager startupManager,
        IProcessActionService processActionService,
        IWindowsServiceManager serviceManager,
        IScheduledTaskManager scheduledTaskManager,
        ISystemOptimizer systemOptimizer,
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
        _serviceManager = serviceManager;
        _scheduledTaskManager = scheduledTaskManager;
        _systemOptimizer = systemOptimizer;
        _actionCoordinator = actionCoordinator;
        _dispatcher = dispatcher;
        _confirmPreviewCallback = confirmPreviewCallback;
        _ownerHwndProvider = ownerHwndProvider;

        DismissBannerCommand = new RelayCommand(() => BannerMessage = string.Empty);
        RunInstantReplayCommand = new AsyncRelayCommand(ExecuteInstantReplayAsync);
        RunLiveVerifyCommand = new AsyncRelayCommand(ExecuteLiveVerifyAsync);
        CancelLiveVerifyCommand = new RelayCommand(CancelLiveVerify, () => IsLiveVerifying);
        NavigateToCleanupCommand = new RelayCommand(() => SelectedTabIndex = 2);
        GracefulCloseProcessCommand = new AsyncRelayCommand(ExecuteGracefulCloseAsync);
        LowerIoPriorityCommand = new AsyncRelayCommand(ExecuteLowerIoPriorityAsync);
        RestartExplorerCommand = new AsyncRelayCommand(ExecuteRestartExplorerAsync);
        OpenIndexingOptionsCommand = new RelayCommand(() => _processActionService.OpenSystemTool("control.exe", "srchadmin.dll"));
        OpenDiskOptimizeCommand = new RelayCommand(() => _processActionService.OpenSystemTool("dfrgui.exe"));
        OpenSecurityCenterCommand = new RelayCommand(() => _processActionService.OpenSystemTool("windowsdefender://threatsettings"));
        OpenProcessLocationCommand = new RelayCommand(ExecuteOpenProcessLocation);
        ScanCleanupCommand = new AsyncRelayCommand(ExecuteCleanupScanAsync);
        ExecuteCleanupCommand = new AsyncRelayCommand(ExecuteCleanupRunAsync);
        RefreshStartupCommand = new RelayCommand(LoadStartupItems);
        ToggleStartupCommand = new AsyncRelayCommand(ExecuteToggleStartupAsync);
        OpenWindowsStartupSettingsCommand = new RelayCommand(OpenWindowsStartupSettings);
        RefreshHistoryCommand = new RelayCommand(LoadHistory);
        UndoHistoryCommand = new AsyncRelayCommand(ExecuteUndoHistoryAsync);

        RefreshServicesCommand = new AsyncRelayCommand(ExecuteRefreshServicesAsync);
        SetServiceManualCommand = new AsyncRelayCommand(p => ExecuteChangeServiceStartModeAsync(p, ServiceStartModeKind.Manual));
        SetServiceDisabledCommand = new AsyncRelayCommand(p => ExecuteChangeServiceStartModeAsync(p, ServiceStartModeKind.Disabled));
        SetServiceAutoCommand = new AsyncRelayCommand(p => ExecuteChangeServiceStartModeAsync(p, ServiceStartModeKind.Automatic));
        RefreshOptimizationCommand = new RelayCommand(LoadOptimizationPage);
        ActivatePowerPlanCommand = new AsyncRelayCommand(ExecuteActivatePowerPlanAsync);
        ToggleSystemTweakCommand = new AsyncRelayCommand(ExecuteToggleSystemTweakAsync);
        ToggleScheduledTaskCommand = new AsyncRelayCommand(ExecuteToggleScheduledTaskAsync);
        ToggleHibernateCommand = new AsyncRelayCommand(ExecuteToggleHibernateAsync);

        _sampler.FrameCaptured += OnTelemetryFrameCaptured;

        LoadStartupItems();
        LoadOptimizationPage();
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
        if (_isMinimized)
        {
            return;
        }

        _dispatcher.BeginInvoke(() => ApplyFrameToUi(frame), DispatcherPriority.Background);
    }

    private void ApplyFrameToUi(TelemetryFrame frame)
    {
        var s = frame.System;

        // 1. CPU 卡 + 60 秒轻量折线图
        CpuPercentValue = s.CpuUsagePercent;
        CpuHeadline = $"{s.CpuUsagePercent:F1}%";
        CpuSubtext = $"{s.LogicalProcessorCount} 逻辑核";
        UpdateCpuSparkline();

        // 2. 内存与提交卡
        MemoryUsedPercentValue = Math.Clamp(100.0 - s.AvailablePhysicalPercent, 0.0, 100.0);
        MemoryHeadline = $"可用 {ByteFormatHelper.FormatBytes(s.AvailablePhysicalBytes)}";
        MemorySubtext = $"共 {ByteFormatHelper.FormatBytes(s.TotalPhysicalBytes)} · 提交 {s.CommitUsagePercent:F0}% · 缺页 {s.PagesInputPerSec.Format(v => $"{v:F0}/s")}";

        // 3. 磁盘与 I/O 延迟卡
        var effLat = s.EffectiveDiskLatencyMs;
        var effQueue = s.EffectiveDiskQueueLength;
        DiskLatencyHeadline = effLat.IsAvailable ? $"{effLat.Value:F1} ms" : "不可用";
        DiskHealthLevel = !effLat.IsAvailable
            ? "Normal"
            : effLat.Value >= DiagnosticRuleEvaluator.DiskLatencySevereMs
                ? "Critical"
                : effLat.Value >= DiagnosticRuleEvaluator.DiskLatencyWarningMs ? "Warning" : "Normal";

        var queueText = effQueue.IsAvailable ? $"队列 {effQueue.Value:F1}" : "队列 --";
        DiskLatencySubtext = $"{queueText} · 读 {s.SystemDriveReadBytesPerSec.Format(ByteFormatHelper.FormatBytesPerSec)} · 写 {s.SystemDriveWriteBytesPerSec.Format(ByteFormatHelper.FormatBytesPerSec)}";
        DiskUsedPercentValue = Math.Clamp(100.0 - s.SystemDriveFreePercent, 0.0, 100.0);
        DiskSpaceSubtext = $"{s.SystemDriveName} 剩 {ByteFormatHelper.FormatBytes(s.SystemDriveFreeBytes)}";

        // 4. 文件管理器响应状态卡
        if (s.ExplorerHealth is { IsRunning: true } eh)
        {
            if (eh.IsAnyWindowHung || eh.MaxResponseLatencyMs >= DiagnosticRuleEvaluator.ExplorerSlowResponseMs)
            {
                ExplorerHeadline = eh.IsAnyWindowHung ? "无响应" : "响应迟缓";
                ExplorerHealthLevel = eh.IsAnyWindowHung ? "Critical" : "Warning";
            }
            else
            {
                ExplorerHeadline = "响应正常";
                ExplorerHealthLevel = "Normal";
            }

            var winText = eh.OpenExplorerWindowCount > 0 ? $"已开 {eh.OpenExplorerWindowCount} 个窗口" : "桌面外壳运行中";
            ExplorerSubtext = $"{winText} · 响应 {eh.MaxResponseLatencyMs:F0} ms";
        }
        else
        {
            ExplorerHeadline = "未运行";
            ExplorerSubtext = "未检测到 explorer.exe 窗口";
            ExplorerHealthLevel = "Warning";
        }

        SamplingModeText = frame.Mode == SamplingMode.Minimized5s ? "5s 节能" : "1s 实时";
        BufferStatusText = $"缓冲 {_sampler.RingBuffer.Count}/{_sampler.RingBuffer.Capacity}";

        if (SelectedTabIndex == 0)
        {
            ApplyProcessLists(frame);
        }
    }

    private void UpdateCpuSparkline()
    {
        var recent = _sampler.RingBuffer.GetRecentWindow(TimeSpan.FromSeconds(60));
        if (recent.Count < 2)
        {
            return;
        }

        const double width = 180.0;
        const double height = 34.0;
        var points = new PointCollection(recent.Count);
        var step = width / Math.Max(1, recent.Count - 1);

        for (var i = 0; i < recent.Count; i++)
        {
            var x = i * step;
            var y = height - (Math.Clamp(recent[i].System.CpuUsagePercent, 0.0, 100.0) / 100.0 * (height - 4.0)) - 2.0;
            points.Add(new Point(x, y));
        }

        points.Freeze();
        CpuSparklinePoints = points;
    }

    private void ApplyProcessLists(TelemetryFrame frame)
    {
        var query = _processSearchText.Trim();
        var hasFilter = !string.IsNullOrEmpty(query);

        if (IsAppGroupedView)
        {
            IEnumerable<AppProcessGroup> src = frame.AppGroups;
            if (hasFilter)
            {
                src = src.Where(g =>
                    g.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    g.Processes.Any(p => p.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                         p.Pid.ToString().Contains(query, StringComparison.Ordinal)));
            }
            AppGroups = src.Take(60).ToList();
        }
        else
        {
            IEnumerable<ProcessSample> src = frame.Processes;
            if (hasFilter)
            {
                src = src.Where(p =>
                    p.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    p.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    p.Pid.ToString().Contains(query, StringComparison.Ordinal));
            }
            FlatProcesses = src.Take(80).ToList();
        }
    }

    private async Task ExecuteInstantReplayAsync()
    {
        DiagnosticsStatusText = "正在分析最近 60 秒记录并执行文件系统微探针...";
        var report = await Task.Run(() => _diagnostics.RunInstantReplay(_sampler.RingBuffer));
        ApplyDiagnosticReport(report);
    }

    private async Task ExecuteLiveVerifyAsync()
    {
        _liveVerifyCts?.Cancel();
        _liveVerifyCts = new CancellationTokenSource();
        IsLiveVerifying = true;
        LiveVerifyProgress = 0;
        DiagnosticsStatusText = "正在实时复核（0 / 10 秒）...";

        try
        {
            var progress = new Progress<int>(count =>
            {
                LiveVerifyProgress = count;
                DiagnosticsStatusText = $"正在实时复核（{count} / 10 秒）...";
            });

            var report = await _diagnostics.RunLiveVerificationAsync(
                _sampler,
                timeout: TimeSpan.FromSeconds(15),
                progress: progress,
                cancellationToken: _liveVerifyCts.Token);

            ApplyDiagnosticReport(report);
        }
        catch (OperationCanceledException)
        {
            DiagnosticsStatusText = "已取消实时复核。";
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
        ProbeSummaryText = report.FileSystemProbe is { Succeeded: true } p
            ? $"文件系统实测：4 KiB 同步落盘 {p.SyncWriteLatencyMs:F1} ms · 目录枚举 {p.DirectoryEnumLatencyMs:F1} ms"
            : null;

        DiagnosticsStatusText = report.Phase == DiagnosticPhase.InstantReplay
            ? $"已完成回放（有效 1 秒样本 {report.Valid1sSampleCount}/10）"
            : $"已完成 10 秒实时复核（有效样本 {report.Valid1sSampleCount}/10）";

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
            Title: "关闭应用窗口",
            Summary: $"向 {evidence.DisplayName} (PID {evidence.Pid}) 发送正常关闭请求",
            IsReversible: false,
            RiskDisclosure: "应用若有未保存内容会弹出保存提示，不会强制终止进程。",
            Items: [new ActionPreviewItem(evidence.Pid.ToString(), $"{evidence.DisplayName} (PID {evidence.Pid})", "发送窗口关闭请求")],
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

    private async Task ExecuteLowerIoPriorityAsync(object? parameter)
    {
        if (parameter is not DiagnosticProcessEvidence evidence || !evidence.CanLowerIoPriority)
        {
            return;
        }

        var preview = new ActionPreview(
            ActionId: Guid.NewGuid(),
            Kind: ActionKind.IoPriorityLower,
            Title: "降级进程磁盘 I/O 优先级",
            Summary: $"将 {evidence.DisplayName} (PID {evidence.Pid}) 的磁盘 I/O 优先级降为极低 (VeryLow)",
            IsReversible: true,
            RiskDisclosure: "不会关闭或中断该程序任务，仅让其磁盘读写排在前台与文件管理器之后，可随时在操作历史中一键撤销恢复。",
            Items: [new ActionPreviewItem(evidence.Pid.ToString(), $"{evidence.DisplayName} (PID {evidence.Pid})", "磁盘 I/O 优先级 → 极低 (VeryLow)")],
            CreatedAtUtc: DateTimeOffset.UtcNow);

        var confirmed = _confirmPreviewCallback(preview);
        var outcome = await _actionCoordinator.ExecuteConfirmedAsync(
            new ActionExecutionRequest(
                preview,
                PreVerifyAsync: _ => Task.FromResult(evidence.Pid > 4),
                ExecuteAsync: _ =>
                {
                    var res = _processActionService.SetProcessIoPriority(evidence.Pid, evidence.CreateTimeTicks, targetIoPriority: 0);
                    var meta = new Dictionary<string, string>
                    {
                        ["pid"] = evidence.Pid.ToString(),
                        ["createTimeTicks"] = evidence.CreateTimeTicks.ToString(),
                        ["processName"] = evidence.DisplayName,
                        ["previousIoPriority"] = res.PreviousPriority.ToString()
                    };
                    return Task.FromResult(new ActionExecutionOutcome(
                        preview.ActionId,
                        res.Succeeded ? ActionStatus.Completed : ActionStatus.Failed,
                        res.Message,
                        CanUndo: res.Succeeded,
                        Metadata: meta));
                }),
            confirmed);

        BannerMessage = outcome.Summary;
        LoadHistory();
    }

    private async Task ExecuteRestartExplorerAsync()
    {
        var preview = new ActionPreview(
            ActionId: Guid.NewGuid(),
            Kind: ActionKind.RestartExplorer,
            Title: "安全重启文件管理器",
            Summary: "重启当前会话的 explorer.exe 桌面与文件管理器外壳",
            IsReversible: false,
            RiskDisclosure: "当前打开的文件管理器文件夹窗口将被关闭并恢复桌面任务栏，其他正在运行的软件和文档不受影响。",
            Items: [new ActionPreviewItem("explorer.exe", "Windows 文件管理器 (explorer.exe)", "重启桌面外壳以解除界面阻塞")],
            CreatedAtUtc: DateTimeOffset.UtcNow);

        var confirmed = _confirmPreviewCallback(preview);
        var outcome = await _actionCoordinator.ExecuteConfirmedAsync(
            new ActionExecutionRequest(
                preview,
                PreVerifyAsync: _ => Task.FromResult(true),
                ExecuteAsync: async ct =>
                {
                    var res = await _processActionService.RestartExplorerAsync(ct);
                    return new ActionExecutionOutcome(
                        preview.ActionId,
                        res.Succeeded ? ActionStatus.Completed : ActionStatus.Failed,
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
                BannerMessage = "无法打开目标文件位置。";
            }
        }
    }

    private async Task ExecuteCleanupScanAsync()
    {
        CleanupStatusText = "正在扫描...";
        _lastCleanupScan = await _cleanupService.ScanAsync();

        CleanupCategories.Clear();
        foreach (var cat in _lastCleanupScan.Categories)
        {
            CleanupCategories.Add(new CleanupCategoryItemViewModel(cat));
        }

        var totalBytes = _lastCleanupScan.Categories
            .Where(c => c.DefaultSelected)
            .Aggregate(0UL, (acc, c) => acc + c.CandidateTotalBytes);

        CleanupStatusText = $"扫描完成：默认勾选预计可释放 {ByteFormatHelper.FormatBytes(totalBytes)}。";
    }

    private async Task ExecuteCleanupRunAsync()
    {
        if (_lastCleanupScan is null)
        {
            BannerMessage = "请先扫描可清理空间。";
            return;
        }

        var selectedSet = CleanupCategories.Where(c => c.IsSelected).Select(c => c.Kind).ToHashSet();
        if (selectedSet.Count == 0)
        {
            BannerMessage = "请至少勾选一个分类。";
            return;
        }

        var previewItems = CleanupCategories
            .Where(c => c.IsSelected)
            .Select(c => new ActionPreviewItem(
                c.Kind.ToString(),
                c.DisplayName,
                $"{c.CandidateFileCount} 项 · {c.CandidateSizeText}",
                c.Kind == CleanupCategoryKind.RecycleBin ? "清空后不可恢复" : "永久删除，被占用文件将跳过"))
            .ToList();

        var totalSelectedBytes = CleanupCategories
            .Where(c => c.IsSelected)
            .Aggregate(0UL, (acc, c) => acc + c.Summary.CandidateTotalBytes);

        var preview = new ActionPreview(
            ActionId: Guid.NewGuid(),
            Kind: ActionKind.Cleanup,
            Title: "确认空间清理",
            Summary: $"清理 {selectedSet.Count} 个分类（预计 {ByteFormatHelper.FormatBytes(totalSelectedBytes)}）",
            IsReversible: false,
            RiskDisclosure: "所选项目将被永久删除且无法撤销；正在被程序占用的文件会自动跳过。",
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
                    var summary = $"已删除 {report.DeletedFileCount} 个文件（{ByteFormatHelper.FormatBytes(report.DeletedLogicalBytes)}），回收 {report.RemovedEmptyDirectoryCount} 个空目录（{skipDesc}）。";
                    return new ActionExecutionOutcome(preview.ActionId, ActionStatus.Completed, summary, CanUndo: false);
                }),
            confirmed);

        CleanupStatusText = outcome.Summary;
        BannerMessage = outcome.Summary;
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
            RiskDisclosure: "通过系统 StartupApproved 状态切换，保留原始快捷方式与注册表项，可在操作历史或任务管理器恢复。",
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

        // 支持撤销磁盘 I/O 优先级降级、系统服务、计划任务、电源计划与体验微调
        switch (record.Kind)
        {
            case ActionKind.IoPriorityLower:
                await ExecuteUndoIoPriorityAsync(record);
                return;
            case ActionKind.ServiceStartModeChange:
                await ExecuteUndoServiceAsync(record);
                return;
            case ActionKind.ScheduledTaskToggle:
                await ExecuteUndoScheduledTaskAsync(record);
                return;
            case ActionKind.PowerPlanSwitch:
                await ExecuteUndoPowerPlanAsync(record);
                return;
            case ActionKind.SystemTweakToggle:
                await ExecuteUndoSystemTweakAsync(record);
                return;
        }

        if (!record.Metadata.TryGetValue("startupSource", out var sourceStr) ||
            !Enum.TryParse<StartupSourceKind>(sourceStr, out var source) ||
            !record.Metadata.TryGetValue("entryName", out var entryName) ||
            !record.Metadata.TryGetValue("targetApprovedHex", out var expectedHex))
        {
            BannerMessage = "该记录缺少状态指纹，无法撤销。";
            return;
        }

        record.Metadata.TryGetValue("previousApprovedHex", out var prevHex);
        var originalBytes = StartupApprovedCodec.DecodeSnapshot(prevHex);
        var expectedCurrentBytes = StartupApprovedCodec.DecodeSnapshot(expectedHex);
        if (expectedCurrentBytes is null)
        {
            BannerMessage = "目标状态指纹为空，无法撤销。";
            return;
        }

        var preview = new ActionPreview(
            ActionId: Guid.NewGuid(),
            Kind: ActionKind.StartupUndo,
            Title: "撤销启动项修改",
            Summary: $"将「{entryName}」恢复至修改前状态",
            IsReversible: false,
            RiskDisclosure: "执行前会核对当前注册表状态，如已在外部改动则自动中止。",
            Items: [new ActionPreviewItem(entryName, entryName, "恢复原 StartupApproved 状态")],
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

    private async Task ExecuteUndoIoPriorityAsync(ActionJournalRecord record)
    {
        if (record.Metadata is null ||
            !record.Metadata.TryGetValue("pid", out var pidStr) || !int.TryParse(pidStr, out var pid) ||
            !record.Metadata.TryGetValue("createTimeTicks", out var ctStr) || !long.TryParse(ctStr, out var createTicks) ||
            !record.Metadata.TryGetValue("previousIoPriority", out var prevStr) || !int.TryParse(prevStr, out var prevPrio))
        {
            BannerMessage = "该 I/O 降级记录缺少进程身份信息，无法撤销。";
            return;
        }

        record.Metadata.TryGetValue("processName", out var procName);
        var display = string.IsNullOrWhiteSpace(procName) ? $"PID {pid}" : $"{procName} (PID {pid})";

        var preview = new ActionPreview(
            ActionId: Guid.NewGuid(),
            Kind: ActionKind.IoPriorityRestore,
            Title: "恢复进程磁盘 I/O 优先级",
            Summary: $"将 {display} 的磁盘 I/O 优先级恢复至原级别",
            IsReversible: false,
            RiskDisclosure: "恢复前会核对 PID 与进程创建时间，防止进程退出后误操作其他进程。",
            Items: [new ActionPreviewItem(pid.ToString(), display, "恢复原始磁盘 I/O 优先级")],
            CreatedAtUtc: DateTimeOffset.UtcNow);

        var confirmed = _confirmPreviewCallback(preview);
        var outcome = await _actionCoordinator.ExecuteConfirmedAsync(
            new ActionExecutionRequest(
                preview,
                PreVerifyAsync: _ => Task.FromResult(true),
                ExecuteAsync: _ =>
                {
                    var res = _processActionService.SetProcessIoPriority(pid, createTicks, prevPrio);
                    return Task.FromResult(new ActionExecutionOutcome(
                        preview.ActionId,
                        res.Succeeded ? ActionStatus.Completed : ActionStatus.ConflictAborted,
                        res.Message,
                        CanUndo: false));
                }),
            confirmed);

        BannerMessage = outcome.Summary;
        LoadHistory();
    }

    // ==================== v0.2 系统服务与系统优化 ====================

    private async Task ExecuteRefreshServicesAsync()
    {
        ServicesStatusText = "正在枚举系统服务与数字签名...";
        var all = await Task.Run(() => _serviceManager.EnumerateAll());
        _allServices = all;
        ApplyServiceFilter();

        var thirdPartyCount = all.Count(s => s.SafetyTier == ServiceSafetyTier.ThirdParty);
        var optionalCount = all.Count(s => s.SafetyTier == ServiceSafetyTier.SafeOptionalWindows);
        ServicesStatusText = $"共 {all.Count} 项服务（第三方 {thirdPartyCount} · 可选白名单 {optionalCount} · 核心受保护 {all.Count - thirdPartyCount - optionalCount}）";
    }

    private void ApplyServiceFilter()
    {
        IEnumerable<WindowsServiceItem> src = _serviceFilterIndex switch
        {
            0 => _allServices.Where(s => s.SafetyTier == ServiceSafetyTier.ThirdParty),
            1 => _allServices.Where(s => s.SafetyTier == ServiceSafetyTier.SafeOptionalWindows),
            2 => _allServices.Where(s => s.RunningState == ServiceRunningStateKind.Running),
            _ => _allServices
        };

        var q = _serviceSearchText.Trim();
        if (!string.IsNullOrEmpty(q))
        {
            src = src.Where(s =>
                s.ServiceName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                s.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                s.Publisher.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        FilteredServices = src.ToList();
    }

    private async Task ExecuteChangeServiceStartModeAsync(object? parameter, ServiceStartModeKind targetMode)
    {
        if (parameter is not WindowsServiceItem item || !item.CanModify)
        {
            return;
        }

        var modeText = targetMode switch
        {
            ServiceStartModeKind.Manual => "手动",
            ServiceStartModeKind.Disabled => "已禁用",
            ServiceStartModeKind.Automatic => "自动",
            _ => targetMode.ToString()
        };

        var preview = new ActionPreview(
            ActionId: Guid.NewGuid(),
            Kind: ActionKind.ServiceStartModeChange,
            Title: $"修改服务启动类型 → {modeText}",
            Summary: $"将服务「{item.DisplayName}」({item.ServiceName}) 从 {item.StartModeText} 改为 {modeText}",
            IsReversible: true,
            RiskDisclosure: $"{item.ImpactNote} 执行时将弹出一次 Windows 管理员授权 (UAC)，完成后可在「操作历史」一键撤销恢复。",
            Items: [new ActionPreviewItem(item.ServiceName, $"{item.DisplayName} ({item.ServiceName})", $"{item.StartModeText} → {modeText}", item.SafetyTierText)],
            CreatedAtUtc: DateTimeOffset.UtcNow);

        var confirmed = _confirmPreviewCallback(preview);
        var outcome = await _actionCoordinator.ExecuteConfirmedAsync(
            new ActionExecutionRequest(
                preview,
                PreVerifyAsync: _ => Task.FromResult(item.CanModify),
                ExecuteAsync: async ct =>
                {
                    var res = await _serviceManager.SetStartModeAsync(item.ServiceName, targetMode, ct);
                    var meta = new Dictionary<string, string>
                    {
                        ["serviceName"] = item.ServiceName,
                        ["displayName"] = item.DisplayName,
                        ["previousStartMode"] = res.PreviousStartMode.ToString(),
                        ["appliedStartMode"] = res.AppliedStartMode.ToString()
                    };
                    var status = res.Succeeded
                        ? ActionStatus.Completed
                        : (res.UserCancelledUac ? ActionStatus.NotApplied : ActionStatus.Failed);
                    return new ActionExecutionOutcome(preview.ActionId, status, res.Message, CanUndo: res.Succeeded, Metadata: meta);
                }),
            confirmed);

        BannerMessage = outcome.Summary;
        await ExecuteRefreshServicesAsync();
        LoadHistory();
    }

    private void LoadOptimizationPage()
    {
        PowerPlans.Clear();
        foreach (var plan in _systemOptimizer.EnumeratePowerPlans())
        {
            PowerPlans.Add(plan);
        }

        SystemTweaks.Clear();
        foreach (var tweak in _systemOptimizer.GetSystemTweaks())
        {
            SystemTweaks.Add(tweak);
        }

        ScheduledTasks.Clear();
        foreach (var task in _scheduledTaskManager.EnumerateThirdPartyTasks())
        {
            ScheduledTasks.Add(task);
        }

        var hiber = _systemOptimizer.GetHibernateStatus();
        _isHibernateEnabled = hiber.IsEnabled;
        HibernateStatusText = hiber.IsEnabled
            ? $"已启用（hiberfil.sys 占用 {ByteFormatHelper.FormatBytes(hiber.HiberFileBytes)}）"
            : "已关闭（未占用系统盘休眠空间）";
        HibernateToggleText = hiber.IsEnabled ? "关闭休眠（释放空间）" : "重新启用休眠";
    }

    private async Task ExecuteActivatePowerPlanAsync(object? parameter)
    {
        if (parameter is not PowerPlanItem plan || plan.IsActive)
        {
            return;
        }

        var prevActive = PowerPlans.FirstOrDefault(p => p.IsActive);
        var preview = new ActionPreview(
            ActionId: Guid.NewGuid(),
            Kind: ActionKind.PowerPlanSwitch,
            Title: "切换电源计划",
            Summary: $"将电源计划切换为「{plan.FriendlyName}」",
            IsReversible: true,
            RiskDisclosure: "无需管理员权限，立即生效；高性能模式在笔记本电池供电下会增加耗电，随时可从操作历史恢复。",
            Items: [new ActionPreviewItem(plan.SchemeGuid.ToString(), plan.FriendlyName, $"{prevActive?.FriendlyName ?? "原方案"} → {plan.FriendlyName}")],
            CreatedAtUtc: DateTimeOffset.UtcNow);

        var confirmed = _confirmPreviewCallback(preview);
        var outcome = await _actionCoordinator.ExecuteConfirmedAsync(
            new ActionExecutionRequest(
                preview,
                PreVerifyAsync: _ => Task.FromResult(true),
                ExecuteAsync: _ =>
                {
                    var res = _systemOptimizer.SetActivePowerPlan(plan.SchemeGuid);
                    var meta = new Dictionary<string, string>
                    {
                        ["previousSchemeGuid"] = (prevActive?.SchemeGuid ?? Guid.Empty).ToString(),
                        ["previousSchemeName"] = prevActive?.FriendlyName ?? string.Empty
                    };
                    return Task.FromResult(new ActionExecutionOutcome(
                        preview.ActionId,
                        res.Succeeded ? ActionStatus.Completed : ActionStatus.Failed,
                        res.Message,
                        CanUndo: res.Succeeded && prevActive is not null,
                        Metadata: meta));
                }),
            confirmed);

        BannerMessage = outcome.Summary;
        LoadOptimizationPage();
        LoadHistory();
    }

    private async Task ExecuteToggleSystemTweakAsync(object? parameter)
    {
        if (parameter is not SystemTweakItem tweak || !tweak.IsSupportedOnCurrentOs)
        {
            return;
        }

        var targetApply = !tweak.IsApplied;
        var verb = targetApply ? "应用优化" : "恢复默认";
        var extraNote = tweak.RequiresExplorerRestart ? "修改后需重启文件管理器即可生效。" : "修改后立即生效。";

        var preview = new ActionPreview(
            ActionId: Guid.NewGuid(),
            Kind: ActionKind.SystemTweakToggle,
            Title: $"{verb}：{tweak.Title}",
            Summary: $"{verb}「{tweak.Title}」",
            IsReversible: true,
            RiskDisclosure: $"仅修改当前用户配置（HKCU），无需管理员权限，支持一键撤销恢复。{extraNote}",
            Items: [new ActionPreviewItem(tweak.Id.ToString(), tweak.Title, $"{tweak.StatusText} → {(targetApply ? "已优化" : "系统默认")}")],
            CreatedAtUtc: DateTimeOffset.UtcNow);

        var confirmed = _confirmPreviewCallback(preview);
        var outcome = await _actionCoordinator.ExecuteConfirmedAsync(
            new ActionExecutionRequest(
                preview,
                PreVerifyAsync: _ => Task.FromResult(true),
                ExecuteAsync: _ =>
                {
                    var res = _systemOptimizer.SetSystemTweak(tweak.Id, targetApply);
                    var meta = new Dictionary<string, string>
                    {
                        ["tweakId"] = tweak.Id.ToString(),
                        ["tweakTitle"] = tweak.Title,
                        ["previousApplied"] = tweak.IsApplied.ToString()
                    };
                    return Task.FromResult(new ActionExecutionOutcome(
                        preview.ActionId,
                        res.Succeeded ? ActionStatus.Completed : ActionStatus.Failed,
                        res.Message,
                        CanUndo: res.Succeeded,
                        Metadata: meta));
                }),
            confirmed);

        BannerMessage = outcome.Summary;
        LoadOptimizationPage();
        LoadHistory();
    }

    private async Task ExecuteToggleScheduledTaskAsync(object? parameter)
    {
        if (parameter is not ScheduledTaskItem task)
        {
            return;
        }

        var targetEnable = !task.IsEnabled;
        var verb = targetEnable ? "启用" : "禁用";

        var preview = new ActionPreview(
            ActionId: Guid.NewGuid(),
            Kind: ActionKind.ScheduledTaskToggle,
            Title: $"{verb}第三方计划任务",
            Summary: $"{verb}计划任务「{task.TaskPath}」",
            IsReversible: true,
            RiskDisclosure: "仅针对非 Windows 核心的第三方计划任务，执行时将请求一次管理员授权 (UAC)，支持操作历史一键撤销。",
            Items: [new ActionPreviewItem(task.TaskPath, task.TaskPath, $"{task.EnabledStatusText} → {(targetEnable ? "已启用" : "已禁用")}", task.TriggerSummary)],
            CreatedAtUtc: DateTimeOffset.UtcNow);

        var confirmed = _confirmPreviewCallback(preview);
        var outcome = await _actionCoordinator.ExecuteConfirmedAsync(
            new ActionExecutionRequest(
                preview,
                PreVerifyAsync: _ => Task.FromResult(true),
                ExecuteAsync: async ct =>
                {
                    var res = await _scheduledTaskManager.SetTaskEnabledAsync(task.TaskPath, targetEnable, ct);
                    var meta = new Dictionary<string, string>
                    {
                        ["taskPath"] = task.TaskPath,
                        ["previousEnabled"] = task.IsEnabled.ToString()
                    };
                    var status = res.Succeeded
                        ? ActionStatus.Completed
                        : (res.UserCancelledUac ? ActionStatus.NotApplied : ActionStatus.Failed);
                    return new ActionExecutionOutcome(preview.ActionId, status, res.Message, CanUndo: res.Succeeded, Metadata: meta);
                }),
            confirmed);

        BannerMessage = outcome.Summary;
        LoadOptimizationPage();
        LoadHistory();
    }

    private async Task ExecuteToggleHibernateAsync()
    {
        var targetEnable = !_isHibernateEnabled;
        var verb = targetEnable ? "启用" : "关闭";

        var preview = new ActionPreview(
            ActionId: Guid.NewGuid(),
            Kind: ActionKind.HibernateToggle,
            Title: $"{verb}系统休眠",
            Summary: $"{verb} Windows 休眠功能（powercfg /hibernate {(targetEnable ? "on" : "off")}）",
            IsReversible: true,
            RiskDisclosure: targetEnable
                ? "将重新创建 hiberfil.sys 并恢复休眠与快速启动，需要一次管理员授权 (UAC)。"
                : "关闭休眠会删除 hiberfil.sys 释放数 GiB 系统盘空间，同时停用“休眠”和“快速启动”，需要一次管理员授权 (UAC)。",
            Items: [new ActionPreviewItem("hibernate", "系统休眠 (hiberfil.sys)", HibernateStatusText)],
            CreatedAtUtc: DateTimeOffset.UtcNow);

        var confirmed = _confirmPreviewCallback(preview);
        var outcome = await _actionCoordinator.ExecuteConfirmedAsync(
            new ActionExecutionRequest(
                preview,
                PreVerifyAsync: _ => Task.FromResult(true),
                ExecuteAsync: async ct =>
                {
                    var res = await _systemOptimizer.SetHibernateEnabledAsync(targetEnable, ct);
                    var status = res.Succeeded
                        ? ActionStatus.Completed
                        : (res.UserCancelledUac ? ActionStatus.NotApplied : ActionStatus.Failed);
                    return new ActionExecutionOutcome(preview.ActionId, status, res.Message, CanUndo: false);
                }),
            confirmed);

        BannerMessage = outcome.Summary;
        LoadOptimizationPage();
        LoadHistory();
    }

    private async Task ExecuteUndoServiceAsync(ActionJournalRecord record)
    {
        if (record.Metadata is null ||
            !record.Metadata.TryGetValue("serviceName", out var svcName) ||
            !record.Metadata.TryGetValue("previousStartMode", out var prevStr) ||
            !Enum.TryParse<ServiceStartModeKind>(prevStr, out var prevMode))
        {
            BannerMessage = "该服务记录缺少原始启动类型，无法撤销。";
            return;
        }

        var preview = new ActionPreview(
            ActionId: Guid.NewGuid(),
            Kind: ActionKind.ServiceStartModeUndo,
            Title: "撤销服务启动类型修改",
            Summary: $"将服务「{svcName}」恢复为原始启动类型 ({prevMode})",
            IsReversible: false,
            RiskDisclosure: "恢复系统服务启动类型需要一次管理员授权 (UAC)。",
            Items: [new ActionPreviewItem(svcName, svcName, $"恢复为 {prevMode}")],
            CreatedAtUtc: DateTimeOffset.UtcNow);

        var confirmed = _confirmPreviewCallback(preview);
        var outcome = await _actionCoordinator.ExecuteConfirmedAsync(
            new ActionExecutionRequest(
                preview,
                PreVerifyAsync: _ => Task.FromResult(true),
                ExecuteAsync: async ct =>
                {
                    var res = await _serviceManager.SetStartModeAsync(svcName, prevMode, ct);
                    var status = res.Succeeded
                        ? ActionStatus.Completed
                        : (res.UserCancelledUac ? ActionStatus.NotApplied : ActionStatus.Failed);
                    return new ActionExecutionOutcome(preview.ActionId, status, res.Message, CanUndo: false);
                }),
            confirmed);

        BannerMessage = outcome.Summary;
        await ExecuteRefreshServicesAsync();
        LoadHistory();
    }

    private async Task ExecuteUndoScheduledTaskAsync(ActionJournalRecord record)
    {
        if (record.Metadata is null ||
            !record.Metadata.TryGetValue("taskPath", out var taskPath) ||
            !record.Metadata.TryGetValue("previousEnabled", out var prevStr) ||
            !bool.TryParse(prevStr, out var prevEnabled))
        {
            BannerMessage = "该计划任务记录缺少原始状态，无法撤销。";
            return;
        }

        var preview = new ActionPreview(
            ActionId: Guid.NewGuid(),
            Kind: ActionKind.ScheduledTaskUndo,
            Title: "撤销计划任务修改",
            Summary: $"将计划任务「{taskPath}」恢复为{(prevEnabled ? "已启用" : "已禁用")}",
            IsReversible: false,
            RiskDisclosure: "恢复计划任务状态需要一次管理员授权 (UAC)。",
            Items: [new ActionPreviewItem(taskPath, taskPath, $"恢复为 {(prevEnabled ? "已启用" : "已禁用")}")],
            CreatedAtUtc: DateTimeOffset.UtcNow);

        var confirmed = _confirmPreviewCallback(preview);
        var outcome = await _actionCoordinator.ExecuteConfirmedAsync(
            new ActionExecutionRequest(
                preview,
                PreVerifyAsync: _ => Task.FromResult(true),
                ExecuteAsync: async ct =>
                {
                    var res = await _scheduledTaskManager.SetTaskEnabledAsync(taskPath, prevEnabled, ct);
                    var status = res.Succeeded
                        ? ActionStatus.Completed
                        : (res.UserCancelledUac ? ActionStatus.NotApplied : ActionStatus.Failed);
                    return new ActionExecutionOutcome(preview.ActionId, status, res.Message, CanUndo: false);
                }),
            confirmed);

        BannerMessage = outcome.Summary;
        LoadOptimizationPage();
        LoadHistory();
    }

    private async Task ExecuteUndoPowerPlanAsync(ActionJournalRecord record)
    {
        if (record.Metadata is null ||
            !record.Metadata.TryGetValue("previousSchemeGuid", out var guidStr) ||
            !Guid.TryParse(guidStr, out var prevGuid) ||
            prevGuid == Guid.Empty)
        {
            BannerMessage = "该电源计划记录缺少原方案标识，无法撤销。";
            return;
        }

        record.Metadata.TryGetValue("previousSchemeName", out var prevName);
        var preview = new ActionPreview(
            ActionId: Guid.NewGuid(),
            Kind: ActionKind.PowerPlanSwitch,
            Title: "恢复原电源计划",
            Summary: $"恢复电源计划至「{prevName}」",
            IsReversible: false,
            RiskDisclosure: "无需管理员权限，立即生效。",
            Items: [new ActionPreviewItem(prevGuid.ToString(), prevName ?? prevGuid.ToString(), "恢复原电源计划")],
            CreatedAtUtc: DateTimeOffset.UtcNow);

        var confirmed = _confirmPreviewCallback(preview);
        var outcome = await _actionCoordinator.ExecuteConfirmedAsync(
            new ActionExecutionRequest(
                preview,
                PreVerifyAsync: _ => Task.FromResult(true),
                ExecuteAsync: _ =>
                {
                    var res = _systemOptimizer.SetActivePowerPlan(prevGuid);
                    return Task.FromResult(new ActionExecutionOutcome(preview.ActionId, res.Succeeded ? ActionStatus.Completed : ActionStatus.Failed, res.Message, CanUndo: false));
                }),
            confirmed);

        BannerMessage = outcome.Summary;
        LoadOptimizationPage();
        LoadHistory();
    }

    private async Task ExecuteUndoSystemTweakAsync(ActionJournalRecord record)
    {
        if (record.Metadata is null ||
            !record.Metadata.TryGetValue("tweakId", out var idStr) ||
            !Enum.TryParse<SystemTweakId>(idStr, out var tweakId) ||
            !record.Metadata.TryGetValue("previousApplied", out var prevStr) ||
            !bool.TryParse(prevStr, out var prevApplied))
        {
            BannerMessage = "该系统微调记录缺少原始状态，无法撤销。";
            return;
        }

        record.Metadata.TryGetValue("tweakTitle", out var title);
        var preview = new ActionPreview(
            ActionId: Guid.NewGuid(),
            Kind: ActionKind.SystemTweakToggle,
            Title: "撤销系统微调",
            Summary: $"将「{title ?? tweakId.ToString()}」恢复至修改前状态",
            IsReversible: false,
            RiskDisclosure: "仅恢复当前用户配置，无需管理员权限。",
            Items: [new ActionPreviewItem(tweakId.ToString(), title ?? tweakId.ToString(), prevApplied ? "恢复已优化" : "恢复系统默认")],
            CreatedAtUtc: DateTimeOffset.UtcNow);

        var confirmed = _confirmPreviewCallback(preview);
        var outcome = await _actionCoordinator.ExecuteConfirmedAsync(
            new ActionExecutionRequest(
                preview,
                PreVerifyAsync: _ => Task.FromResult(true),
                ExecuteAsync: _ =>
                {
                    var res = _systemOptimizer.SetSystemTweak(tweakId, prevApplied);
                    return Task.FromResult(new ActionExecutionOutcome(preview.ActionId, res.Succeeded ? ActionStatus.Completed : ActionStatus.Failed, res.Message, CanUndo: false));
                }),
            confirmed);

        BannerMessage = outcome.Summary;
        LoadOptimizationPage();
        LoadHistory();
    }
}
