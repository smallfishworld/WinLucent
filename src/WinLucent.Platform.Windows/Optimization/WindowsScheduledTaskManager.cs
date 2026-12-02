using System.Xml.Linq;
using WinLucent.Core.Optimization;
using WinLucent.Platform.Windows.Startup;

namespace WinLucent.Platform.Windows.Optimization;

/// <summary>
/// 基于 Windows 原生 Schedule.Service COM API（进程内调用，不依赖 schtasks.exe，兼容 Win10/Win11）：
/// 零 UAC 枚举非微软系统核心的第三方自启/后台计划任务并剥离命令行参数；启用/禁用时按需单次 UAC 切换。
/// </summary>
public sealed class WindowsScheduledTaskManager : IScheduledTaskManager
{
    private readonly string? _tasksRootOverride;

    public WindowsScheduledTaskManager(string? tasksRootOverride = null)
    {
        _tasksRootOverride = tasksRootOverride;
    }

    public IReadOnlyList<ScheduledTaskItem> EnumerateThirdPartyTasks()
    {
        var results = new List<ScheduledTaskItem>();

        if (_tasksRootOverride is not null)
        {
            if (Directory.Exists(_tasksRootOverride))
            {
                WalkTasksDirectory(_tasksRootOverride, string.Empty, results);
            }
        }
        else
        {
            TryEnumerateViaCom(results);
        }

        return results
            .OrderByDescending(t => t.IsEnabled)
            .ThenBy(t => t.TaskName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SimpleOperationResult> SetTaskEnabledAsync(
        string taskPath,
        bool enable,
        CancellationToken cancellationToken = default)
    {
        if (!IsSafeThirdPartyTaskPath(taskPath))
        {
            return new SimpleOperationResult(false, false, "安全策略拦截：禁止修改 Windows 系统内置计划任务。");
        }

        var req = new ElevatedOperationRequest(
            ElevatedOperationKind.ScheduledTaskToggle,
            TargetName: taskPath,
            TargetEnabled: enable);

        var (resp, cancelled) = await ElevatedOperationDispatcher.RunElevatedAsync(req, cancellationToken).ConfigureAwait(false);
        return new SimpleOperationResult(resp.Succeeded, cancelled, resp.Message);
    }

    internal static ElevatedOperationResponse ApplyTaskToggleElevated(string taskPath, bool enable)
    {
        if (!IsSafeThirdPartyTaskPath(taskPath))
        {
            return new ElevatedOperationResponse(false, $"安全策略拦截：拒绝修改系统核心计划任务「{taskPath}」。");
        }

        try
        {
            var comType = Type.GetTypeFromProgID("Schedule.Service");
            if (comType is null)
            {
                return new ElevatedOperationResponse(false, "系统未注册 Schedule.Service COM 组件。");
            }

            dynamic svc = Activator.CreateInstance(comType)!;
            svc.Connect();

            var normalized = taskPath.Replace('/', '\\').Trim();
            if (!normalized.StartsWith('\\'))
            {
                normalized = "\\" + normalized;
            }

            var lastSlash = normalized.LastIndexOf('\\');
            var folderPath = lastSlash <= 0 ? "\\" : normalized[..lastSlash];
            var taskName = normalized[(lastSlash + 1)..];

            dynamic folder = svc.GetFolder(folderPath);
            dynamic task = folder.GetTask(taskName);
            task.Enabled = enable;

            var verb = enable ? "启用" : "禁用";
            return new ElevatedOperationResponse(true, $"已{verb}第三方计划任务「{normalized}」。");
        }
        catch (Exception ex)
        {
            return new ElevatedOperationResponse(false, $"修改计划任务失败：{ex.Message}");
        }
    }

    public static bool IsSafeThirdPartyTaskPath(string? taskPath)
    {
        if (string.IsNullOrWhiteSpace(taskPath))
        {
            return false;
        }

        var normalized = taskPath.Replace('/', '\\').Trim();
        if (!normalized.StartsWith('\\'))
        {
            normalized = "\\" + normalized;
        }

        if (normalized.StartsWith(@"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals(@"\Microsoft\Windows", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(@"\Microsoft\Windows Defender", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(@"\Microsoft\Xbl", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !normalized.Contains("..", StringComparison.Ordinal);
    }

    private static void TryEnumerateViaCom(List<ScheduledTaskItem> results)
    {
        try
        {
            var comType = Type.GetTypeFromProgID("Schedule.Service");
            if (comType is null)
            {
                return;
            }

            dynamic svc = Activator.CreateInstance(comType)!;
            svc.Connect();
            dynamic rootFolder = svc.GetFolder("\\");
            EnumerateComFolderRecursive(rootFolder, results, depth: 0);
        }
        catch
        {
            // 忽略 COM 权限异常
        }
    }

    private static void EnumerateComFolderRecursive(dynamic folder, List<ScheduledTaskItem> results, int depth)
    {
        if (depth > 4)
        {
            return;
        }

        try
        {
            dynamic tasks = folder.GetTasks(1); // TASK_ENUM_HIDDEN = 1
            foreach (dynamic task in tasks)
            {
                try
                {
                    string path = (string)task.Path;
                    string name = (string)task.Name;
                    bool isEnabled = (bool)task.Enabled;
                    if (!IsSafeThirdPartyTaskPath(path))
                    {
                        continue;
                    }

                    string xml = (string)task.Xml;
                    var doc = XDocument.Parse(xml);
                    if (doc.Root is not null && TryParseTaskElement(doc.Root, path, name, isEnabled, out var item) && item is not null)
                    {
                        results.Add(item);
                    }
                }
                catch
                {
                    // 跳过无权限或损坏的单项任务
                }
            }

            dynamic subFolders = folder.GetFolders(0);
            foreach (dynamic sub in subFolders)
            {
                try
                {
                    string subPath = (string)sub.Path;
                    if (!IsSafeThirdPartyTaskPath(subPath))
                    {
                        continue;
                    }
                    EnumerateComFolderRecursive(sub, results, depth + 1);
                }
                catch
                {
                    // 跳过受限子目录
                }
            }
        }
        catch
        {
            // ignore
        }
    }

    private void WalkTasksDirectory(string currentDir, string relativePrefix, List<ScheduledTaskItem> results)
    {
        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(currentDir);
        }
        catch
        {
            return;
        }

        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry);
            var taskPath = $"{relativePrefix}\\{name}";

            if (Directory.Exists(entry))
            {
                if (!IsSafeThirdPartyTaskPath(taskPath))
                {
                    continue;
                }
                WalkTasksDirectory(entry, taskPath, results);
                continue;
            }

            try
            {
                var doc = XDocument.Load(entry);
                if (doc.Root is not null && TryParseTaskElement(doc.Root, taskPath, name, enabledOverride: null, out var item) && item is not null)
                {
                    results.Add(item);
                }
            }
            catch
            {
                // skip
            }
        }
    }

    private static bool TryParseTaskElement(
        XElement root,
        string taskPath,
        string taskName,
        bool? enabledOverride,
        out ScheduledTaskItem? item)
    {
        item = null;
        try
        {
            bool isEnabled;
            if (enabledOverride.HasValue)
            {
                isEnabled = enabledOverride.Value;
            }
            else
            {
                var enabledElem = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "Settings")?
                    .Elements().FirstOrDefault(e => e.Name.LocalName == "Enabled");
                isEnabled = enabledElem is null || !string.Equals(enabledElem.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase);
            }

            var commandElem = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "Exec")?
                .Elements().FirstOrDefault(e => e.Name.LocalName == "Command");
            var exePath = WindowsStartupManager.ExtractExecutablePathViaWin32(commandElem?.Value);

            var triggersElem = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "Triggers");
            var triggerNames = triggersElem is null
                ? []
                : triggersElem.Elements().Select(e => MapTriggerName(e.Name.LocalName)).Distinct().ToList();
            var triggerSummary = triggerNames.Count == 0 ? "手动 / 其他" : string.Join(" / ", triggerNames);

            item = new ScheduledTaskItem(
                TaskPath: taskPath,
                TaskName: taskName,
                TriggerSummary: triggerSummary,
                ExecutablePath: exePath,
                IsEnabled: isEnabled,
                IsThirdParty: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string MapTriggerName(string xmlLocalName) => xmlLocalName switch
    {
        "BootTrigger" => "开机启动",
        "LogonTrigger" => "用户登录",
        "CalendarTrigger" => "定时计划",
        "TimeTrigger" => "单次定时",
        "IdleTrigger" => "空闲触发",
        "SessionStateChangeTrigger" => "会话切换",
        _ => xmlLocalName
    };
}
