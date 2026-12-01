using WinLucent.Core.Journal;
using Xunit;

namespace WinLucent.Tests.Journal;

public sealed class ActionCoordinatorTests : IDisposable
{
    private readonly string _tempDir;

    public ActionCoordinatorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "WinLucentTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteConfirmedAsync_WhenCancelled_HasZeroSideEffects()
    {
        var storage = new FileJournalStorage(_tempDir);
        storage.EnsureInitialized();
        using var coordinator = new ActionCoordinator(storage);

        var executed = false;
        var preview = CreatePreview(ActionKind.StartupDisable, "禁用测试启动项");
        var request = new ActionExecutionRequest(
            preview,
            PreVerifyAsync: _ => Task.FromResult(true),
            ExecuteAsync: _ =>
            {
                executed = true;
                return Task.FromResult(new ActionExecutionOutcome(preview.ActionId, ActionStatus.Completed, "ok", true));
            });

        var outcome = await coordinator.ExecuteConfirmedAsync(request, userConfirmed: false);

        Assert.Equal(ActionStatus.NotApplied, outcome.Status);
        Assert.False(executed);
        Assert.Empty(storage.ReadAllRecords());
    }

    [Fact]
    public async Task ExecuteConfirmedAsync_SerializesConcurrentSubmissions()
    {
        var storage = new FileJournalStorage(_tempDir);
        storage.EnsureInitialized();
        using var coordinator = new ActionCoordinator(storage);

        var activeCount = 0;
        var maxConcurrent = 0;

        async Task<ActionExecutionOutcome> RunOne(string label)
        {
            var preview = CreatePreview(ActionKind.StartupDisable, label);
            var req = new ActionExecutionRequest(
                preview,
                PreVerifyAsync: _ => Task.FromResult(true),
                ExecuteAsync: async ct =>
                {
                    var current = Interlocked.Increment(ref activeCount);
                    maxConcurrent = Math.Max(maxConcurrent, current);
                    await Task.Delay(60, ct);
                    Interlocked.Decrement(ref activeCount);
                    return new ActionExecutionOutcome(preview.ActionId, ActionStatus.Completed, label, true);
                });

            return await coordinator.ExecuteConfirmedAsync(req, userConfirmed: true);
        }

        var results = await Task.WhenAll(RunOne("A"), RunOne("B"), RunOne("C"));

        Assert.Equal(1, maxConcurrent);
        Assert.All(results, r => Assert.Equal(ActionStatus.Completed, r.Status));
    }

