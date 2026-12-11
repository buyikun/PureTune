package com.buyikun.puretune.model

data class Track(
    val localId: Long = 0,
    val source: String,
    val trackId: String,
    val title: String,
    val artist: String = "",
    val album: String = "",
    val durationMs: Long = 0,
    val coverUrl: String = "",
    val mediaMid: String = "",
    val externalId: String = "",
    val songId: Long? = null,
    val albumMid: String = "",
    val mvId: String = "",
) {
    val catalogTrackKey: String get() = "lx:$source:$trackId"
}

data class LxSource(
    val id: String,
    val name: String,
    val description: String = "",
    val version: String = "",
    val author: String = "",
    val homepage: String = "",
    val sources: List<String>,
    val qualities: List<String>,
    val script: String,
    val sourceUrl: String = "",
    val enabled: Boolean = true,
    val order: Int = 0,
    val qualitiesBySource: Map<String, List<String>> = emptyMap(),
)
