using WinLucent.Core.Optimization;
using WinLucent.Platform.Windows.Optimization;
using Xunit;

namespace WinLucent.Tests.Optimization;

public sealed class OptimizationTests
{
    [Theory]
    [InlineData("RpcSs", @"C:\Windows\System32\svchost.exe", "Microsoft Windows", ServiceSafetyTier.CoreProtected)]
    [InlineData("WinDefend", @"C:\ProgramData\Microsoft\Windows Defender\MsMpEng.exe", "Microsoft Corporation", ServiceSafetyTier.CoreProtected)]
    [InlineData("EventLog", @"C:\Windows\System32\svchost.exe", "Microsoft Windows", ServiceSafetyTier.CoreProtected)]
    [InlineData("WlanSvc", @"C:\Windows\System32\svchost.exe", "Microsoft Windows", ServiceSafetyTier.CoreProtected)]
    [InlineData("WSearch", @"C:\Windows\System32\SearchIndexer.exe", "Microsoft Windows", ServiceSafetyTier.CoreProtected)]
    [InlineData("SysMain", @"C:\Windows\System32\svchost.exe", "Microsoft Windows", ServiceSafetyTier.CoreProtected)]
    [InlineData("CDPUserSvc_1f2a3", @"C:\Windows\System32\svchost.exe", "Microsoft Windows", ServiceSafetyTier.CoreProtected)]
    [InlineData("DiagTrack", @"C:\Windows\System32\svchost.exe", "Microsoft Windows", ServiceSafetyTier.SafeOptionalWindows)]
    [InlineData("Fax", @"C:\Windows\System32\fxssvc.exe", "Microsoft Windows", ServiceSafetyTier.SafeOptionalWindows)]
    [InlineData("Spooler", @"C:\Windows\System32\spoolsv.exe", "Microsoft Windows", ServiceSafetyTier.SafeOptionalWindows)]
    [InlineData("XblAuthManager", @"C:\Windows\System32\svchost.exe", "Microsoft Windows", ServiceSafetyTier.SafeOptionalWindows)]
    [InlineData("VendorUpdaterSvc", @"C:\Program Files\Vendor\updater.exe", "Vendor Inc.", ServiceSafetyTier.ThirdParty)]
    public void ServiceSafetyPolicy_EnforcesStrictProtectionAndWhitelist(
        string name,
        string exe,
        string publisher,
        ServiceSafetyTier expectedTier)
    {
        var (tier, note) = ServiceSafetyPolicy.Classify(name, exe, publisher);
        Assert.Equal(expectedTier, tier);
        Assert.False(string.IsNullOrWhiteSpace(note));
    }

    [Theory]
    [InlineData(@"\Microsoft\Windows\Defrag\ScheduledDefrag", false)]
    [InlineData(@"\Microsoft\Windows Defender\Windows Defender Scheduled Scan", false)]
    [InlineData(@"\GoogleUpdateTaskMachineUA", true)]
    [InlineData(@"\Vendor\AutoUpdate", true)]
    [InlineData(@"..\BadPath", false)]
    public void ScheduledTaskPathGuard_BlocksMicrosoftWindowsCoreTasks(string path, bool expectedSafe)
    {
        Assert.Equal(expectedSafe, WindowsScheduledTaskManager.IsSafeThirdPartyTaskPath(path));
    }

    [Fact]
    public void ScheduledTaskParser_ExtractsExecutableOnlyAndStripsArguments()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "WinLucentTasks_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var xml = """
                <?xml version="1.0" encoding="UTF-8"?>
                <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
                  <Triggers><LogonTrigger><Enabled>true</Enabled></LogonTrigger></Triggers>
                  <Settings><Enabled>true</Enabled></Settings>
                  <Actions Context="Author">
                    <Exec>
                      <Command>"C:\Program Files\Demo\updater.exe"</Command>
                      <Arguments>--token=super_secret_token</Arguments>
                    </Exec>
                  </Actions>
                </Task>
                """;
            File.WriteAllText(Path.Combine(tempRoot, "DemoUpdater"), xml);

            var mgr = new WindowsScheduledTaskManager(tempRoot);
            var tasks = mgr.EnumerateThirdPartyTasks();

            var item = Assert.Single(tasks);
            Assert.Equal(@"\DemoUpdater", item.TaskPath);
            Assert.True(item.IsEnabled);
            Assert.Equal("用户登录", item.TriggerSummary);
            Assert.DoesNotContain("super_secret_token", item.ExecutablePath);
            Assert.EndsWith("updater.exe", item.ExecutablePath, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void StandardUserEnumeration_ServicesPowerPlansTweaksTasks_WorksWithoutUac()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var svcMgr = new WindowsServiceManager();
        var services = svcMgr.EnumerateAll();
        Assert.NotEmpty(services);
        Assert.Contains(services, s => s.SafetyTier == ServiceSafetyTier.CoreProtected);
        Assert.Contains(services, s => s.SafetyTier == ServiceSafetyTier.SafeOptionalWindows);

        var opt = new WindowsSystemOptimizer();
        var plans = opt.EnumeratePowerPlans();
        Assert.NotEmpty(plans);
        Assert.Contains(plans, p => p.IsActive);

        var tweaks = opt.GetSystemTweaks();
        Assert.Equal(4, tweaks.Count);

        var taskMgr = new WindowsScheduledTaskManager();
        var thirdPartyTasks = taskMgr.EnumerateThirdPartyTasks();
        Assert.DoesNotContain(thirdPartyTasks, t => t.TaskPath.StartsWith(@"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase));
    }
}
