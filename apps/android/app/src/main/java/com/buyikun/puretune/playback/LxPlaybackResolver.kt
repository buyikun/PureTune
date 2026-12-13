package com.buyikun.puretune.playback

import com.buyikun.puretune.model.LxSource
import com.buyikun.puretune.model.Track
import com.buyikun.puretune.source.LxScriptRuntime
import com.buyikun.puretune.source.SourceVault
import okhttp3.OkHttpClient
import okhttp3.Request
import java.util.concurrent.TimeUnit

data class ResolvedPlayback(val url:String,val quality:String,val sourceId:String,val sourceName:String,val failures:List<String>)

/** Tries enabled user sources in configured order, stepping down quality within each source. */
class LxPlaybackResolver(private val vault:SourceVault,private val runtime:LxScriptRuntime=LxScriptRuntime(), private val probeClient:OkHttpClient=OkHttpClient.Builder().callTimeout(8,TimeUnit.SECONDS).build()) {
    fun resolve(track:Track,quality:String="320k",startAfterSourceId:String?=null):ResolvedPlayback {
        var candidates=vault.load().filter{it.enabled && track.source in it.sources}.sortedBy{it.order}
        if(startAfterSourceId!=null && candidates.size>1){val index=candidates.indexOfFirst{it.id==startAfterSourceId};if(index>=0)candidates=candidates.drop(index+1)+candidates.take(index+1)}
        require(candidates.isNotEmpty()){"请先添加支持 ${track.source} 的洛雪音源"}
        val failures=mutableListOf<String>()
        for(source in candidates) for(candidateQuality in PlaybackLogic.qualityFallback(quality)) {
            if(candidateQuality !in source.qualities) continue
            try {
                val url=runtime.resolve(source,track,candidateQuality)
                probe(url)
                return ResolvedPlayback(url,candidateQuality,source.id,source.name,failures)
            }
            catch(error:Throwable){failures+="${source.name} $candidateQuality: ${error.message?:error.javaClass.simpleName}"}
        }
        error("所有音源解析失败：${failures.take(5).joinToString("；")}")
    }

    private fun probe(url:String) {
        val request=Request.Builder().url(url).get().header("Range","bytes=0-0").header("User-Agent","Mozilla/5.0 PureTune/0.1").build()
        probeClient.newCall(request).execute().use { response ->
            if(!response.isSuccessful) error("直链探活 HTTP ${response.code}")
            val media=response.header("Content-Type").orEmpty().lowercase()
            if(media.startsWith("text/") || media.contains("json") || media.contains("html")) error("直链探活返回非音频类型：$media")
        }
    }
}
