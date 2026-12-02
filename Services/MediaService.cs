using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WMC = global::Windows.Media.Control;
using WSS = global::Windows.Storage.Streams;

namespace Notch.Services;

/// <summary>
/// Reads "Now Playing" from Windows' system media controls (Spotify, browsers,
/// Apple Music, Media Player, ...) and lets the notch control playback.
/// </summary>
public sealed class MediaService
{
    readonly Dispatcher _ui;
    readonly DispatcherTimer _poll;
    WMC.GlobalSystemMediaTransportControlsSessionManager? _manager;
    WMC.GlobalSystemMediaTransportControlsSession? _session;
    string? _sessionId;
    TimeSpan _position, _duration, _start;
    DateTimeOffset _positionAt = DateTimeOffset.Now;
    int _propsVersion;
    bool _firstLoad = true;

    public string Title { get; private set; } = "";
    public string Artist { get; private set; } = "";
    public string Album { get; private set; } = "";
    public string SourceApp => _sessionId ?? "";
    public BitmapSource? Art { get; private set; }
    public Color Accent { get; private set; } = Colors.White;
    /// <summary>Two darkened colours from the cover, for the lyrics page background.</summary>
    public (Color A, Color B) Backdrop { get; private set; } = ColorUtil.Neutral;
    public bool IsPlaying { get; private set; }
    public bool HasSession => _session != null && Title.Length > 0;
    public TimeSpan Duration => _duration;

    public TimeSpan Position
    {
        get
        {
            var p = _position;
            if (IsPlaying) p += DateTimeOffset.Now - _positionAt;
            if (_duration > TimeSpan.Zero && p > _duration) p = _duration;
            return p < TimeSpan.Zero ? TimeSpan.Zero : p;
        }
    }

    public event Action? Changed;
    public event Action? TrackChanged;
    public event Action<bool>? PlaybackChanged;

    public MediaService(Dispatcher ui)
    {
        _ui = ui;
        _poll = new DispatcherTimer(TimeSpan.FromSeconds(1.5), DispatcherPriority.Background, (_, _) => Poll(), ui);
    }

    public async void Start()
    {
        try { _manager = await WMC.GlobalSystemMediaTransportControlsSessionManager.RequestAsync(); }
        catch { return; }
        _manager.SessionsChanged += (_, _) => _ui.InvokeAsync(Poll);
        _manager.CurrentSessionChanged += (_, _) => _ui.InvokeAsync(Poll);
        Poll();
        _poll.Start();
    }

    static bool IsSessionPlaying(WMC.GlobalSystemMediaTransportControlsSession s)
    {
        try { return s.GetPlaybackInfo()?.PlaybackStatus == WMC.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing; }
        catch { return false; }
    }

    /// <summary>Prefers whatever is actually playing; otherwise sticks with the last session.</summary>
    void Poll()
    {
        if (_manager == null) return;
        WMC.GlobalSystemMediaTransportControlsSession? pick = null;
        try
        {
            var sessions = _manager.GetSessions();
            WMC.GlobalSystemMediaTransportControlsSession? same = null, playing = null;
            foreach (var s in sessions)
            {
                if (s.SourceAppUserModelId == _sessionId) same = s;
                if (playing == null && IsSessionPlaying(s)) playing = s;
            }
            if (same != null && IsSessionPlaying(same)) pick = same;
            else pick = playing ?? same ?? _manager.GetCurrentSession();
        }
        catch { }

        Attach(pick);
        if (_session != null)
        {
            ReadTimeline();
            ReadPlayback();
        }
    }

    void Attach(WMC.GlobalSystemMediaTransportControlsSession? s)
    {
        string? id = null;
        try { id = s?.SourceAppUserModelId; } catch { s = null; }
        if (s != null && _session != null && id == _sessionId) return;
        if (s == null && _session == null) return;

        if (_session != null)
        {
            try
            {
                _session.MediaPropertiesChanged -= OnPropsChanged;
                _session.PlaybackInfoChanged -= OnPlaybackChanged;
                _session.TimelinePropertiesChanged -= OnTimelineChanged;
            }
            catch { }
        }

        _session = s;
        _sessionId = id;

        if (s == null)
        {
            Title = Artist = "";
            Art = null;
            Accent = Colors.White;
            Backdrop = ColorUtil.Neutral;
            _duration = TimeSpan.Zero;
            if (IsPlaying) { IsPlaying = false; PlaybackChanged?.Invoke(false); }
            Changed?.Invoke();
            return;
        }

        s.MediaPropertiesChanged += OnPropsChanged;
        s.PlaybackInfoChanged += OnPlaybackChanged;
        s.TimelinePropertiesChanged += OnTimelineChanged;
        ReadTimeline();
        ReadPlayback();
        _ = LoadPropertiesAsync();
    }

