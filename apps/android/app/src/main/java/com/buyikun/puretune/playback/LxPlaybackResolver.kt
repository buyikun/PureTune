package com.buyikun.puretune.playback

import com.buyikun.puretune.model.LxSource
import com.buyikun.puretune.model.Track
import com.buyikun.puretune.source.LxScriptRuntime
import com.buyikun.puretune.source.SourceVault

data class ResolvedPlayback(val url:String,val quality:String,val sourceId:String,val sourceName:String,val failures:List<String>)

/** Tries enabled user sources in configured order, stepping down quality within each source. */
class LxPlaybackResolver(private val vault:SourceVault,private val runtime:LxScriptRuntime=LxScriptRuntime()) {
    fun resolve(track:Track,quality:String="320k",startAfterSourceId:String?=null):ResolvedPlayback {
        var candidates=vault.load().filter{it.enabled && track.source in it.sources}.sortedBy{it.order}
        if(startAfterSourceId!=null && candidates.size>1){val index=candidates.indexOfFirst{it.id==startAfterSourceId};if(index>=0)candidates=candidates.drop(index+1)+candidates.take(index+1)}
        require(candidates.isNotEmpty()){"请先添加支持 ${track.source} 的洛雪音源"}
        val failures=mutableListOf<String>()
        for(source in candidates) for(candidateQuality in PlaybackLogic.qualityFallback(quality)) {
            if(candidateQuality !in source.qualities) continue
            try { return ResolvedPlayback(runtime.resolve(source,track,candidateQuality),candidateQuality,source.id,source.name,failures) }
            catch(error:Throwable){failures+="${source.name} $candidateQuality: ${error.message?:error.javaClass.simpleName}"}
        }
        error("所有音源解析失败：${failures.take(5).joinToString("；")}")
    }
}
