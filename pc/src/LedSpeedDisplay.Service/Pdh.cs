using System.Runtime.InteropServices;

namespace LedSpeedDisplay.Service;

/// <summary>
/// A minimal wrapper over the Performance Data Helper API. A query is opened once and
/// collected on each tick, which is far cheaper than starting a new counter lookup every
/// second the way v1's Get-Counter calls did. Wildcard instances ("*") are re-expanded on
/// every collect, so new processes and adapters are picked up automatically.
/// </summary>
internal sealed partial class PdhQuery : IDisposable
{
    private IntPtr _query;

    public PdhQuery()
    {
        Check(PdhOpenQueryW(null, IntPtr.Zero, out _query), "PdhOpenQuery");
    }

    public PdhCounter Add(string englishPath)
    {
        Check(PdhAddEnglishCounterW(_query, englishPath, IntPtr.Zero, out IntPtr counter), "PdhAddEnglishCounter " + englishPath);
        return new PdhCounter(counter);
    }

    /// <summary>Takes a sample. Rate counters need two samples before they have a value.</summary>
    public bool Collect() => _query != IntPtr.Zero && PdhCollectQueryData(_query) == 0;

    public void Dispose()
    {
        if (_query != IntPtr.Zero)
        {
            PdhCloseQuery(_query);
            _query = IntPtr.Zero;
        }
    }

    private static void Check(uint status, string what)
    {
        if (status != 0) throw new InvalidOperationException($"{what} failed: 0x{status:X8}");
    }

    internal const uint PDH_FMT_DOUBLE = 0x00000200;
    internal const uint PDH_FMT_NOCAP100 = 0x00008000;
    internal const uint PDH_MORE_DATA = 0x800007D2;

    [StructLayout(LayoutKind.Explicit)]
    internal struct PDH_FMT_COUNTERVALUE
    {
        [FieldOffset(0)] public uint CStatus;
        [FieldOffset(8)] public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PDH_FMT_COUNTERVALUE_ITEM_W
    {
        public IntPtr szName;
        public PDH_FMT_COUNTERVALUE FmtValue;
    }

    [LibraryImport("pdh.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

    [LibraryImport("pdh.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhCollectQueryData(IntPtr query);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhCloseQuery(IntPtr query);

    [LibraryImport("pdh.dll")]
    internal static partial uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out PDH_FMT_COUNTERVALUE value);

    [LibraryImport("pdh.dll")]
    internal static partial uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr buffer);
}

internal sealed class PdhCounter
{
    private readonly IntPtr _counter;
    private IntPtr _buffer;
    private uint _bufferSize;

    internal PdhCounter(IntPtr counter) => _counter = counter;

    /// <summary>The value of a single-instance counter, or null if there isn't one yet.</summary>
    public double? Value()
    {
        uint status = PdhQuery.PdhGetFormattedCounterValue(
            _counter, PdhQuery.PDH_FMT_DOUBLE | PdhQuery.PDH_FMT_NOCAP100, out _, out var value);
        return status == 0 && value.CStatus <= 1 ? value.DoubleValue : null;
    }

    /// <summary>Every instance of a wildcard counter, as (instance name, value).</summary>
    public List<KeyValuePair<string, double>> Values()
    {
        var result = new List<KeyValuePair<string, double>>();
        const uint format = PdhQuery.PDH_FMT_DOUBLE | PdhQuery.PDH_FMT_NOCAP100;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint size = _bufferSize;
            uint status = PdhQuery.PdhGetFormattedCounterArrayW(_counter, format, ref size, out uint count, _buffer);
            if (status == PdhQuery.PDH_MORE_DATA)
            {
                // Grow with headroom so we aren't reallocating every time a process starts.
                if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
                _bufferSize = size + size / 2 + 1024;
                _buffer = Marshal.AllocHGlobal((int)_bufferSize);
                continue;
            }
            if (status != 0 || _buffer == IntPtr.Zero) return result;

            int itemSize = Marshal.SizeOf<PdhQuery.PDH_FMT_COUNTERVALUE_ITEM_W>();
            for (int i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<PdhQuery.PDH_FMT_COUNTERVALUE_ITEM_W>(_buffer + i * itemSize);
                if (item.FmtValue.CStatus > 1) continue;
                string name = Marshal.PtrToStringUni(item.szName) ?? "";
                result.Add(new(name, item.FmtValue.DoubleValue));
            }
            return result;
        }
        return result;
    }
}
