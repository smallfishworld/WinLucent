using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using WinLucent.Core.Telemetry;

namespace WinLucent.Platform.Windows.Telemetry;

/// <summary>
/// 基于单次 NtQuerySystemInformation(SystemProcessInformation) 快照的低开销免提权遥测采集器。
/// </summary>
public sealed unsafe class WindowsTelemetryProvider : ITelemetryProvider
{
    private readonly IPdhCounterReader _pdhReader;
    private readonly string _systemDriveRoot;
    private readonly uint _currentSessionId;
    private readonly int _logicalProcessorCount;

    private byte[] _snapshotBuffer = new byte[512 * 1024]; // 初始 512 KiB，按需倍增并长期复用
    private ulong _prevIdleTime;
    private ulong _prevKernelTime;
    private ulong _prevUserTime;
    private bool _hasSystemCpuBaseline;

    private readonly Dictionary<(int Pid, long CreateTime), PrevProcessCounters> _prevProcessCounters = [];
    private readonly Dictionary<(int Pid, long CreateTime), CachedProcessMetadata> _metadataCache = [];

    private bool _disposed;

    public WindowsTelemetryProvider(IPdhCounterReader? pdhReader = null)
    {
        _systemDriveRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        _logicalProcessorCount = Math.Max(1, Environment.ProcessorCount);
        _currentSessionId = NativeTelemetryMethods.ProcessIdToSessionId(Environment.ProcessId, out var sid) ? sid : 0;
        _pdhReader = pdhReader ?? new PdhCounterReader(_systemDriveRoot);
    }

    public TelemetryFrame CaptureFrame(SamplingMode mode, double elapsedMs, long sequenceId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var nowUtc = DateTimeOffset.UtcNow;
        var monotonic = Stopwatch.GetTimestamp();

        var systemCpu = CaptureSystemCpuPercent();
        var (availPhys, totalPhys, commitTotal, commitLimit) = CaptureMemoryMetrics();
        var (driveFree, driveTotal) = CaptureSystemDriveSpace();
        var pdh = _pdhReader.ReadNext();

        var foregroundPid = CaptureForegroundPid();
        var windowScan = CaptureVisibleMainWindowsAndExplorer();
        var explorerHealth = ProbeExplorerResponsiveness(windowScan);
        var processes = CaptureProcessSamples(elapsedMs, foregroundPid, windowScan.PidToWindow);
        var groups = ProcessAggregator.GroupByApplication(processes);

        var systemSnapshot = new SystemMetricsSnapshot(
            CpuUsagePercent: systemCpu,
            LogicalProcessorCount: _logicalProcessorCount,
            AvailablePhysicalBytes: availPhys,
            TotalPhysicalBytes: totalPhys,
            CommitTotalBytes: commitTotal,
            CommitLimitBytes: commitLimit,
            PagesInputPerSec: pdh.PagesInputPerSec,
            PageReadsPerSec: pdh.PageReadsPerSec,
            SystemDriveName: _systemDriveRoot,
            SystemDriveFreeBytes: driveFree,
            SystemDriveTotalBytes: driveTotal,
            SystemDriveReadBytesPerSec: pdh.SystemDriveReadBytesPerSec,
            SystemDriveWriteBytesPerSec: pdh.SystemDriveWriteBytesPerSec,
            SystemDriveAvgLatencyMs: pdh.SystemDriveAvgLatencyMs,
            SystemDriveQueueLength: pdh.SystemDriveQueueLength,
            SystemDriveActivePercent: pdh.SystemDriveActivePercent,
            TotalDiskAvgLatencyMs: pdh.TotalDiskAvgLatencyMs,
            TotalDiskQueueLength: pdh.TotalDiskQueueLength,
            ExplorerHealth: explorerHealth);

        return new TelemetryFrame(
            SequenceId: sequenceId,
            TimestampUtc: nowUtc,
            MonotonicTimestamp: monotonic,
            ElapsedMs: elapsedMs,
            Mode: mode,
            System: systemSnapshot,
            ForegroundPid: foregroundPid,
            Processes: processes,
            AppGroups: groups);
    }

    private double CaptureSystemCpuPercent()
    {
        if (!NativeTelemetryMethods.GetSystemTimes(out var idle, out var kernel, out var user))
        {
            return 0.0;
        }

        var idleVal = idle.ToUInt64();
        var kernelVal = kernel.ToUInt64();
        var userVal = user.ToUInt64();

        if (!_hasSystemCpuBaseline)
        {
            _prevIdleTime = idleVal;
            _prevKernelTime = kernelVal;
            _prevUserTime = userVal;
            _hasSystemCpuBaseline = true;
            return 0.0;
        }

        var deltaIdle = idleVal - _prevIdleTime;
        var deltaKernel = kernelVal - _prevKernelTime;
        var deltaUser = userVal - _prevUserTime;

        _prevIdleTime = idleVal;
        _prevKernelTime = kernelVal;
        _prevUserTime = userVal;

        var total = deltaKernel + deltaUser;
        if (total == 0)
        {
            return 0.0;
        }

        var busy = total >= deltaIdle ? total - deltaIdle : 0;
        return Math.Clamp((double)busy / total * 100.0, 0.0, 100.0);
    }

