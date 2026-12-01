using System;
using System.IO;
using System.Threading;
using System.Windows;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Notch;

public partial class App : Application
{
    Mutex? _mutex;
    Forms.NotifyIcon? _tray;
    MainWindow? _window;
    Settings _settings = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Run by a Claude Code hook: pass the event to the running island and exit right away.
        int claudeIdx = Array.IndexOf(e.Args, "--claude");
        if (claudeIdx >= 0)
        {
            Services.ClaudeBridge.SendFromHook(claudeIdx + 1 < e.Args.Length ? e.Args[claudeIdx + 1].ToLowerInvariant() : "stop");
            Shutdown(0);
            return;
        }

        int previewIdx = Array.IndexOf(e.Args, "--preview");
        string? preview = previewIdx >= 0 && previewIdx + 1 < e.Args.Length ? e.Args[previewIdx + 1].ToLowerInvariant() : null;

        if (preview == null)
        {
            _mutex = new Mutex(true, @"Local\NotchForWindows.SingleInstance", out bool first);
            if (!first)
            {
                Shutdown();
                return;
            }
        }

        DispatcherUnhandledException += (_, a) =>
        {
            Log(a.Exception);
            a.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Log(a.ExceptionObject as Exception);

        _settings = Settings.Load();
        if (preview == null)
        {
            // Always start with Windows (re-registered each launch so it follows the exe if it moves).
            try { StartupManager.Set(true); } catch (Exception ex) { Log(ex); }
        }
        else
        {
            _settings.ReadOnly = true;
            // Preview runs never touch saved settings; "--placement taskbarcenter" etc. overrides for the run.
            int pi = Array.IndexOf(e.Args, "--placement");
            if (pi >= 0 && pi + 1 < e.Args.Length && Enum.TryParse<IslandPlacement>(e.Args[pi + 1], true, out var placement))
                _settings.Placement = placement;
        }
        _window = new MainWindow(_settings);
        _window.Show();
        if (preview != null)
        {
            _window.Preview(preview);
            return;
        }
        CreateTray();
    }

    void CreateTray()
    {
        // All settings live in the island's Settings tab; the tray just gets you there.
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(new Forms.ToolStripMenuItem("Open island", null, (_, _) => _window?.Expand(fromTray: true)));
        menu.Items.Add(new Forms.ToolStripMenuItem("Settings…", null, (_, _) => _window?.OpenSettings()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem("Quit Notch", null, (_, _) => Shutdown()));

        _tray = new Forms.NotifyIcon
        {
            Icon = CreateTrayIcon(),
            Text = "Notch",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.MouseClick += (_, a) =>
        {
            if (a.Button == Forms.MouseButtons.Left) _window?.ToggleExpanded();
        };
    }

    /// <summary>Draws a tiny screen-with-a-notch icon for the system tray.</summary>
    static Drawing.Icon CreateTrayIcon()
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            using var pen = new Drawing.Pen(Drawing.Color.White, 2.4f);
            using var screen = RoundedRect(new Drawing.RectangleF(2.5f, 5.5f, 27, 21), 4);
            g.DrawPath(pen, screen);
            using var notch = RoundedRect(new Drawing.RectangleF(10, 4.5f, 12, 7), 3);
            g.FillPath(Drawing.Brushes.White, notch);
        }
        IntPtr h = bmp.GetHicon();
        var icon = (Drawing.Icon)Drawing.Icon.FromHandle(h).Clone();
        Interop.Native.DestroyIcon(h);
        return icon;
    }

    static Drawing.Drawing2D.GraphicsPath RoundedRect(Drawing.RectangleF r, float radius)
    {
        float d = radius * 2;
        var p = new Drawing.Drawing2D.GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        _window?.ShutdownServices();
        _mutex?.Dispose();
        base.OnExit(e);
    }

    static void Log(Exception? ex)
    {
        if (ex == null) return;
        try
        {
            Directory.CreateDirectory(Settings.Folder);
            File.AppendAllText(Path.Combine(Settings.Folder, "error.log"), $"[{DateTime.Now:u}] {ex}\n\n");
        }
        catch { }
    }
}
