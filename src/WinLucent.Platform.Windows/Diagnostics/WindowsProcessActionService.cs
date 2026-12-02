using System.Diagnostics;
using System.Runtime.InteropServices;
using WinLucent.Core.Diagnostics;

namespace WinLucent.Platform.Windows.Diagnostics;

internal static unsafe partial class NativeWindowActionMethods
{
    public const uint WmClose = 0x0010;
    public const uint SmtoAbortIfHung = 0x0002;
    public const uint Synchronize = 0x00100000;
    public const uint ProcessSetInformation = 0x0200;
    public const uint ProcessQueryLimitedInformation = 0x1000;
    public const uint WaitObject0 = 0x00000000;
    public const int ProcessIoPriorityClass = 33;

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    public static partial nint SendMessageTimeout(
        nint hWnd,
        uint msg,
        nuint wParam,
        nint lParam,
        uint fuFlags,
        uint uTimeout,
        out nuint lpdwResult);

    [LibraryImport("user32.dll", EntryPoint = "FindWindowW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint FindWindow(string? lpClassName, string? lpWindowName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        int dwProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetProcessTimes(
        nint hProcess,
        out long lpCreationTime,
        out long lpExitTime,
        out long lpKernelTime,
        out long lpUserTime);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(nint hObject);

    [LibraryImport("ntdll.dll")]
    public static partial uint NtQueryInformationProcess(
        nint processHandle,
        int processInformationClass,
        void* processInformation,
        uint processInformationLength,
        out uint returnLength);

    [LibraryImport("ntdll.dll")]
    public static partial uint NtSetInformationProcess(
        nint processHandle,
        int processInformationClass,
        void* processInformation,
        uint processInformationLength);
}

/// <summary>
/// 标准用户权限下的进程安全处置：WM_CLOSE 温和关闭、ProcessIoPriority 降级/恢复、安全重启文件管理器与系统工具直达。
/// </summary>
public sealed class WindowsProcessActionService : IProcessActionService
{
    public const int IoPriorityVeryLow = 0;
    public const int IoPriorityLow = 1;
    public const int IoPriorityNormal = 2;

    public async Task<GracefulCloseResult> RequestGracefulCloseAsync(
        int pid,
        nint mainWindowHandle,
        CancellationToken cancellationToken = default)
    {
        if (mainWindowHandle == 0)
        {
            return new GracefulCloseResult(false, false, "目标进程无可见主窗口，未发送关闭请求。");
        }

        var sent = NativeWindowActionMethods.SendMessageTimeout(
            mainWindowHandle,
            NativeWindowActionMethods.WmClose,
            0,
            0,
            NativeWindowActionMethods.SmtoAbortIfHung,
            3000,
            out _) != 0;

        if (!sent)
        {
            return new GracefulCloseResult(false, false, "窗口未响应关闭请求或无权限访问。");
        }

        var exited = await Task.Run(() =>
        {
            var hProc = NativeWindowActionMethods.OpenProcess(NativeWindowActionMethods.Synchronize, false, pid);
            if (hProc == 0)
            {
                return false;
            }
            try
            {
                var waitRes = NativeWindowActionMethods.WaitForSingleObject(hProc, 5000);
                return waitRes == NativeWindowActionMethods.WaitObject0;
            }
            finally
            {
                NativeWindowActionMethods.CloseHandle(hProc);
            }
        }, cancellationToken).ConfigureAwait(false);

        return exited
            ? new GracefulCloseResult(true, true, "已发送关闭请求，目标应用已正常退出。")
            : new GracefulCloseResult(true, false, "已发送关闭请求，应用仍在运行（可能正在等待保存确认）。");
    }

