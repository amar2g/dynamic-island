using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using Notch.Interop;

namespace Notch.Services;

public enum OutputKind { Speakers, Headphones, Bluetooth, Display, Other }

/// <param name="Id">Endpoint id (what Windows uses to set the default).</param>
/// <param name="Container">For Bluetooth outputs, the physical device's container id (lower-case GUID); else "".</param>
public sealed record AudioOutput(string Id, string Name, string Detail, OutputKind Kind, bool IsDefault, bool IsActive, string Container);

/// <summary>
/// Audio outputs (speakers, displays, Bluetooth), switching the default one, and connecting or
/// disconnecting Bluetooth audio devices the way the Windows Settings "Connect" button does.
///
/// Bluetooth audio can be wired two ways: the classic driver (ids contain BTHENUM/BTHHFENUM and the device
/// address) or Windows 11's "sideband" path (ids contain a2dp.../hfp...sideband and no address). Every output
/// carries a container id naming the physical device, so that's how outputs are tied to a Bluetooth device.
/// Each call makes its own COM objects, so it's safe to run on a background thread.
/// </summary>
public static class AudioOutputs
{
    const int eRender = 0, eAll = 2, CLSCTX_ALL = 23;
    const int DEVICE_STATE_ACTIVE = 0x1, DEVICE_STATE_NOTPRESENT = 0x4, DEVICE_STATE_UNPLUGGED = 0x8, DEVICE_STATEMASK_ALL = 0xF;

    static readonly PropertyKey DeviceDesc = new("a45c254e-df1c-4efd-8020-67d146a850e0", 2);       // "Speakers", "Headphones"
    static readonly PropertyKey InterfaceName = new("026e516e-b814-414b-83cd-856d6fef4822", 2);    // "Realtek(R) Audio", "amartya's airpods"
    static readonly PropertyKey FormFactor = new("1da5d803-d492-4edd-8c23-e0c0ffee7f0e", 0);
    static readonly PropertyKey ContainerId = new("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c", 2);

    // Bluetooth audio driver property set: one-shot reconnect (0) / disconnect (1), performed by a GET.
    static readonly Guid KsPropSetBtAudio = new("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D");
    const uint KSPROPERTY_ONESHOT_RECONNECT = 0, KSPROPERTY_ONESHOT_DISCONNECT = 1, KSPROPERTY_TYPE_GET = 1;

    static readonly Regex BluetoothDriver = new(@"bth(?:hf)?enum|a2dp\w*sideband|hfp\w*sideband", RegexOptions.IgnoreCase);
    static readonly Regex HandsFreeDriver = new(@"bthhfenum|hfp\w*sideband", RegexOptions.IgnoreCase);

