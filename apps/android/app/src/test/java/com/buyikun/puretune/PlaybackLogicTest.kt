package com.buyikun.puretune

import com.buyikun.puretune.playback.PlaybackLogic
import com.buyikun.puretune.catalog.CatalogSearch
import com.buyikun.puretune.model.Track
import org.junit.Assert.assertEquals
import org.junit.Test

class PlaybackLogicTest {
    @Test fun qualityFallsBackInRequestedOrder() {
        assertEquals(listOf("flac24bit", "flac", "320k", "128k"), PlaybackLogic.qualityFallback("flac24bit"))
        assertEquals(listOf("320k", "128k"), PlaybackLogic.qualityFallback("320k"))
    }
    @Test fun sourceImportDeduplicatesPerBatchAndExistingState() {
        assertEquals(PlaybackLogic.ImportSummary(1, 2, 1), PlaybackLogic.importBatch(listOf("a", "a", "", "b"), setOf(sha("b"))))
    }
    @Test fun catalogIdentityUsesStableSourceScopedKey() {
        assertEquals(CatalogSearch.stableLocalId("kg","ABC"), CatalogSearch.stableLocalId("kg","ABC"))
        assertEquals("lx:kg:ABC", Track(source="kg",trackId="ABC",title="Song").catalogTrackKey)
    }
    private fun sha(s:String)=java.security.MessageDigest.getInstance("SHA-256").digest(s.toByteArray()).joinToString("") { "%02x".format(it) }
}
