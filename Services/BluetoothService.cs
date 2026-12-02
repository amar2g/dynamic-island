using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using WDB = global::Windows.Devices.Bluetooth;
using WDE = global::Windows.Devices.Enumeration;
using WDR = global::Windows.Devices.Radios;

namespace Notch.Services;

public enum BtKind { Headphones, Speaker, Mouse, Keyboard, Gamepad, Phone, Computer, Other }

public sealed class BtDevice
{
    public required string Id { get; init; }
    public required string Address { get; init; }     // 12 hex digits, upper case
    /// <summary>Physical device id shared with its audio outputs (lower-case GUID, or "").</summary>
    public required string Container { get; init; }
    public required string Name { get; set; }
    public BtKind Kind { get; set; }
    public bool Connected { get; set; }
    /// <summary>Has a Windows audio driver, so the island can connect/disconnect it.</summary>
    public bool CanConnect { get; set; }
    public bool Busy { get; set; }
}

/// <summary>
/// Paired Bluetooth devices with live connection status, via Windows' device watcher. (Opening devices
/// directly with BluetoothDevice.FromIdAsync is refused for unpackaged desktop apps, so we don't.)
/// </summary>
public sealed class BluetoothService
{
    const string IsConnectedKey = "System.Devices.Aep.IsConnected";
    const string AddressKey = "System.Devices.Aep.DeviceAddress";
    const string CodMajorKey = "System.Devices.Aep.Bluetooth.Cod.Major";
    const string CodMinorKey = "System.Devices.Aep.Bluetooth.Cod.Minor";
    const string ContainerKey = "System.Devices.Aep.ContainerId";
    static readonly string[] Properties = { IsConnectedKey, AddressKey, CodMajorKey, CodMinorKey, ContainerKey };

    readonly Dispatcher _ui;
    readonly Dictionary<string, BtDevice> _byId = new();
    readonly List<WDE.DeviceWatcher> _watchers = new();
    int _watchersDone;

    public BluetoothService(Dispatcher ui) => _ui = ui;

    public event Action? Changed;
    public bool Loaded { get; private set; }

    /// <summary>One row per physical device (the same headphones can be paired twice, e.g. "Find My").</summary>
    public IReadOnlyList<BtDevice> Devices =>
        _byId.Values.GroupBy(d => d.Container.Length > 0 ? d.Container : d.Address)
              .Select(g => g.OrderByDescending(d => d.Connected).ThenBy(d => d.Name.Length).First())
              .OrderByDescending(d => d.Connected).ThenByDescending(d => d.CanConnect).ThenBy(d => d.Name)
              .ToList();

    // ---- the Bluetooth radio itself (on/off) ----

    WDR.Radio? _radio;
    Task? _radioInit;

    /// <summary>True/false once the radio is found; null if there's no Bluetooth radio or access was refused.</summary>
    public bool? RadioOn => _radio == null ? null : _radio.State == WDR.RadioState.On;

    public Task EnsureRadioAsync() => _radioInit ??= InitRadioAsync();

    async Task InitRadioAsync()
    {
        try
        {
            if (await WDR.Radio.RequestAccessAsync() != WDR.RadioAccessStatus.Allowed) return;
            var radios = await WDR.Radio.GetRadiosAsync();
            _radio = radios.FirstOrDefault(r => r.Kind == WDR.RadioKind.Bluetooth);
            if (_radio != null)
            {
                _radio.StateChanged += (sender, args) => _ui.InvokeAsync(async () =>
                {
                    Changed?.Invoke();
                    // Devices reconnect (or drop) a moment after the radio changes.
                    await Task.Delay(2500);
                    await UpdateConnectableAsync();
                });
            }
        }
        catch { }
        finally
        {
            Changed?.Invoke();
        }
    }

    /// <summary>Turns the Bluetooth radio on or off. Returns false if Windows refused.</summary>
    public async Task<bool> SetRadioAsync(bool on)
    {
        await EnsureRadioAsync();
        if (_radio == null) return false;
        try { return await _radio.SetStateAsync(on ? WDR.RadioState.On : WDR.RadioState.Off) == WDR.RadioAccessStatus.Allowed; }
        catch { return false; }
    }

    /// <summary>Starts watching on first use; afterwards re-checks which devices can be connected.</summary>
    public async Task RefreshAsync()
    {
        _ = EnsureRadioAsync();
        if (_watchers.Count == 0)
        {
            try
            {
                Watch(WDB.BluetoothDevice.GetDeviceSelectorFromPairingState(true));
                Watch(WDB.BluetoothLEDevice.GetDeviceSelectorFromPairingState(true));
            }
            catch
            {
                Loaded = true;
                Changed?.Invoke();
            }
            return;
        }
        await UpdateConnectableAsync();
    }

