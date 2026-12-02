using System.Runtime.InteropServices;
using WinLucent.Core.Optimization;
using WinLucent.Platform.Windows.Startup;

namespace WinLucent.Platform.Windows.Optimization;

internal static unsafe partial class NativeServiceMethods
{
    public const uint ScManagerEnumerateService = 0x0004;
    public const uint ScManagerConnect = 0x0001;
    public const uint ServiceQueryConfig = 0x0001;
    public const uint ServiceChangeConfig = 0x0002;

    public const uint ServiceWin32 = 0x00000030;
    public const uint ServiceStateAll = 0x00000003;
    public const int ScEnumProcessInfo = 0;

    public const uint ServiceAutoStart = 2;
    public const uint ServiceDemandStart = 3;
    public const uint ServiceDisabled = 4;
    public const uint ServiceNoChange = 0xFFFFFFFF;

    public const uint ServiceConfigDelayedAutoStartInfo = 3;

    public const uint ServiceStopped = 1;
    public const uint ServiceRunning = 4;
    public const uint ServicePaused = 7;

    [StructLayout(LayoutKind.Sequential)]
    public struct ServiceStatusProcess
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EnumServiceStatusProcess
    {
        public nint ServiceNamePtr;
        public nint DisplayNamePtr;
        public ServiceStatusProcess Status;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct QueryServiceConfigStruct
    {
        public uint ServiceType;
        public uint StartType;
        public uint ErrorControl;
        public nint BinaryPathNamePtr;
        public nint LoadOrderGroupPtr;
        public uint TagId;
        public nint DependenciesPtr;
        public nint ServiceStartNamePtr;
        public nint DisplayNamePtr;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ServiceDelayedAutoStartInfo
    {
        public int DelayedAutostart;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint OpenSCManager(string? machineName, string? databaseName, uint desiredAccess);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint OpenService(nint hSCManager, string serviceName, uint desiredAccess);

    [LibraryImport("advapi32.dll", EntryPoint = "EnumServicesStatusExW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EnumServicesStatusEx(
        nint hSCManager,
        int infoLevel,
        uint serviceType,
        uint serviceState,
        void* lpServices,
        uint cbBufSize,
        out uint pcbBytesNeeded,
        out uint lpServicesReturned,
        ref uint lpResumeHandle,
        nint pszGroupName);

    [LibraryImport("advapi32.dll", EntryPoint = "QueryServiceConfigW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool QueryServiceConfig(
        nint hService,
        void* lpServiceConfig,
        uint cbBufSize,
        out uint pcbBytesNeeded);

    [LibraryImport("advapi32.dll", EntryPoint = "QueryServiceConfig2W", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool QueryServiceConfig2(
        nint hService,
        uint dwInfoLevel,
        void* lpBuffer,
        uint cbBufSize,
        out uint pcbBytesNeeded);

    [LibraryImport("advapi32.dll", EntryPoint = "ChangeServiceConfigW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ChangeServiceConfig(
        nint hService,
        uint dwServiceType,
        uint dwStartType,
        uint dwErrorControl,
        nint lpBinaryPathName,
        nint lpLoadOrderGroup,
        nint lpdwTagId,
        nint lpDependencies,
        nint lpServiceStartName,
        nint lpPassword,
        nint lpDisplayName);

    [LibraryImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ChangeServiceConfig2(
        nint hService,
        uint dwInfoLevel,
        void* lpInfo);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseServiceHandle(nint hSCObject);
}

/// <summary>
/// 零 UAC 枚举全机 Win32 服务并按安全等级分类，仅修改启动类型时通过按需单次 UAC 受控执行。
/// </summary>
public sealed class WindowsServiceManager : IWindowsServiceManager
{
    private readonly Dictionary<string, string> _publisherCache = new(StringComparer.OrdinalIgnoreCase);

    public unsafe IReadOnlyList<WindowsServiceItem> EnumerateAll()
    {
        var list = new List<WindowsServiceItem>();
        var scm = NativeServiceMethods.OpenSCManager(null, null, NativeServiceMethods.ScManagerEnumerateService);
        if (scm == 0)
        {
            return list;
        }

        try
        {
            uint bytesNeeded = 0;
            uint count = 0;
            uint resumeHandle = 0;

            NativeServiceMethods.EnumServicesStatusEx(
                scm,
                NativeServiceMethods.ScEnumProcessInfo,
                NativeServiceMethods.ServiceWin32,
                NativeServiceMethods.ServiceStateAll,
                null,
                0,
                out bytesNeeded,
                out count,
                ref resumeHandle,
                0);

            if (bytesNeeded == 0)
            {
                return list;
            }

            var buffer = new byte[bytesNeeded + 4096];
            resumeHandle = 0;
            fixed (byte* pBuf = buffer)
            {
                if (!NativeServiceMethods.EnumServicesStatusEx(
                        scm,
                        NativeServiceMethods.ScEnumProcessInfo,
                        NativeServiceMethods.ServiceWin32,
                        NativeServiceMethods.ServiceStateAll,
                        pBuf,
                        (uint)buffer.Length,
                        out _,
                        out count,
                        ref resumeHandle,
                        0))
                {
                    return list;
                }

                var entries = (NativeServiceMethods.EnumServiceStatusProcess*)pBuf;
                var cfgBuffer = new byte[8192];

                for (var i = 0; i < count; i++)
                {
                    var name = Marshal.PtrToStringUni(entries[i].ServiceNamePtr) ?? string.Empty;
                    var display = Marshal.PtrToStringUni(entries[i].DisplayNamePtr) ?? name;
                    if (string.IsNullOrEmpty(name))
                    {
                        continue;
                    }

                    var runningState = MapRunningState(entries[i].Status.CurrentState);
                    var pid = (int)entries[i].Status.ProcessId;
                    var (startMode, rawBinaryPath) = QueryServiceConfigSafe(scm, name, ref cfgBuffer);
                    var exePath = WindowsStartupManager.ExtractExecutablePathViaWin32(rawBinaryPath);
                    var publisher = ResolvePublisherFast(exePath);
                    var (tier, impactNote) = ServiceSafetyPolicy.Classify(name, exePath, publisher);

                    list.Add(new WindowsServiceItem(
                        ServiceName: name,
                        DisplayName: display,
                        RunningState: runningState,
                        StartMode: startMode,
                        SafetyTier: tier,
                        ProcessId: pid,
                        ExecutablePath: exePath,
                        Publisher: publisher,
                        ImpactNote: impactNote));
                }
            }
        }
        finally
        {
            NativeServiceMethods.CloseServiceHandle(scm);
        }

        // 第三方服务 -> 可选白名单 -> 核心保护；同组内按运行中优先
        return list
            .OrderBy(s => s.SafetyTier)
            .ThenByDescending(s => s.RunningState == ServiceRunningStateKind.Running)
            .ThenBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<ServiceOperationResult> SetStartModeAsync(
        string serviceName,
        ServiceStartModeKind targetMode,
        CancellationToken cancellationToken = default)
    {
        var currentItem = EnumerateAll().FirstOrDefault(s => string.Equals(s.ServiceName, serviceName, StringComparison.OrdinalIgnoreCase));
        if (currentItem is null)
        {
            return new ServiceOperationResult(false, false, ServiceStartModeKind.Unknown, targetMode, $"未找到服务「{serviceName}」。");
        }

        if (!currentItem.CanModify)
        {
            return new ServiceOperationResult(false, false, currentItem.StartMode, targetMode, $"服务「{currentItem.DisplayName}」属于系统核心受保护组件，禁止修改。");
        }

        var req = new ElevatedOperationRequest(
            ElevatedOperationKind.ServiceSetStartMode,
            TargetName: currentItem.ServiceName,
            TargetServiceMode: targetMode);

        var (resp, cancelled) = await ElevatedOperationDispatcher.RunElevatedAsync(req, cancellationToken).ConfigureAwait(false);
        return new ServiceOperationResult(
            resp.Succeeded,
            cancelled,
            resp.PreviousServiceMode != ServiceStartModeKind.Unknown ? resp.PreviousServiceMode : currentItem.StartMode,
            resp.AppliedServiceMode,
            resp.Message);
    }

    internal static unsafe ElevatedOperationResponse ApplyStartModeElevated(string serviceName, ServiceStartModeKind targetMode)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return new ElevatedOperationResponse(false, "服务名称为空。");
        }

        var scm = NativeServiceMethods.OpenSCManager(null, null, NativeServiceMethods.ScManagerConnect);
        if (scm == 0)
        {
            return new ElevatedOperationResponse(false, $"打开服务控制管理器失败 (Win32 {Marshal.GetLastWin32Error()})。");
        }

        try
        {
            var cfgBuf = new byte[8192];
            var (prevMode, rawBinaryPath) = QueryServiceConfigSafe(scm, serviceName, ref cfgBuf);
            var exePath = WindowsStartupManager.ExtractExecutablePathViaWin32(rawBinaryPath);
            var publisher = ReadPublisherDirect(exePath);
            var (tier, _) = ServiceSafetyPolicy.Classify(serviceName, exePath, publisher);

            // 纵深防御：即使在提权子进程中也严禁修改任何 CoreProtected 核心服务
            if (tier == ServiceSafetyTier.CoreProtected)
            {
                return new ElevatedOperationResponse(false, $"安全策略拦截：拒绝修改核心系统服务「{serviceName}」。", prevMode, prevMode);
            }

            var hSvc = NativeServiceMethods.OpenService(
                scm,
                serviceName,
                NativeServiceMethods.ServiceChangeConfig | NativeServiceMethods.ServiceQueryConfig);

            if (hSvc == 0)
            {
                return new ElevatedOperationResponse(false, $"无法打开服务「{serviceName}」进行修改 (Win32 {Marshal.GetLastWin32Error()})。", prevMode, prevMode);
            }

            try
            {
                var (win32StartType, delayed) = targetMode switch
                {
                    ServiceStartModeKind.Automatic => (NativeServiceMethods.ServiceAutoStart, false),
                    ServiceStartModeKind.AutomaticDelayed => (NativeServiceMethods.ServiceAutoStart, true),
                    ServiceStartModeKind.Manual => (NativeServiceMethods.ServiceDemandStart, false),
                    ServiceStartModeKind.Disabled => (NativeServiceMethods.ServiceDisabled, false),
                    _ => (NativeServiceMethods.ServiceNoChange, false)
                };

                if (win32StartType == NativeServiceMethods.ServiceNoChange)
                {
                    return new ElevatedOperationResponse(false, $"无效的目标启动类型：{targetMode}", prevMode, prevMode);
                }

                if (!NativeServiceMethods.ChangeServiceConfig(
                        hSvc,
                        NativeServiceMethods.ServiceNoChange,
                        win32StartType,
                        NativeServiceMethods.ServiceNoChange,
                        0, 0, 0, 0, 0, 0, 0))
                {
                    return new ElevatedOperationResponse(false, $"修改服务「{serviceName}」启动类型失败 (Win32 {Marshal.GetLastWin32Error()})。", prevMode, prevMode);
                }

                if (win32StartType == NativeServiceMethods.ServiceAutoStart)
                {
                    var delayedInfo = new NativeServiceMethods.ServiceDelayedAutoStartInfo { DelayedAutostart = delayed ? 1 : 0 };
                    NativeServiceMethods.ChangeServiceConfig2(
                        hSvc,
                        NativeServiceMethods.ServiceConfigDelayedAutoStartInfo,
                        &delayedInfo);
                }

                return new ElevatedOperationResponse(
                    true,
                    $"已将服务「{serviceName}」启动类型由 {prevMode} 修改为 {targetMode}。",
                    prevMode,
                    targetMode);
            }
            finally
            {
                NativeServiceMethods.CloseServiceHandle(hSvc);
            }
        }
        finally
        {
            NativeServiceMethods.CloseServiceHandle(scm);
        }
    }

    private static unsafe (ServiceStartModeKind StartMode, string BinaryPath) QueryServiceConfigSafe(
        nint scm,
        string serviceName,
        ref byte[] cfgBuffer)
    {
        var hSvc = NativeServiceMethods.OpenService(scm, serviceName, NativeServiceMethods.ServiceQueryConfig);
        if (hSvc == 0)
        {
            return (ServiceStartModeKind.Unknown, string.Empty);
        }

        try
        {
            NativeServiceMethods.QueryServiceConfig(hSvc, null, 0, out var needed);
            if (needed == 0)
            {
                return (ServiceStartModeKind.Unknown, string.Empty);
            }

            if (needed > cfgBuffer.Length)
            {
                cfgBuffer = new byte[needed + 1024];
            }

            fixed (byte* pCfg = cfgBuffer)
            {
                if (!NativeServiceMethods.QueryServiceConfig(hSvc, pCfg, (uint)cfgBuffer.Length, out _))
                {
                    return (ServiceStartModeKind.Unknown, string.Empty);
                }

                var cfg = (NativeServiceMethods.QueryServiceConfigStruct*)pCfg;
                var binPath = Marshal.PtrToStringUni(cfg->BinaryPathNamePtr) ?? string.Empty;

                var startMode = cfg->StartType switch
                {
                    NativeServiceMethods.ServiceAutoStart => IsDelayedAutoStart(hSvc)
                        ? ServiceStartModeKind.AutomaticDelayed
                        : ServiceStartModeKind.Automatic,
                    NativeServiceMethods.ServiceDemandStart => ServiceStartModeKind.Manual,
                    NativeServiceMethods.ServiceDisabled => ServiceStartModeKind.Disabled,
                    _ => ServiceStartModeKind.Unknown
                };

                return (startMode, binPath);
            }
        }
        finally
        {
            NativeServiceMethods.CloseServiceHandle(hSvc);
        }
    }

    private static unsafe bool IsDelayedAutoStart(nint hSvc)
    {
        NativeServiceMethods.ServiceDelayedAutoStartInfo info;
        return NativeServiceMethods.QueryServiceConfig2(
            hSvc,
            NativeServiceMethods.ServiceConfigDelayedAutoStartInfo,
            &info,
            (uint)sizeof(NativeServiceMethods.ServiceDelayedAutoStartInfo),
            out _) && info.DelayedAutostart != 0;
    }

    private static ServiceRunningStateKind MapRunningState(uint state) => state switch
    {
        NativeServiceMethods.ServiceRunning => ServiceRunningStateKind.Running,
        NativeServiceMethods.ServiceStopped => ServiceRunningStateKind.Stopped,
        NativeServiceMethods.ServicePaused => ServiceRunningStateKind.Paused,
        _ => ServiceRunningStateKind.Pending
    };

    private string ResolvePublisherFast(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return "未知";
        }

        if (_publisherCache.TryGetValue(exePath, out var cached))
        {
            return cached;
        }

        var pub = ReadPublisherDirect(exePath);
        _publisherCache[exePath] = pub;
        return pub;
    }

    private static unsafe string ReadPublisherDirect(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return "未知";
        }

        if (!NativeStartupMethods.CryptQueryObject(
                NativeStartupMethods.CertQueryObjectFile,
                exePath,
                NativeStartupMethods.CertQueryContentFlagPkcs7SignedEmbedded,
                NativeStartupMethods.CertQueryFormatFlagBinary,
                0,
                out _, out _, out _, out var hStore, out var hMsg, out _))
        {
            return "未签名";
        }

        try
        {
            if (hStore == 0) return "未签名";
            var pCert = NativeStartupMethods.CertEnumCertificatesInStore(hStore, 0);
            if (pCert == 0) return "未签名";
            try
            {
                Span<char> buf = stackalloc char[256];
                fixed (char* pBuf = buf)
                {
                    var len = NativeStartupMethods.CertGetNameString(
                        pCert,
                        NativeStartupMethods.CertNameSimpleDisplayType,
                        0, 0, (ushort*)pBuf, (uint)buf.Length);
                    if (len > 1)
                    {
                        return new string(pBuf, 0, (int)len - 1);
                    }
                }
            }
            finally
            {
                NativeStartupMethods.CertFreeCertificateContext(pCert);
            }
            return "已签名";
        }
        finally
        {
            if (hStore != 0) NativeStartupMethods.CertCloseStore(hStore, 0);
            if (hMsg != 0) NativeStartupMethods.CryptMsgClose(hMsg);
        }
    }
}
