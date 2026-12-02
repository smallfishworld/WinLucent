using System.Runtime.InteropServices;
using WinLucent.Core.Cleanup;
using WinLucent.Platform.Windows.Telemetry;

namespace WinLucent.Platform.Windows.Cleanup;

public sealed record CleanupRootConfiguration(
    string UserProfileRoot,
    string UserTempRoot,
    string CrashDumpsRoot,
    IReadOnlyList<string> WerRoots,
    bool EnableRecycleBin = true,
    string? ExplorerCacheRoot = null)
{
    public static CleanupRootConfiguration CreateForCurrentUser()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        return new CleanupRootConfiguration(
            UserProfileRoot: profile,
            UserTempRoot: Path.Combine(localAppData, "Temp"),
            CrashDumpsRoot: Path.Combine(localAppData, "CrashDumps"),
            WerRoots:
            [
                Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportArchive"),
                Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportQueue")
            ],
            EnableRecycleBin: true,
            ExplorerCacheRoot: Path.Combine(localAppData, "Microsoft", "Windows", "Explorer"));
    }
}

/// <summary>
/// 严格执行防 TOCTOU 句柄身份绑定删除协议的安全清理引擎（绝不使用路径级 File.Delete）。
/// </summary>
public sealed unsafe class WindowsCleanupService : ICleanupService
{
    private static readonly TimeSpan TempQuietPeriod = TimeSpan.FromDays(7);
    private static readonly TimeSpan CrashDumpQuietPeriod = TimeSpan.FromHours(24);
    private static readonly TimeSpan WerQuietPeriod = TimeSpan.FromDays(7);
    private static readonly TimeSpan EmptyDirQuietPeriod = TimeSpan.FromDays(7);

    private readonly CleanupRootConfiguration _config;

    public WindowsCleanupService(CleanupRootConfiguration? config = null)
    {
        _config = config ?? CleanupRootConfiguration.CreateForCurrentUser();
    }

