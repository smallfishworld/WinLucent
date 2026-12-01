namespace WinLucent.Core.Journal;

public sealed record ActionExecutionRequest(
    ActionPreview Preview,
    Func<CancellationToken, Task<bool>> PreVerifyAsync,
    Func<CancellationToken, Task<ActionExecutionOutcome>> ExecuteAsync,
    Dictionary<string, string>? PendingMetadata = null);

/// <summary>
/// 统一修改协调器：保证全局串行执行、预览确认、执行前状态复核、预写意图日志及满盘紧急槽降级。
/// </summary>
public sealed class ActionCoordinator : IDisposable
{
    private readonly IJournalStorage _storage;
    private readonly SemaphoreSlim _executionLock = new(1, 1);

    public ActionCoordinator(IJournalStorage storage)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
    }

    public async Task<ActionExecutionOutcome> ExecuteConfirmedAsync(
        ActionExecutionRequest request,
        bool userConfirmed,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!userConfirmed)
        {
            return new ActionExecutionOutcome(
                request.Preview.ActionId,
                ActionStatus.NotApplied,
                "用户已取消操作，未对系统进行任何修改。",
                CanUndo: false);
        }

        await _executionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 1. 执行前目标状态复核（防漂移）
            var stillValid = await request.PreVerifyAsync(cancellationToken).ConfigureAwait(false);
            if (!stillValid)
            {
                return new ActionExecutionOutcome(
                    request.Preview.ActionId,
                    ActionStatus.ConflictAborted,
                    "目标状态在确认前已被外部更改，已中止操作。请刷新后重新预览。",
                    CanUndo: false);
            }

            // 2. 预写 Pending 意图记录并刷盘
            var pendingRecord = new ActionJournalRecord
            {
                ActionId = request.Preview.ActionId,
                Kind = request.Preview.Kind,
                Status = ActionStatus.Pending,
                TimestampUtc = DateTimeOffset.UtcNow,
                TargetSummary = request.Preview.Summary,
                ResultSummary = "待执行（意图已落盘）",
                CanUndo = false,
                Metadata = request.PendingMetadata
            };

            var usedEmergencySlot = false;
            if (!_storage.TryAppendRecord(pendingRecord, out var isDiskFull, out var writeError))
            {
                if (isDiskFull && request.Preview.Kind == ActionKind.Cleanup)
                {
                    if (!_storage.TryWriteEmergencyIntent(
                            request.Preview.ActionId,
                            request.Preview.Kind,
                            request.Preview.Summary,
                            out var slotError))
                    {
                        return new ActionExecutionOutcome(
                            request.Preview.ActionId,
                            ActionStatus.Failed,
                            $"磁盘已满且紧急意图槽不可写（{slotError}），为确保安全已中止清理。",
                            CanUndo: false);
                    }

                    usedEmergencySlot = true;
                }
                else
                {
                    return new ActionExecutionOutcome(
                        request.Preview.ActionId,
                        ActionStatus.Failed,
                        $"操作历史记录写入失败（{writeError}），已中止执行，系统未被修改。",
                        CanUndo: false);
                }
            }

            // 3. 执行实际系统变更
            ActionExecutionOutcome outcome;
            try
            {
                outcome = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                outcome = new ActionExecutionOutcome(
                    request.Preview.ActionId,
                    ActionStatus.Failed,
                    $"执行过程中发生异常：{ex.Message}",
                    CanUndo: false,
                    UsedEmergencySlot: usedEmergencySlot);
            }

            outcome = outcome with { UsedEmergencySlot = usedEmergencySlot };

            // 4. 写入终态历史记录并释放紧急槽
            var finalRecord = new ActionJournalRecord
            {
                ActionId = request.Preview.ActionId,
                Kind = request.Preview.Kind,
                Status = outcome.Status,
                TimestampUtc = DateTimeOffset.UtcNow,
                TargetSummary = request.Preview.Summary,
                ResultSummary = outcome.Summary,
                CanUndo = outcome.CanUndo,
                UsedEmergencySlot = usedEmergencySlot,
                Metadata = outcome.Metadata ?? request.PendingMetadata
            };

            _storage.TryAppendRecord(finalRecord, out _, out _);
            if (usedEmergencySlot)
            {
                _storage.ClearEmergencySlot();
            }

            return outcome;
        }
        finally
        {
            _executionLock.Release();
        }
    }

    public IReadOnlyList<ActionJournalRecord> GetLatestHistory()
    {
        var all = _storage.ReadAllRecords();
        var latestByAction = new Dictionary<Guid, ActionJournalRecord>();
        foreach (var rec in all)
        {
            latestByAction[rec.ActionId] = rec;
        }

        return latestByAction.Values
            .OrderByDescending(r => r.TimestampUtc)
            .ToList();
    }

    public void Dispose()
    {
        _executionLock.Dispose();
    }
}
