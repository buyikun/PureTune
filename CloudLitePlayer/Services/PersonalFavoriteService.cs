using CloudLitePlayer.Models;
using System.Text.Json;
using System.IO;

namespace CloudLitePlayer.Services;

public sealed class PersonalFavorite
{
    public required TrackItem Track { get; init; }
    public bool Netease { get; init; }
    public bool QQ { get; init; }
    public string Sources => Netease && QQ ? "网易 / QQ" : Netease ? "网易云" : "QQ 音乐";
    public string Display => $"{Track.Name}  ·  {Track.Artists}  ·  {Sources}";
}

public static class PersonalFavoriteService
{
    private static readonly string CachePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PureTune", "personal-favorites.json");

    public static List<PersonalFavorite> LoadCache()
    {
        try { return JsonSerializer.Deserialize<List<PersonalFavorite>>(File.ReadAllText(CachePath)) ?? []; }
        catch { return []; }
    }

    public static void SaveCache(IEnumerable<PersonalFavorite> favorites)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            File.WriteAllText(CachePath, JsonSerializer.Serialize(favorites));
        }
        catch { }
    }

    public static List<PersonalFavorite> Merge(IEnumerable<TrackItem> netease, IEnumerable<TrackItem> qq)
    {
        var result = new List<PersonalFavorite>();
        foreach (var track in netease) result.Add(new PersonalFavorite { Track = track, Netease = true });
        foreach (var track in qq)
        {
            int match = result.FindIndex(x => PlaybackFallbackService.IsConfidentSameTrack(x.Track, track));
            if (match < 0) result.Add(new PersonalFavorite { Track = track, QQ = true });
            else result[match] = new PersonalFavorite { Track = result[match].Track, Netease = true, QQ = true };
        }
        return result;
    }
}
