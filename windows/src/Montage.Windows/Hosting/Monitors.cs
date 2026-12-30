using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Montage.Windows.Interop;

namespace Montage.Windows.Hosting;

internal static unsafe class Monitors
{
    /// <summary>Each monitor's rectangle in physical pixels, the primary one first.</summary>
    public static List<Rect32> All()
    {
        var found = new List<(bool Primary, Rect32 Bounds)>();
        var handle = GCHandle.Alloc(found);
        try
        {
            if (!NativeMethods.EnumDisplayMonitors(0, 0, &Collect, GCHandle.ToIntPtr(handle)))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        finally { handle.Free(); }
        return found.OrderByDescending(m => m.Primary).Select(m => m.Bounds).ToList();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Collect(nint monitor, nint deviceContext, Rect32* rect, nint data)
    {
        var info = new MonitorInfo { Size = (uint)sizeof(MonitorInfo) };
        if (NativeMethods.GetMonitorInfo(monitor, ref info))
            ((List<(bool, Rect32)>)GCHandle.FromIntPtr(data).Target!).Add(((info.Flags & 1) != 0, info.Monitor));
        return 1; // continue
    }
}
