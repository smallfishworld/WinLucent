using System.Runtime.InteropServices;

namespace WinLucent.Core.Runtime;

public sealed record EnvironmentCheckResult(
    bool IsSupported,
    string? FailureReason,
    int WindowsBuild,
    Architecture Architecture);

public static class EnvironmentCompatibilityChecker
{
    public const int MinimumWindowsBuild = 19045; // Windows 10 22H2

    public static EnvironmentCheckResult CheckCurrent()
    {
        var isWindows = OperatingSystem.IsWindows();
        var version = Environment.OSVersion.Version;
        var arch = RuntimeInformation.OSArchitecture;
        return Evaluate(isWindows, version.Major, version.Build, arch);
    }

    public static EnvironmentCheckResult Evaluate(
        bool isWindows,
        int osMajor,
        int osBuild,
        Architecture osArchitecture)
    {
        if (!isWindows)
        {
            return new EnvironmentCheckResult(
                false,
                "WinLucent 仅支持在 Windows 10 22H2（构建号 19045）及以上版本的 64 位 Windows 上运行。",
                osBuild,
                osArchitecture);
        }

        if (osArchitecture != Architecture.X64)
        {
            return new EnvironmentCheckResult(
                false,
                $"当前处理器架构为 {osArchitecture}，WinLucent v0.1 仅支持 64 位（x64）Windows 客户端。",
                osBuild,
                osArchitecture);
        }

        if (osMajor < 10 || osBuild < MinimumWindowsBuild)
        {
            return new EnvironmentCheckResult(
                false,
                $"当前 Windows 构建号为 {osBuild}，低于最低要求 Windows 10 22H2（构建号 {MinimumWindowsBuild}）。请升级系统后再运行 WinLucent。",
                osBuild,
                osArchitecture);
        }

        return new EnvironmentCheckResult(true, null, osBuild, osArchitecture);
    }
}
