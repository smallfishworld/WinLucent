using WinLucent.Core.Telemetry;

namespace WinLucent.Core.Diagnostics;

/// <summary>
/// 温和关闭应用窗口的安全门禁：严格拦截系统关键进程、桌面外壳、跨会话进程与自身进程。
/// </summary>
public static class ProcessCloseGuard
{
    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe",
        "dwm.exe",
        "csrss.exe",
        "svchost.exe",
        "MsMpEng.exe",
        "wininit.exe",
        "winlogon.exe",
        "services.exe",
        "lsass.exe",
        "smss.exe",
        "System",
        "Registry",
        "Memory Compression",
        "SecurityHealthService.exe"
    };

    public static (bool CanClose, string? BlockReason) Evaluate(
        ProcessSample process,
        uint currentSessionId,
        int currentProcessId)
    {
        if (process.Pid <= 4)
        {
            return (false, "系统内核进程受保护，禁止关闭。");
        }

        if (process.Pid == currentProcessId)
        {
            return (false, "不能通过听诊操作关闭 WinLucent 自身。");
        }

        if (ProtectedProcessNames.Contains(process.ProcessName))
        {
            return (false, $"进程 {process.ProcessName} 属于系统关键组件或桌面外壳，禁止关闭。");
        }

        if (process.SessionId != currentSessionId)
        {
            return (false, "跨会话或系统服务进程超出当前标准用户权限边界，禁止关闭。");
        }

        if (process.IsProtected)
        {
            return (false, "该进程为受保护或高权限进程，当前标准用户无权发送关闭请求。");
        }

        if (process.MainWindowHandle == 0)
        {
            return (false, "该进程无可见桌面主窗口，无法安全发送 WM_CLOSE 温和关闭请求。");
        }

        return (true, null);
    }

    /// <summary>
    /// 判定是否允许以当前标准用户权限安全降级目标进程的磁盘 I/O 优先级（无需可见主窗口，适用于后台同步/下载/索引子进程）。
    /// </summary>
    public static (bool CanLower, string? BlockReason) EvaluateIoPriorityThrottle(
        ProcessSample process,
        uint currentSessionId,
        int currentProcessId)
    {
        if (process.Pid <= 4)
        {
            return (false, "系统内核进程不支持调整 I/O 优先级。");
        }

        if (process.Pid == currentProcessId)
        {
            return (false, "不支持调整 WinLucent 自身优先级。");
        }

        if (ProtectedProcessNames.Contains(process.ProcessName))
        {
            return (false, $"系统关键组件 {process.ProcessName} 不支持降级 I/O 优先级。");
        }

        if (process.SessionId != currentSessionId)
        {
            return (false, "跨会话或系统服务进程超出标准用户权限边界，请前往对应系统设置调整。");
        }

        if (process.IsProtected)
        {
            return (false, "受保护或高权限进程无法以标准用户调整 I/O 优先级。");
        }

        return (true, null);
    }
}
