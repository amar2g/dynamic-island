using System;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace Notch;

public enum IslandPlacement { Top, TaskbarLeft, TaskbarCenter }

public sealed class Settings
{
    // Fixed behaviour (no longer settings): the island auto-hides until hovered (unless pinned), opens on
    // hover, shows the volume/brightness HUD and charging alerts, and starts with Windows.
    // Older settings.json files that still contain those keys load fine; the keys are ignored.

    public IslandPlacement Placement { get; set; } = IslandPlacement.Top;
    /// <summary>Pinned (pin button in the top bar): the pill always stays on screen instead of auto-hiding.</summary>
    public bool Pinned { get; set; } = false;
    public bool LiveLyrics { get; set; } = true;
    public bool ShowSongPeek { get; set; } = true;
    /// <summary>Alert when a Claude chat (desktop app or claude.ai in a browser) finishes a response.</summary>
    public bool ClaudeChatAlerts { get; set; } = true;
    /// <summary>Show the time (to the second) in the pill when nothing is playing.</summary>
    public bool ShowIdleClock { get; set; } = true;
    public bool HideInFullscreen { get; set; } = true;

    /// <summary>Preview runs (--preview) never write the user's settings file.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ReadOnly { get; set; }

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NotchForWindows");
    static string FilePath => Path.Combine(Folder, "settings.json");

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), JsonOptions) ?? new Settings();
        }
        catch { }
        return new Settings();
    }

    public void Save()
    {
        if (ReadOnly) return;
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch { }
    }
}

public static class StartupManager
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "NotchForWindows";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(ValueName, $"\"{Environment.ProcessPath}\"");
        else key.DeleteValue(ValueName, false);
    }
}
