using WinLucent.Core.Cleanup;
using WinLucent.Platform.Windows.Cleanup;
using Xunit;

namespace WinLucent.Tests.Cleanup;

public sealed class CleanupEngineTests : IDisposable
{
    private readonly string _sandboxProfile;
    private readonly string _tempRoot;
    private readonly string _dumpsRoot;
    private readonly string _werRoot;

    public CleanupEngineTests()
    {
        _sandboxProfile = Path.Combine(Path.GetTempPath(), "WinLucentCleanup_" + Guid.NewGuid().ToString("N"));
        _tempRoot = Path.Combine(_sandboxProfile, "Temp");
        _dumpsRoot = Path.Combine(_sandboxProfile, "CrashDumps");
        _werRoot = Path.Combine(_sandboxProfile, "WER");
        Directory.CreateDirectory(_tempRoot);
        Directory.CreateDirectory(_dumpsRoot);
        Directory.CreateDirectory(_werRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_sandboxProfile))
        {
            foreach (var file in Directory.EnumerateFiles(_sandboxProfile, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
            }
            Directory.Delete(_sandboxProfile, recursive: true);
        }
    }

    [Fact]
    public async Task ScanAndExecute_HandlesQuietPeriod_ReadOnly_EmptyDirs_ToctouAndLockedFiles()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // 1. 10 天前普通文件 + 10 天前只读文件（应删除）
        var oldNormal = Path.Combine(_tempRoot, "old.tmp");
        File.WriteAllText(oldNormal, "expired-temp-data");
        File.SetLastWriteTimeUtc(oldNormal, DateTime.UtcNow.AddDays(-10));

        var oldReadOnly = Path.Combine(_tempRoot, "readonly.tmp");
        File.WriteAllText(oldReadOnly, "expired-readonly-data");
        File.SetLastWriteTimeUtc(oldReadOnly, DateTime.UtcNow.AddDays(-10));
        File.SetAttributes(oldReadOnly, FileAttributes.ReadOnly);

        // 2. 2 小时前活跃文件（应排除）
        var recentFile = Path.Combine(_tempRoot, "active.tmp");
        File.WriteAllText(recentFile, "active");

        // 3. 3 天前 CrashDump（应纳入）
        var oldDump = Path.Combine(_dumpsRoot, "app.dmp");
        File.WriteAllText(oldDump, "dump-bytes");
        File.SetLastWriteTimeUtc(oldDump, DateTime.UtcNow.AddDays(-3));

        // 4. 过期空子目录（应回收）vs 近期空子目录（应保留）
        var oldEmptyDir = Path.Combine(_tempRoot, "expired-empty");
        Directory.CreateDirectory(oldEmptyDir);
        Directory.SetLastWriteTimeUtc(oldEmptyDir, DateTime.UtcNow.AddDays(-10));

        var freshEmptyDir = Path.Combine(_tempRoot, "fresh-empty");
        Directory.CreateDirectory(freshEmptyDir);

        // 5. TOCTOU 目标：扫描后替换成新文件（不同 FileId）
        var toctouPath = Path.Combine(_tempRoot, "toctou.tmp");
        File.WriteAllText(toctouPath, "original");
        File.SetLastWriteTimeUtc(toctouPath, DateTime.UtcNow.AddDays(-10));

        // 6. 锁定占用文件
        var lockedPath = Path.Combine(_tempRoot, "locked.tmp");
        File.WriteAllText(lockedPath, "locked");
        File.SetLastWriteTimeUtc(lockedPath, DateTime.UtcNow.AddDays(-10));

        var config = new CleanupRootConfiguration(_sandboxProfile, _tempRoot, _dumpsRoot, [_werRoot], EnableRecycleBin: false);
        var service = new WindowsCleanupService(config);

        var scan = await service.ScanAsync();
        Assert.Contains(scan.FileCandidates, f => f.FullPath == oldNormal);
        Assert.Contains(scan.FileCandidates, f => f.FullPath == oldReadOnly && f.IsReadOnly);
        Assert.Contains(scan.FileCandidates, f => f.FullPath == oldDump);
        Assert.DoesNotContain(scan.FileCandidates, f => f.FullPath == recentFile);

        // 模拟并发替换 TOCTOU（删除原文件再重建新文件，FileId 必然不同）
        File.Delete(toctouPath);
        File.WriteAllText(toctouPath, "replaced-after-scan");
        File.SetLastWriteTimeUtc(toctouPath, DateTime.UtcNow.AddDays(-10));

        using var exclusiveLock = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var selected = new HashSet<CleanupCategoryKind>
        {
            CleanupCategoryKind.UserTemp,
            CleanupCategoryKind.CrashDumps,
            CleanupCategoryKind.WerReports
        };

        var result = await service.ExecuteAsync(scan, selected, ownerWindowHandle: 0);

        Assert.False(File.Exists(oldNormal));
        Assert.False(File.Exists(oldReadOnly));
        Assert.False(File.Exists(oldDump));
        Assert.True(File.Exists(recentFile));
        Assert.True(File.Exists(toctouPath)); // TOCTOU 保护拦截
        Assert.True(File.Exists(lockedPath)); // 占用保护跳过
        Assert.False(Directory.Exists(oldEmptyDir));
        Assert.True(Directory.Exists(freshEmptyDir));
        Assert.True(Directory.Exists(_tempRoot)); // 根目录严格保留

        Assert.True(result.SkippedByReason.GetValueOrDefault(CleanupSkipReason.IdentityMismatch) >= 1);
        Assert.True(result.SkippedByReason.GetValueOrDefault(CleanupSkipReason.InUseOrLocked) >= 1);
    }
}
