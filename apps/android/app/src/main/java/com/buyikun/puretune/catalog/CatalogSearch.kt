package com.buyikun.puretune.catalog

import com.buyikun.puretune.model.Track
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.withContext
import okhttp3.OkHttpClient
import okhttp3.Request
import org.json.JSONObject
import java.net.URLEncoder
import java.security.MessageDigest
import java.util.concurrent.TimeUnit

data class SearchBatch(val tracks: List<Track>, val errors: List<String>)

/** Anonymous five-catalog search; account state never affects catalog routing. */
class CatalogSearch(private val client: OkHttpClient = OkHttpClient.Builder().callTimeout(15, TimeUnit.SECONDS).build()) {
    companion object {
        val sources = listOf("wy", "tx", "kw", "kg", "mg")
        fun displayName(id: String) = mapOf("wy" to "网易云", "tx" to "QQ 音乐", "kw" to "酷我", "kg" to "酷狗", "mg" to "咪咕")[id] ?: id
        fun stableLocalId(source: String, id: String): Long {
            val bytes = MessageDigest.getInstance("SHA-256").digest("$source:$id".toByteArray())
            return -((bytes.take(8).fold(0L) { a, b -> (a shl 8) or (b.toLong() and 255) }.and(Long.MAX_VALUE)).coerceAtLeast(1))
        }
        private fun enc(s: String) = URLEncoder.encode(s, Charsets.UTF_8.name())
    }

    suspend fun search(catalog: String, query: String, limit: Int = 30): SearchBatch = withContext(Dispatchers.IO) {
        require(catalog == "all" || catalog in sources) { "未知曲库来源：$catalog" }
        val requested = if (catalog == "all") sources else listOf(catalog)
        coroutineScope {
            val batches = requested.map { source -> async { runCatching { searchOne(source, query, limit) }.fold({ source to (it to null) }, { source to (emptyList<Track>() to "${displayName(source)}：${it.message}") }) } }.awaitAll()
            val tracks = batches.flatMap { it.second.first }.distinctBy { it.catalogTrackKey }
            SearchBatch(tracks, batches.mapNotNull { it.second.second })
        }
    }

    private fun searchOne(source: String, query: String, limit: Int): List<Track> {
        val q = enc(query)
        if (source == "tx") return searchQq(query, limit)
        val url = when (source) {
            "kw" -> "https://search.kuwo.cn/r.s?client=kt&all=$q&pn=0&rn=$limit&ver=kwplayer_ar_9.2.2.1&vipver=1&show_copyright_off=1&newver=1&ft=music&cluster=0&strategy=2012&encoding=utf8&rformat=json&vermerge=1&mobi=1&issubtitle=1"
            "kg" -> "http://mobilecdn.kugou.com/api/v3/search/song?format=json&keyword=$q&page=1&pagesize=$limit"
            "mg" -> "https://pd.musicapp.migu.cn/MIGUM2.0/v1.0/content/search_all.do?isCopyright=1&isCorrect=1&pageNo=1&pageSize=$limit&searchSwitch=%7B%22song%22%3A1%7D&text=$q&version=5.0.1"
            "wy" -> "https://music.163.com/api/search/get?s=$q&type=1&limit=$limit&offset=0"
            else -> error("未知曲库来源：$source")
        }
        val req = Request.Builder().url(url).header("User-Agent", "Mozilla/5.0 PureTune/0.1").build()
        val body = client.newCall(req).execute().use { r -> if (!r.isSuccessful) error("HTTP ${r.code}"); r.body?.string()?.takeIf { it.length <= 2_000_000 } ?: error("无效响应") }
        return mapResponse(source, JSONObject(body), limit)
    }

    /** QQ's unauthenticated smartbox endpoint is the same search path used by Windows. */
    private fun searchQq(query: String, limit: Int): List<Track> {
        val url = "https://c.y.qq.com/splcloud/fcgi-bin/smartbox_new.fcg?key=${enc(query.trim())}&format=json"
        val req = Request.Builder().url(url).header("User-Agent", "Mozilla/5.0 PureTune/0.1")
            .header("Referer", "https://y.qq.com/").build()
        val body = client.newCall(req).execute().use { r ->
            if (!r.isSuccessful) error("HTTP ${r.code}")
            r.body?.string()?.takeIf { it.length <= 2_000_000 } ?: error("无效响应")
        }
        val songs = JSONObject(body).optJSONObject("data")?.optJSONObject("song")?.optJSONArray("itemlist")
            ?: error("QQ 搜索接口没有返回歌曲列表")
        val output = mutableListOf<Track>()
        for (i in 0 until songs.length()) {
            val row = songs.optJSONObject(i) ?: continue
            val mid = row.optString("mid")
            if (mid.isBlank()) continue
            val title = row.optString("name").replace(Regex("<[^>]+>"), "").trim()
            val artist = row.optString("singer").replace(Regex("<[^>]+>"), "").trim()
            if (title.isBlank()) continue
            output += Track(stableLocalId("tx", mid), "tx", mid, title, artist,
                coverUrl = "https://y.gtimg.cn/music/photo_new/T002R300x300M000${row.optString("albummid")}.jpg",
                mediaMid = mid, externalId = mid)
            if (output.size >= limit) break
        }
        if (output.isEmpty()) error("QQ 搜索接口未返回可用歌曲")
        return output
    }

