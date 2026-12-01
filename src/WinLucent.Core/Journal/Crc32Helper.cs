using System.Text;

namespace WinLucent.Core.Journal;

/// <summary>
/// 纯托管 IEEE 802.3 CRC32 计算器，用于 history.jsonl 与紧急意图槽数据完整性校验。
/// </summary>
public static class Crc32Helper
{
    private static readonly uint[] Table = CreateTable();

    private static uint[] CreateTable()
    {
        const uint poly = 0xEDB88320u;
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var crc = i;
            for (var j = 0; j < 8; j++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ poly : crc >> 1;
            }
            table[i] = crc;
        }
        return table;
    }

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc = (crc >> 8) ^ Table[(crc ^ b) & 0xFF];
        }
        return ~crc;
    }

    public static uint ComputeUtf8(string text)
    {
        return Compute(Encoding.UTF8.GetBytes(text));
    }
}
