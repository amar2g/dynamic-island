using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Threading;

namespace Notch.Services;

/// <summary>
/// Notices when a normal Claude chat finishes a response - in the Claude desktop app or on claude.ai in a
/// browser - which have no hooks like Claude Code. While Claude is writing, the chat shows a Stop button;
/// when that button goes away, the response is done. Windows' UI Automation lets us see that button.
///
/// Runs on its own background thread, checking about once a second. Only windows that belong to the Claude
/// app, or browser windows whose title says "Claude", are looked at. The Claude app's Code view is skipped,
/// because Claude Code already reports through its hooks.
/// </summary>
public sealed class ClaudeChatWatcher : IDisposable
{
    static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "brave", "opera", "vivaldi", "firefox", "arc", "chromium",
    };

    static readonly Condition StopButton = new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
        new OrCondition(
            new PropertyCondition(AutomationElement.NameProperty, "Stop"),
            new PropertyCondition(AutomationElement.NameProperty, "Stop response"),
            new PropertyCondition(AutomationElement.NameProperty, "Stop generating")));

    // Present only in the Claude app's Code view.
    static readonly Condition CodeViewMarker = new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
        new PropertyCondition(AutomationElement.NameProperty, "Session rail"));

    sealed class WindowState
    {
        public bool Generating;
        public DateTime Since;
        public string Title = "";
    }

    readonly Dispatcher _ui;
    readonly Dictionary<int, string> _processNames = new();
    readonly Dictionary<IntPtr, WindowState> _windows = new();
    Thread? _thread;
    volatile bool _running;

    /// <summary>Raised on the UI thread with a short description (the chat's name, or "Claude app").</summary>
    public event Action<string>? Finished;

    public bool Enabled { get; set; }

    public ClaudeChatWatcher(Dispatcher ui) => _ui = ui;

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "Claude chat watcher" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    void Loop()
    {
        while (_running)
        {
            if (Enabled)
            {
                try { Poll(); } catch { }
            }
            else _windows.Clear();
            Thread.Sleep(1000);
        }
    }

    void Poll()
    {
        var now = DateTime.UtcNow;
        var seen = new HashSet<IntPtr>();
        var top = AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition);

        foreach (AutomationElement window in top)
        {
            string title, process;
            IntPtr hwnd;
            try
            {
                var current = window.Current;
                title = current.Name ?? "";
                hwnd = new IntPtr(current.NativeWindowHandle);
                process = ProcessName(current.ProcessId);
            }
            catch { continue; }

            bool app = process.Equals("claude", StringComparison.OrdinalIgnoreCase);
            bool web = Browsers.Contains(process) && title.Contains("Claude", StringComparison.Ordinal);
            if (!app && !web) continue;
            seen.Add(hwnd);

            bool generating;
            try
            {
                if (app && window.FindFirst(TreeScope.Descendants, CodeViewMarker) != null)
                {
                    _windows.Remove(hwnd); // Code view: Claude Code's hooks handle it
                    continue;
                }
                generating = window.FindFirst(TreeScope.Descendants, StopButton) != null;
            }
            catch { continue; }

            if (!_windows.TryGetValue(hwnd, out var state))
            {
                _windows[hwnd] = new WindowState { Generating = generating, Since = now, Title = title };
                continue;
            }

            if (generating && !state.Generating)
            {
                state.Generating = true;
                state.Since = now;
                state.Title = title;
            }
            else if (!generating && state.Generating)
            {
                // Same tab/chat as when it started (switching browser tabs hides the button too), and not a blip.
                bool sameChat = state.Title == title;
                if (sameChat && now - state.Since >= TimeSpan.FromSeconds(1.5))
                {
                    string label = app ? "Claude app" : ChatName(title);
                    _ui.InvokeAsync(() => Finished?.Invoke(label));
                }
                state.Generating = false;
                state.Since = now;
                state.Title = title;
            }
            else state.Title = title;
        }

        foreach (var gone in new List<IntPtr>(_windows.Keys))
            if (!seen.Contains(gone)) _windows.Remove(gone);
    }

    /// <summary>"My chat - Claude" (or "My chat - Claude - Google Chrome") becomes "My chat".</summary>
    static string ChatName(string title)
    {
        int i = title.IndexOf(" - Claude", StringComparison.Ordinal);
        string name = i > 0 ? title[..i].Trim() : "claude.ai";
        return name.Length == 0 || name == "Claude" ? "claude.ai" : name;
    }

    string ProcessName(int pid)
    {
        if (_processNames.TryGetValue(pid, out var name)) return name;
        try { name = Process.GetProcessById(pid).ProcessName; } catch { name = ""; }
        if (_processNames.Count > 200) _processNames.Clear();
        _processNames[pid] = name;
        return name;
    }

    public void Dispose() => _running = false;
}
