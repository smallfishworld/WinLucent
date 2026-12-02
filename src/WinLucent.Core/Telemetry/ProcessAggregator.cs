namespace WinLucent.Core.Telemetry;

/// <summary>
/// 将平面进程列表按应用归并汇总（如浏览器/办公软件多子进程），并保持可展开的子进程明细。
/// </summary>
public static class ProcessAggregator
{
    public static IReadOnlyList<AppProcessGroup> GroupByApplication(IReadOnlyList<ProcessSample> processes)
    {
        if (processes.Count == 0)
        {
            return Array.Empty<AppProcessGroup>();
        }

        var buckets = new Dictionary<string, List<ProcessSample>>(StringComparer.OrdinalIgnoreCase);

        foreach (var proc in processes)
        {
            var key = BuildGroupKey(proc);
            if (!buckets.TryGetValue(key, out var list))
            {
                list = [];
                buckets[key] = list;
            }
            list.Add(proc);
        }

        var groups = new List<AppProcessGroup>(buckets.Count);
        foreach (var (key, list) in buckets)
        {
            double totalCpu = 0;
            ulong totalPws = 0;
            double totalRead = 0;
            double totalWrite = 0;
            double totalIoOps = 0;
            var bestCategory = ProcessCategory.SystemOrProtected;
            string? bestDisplay = null;

            foreach (var p in list)
            {
                totalCpu += p.CpuPercent;
                totalPws += p.PrivateWorkingSetBytes;
                totalRead += p.DiskReadBytesPerSec;
                totalWrite += p.DiskWriteBytesPerSec;
                totalIoOps += p.IoOpsPerSec;

                if (p.Category < bestCategory)
                {
                    bestCategory = p.Category;
                }

                if (bestDisplay is null && !string.IsNullOrWhiteSpace(p.DisplayName))
                {
                    bestDisplay = p.DisplayName;
                }
            }

            list.Sort((a, b) =>
            {
                var cpuCmp = b.CpuPercent.CompareTo(a.CpuPercent);
                return cpuCmp != 0 ? cpuCmp : b.PrivateWorkingSetBytes.CompareTo(a.PrivateWorkingSetBytes);
            });

            groups.Add(new AppProcessGroup(
                GroupKey: key,
                DisplayName: bestDisplay ?? list[0].ProcessName,
                ProcessCount: list.Count,
                Category: bestCategory,
                TotalCpuPercent: Math.Min(100.0, totalCpu),
                TotalPrivateWorkingSetBytes: totalPws,
                TotalDiskReadBytesPerSec: totalRead,
                TotalDiskWriteBytesPerSec: totalWrite,
                Processes: list,
                TotalIoOpsPerSec: totalIoOps));
        }

        groups.Sort((a, b) =>
        {
            var cpuCmp = b.TotalCpuPercent.CompareTo(a.TotalCpuPercent);
            return cpuCmp != 0 ? cpuCmp : b.TotalPrivateWorkingSetBytes.CompareTo(a.TotalPrivateWorkingSetBytes);
        });

        return groups;
    }

    private static string BuildGroupKey(ProcessSample proc)
    {
        if (!string.IsNullOrWhiteSpace(proc.ExecutablePath))
        {
            return proc.ExecutablePath;
        }

        if (!string.IsNullOrWhiteSpace(proc.DisplayName))
        {
            return proc.DisplayName;
        }

        return proc.ProcessName;
    }
}
