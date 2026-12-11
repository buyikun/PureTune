using System.Net;
using System.Text;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using System.Text.Json;

static void Check(bool value, string message) { if (!value) throw new Exception(message); }
Check(PlaylistShareParser.Parse("网易云音乐分享：https://music.163.com/#/playlist?id=12345") is { Platform: "网易云", Id: "12345" }, "Netease share text URL parsing");
Check(PlaylistShareParser.Parse("QQ 音乐歌单 https://y.qq.com/n/ryqq/playlist/67890") is { Platform: "QQ 音乐", Id: "67890" }, "QQ share URL parsing");
Check(PlaylistShareParser.Parse("网易云分享口令：abCDefG") is null, "opaque share token is not misread as a playlist ID");
Check(PlaylistShareParser.Parse("https://example.org/playlist/12345") is null, "unrelated host rejected");
var listener = new HttpListener();
var port = Random.Shared.Next(20000, 45000);
listener.Prefixes.Add($"http://127.0.0.1:{port}/"); listener.Start();
var server = Task.Run(async () =>
{
    for (var i = 0; i < 1; i++)
    {
        var context = await listener.GetContextAsync();
        using var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding);
        var body = await reader.ReadToEndAsync();
        var bytes = Encoding.UTF8.GetBytes("{\"ok\":true,\"echo\":" + System.Text.Json.JsonSerializer.Serialize(body) + "}");
        context.Response.ContentType = "application/json"; context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes); context.Response.Close();
    }
});
var script = """
// @name: Harness Header
// @version: 1.2.3
// @author: Harness Author
lx.send('inited',{status:true,openDevTools:false,sources:{
  kw:{name:'Kuwo',type:'music',actions:['musicUrl'],qualitys:['128k','320k','illegal']},
  kg:{name:'Kugou',type:'music',actions:['musicUrl'],qualitys:['128k','flac']},
  tx:{name:'QQ',type:'music',actions:['musicUrl'],qualitys:['320k']},
  wy:{name:'NetEase',type:'music',actions:['musicUrl'],qualitys:['128k','flac24bit']},
  mg:{name:'Migu',type:'music',actions:['musicUrl'],qualitys:['flac','unsupported']},
  local:{name:'Local',type:'music',actions:['musicUrl'],qualitys:['128k']},
  invalid:{name:'Invalid',type:'music',actions:['search'],qualitys:['320k']},
  noQuality:{name:'No quality',type:'music',actions:['musicUrl'],qualitys:['lossless']}
}});
lx.on('request', async ({source,action,info}) => {
  if(lx.utils.crypto.md5('abc')!=='900150983cd24fb0d6963f7d28e17f72') throw Error('md5');
  const b=Buffer.from('hello'); if(b.toString()!=='hello'||lx.utils.buffer.bufToString(b)!=='hello') throw Error('buffer');
  const uz=await lx.utils.zlib.inflate(await lx.utils.zlib.deflate(Buffer.from('zip'))); if(uz.toString()!=='zip') throw Error('zlib');
  const cipher=lx.utils.crypto.aesEncrypt(Buffer.from('hello'),'aes-128-cbc',Buffer.from('0123456789abcdef'),Buffer.from('abcdef0123456789')); if(cipher.length!==16) throw Error('aes');
  const ecb=lx.utils.crypto.aesEncrypt(Buffer.from('hello'),'aes-128-ecb','0123456789abcdef'); if(ecb.length!==16) throw Error('aes ecb string key');
  const encoded=Buffer.from('hello').toString('base64'); if(encoded!=='aGVsbG8=') throw Error('base64 encode');
  if(!globalThis.__requestChecked) {
    await new Promise((resolve,reject)=>lx.request('http://127.0.0.1:PORT/',{method:'POST',headers:{'Content-Type':'application/json'},body:{hello:'world'}},(err,resp,body)=>{
      if(err) { reject(err); return; } if(resp.statusCode!==200||resp.body.ok!==true||body.ok!==true) { reject(Error('request callback')); return; } resolve();
    }));
    globalThis.__requestChecked=true;
  }
  return `https://example.org/${source}/${info.musicInfo.songmid || info.musicInfo.id}`;
});
""".Replace("PORT", port.ToString());
using (var runtime = new LxScriptRuntime(script))
{
    Check(runtime.Metadata.Name == "Harness Header" && runtime.Metadata.Version == "1.2.3" && runtime.Metadata.Author == "Harness Author", "header metadata");
    Check(runtime.Metadata.Sources.SequenceEqual(["kw","kg","tx","wy","mg"]), "real inited source filtering");
    Check(runtime.Metadata.QualitysBySource["kw"].SequenceEqual(["128k","320k"]) && runtime.Metadata.QualitysBySource["kg"].SequenceEqual(["128k","flac"])
        && runtime.Metadata.QualitysBySource["tx"].SequenceEqual(["320k"]) && runtime.Metadata.QualitysBySource["wy"].SequenceEqual(["128k","flac24bit"])
        && runtime.Metadata.QualitysBySource["mg"].SequenceEqual(["flac"]), "per-platform qualities");
    Check(await runtime.ResolveAsync(new TrackItem { LXSourceId="wy", LXTrackId="42", DurationMs=123000 }, "128k", default) == "https://example.org/wy/42", "musicUrl result");
    Check(await runtime.ResolveAsync(new TrackItem { LXSourceId="tx", LXTrackId="003okWvo1qZu9c", ExternalId="003okWvo1qZu9c", Id=-449198, ExternalSongId=449198, MediaMid="003okWvo1qZu9c", DurationMs=123000 }, "320k", default) == "https://example.org/tx/003okWvo1qZu9c", "QQ LX playback songid and songmid fields");
    Check(await runtime.ResolveAsync(new TrackItem { LXSourceId="tx", LXTrackId="songmid-1", ExternalId="songmid-1", ExternalSongId=449198, MediaMid="003okWvo1qZu9c", ExternalAlbumId="album-mid", DurationMs=123000 }, "320k", default) == "https://example.org/tx/songmid-1", "tx musicInfo uses LX desktop song identity shape");
}
const string chineseMetadataScript = "// @name: 中文音源\n// @version: 2.3.4\n// @author: 测试作者\nlx.send('inited',{sources:{wy:{actions:['musicUrl'],qualitys:['128k']}}}); lx.on('request',()=> 'https://example.org/track');";
using (var chineseMetadataRuntime = new LxScriptRuntime(chineseMetadataScript))
{
    Check(chineseMetadataRuntime.Metadata.Name == "中文音源" && chineseMetadataRuntime.Metadata.Version == "2.3.4"
        && chineseMetadataRuntime.Metadata.Author == "测试作者", "Chinese colon-style header metadata");
}
using (var legacyRuntime = new LxScriptRuntime("lx.send('inited',{name:'Legacy',sources:['wy','local','bad'],qualitys:['128k','unsupported']}); lx.on('request',()=>{});"))
{
    Check(legacyRuntime.Metadata.Name == "Legacy" && legacyRuntime.Metadata.Sources.SequenceEqual(["wy"])
        && legacyRuntime.Metadata.Qualitys.SequenceEqual(["128k"]), "legacy array protocol compatibility");
}
await server; listener.Stop();
var scripts = new[] {
    new LxScriptDefinition(new LxScriptMetadata { Name="first", Enabled=true, Sources=["wy"], Qualitys=["320k","128k"], Order=0 }, "", ""),
    new LxScriptDefinition(new LxScriptMetadata { Name="second", Enabled=true, Sources=["wy"], Qualitys=["320k","128k"], Order=1 }, "", "")
};
var calls = new List<string>();
var playback = new LxPlaybackService(scripts, (s,t,q,ct) => { calls.Add(s.Metadata.Name+":"+q); return s.Metadata.Name=="first" ? Task.FromException<string>(new Exception()) : Task.FromResult("https://ok"); });
var resolved = await playback.ResolveAsync(new TrackItem { LXSourceId="wy" }, "320k", default);
Check(resolved.Url=="https://ok" && calls.SequenceEqual(["first:320k","first:128k","second:320k"]), "priority and quality fallback");
var dynamicScripts = new List<LxScriptDefinition>();
var dynamicPlayback = new LxPlaybackService(dynamicScripts, (s,t,q,ct) => Task.FromResult("https://dynamic.example/track"));
dynamicScripts.Add(new LxScriptDefinition(new LxScriptMetadata { Name="added-after-construction", Enabled=true, Sources=["wy"], Qualitys=["320k"], Order=0 }, "", ""));
Check((await dynamicPlayback.ResolveAsync(new TrackItem { LXSourceId="wy" }, "320k", default)).Url == "https://dynamic.example/track", "script added after playback construction");
var crossScripts = new[] {
    new LxScriptDefinition(new LxScriptMetadata { Id="wy-script", Name="wy", Enabled=true, Sources=["wy"], Qualitys=["320k","128k"], Order=0 }, "", ""),
    new LxScriptDefinition(new LxScriptMetadata { Id="tx-script", Name="tx", Enabled=true, Sources=["tx"], Qualitys=["320k","128k"], Order=1 }, "", "")
};
var crossCalls = new List<string>();
var crossPlayback = new LxPlaybackService(crossScripts, (s,t,q,ct) =>
{
    crossCalls.Add($"{t.LXSourceId}:{s.Metadata.Name}:{q}");
    return t.LXSourceId == "wy" ? Task.FromException<string>(new Exception("no stream")) : Task.FromResult("https://matched.example/track");
});
var crossResult = await crossPlayback.ResolveStrategyAsync(
    new TrackItem { LXSourceId="wy", LXTrackId="1", Name="Song", Artists="Singer", DurationMs=120000 }, "320k",
    LxPlaybackService.OriginalPlatformFirst, ["wy","tx"], true, true,
    (platform, _, _) => Task.FromResult<TrackItem?>(platform == "tx" ? new TrackItem { LXSourceId="tx", LXTrackId="2", Name="Song", Artists="Singer", DurationMs=122000 } : null), default);
