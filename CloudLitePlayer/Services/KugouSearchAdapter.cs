using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

/// <summary>PureTune mapping for Kugou song_search_v2. Adapted from LxMine apps/desktop/desktop/lx/kg.cjs (itself LX Music, Apache-2.0 with additional terms); no playback code.</summary>
public static class KugouSearchAdapter
{
    public static IReadOnlyList<TrackItem> Map(JsonElement root, int limit = 30)
    {
        if (limit <= 0) return [];
        var rows = new List<JsonElement>();
        if (root.TryGetProperty("data", out var data))
        {
            JsonElement info = data.TryGetProperty("lists", out var lists) && lists.ValueKind == JsonValueKind.Array ? lists : data.TryGetProperty("info", out var legacy) ? legacy : default;
            if (info.ValueKind == JsonValueKind.Array)
                foreach (var item in info.EnumerateArray())
                    if (item.TryGetProperty("Grp", out var grp) && grp.ValueKind == JsonValueKind.Array) rows.AddRange(grp.EnumerateArray()); else rows.Add(item);
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var result = new List<TrackItem>();
        foreach (var row in rows)
        {
            var hash = Get(row, "FileHash"); if (string.IsNullOrWhiteSpace(hash)) hash = Get(row, "Hash");
            if (string.IsNullOrWhiteSpace(hash) || !seen.Add(hash)) continue;
            var duration = long.TryParse(Get(row, "Duration"), out var seconds) ? seconds * 1000 : 0;
            result.Add(new TrackItem { LXSourceId = "kg", LXTrackId = hash, ExternalId = hash, Name = Get(row, "SongName"), Artists = Get(row, "SingerName"), Album = Get(row, "AlbumName"), DurationMs = duration, CoverUrl = Get(row, "Image"), MediaMid = First(Get(row, "HQFileHash"), Get(row, "SQFileHash"), Get(row, "FileHash")) });
            if (result.Count >= limit) break;
        }
        return result;
    }
    private static string Get(JsonElement e, string key) => e.TryGetProperty(key, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString() : "";
    private static string First(params string[] values) => values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "";
    public static IReadOnlyDictionary<string, string> QualityHashes(JsonElement row) => new Dictionary<string, string> { ["128k"] = Get(row, "FileHash"), ["320k"] = Get(row, "HQFileHash"), ["flac"] = Get(row, "SQFileHash"), ["flac24bit"] = Get(row, "ResFileHash") }.Where(x => !string.IsNullOrWhiteSpace(x.Value)).ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
}