    static IMMDeviceEnumerator NewEnumerator() => (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();

    sealed record Endpoint(IMMDevice Device, string Id, int State, string Driver, string Container);

    /// <summary>All endpoints (any state) with the driver they're wired to and their physical device.</summary>
    static List<Endpoint> Endpoints(IMMDeviceEnumerator en, int flow, int states)
    {
        var list = new List<Endpoint>();
        if (en.EnumAudioEndpoints(flow, states, out var col) != 0) return list;
        col.GetCount(out uint n);
        for (uint i = 0; i < n; i++)
        {
            if (col.Item(i, out var dev) != 0 || dev == null) continue;
            if (dev.GetId(out string id) != 0) continue;
            dev.GetState(out int state);
            list.Add(new Endpoint(dev, id, state, DriverIdOf(dev) ?? "", ContainerOf(dev)));
        }
        return list;
    }

    public static string? DefaultId()
    {
        try
        {
            var en = NewEnumerator();
            if (en.GetDefaultAudioEndpoint(eRender, 1, out var dev) != 0 || dev == null) return null;
            return dev.GetId(out string id) == 0 ? id : null;
        }
        catch { return null; }
    }

    /// <summary>Connected outputs, plus Bluetooth audio devices that are paired but not connected.</summary>
    public static List<AudioOutput> List()
    {
        var result = new List<AudioOutput>();
        try
        {
            var en = NewEnumerator();
            string? def = DefaultId();
            var candidates = new List<(AudioOutput Output, bool HandsFree)>();
            // A switched-off Bluetooth device's outputs are "not present"; we still list those so you can pick them.
            foreach (var e in Endpoints(en, eRender, DEVICE_STATE_ACTIVE | DEVICE_STATE_NOTPRESENT | DEVICE_STATE_UNPLUGGED))
            {
                bool active = (e.State & DEVICE_STATE_ACTIVE) != 0;
                bool bt = BluetoothDriver.IsMatch(e.Driver);
                if (!active && !bt) continue; // unplugged wired jacks / absent displays aren't choosable

                var props = ReadProps(e.Device);
                var kind = bt ? OutputKind.Bluetooth : props.FormFactor switch
                {
                    1 => OutputKind.Speakers,
                    3 or 5 => OutputKind.Headphones,
                    8 or 9 => OutputKind.Display,
                    _ => OutputKind.Other,
                };
                string name = bt ? props.Interface : props.Desc;
                string detail = bt ? (active ? "Bluetooth" : "Bluetooth · not connected") : props.Interface;
                if (string.IsNullOrWhiteSpace(name)) name = props.Interface.Length > 0 ? props.Interface : "Audio output";

                candidates.Add((new AudioOutput(e.Id, name, detail, kind, e.Id == def, active, bt ? e.Container : ""),
                                HandsFreeDriver.IsMatch(e.Driver)));
            }

            // One row per Bluetooth device (it can be paired twice, e.g. "Find My", and has stereo + hands-free
            // outputs): prefer the default, then a connected one, then stereo, then the shorter name.
            foreach (var group in candidates.GroupBy(c => c.Output.Container.Length > 0 ? c.Output.Container : c.Output.Id))
            {
                var pick = group.OrderByDescending(c => c.Output.IsDefault)
                                .ThenByDescending(c => c.Output.IsActive)
                                .ThenBy(c => c.HandsFree)
                                .ThenBy(c => c.Output.Name.Length)
                                .First();
                result.Add(pick.Output);
            }
        }
        catch { }

        return result.OrderByDescending(o => o.IsActive).ThenBy(o => o.Kind).ThenBy(o => o.Name).ToList();
    }

    public static AudioOutput? Current() => List().FirstOrDefault(o => o.IsDefault);

    /// <summary>Makes this output the default for music, system sounds and calls.</summary>
    public static bool SetDefault(string endpointId)
    {
        try
        {
            var policy = (IPolicyConfig)new PolicyConfigClient();
            bool ok = true;
            for (int role = 0; role <= 2; role++) ok &= policy.SetDefaultEndpoint(endpointId, role) == 0;
            return ok;
        }
        catch { return false; }
    }

    /// <summary>True if Windows has a Bluetooth audio driver for this physical device.</summary>
    public static bool HasBluetoothAudio(string container)
    {
        if (string.IsNullOrEmpty(container)) return false;
        try
        {
            return Endpoints(NewEnumerator(), eAll, DEVICE_STATEMASK_ALL)
                .Any(e => e.Container == container && BluetoothDriver.IsMatch(e.Driver));
        }
        catch { return false; }
    }

    /// <summary>
    /// Connects or disconnects a paired Bluetooth audio device by sending its audio driver the same one-shot
    /// reconnect/disconnect request Windows Settings uses. Tries every driver path the device has (live ones
    /// first, since only those can be opened). Returns true if a driver accepted it.
    /// </summary>
    public static bool SetBluetoothAudioConnected(string container, bool connect)
    {
        if (string.IsNullOrEmpty(container)) return false;
        bool any = false;
        try
        {
            var en = NewEnumerator();
            var drivers = Endpoints(en, eAll, DEVICE_STATEMASK_ALL)
                .Where(e => e.Container == container && BluetoothDriver.IsMatch(e.Driver))
                .OrderBy(e => e.State == DEVICE_STATE_ACTIVE ? 0 : e.State == DEVICE_STATE_UNPLUGGED ? 1 : 2)
                .Select(e => e.Driver)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var driverId in drivers)
            {
                try
                {
                    if (en.GetDevice(driverId, out var driver) != 0 || driver == null) continue;
                    var iid = typeof(IKsControl).GUID;
                    if (driver.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out object o) != 0) continue; // path not live
                    var request = new KsPropertyRequest
                    {
                        Set = KsPropSetBtAudio,
                        Id = connect ? KSPROPERTY_ONESHOT_RECONNECT : KSPROPERTY_ONESHOT_DISCONNECT,
                        Flags = KSPROPERTY_TYPE_GET,
                    };
                    if (((IKsControl)o).KsProperty(ref request, (uint)Marshal.SizeOf<KsPropertyRequest>(), IntPtr.Zero, 0, out _) >= 0)
                    {
                        any = true;
                        if (connect) break; // one reconnect brings the whole device back
                    }
                }
                catch { }
            }
        }
        catch { }
        return any;
    }

    /// <summary>Waits until a Bluetooth output for this device is active, then returns its endpoint id.</summary>
    public static string? WaitForActiveBluetoothOutput(string container, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            var o = List().FirstOrDefault(x => x.Container == container && x.IsActive);
            if (o != null) return o.Id;
            Thread.Sleep(350);
        }
        return null;
    }

    /// <summary>The id of the driver (KS filter) an endpoint's first connector is wired to.</summary>
    static string? DriverIdOf(IMMDevice dev)
    {
        try
        {
            var iid = typeof(IDeviceTopology).GUID;
            if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out object o) != 0) return null;
            var topology = (IDeviceTopology)o;
            if (topology.GetConnector(0, out var connector) != 0 || connector == null) return null;
            return connector.GetDeviceIdConnectedTo(out string id) == 0 ? id : null;
        }
        catch { return null; }
    }

    /// <summary>The physical device an endpoint belongs to, as a lower-case GUID string ("" if unknown).</summary>
    static string ContainerOf(IMMDevice dev)
    {
        try
        {
            if (dev.OpenPropertyStore(0, out var store) != 0 || store == null) return "";
            var key = ContainerId;
            if (store.GetValue(ref key, out var pv) != 0) return "";
            try { return pv.VarType == 72 /* VT_CLSID */ && pv.Pointer != IntPtr.Zero ? Marshal.PtrToStructure<Guid>(pv.Pointer).ToString() : ""; }
            finally { PropVariantNative.PropVariantClear(ref pv); }
        }
        catch { return ""; }
    }

    static (string Desc, string Interface, uint FormFactor) ReadProps(IMMDevice dev)
    {
        string desc = "", iface = "";
        uint form = 10;
        try
        {
            if (dev.OpenPropertyStore(0 /* STGM_READ */, out var store) != 0 || store == null) return (desc, iface, form);
            desc = ReadString(store, DeviceDesc);
            iface = ReadString(store, InterfaceName);
            var key = FormFactor;
            if (store.GetValue(ref key, out var pv) == 0)
            {
                if (pv.VarType == 19 /* VT_UI4 */) form = pv.UInt;
                PropVariantNative.PropVariantClear(ref pv);
            }
        }
        catch { }
        return (desc, iface, form);
    }

    static string ReadString(IPropertyStore store, PropertyKey key)
    {
        if (store.GetValue(ref key, out var pv) != 0) return "";
        try { return pv.VarType == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(pv.Pointer) ?? "" : ""; }
        finally { PropVariantNative.PropVariantClear(ref pv); }
    }
}
