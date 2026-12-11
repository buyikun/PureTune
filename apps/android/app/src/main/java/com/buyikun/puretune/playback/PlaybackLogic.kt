package com.buyikun.puretune.playback

object PlaybackLogic {
    val supportedSources = setOf("wy", "tx", "kw", "kg", "mg", "local")
    val supportedQualities = setOf("128k", "320k", "flac", "flac24bit")
    fun qualityFallback(requested: String): List<String> = when(requested) {
        "128k" -> listOf("128k")
        "320k" -> listOf("320k", "128k")
        "flac" -> listOf("flac", "320k", "128k")
        "flac24bit" -> listOf("flac24bit", "flac", "320k", "128k")
        else -> listOf("320k", "128k")
    }
    fun importBatch(contents: List<String>, existingHashes: Set<String>): ImportSummary {
        val seen = existingHashes.toMutableSet(); var added=0; var duplicates=0; var errors=0
        contents.forEach { content ->
            val hash = runCatching { java.security.MessageDigest.getInstance("SHA-256").digest(content.toByteArray()).joinToString("") { "%02x".format(it) } }.getOrElse { errors++; return@forEach }
            when { content.isBlank() -> errors++; !seen.add(hash) -> duplicates++; else -> added++ }
        }
        return ImportSummary(added,duplicates,errors)
    }
    data class ImportSummary(val imported:Int,val duplicates:Int,val errors:Int)
}