    void OnPropsChanged(WMC.GlobalSystemMediaTransportControlsSession s, WMC.MediaPropertiesChangedEventArgs a) =>
        _ui.InvokeAsync(() => { _ = LoadPropertiesAsync(); });

    void OnPlaybackChanged(WMC.GlobalSystemMediaTransportControlsSession s, WMC.PlaybackInfoChangedEventArgs a) =>
        _ui.InvokeAsync(() => { ReadTimeline(); ReadPlayback(); });

    void OnTimelineChanged(WMC.GlobalSystemMediaTransportControlsSession s, WMC.TimelinePropertiesChangedEventArgs a) =>
        _ui.InvokeAsync(ReadTimeline);

    async Task LoadPropertiesAsync()
    {
        var s = _session;
        if (s == null) return;
        int version = ++_propsVersion;

        WMC.GlobalSystemMediaTransportControlsSessionMediaProperties? p;
        try { p = await s.TryGetMediaPropertiesAsync(); }
        catch { return; }
        if (p == null || version != _propsVersion || !ReferenceEquals(s, _session)) return;

        string title = p.Title ?? "";
        string artist = string.IsNullOrWhiteSpace(p.Artist) ? (p.AlbumArtist ?? "") : p.Artist;
        Album = p.AlbumTitle ?? "";
        bool trackChanged = title != Title || artist != Artist;
        Title = title;
        Artist = artist;

        BitmapSource? art = null;
        try { art = await LoadArtAsync(p.Thumbnail); } catch { }
        if (version != _propsVersion) return;

        if (art != null || trackChanged)
        {
            Art = art;
            Accent = art != null ? ColorUtil.Accent(art) : Colors.White;
            Backdrop = art != null ? ColorUtil.Backdrop(art) : ColorUtil.Neutral;
        }

        Changed?.Invoke();
        if (trackChanged && title.Length > 0 && !_firstLoad) TrackChanged?.Invoke();
        _firstLoad = false;
    }

    static async Task<BitmapSource?> LoadArtAsync(WSS.IRandomAccessStreamReference? reference)
    {
        if (reference == null) return null;
        using var ras = await reference.OpenReadAsync();
        if (ras == null || ras.Size == 0) return null;
        using var src = ras.AsStreamForRead();
        var ms = new MemoryStream();
        await src.CopyToAsync(ms);
        ms.Position = 0;

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.DecodePixelWidth = 240;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    void ReadPlayback()
    {
        bool playing = _session != null && IsSessionPlaying(_session);
        if (playing == IsPlaying) return;
        _position = Position;
        _positionAt = DateTimeOffset.Now;
        IsPlaying = playing;
        PlaybackChanged?.Invoke(playing);
        Changed?.Invoke();
    }

    void ReadTimeline()
    {
        try
        {
            var t = _session?.GetTimelineProperties();
            if (t == null) return;
            _start = t.StartTime;
            _duration = t.EndTime - t.StartTime;
            _position = t.Position - t.StartTime;
            _positionAt = t.LastUpdatedTime;
            if (_positionAt.Year < 2000 || _positionAt > DateTimeOffset.Now) _positionAt = DateTimeOffset.Now;
        }
        catch { }
    }

    public async void TogglePlayPause()
    {
        var s = _session;
        if (s == null) return;
        // Optimistic: flip the UI immediately so the icon morph feels instant.
        _position = Position;
        _positionAt = DateTimeOffset.Now;
        IsPlaying = !IsPlaying;
        PlaybackChanged?.Invoke(IsPlaying);
        Changed?.Invoke();
        try { await s.TryTogglePlayPauseAsync(); } catch { }
    }

    public async void Next()
    {
        var s = _session;
        if (s == null) return;
        try { await s.TrySkipNextAsync(); } catch { }
    }

    public async void Previous()
    {
        var s = _session;
        if (s == null) return;
        try { await s.TrySkipPreviousAsync(); } catch { }
    }

    public async void Seek(TimeSpan position)
    {
        var s = _session;
        if (s == null) return;
        _position = position;
        _positionAt = DateTimeOffset.Now;
        try { await s.TryChangePlaybackPositionAsync((_start + position).Ticks); } catch { }
    }
}
