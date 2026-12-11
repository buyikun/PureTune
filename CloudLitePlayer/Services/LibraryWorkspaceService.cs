using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.IO;
using System.Net.Http;
using System.Net;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public sealed class LocalAudioEntry
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public string Artist { get; set; } = "本地文件";
    public long DurationMs { get; set; }
    public DateTime AddedAt { get; set; } = DateTime.Now;
    public string Display => $"{Name}  ·  {Artist}  ·  {System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(Path))}";
}

public sealed class DownloadEntry : INotifyPropertyChanged
{
    private string _state = "已完成";
    private long _bytes;
    private long _totalBytes;
    public string TrackName { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Source { get; set; } = "";
    public string LXSourceId { get; set; } = "";
    public string LXTrackId { get; set; } = "";
    public string ExternalId { get; set; } = "";
    public long ExternalSongId { get; set; }
    public string MediaMid { get; set; } = "";
    public string ExternalAlbumId { get; set; } = "";
    public long TrackId { get; set; }
    public long DurationMs { get; set; }
    public string FilePath { get; set; } = "";
    public string State { get => _state; set { _state = value; OnChanged(); OnChanged(nameof(Display)); } }
    public long Bytes { get => _bytes; set { _bytes = value; OnChanged(); OnChanged(nameof(Display)); } }
    public long TotalBytes { get => _totalBytes; set { _totalBytes = value; OnChanged(); OnChanged(nameof(Display)); } }
    public string Url { get; set; } = "";
    public DateTime AddedAt { get; set; } = DateTime.Now;
    public string Display => TrackName + "  ·  " + Artist + "  ·  " + State + "  ·  " + (TotalBytes > 0 ? (Bytes * 100 / TotalBytes) + "%" : Math.Max(1, Bytes / 1024 / 1024) + " MB");
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

public sealed class SavedPlaylistEntry
{
    public string Name { get; set; } = "";
    public List<TrackItem> Tracks { get; set; } = [];
    public string Display => $"{Name}  ·  {Tracks.Count} 首";
}

public sealed class LibraryWorkspaceService
{
    private static readonly string BaseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PureTune");
    private static readonly string LocalIndex = Path.Combine(BaseDir, "local-library.json");
    private static readonly string DownloadIndex = Path.Combine(BaseDir, "downloads.json");
    private static readonly string PlaylistsDir = Path.Combine(BaseDir, "playlists");
    private static readonly string RemoteIndex = "PureTune/library-index.json";
    private static readonly HttpClient Http = new(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All });
    private readonly Dictionary<DownloadEntry, CancellationTokenSource> _downloadTokens = new();
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".flac", ".wav", ".m4a", ".aac", ".ogg", ".opus", ".wma" };

    public ObservableCollection<LocalAudioEntry> LocalTracks { get; } = [];
    public ObservableCollection<DownloadEntry> Downloads { get; } = [];
    public IReadOnlyList<SavedPlaylistEntry> ImportedPlaylists => LoadImportedPlaylists();

    public LibraryWorkspaceService()
    {
        Load(LocalIndex, LocalTracks);
        Load(DownloadIndex, Downloads);
        LocalTracks.Remove(x => !File.Exists(x.Path));
        Downloads.Remove(x => !File.Exists(x.FilePath));
    }