    public Task<CleanupScanReport> ScanAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() => ScanInternal(cancellationToken), cancellationToken);
    }

    public Task<CleanupExecutionReport> ExecuteAsync(
        CleanupScanReport scanReport,
        IReadOnlySet<CleanupCategoryKind> selectedCategories,
        nint ownerWindowHandle,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => ExecuteInternal(scanReport, selectedCategories, ownerWindowHandle, cancellationToken), cancellationToken);
    }

    private CleanupScanReport ScanInternal(CancellationToken ct)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var allFiles = new List<CleanupFileCandidate>();
        var allDirs = new List<CleanupDirectoryCandidate>();
        var summaries = new List<CleanupCategoryScanSummary>();

        summaries.Add(ScanCategory(
            CleanupCategoryKind.UserTemp,
            "用户临时文件",
            @"%LOCALAPPDATA%\Temp 下超过 7 天未修改的过期临时文件",
            defaultSelected: true,
            roots: [_config.UserTempRoot],
            quietPeriod: TempQuietPeriod,
            nowUtc,
            allFiles,
            allDirs,
            ct));

        summaries.Add(ScanCategory(
            CleanupCategoryKind.CrashDumps,
            "应用崩溃转储",
            @"%LOCALAPPDATA%\CrashDumps 下超过 24 小时的崩溃转储文件 (.dmp)",
            defaultSelected: true,
            roots: [_config.CrashDumpsRoot],
            quietPeriod: CrashDumpQuietPeriod,
            nowUtc,
            allFiles,
            allDirs,
            ct));

        summaries.Add(ScanCategory(
            CleanupCategoryKind.WerReports,
            "Windows 错误报告归档",
            @"%LOCALAPPDATA%\Microsoft\Windows\WER 超过 7 天的错误报告归档与队列",
            defaultSelected: true,
            roots: _config.WerRoots,
            quietPeriod: WerQuietPeriod,
            nowUtc,
            allFiles,
            allDirs,
            ct));

        if (!string.IsNullOrWhiteSpace(_config.ExplorerCacheRoot))
        {
            summaries.Add(ScanCategory(
                CleanupCategoryKind.ThumbnailCache,
                "资源管理器缩略图缓存",
                @"%LOCALAPPDATA%\Microsoft\Windows\Explorer 下超过 24 小时的缩略图缓存（默认不勾选，正在使用的缓存自动跳过）",
                defaultSelected: false,
                roots: [_config.ExplorerCacheRoot],
                quietPeriod: CrashDumpQuietPeriod,
                nowUtc,
                allFiles,
                allDirs,
                ct,
                fileNamePrefixFilter: "thumbcache_"));
        }

        summaries.Add(ScanRecycleBin());

        return new CleanupScanReport(nowUtc, summaries, allFiles, allDirs);
    }

    private CleanupCategoryScanSummary ScanCategory(
        CleanupCategoryKind kind,
        string displayName,
        string description,
        bool defaultSelected,
        IReadOnlyList<string> roots,
        TimeSpan quietPeriod,
        DateTimeOffset nowUtc,
        List<CleanupFileCandidate> allFiles,
        List<CleanupDirectoryCandidate> allDirs,
        CancellationToken ct,
        string? fileNamePrefixFilter = null)
    {
        var categoryFiles = new List<CleanupFileCandidate>();
        var skips = new Dictionary<CleanupSkipReason, int>();

        foreach (var root in roots)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(root))
            {
                continue;
            }

            if (!IsPathWithinUserProfileAndNoReparseChain(root))
            {
                IncrementSkip(skips, CleanupSkipReason.ReparsePointSkipped);
                continue;
            }

            WalkDirectorySafe(root, root, depth: 0, kind, quietPeriod, nowUtc, categoryFiles, allDirs, skips, ct, fileNamePrefixFilter);
        }

        allFiles.AddRange(categoryFiles);

        var totalBytes = categoryFiles.Aggregate(0UL, (acc, f) => acc + f.SizeBytes);
        var largest = categoryFiles
            .OrderByDescending(f => f.SizeBytes)
            .Take(10)
            .ToList();

        return new CleanupCategoryScanSummary(
            Kind: kind,
            DisplayName: displayName,
            Description: description,
            DefaultSelected: defaultSelected,
            IsPermanentDelete: true,
            CandidateFileCount: categoryFiles.Count,
            CandidateTotalBytes: totalBytes,
            LargestFiles: largest,
            SkippedByReason: skips);
    }

    private void WalkDirectorySafe(
        string categoryRoot,
        string currentDir,
        int depth,
        CleanupCategoryKind kind,
        TimeSpan quietPeriod,
        DateTimeOffset nowUtc,
        List<CleanupFileCandidate> categoryFiles,
        List<CleanupDirectoryCandidate> dirCandidates,
        Dictionary<CleanupSkipReason, int> skips,
        CancellationToken ct,
        string? fileNamePrefixFilter = null)
    {
        ct.ThrowIfCancellationRequested();

        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(currentDir);
        }
        catch (UnauthorizedAccessException)
        {
            IncrementSkip(skips, CleanupSkipReason.AccessDenied);
            return;
        }
        catch (IOException)
        {
            IncrementSkip(skips, CleanupSkipReason.OtherError);
            return;
        }

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();

            var attrs = NativeCleanupMethods.GetFileAttributes(entry);
            if (attrs == NativeCleanupMethods.InvalidFileAttributes)
            {
                IncrementSkip(skips, CleanupSkipReason.OtherError);
                continue;
            }

            // 严禁穿越任何重解析点（符号链接、目录联接、挂载点、云占位符）
            if ((attrs & NativeCleanupMethods.FileAttributeReparsePoint) != 0)
            {
                IncrementSkip(skips, CleanupSkipReason.ReparsePointSkipped);
                continue;
            }

            if ((attrs & NativeCleanupMethods.FileAttributeDirectory) != 0)
            {
                if (kind == CleanupCategoryKind.ThumbnailCache)
                {
                    continue;
                }
                if (kind is CleanupCategoryKind.UserTemp or CleanupCategoryKind.WerReports)
                {
                    var dirWriteUtc = Directory.GetLastWriteTimeUtc(entry);
                    dirCandidates.Add(new CleanupDirectoryCandidate(kind, entry, depth + 1, new DateTimeOffset(dirWriteUtc, TimeSpan.Zero)));
                }

                WalkDirectorySafe(categoryRoot, entry, depth + 1, kind, quietPeriod, nowUtc, categoryFiles, dirCandidates, skips, ct, fileNamePrefixFilter);
                continue;
            }

            if (!string.IsNullOrEmpty(fileNamePrefixFilter) &&
                !Path.GetFileName(entry).StartsWith(fileNamePrefixFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            InspectFileCandidateByHandle(entry, kind, quietPeriod, nowUtc, categoryFiles, skips);
        }
    }

    private static void InspectFileCandidateByHandle(
        string filePath,
        CleanupCategoryKind kind,
        TimeSpan quietPeriod,
        DateTimeOffset nowUtc,
        List<CleanupFileCandidate> categoryFiles,
        Dictionary<CleanupSkipReason, int> skips)
    {
        var handle = NativeCleanupMethods.CreateFile(
            filePath,
            NativeCleanupMethods.FileReadAttributes,
            NativeCleanupMethods.FileShareRead | NativeCleanupMethods.FileShareWrite | NativeCleanupMethods.FileShareDelete,
            0,
            NativeCleanupMethods.OpenExisting,
            NativeCleanupMethods.FileFlagOpenReparsePoint,
            0);

        if (handle == NativeCleanupMethods.InvalidHandleValue)
        {
            var err = Marshal.GetLastWin32Error();
            IncrementSkip(skips, MapWin32ErrorToSkipReason(err));
            return;
        }

        try
        {
            NativeCleanupMethods.FileBasicInfo basic;
            NativeCleanupMethods.FileStandardInfo std;
            NativeCleanupMethods.FileIdInfo id;

            if (!NativeCleanupMethods.GetFileInformationByHandleEx(handle, NativeCleanupMethods.FileBasicInfoClass, &basic, (uint)sizeof(NativeCleanupMethods.FileBasicInfo)) ||
                !NativeCleanupMethods.GetFileInformationByHandleEx(handle, NativeCleanupMethods.FileStandardInfoClass, &std, (uint)sizeof(NativeCleanupMethods.FileStandardInfo)) ||
                !NativeCleanupMethods.GetFileInformationByHandleEx(handle, NativeCleanupMethods.FileIdInfoClass, &id, (uint)sizeof(NativeCleanupMethods.FileIdInfo)))
            {
                IncrementSkip(skips, CleanupSkipReason.OtherError);
                return;
            }

            if ((basic.FileAttributes & NativeCleanupMethods.FileAttributeReparsePoint) != 0)
            {
                IncrementSkip(skips, CleanupSkipReason.ReparsePointSkipped);
                return;
            }

            if (std.Directory != 0 || (basic.FileAttributes & NativeCleanupMethods.FileAttributeDirectory) != 0)
            {
                return;
            }

            if (std.NumberOfLinks > 1)
            {
                IncrementSkip(skips, CleanupSkipReason.MultipleHardLinks);
                return;
            }

            var lastWriteUtc = DateTimeOffset.FromFileTime(basic.LastWriteTime);
            if (nowUtc - lastWriteUtc < quietPeriod)
            {
                IncrementSkip(skips, CleanupSkipReason.QuietPeriodNotMet);
                return;
            }

            var isReadOnly = (basic.FileAttributes & NativeCleanupMethods.FileAttributeReadOnly) != 0;
            categoryFiles.Add(new CleanupFileCandidate(
                Category: kind,
                FullPath: filePath,
                SizeBytes: (ulong)Math.Max(0L, std.EndOfFile),
                LastWriteTimeUtc: lastWriteUtc,
                Identity: new FileIdentity128(id.VolumeSerialNumber, id.FileIdLow, id.FileIdHigh),
                IsReadOnly: isReadOnly));
        }
        finally
        {
            NativeCleanupMethods.CloseHandle(handle);
        }
    }

    private CleanupCategoryScanSummary ScanRecycleBin()
    {
        if (!_config.EnableRecycleBin)
        {
            return new CleanupCategoryScanSummary(
                CleanupCategoryKind.RecycleBin,
                "当前用户回收站",
                "永久清空当前用户回收站（默认不勾选）",
                DefaultSelected: false,
                IsPermanentDelete: true,
                CandidateFileCount: 0,
                CandidateTotalBytes: 0,
                LargestFiles: Array.Empty<CleanupFileCandidate>(),
                SkippedByReason: new Dictionary<CleanupSkipReason, int>());
        }

        var info = new NativeCleanupMethods.ShQueryRbInfo
        {
            CbSize = (uint)sizeof(NativeCleanupMethods.ShQueryRbInfo)
        };

        var hr = NativeCleanupMethods.SHQueryRecycleBin(null, ref info);
        var count = hr == 0 ? Math.Max(0L, info.NumItems) : 0L;
        var bytes = hr == 0 ? (ulong)Math.Max(0L, info.Size) : 0UL;

        return new CleanupCategoryScanSummary(
            CleanupCategoryKind.RecycleBin,
            "当前用户回收站",
            "永久清空当前用户回收站内所有项目（默认不勾选，清空后不可恢复）",
            DefaultSelected: false,
            IsPermanentDelete: true,
            CandidateFileCount: count,
            CandidateTotalBytes: bytes,
            LargestFiles: Array.Empty<CleanupFileCandidate>(),
            SkippedByReason: new Dictionary<CleanupSkipReason, int>());
    }

    private CleanupExecutionReport ExecuteInternal(
        CleanupScanReport scanReport,
        IReadOnlySet<CleanupCategoryKind> selectedCategories,
        nint ownerWindowHandle,
        CancellationToken ct)
    {
        var systemDrive = Path.GetPathRoot(_config.UserProfileRoot) ?? @"C:\";
        var freeBefore = QueryFreeBytes(systemDrive);

        var deletedFiles = 0;
        ulong deletedBytes = 0;
        var removedEmptyDirs = 0;
        var skips = new Dictionary<CleanupSkipReason, int>();
        var nowUtc = DateTimeOffset.UtcNow;

        // 1. 句柄身份绑定删除已选分类的候选文件
        foreach (var candidate in scanReport.FileCandidates)
        {
            ct.ThrowIfCancellationRequested();
            if (!selectedCategories.Contains(candidate.Category))
            {
                continue;
            }

            if (!IsPathWithinUserProfileAndNoReparseChain(Path.GetDirectoryName(candidate.FullPath) ?? string.Empty))
            {
                IncrementSkip(skips, CleanupSkipReason.ReparsePointSkipped);
                continue;
            }

            var quietPeriod = GetQuietPeriod(candidate.Category);
            if (TryDeleteFileByVerifiedHandle(candidate, quietPeriod, nowUtc, out var skipReason))
            {
                deletedFiles++;
                deletedBytes += candidate.SizeBytes;
            }
            else if (skipReason.HasValue)
            {
                IncrementSkip(skips, skipReason.Value);
            }
        }

        // 2. 自底向上（后序）非递归移除已变空的过期子目录，严格保留各分类根目录
        var dirCandidates = scanReport.EmptyDirectoryCandidates
            .Where(d => selectedCategories.Contains(d.Category) && d.Depth > 0)
            .OrderByDescending(d => d.Depth)
            .ToList();

        foreach (var dir in dirCandidates)
        {
            ct.ThrowIfCancellationRequested();

            if (nowUtc - dir.LastWriteTimeUtc < EmptyDirQuietPeriod)
            {
                continue;
            }

            if (!IsPathWithinUserProfileAndNoReparseChain(dir.FullPath))
            {
                continue;
            }

            var attrs = NativeCleanupMethods.GetFileAttributes(dir.FullPath);
            if (attrs == NativeCleanupMethods.InvalidFileAttributes ||
                (attrs & NativeCleanupMethods.FileAttributeReparsePoint) != 0 ||
                (attrs & NativeCleanupMethods.FileAttributeDirectory) == 0)
            {
                continue;
            }

            // RemoveDirectoryW 仅在目录完全为空时由内核原子成功，非空自动返回 ERROR_DIR_NOT_EMPTY
            if (NativeCleanupMethods.RemoveDirectory(dir.FullPath))
            {
                removedEmptyDirs++;
            }
        }

        // 3. 仅当用户显式勾选回收站时执行清空
        var recycleBinEmptied = false;
        if (_config.EnableRecycleBin && selectedCategories.Contains(CleanupCategoryKind.RecycleBin))
        {
            var hr = NativeCleanupMethods.SHEmptyRecycleBin(
                ownerWindowHandle,
                null,
                NativeCleanupMethods.SherbNoConfirmation | NativeCleanupMethods.SherbNoProgressUi | NativeCleanupMethods.SherbNoSound);
            recycleBinEmptied = hr == 0;
        }

        var freeAfter = QueryFreeBytes(systemDrive);
        var freeDelta = (long)freeAfter - (long)freeBefore;

        return new CleanupExecutionReport(
            CompletedAtUtc: DateTimeOffset.UtcNow,
            DeletedFileCount: deletedFiles,
            DeletedLogicalBytes: deletedBytes,
            RemovedEmptyDirectoryCount: removedEmptyDirs,
            RecycleBinEmptied: recycleBinEmptied,
            ObservedVolumeFreeDeltaBytes: freeDelta,
            SkippedByReason: skips);
    }

    private static bool TryDeleteFileByVerifiedHandle(
        CleanupFileCandidate candidate,
        TimeSpan quietPeriod,
        DateTimeOffset nowUtc,
        out CleanupSkipReason? skipReason)
    {
        skipReason = null;

        var handle = NativeCleanupMethods.CreateFile(
            candidate.FullPath,
            NativeCleanupMethods.GenericDelete | NativeCleanupMethods.FileReadAttributes | NativeCleanupMethods.FileWriteAttributes,
            NativeCleanupMethods.FileShareRead,
            0,
            NativeCleanupMethods.OpenExisting,
            NativeCleanupMethods.FileFlagOpenReparsePoint,
            0);

        if (handle == NativeCleanupMethods.InvalidHandleValue)
        {
            skipReason = MapWin32ErrorToSkipReason(Marshal.GetLastWin32Error());
            return false;
        }

        try
        {
            NativeCleanupMethods.FileBasicInfo basic;
            NativeCleanupMethods.FileStandardInfo std;
            NativeCleanupMethods.FileIdInfo id;

            if (!NativeCleanupMethods.GetFileInformationByHandleEx(handle, NativeCleanupMethods.FileBasicInfoClass, &basic, (uint)sizeof(NativeCleanupMethods.FileBasicInfo)) ||
                !NativeCleanupMethods.GetFileInformationByHandleEx(handle, NativeCleanupMethods.FileStandardInfoClass, &std, (uint)sizeof(NativeCleanupMethods.FileStandardInfo)) ||
                !NativeCleanupMethods.GetFileInformationByHandleEx(handle, NativeCleanupMethods.FileIdInfoClass, &id, (uint)sizeof(NativeCleanupMethods.FileIdInfo)))
            {
                skipReason = CleanupSkipReason.OtherError;
                return false;
            }

            // 核对 128 位 FileId 与卷序列号，彻底拦截 TOCTOU 调包
            var actualId = new FileIdentity128(id.VolumeSerialNumber, id.FileIdLow, id.FileIdHigh);
            if (actualId != candidate.Identity)
            {
                skipReason = CleanupSkipReason.IdentityMismatch;
                return false;
            }

            if ((basic.FileAttributes & NativeCleanupMethods.FileAttributeReparsePoint) != 0)
            {
                skipReason = CleanupSkipReason.ReparsePointSkipped;
                return false;
            }

            if (std.Directory != 0 || (basic.FileAttributes & NativeCleanupMethods.FileAttributeDirectory) != 0)
            {
                skipReason = CleanupSkipReason.IdentityMismatch;
                return false;
            }

            if (std.NumberOfLinks > 1)
            {
                skipReason = CleanupSkipReason.MultipleHardLinks;
                return false;
            }

            var lastWriteUtc = DateTimeOffset.FromFileTime(basic.LastWriteTime);
            if (nowUtc - lastWriteUtc < quietPeriod)
            {
                skipReason = CleanupSkipReason.QuietPeriodNotMet;
                return false;
            }

            // 若文件带只读属性，在同一已验证句柄上清除只读位（注意属性清零时须设为 FILE_ATTRIBUTE_NORMAL）
            if ((basic.FileAttributes & NativeCleanupMethods.FileAttributeReadOnly) != 0)
            {
                var clearedAttrs = basic.FileAttributes & ~NativeCleanupMethods.FileAttributeReadOnly;
                var updatedBasic = new NativeCleanupMethods.FileBasicInfo
                {
                    CreationTime = 0,
                    LastAccessTime = 0,
                    LastWriteTime = 0,
                    ChangeTime = 0,
                    FileAttributes = clearedAttrs == 0 ? NativeCleanupMethods.FileAttributeNormal : clearedAttrs
                };
                if (!NativeCleanupMethods.SetFileInformationByHandle(
                        handle,
                        NativeCleanupMethods.FileBasicInfoClass,
                        &updatedBasic,
                        (uint)sizeof(NativeCleanupMethods.FileBasicInfo)))
                {
                    skipReason = MapWin32ErrorToSkipReason(Marshal.GetLastWin32Error());
                    return false;
                }
            }

            // 在同一句柄上提交 POSIX 语义删除（含 IgnoreReadOnly），失败时逐级回退
            var dispEx = new NativeCleanupMethods.FileDispositionInfoEx
            {
                Flags = NativeCleanupMethods.FileDispositionFlagDelete
                      | NativeCleanupMethods.FileDispositionFlagPosixSemantics
                      | NativeCleanupMethods.FileDispositionFlagIgnoreReadOnly
            };

            if (!NativeCleanupMethods.SetFileInformationByHandle(
                    handle,
                    NativeCleanupMethods.FileDispositionInfoExClass,
                    &dispEx,
                    (uint)sizeof(NativeCleanupMethods.FileDispositionInfoEx)))
            {
                dispEx.Flags = NativeCleanupMethods.FileDispositionFlagDelete | NativeCleanupMethods.FileDispositionFlagPosixSemantics;
                if (!NativeCleanupMethods.SetFileInformationByHandle(
                        handle,
                        NativeCleanupMethods.FileDispositionInfoExClass,
                        &dispEx,
                        (uint)sizeof(NativeCleanupMethods.FileDispositionInfoEx)))
                {
                    var disp = new NativeCleanupMethods.FileDispositionInfo { DeleteFile = 1 };
                    if (!NativeCleanupMethods.SetFileInformationByHandle(
                            handle,
                            NativeCleanupMethods.FileDispositionInfoClass,
                            &disp,
                            (uint)sizeof(NativeCleanupMethods.FileDispositionInfo)))
                    {
                        skipReason = MapWin32ErrorToSkipReason(Marshal.GetLastWin32Error());
                        return false;
                    }
                }
            }

            return true;
        }
        finally
        {
            NativeCleanupMethods.CloseHandle(handle);
        }
    }

    internal bool IsPathWithinUserProfileAndNoReparseChain(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var fullProfile = Path.GetFullPath(_config.UserProfileRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullTarget = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);

        if (!fullTarget.StartsWith(fullProfile, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(fullTarget + Path.DirectorySeparatorChar, fullProfile, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // 逐级向上核验父目录链无任何重解析点
        var current = fullTarget;
        while (!string.IsNullOrEmpty(current))
        {
            var attrs = NativeCleanupMethods.GetFileAttributes(current);
            if (attrs == NativeCleanupMethods.InvalidFileAttributes ||
                (attrs & NativeCleanupMethods.FileAttributeReparsePoint) != 0)
            {
                return false;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            current = parent;
        }

        return true;
    }

    private static TimeSpan GetQuietPeriod(CleanupCategoryKind kind) => kind switch
    {
        CleanupCategoryKind.UserTemp => TempQuietPeriod,
        CleanupCategoryKind.CrashDumps => CrashDumpQuietPeriod,
        CleanupCategoryKind.WerReports => WerQuietPeriod,
        CleanupCategoryKind.ThumbnailCache => CrashDumpQuietPeriod,
        _ => TempQuietPeriod
    };

    private static CleanupSkipReason MapWin32ErrorToSkipReason(int err) => err switch
    {
        NativeCleanupMethods.ErrorSharingViolation or NativeCleanupMethods.ErrorLockViolation => CleanupSkipReason.InUseOrLocked,
        NativeCleanupMethods.ErrorAccessDenied => CleanupSkipReason.AccessDenied,
        _ => CleanupSkipReason.OtherError
    };

    private static void IncrementSkip(Dictionary<CleanupSkipReason, int> dict, CleanupSkipReason reason)
    {
        dict[reason] = dict.TryGetValue(reason, out var c) ? c + 1 : 1;
    }

    private static ulong QueryFreeBytes(string driveRoot) =>
        NativeTelemetryMethods.GetDiskFreeSpaceEx(driveRoot, out var free, out _, out _) ? free : 0UL;
}
