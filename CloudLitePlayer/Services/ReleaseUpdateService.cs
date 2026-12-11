using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace CloudLitePlayer.Services;

public sealed record ReleaseUpdateInfo(string CurrentVersion, string LatestVersion, string? DownloadUrl, string ReleaseUrl)
{
    public bool IsUpdateAvailable => CompareVersions(LatestVersion, CurrentVersion) > 0;

    private static int CompareVersions(string left, string right)
    {
        static Version Parse(string value)
        {
            var clean = value.Trim().TrimStart('v', 'V').Split('-', '+')[0];
            return Version.TryParse(clean, out var version) ? version : new Version(0, 0);
        }
        return Parse(left).CompareTo(Parse(right));
    }
}

public sealed class ReleaseUpdateService
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(20) };
    private const string ApiUrl = "https://api.github.com/repos/buyikun/PureTune/releases/latest";

    public string CurrentVersion => Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "0.0.0";

    public async Task<ReleaseUpdateInfo> CheckLatestAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ApiUrl);
        request.Headers.UserAgent.ParseAdd("PureTune-UpdateCheck/1.0");
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = json.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? "v0.0.0";
        var releaseUrl = root.GetProperty("html_url").GetString() ?? "https://github.com/buyikun/PureTune/releases";
        string? download = null;
        if (root.TryGetProperty("assets", out var assets))
        {
            download = assets.EnumerateArray()
                .Select(a => a.TryGetProperty("browser_download_url", out var url) ? url.GetString() : null)
                .FirstOrDefault(url => url is not null && url.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        }
        return new ReleaseUpdateInfo(CurrentVersion, tag.TrimStart('v', 'V'), download, releaseUrl);
    }
}