    private static (ulong AvailPhys, ulong TotalPhys, ulong CommitTotal, ulong CommitLimit) CaptureMemoryMetrics()
    {
        var mem = new NativeTelemetryMethods.MemoryStatusEx
        {
            Length = (uint)sizeof(NativeTelemetryMethods.MemoryStatusEx)
        };
        NativeTelemetryMethods.GlobalMemoryStatusEx(ref mem);

        ulong commitTotal = 0;
        ulong commitLimit = 0;
        if (NativeTelemetryMethods.GetPerformanceInfo(out var perf, (uint)sizeof(NativeTelemetryMethods.PerformanceInformation)))
        {
            var pageSize = (ulong)perf.PageSize;
            commitTotal = (ulong)perf.CommitTotal * pageSize;
            commitLimit = (ulong)perf.CommitLimit * pageSize;
        }

        return (mem.AvailPhys, mem.TotalPhys, commitTotal, commitLimit);
    }

    private (ulong FreeBytes, ulong TotalBytes) CaptureSystemDriveSpace()
    {
        if (NativeTelemetryMethods.GetDiskFreeSpaceEx(_systemDriveRoot, out var freeAvail, out var total, out _))
        {
            return (freeAvail, total);
        }

        return (0, 0);
    }

    private static int CaptureForegroundPid()
    {
        var hwnd = NativeTelemetryMethods.GetForegroundWindow();
        if (hwnd == 0)
        {
            return 0;
        }
        NativeTelemetryMethods.GetWindowThreadProcessId(hwnd, out var pid);
        return (int)pid;
    }

    private sealed class WindowScanState
    {
        public Dictionary<int, nint> PidToWindow { get; } = [];
        public List<nint> ExplorerCabinetWindows { get; } = [];
        public nint ShellDesktopWindow { get; set; }
    }

