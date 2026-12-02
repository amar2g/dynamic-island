using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;
using Notch.Animation;
using Notch.Interop;
using Notch.Services;

namespace Notch;

public partial class MainWindow : Window
{
    const double WinW = 720, WinH = 330, Cx = WinW / 2;
    const double TopGap = 10;      // floating gap below the top edge of the screen
    const double PadLeft = 12;     // inset when docked to the left of the taskbar
    const double CompactBaseWidth = 280, CompactMaxWidth = 560;

    enum Mode { Hidden, Idle, Compact, Hud, Toast, Peek, Expanded, ClaudeWorking, ClaudeAlert }
    enum Tab { Home = 0, Lyrics = 1, Shelf = 2, Devices = 3, Settings = 4 }

    readonly record struct ShapeSpec(double W, double H, double Radius);

    ShapeSpec SpecFor(Mode m) => m switch
    {
        Mode.Hidden => new(80, 12, 99),
        Mode.Idle => new(170, 32, 99),
        Mode.Compact => new(_compactWidth, 32, 99),
        Mode.Hud => new(300, 36, 99),
        Mode.Toast => new(330, 36, 99),
        Mode.Peek => new(400, 76, 30),
        Mode.Expanded => new(600, ExpandedHeight, 36),
        Mode.ClaudeWorking => new(280, 32, 99),
        Mode.ClaudeAlert => new(380, 64, 32),
        _ => new(170, 32, 99),
    };

    sealed class Layer
    {
        public Layer(FrameworkElement el, Mode mode, bool fluid)
        {
            El = el;
            Mode = mode;
            Fluid = fluid;
            el.RenderTransform = Scale;
            el.Visibility = Visibility.Collapsed;
            el.Opacity = 0;
        }
        public readonly FrameworkElement El;
        public readonly Mode Mode;
        /// <summary>Fluid layers resize with the pill every frame so their content hugs its edges.</summary>
        public readonly bool Fluid;
        public readonly Spring P = new(0, 0.0015);
        public readonly ScaleTransform Scale = new(0.9, 0.9);
        public readonly BlurEffect Blur = new() { RenderingBias = RenderingBias.Performance };
    }

    // ---- the island's shape: size, corner radius, overall opacity, shadow ----
    // (No drop shadow: redrawing it every frame halved the frame rate and froze each transition ~300 ms.)
    readonly Spring _w = new(80, 0.05), _h = new(12, 0.05), _r = new(6, 0.02), _alpha = new(0, 0.002);
    readonly List<Layer> _layers = new();

    readonly Settings _settings;
    readonly MediaService _media;
    readonly AudioService _audio;
    readonly PowerService _power;
    readonly BrightnessService _brightness;
    readonly LyricsService _lyricsService = new();
    readonly DispatcherTimer _tick;

    public ObservableCollection<ShelfItem> Shelf { get; } = new();

    Mode _mode = Mode.Hidden, _lastShapeMode = Mode.Hidden;
    Tab _tab = Tab.Home;
    IslandPlacement _placement;
    // Taskbar placement: where the island's bottom edge sits - inside the taskbar for the pill (rest),
    // just above it for taller views (lifted). Sprung, so the card slides up out of the taskbar.
    double _bottomRest = WinH - 8, _bottomLifted = WinH - 8;
    readonly Spring _anchor = new(WinH - 8, 0.05);
    double _compactWidth = CompactBaseWidth;
    IntPtr _hwnd;
    bool _started, _hover, _lastHoverShape, _pressed, _expanded, _dragOver, _draggingOut, _fullscreen,
         _framesOn, _glyphPlaying, _openedFromTray, _pinned, _forceVisible;
    DateTime _startedAt, _hoverSince, _lastInside = DateTime.MinValue, _hudUntil, _toastUntil, _peekUntil,
             _pauseGraceUntil, _dragLeftAt = DateTime.MaxValue, _lyricsManualUntil;
    TimeSpan _lastFrame;
    Point _lastCursor;
    DateTime _cursorMovedAt;
    double _barAccum;
    int _tickCount;
    object? _shownArt;
    Point _tileDownPos;

    // ---- lyrics ----
    Lyrics? _lyrics;
    string _lyricsKey = "";
    bool _lyricsLoading, _lyricsDone, _lyricAFront, _compactLyricShown;
    int _lyricIndex = -2, _lyricsVersion;
    readonly List<TextBlock> _lyricLines = new();

