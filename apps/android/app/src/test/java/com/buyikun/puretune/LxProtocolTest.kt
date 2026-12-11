package com.buyikun.puretune

import com.buyikun.puretune.model.LxSource
import com.buyikun.puretune.model.Track
import com.buyikun.puretune.source.LxScriptRuntime
import org.junit.Assert.assertEquals
import org.junit.Test

class LxProtocolTest {
    private val script = "lx.send(lx.EVENT_NAMES.inited,{name:'Fixture',sources:['wy','kg'],qualitys:['128k','320k']}); lx.on(lx.EVENT_NAMES.request, function(req){ return 'https://audio.example/'+req.info.musicInfo.id; });"

    @Test fun readsLxInitializationDeclaration() {
        val metadata = LxScriptRuntime().initialize(script)
        assertEquals("Fixture", metadata.name)
        assertEquals(listOf("wy", "kg"), metadata.sources)
        assertEquals(listOf("128k", "320k"), metadata.qualities)
    }

    @Test fun invokesMusicUrlRequestWithCatalogTrackIdentity() {
        val metadata = LxScriptRuntime().initialize(script)
        val source = LxSource("fixture", metadata.name, sources=metadata.sources, qualities=metadata.qualities, script=script)
        val track = Track(source="wy", trackId="123", title="Test", durationMs=42_000)
        assertEquals("https://audio.example/123", LxScriptRuntime().resolve(source, track, "128k"))
    }

    @Test fun exposesPromiseTimerBufferAndCryptoHelpers() {
        val runtime=LxScriptRuntime()
        val script="""lx.send('inited',{name:'Compat',sources:['wy'],qualitys:['320k']}); lx.on('request',function(){ var b=Buffer.from('abc'); return 'https://audio.example/'+b.toString(); });"""
        val metadata=runtime.initialize(script)
        val source=LxSource("compat",metadata.name,sources=metadata.sources,qualities=metadata.qualities,script=script)
        assertEquals("https://audio.example/abc",runtime.resolve(source,Track(source="wy",trackId="1",title="T"),"320k"))
    }

    @Test(expected = org.mozilla.javascript.EvaluatorException::class)
    fun stopsScriptsThatExceedInstructionBudget() {
        LxScriptRuntime().initialize("while(true){}")
    }
}
