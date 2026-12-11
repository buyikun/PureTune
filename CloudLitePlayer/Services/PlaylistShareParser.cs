using System.Net;
using System.Text.RegularExpressions;

namespace CloudLitePlayer.Services;

public static class PlaylistShareParser
{
    private static readonly Regex UrlPattern = new(@"https?://[^\s]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PlaylistIdPattern = new(@"(?:id=|playlist/|songlist/)(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ExplicitIdPattern = new(@"(?:歌单|playlist)(?:\s*(?:id|ID))?[：:#=\s]+(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static (string Platform, string Id)? Parse(string value)
    {
        var text = WebUtility.HtmlDecode(value).Trim().Trim('"', '\'', '“', '”');
        var urlMatch = UrlPattern.Match(text);
        if (urlMatch.Success) text = urlMatch.Value.TrimEnd('。', '.', '！', '!', ')', '）');
        if (long.TryParse(text, out var rawId) && rawId > 0) return ("网易云", rawId.ToString());
        var explicitId = ExplicitIdPattern.Match(text);
        if (explicitId.Success) return (text.Contains("QQ", StringComparison.OrdinalIgnoreCase) ? "QQ 音乐" : "网易云", explicitId.Groups[1].Value);
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return null;
        var match = PlaylistIdPattern.Match(WebUtility.UrlDecode(uri.ToString()));
        if (!match.Success) return null;
        var isQq = uri.Host.Contains("qq.com", StringComparison.OrdinalIgnoreCase);
        var isWy = uri.Host.Contains("163.com", StringComparison.OrdinalIgnoreCase);
        if (!isQq && !isWy) return null;
        return (isQq ? "QQ 音乐" : "网易云", match.Groups[1].Value);
    }
}
