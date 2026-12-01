using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Notch.Services;

public sealed record LyricLine(TimeSpan Time, string Text);

public sealed class Lyrics
{
    public Lyrics(IReadOnlyList<LyricLine> lines, bool synced, bool instrumental)
    {
        Lines = lines;
        Synced = synced;
        Instrumental = instrumental;
    }

    public IReadOnlyList<LyricLine> Lines { get; }
    public bool Synced { get; }
    public bool Instrumental { get; }

    /// <summary>Index of the line playing at <paramref name="position"/>, or -1 before the first line.</summary>
    public int IndexAt(TimeSpan position)
    {
        if (!Synced || Lines.Count == 0) return -1;
        int lo = 0, hi = Lines.Count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (Lines[mid].Time <= position) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return found;
    }
}

/// <summary>
/// Fetches time-synced lyrics from LRCLIB (lrclib.net, free and keyless). Only the track title,
/// artist and duration are sent. Results are cached for the session.
/// </summary>
public sealed class LyricsService
{
    static readonly HttpClient Http = CreateClient();
    readonly Dictionary<string, Lyrics?> _cache = new();

    static HttpClient CreateClient()
    {
        var http = new HttpClient { BaseAddress = new Uri("https://lrclib.net/"), Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NotchForWindows/1.0");
        return http;
    }

    public async Task<Lyrics?> GetAsync(string title, string artist, TimeSpan duration)
    {
        string key = $"{artist}\u0001{title}".ToLowerInvariant();
        if (_cache.TryGetValue(key, out var cached)) return cached;

        Lyrics? result = null;
        try
        {
            // 1) exact title + artist
            result = await SearchAsync($"api/search?track_name={Uri.EscapeDataString(title)}&artist_name={Uri.EscapeDataString(artist)}", duration);

            // 2) cleaned-up title ("Song (Official Video)" -> "Song")
            string clean = Clean(title);
            if (result == null && clean != title && clean.Length > 0)
                result = await SearchAsync($"api/search?track_name={Uri.EscapeDataString(clean)}&artist_name={Uri.EscapeDataString(artist)}", duration);

            // 3) video-style titles: "Artist - Song" with a channel name as the artist
            if (result == null)
            {
                int dash = clean.IndexOf(" - ", StringComparison.Ordinal);
                if (dash > 0)
                {
                    string a = clean[..dash].Trim(), t = clean[(dash + 3)..].Trim();
                    result = await SearchAsync($"api/search?track_name={Uri.EscapeDataString(t)}&artist_name={Uri.EscapeDataString(a)}", duration);
                }
            }

            // 4) free text
            if (result == null)
                result = await SearchAsync($"api/search?q={Uri.EscapeDataString(clean + " " + artist)}", duration);
        }
        catch
        {
            return null; // network trouble: don't cache, try again next time
        }

        _cache[key] = result;
        return result;
    }

    static async Task<Lyrics?> SearchAsync(string url, TimeSpan duration)
    {
        using var response = await Http.GetAsync(url);
        if (!response.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

        JsonElement? best = null;
        double bestScore = double.MaxValue;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            bool synced = item.TryGetProperty("syncedLyrics", out var s) && s.ValueKind == JsonValueKind.String && s.GetString()!.Length > 0;
            bool plain = item.TryGetProperty("plainLyrics", out var p) && p.ValueKind == JsonValueKind.String && p.GetString()!.Length > 0;
            bool instrumental = item.TryGetProperty("instrumental", out var ins) && ins.ValueKind == JsonValueKind.True;
            if (!synced && !plain && !instrumental) continue;

            double d = item.TryGetProperty("duration", out var dur) && dur.ValueKind == JsonValueKind.Number ? dur.GetDouble() : 0;
            double score = duration > TimeSpan.Zero && d > 0 ? Math.Abs(d - duration.TotalSeconds) : 0;
            if (duration > TimeSpan.Zero && d > 0 && score > 15) continue; // different version of the song
            if (!synced) score += 1000; // prefer synced lyrics
            if (score < bestScore)
            {
                bestScore = score;
                best = item.Clone();
            }
        }
        if (best == null) return null;

        var e = best.Value;
        if (e.TryGetProperty("instrumental", out var instr) && instr.ValueKind == JsonValueKind.True)
            return new Lyrics(Array.Empty<LyricLine>(), false, true);
        if (e.TryGetProperty("syncedLyrics", out var syn) && syn.ValueKind == JsonValueKind.String)
        {
            var lines = ParseLrc(syn.GetString()!);
            if (lines.Count > 0) return new Lyrics(lines, true, false);
        }
        if (e.TryGetProperty("plainLyrics", out var pl) && pl.ValueKind == JsonValueKind.String)
        {
            var lines = pl.GetString()!.Split('\n').Select(l => new LyricLine(TimeSpan.Zero, l.Trim())).ToList();
            return new Lyrics(lines, false, false);
        }
        return null;
    }

    static readonly Regex TimeTag = new(@"\[(\d+):(\d+(?:[.:]\d+)?)\]", RegexOptions.Compiled);

    public static List<LyricLine> ParseLrc(string lrc)
    {
        var result = new List<LyricLine>();
        foreach (var raw in lrc.Split('\n'))
        {
            var matches = TimeTag.Matches(raw);
            if (matches.Count == 0) continue;
            string text = raw[(matches[^1].Index + matches[^1].Length)..].Trim();
            if (text.Length == 0) text = "♪"; // instrumental break
            foreach (Match m in matches)
            {
                double min = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                double sec = double.Parse(m.Groups[2].Value.Replace(':', '.'), CultureInfo.InvariantCulture);
                result.Add(new LyricLine(TimeSpan.FromSeconds(min * 60 + sec), text));
            }
        }
        result.Sort((a, b) => a.Time.CompareTo(b.Time));
        return result;
    }

    static readonly Regex Noise = new(@"\s*[\(\[][^\)\]]*[\)\]]", RegexOptions.Compiled);
    static readonly Regex Feat = new(@"\s+(feat\.?|ft\.?|featuring)\s+.*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    static string Clean(string title) => Feat.Replace(Noise.Replace(title, ""), "").Trim();
}
