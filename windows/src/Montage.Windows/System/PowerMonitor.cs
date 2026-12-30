using System.ComponentModel;
using System.Runtime.InteropServices;
using Montage.Windows.Interop;

namespace Montage.Windows.Platform;

/// <summary>
/// Energy saving (battery saver, or Energy Saver on Windows 11 24H2), and whether anyone can see the screen (display off or the PC suspended).
/// Create, use and dispose on the UI thread; events are raised there.
/// </summary>
public sealed class PowerMonitor : IDisposable
{
    private static readonly Guid PowerSavingStatus = new("e00958c0-c213-4ace-ac77-fecced2eeea5");
    private static readonly Guid ConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");

    // Data is an ENERGY_SAVER_STATUS: 0 off, 1 standard, 2 high savings. It can be on while plugged in.
    private static readonly Guid EnergySaverStatus = new("550e8400-e29b-41d4-a716-446655440000");

    private readonly EnergyState _energy = new();
    private readonly HiddenWindow _window;
    private readonly List<nint> _registrations = [];
    private readonly SleepState _sleep = new();

    public PowerMonitor()
    {
        _energy.ReportBatterySaver(ReadBatterySaver());
        _window = new HiddenWindow(OnMessage);
        foreach (var setting in new[] { PowerSavingStatus, ConsoleDisplayState })
        {
            var registration = NativeMethods.RegisterPowerSettingNotification(_window.Handle, setting, 0 /* window handle */);
            if (registration == 0)
            {
                var error = Marshal.GetLastPInvokeError();
                Dispose();
                throw new Win32Exception(error);
            }
            _registrations.Add(registration);
        }
        // Older versions of Windows may not know this one.
        var energySaver = NativeMethods.RegisterPowerSettingNotification(_window.Handle, EnergySaverStatus, 0);
        if (energySaver != 0) _registrations.Add(energySaver);
    }

    /// <summary>True under either battery saver or Energy Saver.</summary>
    public bool BatterySaver => _energy.Saving;
    public bool DisplaysAsleep => _sleep.Asleep;

    public event Action? BatterySaverChanged;
    public event Action? DisplaySlept;
    public event Action? DisplayWoke;

    private void OnMessage(int message, nint wParam, nint lParam)
    {
        if (message != NativeMethods.WmPowerBroadcast) return;
        var wasAsleep = _sleep.Asleep;
        switch ((int)wParam)
        {
            case 0x4: // PBT_APMSUSPEND
                _sleep.Suspended = true;
                break;
            case 0x12: // PBT_APMRESUMEAUTOMATIC, sent on every resume
                _sleep.Suspended = false;
                RefreshBatterySaver();
                break;
            case 0x8013 when lParam != 0: // PBT_POWERSETTINGCHANGE: GUID, DWORD length, data
                var setting = Marshal.PtrToStructure<Guid>(lParam);
                if (setting == PowerSavingStatus) RefreshBatterySaver();
                else if (setting == EnergySaverStatus)
                {
                    var length = Marshal.ReadInt32(lParam, 16);
                    if (_energy.ReportEnergySaver(length, length >= 4 ? Marshal.ReadInt32(lParam, 20) : 0))
                        BatterySaverChanged?.Invoke();
                }
                else if (setting == ConsoleDisplayState && Marshal.ReadInt32(lParam, 16) >= 4)
                    _sleep.DisplayOff = Marshal.ReadInt32(lParam, 20) == 0; // 1 on, 2 dimmed
                break;
        }
        if (_sleep.Asleep != wasAsleep) (_sleep.Asleep ? DisplaySlept : DisplayWoke)?.Invoke();
    }

    private void RefreshBatterySaver()
    {
        if (_energy.ReportBatterySaver(ReadBatterySaver())) BatterySaverChanged?.Invoke();
    }

    private static bool ReadBatterySaver() =>
        NativeMethods.GetSystemPowerStatus(out var status) && status.SystemStatusFlag == 1;

    public void Dispose()
    {
        foreach (var registration in _registrations) NativeMethods.UnregisterPowerSettingNotification(registration);
        _registrations.Clear();
        _window.Dispose();
    }
}

/// <summary>The last report of each kind of saver. Each report returns whether the combination changed.</summary>
internal sealed class EnergyState
{
    private bool _batterySaver;
    private bool _energySaver;

    public bool Saving => _batterySaver || _energySaver;

    public bool ReportBatterySaver(bool on)
    {
        var was = Saving;
        _batterySaver = on;
        return Saving != was;
    }

    public bool ReportEnergySaver(int dataLength, int status)
    {
        if (dataLength < 4) return false;
        var was = Saving;
        _energySaver = status != 0;
        return Saving != was;
    }
}

internal sealed class SleepState
{
    public bool DisplayOff { get; set; }
    public bool Suspended { get; set; }
    public bool Asleep => DisplayOff || Suspended;
}