    void Watch(string selector)
    {
        var w = WDE.DeviceInformation.CreateWatcher(selector, Properties, WDE.DeviceInformationKind.AssociationEndpoint);
        w.Added += (_, info) => _ui.InvokeAsync(() => Upsert(info.Id, info.Name, info.Properties));
        w.Updated += (sender, update) => _ui.InvokeAsync(() =>
        {
            if (!_byId.TryGetValue(update.Id, out var d)) return;
            if (!update.Properties.TryGetValue(IsConnectedKey, out var c) || c is not bool connected) return;
            if (d.CanConnect)
            {
                // Audio devices: re-check whether their output is really live (the link comes up a moment before the audio).
                _ = UpdateConnectableAsync();
                _ = Task.Delay(2500).ContinueWith(_ => _ui.InvokeAsync(UpdateConnectableAsync));
            }
            else if (connected != d.Connected)
            {
                d.Connected = connected;
                d.Busy = false;
                Changed?.Invoke();
            }
        });
        w.Removed += (_, update) => _ui.InvokeAsync(() =>
        {
            if (_byId.Remove(update.Id)) Changed?.Invoke();
        });
        w.EnumerationCompleted += (_, _) => _ui.InvokeAsync(async () =>
        {
            if (++_watchersDone < _watchers.Count) return;
            Loaded = true;
            await UpdateConnectableAsync();
        });
        _watchers.Add(w);
        w.Start();
    }

    void Upsert(string id, string name, IReadOnlyDictionary<string, object> props)
    {
        string address = props.TryGetValue(AddressKey, out var a) && a is string s
            ? s.Replace(":", "").ToUpperInvariant()
            : id.Contains('-') ? id[(id.LastIndexOf('-') + 1)..].Replace(":", "").ToUpperInvariant() : id;
        bool connected = props.TryGetValue(IsConnectedKey, out var c) && c is bool b && b;
        uint major = props.TryGetValue(CodMajorKey, out var mj) && mj != null ? Convert.ToUInt32(mj) : 0;
        uint minor = props.TryGetValue(CodMinorKey, out var mn) && mn != null ? Convert.ToUInt32(mn) : 0;
        string container = props.TryGetValue(ContainerKey, out var ct) && ct is Guid g ? g.ToString() : "";

        _byId[id] = new BtDevice
        {
            Id = id,
            Address = address,
            Container = container,
            Name = string.IsNullOrWhiteSpace(name) ? "Bluetooth device" : name,
            Kind = KindOf(major, minor, name),
            Connected = connected,
        };
        if (Loaded) _ = UpdateConnectableAsync();
        else Changed?.Invoke();
    }

    /// <summary>
    /// Which devices have an audio driver we can drive, and - for those - whether their audio output is
    /// actually live. Windows' Bluetooth "connected" flag can be true with no sound path (AirPods' Find My
    /// link, for example), so for audio devices "Connected" means "you can play to it", matching the output picker.
    /// </summary>
    async Task UpdateConnectableAsync()
    {
        var containers = _byId.Values.Select(d => d.Container).Where(c => c.Length > 0).Distinct().ToList();
        HashSet<string> audio, live;
        try
        {
            (audio, live) = await Task.Run(() => (
                containers.Where(AudioOutputs.HasBluetoothAudio).ToHashSet(),
                AudioOutputs.List().Where(o => o.IsActive && o.Container.Length > 0).Select(o => o.Container).ToHashSet()));
        }
        catch { (audio, live) = (new(), new()); }

        foreach (var d in _byId.Values)
        {
            d.CanConnect = audio.Contains(d.Container);
            if (!d.CanConnect) continue;
            if (d.Kind == BtKind.Other) d.Kind = BtKind.Headphones;
            bool connected = live.Contains(d.Container);
            if (connected != d.Connected)
            {
                d.Connected = connected;
                d.Busy = false;
            }
        }
        Changed?.Invoke();
    }

    /// <summary>Connects or disconnects a Bluetooth audio device. Status updates arrive via <see cref="Changed"/>.</summary>
    public async Task<bool> SetConnectedAsync(BtDevice device, bool connect)
    {
        if (!device.CanConnect) return false;
        device.Busy = true;
        Changed?.Invoke();
        bool ok = await Task.Run(() => AudioOutputs.SetBluetoothAudioConnected(device.Container, connect));
        if (!ok)
        {
            device.Busy = false;
            Changed?.Invoke();
            return false;
        }
        // If Windows never reports the change, stop showing "Connecting..." after a while.
        _ = Task.Delay(TimeSpan.FromSeconds(12)).ContinueWith(_ => _ui.InvokeAsync(() =>
        {
            if (!device.Busy) return;
            device.Busy = false;
            Changed?.Invoke();
        }));
        return true;
    }

    /// <summary>Bluetooth "class of device": major 1 computer, 2 phone, 4 audio/video, 5 peripheral.</summary>
    static BtKind KindOf(uint major, uint minor, string? name)
    {
        switch (major)
        {
            case 4: return minor == 5 ? BtKind.Speaker : BtKind.Headphones;
            case 5:
                if ((minor & 0x20) != 0) return BtKind.Mouse;
                if ((minor & 0x10) != 0) return BtKind.Keyboard;
                if ((minor & 0x0F) is 1 or 2) return BtKind.Gamepad;
                break;
            case 2: return BtKind.Phone;
            case 1: return BtKind.Computer;
        }
        string n = (name ?? "").ToLowerInvariant();
        if (n.Contains("mouse")) return BtKind.Mouse;
        if (n.Contains("keyboard")) return BtKind.Keyboard;
        if (n.Contains("controller") || n.Contains("gamepad")) return BtKind.Gamepad;
        if (n.Contains("airpods") || n.Contains("buds") || n.Contains("headphone") || n.Contains("earbud")) return BtKind.Headphones;
        if (n.Contains("speaker")) return BtKind.Speaker;
        if (n.Contains("phone")) return BtKind.Phone;
        return BtKind.Other;
    }
}
