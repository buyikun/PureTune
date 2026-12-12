using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;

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
        if (!new[] { ".js", ".txt" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) throw new InvalidOperationException("请选择 .js 或 .txt 文件");
        var info = new FileInfo(path);
        if (info.Length > 2_000_000) throw new InvalidOperationException("音源脚本超过 2 MB");
        return Add(File.ReadAllText(path), string.Empty, Path.GetFileNameWithoutExtension(path));
    }

    public sealed record BatchImportItem(string Path, bool Imported, bool Duplicate, string? Error, LxScriptDefinition? Definition);
    public IReadOnlyList<BatchImportItem> ImportFiles(IEnumerable<string> paths)
    {
        var results = new List<BatchImportItem>();
        var hashes = new HashSet<string>(_scripts.Select(x => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(x.Script)))), StringComparer.OrdinalIgnoreCase);
        var added = false;
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) throw new FileNotFoundException("文件不存在");
                if (info.Length > 2_000_000) throw new InvalidOperationException("音源脚本超过 2 MB");
                if (!new[] { ".js", ".txt" }.Contains(info.Extension, StringComparer.OrdinalIgnoreCase)) throw new InvalidOperationException("请选择 .js 或 .txt 文件");
                var script = File.ReadAllText(path);
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(script)));
                if (!hashes.Add(hash)) { results.Add(new(path, false, true, "内容重复，已跳过", null)); continue; }
                // Runtime construction validates required LX metadata and the inited handshake before this file can enter the store.
                var definition = Add(script, string.Empty, info.Name[..^info.Extension.Length], save: false);
                added = true; results.Add(new(path, true, false, null, definition));
            }
            catch (Exception ex) { results.Add(new(path, false, false, ex.Message, null)); }
        }
        if (added) Save();
        return results;
    }

    private LxScriptDefinition Add(string script, string sourceUrl, string? fallbackName = null, bool save = true)
    {
        var runtime = new LxScriptRuntime(script, fallbackName);
        var metadata = runtime.Metadata;
        metadata.Order = _scripts.Count;
        var definition = new LxScriptDefinition(metadata, script, sourceUrl);
        _scripts.Add(definition);
        _runtimes[metadata.Id] = runtime;
        if (save) Save();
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
                try
                {
                    var runtime = new LxScriptRuntime(item.Script, item.Metadata.Name);
                    // 用脚本头重新解析的名称/版本刷新旧存档（早期版本存的是「未命名音源」）
                    if (!string.IsNullOrWhiteSpace(runtime.Metadata.Name) && runtime.Metadata.Name != "未命名音源") item.Metadata.Name = runtime.Metadata.Name;
                    if (!string.IsNullOrWhiteSpace(runtime.Metadata.Version)) item.Metadata.Version = runtime.Metadata.Version;
                    if (!string.IsNullOrWhiteSpace(runtime.Metadata.Author)) item.Metadata.Author = runtime.Metadata.Author;
                    _scripts.Add(new LxScriptDefinition(item.Metadata, item.Script, item.SourceUrl));
                    _runtimes[item.Metadata.Id] = runtime;
                }
                catch (Exception ex) { DiagnosticLogger.Info("LXScript", $"已跳过无法加载的音源：{ex.GetType().Name}"); }
            }
            Array.Clear(raw);
        }
        catch (Exception ex) { DiagnosticLogger.Info("LXScript", $"本地音源数据无法解密或读取：{ex.GetType().Name}"); }
    }
    private sealed record ProtectedDefinition(LxScriptMetadata Metadata, string Script, string SourceUrl);
    public void Dispose() { foreach (var runtime in _runtimes.Values) runtime.Dispose(); _runtimes.Clear(); }
}
