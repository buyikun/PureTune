package com.buyikun.puretune

import com.buyikun.puretune.features.PlaylistImporter
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class PlaylistImportTest {
    @Test fun recognizesSupportedProviderAndIdBeforeNetworkRequest() {
        val unsupported=runCatching { PlaylistImporter().parse("https://example.org/playlist/12345") }.exceptionOrNull()
        assertTrue(unsupported?.message.orEmpty().contains("支持网易云音乐与 QQ 音乐"))
        val missing=runCatching { PlaylistImporter().parse("") }.exceptionOrNull()
        assertEquals("请粘贴歌单链接或编号",missing?.message)
    }
}
