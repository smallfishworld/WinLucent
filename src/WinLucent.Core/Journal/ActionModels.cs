namespace WinLucent.Core.Journal;

public enum ActionKind
{
    Cleanup,
    StartupDisable,
    StartupEnable,
    StartupUndo,
    GracefulCloseApp,
    IoPriorityLower,
    IoPriorityRestore,
    RestartExplorer,
    ServiceStartModeChange,
    ServiceStartModeUndo,
    ScheduledTaskToggle,
    ScheduledTaskUndo,
    PowerPlanSwitch,
    SystemTweakToggle,
    HibernateToggle
}

public enum ActionStatus
{
    Pending,
    Completed,
    CompletedRecovered,
    PartialSuccess,
    Failed,
    ConflictAborted,
    NotApplied,
    Interrupted,
    VerificationRequired
}

public sealed record ActionPreviewItem(
    string TargetId,
    string DisplayName,
    string ChangeDescription,
    string? RiskNote = null);

public sealed record ActionPreview(
    Guid ActionId,
    ActionKind Kind,
    string Title,
    string Summary,
    bool IsReversible,
    string RiskDisclosure,
    IReadOnlyList<ActionPreviewItem> Items,
    DateTimeOffset CreatedAtUtc);

public sealed record ActionJournalRecord
{
    public int SchemaVersion { get; init; } = 1;
    public required Guid ActionId { get; init; }
    public required ActionKind Kind { get; init; }
    public required ActionStatus Status { get; init; }
    public required DateTimeOffset TimestampUtc { get; init; }
    public required string TargetSummary { get; init; }
    public required string ResultSummary { get; init; }
    public bool CanUndo { get; init; }
    public bool UsedEmergencySlot { get; init; }
    public Dictionary<string, string>? Metadata { get; init; }
    public uint Crc32 { get; init; }
}

public sealed record ActionExecutionOutcome(
    Guid ActionId,
    ActionStatus Status,
    string Summary,
    bool CanUndo,
    bool UsedEmergencySlot = false,
    Dictionary<string, string>? Metadata = null);
