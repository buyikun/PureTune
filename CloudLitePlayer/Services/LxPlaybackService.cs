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
        IEnumerable<(string,string,string)> platformFirst = from p in ps from s in ss from q in qs select (p,s,q);
        IEnumerable<(string,string,string)> qualityFirst = from q in qs from p in ps from s in ss select (p,s,q);
        IEnumerable<(string,string,string)> sourceFirst = from s in ss from p in ps from q in qs select (p,s,q);
        return strategy switch { QualityFirst => qualityFirst, CurrentSourceFirst => sourceFirst, _ => platformFirst };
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
}