    public MainWindow(Settings settings)
    {
        _settings = settings;
        InitializeComponent();
        Width = WinW;
        Height = WinH;

        _layers.Add(new Layer(LayerIdle, Mode.Idle, fluid: true));
        _layers.Add(new Layer(LayerCompact, Mode.Compact, fluid: true));
        _layers.Add(new Layer(LayerHud, Mode.Hud, fluid: true));
        _layers.Add(new Layer(LayerToast, Mode.Toast, fluid: true));
        _layers.Add(new Layer(LayerPeek, Mode.Peek, fluid: false));
        _layers.Add(new Layer(LayerExpanded, Mode.Expanded, fluid: false));
        _layers.Add(new Layer(LayerClaude, Mode.ClaudeWorking, fluid: true));
        _layers.Add(new Layer(LayerClaudeAlert, Mode.ClaudeAlert, fluid: false));

        foreach (var tb in new[] { LyricA, LyricB })
        {
            tb.RenderTransform = new TranslateTransform();
            tb.Effect = new BlurEffect { Radius = 0, RenderingBias = RenderingBias.Performance };
        }

        LyricsPanel.SizeChanged += (_, e) =>
        {
            LyricsStack.Width = Math.Max(0, e.NewSize.Width - 12);
            if (LyricsPanel.OpacityMask is LinearGradientBrush fade && !fade.IsFrozen) fade.EndPoint = new Point(0, e.NewSize.Height);
        };
        PlayGlyph.RenderTransform = new ScaleTransform(1, 1);
        PauseGlyph.RenderTransform = new ScaleTransform(0.4, 0.4);
        ShelfItems.ItemsSource = Shelf;
        UpdateShelfState();

        _media = new MediaService(Dispatcher);
        _audio = new AudioService(Dispatcher);
        _power = new PowerService(Dispatcher);
        _brightness = new BrightnessService(Dispatcher);

        _media.Changed += UpdateMediaUI;
        _media.TrackChanged += OnTrackChanged;
        _media.PlaybackChanged += OnPlaybackChanged;
        _audio.VolumeChanged += OnVolumeChanged;
        _brightness.Changed += OnBrightnessChanged;
        _power.PluggedChanged += plugged => ShowPowerToast(plugged ? PowerToast.Charging : PowerToast.Unplugged);
        _power.LowBattery += _ => ShowPowerToast(PowerToast.Low);

        NotchHost.PreviewMouseLeftButtonDown += OnNotchMouseDown;
        NotchHost.MouseLeftButtonUp += OnNotchMouseUp;
        UpdatePinVisual(animate: false);
        InitSettingsUI();
        _claude = new ClaudeListener(Dispatcher);
        _claude.Received += OnClaudeEvent;
        _chatWatcher = new ClaudeChatWatcher(Dispatcher) { Enabled = _settings.ClaudeChatAlerts };
        _chatWatcher.Finished += OnClaudeChatFinished;
        InitClaudeSetting();
        _bluetooth = new BluetoothService(Dispatcher);
        _bluetooth.Changed += RenderDevices;
        SwBluetooth.Toggled += async on =>
        {
            if (!await _bluetooth.SetRadioAsync(on)) SwBluetooth.IsOn = !on; // Windows refused: put the switch back
        };
        NotchHost.DragEnter += OnDragEnter;
        NotchHost.DragOver += OnDragEnter;
        NotchHost.DragLeave += OnDragLeave;
        NotchHost.Drop += OnDrop;
        NotchHost.Opacity = 0;

        _tick = new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Input, (_, _) => OnTick(), Dispatcher);

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        SystemEvents.DisplaySettingsChanged += (_, _) => Dispatcher.InvokeAsync(ApplyPlacement);
        UpdateMediaUI();
    }

    // ------------------------------------------------------------------ window setup & placement

    void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        long ex = Native.GetWindowLong(_hwnd, Native.GWL_EXSTYLE);
        ex |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
        ex &= ~Native.WS_EX_APPWINDOW;
        Native.SetWindowLong(_hwnd, Native.GWL_EXSTYLE, ex);
        ApplyPlacement();
    }

    bool BottomAnchored => _placement != IslandPlacement.Top;
    bool LeftAnchored => _placement == IslandPlacement.TaskbarLeft;

    /// <summary>Moves the island between the top of the screen and the taskbar (left or centre).</summary>
    public void ApplyPlacement()
    {
        _placement = _settings.Placement;
        double sw = SystemParameters.PrimaryScreenWidth, sh = SystemParameters.PrimaryScreenHeight;
        var work = SystemParameters.WorkArea;

        if (_placement == IslandPlacement.Top)
        {
            Left = Math.Round((sw - WinW) / 2);
            Top = 0;
        }
        else
        {
            // The pill sits centred inside the taskbar; anything taller lifts to just above it,
            // so the taskbar never covers the card (it draws above other always-on-top windows).
            double taskbar = sh - work.Bottom;
            bool hasTaskbar = taskbar >= 34;
            _bottomRest = WinH - (hasTaskbar ? (taskbar - 32) / 2 : 12);
            _bottomLifted = hasTaskbar ? WinH - taskbar - 8 : _bottomRest;
            _anchor.Snap(_mode is Mode.Idle or Mode.Compact or Mode.Hidden or Mode.Hud or Mode.Toast or Mode.ClaudeWorking ? _bottomRest : _bottomLifted);
            Top = sh - WinH;
            Left = _placement == IslandPlacement.TaskbarLeft ? work.Left : Math.Round((sw - WinW) / 2);
        }

        var origin = new Point(LeftAnchored ? 0 : 0.5, BottomAnchored ? 1 : 0);
        foreach (var l in _layers)
        {
            l.El.RenderTransformOrigin = origin;
            PlaceLayer(l.El, l.El.Width, l.El.Height);
        }
        UpdateGeometry();
        KeepOnTop();
    }

    Rect IslandRect(double w, double h)
    {
        w = Math.Max(0, w);
        h = Math.Max(0, h);
        double x = LeftAnchored ? PadLeft : Cx - w / 2;
        double y = BottomAnchored ? _anchor.Value - h : TopGap;
        return new Rect(x, y, w, h);
    }

    void PlaceLayer(FrameworkElement el, double w, double h)
    {
        var r = IslandRect(w, h);
        Canvas.SetLeft(el, r.X);
        Canvas.SetTop(el, r.Y);
    }

    void KeepOnTop()
    {
        if (_hwnd == IntPtr.Zero) return;
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
    }

    void OnLoaded(object sender, RoutedEventArgs e)
    {
        _audio.Start();
        _power.Start();
        _brightness.Start();
        _media.Start();
        _claude.Start();
        _chatWatcher.Start();
        _ = UpdateOutputButtonAsync();
        UpdateBattery();
        _tick.Start();

        // Intro: the pill pops into view once, then (with auto-hide) tucks itself away.
        var intro = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        intro.Tick += (_, _) =>
        {
            intro.Stop();
            _started = true;
            _startedAt = DateTime.UtcNow;
            _lastInside = DateTime.UtcNow.AddSeconds(1.2); // keeps it revealed briefly at launch
            Reevaluate();
        };
        intro.Start();
    }

    public void ShutdownServices()
    {
        _tick.Stop();
        _audio.Dispose();
        _brightness.Dispose();
        _claude.Dispose();
        _chatWatcher.Dispose();
    }

    void Pin_Click(object sender, RoutedEventArgs e) => TogglePin();

    public void TogglePin()
    {
        _settings.Pinned = !_settings.Pinned;
        _settings.Save();
        UpdatePinVisual(animate: true);
        Reevaluate();
    }

    // ------------------------------------------------------------------ settings tab

    double ExpandedHeight => 190; // every tab is the same size; Settings scrolls

    void SettingsScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        SmoothScroll.Wheel(SettingsScroll, e.Delta);
        e.Handled = true;
    }

    void DevicesScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        SmoothScroll.Wheel(DevicesScroll, e.Delta);
        e.Handled = true;
    }

    void InitSettingsUI()
    {
        void Bind(Controls.ToggleSwitch sw, Action<bool> apply) => sw.Toggled += on =>
        {
            apply(on);
            _settings.Save();
            OnSettingsChanged();
        };

        Bind(SwLyrics, v => _settings.LiveLyrics = v);
        Bind(SwPeek, v => _settings.ShowSongPeek = v);
        Bind(SwIdleClock, v => _settings.ShowIdleClock = v);
        Bind(SwClaudeChat, v =>
        {
            _settings.ClaudeChatAlerts = v;
            _chatWatcher.Enabled = v;
        });
        Bind(SwFullscreen, v => _settings.HideInFullscreen = v);
        SyncSettingsUI(animate: false);
    }

    /// <summary>Makes every control match the current settings.</summary>
    void SyncSettingsUI(bool animate)
    {
        SwLyrics.IsOn = _settings.LiveLyrics;
        SwPeek.IsOn = _settings.ShowSongPeek;
        SwIdleClock.IsOn = _settings.ShowIdleClock;
        SwClaudeChat.IsOn = _settings.ClaudeChatAlerts;
        SwFullscreen.IsOn = _settings.HideInFullscreen;

        double x = 108 * (int)_settings.Placement;
        if (animate) SpringAnimator.To(SegHighlight.RenderTransform, TranslateTransform.XProperty, x, 0.4, 0.7);
        else SpringAnimator.Jump(SegHighlight.RenderTransform, TranslateTransform.XProperty, x);
    }

    void Seg_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } || !Enum.TryParse<IslandPlacement>(tag, out var placement)) return;
        if (placement == _settings.Placement || _flying) return;
        SpringAnimator.To(SegHighlight.RenderTransform, TranslateTransform.XProperty, 108 * (int)placement, 0.4, 0.7);
        FlyTo(placement);
    }

    // ------------------------------------------------------------------ lyrics backdrop

    // Two colours from the album cover, top-left to bottom-right. Not frozen, so the stops can glide
    // to the next song's colours instead of snapping.
    readonly GradientStop _backdropA = new(ColorUtil.Neutral.A, 0), _backdropB = new(ColorUtil.Neutral.B, 1);
    (Color A, Color B) _backdropShown = ColorUtil.Neutral;
    bool _backdropReady;

    void UpdateLyricsBackdrop()
    {
        if (!_backdropReady)
        {
            LyricsBackdropColors.Background = new LinearGradientBrush(new GradientStopCollection { _backdropA, _backdropB }, new Point(0, 0), new Point(1, 1));
            _backdropReady = true;
        }
        var target = _media.Backdrop;
        if (target == _backdropShown) return;
        _backdropShown = target;
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        _backdropA.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(target.A, TimeSpan.FromSeconds(0.9)) { EasingFunction = ease });
        _backdropB.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(target.B, TimeSpan.FromSeconds(0.9)) { EasingFunction = ease });
    }

    /// <summary>The cover-coloured background shows only on the Lyrics tab.</summary>
    void ShowLyricsBackdrop(bool show, bool animate)
    {
        double target = show ? 1 : 0;
        if (animate) SpringAnimator.To(LyricsBackdrop, OpacityProperty, target, 0.45, 1);
        else SpringAnimator.Jump(LyricsBackdrop, OpacityProperty, target);
    }

    // ------------------------------------------------------------------ idle clock

    bool _previewIdle;
    int _shownSecond = -1;

    /// <summary>Called 25×/s by the tick; only touches the text when the second actually changes.</summary>
    void UpdateIdleClock()
    {
        if (!_settings.ShowIdleClock || LayerIdle.Visibility != Visibility.Visible && _mode != Mode.Idle) return;
        var now = DateTime.Now;
        int second = now.Hour * 3600 + now.Minute * 60 + now.Second;
        if (second == _shownSecond) return;
        _shownSecond = second;
        IdleClock.Text = now.ToString("T"); // e.g. 8:12:45 PM, following your Windows time format
    }

    // ------------------------------------------------------------------ Claude Code

    readonly ClaudeListener _claude;
    readonly ClaudeChatWatcher _chatWatcher;
    DateTime _lastHookStopAt;
    readonly Dictionary<string, ClaudeSession> _claudeSessions = new();

    /// <summary>A Claude chat (app or claude.ai) finished. Skipped if a Claude Code hook just reported the same thing.</summary>
    void OnClaudeChatFinished(string where)
    {
        if (DateTime.UtcNow - _lastHookStopAt < TimeSpan.FromSeconds(5)) return;
        ShowClaudeAlert(done: true, "Claude finished", where);
    }
    string _claudeProject = "";
    DateTime _claudeAlertUntil;

    /// <summary>A Claude Code session the island thinks is working, plus what it needs to notice it stopped.</summary>
    sealed class ClaudeSession
    {
        public ClaudeSession(DateTime started, string project, string transcript)
        {
            Started = LastActivity = started;
            Project = project;
            Transcript = transcript;
            try { Offset = transcript.Length > 0 && File.Exists(transcript) ? new FileInfo(transcript).Length : 0; } catch { }
        }
        public readonly DateTime Started;
        public DateTime LastActivity;
        public readonly string Project;
        public readonly string Transcript;
        public long Offset; // how far into the transcript we've already looked
    }

    // Claude Code runs no Stop hook when a response is interrupted, and a resumed conversation continues
    // under a new session id - so "started" isn't always followed by "finished". These keep the pill honest.
    static readonly TimeSpan ClaudeQuietTimeout = TimeSpan.FromMinutes(15);
    static readonly TimeSpan ClaudeSupersededAfter = TimeSpan.FromSeconds(60);

    void OnClaudeEvent(ClaudeEvent ev)
    {
        var now = DateTime.UtcNow;
        string key = ev.Session.Length > 0 ? ev.Session : "default";
        if (ev.Project.Length > 0) _claudeProject = ev.Project;

        switch (ev.Kind)
        {
            case "start":
                _claudeSessions[key] = new ClaudeSession(now, ev.Project, ev.Transcript);
                RetireQuietSessions(except: key, ev.Project);
                SetClaudeSpinning(true);
                break;

            case "stop":
                _lastHookStopAt = now;
                TimeSpan? took = _claudeSessions.Remove(key, out var finished) ? now - finished.Started : null;
                RetireQuietSessions(except: key, ev.Project);
                if (_claudeSessions.Count == 0) SetClaudeSpinning(false);
                string sub = ev.Project.Length > 0 ? ev.Project : "Response ready";
                if (took is { } t && t.TotalSeconds >= 1) sub += " · took " + FormatDuration(t);
                ShowClaudeAlert(done: true, "Claude finished", sub);
                break;

            case "notify":
                if (_claudeSessions.TryGetValue(key, out var asking)) asking.LastActivity = now;
                // The idle "waiting for your input" reminder repeats what the finished alert already said.
                if (ev.Message.Contains("waiting for your input", StringComparison.OrdinalIgnoreCase)) return;
                ShowClaudeAlert(done: false, "Claude needs you",
                    ev.Message.Length > 0 ? ev.Message : (ev.Project.Length > 0 ? ev.Project : "Waiting on you"));
                break;
        }
        UpdateClaudeWorking();
        Reevaluate();
    }

    static string FormatDuration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m" :
        t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}m {t.Seconds}s" : $"{t.Seconds}s";

    /// <summary>
    /// Runs every couple of seconds while something is "working": ends sessions that were interrupted
    /// (Claude Code writes an interrupt record to the transcript) or have been silent for a long time.
    /// </summary>
    void CheckClaudeSessions()
    {
        var now = DateTime.UtcNow;
        foreach (var (key, s) in _claudeSessions.ToList())
        {
            bool interrupted = false;
            if (s.Transcript.Length > 0)
            {
                try
                {
                    var fi = new FileInfo(s.Transcript);
                    if (fi.Exists)
                    {
                        if (fi.LastWriteTimeUtc > s.LastActivity) s.LastActivity = fi.LastWriteTimeUtc;
                        if (fi.Length > s.Offset) interrupted = ScanForInterrupt(s, fi.Length);
                    }
                }
                catch { }
            }
            if (interrupted || now - s.LastActivity > ClaudeQuietTimeout) _claudeSessions.Remove(key);
        }
        if (_claudeSessions.Count == 0)
        {
            SetClaudeSpinning(false);
            Reevaluate();
        }
    }

    /// <summary>When one session in a project starts or finishes, drop other sessions there that have gone quiet.</summary>
    void RetireQuietSessions(string except, string project)
    {
        if (project.Length == 0) return;
        var now = DateTime.UtcNow;
        foreach (var (key, s) in _claudeSessions.ToList())
        {
            if (key == except || s.Project != project) continue;
            var last = s.LastActivity;
            try
            {
                if (s.Transcript.Length > 0 && File.Exists(s.Transcript))
                {
                    var written = File.GetLastWriteTimeUtc(s.Transcript);
                    if (written > last) last = written;
                }
            }
            catch { }
            if (now - last > ClaudeSupersededAfter) _claudeSessions.Remove(key);
        }
    }

    /// <summary>Reads what the transcript gained since last time and looks for a genuine interrupt record.</summary>
    static bool ScanForInterrupt(ClaudeSession s, long length)
    {
        const long maxChunk = 8 * 1024 * 1024;
        long start = Math.Max(s.Offset, length - maxChunk);
        using var fs = new FileStream(s.Transcript, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        fs.Seek(start, SeekOrigin.Begin);
        var buffer = new byte[length - start];
        int read = 0;
        while (read < buffer.Length)
        {
            int n = fs.Read(buffer, read, buffer.Length - read);
            if (n <= 0) break;
            read += n;
        }

        // Only look at complete lines; a half-written line is picked up next time.
        if (read == 0) return false;
        int lastNewline = Array.LastIndexOf(buffer, (byte)'\n', read - 1);
        if (lastNewline < 0) return false;
        s.Offset = start + lastNewline + 1;

        string text = System.Text.Encoding.UTF8.GetString(buffer, 0, lastNewline);
        foreach (var line in text.Split('\n'))
        {
            // The real record is a user turn whose text is exactly "[Request interrupted by user...]".
            // Matching on that shape (not just the words) avoids lines that merely mention it.
            if (line.StartsWith('{') && line.Contains("\"type\":\"user\"") &&
                line.Contains("\"text\":\"[Request interrupted by user"))
                return true;
        }
        return false;
    }

    void UpdateClaudeWorking()
    {
        if (_claudeSessions.Count == 0) return;

        string project = _claudeSessions.Count == 1 ? _claudeSessions.Values.First().Project : "";
        if (project.Length == 0) project = _claudeProject;
        ClaudeWorkingText.Text = _claudeSessions.Count > 1 ? $"{_claudeSessions.Count} sessions working"
                               : project.Length > 0 ? project : "Claude is working";
        var elapsed = DateTime.UtcNow - _claudeSessions.Values.Min(s => s.Started);
        ClaudeTimer.Text = elapsed.TotalHours >= 1 ? elapsed.ToString(@"h\:mm\:ss") : $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";
    }

    // The orbiting-dots loader runs only while a session is working and the pill is on screen.
    void SetClaudeSpinning(bool on) => ClaudeDots.IsActive = on;

    void ShowClaudeAlert(bool done, string title, string subtitle)
    {
        if (!_started) return;
        ClaudeAlertTitle.Text = title;
        ClaudeAlertSub.Text = subtitle;
        ClaudeBadgeBg.Fill = done ? Green : new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A));
        ClaudeBadgeGlyph.Text = done ? "" : "!";
        ClaudeBadgeGlyph.FontFamily = done ? (FontFamily)FindResource("IconFont") : new FontFamily("Segoe UI");
        ClaudeBadgeGlyph.FontSize = done ? 8 : 11;
        _claudeAlertUntil = DateTime.UtcNow.AddSeconds(done ? 4.5 : 7);

        // The spark pops in, the badge lands a beat later, and a ring ripples out once.
        var spark = new ScaleTransform(0.3, 0.3);
        ClaudeAlertSpark.RenderTransform = spark;
        SpringAnimator.To(spark, ScaleTransform.ScaleXProperty, 1, 0.5, 0.5);
        SpringAnimator.To(spark, ScaleTransform.ScaleYProperty, 1, 0.5, 0.5);

        var badge = new ScaleTransform(0, 0);
        ClaudeBadge.RenderTransform = badge;
        var ripple = new ScaleTransform(1, 1);
        ClaudeRipple.RenderTransform = ripple;
        var beat = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        beat.Tick += (_, _) =>
        {
            beat.Stop();
            SpringAnimator.To(badge, ScaleTransform.ScaleXProperty, 1, 0.4, 0.45);
            SpringAnimator.To(badge, ScaleTransform.ScaleYProperty, 1, 0.4, 0.45);
            SpringAnimator.Jump(ClaudeRipple, OpacityProperty, 0.9);
            SpringAnimator.To(ripple, ScaleTransform.ScaleXProperty, 1.9, 0.9, 1);
            SpringAnimator.To(ripple, ScaleTransform.ScaleYProperty, 1.9, 0.9, 1);
            SpringAnimator.To(ClaudeRipple, OpacityProperty, 0, 0.7, 1);
        };
        beat.Start();
        Reevaluate();
    }

    void InitClaudeSetting()
    {
        bool installed = ClaudeHooks.IsInstalled();
        SwClaude.IsOn = installed;
        SwClaude.Toggled += on =>
        {
            try
            {
                if (on) ClaudeHooks.Install(Environment.ProcessPath ?? "Notch.exe");
                else ClaudeHooks.Uninstall();
                ClaudeSettingText.Text = on ? "Claude Code: on (new sessions pick it up)" : "Claude Code: tell me when a response is finished";
            }
            catch (Exception ex)
            {
                SwClaude.IsOn = !on;
                ClaudeSettingText.Text = "Couldn't update Claude settings: " + ex.Message;
            }
        };
    }

    // ------------------------------------------------------------------ position change: the pill flies

    readonly Spring _flyX = new(0, 0.3), _flyY = new(0, 0.3);
    readonly ScaleTransform _flyStretch = new(1, 1);
    bool _flying, _airborne, _reopenAfterFlight;
    double _flightLeft, _flightTop;

    /// <summary>
    /// Moving between the top of the screen and the taskbar: the card folds into the pill, the pill
    /// flies to its new home (stretching along its path, then landing with a small bounce), and the
    /// settings card unfolds again where it landed.
    /// </summary>
    void FlyTo(IslandPlacement placement)
    {
        _flying = true;
        _reopenAfterFlight = _expanded;
        _expanded = false;           // 1) fold the card into the pill
        Reevaluate();

        var lift = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(230) };
        lift.Tick += (_, _) =>
        {
            lift.Stop();
            // 2) re-anchor at the destination, then offset the window so the pill hasn't visibly moved yet...
            var from = IslandScreenCenter();
            _settings.Placement = placement;
            _settings.Save();
            ApplyPlacement();
            _flightLeft = Left;
            _flightTop = Top;
            var to = IslandScreenCenter();
            _flyX.Snap(from.X - to.X);
            _flyY.Snap(from.Y - to.Y);
            Left = _flightLeft + _flyX.Value;
            Top = _flightTop + _flyY.Value;

            // ...and spring that offset away: the flight itself.
            _flyX.Configure(0.75, 0.78).SetTarget(0);
            _flyY.Configure(0.75, 0.78).SetTarget(0);
            _flyStretch.CenterX = IslandRect(_w.Value, _h.Value).X + _w.Value / 2;
            _flyStretch.CenterY = IslandRect(_w.Value, _h.Value).Y + _h.Value / 2;
            NotchHost.RenderTransform = _flyStretch;
            _airborne = true;
            StartFrames();
        };
        lift.Start();
    }

    Point IslandScreenCenter()
    {
        var r = IslandRect(_w.Value, _h.Value);
        return new Point(Left + r.X + r.Width / 2, Top + r.Y + r.Height / 2);
    }

    /// <returns>True while still flying.</returns>
    bool StepFlight(double dt)
    {
        bool moving = _flyX.Step(dt) | _flyY.Step(dt);
        // Call it landed once it's within a few pixels and nearly still; a spring's settling tail
        // is invisible but long, and would delay the card unfolding at the new spot.
        double dist = Math.Abs(_flyX.Value) + Math.Abs(_flyY.Value);
        double speed = Math.Abs(_flyX.Velocity) + Math.Abs(_flyY.Velocity);
        if (dist < 3 && speed < 120)
        {
            _flyX.Snap(0);
            _flyY.Snap(0);
            moving = false;
        }
        Left = _flightLeft + _flyX.Value;
        Top = _flightTop + _flyY.Value;

        // Squash & stretch: longer along the direction of travel, thinner across it.
        double vx = Math.Abs(_flyX.Velocity), vy = Math.Abs(_flyY.Velocity);
        const double k = 0.00009;
        _flyStretch.ScaleX = Math.Clamp(1 + k * vx - 0.5 * k * vy, 0.75, 1.35);
        _flyStretch.ScaleY = Math.Clamp(1 + k * vy - 0.5 * k * vx, 0.75, 1.35);

        if (!moving)
        {
            _airborne = false;
            _flying = false;
            _flyStretch.ScaleX = _flyStretch.ScaleY = 1;
            Left = _flightLeft;
            Top = _flightTop;
            KeepOnTop();
            // 3) landed: unfold the settings card again so you can see where it went.
            _lastInside = DateTime.UtcNow;
            if (_reopenAfterFlight)
            {
                Expand(fromTray: true);
                SwitchTab(Tab.Settings, animate: false);
            }
            Reevaluate();
        }
        return moving;
    }

    void TabSettings_Click(object sender, RoutedEventArgs e) => SwitchTab(Tab.Settings);
    void TabDevices_Click(object sender, RoutedEventArgs e) => SwitchTab(Tab.Devices);

    // ------------------------------------------------------------------ Bluetooth devices tab

    readonly BluetoothService _bluetooth;
    readonly Dictionary<string, DateTime> _btFailedAt = new();

    void BluetoothSettings_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); } catch { }
    }

    static string GlyphFor(BtKind kind) => kind switch
    {
        BtKind.Headphones => "",
        BtKind.Speaker => "",
        BtKind.Mouse => "",
        BtKind.Keyboard => "",
        BtKind.Gamepad => "",
        BtKind.Phone => "",
        BtKind.Computer => "",
        _ => "",
    };

    void RenderDevices()
    {
        bool? radio = _bluetooth.RadioOn;
        SwBluetooth.Visibility = radio == null ? Visibility.Collapsed : Visibility.Visible;
        if (radio != null && SwBluetooth.IsOn != radio.Value) SwBluetooth.IsOn = radio.Value; // springs the knob over
        if (radio == false)
        {
            DevicesList.Children.Clear();
            DevicesStatus.Text = "Bluetooth is off – turn it on to use your devices";
            DevicesStatus.Visibility = Visibility.Visible;
            return;
        }

        var devices = _bluetooth.Devices;
        DevicesStatus.Text = _bluetooth.Loaded ? "No paired Bluetooth devices" : "Looking for devices…";
        DevicesStatus.Visibility = devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DevicesList.Children.Clear();
        foreach (var d in devices) DevicesList.Children.Add(DeviceRow(d));
    }

    FrameworkElement DeviceRow(BtDevice d)
    {
        var iconFont = (FontFamily)FindResource("IconFont");
        var dim = (Brush)FindResource("Dim");

        var grid = new Grid { Height = 36 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(new TextBlock
        {
            Text = GlyphFor(d.Kind), FontFamily = iconFont, FontSize = 15,
            Foreground = d.Connected ? Brushes.White : dim, VerticalAlignment = VerticalAlignment.Center,
        });

        bool failed = _btFailedAt.TryGetValue(d.Address, out var at) && DateTime.UtcNow - at < TimeSpan.FromSeconds(5);
        string status = d.Busy ? (d.Connected ? "Disconnecting…" : "Connecting…")
                      : failed ? "Couldn't reach it – is it on and nearby?"
                      : d.Connected ? "Connected" : "Not connected";
        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 0) };
        statusRow.Children.Add(new System.Windows.Shapes.Ellipse
        {
            Width = 6, Height = 6, Margin = new Thickness(0, 1, 5, 0), VerticalAlignment = VerticalAlignment.Center,
            Fill = d.Connected ? Green : failed ? Red : new SolidColorBrush(Color.FromArgb(0x55, 255, 255, 255)),
        });
        statusRow.Children.Add(new TextBlock { Text = status, FontSize = 11, Foreground = dim });

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = d.Name, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(statusRow);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        FrameworkElement action;
        if (d.CanConnect)
        {
            var button = new Button
            {
                Style = (Style)FindResource("PillButton"),
                Content = d.Connected ? "Disconnect" : "Connect",
                IsEnabled = !d.Busy,
                VerticalAlignment = VerticalAlignment.Center,
            };
            button.Click += async (_, _) =>
            {
                _btFailedAt.Remove(d.Address);
                bool ok = await _bluetooth.SetConnectedAsync(d, !d.Connected);
                if (!ok) _btFailedAt[d.Address] = DateTime.UtcNow;
                RenderDevices();
                _ = UpdateOutputButtonAsync();
            };
            action = button;
        }
        else
        {
            // Windows only lets apps connect audio devices; mice, keyboards and phones connect themselves.
            action = new TextBlock
            {
                Text = "Connects on its own", FontSize = 10.5, Foreground = (Brush)FindResource("Faint"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0),
            };
        }
        Grid.SetColumn(action, 2);
        grid.Children.Add(action);

        return new Border
        {
            Child = grid, CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 0, 8, 0),
            Margin = new Thickness(0, 0, 0, 5), Background = new SolidColorBrush(Color.FromArgb(0x12, 255, 255, 255)),
        };
    }

    // ------------------------------------------------------------------ audio output button + picker

    string? _outputPendingId;
    string _outputMessage = "";

    static string GlyphFor(AudioOutput o) => o.Kind switch
    {
        OutputKind.Bluetooth => "",
        OutputKind.Headphones => "",
        OutputKind.Display => "",
        OutputKind.Speakers => "",
        _ => "",
    };

    static readonly Brush BluetoothBlue = Freeze(new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)));

    /// <summary>Shows which output is playing (blue when it's Bluetooth, like AirPlay's active state).</summary>
    async Task UpdateOutputButtonAsync()
    {
        AudioOutput? current = null;
        try { current = await Task.Run(AudioOutputs.Current); } catch { }
        if (current == null) return;
        OutputGlyph.Text = GlyphFor(current);
        OutputGlyph.Foreground = current.Kind == OutputKind.Bluetooth ? BluetoothBlue : Brushes.White;
        OutputBtn.ToolTip = $"Playing through {current.Name}";
    }

    void OutputBtn_Click(object sender, RoutedEventArgs e)
    {
        if (OutputPicker.Visibility == Visibility.Visible) CloseOutputPicker(animate: true);
        else OpenOutputPicker();
    }

    async void OpenOutputPicker()
    {
        _outputMessage = "";
        OutputPicker.Visibility = Visibility.Visible;
        var scale = (ScaleTransform)OutputCard.RenderTransform;
        SpringAnimator.Jump(scale, ScaleTransform.ScaleXProperty, 0.6);
        SpringAnimator.Jump(scale, ScaleTransform.ScaleYProperty, 0.6);
        SpringAnimator.Jump(OutputPicker, OpacityProperty, 0);
        SpringAnimator.To(scale, ScaleTransform.ScaleXProperty, 1, 0.38, 0.72);
        SpringAnimator.To(scale, ScaleTransform.ScaleYProperty, 1, 0.38, 0.72);
        SpringAnimator.To(OutputPicker, OpacityProperty, 1, 0.2, 1);
        await RenderOutputsAsync();
    }

    void CloseOutputPicker(bool animate)
    {
        if (OutputPicker.Visibility != Visibility.Visible) return;
        if (!animate)
        {
            OutputPicker.Visibility = Visibility.Collapsed;
            return;
        }
        var scale = (ScaleTransform)OutputCard.RenderTransform;
        SpringAnimator.To(scale, ScaleTransform.ScaleXProperty, 0.7, 0.22, 1);
        SpringAnimator.To(scale, ScaleTransform.ScaleYProperty, 0.7, 0.22, 1);
        SpringAnimator.To(OutputPicker, OpacityProperty, 0, 0.16, 1, () => OutputPicker.Visibility = Visibility.Collapsed);
    }

    void OutputPickerBackdrop_Click(object sender, MouseButtonEventArgs e) => CloseOutputPicker(animate: true);
    void OutputCard_Click(object sender, MouseButtonEventArgs e) => e.Handled = true; // clicks inside the card don't close it

    async Task RenderOutputsAsync()
    {
        List<AudioOutput> outputs;
        try { outputs = await Task.Run(AudioOutputs.List); } catch { outputs = new(); }
        OutputList.Children.Clear();
        if (_outputMessage.Length > 0)
            OutputList.Children.Add(new TextBlock { Text = _outputMessage, FontSize = 11, Foreground = Red, Margin = new Thickness(8, 0, 8, 4), TextWrapping = TextWrapping.Wrap });
        foreach (var o in outputs) OutputList.Children.Add(OutputRow(o));
        if (outputs.Count == 0)
            OutputList.Children.Add(new TextBlock { Text = "No outputs found", FontSize = 12, Foreground = (Brush)FindResource("Dim"), Margin = new Thickness(8, 4, 8, 6) });
    }

    FrameworkElement OutputRow(AudioOutput o)
    {
        var iconFont = (FontFamily)FindResource("IconFont");
        var dim = (Brush)FindResource("Dim");
        bool pending = _outputPendingId == o.Id;

        var grid = new Grid { Margin = new Thickness(0, 1, 0, 1) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(new TextBlock
        {
            Text = GlyphFor(o), FontFamily = iconFont, FontSize = 15, VerticalAlignment = VerticalAlignment.Center,
            Foreground = o.IsDefault ? (o.Kind == OutputKind.Bluetooth ? BluetoothBlue : Brushes.White) : o.IsActive ? Brushes.White : dim,
        });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = o.Name, FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = o.Detail, FontSize = 10.5, Foreground = dim, TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var right = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 4, 0) };
        if (pending)
        {
            right.Text = o.IsActive ? "Switching…" : "Connecting…";
            right.FontSize = 10.5;
            right.Foreground = dim;
        }
        else if (o.IsDefault)
        {
            right.Text = "";
            right.FontFamily = iconFont;
            right.FontSize = 12;
            right.Foreground = o.Kind == OutputKind.Bluetooth ? BluetoothBlue : Brushes.White;
        }
        Grid.SetColumn(right, 2);
        grid.Children.Add(right);

        var row = new Border
        {
            Child = grid, CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 4, 8, 4),
            Background = Brushes.Transparent, Cursor = Cursors.Hand,
        };
        row.MouseEnter += (_, _) => row.Background = new SolidColorBrush(Color.FromArgb(0x18, 255, 255, 255));
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        row.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            SelectOutput(o);
        };
        return row;
    }

    /// <summary>Switches the default output; connects a Bluetooth device first if it isn't connected.</summary>
    async void SelectOutput(AudioOutput o)
    {
        if (_outputPendingId != null) return;
        if (o.IsDefault)
        {
            CloseOutputPicker(animate: true);
            return;
        }
        _outputPendingId = o.Id;
        _outputMessage = "";
        await RenderOutputsAsync();

        // Bluetooth headphones while Bluetooth is off: switch it on first and give it a moment.
        if (!o.IsActive && o.Container.Length > 0)
        {
            await _bluetooth.EnsureRadioAsync();
            if (_bluetooth.RadioOn == false && await _bluetooth.SetRadioAsync(true)) await Task.Delay(3000);
        }

        bool ok = await Task.Run(() =>
        {
            string? id = o.Id;
            if (!o.IsActive && o.Container.Length > 0)
            {
                if (!AudioOutputs.SetBluetoothAudioConnected(o.Container, true)) return false;
                id = AudioOutputs.WaitForActiveBluetoothOutput(o.Container, TimeSpan.FromSeconds(12));
                if (id == null) return false;
            }
            return AudioOutputs.SetDefault(id);
        });

        _outputPendingId = null;
        _audio.RefreshDevice();
        await UpdateOutputButtonAsync();
        if (ok)
        {
            CloseOutputPicker(animate: true);
            _ = _bluetooth.RefreshAsync();
        }
        else
        {
            _outputMessage = o.IsActive ? $"Couldn't switch to {o.Name}." : $"Couldn't connect {o.Name} – is it on and nearby?";
            await RenderOutputsAsync();
        }
    }

    /// <summary>Opens the island straight to the Settings tab (from the tray menu).</summary>
    public void OpenSettings()
    {
        Expand(fromTray: true);
        SwitchTab(Tab.Settings);
    }

    void Quit_Click(object sender, RoutedEventArgs e) => Application.Current.Shutdown();

    void UpdatePinVisual(bool animate)
    {
        bool pinned = _settings.Pinned;
        PinGlyph.Text = pinned ? "" : "";
        PinBg.Background = pinned ? new SolidColorBrush(Color.FromArgb(0x33, 255, 255, 255)) : Brushes.Transparent;
        PinBtn.ToolTip = pinned ? "Unpin island (auto-hide again)" : "Pin island (always visible)";
        if (!animate) return;

        // The pin "stabs" in: tilts and pops, then springs upright.
        var rt = new RotateTransform(pinned ? -40 : 30);
        PinGlyph.RenderTransform = rt;
        SpringAnimator.To(rt, RotateTransform.AngleProperty, 0, 0.45, 0.45);
    }

    /// <summary>Applies settings after they change (from the Settings tab or the tray menu).</summary>
    public void OnSettingsChanged()
    {
        UpdatePinVisual(animate: false);
        SyncSettingsUI(animate: true);
        if (_settings.Placement != _placement && !_flying) ApplyPlacement();
        if (_settings.LiveLyrics)
        {
            FetchLyrics();
            _lyricIndex = -2;
        }
        else ShowCompactLyric(null);
        Reevaluate();
    }

    // ------------------------------------------------------------------ state machine

    Mode Evaluate()
    {
        var now = DateTime.UtcNow;
        if (!_started) return Mode.Hidden;
        if (_dragOver || _expanded) return Mode.Expanded;
        if (_fullscreen && _settings.HideInFullscreen) return Mode.Hidden;
        if (now < _hudUntil) return Mode.Hud;
        if (now < _toastUntil) return Mode.Toast;
        if (now < _claudeAlertUntil) return Mode.ClaudeAlert; // pops in even while the island is hidden
        if (now < _peekUntil && _media.HasSession) return Mode.Peek;

        bool playing = _media.HasSession && (_media.IsPlaying || now < _pauseGraceUntil);
        bool revealed = _forceVisible || _hover || (now - _lastInside).TotalMilliseconds < 450;
        if (!_settings.Pinned && !revealed && !_flying) return Mode.Hidden;
        if (_claudeSessions.Count > 0) return Mode.ClaudeWorking;
        if (_previewIdle) return Mode.Idle;
        return playing ? Mode.Compact : Mode.Idle;
    }

    void Reevaluate()
    {
        var mode = Evaluate();
        if (mode != _mode)
        {
            var old = _mode;
            _mode = mode;
            OnModeChanged(old, mode);
        }
        ApplyTargets();
    }

    void OnModeChanged(Mode from, Mode to)
    {
        if (to == Mode.Expanded)
        {
            UpdateExpandedLive();
            UpdateBattery();
            if (_tab == Tab.Lyrics) Dispatcher.InvokeAsync(() => HighlightLyric(_lyricIndex, false), DispatcherPriority.Loaded);
        }
        // A fluid layer starts at the pill's current size, so its content rides the morph.
        foreach (var l in _layers)
        {
            if (l.Fluid && l.Mode == to)
            {
                l.El.Width = Math.Max(1, _w.Value);
                l.El.Height = Math.Max(1, _h.Value);
                PlaceLayer(l.El, l.El.Width, l.El.Height);
            }
        }
    }

    void ApplyTargets()
    {
        var spec = SpecFor(_mode);
        double w = spec.W, h = spec.H;
        bool hoverable = _mode is Mode.Idle or Mode.Compact;
        bool hoverShape = hoverable && _hover;
        if (hoverShape)
        {
            // Hover "breath": the pill swells slightly, with a bouncy spring.
            w += _pressed ? 4 : 14;
            h += _pressed ? 0 : 3;
        }

        bool changed = _w.Target != w || _h.Target != h || _r.Target != spec.Radius;
        if (changed)
        {
            bool growing = w * Math.Max(h, 1) > _w.Target * Math.Max(_h.Target, 1) + 0.5;
            double response, damping;
            if (_mode != _lastShapeMode)
                (response, damping) = growing ? (0.46, 0.68) : (0.36, 0.88);  // open = bouncy, close = snappy
            else if (hoverShape != _lastHoverShape)
                (response, damping) = (0.32, 0.52);                           // hover bounce
            else
                (response, damping) = (0.5, 0.8);                             // content resize (lyrics)

            _w.Configure(response, damping).SetTarget(w);
            _h.Configure(response * 1.08, damping).SetTarget(h);
            _r.Configure(response, Math.Min(1, damping + 0.1)).SetTarget(spec.Radius);
            _lastShapeMode = _mode;
            _lastHoverShape = hoverShape;
        }

        if (BottomAnchored)
        {
            // Taller than the pill: lift out of the taskbar; back to the pill: settle back into it.
            double anchor = spec.H > 40 ? _bottomLifted : _bottomRest;
            if (_anchor.Target != anchor)
            {
                bool lifting = anchor < _anchor.Target;
                _anchor.Configure(lifting ? 0.46 : 0.38, lifting ? 0.78 : 0.9).SetTarget(anchor);
                changed = true;
            }
        }

        double alpha = _mode == Mode.Hidden ? 0 : 1;
        if (_alpha.Target != alpha)
        {
            _alpha.Configure(alpha > 0 ? 0.3 : 0.28, 1).SetTarget(alpha);
            changed = true;
        }


        foreach (var l in _layers)
        {
            bool wanted = l.El != LayerIdle || _settings.ShowIdleClock; // the idle clock is optional
            double target = l.Mode == _mode && wanted ? 1 : 0;
            if (l.P.Target != target)
            {
                // Content arrives slightly after the shape (with a little overshoot) and leaves fast,
                // so the island never closes over visible content.
                if (target > 0) l.P.Configure(0.5, 0.74);
                else l.P.Configure(0.2, 1);
                l.P.Target = target;
                changed = true;
            }
        }

        if (changed) StartFrames();
    }

    public void Expand(bool fromTray = false)
    {
        if (!_started) return;
        _openedFromTray = fromTray;
        if (!_expanded && !_dragOver && _tab is Tab.Shelf or Tab.Settings or Tab.Devices) SwitchTab(Tab.Home, animate: false);
        _expanded = true;
        _lastInside = DateTime.UtcNow;
        Reevaluate();
    }

    public void Collapse()
    {
        CloseOutputPicker(animate: false);
        _expanded = false;
        _openedFromTray = false;
        Reevaluate();
    }

    public void ToggleExpanded()
    {
        if (_expanded) Collapse();
        else Expand(fromTray: true);
    }

    /// <summary>Pins one state on screen (Notch.exe --preview ...) for screenshots / demos.</summary>
    public void Preview(string what)
    {
        void Run()
        {
            _pinned = true;
            _forceVisible = true;
            _startedAt = DateTime.MinValue;
            switch (what)
            {
                case "expanded": Expand(); break;
                case "lyrics":
                    Expand();
                    SwitchTab(Tab.Lyrics, animate: false);
                    break;
                case "settings":
                    Expand();
                    SwitchTab(Tab.Settings);
                    break;
                case "devices":
                    Expand();
                    SwitchTab(Tab.Devices);
                    break;
                case "pause-icon":
                    // Shows the pause icon without touching playback.
                    Expand();
                    SpringAnimator.Jump(PlayGlyph, OpacityProperty, 0);
                    SpringAnimator.Jump(PauseGlyph, OpacityProperty, 1);
                    SpringAnimator.Jump(PauseGlyph.RenderTransform, ScaleTransform.ScaleXProperty, 1);
                    SpringAnimator.Jump(PauseGlyph.RenderTransform, ScaleTransform.ScaleYProperty, 1);
                    break;
                case "settings-scrolled":
                    Expand();
                    SwitchTab(Tab.Settings);
                    var wheel = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                    wheel.Tick += (_, _) => { wheel.Stop(); SmoothScroll.Wheel(SettingsScroll, -360); }; // three wheel notches down
                    wheel.Start();
                    break;
                case "outputs":
                    Expand();
                    OpenOutputPicker();
                    break;
                case "fly":
                    // Open Settings, then fly to the taskbar (or back to the top if already there).
                    Expand();
                    SwitchTab(Tab.Settings);
                    var go = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
                    go.Tick += (_, _) =>
                    {
                        go.Stop();
                        FlyTo(_settings.Placement == IslandPlacement.Top ? IslandPlacement.TaskbarLeft : IslandPlacement.Top);
                    };
                    go.Start();
                    break;
                case "shelf":
                    Expand();
                    SwitchTab(Tab.Shelf, animate: false);
                    AddFiles(new[] { Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Environment.ProcessPath ?? "" });
                    break;
                case "hud": OnVolumeChanged(0.62f, false); _hudUntil = DateTime.MaxValue; break;
                case "charging": ShowPowerToast(PowerToast.Charging); _toastUntil = DateTime.MaxValue; break;
                case "peek": _peekUntil = DateTime.MaxValue; Reevaluate(); break;
                case "clock": _previewIdle = true; Reevaluate(); break; // idle pill even if music is playing
                default: Reevaluate(); break; // "compact" / "idle": just keep it revealed
            }
        }
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        t.Tick += (_, _) => { t.Stop(); Run(); };
        t.Start();
    }

    // ------------------------------------------------------------------ 25 Hz housekeeping tick

    void OnTick()
    {
        var now = DateTime.UtcNow;
        bool revealable = _started && !(_fullscreen && _settings.HideInFullscreen && !_expanded);
        bool inside = revealable && CursorInIsland();

        if (inside && !_hover)
        {
            _hover = true;
            _hoverSince = now;
            _openedFromTray = false;
        }
        else if (!inside && _hover)
        {
            _hover = false;
            _pressed = false;
        }
        if (inside) _lastInside = now;

        // Is the pointer resting? (Moving more than a few pixels between ticks resets the clock.)
        if (Native.GetCursorPos(out var cp))
        {
            var cursor = new Point(cp.X, cp.Y);
            if ((cursor - _lastCursor).Length > 4) _cursorMovedAt = now;
            _lastCursor = cursor;
        }

        // Hover-to-open only when it's deliberate: the pointer has been on the island for a moment AND has
        // come to rest, so sweeping across the top of the screen or the taskbar doesn't pop it open.
        // Never while dragging a window across that spot. (A click still opens it immediately.)
        const double openAfterMs = 500, restingForMs = 200;
        if (_hover && !_expanded && !_flying && _mode != Mode.Hidden &&
            (now - _hoverSince).TotalMilliseconds > openAfterMs &&
            (now - _cursorMovedAt).TotalMilliseconds > restingForMs &&
            !Native.IsLeftButtonDown())
            Expand();

        if (_dragOver && now - _dragLeftAt > TimeSpan.FromMilliseconds(250))
        {
            _dragOver = false;
            _dragLeftAt = DateTime.MaxValue;
            SetDropHighlight(false);
        }

        double grace = _openedFromTray ? 4000 : 650; // brief slips off the edge don't close it
        if (_expanded && !_pinned && !_dragOver && !_draggingOut && !inside && (now - _lastInside).TotalMilliseconds > grace)
            Collapse();

        _tickCount++;
        if (_tickCount % 25 == 0)
        {
            _fullscreen = Native.IsFullscreenAppActive(_hwnd);
            UpdateBattery();
        }
        // The taskbar raises itself when clicked, so re-assert z-order more often when docked there.
        if (_tickCount % (BottomAnchored ? 5 : 25) == 0) KeepOnTop();
        if (_tickCount % 75 == 0)
        {
            _audio.RefreshDevice();
            _ = UpdateOutputButtonAsync();
        }
        if (_mode == Mode.Expanded && _tab == Tab.Devices && _tickCount % 125 == 0) _ = _bluetooth.RefreshAsync();
        UpdateIdleClock();
        if (_claudeSessions.Count > 0 && _tickCount % 5 == 0) UpdateClaudeWorking();
        if (_claudeSessions.Count > 0 && _tickCount % 50 == 0) CheckClaudeSessions();

        if (_mode == Mode.Expanded) UpdateExpandedLive();
        UpdateLyrics();
        Reevaluate();

        if (_media.IsPlaying && _mode is Mode.Compact or Mode.Peek or Mode.Expanded) StartFrames();
    }

    /// <summary>
    /// Hit-tests the cursor against the island. While hidden or small, the island's "home spot"
    /// (stretched to the screen edge) counts too, so flicking the mouse there reveals it.
    /// </summary>
    bool CursorInIsland()
    {
        if (!Native.GetCursorPos(out var p)) return false;
        Point pt;
        try { pt = PointFromScreen(new Point(p.X, p.Y)); }
        catch { return false; }

        var rect = IslandRect(_w.Value, _h.Value);
        bool open = _mode == Mode.Expanded;
        double slack = open ? 18 : 4; // a forgiving margin around the open card
        rect.Inflate(slack, slack);

        if (open || _mode is Mode.Peek or Mode.ClaudeAlert)
        {
            // Bridge the gap back to the edge the island grew from. In the taskbar the card lifts above the
            // bar, leaving the pointer where the pill was; without this that counted as "left", the card closed,
            // the pill dropped back under the pointer and it reopened - over and over.
            rect = BottomAnchored
                ? new Rect(rect.X, rect.Y, rect.Width, Math.Max(rect.Height, WinH + 50 - rect.Y))
                : new Rect(rect.X, -50, rect.Width, rect.Bottom + 50);
        }

        if (_mode is Mode.Hidden or Mode.Idle or Mode.Compact or Mode.ClaudeWorking)
        {
            var home = IslandRect(SpecFor(Mode.Idle).W, 32);
            home.Inflate(16, 8);
            if (BottomAnchored) home = new Rect(home.X, home.Y, home.Width, WinH + 50 - home.Y);
            else home = new Rect(home.X, -50, home.Width, home.Bottom + 50);
            rect.Union(home);
        }
        return rect.Contains(pt);
    }

    // ------------------------------------------------------------------ per-frame animation

    void StartFrames()
    {
        if (_framesOn) return;
        _framesOn = true;
        _lastFrame = TimeSpan.Zero;
        CompositionTarget.Rendering += OnFrame;
    }

    void StopFrames()
    {
        if (!_framesOn) return;
        _framesOn = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    void OnFrame(object? sender, EventArgs e)
    {
        var t = ((RenderingEventArgs)e).RenderingTime;
        if (t == _lastFrame) return;
        double dt = _lastFrame == TimeSpan.Zero ? 1 / 60.0 : Math.Min((t - _lastFrame).TotalSeconds, 1 / 30.0);
        _lastFrame = t;

        bool shapeMoving = false;
        shapeMoving |= _w.Step(dt);
        shapeMoving |= _h.Step(dt);
        shapeMoving |= _r.Step(dt);
        bool anchorMoving = _anchor.Step(dt);
        shapeMoving |= anchorMoving;
        bool alphaMoving = _alpha.Step(dt);
        if (shapeMoving) UpdateGeometry();
        if (alphaMoving || NotchHost.Opacity != _alpha.Value) NotchHost.Opacity = Math.Clamp(_alpha.Value, 0, 1);

        bool layersMoving = false;
        foreach (var l in _layers)
        {
            layersMoving |= l.P.Step(dt);
            if (anchorMoving && !l.Fluid && l.El.Visibility == Visibility.Visible)
                PlaceLayer(l.El, l.El.Width, l.El.Height); // ride along as the card lifts or settles
            if (l.Fluid && l.Mode == _mode && shapeMoving)
            {
                l.El.Width = Math.Max(1, _w.Value);
                l.El.Height = Math.Max(1, _h.Value);
                PlaceLayer(l.El, l.El.Width, l.El.Height);
            }
            ApplyLayer(l);
        }

        // When only the equalizer is moving, tick it at ~30 fps: every redraw re-uploads the whole
        // transparent window, so this halves the cost of the always-on "now playing" state.
        bool flightMoving = _airborne && StepFlight(dt);
        bool busy = shapeMoving || alphaMoving || layersMoving || flightMoving;
        _barAccum += dt;
        bool barsMoving = true;
        if (busy || _barAccum >= 1 / 31.0)
        {
            barsMoving = StepBars(_barAccum);
            _barAccum = 0;
        }

        if (!busy && !barsMoving) StopFrames();
    }

    void UpdateGeometry()
    {
        var g = NotchGeometry.Pill(IslandRect(_w.Value, _h.Value), _r.Value);
        NotchPath.Data = g;
        ContentHost.Clip = g;
    }

    void ApplyLayer(Layer l)
    {
        double p = l.P.Value;
        if (p <= 0.004 && l.P.Target == 0)
        {
            if (l.El.Visibility != Visibility.Collapsed)
            {
                l.El.Visibility = Visibility.Collapsed;
                l.El.Effect = null;
            }
            return;
        }
        if (l.El.Visibility != Visibility.Visible) l.El.Visibility = Visibility.Visible;

        // Blur + fade + scale "materialize" transition, like content resolving inside the island.
        double vis = Math.Clamp((p - 0.2) / 0.8, 0, 1);
        l.El.Opacity = vis;
        double s = 0.86 + 0.14 * p;
        l.Scale.ScaleX = s;
        l.Scale.ScaleY = s;

        double blur = (1 - vis) * 14;
        if (blur < 0.3)
        {
            if (l.El.Effect != null) l.El.Effect = null;
        }
        else
        {
            l.Blur.Radius = blur;
            if (l.El.Effect == null) l.El.Effect = l.Blur;
        }
        l.El.IsHitTestVisible = l.Mode == _mode && vis > 0.5;
    }

    bool StepBars(double dt)
    {
        // Real output level when there is one; otherwise (muted, other device, no meter) a synthetic rhythm
        // so the bars still dance while something is playing - as they do on macOS.
        double peak = _audio.Peak;
        double level = peak <= 0.004 ? 0.55 : Math.Sqrt(Math.Clamp(peak, 0, 1));
        bool playing = _media.IsPlaying;
        bool moving = false;
        if (LayerCompact.Visibility == Visibility.Visible) moving |= CompactBars.Step(dt, level, playing);
        if (LayerPeek.Visibility == Visibility.Visible) moving |= PeekBars.Step(dt, level, playing);
        if (LayerExpanded.Visibility == Visibility.Visible) moving |= BigBars.Step(dt, level, playing);
        bool anyVisible = LayerCompact.Visibility == Visibility.Visible || LayerPeek.Visibility == Visibility.Visible ||
                          LayerExpanded.Visibility == Visibility.Visible;
        return moving || (playing && anyVisible);
    }

    // ------------------------------------------------------------------ mouse

    void OnNotchMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_mode is Mode.Idle or Mode.Compact)
        {
            _pressed = true;
            ApplyTargets();
        }
    }

    void OnNotchMouseUp(object sender, MouseButtonEventArgs e)
    {
        _pressed = false;
        if (_mode != Mode.Expanded && _mode != Mode.Hidden)
        {
            Expand();
            e.Handled = true;
        }
    }

    // ------------------------------------------------------------------ media

    void UpdateMediaUI()
    {
        bool has = _media.HasSession;
        BigTitle.Text = has ? _media.Title : "Nothing playing";
        BigArtist.Text = has ? (_media.Artist.Length > 0 ? _media.Artist : FriendlyApp(_media.SourceApp)) : "Play something to see it here";
        PeekTitle.Text = _media.Title;
        PeekArtist.Text = _media.Artist;
        PrevBtn.IsEnabled = PlayBtn.IsEnabled = NextBtn.IsEnabled = has;

        if (!ReferenceEquals(_media.Art, _shownArt) || (_media.Art == null && _shownArt != null))
        {
            _shownArt = _media.Art;
            ApplyArt();
        }

        var accent = new SolidColorBrush(_media.Accent);
        accent.Freeze();
        CompactBars.Fill = PeekBars.Fill = BigBars.Fill = accent;
        UpdateLyricsBackdrop();

        UpdatePlayGlyph();
        if (!has) ProgressFill.Width = 0;
        OnTrackMaybeChangedForLyrics();
    }

    static string FriendlyApp(string appId)
    {
        if (string.IsNullOrEmpty(appId)) return "";
        string name = appId.Split('!')[0];
        name = Path.GetFileNameWithoutExtension(name);
        int underscore = name.IndexOf('_');
        if (underscore > 0) name = name[..underscore];
        int dot = name.LastIndexOf('.');
        if (dot >= 0 && dot < name.Length - 1) name = name[(dot + 1)..];
        return name;
    }

    void ApplyArt()
    {
        Brush brush = (Brush)FindResource("ArtPlaceholder");
        if (_media.Art != null)
        {
            var ib = new ImageBrush(_media.Art) { Stretch = Stretch.UniformToFill };
            ib.Freeze();
            brush = ib;
        }
        var placeholderGlyph = _media.Art == null ? Visibility.Visible : Visibility.Collapsed;
        foreach (var b in new[] { CompactArt, PeekArt, BigArt })
        {
            b.Background = brush;
            if (b.Child != null) b.Child.Visibility = placeholderGlyph;
        }

        // New artwork "pops" in with a springy scale.
        if (_media.Art != null)
        {
            var st = (ScaleTransform)BigArt.RenderTransform;
            double target = _media.IsPlaying ? 1 : 0.9;
            SpringAnimator.Jump(st, ScaleTransform.ScaleXProperty, 0.78);
            SpringAnimator.Jump(st, ScaleTransform.ScaleYProperty, 0.78);
            SpringAnimator.Jump(BigArt, OpacityProperty, 0.2);
            SpringAnimator.To(st, ScaleTransform.ScaleXProperty, target, 0.5, 0.6);
            SpringAnimator.To(st, ScaleTransform.ScaleYProperty, target, 0.5, 0.6);
            SpringAnimator.To(BigArt, OpacityProperty, 1, 0.3, 1);
        }
    }

    void UpdatePlayGlyph()
    {
        bool playing = _media.IsPlaying;
        if (playing == _glyphPlaying) return;
        _glyphPlaying = playing;

        // Play <-> pause morph: one glyph shrinks away as the other springs in.
        FrameworkElement show = playing ? PauseGlyph : PlayGlyph;
        FrameworkElement hide = playing ? PlayGlyph : PauseGlyph;
        var ss = (ScaleTransform)show.RenderTransform;
        var hs = (ScaleTransform)hide.RenderTransform;
        SpringAnimator.To(ss, ScaleTransform.ScaleXProperty, 1, 0.38, 0.55);
        SpringAnimator.To(ss, ScaleTransform.ScaleYProperty, 1, 0.38, 0.55);
        SpringAnimator.To(show, OpacityProperty, 1, 0.2, 1);
        SpringAnimator.To(hs, ScaleTransform.ScaleXProperty, 0.3, 0.25, 1);
        SpringAnimator.To(hs, ScaleTransform.ScaleYProperty, 0.3, 0.25, 1);
        SpringAnimator.To(hide, OpacityProperty, 0, 0.15, 1);

        // Album art shrinks back when paused, like Music on iOS / macOS.
        var art = (ScaleTransform)BigArt.RenderTransform;
        double target = playing ? 1 : 0.9;
        SpringAnimator.To(art, ScaleTransform.ScaleXProperty, target, 0.55, 0.6);
        SpringAnimator.To(art, ScaleTransform.ScaleYProperty, target, 0.55, 0.6);
    }

    void OnTrackChanged()
    {
        if (!_started || !_settings.ShowSongPeek || _mode == Mode.Expanded || !_media.IsPlaying) return;
        _peekUntil = DateTime.UtcNow.AddSeconds(3.2);
        Reevaluate();
    }

    void OnPlaybackChanged(bool playing)
    {
        if (!playing) _pauseGraceUntil = DateTime.UtcNow.AddSeconds(5);
        UpdatePlayGlyph();
        Reevaluate();
        StartFrames();
    }

    void Play_Click(object sender, RoutedEventArgs e) => _media.TogglePlayPause();
    void Next_Click(object sender, RoutedEventArgs e) => _media.Next();
    void Prev_Click(object sender, RoutedEventArgs e) => _media.Previous();

    void ProgressTrack_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_media.HasSession || _media.Duration <= TimeSpan.Zero || ProgressTrack.ActualWidth <= 0) return;
        double f = Math.Clamp(e.GetPosition(ProgressTrack).X / ProgressTrack.ActualWidth, 0, 1);
        _media.Seek(TimeSpan.FromTicks((long)(_media.Duration.Ticks * f)));
        UpdateExpandedLive();
        e.Handled = true;
    }

    void ProgressTrack_MouseEnter(object sender, MouseEventArgs e) =>
        SpringAnimator.To(ProgressBar.RenderTransform, ScaleTransform.ScaleYProperty, 1.7, 0.3, 0.6);

    void ProgressTrack_MouseLeave(object sender, MouseEventArgs e) =>
        SpringAnimator.To(ProgressBar.RenderTransform, ScaleTransform.ScaleYProperty, 1, 0.3, 0.8);

    void UpdateExpandedLive()
    {
        var now = DateTime.Now;
        DayName.Text = now.ToString("dddd").ToUpperInvariant();
        DayNum.Text = now.Day.ToString();
        ClockText.Text = now.ToString("t");

        if (_media.HasSession && _media.Duration > TimeSpan.Zero)
        {
            var pos = _media.Position;
            var dur = _media.Duration;
            double f = Math.Clamp(pos.TotalSeconds / dur.TotalSeconds, 0, 1);
            ProgressFill.Width = Math.Max(0, ProgressTrack.ActualWidth * f);
            Elapsed.Text = Format(pos);
            Remaining.Text = "-" + Format(dur - pos);
        }
        else
        {
            ProgressFill.Width = 0;
            Elapsed.Text = "0:00";
            Remaining.Text = "0:00";
        }
    }

    static string Format(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    // ------------------------------------------------------------------ lyrics

    void OnTrackMaybeChangedForLyrics()
    {
        string key = _media.HasSession ? _media.Title + "\u0001" + _media.Artist : "";
        if (key == _lyricsKey) return;
        _lyricsKey = key;
        _lyrics = null;
        _lyricsDone = false;
        _lyricsLoading = false;
        _lyricIndex = -2;
        _lyricsVersion++;
        ShowCompactLyric(null);
        BuildLyricsList();
        if (key.Length > 0 && (_settings.LiveLyrics || _tab == Tab.Lyrics)) FetchLyrics();
    }

    async void FetchLyrics()
    {
        if (_lyricsLoading || _lyricsDone || _lyricsKey.Length == 0) return;
        _lyricsLoading = true;
        int version = ++_lyricsVersion;
        BuildLyricsList();

        Lyrics? result = null;
        try { result = await _lyricsService.GetAsync(_media.Title, _media.Artist, _media.Duration); }
        catch { }
        if (version != _lyricsVersion) return;

        _lyricsLoading = false;
        _lyricsDone = true;
        _lyrics = result;
        _lyricIndex = -2;
        BuildLyricsList();
        UpdateLyrics();
    }

    /// <summary>Follows playback: picks the current line and animates both lyric views to it.</summary>
    void UpdateLyrics()
    {
        if (_lyrics is not { Synced: true } lyrics || !_media.HasSession)
        {
            if (_compactLyricShown) ShowCompactLyric(null);
            return;
        }
        // Lead slightly so the line lands as it is sung, not after.
        int index = lyrics.IndexAt(_media.Position + TimeSpan.FromMilliseconds(180));
        if (index == _lyricIndex) return;
        _lyricIndex = index;
        ShowCompactLyric(_settings.LiveLyrics && index >= 0 ? lyrics.Lines[index].Text : null);
        HighlightLyric(index, animate: LyricsPanel.IsVisible);
    }

    /// <summary>Line-by-line transition in the pill: the old line drifts up and blurs out, the new one rises in.</summary>
    void ShowCompactLyric(string? text)
    {
        if (text == null && !_compactLyricShown) return;

        var incoming = _lyricAFront ? LyricB : LyricA;
        var outgoing = _lyricAFront ? LyricA : LyricB;

        if (_compactLyricShown)
        {
            SpringAnimator.To(outgoing.RenderTransform, TranslateTransform.YProperty, -12, 0.4, 1);
            SpringAnimator.To(outgoing, OpacityProperty, 0, 0.22, 1);
            SpringAnimator.To(outgoing.Effect, BlurEffect.RadiusProperty, 8, 0.3, 1);
        }

        if (text != null)
        {
            _lyricAFront = !_lyricAFront;
            incoming.Text = text;
            SpringAnimator.Jump(incoming.RenderTransform, TranslateTransform.YProperty, 13);
            SpringAnimator.Jump(incoming, OpacityProperty, 0);
            SpringAnimator.Jump(incoming.Effect, BlurEffect.RadiusProperty, 8);
            SpringAnimator.To(incoming.RenderTransform, TranslateTransform.YProperty, 0, 0.45, 0.78);
            SpringAnimator.To(incoming, OpacityProperty, 1, 0.3, 1);
            SpringAnimator.To(incoming.Effect, BlurEffect.RadiusProperty, 0, 0.35, 1);
            _compactWidth = MeasureCompactWidth(text);
        }
        else _compactWidth = CompactBaseWidth;

        _compactLyricShown = text != null;
        Reevaluate();
    }

    double MeasureCompactWidth(string text)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(LyricA.FontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
            LyricA.FontSize, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        // art (38) + bars (40) + breathing room
        return Math.Clamp(Math.Ceiling(ft.WidthIncludingTrailingWhitespace) + 38 + 40 + 18, CompactBaseWidth, CompactMaxWidth);
    }

    void BuildLyricsList()
    {
        LyricsStack.Children.Clear();
        _lyricLines.Clear();
        SpringAnimator.Jump(LyricsStack.RenderTransform, TranslateTransform.YProperty, 0);

        string? status =
            !_media.HasSession ? "Nothing playing" :
            _lyricsLoading ? "Searching for lyrics…" :
            _lyrics == null ? (_lyricsDone ? "No lyrics found for this song" : "") :
            _lyrics.Instrumental ? "Instrumental ♪" :
            _lyrics.Lines.Count == 0 ? "No lyrics found for this song" : null;
        LyricsStatus.Text = status ?? "";
        LyricsStatus.Visibility = status == null ? Visibility.Collapsed : Visibility.Visible;
        if (_lyrics == null || _lyrics.Lines.Count == 0) return;

        bool synced = _lyrics.Synced;
        foreach (var line in _lyrics.Lines)
        {
            var tb = new TextBlock
            {
                Text = line.Text,
                FontSize = 18,
                FontWeight = FontWeights.Bold,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 5, 0, 5),
                Opacity = synced ? 0.3 : 0.85,
                RenderTransformOrigin = new Point(0, 0.5),
                RenderTransform = new ScaleTransform(synced ? 0.94 : 1, synced ? 0.94 : 1),
                Background = Brushes.Transparent,
            };
            if (synced)
            {
                var time = line.Time;
                tb.Cursor = Cursors.Hand;
                tb.MouseLeftButtonUp += (_, e) =>
                {
                    _media.Seek(time);
                    _lyricsManualUntil = DateTime.MinValue;
                    e.Handled = true;
                };
            }
            LyricsStack.Children.Add(tb);
            _lyricLines.Add(tb);
        }
    }

    void HighlightLyric(int index, bool animate)
    {
        if (_lyrics is not { Synced: true }) return;
        for (int i = 0; i < _lyricLines.Count; i++)
        {
            var tb = _lyricLines[i];
            int distance = Math.Abs(i - index);
            double opacity = i == index ? 1 : distance == 1 ? 0.45 : 0.28;
            double scale = i == index ? 1 : 0.94;
            var st = tb.RenderTransform;
            if (animate && distance <= 3)
            {
                SpringAnimator.To(tb, OpacityProperty, opacity, 0.45, 1);
                SpringAnimator.To(st, ScaleTransform.ScaleXProperty, scale, 0.5, 0.7);
                SpringAnimator.To(st, ScaleTransform.ScaleYProperty, scale, 0.5, 0.7);
            }
            else
            {
                SpringAnimator.Jump(tb, OpacityProperty, opacity);
                SpringAnimator.Jump(st, ScaleTransform.ScaleXProperty, scale);
                SpringAnimator.Jump(st, ScaleTransform.ScaleYProperty, scale);
            }
        }
        if (DateTime.UtcNow >= _lyricsManualUntil) ScrollLyricsTo(index, animate);
    }

    /// <summary>Glides the list so the current line sits a little above the middle.</summary>
    void ScrollLyricsTo(int index, bool animate)
    {
        if (_lyricLines.Count == 0) return;
        int target = Math.Clamp(index, 0, _lyricLines.Count - 1);
        double y = 0;
        for (int i = 0; i < target; i++) y += _lyricLines[i].ActualHeight + 10;
        double offset = LyricsPanel.ActualHeight * 0.4 - (y + 5 + _lyricLines[target].ActualHeight / 2);
        if (animate) SpringAnimator.To(LyricsStack.RenderTransform, TranslateTransform.YProperty, offset, 0.6, 0.86);
        else SpringAnimator.Jump(LyricsStack.RenderTransform, TranslateTransform.YProperty, offset);
    }

    void LyricsPanel_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var t = (TranslateTransform)LyricsStack.RenderTransform;
        double min = Math.Min(0, LyricsPanel.ActualHeight * 0.5 - LyricsStack.ActualHeight);
        double max = LyricsPanel.ActualHeight * 0.4;
        SpringAnimator.To(t, TranslateTransform.YProperty, Math.Clamp(t.Y + e.Delta * 0.4, min, max), 0.35, 0.9);
        _lyricsManualUntil = DateTime.UtcNow.AddSeconds(3); // pause auto-follow briefly
        e.Handled = true;
    }

    // ------------------------------------------------------------------ HUD (volume / brightness)

    void OnVolumeChanged(float level, bool muted)
    {
        string icon = muted ? "" : level < 0.01 ? "" : level < 0.34 ? "" : level < 0.67 ? "" : "";
        ShowHud(icon, muted ? 0 : level);
    }

    void OnBrightnessChanged(int level) => ShowHud("", level / 100.0);

    void ShowHud(string icon, double level)
    {
        if (!_started || (DateTime.UtcNow - _startedAt).TotalSeconds < 2) return;
        HudIcon.Text = icon;
        double target = HudTrack.Width * Math.Clamp(level, 0, 1);
        if (_mode == Mode.Hud) SpringAnimator.To(HudFill, WidthProperty, target, 0.3, 0.82);
        else SpringAnimator.Jump(HudFill, WidthProperty, target);
        _hudUntil = DateTime.UtcNow.AddSeconds(1.6);
        Reevaluate();
    }

    // ------------------------------------------------------------------ power

    enum PowerToast { Charging, Unplugged, Low }

    static readonly Brush Green = Freeze(new SolidColorBrush(Color.FromRgb(0x32, 0xD7, 0x4B)));
    static readonly Brush Red = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A)));
    static readonly Brush White = Brushes.White;

    static Brush Freeze(Brush b)
    {
        b.Freeze();
        return b;
    }

    void ShowPowerToast(PowerToast kind)
    {
        if (!_started) return;
        int pct = _power.Percent;
        ToastBolt.Visibility = kind == PowerToast.Charging ? Visibility.Visible : Visibility.Collapsed;
        ToastText.Text = kind switch
        {
            PowerToast.Charging => "Charging",
            PowerToast.Unplugged => "On Battery",
            _ => "Low Battery",
        };
        var accent = kind switch { PowerToast.Charging => Green, PowerToast.Low => Red, _ => White };
        ToastText.Foreground = kind == PowerToast.Low ? Red : White;
        ToastPct.Text = $"{pct}%";
        ToastPct.Foreground = accent;
        ToastBattery.Fill = accent;

        // Battery fills up like the iPhone charging animation.
        SpringAnimator.Jump(ToastBattery, Controls.BatteryGlyph.PercentProperty, kind == PowerToast.Charging ? 0 : pct);
        SpringAnimator.To(ToastBattery, Controls.BatteryGlyph.PercentProperty, pct, 0.9, 0.85);

        _toastUntil = DateTime.UtcNow.AddSeconds(3);
        Reevaluate();
    }

    void UpdateBattery()
    {
        TopBatteryPanel.Visibility = _power.HasBattery ? Visibility.Visible : Visibility.Collapsed;
        if (!_power.HasBattery) return;
        TopBatteryText.Text = $"{_power.Percent}%";
        TopBattery.Percent = _power.Percent;
        TopBolt.Visibility = _power.OnAC ? Visibility.Visible : Visibility.Collapsed;
        TopBattery.Fill = _power.OnAC ? Green : _power.Percent <= 20 ? Red : White;
    }

    // ------------------------------------------------------------------ tabs

    void TabHome_Click(object sender, RoutedEventArgs e) => SwitchTab(Tab.Home);
    void TabLyrics_Click(object sender, RoutedEventArgs e) => SwitchTab(Tab.Lyrics);
    void TabShelf_Click(object sender, RoutedEventArgs e) => SwitchTab(Tab.Shelf);

    FrameworkElement PanelFor(Tab t) => t switch
    {
        Tab.Home => HomePanel,
        Tab.Lyrics => LyricsPanel,
        Tab.Devices => DevicesPanel,
        Tab.Settings => SettingsPanel,
        _ => ShelfPanel,
    };

    void SwitchTab(Tab tab, bool animate = true)
    {
        if (tab == _tab) return;
        int dir = tab > _tab ? 1 : -1;
        var incoming = PanelFor(tab);
        var outgoing = PanelFor(_tab);
        _tab = tab;

        // Settings needs more room: the island springs taller (or back down) around the content.
        if (LayerExpanded.Height != ExpandedHeight)
        {
            LayerExpanded.Height = ExpandedHeight;
            PlaceLayer(LayerExpanded, LayerExpanded.Width, LayerExpanded.Height);
            Reevaluate();
        }
        if (tab == Tab.Settings)
        {
            SyncSettingsUI(animate: false);
            SmoothScroll.Reset(SettingsScroll);
        }
        if (tab == Tab.Devices)
        {
            RenderDevices();
            _ = _bluetooth.RefreshAsync();
        }
        if (tab != Tab.Home) CloseOutputPicker(animate: false);

        if (tab == Tab.Lyrics)
        {
            FetchLyrics();
            Dispatcher.InvokeAsync(() =>
            {
                LyricsPanel.UpdateLayout();
                HighlightLyric(_lyricIndex, false);
            }, DispatcherPriority.Loaded);
        }
        ShowLyricsBackdrop(tab == Tab.Lyrics, animate);

        var indicator = TabIndicator.RenderTransform;
        var inT = incoming.RenderTransform;
        var outT = outgoing.RenderTransform;
        incoming.Visibility = Visibility.Visible;
        double indicatorX = 34 * (int)tab;

        if (!animate)
        {
            SpringAnimator.Jump(indicator, TranslateTransform.XProperty, indicatorX);
            SpringAnimator.Jump(inT, TranslateTransform.XProperty, 0);
            SpringAnimator.Jump(incoming, OpacityProperty, 1);
            SpringAnimator.Jump(outgoing, OpacityProperty, 0);
            outgoing.Visibility = Visibility.Collapsed;
            return;
        }

        SpringAnimator.To(indicator, TranslateTransform.XProperty, indicatorX, 0.38, 0.68);
        SpringAnimator.Jump(inT, TranslateTransform.XProperty, 46 * dir);
        SpringAnimator.Jump(incoming, OpacityProperty, 0);
        SpringAnimator.To(inT, TranslateTransform.XProperty, 0, 0.45, 0.8);
        SpringAnimator.To(incoming, OpacityProperty, 1, 0.3, 1);
        SpringAnimator.To(outT, TranslateTransform.XProperty, -46 * dir, 0.45, 0.9);
        SpringAnimator.To(outgoing, OpacityProperty, 0, 0.18, 1, () =>
        {
            if (PanelFor(_tab) != outgoing) outgoing.Visibility = Visibility.Collapsed;
        });
    }

    // ------------------------------------------------------------------ shelf / drag & drop

    void OnDragEnter(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_draggingOut || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.None;
            return;
        }
        e.Effects = DragDropEffects.Copy;
        _dragLeftAt = DateTime.MaxValue;
        if (!_dragOver)
        {
            _dragOver = true;
            SwitchTab(Tab.Shelf);
            SetDropHighlight(true);
            Reevaluate();
        }
    }

    void OnDragLeave(object sender, DragEventArgs e)
    {
        if (_dragOver) _dragLeftAt = DateTime.UtcNow;
    }

    void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!_draggingOut && e.Data.GetData(DataFormats.FileDrop) is string[] files) AddFiles(files);
        _dragOver = false;
        _dragLeftAt = DateTime.MaxValue;
        SetDropHighlight(false);
        _expanded = true;
        _lastInside = DateTime.UtcNow;
        Reevaluate();
    }

    void SetDropHighlight(bool on)
    {
        var st = (ScaleTransform)ShelfEmpty.RenderTransform;
        if (on)
        {
            DropRect.Stroke = Brushes.White;
            DropRect.Fill = new SolidColorBrush(Color.FromArgb(0x18, 255, 255, 255));
            // "Marching ants" border while something hovers over the shelf.
            DropRect.BeginAnimation(System.Windows.Shapes.Shape.StrokeDashOffsetProperty,
                new DoubleAnimation(0, -14, TimeSpan.FromSeconds(0.6)) { RepeatBehavior = RepeatBehavior.Forever });
            SpringAnimator.To(st, ScaleTransform.ScaleXProperty, 1.15, 0.35, 0.5);
            SpringAnimator.To(st, ScaleTransform.ScaleYProperty, 1.15, 0.35, 0.5);
            ShelfHint.Text = "Release to drop";
        }
        else
        {
            DropRect.BeginAnimation(System.Windows.Shapes.Shape.StrokeDashOffsetProperty, null);
            DropRect.Stroke = new SolidColorBrush(Color.FromArgb(0x40, 255, 255, 255));
            DropRect.Fill = new SolidColorBrush(Color.FromArgb(0x08, 255, 255, 255));
            SpringAnimator.To(st, ScaleTransform.ScaleXProperty, 1, 0.35, 0.7);
            SpringAnimator.To(st, ScaleTransform.ScaleYProperty, 1, 0.35, 0.7);
            ShelfHint.Text = "Drop files here";
        }
        UpdateShelfState();
    }

    void AddFiles(IEnumerable<string> paths)
    {
        foreach (var p in paths)
        {
            if (string.IsNullOrEmpty(p) || Shelf.Any(x => string.Equals(x.Path, p, StringComparison.OrdinalIgnoreCase))) continue;
            Shelf.Add(new ShelfItem(p));
        }
        UpdateShelfState();
    }

    void RemoveShelfItem(ShelfItem item)
    {
        Shelf.Remove(item);
        UpdateShelfState();
    }

    void UpdateShelfState()
    {
        ShelfEmpty.Visibility = Shelf.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShelfScroll.Visibility = Shelf.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void Tile_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        // Files pop onto the shelf with a bouncy scale.
        var st = new ScaleTransform(0.3, 0.3);
        fe.RenderTransformOrigin = new Point(0.5, 0.5);
        fe.RenderTransform = st;
        fe.Opacity = 0;
        SpringAnimator.To(st, ScaleTransform.ScaleXProperty, 1, 0.45, 0.55);
        SpringAnimator.To(st, ScaleTransform.ScaleYProperty, 1, 0.45, 0.55);
        SpringAnimator.To(fe, OpacityProperty, 1, 0.25, 1);
    }

    void Tile_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is Border b) b.Background = new SolidColorBrush(Color.FromArgb(0x1E, 255, 255, 255));
    }

    void Tile_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is Border b) b.Background = Brushes.Transparent;
    }

    void Tile_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _tileDownPos = e.GetPosition(this);
        if (e.ClickCount == 2 && sender is FrameworkElement { DataContext: ShelfItem item })
        {
            try { Process.Start(new ProcessStartInfo(item.Path) { UseShellExecute = true }); } catch { }
        }
        e.Handled = true;
    }

    void Tile_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || sender is not FrameworkElement { DataContext: ShelfItem item } fe) return;
        if ((e.GetPosition(this) - _tileDownPos).Length < 5) return;

        _draggingOut = true;
        try
        {
            var data = new DataObject(DataFormats.FileDrop, new[] { item.Path });
            DragDrop.DoDragDrop(fe, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
        }
        catch { }
        finally
        {
            _draggingOut = false;
            _lastInside = DateTime.UtcNow;
        }
        if (!File.Exists(item.Path) && !Directory.Exists(item.Path)) RemoveShelfItem(item);
    }

    void Tile_RightUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ShelfItem item } fe) return;
        e.Handled = true;
        if (fe.RenderTransform is ScaleTransform st)
        {
            SpringAnimator.To(st, ScaleTransform.ScaleXProperty, 0.2, 0.22, 1);
            SpringAnimator.To(st, ScaleTransform.ScaleYProperty, 0.2, 0.22, 1);
        }
        SpringAnimator.To(fe, OpacityProperty, 0, 0.18, 1, () => RemoveShelfItem(item));
    }

    void ShelfScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        ShelfScroll.ScrollToHorizontalOffset(ShelfScroll.HorizontalOffset - e.Delta * 0.5);
        e.Handled = true;
    }
}
