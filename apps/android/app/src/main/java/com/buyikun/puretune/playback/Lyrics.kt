package com.buyikun.puretune.playback

data class LyricLine(val timeMs: Long, val text: String)
object LrcParser {
    private val stamp=Regex("\\[(\\d{1,2}):(\\d{2})(?:[.:](\\d{1,3}))?]")
    fun parse(lrc:String?):List<LyricLine> = lrc.orEmpty().lineSequence().flatMap { line ->
        val matches=stamp.findAll(line).toList(); val text=stamp.replace(line,"").trim()
        matches.map { m -> val frac=m.groupValues[3].padEnd(3,'0').take(3).toLongOrNull()?:0; LyricLine((m.groupValues[1].toLong()*60+m.groupValues[2].toLong())*1000+frac,text) }
    }.filter{it.text.isNotBlank()}.sortedBy{it.timeMs}.toList()
    fun activeIndex(lines:List<LyricLine>,positionMs:Long):Int=lines.indexOfLast{it.timeMs<=positionMs}.coerceAtLeast(0)
}
