using Microsoft.Win32;
using WinLucent.Core.Journal;
using WinLucent.Core.Startup;

namespace WinLucent.Platform.Windows.Startup;

public sealed record StartupStoreConfiguration(
    string CurrentVersionSubKey,
    string Wow6432CurrentVersionSubKey,
    string UserStartupFolder,
    string CommonStartupFolder,
    bool IncludeSystemHklm = true)
{
    public static StartupStoreConfiguration CreateDefault() => new(
        CurrentVersionSubKey: @"Software\Microsoft\Windows\CurrentVersion",
        Wow6432CurrentVersionSubKey: @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion",
        UserStartupFolder: Environment.GetFolderPath(Environment.SpecialFolder.Startup),
        CommonStartupFolder: Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
        IncludeSystemHklm: true);
}

/// <summary>
/// 基于 Windows 原生 StartupApproved 注册表机制的启动项管理器：
/// 永不删除原始 Run 值，永不移动用户启动文件夹内的 .lnk 文件，并支持冲突感知撤销。
/// </summary>
public sealed unsafe class WindowsStartupManager : IStartupManager
{
    private readonly StartupStoreConfiguration _config;
    private readonly Dictionary<(string Path, DateTime LastWriteUtc), string> _publisherCache = [];

    public WindowsStartupManager(StartupStoreConfiguration? config = null)
    {
        _config = config ?? StartupStoreConfiguration.CreateDefault();
    }

