using System.Diagnostics;
using System.Runtime.InteropServices;
using WinLucent.Core.Diagnostics;

namespace WinLucent.Platform.Windows.Diagnostics;

internal static partial class NativeWindowActionMethods
{
    public const uint WmClose = 0x0010;
    public const uint SmtoAbortIfHung = 0x0002;
    public const uint Synchronize = 0x00100000;
    public const uint WaitObject0 = 0x00000000;

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    public static partial nint SendMessageTimeout(
        nint hWnd,
        uint msg,
        nuint wParam,
        nint lParam,
        uint fuFlags,
        uint uTimeout,
        out nuint lpdwResult);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        int dwProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(nint hObject);
}

/// <summary>
/// 仅发送带超时 WM_CLOSE 的温和关闭请求（严禁调用 TerminateProcess），并支持打开文件所在位置。
/// </summary>
public sealed class WindowsProcessActionService : IProcessActionService
{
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
            return new GracefulCloseResult(false, false, "窗口未响应关闭请求或已无权限访问（已按安全策略放弃强制结束）。");
        }

        // 最多等待 5 秒观察进程是否正常退出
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
            ? new GracefulCloseResult(true, true, "已发送温和关闭请求，目标应用已正常退出。")
            : new GracefulCloseResult(true, false, "已发送温和关闭请求，但应用仍在运行（可能正弹出未保存文档确认框），未执行强制结束。");
    }

    public bool OpenFileLocation(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{executablePath}\"",
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }
}
