using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using WinLucent.Core.Optimization;

namespace WinLucent.Platform.Windows.Optimization;

internal static unsafe partial class NativePowerMethods
{
    public const uint AccessScheme = 16;

    [LibraryImport("powrprof.dll")]
    public static partial uint PowerGetActiveScheme(nint userRootPowerKey, out nint activePolicyGuid);

    [LibraryImport("powrprof.dll")]
    public static partial uint PowerSetActiveScheme(nint userRootPowerKey, in Guid schemeGuid);

    [LibraryImport("powrprof.dll")]
    public static partial uint PowerEnumerate(
        nint rootPowerKey,
        nint schemeGuid,
        nint subGroupOfPowerSettingsGuid,
        uint accessFlags,
        uint index,
        void* buffer,
        ref uint bufferSize);

    [LibraryImport("powrprof.dll")]
    public static partial uint PowerReadFriendlyName(
        nint rootPowerKey,
        in Guid schemeGuid,
        nint subGroupOfPowerSettingsGuid,
        nint powerSettingGuid,
        void* buffer,
        ref uint bufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint LocalFree(nint hMem);
}

/// <summary>
/// 电源计划切换（免 UAC）、Win10/Win11 体验微调（纯 HKCU，免 UAC 可撤销）与休眠文件检测/切换。
/// </summary>
public sealed class WindowsSystemOptimizer : ISystemOptimizer
{
    private const string ExplorerAdvKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string ContentDeliveryKey = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string Win11ClassicMenuClsidKey = @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}";
    private const string Win11ClassicMenuInprocKey = @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32";

    public unsafe IReadOnlyList<PowerPlanItem> EnumeratePowerPlans()
    {
        var plans = new List<PowerPlanItem>();
        Guid activeGuid = Guid.Empty;

        if (NativePowerMethods.PowerGetActiveScheme(0, out var activePtr) == 0 && activePtr != 0)
        {
            try
            {
                activeGuid = *(Guid*)activePtr;
            }
            finally
            {
                NativePowerMethods.LocalFree(activePtr);
            }
        }

        for (uint idx = 0; idx < 32; idx++)
        {
            Guid schemeGuid;
            uint size = (uint)sizeof(Guid);
            var res = NativePowerMethods.PowerEnumerate(0, 0, 0, NativePowerMethods.AccessScheme, idx, &schemeGuid, ref size);
            if (res != 0)
            {
                break;
            }

            var name = ReadFriendlyPowerName(schemeGuid);
            plans.Add(new PowerPlanItem(schemeGuid, name, schemeGuid == activeGuid));
        }

        return plans;
    }

    public SimpleOperationResult SetActivePowerPlan(Guid schemeGuid)
    {
        var status = NativePowerMethods.PowerSetActiveScheme(0, in schemeGuid);
        if (status == 0)
        {
            var name = ReadFriendlyPowerName(schemeGuid);
            return new SimpleOperationResult(true, false, $"已切换电源计划至「{name}」。");
        }

        return new SimpleOperationResult(false, false, $"切换电源计划失败 (Win32 {status})。");
    }

    public IReadOnlyList<SystemTweakItem> GetSystemTweaks()
    {
        var isWin11 = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

        return
        [
            new SystemTweakItem(
                SystemTweakId.DisableExplorerSyncAds,
                "关闭文件管理器推广通知",
                "隐藏资源管理器顶部的云盘/同步推广横幅（ShowSyncProviderNotifications）。",
                IsApplied: ReadDword(ExplorerAdvKey, "ShowSyncProviderNotifications", defaultValue: 1) == 0,
                RequiresExplorerRestart: false,
                IsSupportedOnCurrentOs: true),

            new SystemTweakItem(
                SystemTweakId.DisableStartRecommendations,
                "关闭开始菜单与系统推荐内容",
                "减少开始菜单与应用建议的后台内容推送（ContentDeliveryManager）。",
                IsApplied: ReadDword(ContentDeliveryKey, "SubscribedContent-338388Enabled", defaultValue: 1) == 0 &&
                           ReadDword(ContentDeliveryKey, "SubscribedContent-338389Enabled", defaultValue: 1) == 0,
                RequiresExplorerRestart: false,
                IsSupportedOnCurrentOs: true),

            new SystemTweakItem(
                SystemTweakId.DisableWindowTransparency,
                "关闭窗口透明特效（低配机减负）",
                "关闭桌面亚克力/云母透明渲染（EnableTransparency），降低核显与桌面窗口合成开销。",
                IsApplied: ReadDword(PersonalizeKey, "EnableTransparency", defaultValue: 1) == 0,
                RequiresExplorerRestart: false,
                IsSupportedOnCurrentOs: true),

            new SystemTweakItem(
                SystemTweakId.EnableWin11ClassicContextMenu,
                "启用 Windows 11 经典右键菜单",
                "直接展开完整右键菜单，省去二次点击「显示更多选项」（重启文件管理器后生效）。",
                IsApplied: isWin11 && Registry.CurrentUser.OpenSubKey(Win11ClassicMenuInprocKey) is not null,
                RequiresExplorerRestart: true,
                IsSupportedOnCurrentOs: isWin11,
                UnsupportedReason: isWin11 ? null : "仅适用于 Windows 11")
        ];
    }