    public IReadOnlyList<StartupItem> EnumerateAll()
    {
        var items = new List<StartupItem>();

        // 1. 当前用户可管理项
        EnumerateRunKey(Registry.CurrentUser, _config.CurrentVersionSubKey, "Run", StartupSourceKind.HkcuRun, isManageable: true, items);
        EnumerateStartupFolder(_config.UserStartupFolder, Registry.CurrentUser, _config.CurrentVersionSubKey, StartupSourceKind.UserStartupFolder, isManageable: true, items);

        // 2. 系统级只读项
        if (_config.IncludeSystemHklm)
        {
            EnumerateRunKey(Registry.LocalMachine, _config.CurrentVersionSubKey, "Run", StartupSourceKind.HklmRun, isManageable: false, items);
            EnumerateRunKey(Registry.LocalMachine, _config.Wow6432CurrentVersionSubKey, "Run32", StartupSourceKind.HklmRunWow6432, isManageable: false, items);
            EnumerateStartupFolder(_config.CommonStartupFolder, Registry.LocalMachine, _config.CurrentVersionSubKey, StartupSourceKind.CommonStartupFolder, isManageable: false, items);
        }

        return items
            .OrderByDescending(i => i.IsUserManageable)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public bool VerifyEntryMatchesSnapshot(StartupSourceKind source, string entryName, byte[]? expectedBytes)
    {
        if (!UnderlyingEntryExists(source, entryName))
        {
            return false;
        }

        var currentBytes = ReadApprovedBytes(source, entryName);
        return StartupApprovedCodec.SequenceEquals(currentBytes, expectedBytes);
    }

    public StartupChangeResult SetEnabled(StartupItem item, bool enable)
    {
        if (!item.IsUserManageable)
        {
            return new StartupChangeResult(false, false, "系统级启动项在 v0.1 中为只读状态，请前往 Windows 设置或任务管理器管理。", null, null);
        }

        if (!UnderlyingEntryExists(item.Source, item.Name))
        {
            return new StartupChangeResult(false, true, "原始启动项已不存在（可能已被外部卸载移除）。", null, null);
        }

        var currentBytes = ReadApprovedBytes(item.Source, item.Name);
        if (!StartupApprovedCodec.SequenceEquals(currentBytes, item.ApprovedBytesSnapshot))
        {
            return new StartupChangeResult(false, true, "目标启动项状态在确认前已被外部修改，请刷新后重试。", currentBytes, null);
        }

        var targetBytes = enable
            ? StartupApprovedCodec.CreateEnabledBytes()
            : StartupApprovedCodec.CreateDisabledBytes(DateTimeOffset.UtcNow);

        var approvedPath = GetApprovedSubKeyPath(item.Source);
        using var key = Registry.CurrentUser.CreateSubKey(approvedPath, writable: true);
        if (key is null)
        {
            return new StartupChangeResult(false, false, $"无法打开或创建注册表项 HKCU\\{approvedPath}。", currentBytes, null);
        }

        key.SetValue(item.Name, targetBytes, RegistryValueKind.Binary);

        // 实测校验写回结果
        var verified = ReadApprovedBytes(item.Source, item.Name);
        if (!StartupApprovedCodec.SequenceEquals(verified, targetBytes))
        {
            return new StartupChangeResult(false, false, "写入后实测校验未匹配目标状态。", currentBytes, targetBytes);
        }

        var verb = enable ? "启用" : "禁用";
        return new StartupChangeResult(
            Succeeded: true,
            IsConflict: false,
            Message: $"已通过 Windows 原生 StartupApproved {verb}「{item.Name}」，原始配置保持完好。",
            PreviousBytes: currentBytes,
            WrittenBytes: targetBytes);
    }

    public StartupChangeResult UndoChange(
        StartupSourceKind source,
        string entryName,
        byte[]? originalBytes,
        byte[] expectedCurrentBytes)
    {
        if (source is not (StartupSourceKind.HkcuRun or StartupSourceKind.UserStartupFolder))
        {
            return new StartupChangeResult(false, false, "仅支持撤销当前用户可管理启动项。", null, null);
        }

        if (!UnderlyingEntryExists(source, entryName))
        {
            return new StartupChangeResult(false, true, "目标在外部已变更或已不存在（原始启动项已被移除），已中止撤销。", null, null);
        }

        var currentBytes = ReadApprovedBytes(source, entryName);
        if (!StartupApprovedCodec.SequenceEquals(currentBytes, expectedCurrentBytes))
        {
            return new StartupChangeResult(
                false,
                true,
                "目标在外部已变更或已不存在（可能已在任务管理器或系统设置中被修改），拒绝覆盖当前状态。",
                currentBytes,
                null);
        }

        var approvedPath = GetApprovedSubKeyPath(source);
        using var key = Registry.CurrentUser.CreateSubKey(approvedPath, writable: true);
        if (key is null)
        {
            return new StartupChangeResult(false, false, $"无法访问注册表项 HKCU\\{approvedPath}。", currentBytes, null);
        }

        if (originalBytes is null)
        {
            key.DeleteValue(entryName, throwOnMissingValue: false);
        }
        else
        {
            key.SetValue(entryName, originalBytes, RegistryValueKind.Binary);
        }

        return new StartupChangeResult(
            Succeeded: true,
            IsConflict: false,
            Message: $"已成功撤销对「{entryName}」的启动项状态修改。",
            PreviousBytes: currentBytes,
            WrittenBytes: originalBytes);
    }

    private void EnumerateRunKey(
        RegistryKey hive,
        string currentVersionSubKey,
        string approvedLeaf,
        StartupSourceKind source,
        bool isManageable,
        List<StartupItem> items)
    {
        var runPath = $@"{currentVersionSubKey}\Run";
        using var runKey = hive.OpenSubKey(runPath, writable: false);
        if (runKey is null)
        {
            return;
        }

        var approvedPath = $@"{_config.CurrentVersionSubKey}\Explorer\StartupApproved\{approvedLeaf}";
        using var approvedKey = hive.OpenSubKey(approvedPath, writable: false);

        foreach (var valueName in runKey.GetValueNames())
        {
            if (string.IsNullOrEmpty(valueName))
            {
                continue;
            }

            var rawCmd = runKey.GetValue(valueName) as string;
            // 通过 CommandLineToArgvW 仅提取 argv[0]，立即在内存中丢弃命令行参数
            var exePath = ExtractExecutablePathViaWin32(rawCmd);
            var approvedBytes = approvedKey?.GetValue(valueName) as byte[];
            var isEnabled = StartupApprovedCodec.IsEnabled(approvedBytes);
            var exists = !string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath);
            var publisher = exists ? ResolvePublisherCached(exePath) : "未知（文件不存在）";

            items.Add(new StartupItem(
                Id: $"{source}:{valueName}",
                Name: valueName,
                Source: source,
                IsUserManageable: isManageable,
                IsEnabled: isEnabled,
                ApprovedBytesSnapshot: approvedBytes,
                ExecutablePath: exePath,
                TargetExists: exists,
                Publisher: publisher,
                StartupImpact: "系统未测量"));
        }
    }

