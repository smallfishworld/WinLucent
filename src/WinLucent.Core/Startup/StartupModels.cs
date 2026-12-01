using System.Buffers.Binary;

namespace WinLucent.Core.Startup;

public enum StartupSourceKind
{
    HkcuRun,
    UserStartupFolder,
    HklmRun,
    HklmRunWow6432,
    CommonStartupFolder
}

public sealed record StartupItem(
    string Id,
    string Name,
    StartupSourceKind Source,
    bool IsUserManageable,
    bool IsEnabled,
    byte[]? ApprovedBytesSnapshot,
    string ExecutablePath,
    bool TargetExists,
    string Publisher,
    string StartupImpact)
{
    public string SourceDisplayName => Source switch
    {
        StartupSourceKind.HkcuRun => "当前用户注册表 (HKCU\\Run)",
        StartupSourceKind.UserStartupFolder => "当前用户启动文件夹",
        StartupSourceKind.HklmRun => "系统级注册表 (HKLM\\Run，只读)",
        StartupSourceKind.HklmRunWow6432 => "系统级 32 位注册表 (WOW6432Node，只读)",
        StartupSourceKind.CommonStartupFolder => "公共启动文件夹（只读）",
        _ => Source.ToString()
    };

    public string TargetStatusText => TargetExists ? "正常" : "目标文件已丢失";
    public string EnabledStatusText => IsEnabled ? "已启用" : "已禁用";
}

public sealed record StartupChangeResult(
    bool Succeeded,
    bool IsConflict,
    string Message,
    byte[]? PreviousBytes,
    byte[]? WrittenBytes);

public interface IStartupManager
{
    IReadOnlyList<StartupItem> EnumerateAll();
    bool VerifyEntryMatchesSnapshot(StartupSourceKind source, string entryName, byte[]? expectedBytes);
    StartupChangeResult SetEnabled(StartupItem item, bool enable);
    StartupChangeResult UndoChange(StartupSourceKind source, string entryName, byte[]? originalBytes, byte[] expectedCurrentBytes);
}

/// <summary>
/// Windows 原生 StartupApproved 12 字节 REG_BINARY 编解码器。
/// 启用态：首字节为偶数（默认 02 00...00，或键值不存在）；
/// 禁用态：首字节为奇数（03 00 00 00 + 8 字节 UTC FILETIME 小端序）。
/// </summary>
public static class StartupApprovedCodec
{
    public const int BinaryLength = 12;
    public const string AbsentToken = "ABSENT";

    public static bool IsEnabled(byte[]? rawBytes)
    {
        if (rawBytes is null || rawBytes.Length == 0)
        {
            return true;
        }

        return (rawBytes[0] & 0x01) == 0;
    }

    public static byte[] CreateEnabledBytes()
    {
        var bytes = new byte[BinaryLength];
        bytes[0] = 0x02;
        return bytes;
    }

    public static byte[] CreateDisabledBytes(DateTimeOffset? utcNow = null)
    {
        var bytes = new byte[BinaryLength];
        bytes[0] = 0x03;
        var fileTime = (utcNow ?? DateTimeOffset.UtcNow).ToFileTime();
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(4, 8), fileTime);
        return bytes;
    }

    public static bool SequenceEquals(byte[]? a, byte[]? b)
    {
        if (a is null && b is null)
        {
            return true;
        }
        if (a is null || b is null)
        {
            return false;
        }
        return a.AsSpan().SequenceEqual(b);
    }

    public static string EncodeSnapshot(byte[]? rawBytes) =>
        rawBytes is null ? AbsentToken : Convert.ToHexString(rawBytes);

    public static byte[]? DecodeSnapshot(string? encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded) || string.Equals(encoded, AbsentToken, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return Convert.FromHexString(encoded);
    }
}
