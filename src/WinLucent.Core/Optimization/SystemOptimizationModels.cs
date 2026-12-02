namespace WinLucent.Core.Optimization;

public sealed record PowerPlanItem(
    Guid SchemeGuid,
    string FriendlyName,
    bool IsActive);

public enum SystemTweakId
{
    DisableExplorerSyncAds,
    DisableStartRecommendations,
    DisableWindowTransparency,
    EnableWin11ClassicContextMenu
}

public sealed record SystemTweakItem(
    SystemTweakId Id,
    string Title,
    string Description,
    bool IsApplied,
    bool RequiresExplorerRestart,
    bool IsSupportedOnCurrentOs,
    string? UnsupportedReason = null)
{
    public string StatusText => !IsSupportedOnCurrentOs
        ? (UnsupportedReason ?? "当前系统不适用")
        : (IsApplied ? "已优化" : "系统默认");
}

public sealed record ScheduledTaskItem(
    string TaskPath,
    string TaskName,
    string TriggerSummary,
    string ExecutablePath,
    bool IsEnabled,
    bool IsThirdParty)
{
    public string EnabledStatusText => IsEnabled ? "已启用" : "已禁用";
}

public sealed record HibernateStatus(
    bool IsEnabled,
    ulong HiberFileBytes)
{
    public string StatusText => IsEnabled ? "已启用" : "已关闭";
}

public sealed record SimpleOperationResult(
    bool Succeeded,
    bool UserCancelledUac,
    string Message);

public interface IScheduledTaskManager
{
    IReadOnlyList<ScheduledTaskItem> EnumerateThirdPartyTasks();
    Task<SimpleOperationResult> SetTaskEnabledAsync(string taskPath, bool enable, CancellationToken cancellationToken = default);
}

public interface ISystemOptimizer
{
    IReadOnlyList<PowerPlanItem> EnumeratePowerPlans();
    SimpleOperationResult SetActivePowerPlan(Guid schemeGuid);

    IReadOnlyList<SystemTweakItem> GetSystemTweaks();
    SimpleOperationResult SetSystemTweak(SystemTweakId tweakId, bool apply);

    HibernateStatus GetHibernateStatus();
    Task<SimpleOperationResult> SetHibernateEnabledAsync(bool enable, CancellationToken cancellationToken = default);
}
