using System.Runtime.InteropServices;
using WinLucent.Core.Runtime;
using Xunit;

namespace WinLucent.Tests.Runtime;

public sealed class EnvironmentCompatibilityCheckerTests
{
    [Theory]
    [InlineData(10, 19045, Architecture.X64, true)]
    [InlineData(10, 22631, Architecture.X64, true)]
    [InlineData(10, 26100, Architecture.X64, true)]
    [InlineData(10, 19044, Architecture.X64, false)]
    [InlineData(10, 19041, Architecture.X64, false)]
    [InlineData(6, 9600, Architecture.X64, false)]
    [InlineData(10, 22631, Architecture.Arm64, false)]
    [InlineData(10, 22631, Architecture.X86, false)]
    public void Evaluate_EnforcesBuildAndArchitectureGate(
        int major,
        int build,
        Architecture arch,
        bool expectedSupported)
    {
        var result = EnvironmentCompatibilityChecker.Evaluate(
            isWindows: true,
            osMajor: major,
            osBuild: build,
            osArchitecture: arch);

        Assert.Equal(expectedSupported, result.IsSupported);
        if (expectedSupported)
        {
            Assert.Null(result.FailureReason);
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(result.FailureReason));
        }
    }

    [Fact]
    public void Evaluate_RejectsNonWindows()
    {
        var result = EnvironmentCompatibilityChecker.Evaluate(
            isWindows: false,
            osMajor: 10,
            osBuild: 26100,
            osArchitecture: Architecture.X64);

        Assert.False(result.IsSupported);
        Assert.NotNull(result.FailureReason);
    }
}
