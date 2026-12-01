using Microsoft.Win32;
using WinLucent.Core.Startup;
using WinLucent.Platform.Windows.Startup;
using Xunit;

namespace WinLucent.Tests.Startup;

public sealed class StartupManagerTests
{
    [Fact]
    public void StartupApprovedCodec_EncodesAndDecodes12ByteProtocol()
    {
        Assert.True(StartupApprovedCodec.IsEnabled(null));

        var enabled = StartupApprovedCodec.CreateEnabledBytes();
        Assert.Equal(12, enabled.Length);
        Assert.True(StartupApprovedCodec.IsEnabled(enabled));

        var disabled = StartupApprovedCodec.CreateDisabledBytes(DateTimeOffset.UtcNow);
        Assert.Equal(12, disabled.Length);
        Assert.False(StartupApprovedCodec.IsEnabled(disabled));

        var hex = StartupApprovedCodec.EncodeSnapshot(disabled);
        var roundTrip = StartupApprovedCodec.DecodeSnapshot(hex);
        Assert.True(StartupApprovedCodec.SequenceEquals(disabled, roundTrip));
        Assert.Null(StartupApprovedCodec.DecodeSnapshot(StartupApprovedCodec.AbsentToken));
    }

    [Fact]
    public void WindowsStartupManager_DisableEnableAndConflictAwareUndo_WorksOnIsolatedRegistrySubtree()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var testKeyRoot = $@"Software\WinLucentTest_{Guid.NewGuid():N}";
        var tempStartupDir = Path.Combine(Path.GetTempPath(), "WinLucentStartup_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempStartupDir);

        try
        {
            var fakeExe = Path.Combine(tempStartupDir, "MyApp.exe");
            File.WriteAllText(fakeExe, "dummy");
            var fakeLnk = Path.Combine(tempStartupDir, "MyShortcut.lnk");
            File.WriteAllText(fakeLnk, "shortcut");

            using (var runKey = Registry.CurrentUser.CreateSubKey($@"{testKeyRoot}\Run", writable: true))
            {
                runKey!.SetValue("ChatApp", $"\"{fakeExe}\" --token=secret123 --minimized");
                runKey.SetValue("GhostApp", @"C:\NonExistent\ghost.exe --silent");
            }

            var config = new StartupStoreConfiguration(
                CurrentVersionSubKey: testKeyRoot,
                Wow6432CurrentVersionSubKey: testKeyRoot,
                UserStartupFolder: tempStartupDir,
                CommonStartupFolder: tempStartupDir,
                IncludeSystemHklm: false);

            var manager = new WindowsStartupManager(config);
            var items = manager.EnumerateAll();

            var chatItem = Assert.Single(items, i => i.Name == "ChatApp" && i.Source == StartupSourceKind.HkcuRun);
            Assert.True(chatItem.IsUserManageable);
            Assert.True(chatItem.IsEnabled);
            Assert.True(chatItem.TargetExists);
            Assert.Equal(fakeExe, chatItem.ExecutablePath);
            Assert.DoesNotContain("secret123", chatItem.ExecutablePath);

            var ghostItem = Assert.Single(items, i => i.Name == "GhostApp");
            Assert.False(ghostItem.TargetExists);

            // 1. 禁用 ChatApp -> 原 Run 值必须保留，仅写入 StartupApproved
            var disableRes = manager.SetEnabled(chatItem, enable: false);
            Assert.True(disableRes.Succeeded);
            Assert.NotNull(disableRes.WrittenBytes);
            Assert.False(StartupApprovedCodec.IsEnabled(disableRes.WrittenBytes));

            using (var runKeyCheck = Registry.CurrentUser.OpenSubKey($@"{testKeyRoot}\Run"))
            {
                Assert.NotNull(runKeyCheck?.GetValue("ChatApp"));
            }

            // 2. 正常撤销 -> 恢复为初始状态
            var undoRes = manager.UndoChange(
                StartupSourceKind.HkcuRun,
                "ChatApp",
                disableRes.PreviousBytes,
                disableRes.WrittenBytes!);
            Assert.True(undoRes.Succeeded);

            // 3. 再次禁用，然后模拟外部任务管理器修改 StartupApproved -> 撤销必须报冲突保护
            var refreshed = manager.EnumerateAll().Single(i => i.Name == "ChatApp");
            var disableAgain = manager.SetEnabled(refreshed, enable: false);
            Assert.True(disableAgain.Succeeded);

            using (var approvedKey = Registry.CurrentUser.CreateSubKey($@"{testKeyRoot}\Explorer\StartupApproved\Run", writable: true))
            {
                approvedKey!.SetValue("ChatApp", StartupApprovedCodec.CreateEnabledBytes(), RegistryValueKind.Binary);
            }

            var conflictUndo = manager.UndoChange(
                StartupSourceKind.HkcuRun,
                "ChatApp",
                disableAgain.PreviousBytes,
                disableAgain.WrittenBytes!);

            Assert.False(conflictUndo.Succeeded);
            Assert.True(conflictUndo.IsConflict);

            // 4. 启动文件夹 .lnk 禁用不移动原文件
            var lnkItem = Assert.Single(items, i => i.Name == "MyShortcut.lnk" && i.Source == StartupSourceKind.UserStartupFolder);
            var lnkDisable = manager.SetEnabled(lnkItem, enable: false);
            Assert.True(lnkDisable.Succeeded);
            Assert.True(File.Exists(fakeLnk));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(testKeyRoot, throwOnMissingSubKey: false);
            if (Directory.Exists(tempStartupDir))
            {
                Directory.Delete(tempStartupDir, recursive: true);
            }
        }
    }
}
