using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Notch.Interop;

namespace Notch.Services;

/// <summary>Watches the default speaker's master volume and exposes its live peak level.</summary>
public sealed class AudioService : IDisposable
{
    const int eRender = 0, eMultimedia = 1, CLSCTX_ALL = 23;

    readonly Dispatcher _ui;
    IMMDeviceEnumerator? _enumerator;
    IMMDevice? _device;
    IAudioEndpointVolume? _volume;
    IAudioMeterInformation? _meter;
    VolumeCallback? _callback;
    string? _deviceId;

    public event Action<float, bool>? VolumeChanged;

    public AudioService(Dispatcher ui) => _ui = ui;

    public void Start()
    {
        try
        {
            _enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            RefreshDevice();
        }
        catch { _enumerator = null; }
    }

    /// <summary>Re-binds to the default output device if it changed (headphones plugged in, etc).</summary>
    public void RefreshDevice()
    {
        if (_enumerator == null) return;
        try
        {
            if (_enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out var dev) != 0 || dev == null)
            {
                Release();
                return;
            }
            dev.GetId(out string id);
            if (id == _deviceId && _volume != null) return;

            Release();
            _device = dev;
            _deviceId = id;

            var iid = typeof(IAudioEndpointVolume).GUID;
            if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out object vol) == 0)
            {
                _volume = (IAudioEndpointVolume)vol;
                _callback = new VolumeCallback(this);
                _volume.RegisterControlChangeNotify(_callback);
            }

            iid = typeof(IAudioMeterInformation).GUID;
            if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out object meter) == 0)
                _meter = (IAudioMeterInformation)meter;
        }
        catch { Release(); }
    }

    /// <summary>Current output peak 0..1, or -1 if unavailable.</summary>
    public double Peak
    {
        get
        {
            if (_meter == null) return -1;
            try { return _meter.GetPeakValue(out float p) == 0 ? p : -1; }
            catch { return -1; }
        }
    }

    void OnNotify(IntPtr data)
    {
        var d = Marshal.PtrToStructure<AudioVolumeNotificationData>(data);
        _ui.InvokeAsync(() => VolumeChanged?.Invoke(d.MasterVolume, d.Muted != 0));
    }

    void Release()
    {
        try { if (_volume != null && _callback != null) _volume.UnregisterControlChangeNotify(_callback); } catch { }
        _volume = null;
        _meter = null;
        _callback = null;
        _device = null;
        _deviceId = null;
    }

    public void Dispose() => Release();

    sealed class VolumeCallback : IAudioEndpointVolumeCallback
    {
        readonly AudioService _owner;
        public VolumeCallback(AudioService owner) => _owner = owner;
        public int OnNotify(IntPtr notifyData)
        {
            try { _owner.OnNotify(notifyData); } catch { }
            return 0;
        }
    }
}
