using Microsoft.Win32;
using WinLucent.Core.Diagnostics;

namespace WinLucent.Platform.Windows.Diagnostics;

/// <summary>
/// 检测当前用户持久化映射的网络驱动器（HKCU\Network）是否已断开或超时无响应（兼容 Win10/Win11）。
/// </summary>
public sealed class WindowsNetworkDriveProbe : INetworkDriveProbe
{
    private const int ProbeTimeoutMs = 600;

    public IReadOnlyList<DisconnectedDriveInfo> DetectDisconnectedDrives()
    {
        var results = new List<DisconnectedDriveInfo>();

        using var networkKey = Registry.CurrentUser.OpenSubKey("Network", writable: false);
        if (networkKey is null)
        {
            return results;
        }

        foreach (var letter in networkKey.GetSubKeyNames())
        {
            if (string.IsNullOrWhiteSpace(letter) || letter.Length != 1)
            {
                continue;
            }

            using var driveKey = networkKey.OpenSubKey(letter, writable: false);
            var remotePath = driveKey?.GetValue("RemotePath") as string;
            if (string.IsNullOrWhiteSpace(remotePath))
            {
                continue;
            }

            var driveRoot = $"{char.ToUpperInvariant(letter[0])}:\\";
            var probeTask = Task.Run(() =>
            {
                try
                {
                    return Directory.Exists(driveRoot);
                }
                catch
                {
                    return false;
                }
            });

            if (!probeTask.Wait(ProbeTimeoutMs))
            {
                results.Add(new DisconnectedDriveInfo($"{char.ToUpperInvariant(letter[0])}:", remotePath, "连接超时"));
            }
            else if (!probeTask.Result)
            {
                results.Add(new DisconnectedDriveInfo($"{char.ToUpperInvariant(letter[0])}:", remotePath, "路径不可达或已断开"));
            }
        }

        return results;
    }
}
