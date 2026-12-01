namespace WinLucent.Core.Journal;

public sealed record PendingVerificationResult(
    ActionStatus ResolvedStatus,
    string Summary,
    bool CanUndo);

public interface IPendingActionVerifier
{
    PendingVerificationResult VerifyPending(ActionJournalRecord pendingRecord);
}

/// <summary>
/// 应用启动时的崩溃恢复协调器：核实残留的 Pending 记录与紧急意图槽，永不自动重跑删除。
/// </summary>
public sealed class CrashRecoveryService
{
    private readonly IJournalStorage _storage;
    private readonly IPendingActionVerifier? _verifier;

    public CrashRecoveryService(IJournalStorage storage, IPendingActionVerifier? verifier = null)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _verifier = verifier;
    }

    public IReadOnlyList<ActionJournalRecord> ReconcileOnStartup()
    {
        var recovered = new List<ActionJournalRecord>();
        var allRecords = _storage.ReadAllRecords();

        var latestByAction = new Dictionary<Guid, ActionJournalRecord>();
        foreach (var rec in allRecords)
        {
            latestByAction[rec.ActionId] = rec;
        }

        // 1. 核查常规历史中的未完成 Pending 记录
        foreach (var rec in latestByAction.Values.Where(r => r.Status == ActionStatus.Pending))
        {
            var resolved = ResolvePendingRecord(rec);
            var reconciledRecord = rec with
            {
                Status = resolved.ResolvedStatus,
                TimestampUtc = DateTimeOffset.UtcNow,
                ResultSummary = resolved.Summary,
                CanUndo = resolved.CanUndo
            };

            _storage.TryAppendRecord(reconciledRecord, out _, out _);
            recovered.Add(reconciledRecord);
        }

        // 2. 核查预分配紧急意图槽（满盘清理中断场景）
        var slot = _storage.ReadEmergencySlot();
        if (slot is { IsActive: true })
        {
            if (!latestByAction.TryGetValue(slot.ActionId, out var existing) || existing.Status == ActionStatus.Pending)
            {
                var interrupted = new ActionJournalRecord
                {
                    ActionId = slot.ActionId,
                    Kind = slot.Kind,
                    Status = ActionStatus.Interrupted,
                    TimestampUtc = DateTimeOffset.UtcNow,
                    TargetSummary = slot.TargetSummary,
                    ResultSummary = "紧急满盘清理在写回终态前中断（部分执行或中断，状态待核实），未自动重跑删除。",
                    CanUndo = false,
                    UsedEmergencySlot = true
                };

                _storage.TryAppendRecord(interrupted, out _, out _);
                recovered.Add(interrupted);
            }

            _storage.ClearEmergencySlot();
        }

        return recovered;
    }

    private PendingVerificationResult ResolvePendingRecord(ActionJournalRecord pending)
    {
        if (pending.Kind == ActionKind.Cleanup)
        {
            return new PendingVerificationResult(
                ActionStatus.Interrupted,
                "空间清理在完成前中断（状态待核实），已保持当前文件系统现状，未自动重跑删除。",
                CanUndo: false);
        }

        if (_verifier is not null)
        {
            return _verifier.VerifyPending(pending);
        }

        return new PendingVerificationResult(
            ActionStatus.VerificationRequired,
            "上次操作未记录终态，状态待核实。",
            CanUndo: false);
    }
}
