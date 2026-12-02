using System.Diagnostics;
using WinLucent.Core.Telemetry;

namespace WinLucent.Platform.Windows.Telemetry;

/// <summary>
/// 仅在用户主动触发听诊时运行的一次性文件系统微探针（后台不写盘，兼容 Win10/Win11）。
/// 实测 4 KiB 同步写入落盘耗时与目录元数据枚举耗时，作为 PDH 延迟指标的交叉验证。
/// </summary>
public sealed class WindowsFileSystemMicroProbe : IFileSystemProbe
{
    private readonly string _probeRoot;

    public WindowsFileSystemMicroProbe(string appDataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataRoot);
        _probeRoot = Path.Combine(appDataRoot, "probe");
    }

    public FileSystemProbeResult RunOnce()
    {
        try
        {
            Directory.CreateDirectory(_probeRoot);
            var probeFile = Path.Combine(_probeRoot, $"io-probe-{Guid.NewGuid():N}.tmp");
            var buffer = new byte[4096];

            var swWrite = Stopwatch.StartNew();
            try
            {
                using (var handle = File.OpenHandle(
                           probeFile,
                           FileMode.Create,
                           FileAccess.Write,
                           FileShare.None,
                           FileOptions.WriteThrough))
                {
                    RandomAccess.Write(handle, buffer, 0);
                    RandomAccess.FlushToDisk(handle);
                }
            }
            finally
            {
                if (File.Exists(probeFile))
                {
                    File.Delete(probeFile);
                }
            }
            swWrite.Stop();

            var desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var enumTarget = Directory.Exists(desktopDir) ? desktopDir : _probeRoot;

            var swEnum = Stopwatch.StartNew();
            var count = 0;
            foreach (var _ in Directory.EnumerateFileSystemEntries(enumTarget))
            {
                if (++count >= 200)
                {
                    break;
                }
            }
            swEnum.Stop();

            return new FileSystemProbeResult(
                Succeeded: true,
                SyncWriteLatencyMs: swWrite.Elapsed.TotalMilliseconds,
                DirectoryEnumLatencyMs: swEnum.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            return new FileSystemProbeResult(false, 0, 0, ex.Message);
        }
    }
}
