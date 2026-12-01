using System;
using System.Windows.Threading;
using Notch.Interop;

namespace Notch.Services;

public sealed class PowerService
{
    readonly DispatcherTimer _timer;
    bool _initialized;
    int _lastWarning = 101;

    public bool HasBattery { get; private set; }
    public int Percent { get; private set; } = 100;
    public bool OnAC { get; private set; } = true;

    public event Action<bool>? PluggedChanged;
    public event Action<int>? LowBattery;

    public PowerService(Dispatcher ui)
    {
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1.5), DispatcherPriority.Background, (_, _) => Poll(), ui);
    }

    public void Start()
    {
        Poll();
        _timer.Start();
    }

    void Poll()
    {
        if (!Native.GetSystemPowerStatus(out var st)) return;
        HasBattery = (st.BatteryFlag & 128) == 0 && st.BatteryFlag != 255 && st.BatteryLifePercent != 255;
        Percent = st.BatteryLifePercent > 100 ? 100 : st.BatteryLifePercent;
        bool ac = st.ACLineStatus == 1;

        if (ac != OnAC)
        {
            OnAC = ac;
            if (_initialized && HasBattery) PluggedChanged?.Invoke(ac);
        }

        if (HasBattery && !ac)
        {
            foreach (int threshold in new[] { 10, 20 })
            {
                if (Percent <= threshold && _lastWarning > threshold)
                {
                    _lastWarning = threshold;
                    if (_initialized) LowBattery?.Invoke(Percent);
                    break;
                }
            }
        }
        else _lastWarning = 101;

        _initialized = true;
    }
}