    private static WindowScanState CaptureVisibleMainWindowsAndExplorer()
    {
        var state = new WindowScanState();
        var handle = GCHandle.Alloc(state);
        try
        {
            NativeTelemetryMethods.EnumWindows(&EnumWindowCallback, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }
        return state;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int EnumWindowCallback(nint hwnd, nint lParam)
    {
        if (GCHandle.FromIntPtr(lParam).Target is not WindowScanState state)
        {
            return 1;
        }

        if (NativeTelemetryMethods.IsWindowVisible(hwnd))
        {
            NativeTelemetryMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid != 0)
            {
                state.PidToWindow.TryAdd((int)pid, hwnd);
            }

            Span<char> classBuf = stackalloc char[32];
            fixed (char* pClass = classBuf)
            {
                var len = NativeTelemetryMethods.GetClassName(hwnd, (ushort*)pClass, classBuf.Length);
                if (len > 0)
                {
                    var className = classBuf[..len];
                    if (className.SequenceEqual("CabinetWClass"))
                    {
                        state.ExplorerCabinetWindows.Add(hwnd);
                    }
                    else if (state.ShellDesktopWindow == 0 && className.SequenceEqual("Progman"))
                    {
                        state.ShellDesktopWindow = hwnd;
                    }
                }
            }
        }
        return 1;
    }

    private static ExplorerHealthSnapshot ProbeExplorerResponsiveness(WindowScanState scan)
    {
        var targets = scan.ExplorerCabinetWindows;
        var openCount = targets.Count;
        var hasShell = openCount > 0 || scan.ShellDesktopWindow != 0;
        if (!hasShell)
        {
            return new ExplorerHealthSnapshot(false, 0, false, 0);
        }

        var isAnyHung = false;
        double maxLatencyMs = 0;

        // 优先探测已打开的文件管理器窗口（最多 4 个以严控单帧耗时）；若未打开则探测桌面外壳 Progman
        var probeCount = Math.Min(openCount, 4);
        for (var i = 0; i < probeCount; i++)
        {
            var (hung, latency) = ProbeSingleWindow(targets[i]);
            if (hung) isAnyHung = true;
            if (latency > maxLatencyMs) maxLatencyMs = latency;
        }

        if (probeCount == 0 && scan.ShellDesktopWindow != 0)
        {
            var (hung, latency) = ProbeSingleWindow(scan.ShellDesktopWindow);
            isAnyHung = hung;
            maxLatencyMs = latency;
        }

        return new ExplorerHealthSnapshot(true, openCount, isAnyHung, maxLatencyMs);
    }

    private static (bool IsHung, double LatencyMs) ProbeSingleWindow(nint hwnd)
    {
        if (NativeTelemetryMethods.IsHungAppWindow(hwnd))
        {
            return (true, 250.0);
        }

        var sw = Stopwatch.StartNew();
        var res = NativeTelemetryMethods.SendMessageTimeout(
            hwnd,
            NativeTelemetryMethods.WmNull,
            0,
            0,
            NativeTelemetryMethods.SmtoAbortIfHung,
            250,
            out _);
        sw.Stop();

        return (res == 0, sw.Elapsed.TotalMilliseconds);
    }

    private IReadOnlyList<ProcessSample> CaptureProcessSamples(
        double elapsedMs,
        int foregroundPid,
        Dictionary<int, nint> visibleWindows)
    {
        QueryProcessSnapshotBuffer();

        var results = new List<ProcessSample>(256);
        var activeKeys = new HashSet<(int Pid, long CreateTime)>();
        var elapsedSec = elapsedMs > 0 ? elapsedMs / 1000.0 : 0.0;
        // 100ns ticks per second = 10_000_000
        var totalCpuTicksAvailable = elapsedSec * 10_000_000.0 * _logicalProcessorCount;

        fixed (byte* basePtr = _snapshotBuffer)
        {
            var offset = 0u;
            while (true)
            {
                var info = (NativeTelemetryMethods.SystemProcessInformation*)(basePtr + offset);
                var pid = (int)info->UniqueProcessId;
                var parentPid = (int)info->InheritedFromUniqueProcessId;
                var sessionId = info->SessionId;
                var createTime = info->CreateTime;

                if (pid != 0) // 跳过 System Idle Process
                {
                    var key = (pid, createTime);
                    activeKeys.Add(key);

                    var imageName = ReadUnicodeString(info->ImageName);
                    if (string.IsNullOrEmpty(imageName))
                    {
                        imageName = pid == 4 ? "System" : $"PID {pid}";
                    }

                    var totalProcTime = info->KernelTime + info->UserTime;
                    var readBytes = info->ReadTransferCount;
                    var writeBytes = info->WriteTransferCount;
                    var totalIoOps = info->ReadOperationCount + info->WriteOperationCount + info->OtherOperationCount;

                    double cpuPercent = 0;
                    double diskReadRate = 0;
                    double diskWriteRate = 0;
                    double ioOpsPerSec = 0;

                    if (_prevProcessCounters.TryGetValue(key, out var prev) && elapsedSec > 0.05)
                    {
                        var deltaCpu = totalProcTime - prev.TotalCpuTime;
                        if (deltaCpu > 0 && totalCpuTicksAvailable > 0)
                        {
                            cpuPercent = Math.Clamp(deltaCpu / totalCpuTicksAvailable * 100.0, 0.0, 100.0);
                        }

                        var deltaRead = readBytes - prev.ReadTransferCount;
                        var deltaWrite = writeBytes - prev.WriteTransferCount;
                        var deltaOps = totalIoOps - prev.TotalIoOperationCount;
                        if (deltaRead > 0)
                        {
                            diskReadRate = deltaRead / elapsedSec;
                        }
                        if (deltaWrite > 0)
                        {
                            diskWriteRate = deltaWrite / elapsedSec;
                        }
                        if (deltaOps > 0)
                        {
                            ioOpsPerSec = deltaOps / elapsedSec;
                        }
                    }

                    _prevProcessCounters[key] = new PrevProcessCounters(totalProcTime, readBytes, writeBytes, totalIoOps);

                    var meta = GetOrResolveMetadata(key, pid, sessionId, imageName);
                    var isForeground = pid == foregroundPid && pid != 0;
                    visibleWindows.TryGetValue(pid, out var mainHwnd);

                    var category = isForeground
                        ? ProcessCategory.ForegroundApp
                        : (meta.IsProtected || sessionId != _currentSessionId
                            ? ProcessCategory.SystemOrProtected
                            : ProcessCategory.BackgroundProcess);

                    results.Add(new ProcessSample(
                        Pid: pid,
                        ParentPid: parentPid,
                        SessionId: sessionId,
                        CreateTimeTicks: createTime,
                        ProcessName: imageName,
                        DisplayName: meta.DisplayName,
                        ExecutablePath: meta.ExecutablePath,
                        IsProtected: meta.IsProtected,
                        IsForeground: isForeground,
                        Category: category,
                        CpuPercent: cpuPercent,
                        PrivateWorkingSetBytes: (ulong)Math.Max(0L, info->WorkingSetPrivateSize),
                        DiskReadBytesPerSec: diskReadRate,
                        DiskWriteBytesPerSec: diskWriteRate,
                        MainWindowHandle: mainHwnd,
                        IoOpsPerSec: ioOpsPerSec));
                }

                if (info->NextEntryOffset == 0)
                {
                    break;
                }
                offset += info->NextEntryOffset;
            }
        }

        // 清理已退出进程的缓存条目，防止 24 小时运行字典缓慢增长
        PruneExitedProcesses(activeKeys);

        results.Sort((a, b) =>
        {
            var cmp = b.CpuPercent.CompareTo(a.CpuPercent);
            return cmp != 0 ? cmp : b.PrivateWorkingSetBytes.CompareTo(a.PrivateWorkingSetBytes);
        });

        return results;
    }

    private void QueryProcessSnapshotBuffer()
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            fixed (byte* ptr = _snapshotBuffer)
            {
                var status = NativeTelemetryMethods.NtQuerySystemInformation(
                    NativeTelemetryMethods.SystemProcessInformationClass,
                    ptr,
                    (uint)_snapshotBuffer.Length,
                    out var required);

                if (status == 0)
                {
                    return;
                }

                if (status == NativeTelemetryMethods.StatusInfoLengthMismatch)
                {
                    var nextSize = Math.Max(_snapshotBuffer.Length * 2, (int)required + 65_536);
                    _snapshotBuffer = new byte[nextSize];
                    continue;
                }

                return;
            }
        }
    }

    private CachedProcessMetadata GetOrResolveMetadata(
        (int Pid, long CreateTime) key,
        int pid,
        uint sessionId,
        string imageName)
    {
        if (_metadataCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var defaultDisplay = Path.GetFileNameWithoutExtension(imageName);

        // 非当前会话的系统进程默认跳过路径查询，避免无意义的 ACCESS_DENIED
        if (sessionId != _currentSessionId || pid <= 4)
        {
            var sysMeta = new CachedProcessMetadata(null, defaultDisplay, IsProtected: true);
            _metadataCache[key] = sysMeta;
            return sysMeta;
        }

        var hProcess = NativeTelemetryMethods.OpenProcess(
            NativeTelemetryMethods.ProcessQueryLimitedInformation,
            false,
            pid);

        if (hProcess == 0)
        {
            var protectedMeta = new CachedProcessMetadata(null, defaultDisplay, IsProtected: true);
            _metadataCache[key] = protectedMeta;
            return protectedMeta;
        }

        try
        {
            Span<char> pathBuf = stackalloc char[1024];
            var size = (uint)pathBuf.Length;
            string? exePath = null;
            fixed (char* pBuf = pathBuf)
            {
                if (NativeTelemetryMethods.QueryFullProcessImageName(hProcess, 0, (ushort*)pBuf, ref size) && size > 0)
                {
                    exePath = new string(pBuf, 0, (int)size);
                }
            }

            var displayName = defaultDisplay;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                try
                {
                    var fvi = FileVersionInfo.GetVersionInfo(exePath);
                    if (!string.IsNullOrWhiteSpace(fvi.FileDescription))
                    {
                        displayName = fvi.FileDescription.Trim();
                    }
                }
                catch
                {
                    // 文件版本信息不可读时回退进程名
                }
            }

            var resolved = new CachedProcessMetadata(exePath, displayName, IsProtected: exePath is null);
            _metadataCache[key] = resolved;
            return resolved;
        }
        finally
        {
            NativeTelemetryMethods.CloseHandle(hProcess);
        }
    }

    private void PruneExitedProcesses(HashSet<(int Pid, long CreateTime)> activeKeys)
    {
        if (_prevProcessCounters.Count > activeKeys.Count + 64)
        {
            foreach (var k in _prevProcessCounters.Keys.Where(k => !activeKeys.Contains(k)).ToList())
            {
                _prevProcessCounters.Remove(k);
            }
        }

        if (_metadataCache.Count > activeKeys.Count + 64)
        {
            foreach (var k in _metadataCache.Keys.Where(k => !activeKeys.Contains(k)).ToList())
            {
                _metadataCache.Remove(k);
            }
        }
    }

    private static string ReadUnicodeString(NativeTelemetryMethods.UnicodeString us)
    {
        if (us.Buffer == 0 || us.Length == 0)
        {
            return string.Empty;
        }

        return new string((char*)us.Buffer, 0, us.Length / 2);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _pdhReader.Dispose();
    }

    private readonly record struct PrevProcessCounters(
        long TotalCpuTime,
        long ReadTransferCount,
        long WriteTransferCount,
        long TotalIoOperationCount);
    private readonly record struct CachedProcessMetadata(string? ExecutablePath, string DisplayName, bool IsProtected);
}
