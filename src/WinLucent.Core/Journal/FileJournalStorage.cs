using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinLucent.Core.Journal;

public sealed record EmergencySlotSnapshot(
    bool IsActive,
    Guid ActionId,
    ActionKind Kind,
    DateTimeOffset TimestampUtc,
    string TargetSummary);

public interface IJournalStorage
{
    void EnsureInitialized();
    bool TryAppendRecord(ActionJournalRecord record, out bool isDiskFull, out string? errorMessage);
    bool TryWriteEmergencyIntent(Guid actionId, ActionKind kind, string targetSummary, out string? errorMessage);
    void ClearEmergencySlot();
    EmergencySlotSnapshot? ReadEmergencySlot();
    IReadOnlyList<ActionJournalRecord> ReadAllRecords();
}

/// <summary>
/// 本地追加式操作历史 (history.jsonl) 与 64 KiB 预分配紧急意图槽 (emergency-intent.slot)。
/// </summary>
public sealed class FileJournalStorage : IJournalStorage
{
    public const int EmergencySlotSizeBytes = 65_536; // 64 KiB
    private const int MaxPayloadBytes = 4096;
    private const int ErrorDiskFull = 112;
    private const int ErrorHandleDiskFull = 39;

    private static readonly byte[] SlotMagic = "WLEM"u8.ToArray(); // WinLucent Emergency Slot

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = false
    };

    private readonly string _journalDirectory;
    private readonly string _historyPath;
    private readonly string _emergencySlotPath;
    private readonly Func<string, string, bool>? _appendOverrideForTest;

    public string HistoryFilePath => _historyPath;
    public string EmergencySlotFilePath => _emergencySlotPath;

    public FileJournalStorage(string baseDataDirectory, Func<string, string, bool>? appendOverrideForTest = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDataDirectory);
        _journalDirectory = Path.Combine(baseDataDirectory, "journal");
        _historyPath = Path.Combine(_journalDirectory, "history.jsonl");
        _emergencySlotPath = Path.Combine(_journalDirectory, "emergency-intent.slot");
        _appendOverrideForTest = appendOverrideForTest;
    }

    public void EnsureInitialized()
    {
        Directory.CreateDirectory(_journalDirectory);

        if (!File.Exists(_emergencySlotPath) || new FileInfo(_emergencySlotPath).Length != EmergencySlotSizeBytes)
        {
            using var handle = File.OpenHandle(
                _emergencySlotPath,
                FileMode.Create,
                FileAccess.ReadWrite,
                FileShare.Read,
                FileOptions.WriteThrough,
                preallocationSize: EmergencySlotSizeBytes);

            var zeros = new byte[EmergencySlotSizeBytes];
            SlotMagic.CopyTo(zeros, 0);
            zeros[4] = 1; // SchemaVersion = 1
            zeros[5] = 0; // State = Idle
            RandomAccess.Write(handle, zeros, 0);
            RandomAccess.FlushToDisk(handle);
        }
    }

    public bool TryAppendRecord(ActionJournalRecord record, out bool isDiskFull, out string? errorMessage)
    {
        isDiskFull = false;
        errorMessage = null;

        var sanitized = record with
        {
            TargetSummary = PrivacySanitizer.StripInlineTokenPatterns(record.TargetSummary),
            ResultSummary = PrivacySanitizer.StripInlineTokenPatterns(record.ResultSummary),
            Metadata = PrivacySanitizer.SanitizeMetadata(record.Metadata),
            Crc32 = 0
        };

        var payloadWithoutCrc = JsonSerializer.Serialize(sanitized, JsonOptions);
        var withCrc = sanitized with { Crc32 = Crc32Helper.ComputeUtf8(payloadWithoutCrc) };
        var line = JsonSerializer.Serialize(withCrc, JsonOptions) + Environment.NewLine;

        try
        {
            if (_appendOverrideForTest is not null)
            {
                _appendOverrideForTest(_historyPath, line);
                return true;
            }

            Directory.CreateDirectory(_journalDirectory);
            using var stream = new FileStream(
                _historyPath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.WriteThrough);

            var bytes = Encoding.UTF8.GetBytes(line);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (IOException ex)
        {
            var win32Code = ex.HResult & 0xFFFF;
            if (win32Code is ErrorDiskFull or ErrorHandleDiskFull)
            {
                isDiskFull = true;
            }
            errorMessage = ex.Message;
            return false;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    public bool TryWriteEmergencyIntent(Guid actionId, ActionKind kind, string targetSummary, out string? errorMessage)
    {
        errorMessage = null;
        try
        {
            if (!File.Exists(_emergencySlotPath) || new FileInfo(_emergencySlotPath).Length < MaxPayloadBytes)
            {
                errorMessage = "预分配紧急意图槽不存在或已损坏。";
                return false;
            }

            var dto = new EmergencySlotPayload(
                actionId,
                kind,
                DateTimeOffset.UtcNow,
                PrivacySanitizer.StripInlineTokenPatterns(targetSummary));

            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(dto, JsonOptions);
            if (jsonBytes.Length > MaxPayloadBytes - 16)
            {
                errorMessage = "紧急意图头超过 4 KiB 容量上限。";
                return false;
            }

            var block = new byte[MaxPayloadBytes];
            SlotMagic.CopyTo(block, 0);
            block[4] = 1; // SchemaVersion
            block[5] = 1; // State = Active
            BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(6, 4), jsonBytes.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(10, 4), Crc32Helper.Compute(jsonBytes));
            jsonBytes.CopyTo(block, 16);

            using var handle = File.OpenHandle(
                _emergencySlotPath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.Read,
                FileOptions.WriteThrough);

            RandomAccess.Write(handle, block, 0);
            RandomAccess.FlushToDisk(handle);
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    public void ClearEmergencySlot()
    {
        if (!File.Exists(_emergencySlotPath))
        {
            return;
        }

        try
        {
            using var handle = File.OpenHandle(
                _emergencySlotPath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.Read,
                FileOptions.WriteThrough);

            var idleHeader = new byte[16];
            SlotMagic.CopyTo(idleHeader, 0);
            idleHeader[4] = 1;
            idleHeader[5] = 0; // State = Idle
            RandomAccess.Write(handle, idleHeader, 0);
            RandomAccess.FlushToDisk(handle);
        }
        catch
        {
            // 清理紧急槽失败不应阻断主流程
        }
    }

    public EmergencySlotSnapshot? ReadEmergencySlot()
    {
        if (!File.Exists(_emergencySlotPath))
        {
            return null;
        }

        try
        {
            using var handle = File.OpenHandle(_emergencySlotPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var block = new byte[MaxPayloadBytes];
            var read = RandomAccess.Read(handle, block, 0);
            if (read < 16 || !block.AsSpan(0, 4).SequenceEqual(SlotMagic))
            {
                return null;
            }

            var isActive = block[5] == 1;
            if (!isActive)
            {
                return null;
            }

            var length = BinaryPrimitives.ReadInt32LittleEndian(block.AsSpan(6, 4));
            var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(10, 4));
            if (length <= 0 || length > MaxPayloadBytes - 16)
            {
                return null;
            }

            var payloadSpan = block.AsSpan(16, length);
            if (Crc32Helper.Compute(payloadSpan) != expectedCrc)
            {
                return null;
            }

            var dto = JsonSerializer.Deserialize<EmergencySlotPayload>(payloadSpan, JsonOptions);
            if (dto is null)
            {
                return null;
            }

            return new EmergencySlotSnapshot(true, dto.ActionId, dto.Kind, dto.TimestampUtc, dto.TargetSummary);
        }
        catch
        {
            return null;
        }
    }

    public IReadOnlyList<ActionJournalRecord> ReadAllRecords()
    {
        if (!File.Exists(_historyPath))
        {
            return Array.Empty<ActionJournalRecord>();
        }

        var results = new List<ActionJournalRecord>();
        foreach (var line in File.ReadLines(_historyPath))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                var record = JsonSerializer.Deserialize<ActionJournalRecord>(line, JsonOptions);
                if (record is not null)
                {
                    results.Add(record);
                }
            }
            catch
            {
                // 跳过单行截断/损坏记录，保留其余完整历史
            }
        }

        return results;
    }

    private sealed record EmergencySlotPayload(
        Guid ActionId,
        ActionKind Kind,
        DateTimeOffset TimestampUtc,
        string TargetSummary);
}
