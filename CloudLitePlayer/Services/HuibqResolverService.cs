using System.Net.Http;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

/// <summary>
/// Huibq/LX-style music URL resolver. It is deliberately opt-in and carries no embedded credentials:
/// the user supplies the service endpoint and request key locally. The caller must enforce account,
/// VIP and copyright boundaries before invoking it.
/// </summary>
public sealed class HuibqResolverService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(12)
    };

    public async Task<string?> TryGetPlayUrlAsync(
        TrackItem track,
        AudioQuality quality,
        string baseUrl,
        string requestKey,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(requestKey))
            return null;

        string source = !string.IsNullOrWhiteSpace(track.LXSourceId)
            ? track.LXSourceId
            : track.Source == MusicSource.QQ ? "tx" : "wy";
        string id = !string.IsNullOrWhiteSpace(track.LXTrackId)
            ? track.LXTrackId
            : track.Source == MusicSource.QQ
                ? track.ExternalId
                : track.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (string.IsNullOrWhiteSpace(id) || id == "0")
            return null;

        // Huibq source declares 128k/320k only. Keep official quality semantics when the account
        // already has access; the resolver is only a fallback for ordinary non-VIP tracks.
        string lxQuality = quality == AudioQuality.Standard ? "128k" : "320k";
        var uri = new Uri($"{baseUrl.TrimEnd('/')}/url/{source}/{Uri.EscapeDataString(id)}/{lxQuality}");

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("X-Request-Key", requestKey.Trim());
        request.Headers.TryAddWithoutValidation("User-Agent", "PureTune-LX-Resolver/1.0");

        using var response = await Http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            return null;

        var json = await response.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(json))
            return null;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("code", out var codeElement) || codeElement.GetInt32() != 0)
            return null;
        if (!root.TryGetProperty("url", out var urlElement))
            return null;

        var url = urlElement.GetString();
        if (string.IsNullOrWhiteSpace(url) ||
            (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
             !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            return null;

        return url;
    }
}
