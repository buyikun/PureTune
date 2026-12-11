using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public static class PlaybackFallbackService
{
    public static bool IsConfidentSameTrack(TrackItem original, TrackItem candidate)
    {
        static string Normalize(string value) => string.Concat(value.Where(char.IsLetterOrDigit)).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(original.Name) || string.IsNullOrWhiteSpace(original.Artists)
            || Normalize(original.Name) != Normalize(candidate.Name)
            || Normalize(original.Artists) != Normalize(candidate.Artists)) return false;
        return original.DurationMs <= 0 || candidate.DurationMs <= 0
            || Math.Abs(original.DurationMs - candidate.DurationMs) <= 5000;
    }

    public static bool IsTrialUrl(string? url) => !string.IsNullOrWhiteSpace(url)
        && (url.Contains("trial", StringComparison.OrdinalIgnoreCase)
            || url.Contains("30sec", StringComparison.OrdinalIgnoreCase)
            || url.Contains("30-sec", StringComparison.OrdinalIgnoreCase));

    public static bool IsTrialDuration(double streamSeconds, long trackDurationMs) =>
        streamSeconds > 0 && streamSeconds < 60 && trackDurationMs > 90000;
}
