namespace WinLucent.Core.Optimization;

public enum ServiceSafetyTier
{
    ThirdParty,
    SafeOptionalWindows,
    CoreProtected
}

public enum ServiceStartModeKind
{
    Automatic,
    AutomaticDelayed,
    Manual,
    Disabled,
    Unknown
}

public enum ServiceRunningStateKind
{
    Running,
    Stopped,
    Paused,
    Pending
}

public sealed record WindowsServiceItem(
    string ServiceName,
    string DisplayName,
    ServiceRunningStateKind RunningState,
    ServiceStartModeKind StartMode,
    ServiceSafetyTier SafetyTier,
    int ProcessId,
    string ExecutablePath,
    string Publisher,
    string ImpactNote)
{
    public bool CanModify => SafetyTier != ServiceSafetyTier.CoreProtected;

    public string SafetyTierText => SafetyTier switch
    {
        ServiceSafetyTier.ThirdParty => "第三方服务",
        ServiceSafetyTier.SafeOptionalWindows => "可选系统服务",
        _ => "核心保护（只读）"
    };

    public string RunningStateText => RunningState switch
    {
        ServiceRunningStateKind.Running => "运行中",
        ServiceRunningStateKind.Stopped => "已停止",
        ServiceRunningStateKind.Paused => "已暂停",
        _ => "切换中"
    };

    public string StartModeText => StartMode switch
    {
        ServiceStartModeKind.Automatic => "自动",
        ServiceStartModeKind.AutomaticDelayed => "自动（延迟）",
        ServiceStartModeKind.Manual => "手动",
        ServiceStartModeKind.Disabled => "已禁用",
        _ => "未知"
    };
}

public sealed record ServiceOperationResult(
    bool Succeeded,
    bool UserCancelledUac,
    ServiceStartModeKind PreviousStartMode,
    ServiceStartModeKind AppliedStartMode,
    string Message);

public interface IWindowsServiceManager
{
    IReadOnlyList<WindowsServiceItem> EnumerateAll();
    Task<ServiceOperationResult> SetStartModeAsync(string serviceName, ServiceStartModeKind targetMode, CancellationToken cancellationToken = default);
}

/// <summary>
/// 系统服务安全分类与纵深防御门禁：
/// 1. 严禁修改任何 Windows 核心关键服务（即使提权子进程也会二次硬拦截）；
/// 2. 仅对经验证低风险的可选系统服务开放修改并强制附带副作用说明；
/// 3. 第三方非微软服务默认允许改为「手动」或「禁用」，修改前保存原启动类型供一键撤销。
/// </summary>
public static class ServiceSafetyPolicy
{
    private static readonly Dictionary<string, string> SafeOptionalWhitelist = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DiagTrack"] = "微软诊断跟踪与遥测服务。设为手动或禁用可减少后台小流量与磁盘记录，不影响系统更新。",
        ["Fax"] = "传统传真收发服务。未使用传真设备时可安全设为手动或禁用。",
        ["XblAuthManager"] = "Xbox Live 身份验证。仅限完全不玩 Xbox / 微软商店游戏的用户关闭。",
        ["XblGameSave"] = "Xbox 云存档同步。仅限不使用 Xbox 游戏存档的用户关闭。",
        ["XboxNetApiSvc"] = "Xbox Live 网络服务。仅限不玩 Xbox 联机游戏的用户关闭。",
        ["XboxGipSvc"] = "Xbox 配件管理。不使用 Xbox 手柄/配件时可设为手动。",
        ["Spooler"] = "打印后台处理程序。注意：关闭后将无法打印及导出部分虚拟 PDF 打印机，仅无打印需求时关闭。",
        ["MapsBroker"] = "离线地图下载管理器。不使用 Windows 内置地图离线包时可安全设为手动。",
        ["RetailDemo"] = "商场零售演示模式服务。个人电脑可安全禁用。",
        ["WerSvc"] = "Windows 错误报告服务。设为手动可减少程序崩溃后的后台归档上传。"
    };

    private static readonly HashSet<string> CoreProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "RpcSs", "RpcEptMapper", "DcomLaunch", "LSM", "PlugPlay", "Power", "SystemEventsBroker",
        "BrokerInfrastructure", "EventLog", "EventSystem", "CryptSvc", "SamSs", "LanmanWorkstation",
        "LanmanServer", "Dhcp", "Dnscache", "NlaSvc", "Netman", "netprofm", "nsi", "WlanSvc",
        "BFE", "MpsSvc", "WinDefend", "WdNisSvc", "SecurityHealthService", "Sense", "wscsvc",
        "Winmgmt", "Schedule", "ProfSvc", "UserManager", "AudioSrv", "AudioEndpointBuilder",
        "Themes", "UxSms", "FontCache", "TermService", "UmRdpService", "BITS", "wuauserv",
        "UsoSvc", "TrustedInstaller", "Appinfo", "VaultSvc", "KeyIso", "StateRepository",
        "CoreMessagingRegistrar", "TextInputManagementService", "SysMain", "WSearch",
        "defragsvc", "StorSvc", "vds", "VSS", "swprv", "hidserv", "DeviceInstall", "DsmSvc",
        "TimeBrokerSvc", "W32Time", "WinHttpAutoProxySvc", "iphlpsvc", "IKEEXT", "PolicyAgent",
        "bthserv", "BTAGService", "DisplayEnhancementService", "DispBrokerDesktopSvc"
    };

    public static (ServiceSafetyTier Tier, string ImpactNote) Classify(
        string serviceName,
        string executablePath,
        string publisher)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return (ServiceSafetyTier.CoreProtected, "系统服务受保护，禁止修改。");
        }

        if (SafeOptionalWhitelist.TryGetValue(serviceName, out var optionalNote))
        {
            return (ServiceSafetyTier.SafeOptionalWindows, optionalNote);
        }

        if (CoreProtectedNames.Contains(serviceName))
        {
            return (ServiceSafetyTier.CoreProtected, "Windows 核心组件服务，已锁定只读保护以防系统异常。");
        }

        // 每用户后缀服务（如 CDPUserSvc_xxxx、OneSyncSvc_xxxx）一律视为受保护系统服务
        if (serviceName.Contains('_') && IsLikelyWindowsSystemBinary(executablePath, publisher))
        {
            return (ServiceSafetyTier.CoreProtected, "Windows 会话级系统服务，已锁定只读保护。");
        }

        if (IsLikelyWindowsSystemBinary(executablePath, publisher))
        {
            return (ServiceSafetyTier.CoreProtected, "微软内置系统服务，未在白名单内，默认只读保护。");
        }

        return (ServiceSafetyTier.ThirdParty, "第三方软件后台服务。建议优先改为「手动」而非直接禁用，修改后支持一键撤销。");
    }

    public static bool IsLikelyWindowsSystemBinary(string executablePath, string publisher)
    {
        if (!string.IsNullOrWhiteSpace(publisher) &&
            publisher.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return true;
        }

        var normalized = executablePath.Replace('/', '\\');
        return normalized.Contains(@"\Windows\System32\", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains(@"\Windows\SysWOW64\", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains(@"\Windows\servicing\", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains(@"\Windows\WinSxS\", StringComparison.OrdinalIgnoreCase);
    }
}
