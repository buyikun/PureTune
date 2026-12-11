package com.buyikun.puretune.features

import com.buyikun.puretune.model.Track
import okhttp3.OkHttpClient
import okhttp3.Request
import org.json.JSONObject
import java.util.concurrent.TimeUnit

data class PlaylistPreview(val platform:String,val id:String,val title:String,val tracks:List<Track>)

/** Supported providers are explicit; unknown share formats fail instead of returning fake rows. */
class PlaylistImporter(private val client:OkHttpClient=OkHttpClient.Builder().callTimeout(20,TimeUnit.SECONDS).build()) {
    fun parse(text:String):PlaylistPreview {
        val input=text.trim()
        require(input.isNotBlank()) { "请粘贴歌单链接或编号" }
        val id=Regex("(?:playlist/|id=|playlistId=)(\\d+)",RegexOption.IGNORE_CASE).find(input)?.groupValues?.get(1)
            ?: input.takeIf{it.matches(Regex("\\d{4,}"))} ?: error("无法识别歌单编号")
        val platform=when {
            input.contains("music.163.com") || input.startsWith("wy:") -> "wy"
            input.contains("y.qq.com") || input.startsWith("tx:") -> "tx"
            else -> error("目前支持网易云音乐与 QQ 音乐分享链接")
        }
        val url=if(platform=="wy") "https://music.163.com/api/playlist/detail?id=$id&n=1000" else "https://c.y.qq.com/qzone/fcg-bin/fcg_ucc_getcdinfo_byids_cp.fcg?type=1&json=1&utf8=1&disstid=$id"
        val request=Request.Builder().url(url).header("Referer",if(platform=="wy")"https://music.163.com/" else "https://y.qq.com/").build()
        val body=client.newCall(request).execute().use { response -> require(response.isSuccessful){"平台返回 HTTP ${response.code}"}; response.body?.string()?:error("平台未返回内容") }
        return if(platform=="wy") parseNetease(body,id) else parseQq(body,id)
    }
    private fun parseNetease(body:String,id:String):PlaylistPreview {
        val root=JSONObject(body);require(root.optInt("code",200)==200){"网易云未提供该歌单（可能为私密歌单）"}
        val playlist=root.optJSONObject("playlist")?:error("网易云响应缺少歌单信息")
        val songs=playlist.optJSONArray("tracks")?:error("歌单没有可预览曲目")
        val tracks=(0 until songs.length()).mapNotNull { i -> songs.optJSONObject(i)?.let { song ->
            val artists=song.optJSONArray("ar")?:song.optJSONArray("artists")
            Track(localId=song.optLong("id"),source="wy",trackId=song.optString("id"),title=song.optString("name"),artist=(0 until (artists?.length()?:0)).mapNotNull{artists?.optJSONObject(it)?.optString("name")}.joinToString(" / "),album=song.optJSONObject("al")?.optString("name").orEmpty(),durationMs=song.optLong("dt"),coverUrl=song.optJSONObject("al")?.optString("picUrl").orEmpty(),externalId=song.optString("id"))
        } }
        require(tracks.isNotEmpty()){"歌单没有曲目"};return PlaylistPreview("wy",id,playlist.optString("name","网易云歌单"),tracks)
    }
    private fun parseQq(body:String,id:String):PlaylistPreview {
        val root=JSONObject(body.removePrefix("MusicJsonCallback(").removeSuffix(");"));val cd=root.optJSONArray("cdlist")?.optJSONObject(0)?:error("QQ 音乐未提供该歌单")
        val songs=cd.optJSONArray("songlist")?:error("歌单没有曲目")
        val tracks=(0 until songs.length()).mapNotNull{i->songs.optJSONObject(i)?.let{s->
            val mid=s.optString("songmid");val songId=s.optString("songid");val singers=s.optJSONArray("singer")
            Track(localId=songId.toLongOrNull()?:0,source="tx",trackId=mid.ifBlank{songId},title=s.optString("songname"),artist=(0 until (singers?.length()?:0)).mapNotNull{singers?.optJSONObject(it)?.optString("name")}.joinToString(" / "),album=s.optString("albumname"),durationMs=s.optLong("interval")*1000,mediaMid=mid,externalId=mid)
        } }
        require(tracks.isNotEmpty()){"歌单没有曲目"};return PlaylistPreview("tx",id,cd.optString("dissname","QQ 音乐歌单"),tracks)
    }
}
