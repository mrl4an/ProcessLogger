using System.Runtime.InteropServices;

namespace ProcessLogger;

/// <summary>Загрузка GPU по процессам из счётчиков производительности Windows (PDH).</summary>
public sealed unsafe class GpuCounter : IDisposable
{
    private const uint FormatDouble = 0x200;
    private const uint FormatNoCap100 = 0x8000;
    private const uint MoreData = 0x800007D2;

    private nint _query;
    private readonly nint _counter;
    private byte[] _buffer = new byte[256 * 1024];

    public GpuCounter()
    {
        if (PdhOpenQueryW(null, 0, out _query) != 0)
        {
            _query = 0;
            return;
        }
        // Английское имя работает при любом языке Windows.
        if (PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", 0, out _counter) != 0)
            Dispose();
    }

    /// <summary>PID → (движок GPU → загрузка в процентах); null, если счётчики недоступны.</summary>
    public Dictionary<int, Dictionary<string, double>>? Read()
    {
        if (_query == 0) return null;
        var result = new Dictionary<int, Dictionary<string, double>>();
        // До второго замера данных ещё нет — это не ошибка.
        if (PdhCollectQueryData(_query) != 0) return result;

        while (true)
        {
            fixed (byte* p = _buffer)
            {
                uint size = (uint)_buffer.Length;
                uint status = PdhGetFormattedCounterArrayW(
                    _counter, FormatDouble | FormatNoCap100, ref size, out uint count, p);
                if (status == MoreData)
                {
                    _buffer = new byte[size + 64 * 1024];
                    continue;
                }
                if (status != 0) return result;

                var items = (CounterItem*)p;
                for (uint i = 0; i < count; i++)
                {
                    if (items[i].Status > 1 || items[i].Value <= 0) continue;
                    // Имя: pid_1234_luid_0x..._0x..._phys_0_eng_0_engtype_3D
                    string name = new(items[i].Name);
                    int end = name.IndexOf("_luid_", StringComparison.Ordinal);
                    if (end < 4 || !int.TryParse(name.AsSpan(4, end - 4), out int pid)) continue;

                    if (!result.TryGetValue(pid, out var engines))
                        result[pid] = engines = [];
                    string engine = name[end..];
                    engines[engine] = engines.GetValueOrDefault(engine) + items[i].Value;
                }
                return result;
            }
        }
    }

    public void Dispose()
    {
        if (_query != 0) PdhCloseQuery(_query);
        _query = 0;
    }

    // PDH_FMT_COUNTERVALUE_ITEM_W
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct CounterItem
    {
        [FieldOffset(0)] public char* Name;
        [FieldOffset(8)] public uint Status;
        [FieldOffset(16)] public double Value;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? dataSource, nint userData, out nint query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(nint query, string path, nint userData, out nint counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(nint query);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterArrayW(
        nint counter, uint format, ref uint bufferSize, out uint itemCount, byte* items);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(nint query);
}
