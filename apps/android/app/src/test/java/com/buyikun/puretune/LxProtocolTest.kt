package com.buyikun.puretune

import com.buyikun.puretune.model.LxSource
import com.buyikun.puretune.model.Track
import com.buyikun.puretune.source.LxScriptRuntime
import org.junit.Assert.assertEquals
import org.junit.Test
import java.util.Base64
import java.util.zip.DeflaterOutputStream
import java.io.ByteArrayOutputStream

class LxProtocolTest {
    private val script = "lx.send(lx.EVENT_NAMES.inited,{name:'Fixture',sources:['wy','kg'],qualitys:['128k','320k']}); lx.on(lx.EVENT_NAMES.request, function(req){ return 'https://audio.example/'+req.info.musicInfo.id; });"

    @Test fun readsLxInitializationDeclaration() {
        val metadata = LxScriptRuntime().initialize(script)
        assertEquals("Fixture", metadata.name)
        assertEquals(listOf("wy", "kg"), metadata.sources)
        assertEquals(listOf("128k", "320k"), metadata.qualities)
    }

    @Test fun readsProductionObjectInitializationAndPlatformLocalQualities() {
        val fixture = """lx.send(lx.EVENT_NAMES.inited,{name:'真实格式',sources:{kw:{name:'酷我',actions:['musicUrl'],qualitys:['128k','320k']},kg:{name:'酷狗',actions:['musicUrl'],qualitys:['320k','flac']}},qualitys:['128k','320k','flac']}); lx.on(lx.EVENT_NAMES.request,function(req){if(req.action==='musicUrl')return 'https://audio.example/'+req.info.musicInfo.id;});"""
        val meta=LxScriptRuntime().initialize(fixture)
        assertEquals(listOf("kw","kg"),meta.sources)
        assertEquals(listOf("128k","320k","flac"),meta.qualities)
        val source=LxSource("prod",meta.name,sources=meta.sources,qualities=meta.qualities,script=fixture)
        assertEquals("https://audio.example/42",LxScriptRuntime().resolve(source,Track(source="kg",trackId="42",title="Song"),"320k"))
    }

    @Test fun invokesMusicUrlRequestWithCatalogTrackIdentity() {
        val metadata = LxScriptRuntime().initialize(script)
        val source = LxSource("fixture", metadata.name, sources=metadata.sources, qualities=metadata.qualities, script=script)
        val track = Track(source="wy", trackId="123", title="Test", durationMs=42_000)
        assertEquals("https://audio.example/123", LxScriptRuntime().resolve(source, track, "128k"))
    }

    @Test fun exposesPromiseTimerBufferAndCryptoHelpers() {
        val runtime=LxScriptRuntime()
        val script="""lx.send('inited',{name:'Compat',sources:['wy'],qualitys:['320k']}); lx.on('request',function(){ var b=lx.utils.buffer.Buffer.from('abc'); var digest=lx.utils.crypto.md5('abc'); var round=lx.utils.crypto.aesDecrypt('MDEyMzQ1Njc4OWFiY2RlZg==','MDEyMzQ1Njc4OWFiY2RlZg==',lx.utils.crypto.aesEncrypt('MDEyMzQ1Njc4OWFiY2RlZg==','MDEyMzQ1Njc4OWFiY2RlZg==','YWJj')); setTimeout(function(){},1); clearTimeout(1); return 'https://audio.example/'+b.toString()+'-'+digest+'-'+round; });"""
        val metadata=runtime.initialize(script)
        val source=LxSource("compat",metadata.name,sources=metadata.sources,qualities=metadata.qualities,script=script)
        assertEquals("https://audio.example/abc-900150983cd24fb0d6963f7d28e17f72-abc",runtime.resolve(source,Track(source="wy",trackId="1",title="T"),"320k"))
    }

    @Test(expected = org.mozilla.javascript.EvaluatorException::class)
    fun stopsScriptsThatExceedInstructionBudget() {
        LxScriptRuntime().initialize("while(true){}")
    }

    @Test fun zlibFixtureInflatesDeflatePayload(){
        val bytes=ByteArrayOutputStream().also{out->DeflaterOutputStream(out).use{it.write("fixture".toByteArray())}}.toByteArray()
        val encoded=Base64.getEncoder().encodeToString(bytes)
        val script="""lx.send('inited',{name:'z',sources:['wy'],qualitys:['320k']});lx.on('request',function(){return 'https://audio.example/'+lx.utils.zlib.inflate(Buffer.from('$encoded','base64'))});"""
        val runtime=LxScriptRuntime();val meta=runtime.initialize(script)
        assertEquals("https://audio.example/fixture",runtime.resolve(LxSource("z",meta.name,sources=meta.sources,qualities=meta.qualities,script=script),Track(source="wy",trackId="1",title="t"),"320k"))
    }
}
