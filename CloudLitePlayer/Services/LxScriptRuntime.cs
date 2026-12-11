using System.Security.Cryptography;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Globalization;
using System.IO.Compression;
using CloudLitePlayer.Models;
using Jint;

namespace CloudLitePlayer.Services;

/// <summary>Runs user LX scripts in isolated, constrained Jint engines. CLR interop is never enabled.</summary>
public sealed class LxScriptRuntime : IDisposable
{
    private static readonly HashSet<string> ValidSources = new(["kw", "kg", "tx", "wy", "mg"], StringComparer.Ordinal);
    private static readonly HashSet<string> ValidQualities = new(["128k", "320k", "flac", "flac24bit"], StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Engine _engine;
    private readonly HttpClient _http = new(new HttpClientHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Dictionary<string, CancellationTokenSource> _requests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _timers = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource<(string Action, string Payload)> _events = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public LxScriptMetadata Metadata { get; }

    public LxScriptRuntime(string script, string? fallbackName = null)
    {
        _engine = new Engine(options => options.LimitMemory(32_000_000).MaxStatements(2_500_000).TimeoutInterval(TimeSpan.FromSeconds(25)));
        _engine.SetValue("__lxSend", new Action<string, string>((action, payload) =>
        {
            if (action is "inited" or "updateAlert") _events.TrySetResult((action, payload));
        }));
        _engine.SetValue("__lxRequest", new Func<string, string, string, Task<string>>(SendRequestAsync));
        _engine.SetValue("__lxCancelRequest", new Action<string>(id => { lock (_requests) if (_requests.TryGetValue(id, out var cts)) cts.Cancel(); }));
        _engine.SetValue("__lxDelay", new Func<string, int, Task>(DelayAsync));
        _engine.SetValue("__lxClearTimer", new Action<string>(id => { lock (_timers) if (_timers.TryGetValue(id, out var cts)) cts.Cancel(); }));
        _engine.SetValue("__lxLog", new Action<string>(level => DiagnosticLogger.Info("LXScript", $"Script console.{level}")));
        _engine.SetValue("__lxMd5", new Func<string, string>(s => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant()));
        _engine.SetValue("__lxBase64Encode", new Func<string, string>(s => Convert.ToBase64String(Encoding.Latin1.GetBytes(s))));
        _engine.SetValue("__lxBase64Decode", new Func<string, string>(s => Encoding.Latin1.GetString(Convert.FromBase64String(s))));
        _engine.SetValue("__lxRandom", new Func<int, string>(n => Convert.ToBase64String(RandomNumberGenerator.GetBytes(Math.Clamp(n, 0, 4096)))));
        _engine.SetValue("__lxAes", new Func<string, string, string, string, string>(AesEncrypt));
        _engine.SetValue("__lxRsa", new Func<string, string, string>(RsaEncrypt));
        _engine.SetValue("__lxZlib", new Func<string, bool, string>(ZlibTransform));
        _engine.Execute(HostBootstrap);
        _engine.Execute(script);
        if (!_events.Task.IsCompletedSuccessfully)
            throw new InvalidDataException("音源脚本未发送 inited 初始化声明");
        var (eventName, json) = _events.Task.Result;
        if (eventName != "inited") throw new InvalidDataException("音源脚本未发送 inited 初始化声明");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var sources = new List<string>();
        var qualitysBySource = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (root.TryGetProperty("sources", out var declaredSources) && declaredSources.ValueKind == JsonValueKind.Object)
        {
            foreach (var platform in declaredSources.EnumerateObject())
            {
                if (!ValidSources.Contains(platform.Name) || platform.Value.ValueKind != JsonValueKind.Object) continue;
                var actions = ReadStringArray(platform.Value, "actions");
                var qualities = ReadStringArray(platform.Value, "qualitys").Where(ValidQualities.Contains).Distinct(StringComparer.Ordinal).ToArray();
                if (!actions.Contains("musicUrl", StringComparer.Ordinal) || qualities.Length == 0) continue;
                sources.Add(platform.Name);
                qualitysBySource[platform.Name] = qualities;
            }
        }
        else
        {
            sources.AddRange(ReadStringArray(root, "sources").Where(ValidSources.Contains).Distinct(StringComparer.Ordinal));
            var legacyQualities = ReadStringArray(root, "qualitys").Where(ValidQualities.Contains).Distinct(StringComparer.Ordinal).ToArray();
            foreach (var source in sources) qualitysBySource[source] = legacyQualities;
        }
        var qualitys = ValidSources.Order(StringComparer.Ordinal)
            .SelectMany(source => qualitysBySource.TryGetValue(source, out var declared) ? declared : [])
            .Distinct(StringComparer.Ordinal).ToArray();
        if (sources.Count == 0 || qualitys.Length == 0) throw new InvalidDataException("音源 inited 声明没有有效平台或音质");
        var header = ReadHeaderMetadata(script);
        Metadata = new LxScriptMetadata
        {
            Name = ReadString(root, "name", header.GetValueOrDefault("name", fallbackName ?? "未命名音源")),
            Description = ReadString(root, "description", header.GetValueOrDefault("description", "")),
            Version = ReadString(root, "version", header.GetValueOrDefault("version", "")),
            Author = ReadString(root, "author", header.GetValueOrDefault("author", "")),
            Homepage = ReadString(root, "homepage", header.GetValueOrDefault("homepage", "")),
            Sources = sources.ToArray(), Qualitys = qualitys,
            QualitysBySource = qualitysBySource
        };
    }

    public async Task<string> ResolveAsync(TrackItem track, string quality, CancellationToken ct)
    {
        if (!Metadata.Sources.Contains(track.LXSourceId, StringComparer.Ordinal))
            throw new InvalidOperationException($"音源未声明平台 {track.LXSourceId}");
        if (Metadata.QualitysBySource.TryGetValue(track.LXSourceId, out var declaredQualities) && !declaredQualities.Contains(quality, StringComparer.Ordinal))
            throw new InvalidOperationException($"音源未声明 {track.LXSourceId} 平台的 {quality} 音质");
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
            var value = await _engine.EvaluateAsync("(async()=>{ const f=globalThis.lx.__handler; if(!f) throw new Error('脚本未注册 request 处理器'); try { return await f({source:" + JsonSerializer.Serialize(track.LXSourceId) + ", action:'musicUrl', info:{type:" + JsonSerializer.Serialize(quality) + ", quality:" + JsonSerializer.Serialize(quality) + ", musicInfo:JSON.parse(__trackInfo)}}); } catch(e) { throw new Error(e && e.message ? e.message : String(e)); } })()", cancellationToken: ct).WaitAsync(TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);
            var url = value.ToString();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                throw new InvalidDataException("脚本未返回有效 HTTP(S) 播放地址");
            return url;
        }
        finally { _gate.Release(); }
    }

    private static object BuildMusicInfo(TrackItem t, string quality)
    {
        if (t.LXSourceId == "tx")
        {
            // 与 lxserver / LX 移动端一致的 tx songInfo 形状：songId 为数字 id，
            // albumId 为专辑 mid，不带桌面版 id/meta 混杂字段（聚合脚本按此形状取 ID）。
            return new
            {
                singer = t.Artists,
                name = t.Name,
                albumName = t.Album,
                albumId = t.ExternalAlbumId,
                source = "tx",
                interval = TimeSpan.FromMilliseconds(t.DurationMs).ToString(@"mm\:ss"),
                songId = t.ExternalSongId > 0 ? t.ExternalSongId : (t.Id < 0 ? -t.Id : t.Id),
                albumMid = t.ExternalAlbumId,
                strMediaMid = t.MediaMid,
                songmid = t.LXTrackId,
                img = t.CoverUrl,
                types = new[] { new { type = quality, size = "" } },
                _types = new Dictionary<string, object> { [quality] = new { size = "" } },
                typeUrl = new Dictionary<string, string>()
            };
        }
        return new
        {
        id = t.LXSourceId == "tx" ? $"tx_{t.ExternalId}" : t.LXTrackId,
        songmid = t.LXTrackId, songid = t.LXSourceId == "tx" && t.Id < 0 ? -t.Id : t.Id,
        mid = t.LXTrackId,
        hash = t.LXSourceId == "kg" ? t.LXTrackId : "", strMediaMid = t.MediaMid,
        copyrightId = t.LXSourceId == "mg" ? t.LXTrackId : "",
        songId = t.LXSourceId == "tx" && t.ExternalSongId > 0 ? t.ExternalSongId.ToString(CultureInfo.InvariantCulture) : t.LXTrackId,
        song_id = t.LXSourceId == "tx" && t.ExternalSongId > 0 ? t.ExternalSongId.ToString(CultureInfo.InvariantCulture) : t.LXTrackId,
        rid = t.LXSourceId == "kw" ? t.LXTrackId : "", musicId = t.LXTrackId,
        name = t.Name, songName = t.Name, singer = t.Artists, artist = t.Artists,
        albumName = t.Album, album = t.Album, albumId = t.AlbumId, albumMid = t.ExternalAlbumId,
        img = t.CoverUrl, interval = TimeSpan.FromMilliseconds(t.DurationMs).ToString(@"mm\:ss"), source = t.LXSourceId,
        quality = quality, type = "music",
        types = new[] { new { type = quality, size = "" } },
        _types = new Dictionary<string, object> { [quality] = new { size = "" } },
        typeUrl = new Dictionary<string, string>(),
        meta = new { id = t.LXSourceId == "tx" ? t.ExternalSongId : 0,
            songId = t.LXSourceId == "tx" ? t.ExternalId : t.LXTrackId,
            songmid = t.LXTrackId, songid = t.LXSourceId == "tx" && t.Id < 0 ? -t.Id : t.Id,
            qualitys = new[] { new { type = quality, size = "" } },
            _qualitys = new Dictionary<string, object> { [quality] = new { size = "" } },
            albumName = t.Album, albumId = t.AlbumId, albumMid = t.ExternalAlbumId, picUrl = t.CoverUrl,
            hash = t.LXSourceId == "kg" ? t.LXTrackId : "", strMediaMid = t.MediaMid }
        };
    }

    private const string HostBootstrap = """
        (()=>{
          const handlers = new Map();
          const utf8enc=s=>{const out=[];for(const ch of s){const cp=ch.codePointAt(0);if(cp<128)out.push(cp);else if(cp<2048)out.push(192|(cp>>6),128|(cp&63));else if(cp<65536)out.push(224|(cp>>12),128|((cp>>6)&63),128|(cp&63));else out.push(240|(cp>>18),128|((cp>>12)&63),128|((cp>>6)&63),128|(cp&63))}return out};
          const utf8dec=bytes=>{let s='';for(let i=0;i<bytes.length;){const a=bytes[i++];if(a<128){s+=String.fromCharCode(a);continue}let cp,n;if((a&224)===192){cp=a&31;n=1}else if((a&240)===224){cp=a&15;n=2}else{cp=a&7;n=3}for(let j=0;j<n&&i<bytes.length;j++)cp=(cp<<6)|(bytes[i++]&63);if(cp<65536)s+=String.fromCharCode(cp);else{cp-=65536;s+=String.fromCharCode(55296+(cp>>10),56320+(cp&1023))}}return s};
          const enc=(bytes,encoding='utf8')=>{if(encoding==='base64')return b64(bytes);if(encoding==='hex')return Array.from(bytes,b=>b.toString(16).padStart(2,'0')).join('');if(encoding==='latin1'||encoding==='binary')return Array.from(bytes,b=>String.fromCharCode(b)).join('');return utf8dec(bytes)};
          const buf=(v,e)=>{if(v instanceof Uint8Array)return new Uint8Array(v);if(typeof v==='string'){if(e==='base64')return Uint8Array.from(__lxBase64Decode(v),c=>c.charCodeAt(0));if(e==='hex'){const a=[];for(let i=0;i+1<v.length;i+=2)a.push(parseInt(v.slice(i,i+2),16));return new Uint8Array(a)}return new Uint8Array(utf8enc(v))}return new Uint8Array(v||[])}; const b64=v=>__lxBase64Encode(Array.from(buf(v),c=>String.fromCharCode(c)).join(''));
          const send = (name,data)=>{ if(name==='inited') __lxSend(name, JSON.stringify(data||{})); return Promise.resolve(); };
          const lx = { EVENT_NAMES:{request:'request',inited:'inited',updateAlert:'updateAlert'}, version:'2.0.0', env:'desktop',
            currentScriptInfo:{name:'',description:'',version:'',author:'',homepage:'',rawScript:''},
            request:(url,options,callback)=>{ const id=String(++lx.__requestId); const p=(async()=>{try { const raw=await __lxRequest(id,String(url),JSON.stringify(options||{})); const r=JSON.parse(raw); if(callback) callback(null,r.response,r.body); return r.body; } catch(e) { if(callback) callback(e,null,null); else throw e; }})(); p.catch(()=>{}); return ()=>__lxCancelRequest(id); },
            on:(name,handler)=>{ if(name==='request'){ lx.__handler=handler; return Promise.resolve(); } return Promise.resolve(); },
            send, utils:{crypto:{md5:s=>__lxMd5(typeof s==='string'?s:lx.utils.buffer.bufToString(s)), aesEncrypt:(b,m,k,i)=>lx.utils.buffer.from(__lxAes(b64(b),m,b64(k),b64(i||'')),'base64'), rsaEncrypt:(b,k)=>lx.utils.buffer.from(__lxRsa(b64(b),k),'base64'), randomBytes:n=>lx.utils.buffer.from(__lxRandom(n),'base64')},
              buffer:{from:buf,bufToString:(v,e)=>enc(v instanceof Uint8Array?v:buf(v),e)},
              zlib:{inflate:async b=>lx.utils.buffer.from(__lxZlib(b64(b),false),'base64'),deflate:async b=>lx.utils.buffer.from(__lxZlib(b64(b),true),'base64')}} };
          lx.__requestId=0; globalThis.lx=lx; globalThis.window={lx};
          globalThis.Buffer={from:buf,alloc:n=>new Uint8Array(n),concat:a=>{let n=a.reduce((s,b)=>s+b.length,0),o=new Uint8Array(n),p=0;for(const b of a){o.set(b,p);p+=b.length}return o},isBuffer:v=>v instanceof Uint8Array};
          globalThis.Buffer.prototype=Uint8Array.prototype; globalThis.Buffer.prototype.toString=function(e){return enc(this,e)};
          let timerId=0; globalThis.setTimeout=(fn,ms)=>{const id=String(++timerId);(async()=>{try{await __lxDelay(id,Math.max(0,Math.min(60000,ms|0)));fn()}catch{}})();return id}; globalThis.clearTimeout=id=>__lxClearTimer(String(id));
          globalThis.console={log:(...a)=>__lxLog('log'),info:(...a)=>__lxLog('info'),warn:(...a)=>__lxLog('warn'),error:(...a)=>__lxLog('error')};
        })();
        """;

    private static string[] ReadStringArray(JsonElement root, string property) => root.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.Array
        ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").ToArray() : [];
    private static string ReadString(JsonElement root, string property, string fallback) => root.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;
    private static Dictionary<string, string> ReadHeaderMetadata(string script)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in script.Split('\n').Take(80))
        {
            var raw = line.Trim();
            if (raw is "/*" or "/**" or "*/") continue;
            var trimmed = raw.TrimStart('*').Trim();
            if (!trimmed.StartsWith("//", StringComparison.Ordinal) && !raw.StartsWith('*'))
            {
                if (trimmed.Length > 0) break;
                continue;
            }
            var comment = trimmed.StartsWith("//", StringComparison.Ordinal) ? trimmed[2..].Trim() : trimmed;
            if (!comment.StartsWith('@')) continue;
            var split = comment.IndexOfAny([' ', '\t', ':']);
            if (split <= 1 || split >= comment.Length - 1) continue;
            var key = comment[1..split].Trim().ToLowerInvariant();
            var valueStart = split + 1;
            while (valueStart < comment.Length && (comment[valueStart] is ':' or ' ' or '\t')) valueStart++;
            var value = comment[valueStart..].Trim();
            if (key is "name" or "description" or "version" or "author" or "homepage" && value.Length > 0)
                values[key] = value;
        }
        return values;
    }
    private async Task<string> SendRequestAsync(string id, string url, string optionsJson)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("lx.request 仅允许 HTTP/HTTPS");
        using var options = JsonDocument.Parse(optionsJson);
        var root = options.RootElement;
        var timeoutMs = root.TryGetProperty("timeout", out var timeout) && timeout.TryGetInt32(out var ms) ? Math.Clamp(ms, 1, 60_000) : 15_000;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));
        lock (_requests) _requests[id] = cts;
        try
        {
            var method = root.TryGetProperty("method", out var mv) ? mv.GetString() ?? "GET" : "GET";
            using var request = new HttpRequestMessage(new HttpMethod(method), uri);
            if (root.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Object)
                foreach (var h in headers.EnumerateObject())
                {
                    var value = h.Value.ValueKind == JsonValueKind.String ? h.Value.GetString()! : h.Value.ToString();
                    if (!request.Headers.TryAddWithoutValidation(h.Name, value))
                    { request.Content ??= new ByteArrayContent([]); request.Content.Headers.TryAddWithoutValidation(h.Name, value); }
                }
            if (root.TryGetProperty("form", out var form) || root.TryGetProperty("formData", out form))
            {
                if (form.ValueKind == JsonValueKind.Object)
                    request.Content = new FormUrlEncodedContent(form.EnumerateObject().ToDictionary(x => x.Name, x => x.Value.ValueKind == JsonValueKind.String ? x.Value.GetString()! : x.Value.ToString()));
            }
            else if (root.TryGetProperty("body", out var body) && body.ValueKind != JsonValueKind.Null)
            {
                var contentType = request.Headers.TryGetValues("Content-Type", out var vals) ? vals.FirstOrDefault() : null;
                bool json = contentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true || body.ValueKind is JsonValueKind.Object or JsonValueKind.Array;
                if (json) request.Content = new StringContent(body.ValueKind == JsonValueKind.String ? body.GetString()! : body.GetRawText(), Encoding.UTF8, contentType ?? "application/json");
                else if (body.ValueKind == JsonValueKind.Object) request.Content = new FormUrlEncodedContent(body.EnumerateObject().ToDictionary(x => x.Name, x => x.Value.ToString()));
                else request.Content = new StringContent(body.ValueKind == JsonValueKind.String ? body.GetString()! : body.ToString(), Encoding.UTF8);
            }
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is > 4_000_000) throw new InvalidOperationException("lx.request 响应超过 4 MB");
            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var memory = new MemoryStream();
            var buffer = new byte[32 * 1024]; int read;
            while ((read = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false)) > 0)
            { memory.Write(buffer, 0, read); if (memory.Length > 4_000_000) throw new InvalidOperationException("lx.request 响应超过 4 MB"); }
            var bytes = memory.ToArray(); var text = Encoding.UTF8.GetString(bytes);
            object? parsed = text; try { parsed = JsonSerializer.Deserialize<JsonElement>(text); } catch (JsonException) { }
            var responseInfo = new { statusCode = (int)response.StatusCode, statusMessage = response.ReasonPhrase ?? "", headers = response.Headers.Concat(response.Content.Headers).ToDictionary(x => x.Key, x => string.Join(",", x.Value)), bytes = Convert.ToBase64String(bytes), raw = text, body = parsed };
            return JsonSerializer.Serialize(new { response = responseInfo, body = parsed });
        }
        finally { lock (_requests) _requests.Remove(id); }
    }
    private async Task DelayAsync(string id, int milliseconds)
    {
        using var cts = new CancellationTokenSource(); lock (_timers) _timers[id] = cts;
        try { await Task.Delay(Math.Clamp(milliseconds, 0, 60_000), cts.Token).ConfigureAwait(false); }
        finally { lock (_timers) _timers.Remove(id); }
    }
    private static string AesEncrypt(string plainBase64, string mode, string keyBase64, string ivBase64)
    {
        var inputBytes = Convert.FromBase64String(plainBase64); var keyBytes = Convert.FromBase64String(keyBase64); var ivBytes = Convert.FromBase64String(ivBase64);
        if (keyBytes.Length is not (16 or 24 or 32)) throw new InvalidOperationException("AES key 长度无效");
        using var aes = Aes.Create(); aes.Key = keyBytes; aes.Padding = PaddingMode.PKCS7;
        if (mode.EndsWith("-ecb", StringComparison.OrdinalIgnoreCase)) aes.Mode = CipherMode.ECB;
        else if (mode.EndsWith("-cbc", StringComparison.OrdinalIgnoreCase)) { if (ivBytes.Length != 16) throw new InvalidOperationException("AES iv 长度无效"); aes.Mode = CipherMode.CBC; aes.IV = ivBytes; }
        else throw new InvalidOperationException($"不支持的 AES 模式 {mode}");
        using var encryptor = aes.CreateEncryptor(); return Convert.ToBase64String(encryptor.TransformFinalBlock(inputBytes, 0, inputBytes.Length));
    }
    private static string RsaEncrypt(string plainBase64, string publicKeyPem)
    {
        using var rsa = RSA.Create(); rsa.ImportFromPem(publicKeyPem);
        var data = Convert.FromBase64String(plainBase64); var parameters = rsa.ExportParameters(false);
        var modulus = parameters.Modulus ?? throw new InvalidOperationException("RSA 公钥缺少模数");
        if (modulus.Length != 128) throw new InvalidOperationException("RSA_NO_PADDING 仅支持 1024-bit 公钥");
        if (data.Length > modulus.Length) throw new InvalidOperationException("RSA_NO_PADDING 输入超过密钥长度");
        var padded = new byte[modulus.Length]; data.CopyTo(padded, modulus.Length - data.Length);
        var m = new System.Numerics.BigInteger(padded, isUnsigned: true, isBigEndian: true);
        var n = new System.Numerics.BigInteger(modulus, isUnsigned: true, isBigEndian: true);
        var e = new System.Numerics.BigInteger(parameters.Exponent!, isUnsigned: true, isBigEndian: true);
        if (m >= n) throw new InvalidOperationException("RSA_NO_PADDING 输入超出模数");
        var output = System.Numerics.BigInteger.ModPow(m, e, n).ToByteArray(isUnsigned: true, isBigEndian: true);
        var fixedOutput = new byte[modulus.Length]; output.CopyTo(fixedOutput, fixedOutput.Length - output.Length);
        return Convert.ToBase64String(fixedOutput);
    }
    private static string ZlibTransform(string inputBase64, bool compress)
    {
        var input = Convert.FromBase64String(inputBase64);
        using var output = new MemoryStream();
        if (compress)
        {
            using (var z = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true)) z.Write(input);
        }
        else
        {
            using var source = new MemoryStream(input);
            using var z = new ZLibStream(source, CompressionMode.Decompress);
            z.CopyTo(output);
            if (output.Length > 4_000_000) throw new InvalidOperationException("zlib 解压结果超过 4 MB");
        }
        return Convert.ToBase64String(output.ToArray());
    }
    public void Dispose() { _gate.Dispose(); _http.Dispose(); }
}
