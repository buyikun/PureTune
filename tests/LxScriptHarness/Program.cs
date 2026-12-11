using System.Net;
using System.Text;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using System.Text.Json;

static void Check(bool value, string message) { if (!value) throw new Exception(message); }
var listener = new HttpListener();
var port = Random.Shared.Next(20000, 45000);
listener.Prefixes.Add($"http://127.0.0.1:{port}/"); listener.Start();
var server = Task.Run(async () =>
{
    var context = await listener.GetContextAsync();
    using var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding);
    var body = await reader.ReadToEndAsync();
    var bytes = Encoding.UTF8.GetBytes("{\"ok\":true,\"echo\":" + System.Text.Json.JsonSerializer.Serialize(body) + "}");
    context.Response.ContentType = "application/json"; context.Response.ContentLength64 = bytes.Length;
    await context.Response.OutputStream.WriteAsync(bytes); context.Response.Close();
});
var script = """
lx.send('inited',{name:'Harness',version:'1',sources:['wy','invalid'],qualitys:['128k','320k']});
lx.on('request', async ({source,action,info}) => {
  if(lx.utils.crypto.md5('abc')!=='900150983cd24fb0d6963f7d28e17f72') throw Error('md5');
  const b=Buffer.from('hello'); if(b.toString()!=='hello'||lx.utils.buffer.bufToString(b)!=='hello') throw Error('buffer');
  const uz=await lx.utils.zlib.inflate(await lx.utils.zlib.deflate(Buffer.from('zip'))); if(uz.toString()!=='zip') throw Error('zlib');
  const cipher=lx.utils.crypto.aesEncrypt(Buffer.from('hello'),'aes-128-cbc',Buffer.from('0123456789abcdef'),Buffer.from('abcdef0123456789')); if(cipher.length!==16) throw Error('aes');
  await new Promise((resolve,reject)=>lx.request('http://127.0.0.1:PORT/',{method:'POST',headers:{'Content-Type':'application/json'},body:{hello:'world'}},(err,resp,body)=>{
    if(err) { reject(err); return; } if(resp.statusCode!==200||resp.body.ok!==true||body.ok!==true) { reject(Error('request callback')); return; } resolve();
  }));
  return `https://example.org/${source}/${info.musicInfo.id}`;
});
""".Replace("PORT", port.ToString());
using (var runtime = new LxScriptRuntime(script))
{
    Check(runtime.Metadata.Name == "Harness" && runtime.Metadata.Sources.SequenceEqual(["wy"]), "inited validation");
    Check(await runtime.ResolveAsync(new TrackItem { LXSourceId="wy", LXTrackId="42", DurationMs=123000 }, "128k", default) == "https://example.org/wy/42", "musicUrl result");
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
Check(DailyRecommendationService.RecommendationDate(new DateTime(2026,1,2,5,59,0))==new DateOnly(2026,1,1), "recommendation date");
var wy = new[] { new TrackItem { LXSourceId="wy", LXTrackId="1", Name="Song!", Artists="A", DurationMs=10000 } };
var tx = new[] { new TrackItem { LXSourceId="tx", LXTrackId="2", Name="song", Artists="a", DurationMs=12000 }, new TrackItem { LXSourceId="tx", LXTrackId="3", Name="Other", Artists="b", DurationMs=15000 } };
Check(DailyRecommendationService.Merge(wy,tx).Select(x=>x.LXTrackId).SequenceEqual(["1","3"]), "recommendation dedup/interleave");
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
    public class TrackItem { public string LXSourceId { get; set; }=""; public string LXTrackId { get; set; }=""; public string ExternalId { get; set; }=""; public string MediaMid { get; set; }=""; public string Name { get; set; }=""; public string Artists { get; set; }=""; public string Album { get; set; }=""; public long AlbumId { get; set; } public string CoverUrl { get; set; }=""; public long DurationMs { get; set; } public string CatalogTrackKey=>$"lx:{LXSourceId}:{LXTrackId}"; }
}
namespace CloudLitePlayer.Services
{
    public sealed class LxScriptStore { public IReadOnlyList<LxScriptDefinition> Scripts=>[]; public LxScriptRuntime GetRuntime(string id)=>throw new NotImplementedException(); }
}
