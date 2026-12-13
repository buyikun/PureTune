using System.Net.Http;
using System.Net.Http.Headers;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public sealed class LxPlaybackService
{
    public const string KeepQuality = "KeepQuality";
    public const string QualityFirst = "QualityFirst";
    public const string OriginalPlatformFirst = "OriginalPlatformFirst";
    public const string CurrentSourceFirst = "CurrentSourceFirst";
    public static IEnumerable<(string Platform, string Source, string Quality)> BuildAttempts(
        string originalPlatform, IEnumerable<string> platforms, IEnumerable<string> sources,
        string quality, string strategy, bool autoSource, bool autoPlatform)
    {
        var validPlatforms = new[] { "wy", "tx", "kw", "kg", "mg" };
        var ps = new[] { originalPlatform }.Concat(platforms).Where(x => validPlatforms.Contains(x, StringComparer.Ordinal)).Distinct().ToList();
        if (!autoPlatform) ps = [originalPlatform];
        var ss = sources.ToList(); if (!autoSource) ss = ss.Take(1).ToList();
        var qs = strategy == KeepQuality ? new[] { QualityFallback(quality)[0] } : QualityFallback(quality);
        IEnumerable<(string Platform, string Source, string Quality)> sequence = strategy switch
        {
            QualityFirst => from q in qs from p in ps from s in ss select (p,s,q),
            CurrentSourceFirst => from s in ss from p in ps from q in qs select (p,s,q),
            _ => from p in ps from s in ss from q in qs select (p,s,q)
        };
        // Keep the first attempt anchored to the original catalog while retaining
        // each policy's ordering for all remaining candidates.
        var first = (Platform: originalPlatform, Source: ss.FirstOrDefault() ?? "", Quality: qs[0]);
        return sequence.Where(x => x != first).Prepend(first);
    }
    private readonly Func<IReadOnlyList<LxScriptDefinition>> _getScripts;
    private readonly Func<LxScriptDefinition, TrackItem, string, CancellationToken, Task<string>> _resolve;

    public LxPlaybackService(LxScriptStore store)
    {
        _getScripts = () => store.Scripts;
        _resolve = (script, track, quality, ct) => store.GetRuntime(script.Metadata.Id).ResolveAsync(track, quality, ct);
    }

    public LxPlaybackService(IReadOnlyList<LxScriptDefinition> scripts,
        Func<LxScriptDefinition, TrackItem, string, CancellationToken, Task<string>> resolver)
    { _getScripts = () => scripts; _resolve = resolver; }
    public static string[] QualityFallback(string requested) => requested switch
    {
        "128k" => ["128k"],
        "320k" => ["320k", "128k"],
        "flac" => ["flac", "320k", "128k"],
        "flac24bit" => ["flac24bit", "flac", "320k", "128k"],
        _ => ["320k", "128k"]
    };


    private static readonly HttpClient ProbeHttp = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// 解析出的直链先探活：有些音源返回的链接已过期/403/其实是错误页，
    /// 直接拿去播放只会「缓冲失败」。探活不过就当这次解析失败，继续换音源/音质。
    /// 只取 1 字节，超时 8 秒；探活本身网络异常不误杀（返回 true 交给播放器）。
    /// </summary>
    private static async Task<bool> ProbeUrlAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return false;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(8));
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Range = new RangeHeaderValue(0, 0);
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            if (uri.Host.Contains("qq.com", StringComparison.OrdinalIgnoreCase))
                req.Headers.Referrer = new Uri("https://y.qq.com/");
            using var resp = await ProbeHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                DiagnosticLogger.Warn("LXProbe", $"直链探活失败 {(int)resp.StatusCode} {uri.Host}");
                return false;
            }
            var media = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (media.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
                media.Contains("json", StringComparison.OrdinalIgnoreCase) ||
                media.Contains("html", StringComparison.OrdinalIgnoreCase))
            {
                DiagnosticLogger.Warn("LXProbe", $"直链探活非音频 {media} {uri.Host}");
                return false;
            }
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            DiagnosticLogger.Warn("LXProbe", $"直链探活超时 {uri.Host}");
            return false;
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Warn("LXProbe", $"直链探活异常 {uri.Host}: {ex.Message}");
            return false;
        }
    }

    public async Task<(string? Url, string? ActualQuality, string? Error, IReadOnlyList<LxPlaybackAttempt> Attempts)> ResolveAsync(TrackItem track, string quality, CancellationToken ct, string? startAfterScript = null)
    {
        var candidates = _getScripts().Where(x => x.Metadata.Enabled && x.Metadata.Sources.Contains(track.LXSourceId, StringComparer.Ordinal))
            .OrderBy(x => x.Metadata.Order).ToArray();
        if (candidates.Length == 0) return (null, null, "请先在设置中添加洛雪音源", []);
        if (!string.IsNullOrWhiteSpace(startAfterScript) && candidates.Length > 1)
        {
            int index = Array.FindIndex(candidates, x => x.Metadata.Id == startAfterScript);
            if (index >= 0) candidates = candidates.Skip(index + 1).Concat(candidates.Take(index + 1)).ToArray();
        }
        var attempts = new List<LxPlaybackAttempt>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        foreach (var source in candidates)
        {
            foreach (var requested in QualityFallback(quality))
            {
                var declared = source.Metadata.QualitysBySource.TryGetValue(track.LXSourceId, out var bySource)
                    ? bySource : source.Metadata.Qualitys;
                if (!declared.Contains(requested, StringComparer.Ordinal)) continue;
                ct.ThrowIfCancellationRequested();
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) break;
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(remaining < TimeSpan.FromSeconds(20) ? remaining : TimeSpan.FromSeconds(20));
                try
                {
                    var url = await _resolve(source, track, requested, budget.Token).WaitAsync(budget.Token).ConfigureAwait(false);
                    if (!await ProbeUrlAsync(url, ct).ConfigureAwait(false))
                    { attempts.Add(new LxPlaybackAttempt(source.Metadata.Name, null, $"{requested}：直链探活失败")); continue; }
                    attempts.Add(new LxPlaybackAttempt(source.Metadata.Name, url, $"命中音质：{requested}"));
                    return (url, requested, null, attempts);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                { attempts.Add(new LxPlaybackAttempt(source.Metadata.Name, null, "解析超时")); }
                catch (Exception ex)
                { attempts.Add(new LxPlaybackAttempt(source.Metadata.Name, null, $"{requested}：{ex.Message}")); }
            }
            if (DateTime.UtcNow >= deadline) break;
        }
        string detail = attempts.Count == 0 ? "没有音源声明所需音质" : $"已尝试 {attempts.Select(x => x.ScriptName).Distinct().Count()} 个音源";
        return (null, null, $"洛雪音源解析失败（{detail}）", attempts);
    }

    public async Task<(string? Url, string? ActualQuality, string? Error, IReadOnlyList<LxPlaybackAttempt> Attempts, TrackItem? ResolvedTrack)> ResolveStrategyAsync(
        TrackItem original, string quality, string strategy, IEnumerable<string> platformOrder,
        bool autoSource, bool autoPlatform,
        Func<string, string, CancellationToken, Task<TrackItem?>> findMatchingTrack,
        CancellationToken ct)
    {
        var attempts = new List<LxPlaybackAttempt>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        var scripts = _getScripts().Where(s => s.Metadata.Enabled).OrderBy(s => s.Metadata.Order).ToArray();
        var sources = scripts.Select(s => s.Metadata.Id).ToArray();
        var sequence = BuildAttempts(original.LXSourceId, platformOrder, sources, quality, strategy, autoSource, autoPlatform);
        var tracks = new Dictionary<string, TrackItem>(StringComparer.Ordinal) { [original.LXSourceId] = original };
        foreach (var (platform, sourceId, requested) in sequence)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) break;
            if (!tracks.TryGetValue(platform, out var track))
            {
                track = await findMatchingTrack(platform, sourceId, ct).ConfigureAwait(false);
                if (track == null) continue;
                tracks[platform] = track;
            }
            var script = scripts.FirstOrDefault(s => s.Metadata.Id == sourceId && s.Metadata.Sources.Contains(platform, StringComparer.Ordinal));
            if (script == null) continue;
            var declared = script.Metadata.QualitysBySource.TryGetValue(platform, out var bySource) ? bySource : script.Metadata.Qualitys;
            if (!declared.Contains(requested, StringComparer.Ordinal)) continue;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(remaining < TimeSpan.FromSeconds(20) ? remaining : TimeSpan.FromSeconds(20));
            try
            {
                var url = await _resolve(script, track, requested, budget.Token).WaitAsync(budget.Token).ConfigureAwait(false);
                if (!await ProbeUrlAsync(url, ct).ConfigureAwait(false))
                { attempts.Add(new(script.Metadata.Name, null, $"{requested}：直链探活失败")); continue; }
                attempts.Add(new LxPlaybackAttempt(script.Metadata.Name, url, $"命中音质：{requested}"));
                return (url, requested, null, attempts, track);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { attempts.Add(new(script.Metadata.Name, null, "解析超时")); }
            catch (Exception ex) { attempts.Add(new(script.Metadata.Name, null, $"{requested}：{ex.Message}")); }
        }
        return (null, null, "洛雪音源解析失败", attempts, null);
    }
}
