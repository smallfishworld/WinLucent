namespace WinLucent.Core.Journal;

/// <summary>
/// 隐私脱敏工具：确保落盘历史与诊断日志严禁包含命令行参数、凭据、文件内容或浏览记录。
/// </summary>
public static class PrivacySanitizer
{
    private static readonly HashSet<string> ForbiddenMetadataKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "commandLine",
        "arguments",
        "args",
        "token",
        "password",
        "secret",
        "fileContent",
        "cookie"
    };

    /// <summary>
    /// 从原始命令行中仅保留可执行文件路径（argv[0]），立即丢弃全部参数。
    /// </summary>
    public static string ExtractExecutablePathOnly(string? rawCommandLine)
    {
        if (string.IsNullOrWhiteSpace(rawCommandLine))
        {
            return string.Empty;
        }

        var trimmed = rawCommandLine.Trim();
        if (trimmed.StartsWith('"'))
        {
            var closingQuote = trimmed.IndexOf('"', 1);
            if (closingQuote > 1)
            {
                return trimmed[1..closingQuote].Trim();
            }
            return trimmed.Trim('"').Trim();
        }

        // 未加引号时，优先匹配 .exe / .bat / .cmd / .lnk / .com / .msc 结尾
        var extensions = new[] { ".exe", ".lnk", ".bat", ".cmd", ".com", ".msc" };
        foreach (var ext in extensions)
        {
            var idx = trimmed.IndexOf(ext, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var end = idx + ext.Length;
                if (end == trimmed.Length || char.IsWhiteSpace(trimmed[end]))
                {
                    return trimmed[..end].Trim();
                }
            }
        }

        var firstSpace = trimmed.IndexOf(' ');
        return firstSpace > 0 ? trimmed[..firstSpace].Trim() : trimmed;
    }

    /// <summary>
    /// 过滤元数据字典，剥离禁止落盘的键与含命令行开关片段的值。
    /// </summary>
    public static Dictionary<string, string>? SanitizeMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0)
        {
            return null;
        }

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in metadata)
        {
            if (ForbiddenMetadataKeys.Contains(key))
            {
                continue;
            }

            result[key] = StripInlineTokenPatterns(value);
        }

        return result.Count == 0 ? null : result;
    }

    public static string StripInlineTokenPatterns(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        // 防止意外拼入 --token=xxx / -p xxx / password=xxx
        var markers = new[] { " --", " /token", " password=", " token=", " secret=", " apikey=" };
        var earliest = input.Length;
        foreach (var marker in markers)
        {
            var idx = input.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0 && idx < earliest)
            {
                earliest = idx;
            }
        }

        return earliest < input.Length ? input[..earliest].TrimEnd() : input;
    }
}
