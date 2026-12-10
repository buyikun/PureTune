using System.IO;
using System.Text.Json;

namespace CloudLitePlayer.Services;

public sealed class FavoriteSyncRecord
{
    public string TrackKey { get; set; } = string.Empty;
    public long NeteaseSongId { get; set; }
    public string QqSongMid { get; set; } = string.Empty;
    public long QqSongId { get; set; }
    public bool NeteaseAddedByApp { get; set; }
    public bool QqAddedByApp { get; set; }
    public bool NeteaseLiked { get; set; }
    public bool QqLiked { get; set; }
}

/// <summary>Persists cross-catalog favorite links and whether PureTune created each target favorite.</summary>
public static class FavoriteSyncMapService
{
    private static readonly string MapPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "CloudLitePlayer",
        "favorite_sync_map.json");
    private static readonly object IoLock = new();

    public static List<FavoriteSyncRecord> Load()
    {
        try
        {
            lock (IoLock)
            {
                if (!File.Exists(MapPath)) return [];
                return JsonSerializer.Deserialize<List<FavoriteSyncRecord>>(File.ReadAllText(MapPath)) ?? [];
            }
        }
        catch { return []; }
    }

    public static void Save(IEnumerable<FavoriteSyncRecord> records)
    {
        try
        {
            lock (IoLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(MapPath)!);
                File.WriteAllText(MapPath, JsonSerializer.Serialize(records));
            }
        }
        catch { }
    }
}