    private void EnumerateStartupFolder(
        string folderPath,
        RegistryKey hive,
        string currentVersionSubKey,
        StartupSourceKind source,
        bool isManageable,
        List<StartupItem> items)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return;
        }

        var approvedPath = $@"{currentVersionSubKey}\Explorer\StartupApproved\StartupFolder";
        using var approvedKey = hive.OpenSubKey(approvedPath, writable: false);

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(folderPath);
        }
        catch
        {
            return;
        }

        foreach (var file in files)
        {
            var fileName = Path.GetFileName(file);
            if (string.Equals(fileName, "desktop.ini", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var approvedBytes = approvedKey?.GetValue(fileName) as byte[];
            var isEnabled = StartupApprovedCodec.IsEnabled(approvedBytes);
            var exists = File.Exists(file);
            var publisher = file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && exists
                ? ResolvePublisherCached(file)
                : "快捷方式 / 脚本";

            items.Add(new StartupItem(
                Id: $"{source}:{fileName}",
                Name: fileName,
                Source: source,
                IsUserManageable: isManageable,
                IsEnabled: isEnabled,
                ApprovedBytesSnapshot: approvedBytes,
                ExecutablePath: file,
                TargetExists: exists,
                Publisher: publisher,
                StartupImpact: "系统未测量"));
        }
    }

    private bool UnderlyingEntryExists(StartupSourceKind source, string entryName)
    {
        return source switch
        {
            StartupSourceKind.HkcuRun => Registry.CurrentUser.OpenSubKey($@"{_config.CurrentVersionSubKey}\Run")?.GetValue(entryName) is not null,
            StartupSourceKind.UserStartupFolder => File.Exists(Path.Combine(_config.UserStartupFolder, entryName)),
            _ => false
        };
    }

    private byte[]? ReadApprovedBytes(StartupSourceKind source, string entryName)
    {
        var path = GetApprovedSubKeyPath(source);
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        return key?.GetValue(entryName) as byte[];
    }

    private string GetApprovedSubKeyPath(StartupSourceKind source) => source switch
    {
        StartupSourceKind.HkcuRun => $@"{_config.CurrentVersionSubKey}\Explorer\StartupApproved\Run",
        StartupSourceKind.UserStartupFolder => $@"{_config.CurrentVersionSubKey}\Explorer\StartupApproved\StartupFolder",
        _ => throw new InvalidOperationException($"不支持写入的启动项来源：{source}")
    };

    public static string ExtractExecutablePathViaWin32(string? rawCommandLine)
    {
        if (string.IsNullOrWhiteSpace(rawCommandLine))
        {
            return string.Empty;
        }

        var expanded = Environment.ExpandEnvironmentVariables(rawCommandLine.Trim());

        if (!OperatingSystem.IsWindows())
        {
            return PrivacySanitizer.ExtractExecutablePathOnly(expanded);
        }

        var argvPtr = NativeStartupMethods.CommandLineToArgv(expanded, out var argc);
        if (argvPtr == 0 || argc <= 0)
        {
            return PrivacySanitizer.ExtractExecutablePathOnly(expanded);
        }

        try
        {
            var argv = (char**)argvPtr;
            var arg0 = new string(argv[0]);
            return arg0.Trim();
        }
        finally
        {
            NativeStartupMethods.LocalFree(argvPtr);
        }
    }

    private string ResolvePublisherCached(string filePath)
    {
        try
        {
            var lastWrite = File.GetLastWriteTimeUtc(filePath);
            var key = (filePath, lastWrite);
            if (_publisherCache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var publisher = ReadAuthenticodePublisher(filePath);
            _publisherCache[key] = publisher;
            return publisher;
        }
        catch
        {
            return "未签名";
        }
    }

    private static string ReadAuthenticodePublisher(string filePath)
    {
        if (!NativeStartupMethods.CryptQueryObject(
                NativeStartupMethods.CertQueryObjectFile,
                filePath,
                NativeStartupMethods.CertQueryContentFlagPkcs7SignedEmbedded,
                NativeStartupMethods.CertQueryFormatFlagBinary,
                0,
                out _,
                out _,
                out _,
                out var hStore,
                out var hMsg,
                out _))
        {
            return "未签名";
        }

        try
        {
            if (hStore == 0)
            {
                return "未签名";
            }

            var pCert = NativeStartupMethods.CertEnumCertificatesInStore(hStore, 0);
            if (pCert == 0)
            {
                return "未签名";
            }

            try
            {
                Span<char> buf = stackalloc char[256];
                fixed (char* pBuf = buf)
                {
                    var len = NativeStartupMethods.CertGetNameString(
                        pCert,
                        NativeStartupMethods.CertNameSimpleDisplayType,
                        0,
                        0,
                        (ushort*)pBuf,
                        (uint)buf.Length);

                    if (len > 1)
                    {
                        return new string(pBuf, 0, (int)len - 1);
                    }
                }
            }
            finally
            {
                NativeStartupMethods.CertFreeCertificateContext(pCert);
            }

            return "已签名";
        }
        finally
        {
            if (hStore != 0) NativeStartupMethods.CertCloseStore(hStore, 0);
            if (hMsg != 0) NativeStartupMethods.CryptMsgClose(hMsg);
        }
    }
}

/// <summary>
/// 供 CrashRecoveryService 使用的启动项崩溃核实器。
/// </summary>
public sealed class StartupPendingActionVerifier : IPendingActionVerifier
{
    private readonly IStartupManager _startupManager;

    public StartupPendingActionVerifier(IStartupManager startupManager)
    {
        _startupManager = startupManager ?? throw new ArgumentNullException(nameof(startupManager));
    }

    public PendingVerificationResult VerifyPending(ActionJournalRecord pendingRecord)
    {
        if (pendingRecord.Kind is not (ActionKind.StartupDisable or ActionKind.StartupEnable or ActionKind.StartupUndo) ||
            pendingRecord.Metadata is null ||
            !pendingRecord.Metadata.TryGetValue("startupSource", out var sourceStr) ||
            !Enum.TryParse<StartupSourceKind>(sourceStr, out var source) ||
            !pendingRecord.Metadata.TryGetValue("entryName", out var entryName))
        {
            return new PendingVerificationResult(ActionStatus.VerificationRequired, "缺少启动项核实元数据，状态待核实。", false);
        }

        pendingRecord.Metadata.TryGetValue("targetApprovedHex", out var targetHex);
        pendingRecord.Metadata.TryGetValue("previousApprovedHex", out var prevHex);

        var targetBytes = StartupApprovedCodec.DecodeSnapshot(targetHex);
        var prevBytes = StartupApprovedCodec.DecodeSnapshot(prevHex);

        if (_startupManager.VerifyEntryMatchesSnapshot(source, entryName, targetBytes))
        {
            return new PendingVerificationResult(
                ActionStatus.CompletedRecovered,
                $"启动核实：注册表 StartupApproved 已与目标状态一致（「{entryName}」），已自动补全历史记录。",
                CanUndo: pendingRecord.Kind is ActionKind.StartupDisable or ActionKind.StartupEnable);
        }

        if (_startupManager.VerifyEntryMatchesSnapshot(source, entryName, prevBytes))
        {
            return new PendingVerificationResult(
                ActionStatus.NotApplied,
                $"启动核实：注册表仍为变更前原值（「{entryName}」），上次操作未生效。",
                CanUndo: false);
        }

        return new PendingVerificationResult(
            ActionStatus.VerificationRequired,
            $"启动核实：「{entryName}」当前状态既非原值也非目标值，状态待核实。",
            CanUndo: false);
    }
}
