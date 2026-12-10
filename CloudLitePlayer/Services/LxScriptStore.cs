using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace CloudLitePlayer.Services;

/// <summary>Stores script source and origin only as user-scoped DPAPI ciphertext.</summary>
public sealed class LxScriptStore : IDisposable
{
    private static readonly string DataPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CloudLitePlayer", "lx-sources.dat");
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly List<LxScriptDefinition> _scripts = [];
    private readonly Dictionary<string, LxScriptRuntime> _runtimes = new(StringComparer.Ordinal);
    public IReadOnlyList<LxScriptDefinition> Scripts => _scripts.OrderBy(x => x.Metadata.Order).ToArray();

    public LxScriptStore() => Load();

    public async Task<LxScriptDefinition> ImportUrlAsync(string url, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("音源链接必须是 HTTP 或 HTTPS");
        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > 2_000_000) throw new InvalidOperationException("音源脚本超过 2 MB");
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length > 2_000_000) throw new InvalidOperationException("音源脚本超过 2 MB");
        return Add(Encoding.UTF8.GetString(bytes), url);
    }

    public async Task UpdateAsync(string id, CancellationToken ct = default)
    {
        var old = Find(id);
        if (string.IsNullOrWhiteSpace(old.SourceUrl)) throw new InvalidOperationException("该本地音源没有更新链接");
        if (!Uri.TryCreate(old.SourceUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("保存的更新链接无效");
        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > 2_000_000) throw new InvalidOperationException("音源脚本超过 2 MB");
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length > 2_000_000) throw new InvalidOperationException("音源脚本超过 2 MB");
        var script = System.Text.Encoding.UTF8.GetString(bytes);
        var runtime = new LxScriptRuntime(script, old.Metadata.Name);
        var metadata = runtime.Metadata;
        metadata.Id = old.Metadata.Id; metadata.Enabled = old.Metadata.Enabled; metadata.Order = old.Metadata.Order;
        _runtimes[id].Dispose(); _runtimes[id] = runtime;
        _scripts[_scripts.IndexOf(old)] = new LxScriptDefinition(metadata, script, old.SourceUrl);
        Save();
    }

    public LxScriptDefinition ImportFile(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".js", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("请选择 .js 文件");
        var info = new FileInfo(path);
        if (info.Length > 2_000_000) throw new InvalidOperationException("音源脚本超过 2 MB");
        return Add(File.ReadAllText(path), string.Empty, Path.GetFileNameWithoutExtension(path));
    }

    private LxScriptDefinition Add(string script, string sourceUrl, string? fallbackName = null)
    {
        var runtime = new LxScriptRuntime(script, fallbackName);
        var metadata = runtime.Metadata;
        metadata.Order = _scripts.Count;
        var definition = new LxScriptDefinition(metadata, script, sourceUrl);
        _scripts.Add(definition);
        _runtimes[metadata.Id] = runtime;
        Save();
        return definition;
    }

    public void SetEnabled(string id, bool enabled) { Find(id).Metadata.Enabled = enabled; Save(); }
    public void Remove(string id) { if (_runtimes.Remove(id, out var runtime)) runtime.Dispose(); _scripts.RemoveAll(x => x.Metadata.Id == id); Save(); }
    public LxScriptRuntime GetRuntime(string id) => _runtimes.TryGetValue(id, out var runtime) ? runtime : throw new InvalidOperationException("音源尚未初始化");
    public void Move(string id, int delta)
    {
        var ordered = _scripts.OrderBy(x => x.Metadata.Order).ToList();
        int from = ordered.FindIndex(x => x.Metadata.Id == id), to = Math.Clamp(from + delta, 0, ordered.Count - 1);
        if (from < 0 || from == to) return;
        (ordered[from].Metadata.Order, ordered[to].Metadata.Order) = (ordered[to].Metadata.Order, ordered[from].Metadata.Order);
        Save();
    }
    private LxScriptDefinition Find(string id) => _scripts.FirstOrDefault(x => x.Metadata.Id == id) ?? throw new KeyNotFoundException("音源不存在");

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DataPath)!);
        var raw = JsonSerializer.SerializeToUtf8Bytes(_scripts.Select(x => new ProtectedDefinition(x.Metadata, x.Script, x.SourceUrl)));
        var protectedData = LocalSecretProtector.ProtectBytes(raw);
        File.WriteAllBytes(DataPath, protectedData);
        Array.Clear(raw);
    }
    private void Load()
    {
        if (!File.Exists(DataPath)) return;
        try
        {
            var raw = LocalSecretProtector.UnprotectBytes(File.ReadAllBytes(DataPath));
            var entries = JsonSerializer.Deserialize<ProtectedDefinition[]>(raw) ?? [];
            foreach (var item in entries)
            {
                try { var runtime = new LxScriptRuntime(item.Script, item.Metadata.Name); _scripts.Add(new LxScriptDefinition(item.Metadata, item.Script, item.SourceUrl)); _runtimes[item.Metadata.Id] = runtime; }
                catch (Exception ex) { DiagnosticLogger.Info("LXScript", $"已跳过无法加载的音源：{ex.GetType().Name}"); }
            }
            Array.Clear(raw);
        }
        catch (Exception ex) { DiagnosticLogger.Info("LXScript", $"本地音源数据无法解密或读取：{ex.GetType().Name}"); }
    }
    private sealed record ProtectedDefinition(LxScriptMetadata Metadata, string Script, string SourceUrl);
    public void Dispose() { foreach (var runtime in _runtimes.Values) runtime.Dispose(); _runtimes.Clear(); }
}