    public SimpleOperationResult SetSystemTweak(SystemTweakId tweakId, bool apply)
    {
        try
        {
            switch (tweakId)
            {
                case SystemTweakId.DisableExplorerSyncAds:
                    WriteDword(ExplorerAdvKey, "ShowSyncProviderNotifications", apply ? 0 : 1);
                    return new SimpleOperationResult(true, false, apply ? "已关闭文件管理器同步推广通知。" : "已恢复文件管理器同步通知默认设置。");

                case SystemTweakId.DisableStartRecommendations:
                    var val = apply ? 0 : 1;
                    WriteDword(ContentDeliveryKey, "SubscribedContent-338388Enabled", val);
                    WriteDword(ContentDeliveryKey, "SubscribedContent-338389Enabled", val);
                    WriteDword(ContentDeliveryKey, "SubscribedContent-353698Enabled", val);
                    return new SimpleOperationResult(true, false, apply ? "已关闭开始菜单与系统推荐内容。" : "已恢复系统推荐默认设置。");

                case SystemTweakId.DisableWindowTransparency:
                    WriteDword(PersonalizeKey, "EnableTransparency", apply ? 0 : 1);
                    return new SimpleOperationResult(true, false, apply ? "已关闭窗口透明特效。" : "已恢复窗口透明特效。");

                case SystemTweakId.EnableWin11ClassicContextMenu:
                    if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
                    {
                        return new SimpleOperationResult(false, false, "该选项仅适用于 Windows 11。");
                    }
                    if (apply)
                    {
                        using var k = Registry.CurrentUser.CreateSubKey(Win11ClassicMenuInprocKey, writable: true);
                        k?.SetValue(string.Empty, string.Empty, RegistryValueKind.String);
                        return new SimpleOperationResult(true, false, "已启用 Windows 11 经典右键菜单（重启文件管理器后立即生效）。");
                    }
                    else
                    {
                        Registry.CurrentUser.DeleteSubKeyTree(Win11ClassicMenuClsidKey, throwOnMissingSubKey: false);
                        return new SimpleOperationResult(true, false, "已恢复 Windows 11 默认右键菜单（重启文件管理器后生效）。");
                    }

                default:
                    return new SimpleOperationResult(false, false, "不支持的优化项。");
            }
        }
        catch (Exception ex)
        {
            return new SimpleOperationResult(false, false, $"写入用户配置失败：{ex.Message}");
        }
    }

    public HibernateStatus GetHibernateStatus()
    {
        var enabled = false;
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power", writable: false);
            var raw = k?.GetValue("HibernateEnabled");
            if (raw is int i)
            {
                enabled = i != 0;
            }
        }
        catch
        {
            // ignore
        }

        ulong sizeBytes = 0;
        try
        {
            var sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            var hiberPath = Path.Combine(sysRoot, "hiberfil.sys");
            if (File.Exists(hiberPath))
            {
                sizeBytes = (ulong)new FileInfo(hiberPath).Length;
                if (sizeBytes > 0) enabled = true;
            }
        }
        catch
        {
            // ignore
        }

        return new HibernateStatus(enabled, sizeBytes);
    }

    public async Task<SimpleOperationResult> SetHibernateEnabledAsync(bool enable, CancellationToken cancellationToken = default)
    {
        var req = new ElevatedOperationRequest(ElevatedOperationKind.HibernateToggle, TargetEnabled: enable);
        var (resp, cancelled) = await ElevatedOperationDispatcher.RunElevatedAsync(req, cancellationToken).ConfigureAwait(false);
        return new SimpleOperationResult(resp.Succeeded, cancelled, resp.Message);
    }

    internal static ElevatedOperationResponse ApplyHibernateElevated(bool enable)
    {
        var arg = enable ? "on" : "off";
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "powercfg.exe"),
            ArgumentList = { "/hibernate", arg },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return new ElevatedOperationResponse(false, "无法启动 powercfg.exe。");
        }

        var err = proc.StandardError.ReadToEnd();
        proc.WaitForExit(10_000);
        return proc.ExitCode == 0
            ? new ElevatedOperationResponse(true, enable ? "已重新启用系统休眠功能。" : "已关闭系统休眠并释放 hiberfil.sys 空间。")
            : new ElevatedOperationResponse(false, $"调整休眠失败 (退出码 {proc.ExitCode})：{err.Trim()}");
    }

    private static unsafe string ReadFriendlyPowerName(Guid schemeGuid)
    {
        uint size = 0;
        NativePowerMethods.PowerReadFriendlyName(0, in schemeGuid, 0, 0, null, ref size);
        if (size == 0)
        {
            return schemeGuid.ToString();
        }

        var buf = new byte[size];
        fixed (byte* pBuf = buf)
        {
            if (NativePowerMethods.PowerReadFriendlyName(0, in schemeGuid, 0, 0, pBuf, ref size) == 0 && size >= 2)
            {
                return Marshal.PtrToStringUni((nint)pBuf) ?? schemeGuid.ToString();
            }
        }

        return schemeGuid.ToString();
    }

    private static int ReadDword(string subKey, string name, int defaultValue)
    {
        using var k = Registry.CurrentUser.OpenSubKey(subKey, writable: false);
        return k?.GetValue(name) is int v ? v : defaultValue;
    }

    private static void WriteDword(string subKey, string name, int value)
    {
        using var k = Registry.CurrentUser.CreateSubKey(subKey, writable: true);
        k?.SetValue(name, value, RegistryValueKind.DWord);
    }
}
