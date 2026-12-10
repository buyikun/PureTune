using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public static class DailyRecommendationService
{
    public static DateOnly RecommendationDate(DateTime localNow)
    {
        var effective = localNow.TimeOfDay < TimeSpan.FromHours(6) ? localNow.Date.AddDays(-1) : localNow.Date;
        return DateOnly.FromDateTime(effective);
    }

    public static List<TrackItem> Merge(IReadOnlyList<TrackItem> wy, IReadOnlyList<TrackItem> tx, int limit = 30)
    {
        var merged = new List<TrackItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int i = 0;
        while (merged.Count < limit && (i < wy.Count || i < tx.Count))
        {
            if (i < wy.Count) Add(wy[i]);
            if (merged.Count < limit && i < tx.Count) Add(tx[i]);
            i++;
        }
        return merged;
        void Add(TrackItem track)
        {
            string key = $"{Normalize(track.Name)}|{Normalize(track.Artists)}";
            bool duplicate = merged.Any(existing =>
                Normalize(existing.Name) == Normalize(track.Name) && Normalize(existing.Artists) == Normalize(track.Artists) &&
                Math.Abs(existing.DurationMs - track.DurationMs) <= 3000);
            if (!duplicate && seen.Add(key + "|" + track.CatalogTrackKey)) merged.Add(track);
        }
    }
    private static string Normalize(string value) => string.Concat(value.Where(char.IsLetterOrDigit)).ToLowerInvariant();
}
