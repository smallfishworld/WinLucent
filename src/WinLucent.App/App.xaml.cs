using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using WinLucent.App.ViewModels;
using WinLucent.App.Views;
using WinLucent.Core.Diagnostics;
using WinLucent.Core.Journal;
using WinLucent.Core.Runtime;
using WinLucent.Core.Telemetry;
using WinLucent.Platform.Windows.Cleanup;
using WinLucent.Platform.Windows.Diagnostics;
using WinLucent.Platform.Windows.Optimization;
using WinLucent.Platform.Windows.Startup;
using WinLucent.Platform.Windows.Telemetry;

namespace WinLucent.App;

public partial class App : Application
{
    private TelemetrySamplerService? _sampler;
    private ActionCoordinator? _actionCoordinator;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 按需单次 UAC 提权子进程入口：执行完毕立即退出，不创建任何界面窗口
        if (e.Args.Length >= 3 && string.Equals(e.Args[0], ElevatedOperationDispatcher.CliFlag, StringComparison.OrdinalIgnoreCase))
        {
            var exitCode = ElevatedOperationDispatcher.ExecuteElevatedEntrypoint(e.Args[1], e.Args[2]);
            Shutdown(exitCode);
            return;
        }

        base.OnStartup(e);

        // 1. 启动系统版本与 x64 架构门禁检查
        var envCheck = EnvironmentCompatibilityChecker.CheckCurrent();
        if (!envCheck.IsSupported)
        {
            MessageBox.Show(
                envCheck.FailureReason ?? "当前系统不在 WinLucent 受支持范围内。",
                "WinLucent 兼容性检查",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            Shutdown(1);
            return;
        }

        // 2. 初始化用户本地数据目录与 64 KiB 预分配紧急意图槽
        var appDataRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WinLucent");
        var journalStorage = new FileJournalStorage(appDataRoot);
        journalStorage.EnsureInitialized();

        // 3. 初始化核心服务与启动崩溃恢复核实
        var startupManager = new WindowsStartupManager();
        var recoveryService = new CrashRecoveryService(journalStorage, new StartupPendingActionVerifier(startupManager));
        _ = recoveryService.ReconcileOnStartup();

        _actionCoordinator = new ActionCoordinator(journalStorage);

        var telemetryProvider = new WindowsTelemetryProvider();
        _sampler = new TelemetrySamplerService(telemetryProvider);

        var currentSessionId = (uint)Process.GetCurrentProcess().SessionId;
        var evaluator = new DiagnosticRuleEvaluator(currentSessionId, Environment.ProcessId);
        var fileSystemProbe = new WindowsFileSystemMicroProbe(appDataRoot);
        var networkDriveProbe = new WindowsNetworkDriveProbe();
        var diagnosticsCoordinator = new TwoStageDiagnosticsCoordinator(evaluator, fileSystemProbe, networkDriveProbe);
        var cleanupService = new WindowsCleanupService();
        var processActionService = new WindowsProcessActionService();
        var serviceManager = new WindowsServiceManager();
        var scheduledTaskManager = new WindowsScheduledTaskManager();
        var systemOptimizer = new WindowsSystemOptimizer();

        MainWindow? window = null;
        var viewModel = new MainViewModel(
            sampler: _sampler,
            diagnostics: diagnosticsCoordinator,
            cleanupService: cleanupService,
            startupManager: startupManager,
            processActionService: processActionService,
            serviceManager: serviceManager,
            scheduledTaskManager: scheduledTaskManager,
            systemOptimizer: systemOptimizer,
            actionCoordinator: _actionCoordinator,
            dispatcher: Dispatcher,
            confirmPreviewCallback: preview =>
            {
                var dlg = new ActionPreviewDialog(preview)
                {
                    Owner = window
                };
                return dlg.ShowDialog() == true;
            },
            ownerHwndProvider: () => window is null ? 0 : new WindowInteropHelper(window).Handle);

        window = new MainWindow(viewModel);
        MainWindow = window;
        window.Show();

        _sampler.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _sampler?.Dispose();
        _actionCoordinator?.Dispose();
        base.OnExit(e);
    }
}
