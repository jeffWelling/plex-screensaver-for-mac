using Montage.Core.Playback;
using Montage.Windows.Interop;

namespace Montage.Windows.Platform;

/// <summary>
/// Samples the Thermal Zone Information passive limit every 30 seconds. A PC without the counter
/// stays nominal.
/// </summary>
public sealed class ThermalMonitor : IDisposable
{
    private const string CounterPath = @"\Thermal Zone Information(*)\% Passive Limit";

    private readonly Lock _lock = new();
    private readonly Timer _timer;
    private nint _query;
    private nint _counter;
    private volatile ThermalState _state;
    private bool _disposed;

    public ThermalMonitor(TimeSpan? interval = null)
    {
        _timer = new Timer(_ => Poll());
        _timer.Change(TimeSpan.Zero, interval ?? TimeSpan.FromSeconds(30));
    }

    public ThermalState State => _state;

    /// <summary>Raised on a thread-pool thread.</summary>
    public event Action? Changed;

    /// <summary>
    /// 100% is nominal, 75 to 99 fair, 40 to 74 serious and below 40 critical; the worst zone
    /// wins. Zero and out-of-range readings are zones that report nothing.
    /// </summary>
    public static ThermalState FromPassiveLimits(IEnumerable<double> percentages)
    {
        var worst = ThermalState.Nominal;
        foreach (var value in percentages)
        {
            if (!(value > 0 && value < 100)) continue;
            var state = value >= 75 ? ThermalState.Fair : value >= 40 ? ThermalState.Serious : ThermalState.Critical;
            if (state > worst) worst = state;
        }
        return worst;
    }

    private void Poll()
    {
        // A slow provider must not stack up callbacks.
        if (!_lock.TryEnter()) return;
        ThermalState state;
        try
        {
            if (_disposed) return;
            state = FromPassiveLimits(Sample());
            if (state == _state) return;
            _state = state;
        }
        finally { _lock.Exit(); }
        Changed?.Invoke();
    }

    private unsafe List<double> Sample()
    {
        var values = new List<double>();
        if (_query == 0)
        {
            if (NativeMethods.PdhOpenQuery(0, 0, out var query) != 0) return values;
            if (NativeMethods.PdhAddEnglishCounter(query, CounterPath, 0, out _counter) != 0)
            {
                NativeMethods.PdhCloseQuery(query);
                return values;
            }
            _query = query;
        }
        if (NativeMethods.PdhCollectQueryData(_query) != 0) return values;
        uint size = 0, count = 0;
        if (NativeMethods.PdhGetFormattedCounterArray(_counter, NativeMethods.PdhFormatDouble, ref size, ref count, null)
            != NativeMethods.PdhMoreData || size == 0) return values;
        var buffer = new byte[size];
        fixed (byte* pointer = buffer)
        {
            if (NativeMethods.PdhGetFormattedCounterArray(_counter, NativeMethods.PdhFormatDouble, ref size, ref count, pointer) != 0)
                return values;
            var items = (PdhCounterValueItem*)pointer;
            for (var i = 0; i < count; i++)
                if (items[i].Status is 0 or 1) values.Add(items[i].Value); // valid or new data
        }
        return values;
    }

    public void Dispose()
    {
        _timer.Dispose();
        lock (_lock)
        {
            _disposed = true;
            if (_query != 0) NativeMethods.PdhCloseQuery(_query);
            _query = 0;
        }
    }
}
