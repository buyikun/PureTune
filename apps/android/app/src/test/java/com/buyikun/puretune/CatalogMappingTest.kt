package com.buyikun.puretune

import com.buyikun.puretune.catalog.CatalogSearch
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class CatalogMappingTest {
    private val mapper=CatalogSearch()
    @Test fun mapsAllFiveCatalogShapesToStableIdentityAndFields(){
        val fixtures=mapOf(
            "wy" to """{"result":{"songs":[{"id":123,"name":"Song","dt":201000,"artists":[{"name":"Artist"}],"album":{"picUrl":"https://img/wy"}}]}}""",
            "kw" to """{"abslist":[{"MUSICRID":"MUSIC_456","SONGNAME":"Song","ARTIST":"Artist","DURATION":"201","web_albumpic_short":"https://img/kw"}]}""",
            "kg" to """{"data":{"lists":[{"Grp":[{"FileHash":"hash1","SongName":"Song","SingerName":"Artist","Duration":"201","Image":"https://img/kg"}]}]}}""",
            "mg" to """{"songResultData":{"result":[{"copyrightId":"789","name":"Song","duration":201000,"singers":[{"name":"Artist"}],"imgItems":[{"img":"https://img/mg"}]}]}}""",
            "tx" to """{"req":{"data":{"body":{"song":{"list":[{"songmid":"mid1","id":789,"name":"Song","interval":201,"singer":[{"name":"Artist"}],"album":{"mid":"alb1","name":"Album"}}]}}}}}"""
        )
        fixtures.forEach{(source,json)->val track=mapper.mapResponse(source,JSONObject(json)).single();assertEquals("lx:$source:${track.trackId}",track.catalogTrackKey);assertEquals("Song",track.title);assertTrue(track.artist.contains("Artist"));assertEquals(201000,track.durationMs);if(source=="tx"){assertEquals("mid1",track.trackId);assertEquals("mid1",track.externalId);assertEquals("789",org.json.JSONObject(json).getJSONObject("req").getJSONObject("data").getJSONObject("body").getJSONObject("song").getJSONArray("list").getJSONObject(0).getLong("id").toString());assertEquals("Album",track.album);assertEquals("https://y.gtimg.cn/music/photo_new/T002R300x300M000alb1.jpg",track.coverUrl)}}
    }
    @Test fun flattensAndDeduplicatesKugouGroups(){val result=mapper.mapResponse("kg",JSONObject("""{"data":{"lists":[{"Grp":[{"FileHash":"x","SongName":"A"},{"FileHash":"x","SongName":"A"},{"FileHash":"y","SongName":"B"}]}]}}"""));assertEquals(listOf("x","y"),result.map{it.trackId})}
    @Test fun mapsKugouMobileSearchResponse(){val track=mapper.mapResponse("kg",JSONObject("""{"data":{"info":[{"hash":"hash-new","songname":"晴天","singername":"周杰伦","duration":269,"img":"https://img/kg"}]}}""")).single();assertEquals("hash-new",track.trackId);assertEquals("晴天",track.title);assertEquals("周杰伦",track.artist);assertEquals(269000,track.durationMs)}
    @Test fun emptyKugouResponseIsExplicit(){val error=runCatching{mapper.mapResponse("kg",JSONObject("""{"data":{"lists":[]}}"""))}.exceptionOrNull();assertTrue(error?.message.orEmpty().contains("酷狗"))}
}