    [Fact]
    public async Task ExecuteConfirmedAsync_OnDiskFull_BlocksNonCleanup_AndUsesEmergencySlotForCleanup()
    {
        var diskFull = true;
        var storage = new FileJournalStorage(
            _tempDir,
            appendOverrideForTest: (path, line) =>
            {
                if (diskFull)
                {
                    // Win32 ERROR_DISK_FULL (112) => HRESULT 0x80070070
                    throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070));
                }
                File.AppendAllText(path, line);
                return true;
            });

        storage.EnsureInitialized();
        Assert.Equal(FileJournalStorage.EmergencySlotSizeBytes, new FileInfo(storage.EmergencySlotFilePath).Length);

        using var coordinator = new ActionCoordinator(storage);

        // 1. 非清理操作在满盘时必须阻断且不执行
        var startupExecuted = false;
        var startupPreview = CreatePreview(ActionKind.StartupDisable, "禁用 AppX");
        var startupOutcome = await coordinator.ExecuteConfirmedAsync(
            new ActionExecutionRequest(
                startupPreview,
                _ => Task.FromResult(true),
                _ =>
                {
                    startupExecuted = true;
                    return Task.FromResult(new ActionExecutionOutcome(startupPreview.ActionId, ActionStatus.Completed, "done", true));
                }),
            userConfirmed: true);

        Assert.Equal(ActionStatus.Failed, startupOutcome.Status);
        Assert.False(startupExecuted);

        // 2. 空间清理在满盘时应切换到 64 KiB 紧急槽执行，释放空间后回写常规历史并重置紧急槽
        var cleanupPreview = CreatePreview(ActionKind.Cleanup, "清理过期临时文件");
        var cleanupOutcome = await coordinator.ExecuteConfirmedAsync(
            new ActionExecutionRequest(
                cleanupPreview,
                _ => Task.FromResult(true),
                _ =>
                {
                    // 执行中检查紧急槽处于 Active 状态
                    var activeSlot = storage.ReadEmergencySlot();
                    Assert.NotNull(activeSlot);
                    Assert.True(activeSlot!.IsActive);
                    Assert.Equal(cleanupPreview.ActionId, activeSlot.ActionId);

                    // 模拟清理释放磁盘空间
                    diskFull = false;
                    return Task.FromResult(new ActionExecutionOutcome(cleanupPreview.ActionId, ActionStatus.Completed, "释放 120 MiB", false));
                }),
            userConfirmed: true);

        Assert.Equal(ActionStatus.Completed, cleanupOutcome.Status);
        Assert.True(cleanupOutcome.UsedEmergencySlot);
        Assert.Null(storage.ReadEmergencySlot()); // 已重置为 Idle

        var history = coordinator.GetLatestHistory();
        Assert.Single(history);
        Assert.Equal(cleanupPreview.ActionId, history[0].ActionId);
        Assert.True(history[0].UsedEmergencySlot);
    }

    [Fact]
    public void CrashRecoveryService_ReconcilesPendingStartupAndEmergencyCleanup()
    {
        var storage = new FileJournalStorage(_tempDir);
        storage.EnsureInitialized();

        var startupId = Guid.NewGuid();
        storage.TryAppendRecord(
            new ActionJournalRecord
            {
                ActionId = startupId,
                Kind = ActionKind.StartupDisable,
                Status = ActionStatus.Pending,
                TimestampUtc = DateTimeOffset.UtcNow.AddMinutes(-2),
                TargetSummary = "HKCU\\Run: SampleApp",
                ResultSummary = "待执行"
            },
            out _,
            out _);

        var cleanupId = Guid.NewGuid();
        Assert.True(storage.TryWriteEmergencyIntent(cleanupId, ActionKind.Cleanup, "紧急满盘清理", out _));

        var recovery = new CrashRecoveryService(
            storage,
            new StubPendingVerifier(ActionStatus.CompletedRecovered, "核实注册表已应用禁用状态", canUndo: true));

        var recovered = recovery.ReconcileOnStartup();

        Assert.Equal(2, recovered.Count);
        Assert.Contains(recovered, r => r.ActionId == startupId && r.Status == ActionStatus.CompletedRecovered && r.CanUndo);
        Assert.Contains(recovered, r => r.ActionId == cleanupId && r.Status == ActionStatus.Interrupted && !r.CanUndo);
        Assert.Null(storage.ReadEmergencySlot());
    }

    [Fact]
    public void PrivacySanitizer_StripsCommandLineSecretsFromJournal()
    {
        var storage = new FileJournalStorage(_tempDir);
        storage.EnsureInitialized();

        var rawCmd = "\"C:\\Program Files\\ChatApp\\chat.exe\" --token=secret123 --silent";
        var exeOnly = PrivacySanitizer.ExtractExecutablePathOnly(rawCmd);
        Assert.Equal(@"C:\Program Files\ChatApp\chat.exe", exeOnly);

        storage.TryAppendRecord(
            new ActionJournalRecord
            {
                ActionId = Guid.NewGuid(),
                Kind = ActionKind.StartupDisable,
                Status = ActionStatus.Completed,
                TimestampUtc = DateTimeOffset.UtcNow,
                TargetSummary = "禁用 ChatApp --token=secret123",
                ResultSummary = "已完成",
                Metadata = new Dictionary<string, string>
                {
                    ["executablePath"] = exeOnly,
                    ["commandLine"] = rawCmd,
                    ["token"] = "secret123"
                }
            },
            out _,
            out _);

        var rawFileContent = File.ReadAllText(storage.HistoryFilePath);
        Assert.DoesNotContain("secret123", rawFileContent);
        Assert.DoesNotContain("--token", rawFileContent);
        Assert.Contains("chat.exe", rawFileContent);
    }

    private static ActionPreview CreatePreview(ActionKind kind, string summary) =>
        new(
            Guid.NewGuid(),
            kind,
            summary,
            summary,
            IsReversible: kind != ActionKind.Cleanup,
            RiskDisclosure: "测试预览",
            Items: [new ActionPreviewItem("t1", summary, "测试变更")],
            CreatedAtUtc: DateTimeOffset.UtcNow);

    private sealed class StubPendingVerifier(ActionStatus status, string summary, bool canUndo) : IPendingActionVerifier
    {
        public PendingVerificationResult VerifyPending(ActionJournalRecord pendingRecord) =>
            new(status, summary, canUndo);
    }
}