Check(crossResult.Url == "https://matched.example/track" && crossResult.ResolvedTrack?.LXSourceId == "tx"
    && crossCalls.SequenceEqual(["wy:wy:320k","wy:wy:128k","tx:tx:320k"]), "fake catalog match and cross-platform resolve order");
var attemptOrder = LxPlaybackService.BuildAttempts("wy", ["tx","kw"], ["s1","s2"], "flac", LxPlaybackService.OriginalPlatformFirst, true, true).ToArray();
Check(attemptOrder.Take(4).Select(x => $"{x.Platform}:{x.Source}:{x.Quality}").SequenceEqual(["wy:s1:flac","wy:s1:320k","wy:s1:128k","wy:s2:flac"]), "original-platform-first orchestration");
Check(LxPlaybackService.BuildAttempts("wy", ["tx"], ["s1","s2"], "320k", LxPlaybackService.CurrentSourceFirst, true, true).Take(4).Select(x => $"{x.Platform}:{x.Source}:{x.Quality}").SequenceEqual(["wy:s1:320k","wy:s1:128k","tx:s1:320k","tx:s1:128k"]), "current-source-first orchestration");
Check(LxPlaybackService.BuildAttempts("wy", ["tx"], ["s1","s2"], "320k", LxPlaybackService.QualityFirst, true, true).Take(4).Select(x => $"{x.Platform}:{x.Source}:{x.Quality}").SequenceEqual(["wy:s1:320k","wy:s2:320k","tx:s1:320k","tx:s2:320k"]), "quality-first orchestration");
Check(LxPlaybackService.BuildAttempts("wy", ["tx"], ["s1","s2"], "320k", LxPlaybackService.KeepQuality, false, false).SequenceEqual([("wy","s1","320k")]), "switch toggles and keep-quality strictness");
Check(DailyRecommendationService.RecommendationDate(new DateTime(2026,1,2,5,59,0))==new DateOnly(2026,1,1), "recommendation date");
var wy = new[] { new TrackItem { LXSourceId="wy", LXTrackId="1", Name="Song!", Artists="A", DurationMs=10000 } };
var tx = new[] { new TrackItem { LXSourceId="tx", LXTrackId="2", Name="song", Artists="a", DurationMs=12000 }, new TrackItem { LXSourceId="tx", LXTrackId="3", Name="Other", Artists="b", DurationMs=15000 } };
Check(DailyRecommendationService.Merge(wy,tx).Select(x=>x.LXTrackId).SequenceEqual(["1","3"]), "recommendation dedup/interleave");
var favorites = PersonalFavoriteService.Merge(wy, [new TrackItem { LXSourceId="tx", LXTrackId="9", Name="song", Artists="a", DurationMs=13000 }, new TrackItem { LXSourceId="tx", LXTrackId="10", Name="different", Artists="b", DurationMs=20000 }]);
Check(favorites.Count == 2 && favorites[0].Netease && favorites[0].QQ && favorites[1].QQ, "personal favorites cross-platform merge");
Check(PlaybackFallbackService.IsConfidentSameTrack(wy[0], tx[0]) && !PlaybackFallbackService.IsConfidentSameTrack(wy[0], new TrackItem { Name="Song!", Artists="Wrong", DurationMs=10000 }), "cross-platform match confidence");
Check(PlaybackFallbackService.IsTrialUrl("https://cdn.example/audio?trial=1") && PlaybackFallbackService.IsTrialDuration(30, 180000), "trial stream detection");
var now = DateTimeOffset.Parse("2026-12-11T00:00:00Z");
var verified = AccountEntitlementState.FromObserved("wy", true, true, true, "membership", now.AddDays(1));
Check(verified.HasVerifiedMembershipAt(now), "verified entitlement accepted");
Check(!AccountEntitlementState.FromObserved("wy", true, true, false).HasVerifiedMembershipAt(now), "unknown entitlement denied");
Check(!AccountEntitlementState.FromObserved("wy", true, true, true, "membership", now.AddDays(-1)).HasVerifiedMembershipAt(now), "expired entitlement denied");
var batch = BatchImportSummary.Count([(true,false,null), (false,true,null), (false,false,"bad metadata")]);
Check(batch.Imported == 1 && batch.Duplicates == 1 && batch.Errors == 1, "batch import result summary");
using (var kgDoc = JsonDocument.Parse("""
    {"data":{"lists":[{"Grp":[{"FileHash":"ABC","HQFileHash":"HQ1","SongName":"Mapped","SingerName":"Singer","AlbumName":"Album","Duration":"123"},{"FileHash":"abc","SongName":"duplicate"}]},{"FileHash":"DEF","SQFileHash":"SQ2","SongName":"Second","SingerName":"Other","Duration":90}]}}
"""))
{
    var mapped = KugouSearchAdapter.Map(kgDoc.RootElement);
    Check(mapped.Count == 2 && mapped[0].CatalogTrackKey == "lx:kg:ABC" && mapped[0].DurationMs == 123000 && mapped[0].MediaMid == "HQ1", "Kugou group flatten/hash dedup/quality mapping");
    Check(mapped[1].MediaMid == "SQ2" && mapped[1].DurationMs == 90000, "Kugou fallback quality and duration mapping");
    var hashes = KugouSearchAdapter.QualityHashes(kgDoc.RootElement.GetProperty("data").GetProperty("lists")[0].GetProperty("Grp")[0]);
    Check(hashes["128k"] == "ABC" && hashes["320k"] == "HQ1", "Kugou quality hash fields");
}
Console.WriteLine("LxScriptHarness: all checks passed");

namespace CloudLitePlayer.Models
{
    public class TrackItem { public long Id { get; set; } public string LXSourceId { get; set; }=""; public string LXTrackId { get; set; }=""; public string ExternalId { get; set; }=""; public long ExternalSongId { get; set; } public string ExternalAlbumId { get; set; }=""; public string MediaMid { get; set; }=""; public string Name { get; set; }=""; public string Artists { get; set; }=""; public string Album { get; set; }=""; public long AlbumId { get; set; } public string CoverUrl { get; set; }=""; public long DurationMs { get; set; } public string CatalogTrackKey=>$"lx:{LXSourceId}:{LXTrackId}"; }
}
namespace CloudLitePlayer.Services
{
    public sealed class LxScriptStore { public IReadOnlyList<LxScriptDefinition> Scripts=>[]; public LxScriptRuntime GetRuntime(string id)=>throw new NotImplementedException(); }
}
