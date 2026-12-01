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
}
