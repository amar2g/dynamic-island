using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Notch.Services;

/// <summary>
/// Adds or removes the island's hooks in Claude Code's user settings (~/.claude/settings.json).
/// Everything else in that file is left as it was; a backup is written next to it before any change.
/// </summary>
public static class ClaudeHooks
{
    public static string DefaultSettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "settings.json");

    // Claude Code hook event -> what the island does with it.
    static readonly (string HookEvent, string Kind)[] Events =
    {
        ("UserPromptSubmit", "start"), // you sent a prompt: show "working"
        ("Stop", "stop"),              // Claude finished responding
        ("Notification", "notify"),    // Claude needs permission / attention
    };

    // Recognises our own entries (and only those) so uninstall never touches anything else.
    static readonly Regex Ours = new(@"Notch\.exe""?\s+--claude\s+(start|stop|notify)\b", RegexOptions.IgnoreCase);

    public static string CommandFor(string exePath, string kind) => $"\"{exePath.Replace('\\', '/')}\" --claude {kind}";

    public static bool IsInstalled(string? settingsPath = null)
    {
        try
        {
            var root = Load(settingsPath ?? DefaultSettingsPath);
            return root?["hooks"] is JsonObject hooks &&
                   Events.All(e => hooks[e.HookEvent] is JsonArray groups && groups.Any(g => GroupHasOurs(g)));
        }
        catch { return false; }
    }

    public static void Install(string exePath, string? settingsPath = null)
    {
        string path = settingsPath ?? DefaultSettingsPath;
        var root = Load(path) ?? new JsonObject();
        RemoveOurs(root);

        if (root["hooks"] is not JsonObject hooks)
        {
            hooks = new JsonObject();
            root["hooks"] = hooks;
        }
        foreach (var (hookEvent, kind) in Events)
        {
            if (hooks[hookEvent] is not JsonArray groups)
            {
                groups = new JsonArray();
                hooks[hookEvent] = groups;
            }
            groups.Add(new JsonObject
            {
                ["hooks"] = new JsonArray
                {
                    new JsonObject { ["type"] = "command", ["command"] = CommandFor(exePath, kind) },
                },
            });
        }
        Save(path, root);
    }

    public static void Uninstall(string? settingsPath = null)
    {
        string path = settingsPath ?? DefaultSettingsPath;
        if (!File.Exists(path)) return;
        var root = Load(path);
        if (root == null || !RemoveOurs(root)) return;
        Save(path, root);
    }

    static JsonObject? Load(string path)
    {
        if (!File.Exists(path)) return null;
        string text = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
        var node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });
        return node as JsonObject ?? throw new InvalidDataException("Claude settings.json is not a JSON object.");
    }

    static void Save(string path, JsonObject root)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path)) File.Copy(path, path + ".notch-backup", overwrite: true);
        File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            // Keep quotes and paths readable ("..." rather than "..."); this file is hand-edited by people.
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));
    }

    static bool GroupHasOurs(JsonNode? group) =>
        group?["hooks"] is JsonArray list && list.Any(h => h?["command"]?.GetValue<string>() is string c && Ours.IsMatch(c));

    /// <returns>True if anything was removed.</returns>
    static bool RemoveOurs(JsonObject root)
    {
        if (root["hooks"] is not JsonObject hooks) return false;
        bool removed = false;
        foreach (var name in hooks.Select(p => p.Key).ToList())
        {
            if (hooks[name] is not JsonArray groups) continue;
            bool removedInEvent = false;
            for (int g = groups.Count - 1; g >= 0; g--)
            {
                if (groups[g]?["hooks"] is not JsonArray list) continue;
                bool removedHere = false;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i]?["command"]?.GetValue<string>() is string c && Ours.IsMatch(c))
                    {
                        list.RemoveAt(i);
                        removedHere = removedInEvent = removed = true;
                    }
                }
                // Only tidy up containers that we emptied ourselves.
                if (removedHere && list.Count == 0) groups.RemoveAt(g);
            }
            if (removedInEvent && groups.Count == 0) hooks.Remove(name);
        }
        if (removed && hooks.Count == 0) root.Remove("hooks");
        return removed;
    }
}