    fun mapResponse(source: String, root: JSONObject, limit: Int = 30): List<Track> {
        require(source in sources)
        val rows = when (source) {
            "kw" -> root.optJSONArray("abslist")
            "kg" -> root.optJSONObject("data")?.optJSONArray("info") ?: root.optJSONObject("data")?.optJSONArray("lists")
            "mg" -> root.optJSONObject("songResultData")?.optJSONArray("result")
            "wy" -> root.optJSONObject("result")?.optJSONArray("songs")
            else -> { val body = root.optJSONObject("req")?.optJSONObject("data")?.optJSONObject("body"); val song = body?.optJSONObject("song"); song?.optJSONArray("list") ?: song?.optJSONArray("songlist") ?: body?.optJSONArray("songlist") }
        }
        val output = mutableListOf<Track>()
        val flatRows = mutableListOf<JSONObject>()
        for (i in 0 until (rows?.length() ?: 0)) {
            val row=rows!!.optJSONObject(i) ?: continue
            val group=row.optJSONArray("Grp")
            if(source=="kg" && group!=null) for(j in 0 until group.length()) group.optJSONObject(j)?.let(flatRows::add) else flatRows+=row
        }
        for (row in flatRows.distinctBy { if(source=="kg") it.optString("hash").ifBlank { it.optString("FileHash") }.ifBlank { it.optString("Hash") } else it.optString("id") }.take(limit)) {
            val id = when (source) {
                "kw" -> row.optString("MUSICRID").replace(Regex("^MUSIC_", RegexOption.IGNORE_CASE), "")
                "kg" -> row.optString("hash").ifBlank { row.optString("FileHash") }.ifBlank { row.optString("Hash") }
                "mg" -> row.optString("copyrightId").ifBlank { row.optString("contentId").ifBlank { row.optString("id") } }
                "wy" -> row.optString("id")
                else -> row.optString("songmid").ifBlank { row.optString("mid") }.ifBlank { row.optString("id") }
            }
            if (id.isBlank()) continue
            fun clean(s: String) = s.replace(Regex("<[^>]+>"), "").trim()
            val title = clean(when(source) { "kw" -> row.optString("SONGNAME"); "kg" -> row.optString("songname").ifBlank { row.optString("SongName") }; "mg" -> row.optString("name"); "wy" -> row.optString("name"); else -> row.optString("name") })
            val artist = when (source) { "kw" -> row.optString("ARTIST"); "kg" -> row.optString("singername").ifBlank { row.optString("SingerName") }; "mg" -> row.optJSONArray("singers")?.optJSONObject(0)?.optString("name").orEmpty(); "wy" -> row.optJSONArray("artists")?.optJSONObject(0)?.optString("name").orEmpty(); else -> row.optJSONArray("singer")?.optJSONObject(0)?.optString("name").orEmpty() }
            val seconds = when(source) { "kw" -> row.optLong("DURATION"); "kg" -> row.optLong("duration").takeIf{it>0}?:row.optLong("Duration"); "mg" -> row.optLong("duration").let { if (it > 10000) it / 1000 else it }; "wy" -> row.optLong("dt") / 1000; else -> row.optLong("interval") }
            val albumObj=row.optJSONObject("album")
            val cover = when(source) { "kw" -> row.optString("web_albumpic_short"); "kg" -> row.optString("img").ifBlank { row.optString("Image") }; "mg" -> row.optJSONArray("imgItems")?.optJSONObject(0)?.optString("img").orEmpty(); "wy" -> albumObj?.optString("picUrl").orEmpty(); else -> albumObj?.optString("mid")?.takeIf{it.isNotBlank()}?.let{"https://y.gtimg.cn/music/photo_new/T002R300x300M000${it}.jpg"}.orEmpty() }
            val mediaMid = if (source == "kg") row.optString("HQFileHash").ifBlank { row.optString("SQFileHash").ifBlank { id } } else if (source == "tx") row.optJSONObject("file")?.optString("media_mid").orEmpty() else ""
            output += Track(stableLocalId(source, id), source, id, title, clean(artist), durationMs = seconds * 1000, coverUrl = cover, mediaMid = mediaMid, externalId = if(source == "wy") id else if(source == "tx") row.optString("songmid").ifBlank { row.optString("mid") }.ifBlank{id} else "", album = when(source){"wy"->albumObj?.optString("name").orEmpty();"tx"->albumObj?.optString("name").orEmpty();"mg"->albumObj?.optString("name").orEmpty();else->""}, songId=if(source=="tx")row.optLong("id").takeIf{it>0} else null, albumMid=if(source=="tx")albumObj?.optString("mid").orEmpty() else "", mvId=if(source=="tx")row.optString("vid") else "")
        }
        if (source == "kg" && output.isEmpty()) error("酷狗接口未返回可用歌曲")
        if (output.isEmpty()) error("接口未返回可用歌曲")
        return output
    }
}
