namespace WinLucent.Core.Telemetry;

/// <summary>
/// 固定容量（120 槽位）滚动环形缓冲区，零扩容开销，保留至少 60 秒有效采样历史。
/// </summary>
public sealed class TelemetryRingBuffer
{
    public const int DefaultCapacity = 120;

    private readonly TelemetryFrame?[] _slots;
    private readonly object _gate = new();
    private int _writeIndex;
    private int _count;

    public TelemetryRingBuffer(int capacity = DefaultCapacity)
    {
        if (capacity < 10)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "环形缓冲区容量至少为 10。");
        }
        _slots = new TelemetryFrame?[capacity];
    }

    public int Capacity => _slots.Length;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    public TelemetryFrame? Latest
    {
        get
        {
            lock (_gate)
            {
                if (_count == 0)
                {
                    return null;
                }
                var idx = (_writeIndex - 1 + _slots.Length) % _slots.Length;
                return _slots[idx];
            }
        }
    }

    public void Add(TelemetryFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        lock (_gate)
        {
            // 对超过最近 15 帧的历史帧做轻量摘要压缩（仅保留 Top 25 高负载进程与 Top 15 应用组），
            // 兼顾 60 秒尖峰回放证据完整度与 24 小时低内存预算（≤ 150 MiB）。
            if (_count >= 15)
            {
                var compactIdx = (_writeIndex - 15 + _slots.Length) % _slots.Length;
                var old = _slots[compactIdx];
                if (old is not null && old.Processes.Count > 25)
                {
                    _slots[compactIdx] = CompactFrame(old);
                }
            }

            _slots[_writeIndex] = frame;
            _writeIndex = (_writeIndex + 1) % _slots.Length;
            if (_count < _slots.Length)
            {
                _count++;
            }
        }
    }

    private static TelemetryFrame CompactFrame(TelemetryFrame frame)
    {
        var topProcs = frame.Processes.Count <= 25
            ? frame.Processes
            : frame.Processes.Take(25).ToList();
        var topGroups = frame.AppGroups.Count <= 15
            ? frame.AppGroups
            : frame.AppGroups.Take(15).ToList();
        return frame with { Processes = topProcs, AppGroups = topGroups };
    }

    /// <summary>
    /// 按时间升序返回缓冲内全部快照。
    /// </summary>
    public IReadOnlyList<TelemetryFrame> GetAllChronological()
    {
        lock (_gate)
        {
            if (_count == 0)
            {
                return Array.Empty<TelemetryFrame>();
            }

            var result = new TelemetryFrame[_count];
            var start = (_writeIndex - _count + _slots.Length) % _slots.Length;
            for (var i = 0; i < _count; i++)
            {
                result[i] = _slots[(start + i) % _slots.Length]!;
            }
            return result;
        }
    }

    /// <summary>
    /// 返回最近 windowSeconds 秒（默认 60 秒）内的采样帧（时间升序）。
    /// </summary>
    public IReadOnlyList<TelemetryFrame> GetRecentWindow(TimeSpan window)
    {
        var all = GetAllChronological();
        if (all.Count == 0)
        {
            return all;
        }

        var cutoff = all[^1].TimestampUtc - window;
        var list = new List<TelemetryFrame>(all.Count);
        foreach (var frame in all)
        {
            if (frame.TimestampUtc >= cutoff)
            {
                list.Add(frame);
            }
        }
        return list;
    }

    /// <summary>
    /// 从尾部向前提取连续有效的 1 秒前台采样段（0.75s~1.25s 且无降频/休眠断层），最多返回 maxCount 帧。
    /// </summary>
    public IReadOnlyList<TelemetryFrame> GetTrailingContiguous1sFrames(int maxCount = 10)
    {
        var all = GetAllChronological();
        if (all.Count == 0 || maxCount <= 0)
        {
            return Array.Empty<TelemetryFrame>();
        }

        var collected = new List<TelemetryFrame>(Math.Min(maxCount, all.Count));
        for (var i = all.Count - 1; i >= 0 && collected.Count < maxCount; i--)
        {
            var frame = all[i];
            if (!frame.IsValid1sForegroundSample)
            {
                break;
            }
            collected.Add(frame);
        }

        collected.Reverse();
        return collected;
    }
}