    public int Scan(IEnumerable<string> roots)
    {
        var known = LocalTracks.Select(x => x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int added = 0;
        foreach (var root in roots.Where(Directory.Exists))
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories).ToArray(); }
            catch (Exception) { continue; }
            foreach (var file in files)
            {
                if (!AudioExtensions.Contains(Path.GetExtension(file)) || !known.Add(file)) continue;
                LocalTracks.Add(new LocalAudioEntry { Path = file, Name = Path.GetFileNameWithoutExtension(file) });
                added++;
            }
        }
        Save(LocalIndex, LocalTracks);
        return added;
    }

    public void AddLocalFile(string file)
    {
        if (!File.Exists(file) || !AudioExtensions.Contains(Path.GetExtension(file))) return;
        if (LocalTracks.Any(x => string.Equals(x.Path, file, StringComparison.OrdinalIgnoreCase))) return;
        LocalTracks.Add(new LocalAudioEntry { Path = file, Name = Path.GetFileNameWithoutExtension(file) });
        Save(LocalIndex, LocalTracks);
    }

    public void RemoveLocal(LocalAudioEntry item, bool deleteFile)
    {
        LocalTracks.Remove(item);
        if (deleteFile && File.Exists(item.Path)) File.Delete(item.Path);
        Save(LocalIndex, LocalTracks);
    }

    public async Task<DownloadEntry> StartDownloadAsync(TrackItem track, string url, DownloadEntry? entry = null, IProgress<long>? progress = null)
    {
        entry ??= new DownloadEntry { TrackName = track.Name, Artist = track.Artists, Source = track.SourceName, LXSourceId = track.LXSourceId, LXTrackId = track.LXTrackId, ExternalId = track.ExternalId, ExternalSongId = track.ExternalSongId, MediaMid = track.MediaMid, ExternalAlbumId = track.ExternalAlbumId, TrackId = track.Id, DurationMs = track.DurationMs, Url = url };
        if (!string.IsNullOrEmpty(entry.Url) && !string.Equals(entry.Url, url, StringComparison.Ordinal) && !string.IsNullOrEmpty(entry.FilePath) && File.Exists(entry.FilePath + ".partial")) File.Delete(entry.FilePath + ".partial");
        entry.Url = url; entry.State = "下载中"; UpsertDownload(entry);
        var cts = new CancellationTokenSource(); _downloadTokens[entry] = cts;
        try { return await DownloadAsync(track, url, entry, progress, cts.Token); }
        catch (OperationCanceledException)
        {
            entry.State = "已暂停"; entry.Bytes = File.Exists(entry.FilePath + ".partial") ? new FileInfo(entry.FilePath + ".partial").Length : entry.Bytes; UpsertDownload(entry); throw;
        }
        catch { entry.State = "失败"; UpsertDownload(entry); throw; }
        finally { _downloadTokens.Remove(entry); cts.Dispose(); }
    }

    public bool PauseDownload(DownloadEntry entry)
    {
        if (!_downloadTokens.TryGetValue(entry, out var cts)) return false;
        cts.Cancel(); return true;
    }

    public async Task<DownloadEntry> DownloadAsync(TrackItem track, string url, DownloadEntry? resume = null, IProgress<long>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.Combine(BaseDir, "Downloads"));
        var safeName = string.Join("_", $"{track.Name} - {track.Artists}".Split(Path.GetInvalidFileNameChars()));
        var extension = Path.GetExtension(new Uri(url).AbsolutePath).ToLowerInvariant();
        if (!AudioExtensions.Contains(extension)) extension = ".audio";
        var target = resume?.FilePath ?? Path.Combine(BaseDir, "Downloads", safeName + extension);
        var temp = target + ".partial";
        if (resume != null) resume.FilePath = target;
        var offset = File.Exists(temp) ? new FileInfo(temp).Length : 0;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (offset > 0) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(offset, null);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (offset > 0 && response.StatusCode != HttpStatusCode.PartialContent)
        {
            offset = 0;
            if (File.Exists(temp)) File.Delete(temp);
        }
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentRange?.Length ?? (response.Content.Headers.ContentLength ?? 0) + offset;
        if (resume != null) resume.TotalBytes = total;
        try
        {
            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = new FileStream(temp, offset > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
            {
                var buffer = new byte[65536]; long written = offset; int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0) { await output.WriteAsync(buffer.AsMemory(0, read), ct); written += read; progress?.Report(written); }
            }
            File.Move(temp, target, true);
            var entry = resume ?? new DownloadEntry { TrackName = track.Name, Artist = track.Artists, Source = track.SourceName, FilePath = target };
            entry.Bytes = new FileInfo(target).Length; entry.TotalBytes = total; entry.State = "已完成"; entry.Url = url;
            entry.State = "已完成"; UpsertDownload(entry); AddLocalFile(target); return entry;
        }
        catch (OperationCanceledException) { var entry = resume ?? new DownloadEntry { TrackName = track.Name, Artist = track.Artists, Source = track.SourceName, FilePath = target }; entry.Bytes = File.Exists(temp) ? new FileInfo(temp).Length : 0; entry.TotalBytes = total; entry.Url = url; entry.State = "已暂停"; UpsertDownload(entry); throw; }
        catch { var entry = resume ?? new DownloadEntry { TrackName = track.Name, Artist = track.Artists, Source = track.SourceName, FilePath = target }; entry.Bytes = File.Exists(temp) ? new FileInfo(temp).Length : 0; entry.TotalBytes = total; entry.Url = url; entry.State = "失败"; UpsertDownload(entry); throw; }
    }

    public async Task<DownloadEntry> RetryDownloadAsync(DownloadEntry entry, IProgress<long>? progress = null, CancellationToken ct = default)
    {
        var track = new TrackItem { Id = entry.TrackId, Name = entry.TrackName, Artists = entry.Artist, LXSourceId = entry.LXSourceId, LXTrackId = entry.LXTrackId, ExternalId = entry.ExternalId, ExternalSongId = entry.ExternalSongId, MediaMid = entry.MediaMid, ExternalAlbumId = entry.ExternalAlbumId, DurationMs = entry.DurationMs };
        return await StartDownloadAsync(track, entry.Url, entry, progress);
    }

    public void UpsertDownload(DownloadEntry entry)
    {
        Downloads.Remove(entry); Downloads.Insert(0, entry); Save(DownloadIndex, Downloads);
    }

    public async Task SyncWebDavAsync(Uri endpoint, string username, string password, CancellationToken ct = default)
    {
        using var client = new HttpClient(new HttpClientHandler { Credentials = new NetworkCredential(username, password) });
        var requestUri = new Uri(endpoint.ToString().TrimEnd('/') + "/" + RemoteIndex);
        using (var mkcol = new HttpRequestMessage(new HttpMethod("MKCOL"), new Uri(endpoint.ToString().TrimEnd('/') + "/PureTune")))
        using (var made = await client.SendAsync(mkcol, ct))
        {
            if (made.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.MethodNotAllowed or HttpStatusCode.Conflict)) made.EnsureSuccessStatusCode();
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        using var response = await client.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            using var put = new HttpRequestMessage(HttpMethod.Put, requestUri) { Content = new StringContent(JsonSerializer.Serialize(new { updatedAt = DateTime.UtcNow, playlists = LoadImportedPlaylists() })) };
            using var saved = await client.SendAsync(put, ct); saved.EnsureSuccessStatusCode(); return;
        }
        response.EnsureSuccessStatusCode();
        var remote = JsonSerializer.Deserialize<RemoteLibraryIndex>(await response.Content.ReadAsStringAsync(ct)) ?? new();
        var merged = LoadImportedPlaylists().Concat(remote.Playlists).GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.Last()).ToList();
        foreach (var playlist in merged) SaveImportedPlaylist(playlist.Name, playlist.Tracks);
        using var upload = new HttpRequestMessage(HttpMethod.Put, requestUri) { Content = new StringContent(JsonSerializer.Serialize(new RemoteLibraryIndex { UpdatedAt = DateTime.UtcNow, Playlists = merged })) };
        using var uploaded = await client.SendAsync(upload, ct); uploaded.EnsureSuccessStatusCode();
    }

    private sealed class RemoteLibraryIndex { public DateTime UpdatedAt { get; set; } public List<SavedPlaylistEntry> Playlists { get; set; } = []; }

    public static (string Platform, string Id)? ParsePlaylistReference(string value) => PlaylistShareParser.Parse(value);

    public static void SaveImportedPlaylist(string name, IEnumerable<TrackItem> tracks)
    {
        Directory.CreateDirectory(PlaylistsDir);
        var safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var unique = tracks.GroupBy(x => x.CatalogTrackKey, StringComparer.Ordinal).Select(x => x.First()).ToList();
        File.WriteAllText(Path.Combine(PlaylistsDir, safe + ".json"), JsonSerializer.Serialize(new SavedPlaylistEntry { Name = name, Tracks = unique }));
    }

    public static List<SavedPlaylistEntry> LoadImportedPlaylists()
    {
        try { return Directory.Exists(PlaylistsDir) ? Directory.EnumerateFiles(PlaylistsDir, "*.json").Select(path => JsonSerializer.Deserialize<SavedPlaylistEntry>(File.ReadAllText(path))).Where(x => x != null).Cast<SavedPlaylistEntry>().ToList() : []; }
        catch { return []; }
    }

    private static void Load<T>(string path, ObservableCollection<T> target)
    {
        try { if (File.Exists(path)) foreach (var item in JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path)) ?? []) target.Add(item); } catch { }
    }
    private static void Save<T>(string path, IEnumerable<T> items)
    {
        Directory.CreateDirectory(BaseDir); File.WriteAllText(path, JsonSerializer.Serialize(items));
    }
}

internal static class CollectionExtensions
{
    public static void Remove<T>(this ObservableCollection<T> values, Predicate<T> predicate)
    {
        foreach (var item in values.Where(x => predicate(x)).ToArray()) values.Remove(item);
    }
}