    public unsafe IoPriorityChangeResult SetProcessIoPriority(int pid, long expectedCreateTimeTicks, int targetIoPriority)
    {
        if (targetIoPriority is < IoPriorityVeryLow or > IoPriorityNormal)
        {
            return new IoPriorityChangeResult(false, -1, targetIoPriority, "仅支持在 VeryLow(0)、Low(1) 与 Normal(2) 之间调整 I/O 优先级。");
        }

        var hProc = NativeWindowActionMethods.OpenProcess(
            NativeWindowActionMethods.ProcessSetInformation | NativeWindowActionMethods.ProcessQueryLimitedInformation,
            false,
            pid);

        if (hProc == 0)
        {
            return new IoPriorityChangeResult(false, -1, targetIoPriority, $"无法以标准用户权限打开进程 PID {pid}（可能已退出或为高权限进程）。");
        }

        try
        {
            // 防 PID 复用校验：核对进程创建时间一致
            if (expectedCreateTimeTicks > 0 &&
                NativeWindowActionMethods.GetProcessTimes(hProc, out var actualCreateTime, out _, out _, out _) &&
                actualCreateTime != expectedCreateTimeTicks)
            {
                return new IoPriorityChangeResult(false, -1, targetIoPriority, $"进程 PID {pid} 已退出并被新进程复用，已中止操作。");
            }

            var currentPriority = IoPriorityNormal;
            var queryStatus = NativeWindowActionMethods.NtQueryInformationProcess(
                hProc,
                NativeWindowActionMethods.ProcessIoPriorityClass,
                &currentPriority,
                sizeof(int),
                out _);

            if (queryStatus != 0)
            {
                currentPriority = IoPriorityNormal;
            }

            var desired = targetIoPriority;
            var setStatus = NativeWindowActionMethods.NtSetInformationProcess(
                hProc,
                NativeWindowActionMethods.ProcessIoPriorityClass,
                &desired,
                sizeof(int));

            if (setStatus != 0)
            {
                return new IoPriorityChangeResult(
                    false,
                    currentPriority,
                    desired,
                    $"调整进程 PID {pid} I/O 优先级失败 (NTSTATUS 0x{setStatus:X8})。");
            }

            var verified = -1;
            _ = NativeWindowActionMethods.NtQueryInformationProcess(
                hProc,
                NativeWindowActionMethods.ProcessIoPriorityClass,
                &verified,
                sizeof(int),
                out _);

            var label = FormatPriorityName(desired);
            return new IoPriorityChangeResult(
                true,
                currentPriority,
                verified >= 0 ? verified : desired,
                $"已将进程 PID {pid} 磁盘 I/O 优先级设为「{label}」（原状态：{FormatPriorityName(currentPriority)}）。");
        }
        finally
        {
            NativeWindowActionMethods.CloseHandle(hProc);
        }
    }

    public async Task<ExplorerRestartResult> RestartExplorerAsync(CancellationToken cancellationToken = default)
    {
        return await Task.Run(async () =>
        {
            try
            {
                var currentSession = Process.GetCurrentProcess().SessionId;
                var explorers = Process.GetProcessesByName("explorer")
                    .Where(p =>
                    {
                        try { return p.SessionId == currentSession; }
                        catch { return false; }
                    })
                    .ToList();

                foreach (var proc in explorers)
                {
                    try
                    {
                        proc.Kill(entireProcessTree: false);
                        proc.WaitForExit(3000);
                    }
                    catch
                    {
                        // 忽略已退出进程
                    }
                    finally
                    {
                        proc.Dispose();
                    }
                }

                await Task.Delay(400, cancellationToken).ConfigureAwait(false);

                // 若系统未自动拉起 explorer.exe，则主动启动
                var runningAfter = Process.GetProcessesByName("explorer")
                    .Any(p =>
                    {
                        try { return p.SessionId == currentSession; }
                        catch { return false; }
                        finally { p.Dispose(); }
                    });

                if (!runningAfter)
                {
                    Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
                }

                // 最多等待 5 秒确认任务栏外壳已恢复
                for (var i = 0; i < 20; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (NativeWindowActionMethods.FindWindow("Shell_TrayWnd", null) != 0)
                    {
                        return new ExplorerRestartResult(true, "文件管理器已安全重启并恢复响应。");
                    }
                    await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                }

                return new ExplorerRestartResult(true, "已重启 explorer.exe，桌面外壳正在恢复。");
            }
            catch (Exception ex)
            {
                return new ExplorerRestartResult(false, $"重启文件管理器失败：{ex.Message}");
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public bool OpenFileLocation(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            return false;
        }

        return OpenSystemTool("explorer.exe", $"/select,\"{executablePath}\"");
    }

    public bool OpenSystemTool(string target, string? arguments = null)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = target,
                Arguments = arguments ?? string.Empty,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string FormatPriorityName(int priority) => priority switch
    {
        IoPriorityVeryLow => "极低 (VeryLow)",
        IoPriorityLow => "低 (Low)",
        IoPriorityNormal => "正常 (Normal)",
        _ => priority.ToString()
    };
}
