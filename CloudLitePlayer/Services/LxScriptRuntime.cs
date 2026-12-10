using System.Security.Cryptography;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CloudLitePlayer.Models;
using Jint;

namespace CloudLitePlayer.Services;

/// <summary>Runs user LX scripts in isolated, constrained Jint engines. CLR interop is never enabled.</summary>
public sealed class LxScriptRuntime : IDisposable
{
    private static readonly HashSet<string> ValidSources = new(["kw", "kg", "tx", "wy", "mg", "local"], StringComparer.Ordinal);
    private static readonly HashSet<string> ValidQualities = new(["128k", "320k", "flac", "flac24bit"], StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Engine _engine;
    private readonly TaskCompletionSource<(string Action, string Payload)> _events = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public LxScriptMetadata Metadata { get; }

    public LxScriptRuntime(string script, string? fallbackName = null)
    {
        _engine = new Engine(options => options.LimitMemory(32_000_000).MaxStatements(500_000).TimeoutInterval(TimeSpan.FromSeconds(5)));
        _engine.SetValue("__lxSend", new Action<string, string>((action, payload) =>
        {
            if (action is "inited" or "updateAlert") _events.TrySetResult((action, payload));
        }));
        _engine.Execute(HostBootstrap);
        _engine.Execute(script);
        if (!_events.Task.IsCompletedSuccessfully)
            throw new InvalidDataException("音源脚本未发送 inited 初始化声明");
        var (eventName, json) = _events.Task.Result;
        if (eventName != "inited") throw new InvalidDataException("音源脚本未发送 inited 初始化声明");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var sources = ReadStringArray(root, "sources").Where(ValidSources.Contains).Distinct(StringComparer.Ordinal).ToArray();
        var qualitys = ReadStringArray(root, "qualitys").Where(ValidQualities.Contains).Distinct(StringComparer.Ordinal).ToArray();
        if (sources.Length == 0 || qualitys.Length == 0) throw new InvalidDataException("音源 inited 声明没有有效平台或音质");
        Metadata = new LxScriptMetadata
        {
            Name = ReadString(root, "name", fallbackName ?? "未命名音源"),
            Description = ReadString(root, "description", ""), Version = ReadString(root, "version", ""),
            Author = ReadString(root, "author", ""), Homepage = ReadString(root, "homepage", ""),
            Sources = sources, Qualitys = qualitys
        };
    }

    public async Task<string> ResolveAsync(TrackItem track, string quality, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var info = BuildMusicInfo(track, quality);
            _engine.SetValue("__lxPlay", new Func<string, string, string>((source, serialized) =>
            {
                var arg = JsonSerializer.Serialize(serialized);
                _engine.Execute($"globalThis.__playResult = (async()=>{{ const f=globalThis.lx.__handler; if(!f) throw new Error('脚本未注册 request 处理器'); return await f({JsonSerializer.Serialize(source)}, 'musicUrl', {{type:{JsonSerializer.Serialize(quality)}, musicInfo:JSON.parse({arg})}}); }})();");
                var result = _engine.GetValue("__playResult");
                return result.ToString();
            }));
            _engine.SetValue("__trackInfo", JsonSerializer.Serialize(info));
            _engine.Execute("globalThis.__playResult = (async()=>{ const f=globalThis.lx.__handler; if(!f) throw new Error('脚本未注册 request 处理器'); return await f(" + JsonSerializer.Serialize(track.LXSourceId) + ", 'musicUrl', {type:" + JsonSerializer.Serialize(quality) + ", musicInfo:JSON.parse(__trackInfo)}); })();");
            var value = await _engine.GetValue("__playResult").UnwrapIfPromiseAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            var url = value.ToString();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                throw new InvalidDataException("脚本未返回有效 HTTP(S) 播放地址");
            return url;
        }
        finally { _gate.Release(); }
    }

    private static object BuildMusicInfo(TrackItem t, string quality) => new
    {
        id = t.LXTrackId, songmid = t.LXSourceId == "tx" ? t.LXTrackId : t.ExternalId,
        hash = t.LXSourceId == "kg" ? t.LXTrackId : "", strMediaMid = t.MediaMid,
        copyrightId = t.LXSourceId == "mg" ? t.LXTrackId : "", songId = t.LXTrackId,
        rid = t.LXSourceId == "kw" ? t.LXTrackId : "", musicId = t.LXTrackId,
        name = t.Name, singer = t.Artists, albumName = t.Album, albumId = t.AlbumId,
        img = t.CoverUrl, interval = TimeSpan.FromMilliseconds(t.DurationMs).ToString(@"mm\:ss"), source = t.LXSourceId,
        types = new[] { new { type = quality, size = "" } },
        _types = new Dictionary<string, object> { [quality] = new { size = "" } },
        typeUrl = new Dictionary<string, string>(),
        meta = new { songId = t.LXTrackId, albumName = t.Album, albumId = t.AlbumId, picUrl = t.CoverUrl,
            hash = t.LXSourceId == "kg" ? t.LXTrackId : "", strMediaMid = t.MediaMid }
    };

    private const string HostBootstrap = """
        (()=>{
          const handlers = new Map();
          const send = (name,data)=>{ if(name==='inited') __lxSend(name, JSON.stringify(data||{})); return Promise.resolve(); };
          const lx = { EVENT_NAMES:{request:'request',inited:'inited',updateAlert:'updateAlert'}, version:'2.0.0', env:'desktop',
            currentScriptInfo:{name:'',description:'',version:'',author:'',homepage:'',rawScript:''},
            request:(url,options,callback)=>{ if(callback) callback(new Error('lx.request 尚未初始化')); return ()=>{}; },
            on:(name,handler)=>{ if(name==='request'){ lx.__handler=handler; return Promise.resolve(); } return Promise.resolve(); },
            send, utils:{crypto:{md5:s=>'', aesEncrypt:(b,m,k,i)=>b, rsaEncrypt:(b,k)=>b, randomBytes:n=>new Uint8Array(n)},
              buffer:{from:(v,e)=>new Uint8Array(typeof v==='string'?new TextEncoder().encode(v):v),bufToString:(v,e)=>new TextDecoder().decode(v)},
              zlib:{inflate:async b=>b,deflate:async b=>b}} };
          globalThis.lx=lx; globalThis.window={lx};
          globalThis.Buffer={from:(v,e)=>lx.utils.buffer.from(v,e),alloc:n=>new Uint8Array(n),concat:a=>{let n=a.reduce((s,b)=>s+b.length,0),o=new Uint8Array(n),p=0;for(const b of a){o.set(b,p);p+=b.length}return o},isBuffer:v=>v instanceof Uint8Array};
          globalThis.setTimeout=(fn,ms)=>globalThis.__setTimeout(fn,ms); globalThis.clearTimeout=id=>globalThis.__clearTimeout(id);
          globalThis.console={log:(...a)=>{},info:(...a)=>{},warn:(...a)=>{},error:(...a)=>{}};
        })();
        """;

    private static string[] ReadStringArray(JsonElement root, string property) => root.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.Array
        ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").ToArray() : [];
    private static string ReadString(JsonElement root, string property, string fallback) => root.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;
    public void Dispose() { _gate.Dispose(); }
}
