using System;
using System.Management;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Notch.Services;

/// <summary>Listens for built-in display brightness changes (laptops). Silently does nothing on desktops.</summary>
public sealed class BrightnessService : IDisposable
{
    readonly Dispatcher _ui;
    ManagementEventWatcher? _watcher;

    public event Action<int>? Changed;

    public BrightnessService(Dispatcher ui) => _ui = ui;

    public void Start()
    {
        Task.Run(() =>
        {
            try
            {
                var scope = new ManagementScope(@"\\.\root\WMI");
                scope.Connect();
                var watcher = new ManagementEventWatcher(scope, new WqlEventQuery("SELECT * FROM WmiMonitorBrightnessEvent"));
                watcher.EventArrived += (_, e) =>
                {
                    try
                    {
                        int level = Convert.ToInt32(e.NewEvent["Brightness"]);
                        _ui.InvokeAsync(() => Changed?.Invoke(level));
                    }
                    catch { }
                };
                watcher.Start();
                _watcher = watcher;
            }
            catch
            {
                // No WMI brightness provider (external monitor / desktop PC).
            }
        });
    }

    public void Dispose()
    {
        try { _watcher?.Stop(); _watcher?.Dispose(); } catch { }
    }
}
