using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

/// <summary>PureTune mapping for Kugou song_search_v2. Protocol shape follows the documented LX Music adapter; no playback code.</summary>
public static class KugouSearchAdapter
{
    public static IReadOnlyList<TrackItem> Map(JsonElement root, int limit = 30)
    {
        var rows = new List<JsonElement>();
        if (root.TryGetProperty("data", out var data) && data.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Array)
            foreach (var item in info.EnumerateArray())
                if (item.TryGetProperty("Grp", out var grp) && grp.ValueKind == JsonValueKind.Array) rows.AddRange(grp.EnumerateArray()); else rows.Add(item);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var result = new List<TrackItem>();
        foreach (var row in rows)
        {
            var hash = Get(row, "FileHash"); if (string.IsNullOrWhiteSpace(hash)) hash = Get(row, "Hash");
            if (string.IsNullOrWhiteSpace(hash) || !seen.Add(hash)) continue;
            var duration = long.TryParse(Get(row, "Duration"), out var seconds) ? seconds * 1000 : 0;
            result.Add(new TrackItem { LXSourceId = "kg", LXTrackId = hash, ExternalId = hash, Name = Get(row, "SongName"), Artists = Get(row, "SingerName"), Album = Get(row, "AlbumName"), DurationMs = duration, CoverUrl = Get(row, "Image") });
            if (result.Count >= limit) break;
        }
        return result;
    }
    private static string Get(JsonElement e, string key) => e.TryGetProperty(key, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString() : "";
}
