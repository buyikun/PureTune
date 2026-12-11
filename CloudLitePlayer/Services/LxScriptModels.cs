namespace CloudLitePlayer.Services;

public sealed class LxScriptMetadata
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "未命名音源";
    public string Description { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string Homepage { get; set; } = string.Empty;
    public string[] Sources { get; set; } = [];
    public string[] Qualitys { get; set; } = [];
    public Dictionary<string, string[]> QualitysBySource { get; set; } = new(StringComparer.Ordinal);
    public string SourcesText => string.Join(", ", Sources);
    public string QualitysText => string.Join(", ", Qualitys);
    public string[] QualitySummaryItems => QualitysBySource.Count == 0
        ? Qualitys
        : Sources.Select(source => $"{source.ToUpperInvariant()} · {string.Join(" / ", QualitysBySource.GetValueOrDefault(source) ?? [])}").ToArray();
    public bool Enabled { get; set; } = true;
    public int Order { get; set; }
}

public sealed record LxScriptDefinition(LxScriptMetadata Metadata, string Script, string SourceUrl);
public sealed record LxPlaybackAttempt(string ScriptName, string? Url, string? Error);
