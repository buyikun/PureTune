package com.buyikun.puretune

import com.buyikun.puretune.playback.PlaybackQueue
import com.buyikun.puretune.playback.LrcParser
import org.junit.Assert.*
import org.junit.Test
import com.buyikun.puretune.account.AccountTrackLogic
import com.buyikun.puretune.model.Track

class PlayerAndLyricsTest {
    @Test fun interleavesDailySourcesDeduplicatesAndCapsAtThirty(){
        val wy=(0..19).map{Track(source="wy",trackId="$it",title="Song $it",artist="Artist",durationMs=100000)}
        val tx=(0..19).map{Track(source="tx",trackId="q$it",externalId="mid$it",title=if(it==1)"Song 0" else "QQ $it",artist="Artist",durationMs=100000)}
        val merged=AccountTrackLogic.mergeDaily(wy,tx)
        assertEquals(30,merged.size);assertEquals("wy",merged[0].source);assertEquals("tx",merged[1].source);assertEquals("wy",merged[2].source);assertEquals(1,merged.count{it.title=="Song 0"})
    }
    @Test fun qqFavoriteMappingRequiresExternalAndNumericSongIdentity(){
        assertEquals("123",AccountTrackLogic.qqFavoriteSongId(Track(source="tx",trackId="123",title="q",externalId="mid")))
        assertEquals(null,AccountTrackLogic.qqFavoriteSongId(Track(source="tx",trackId="",title="q",externalId="mid")))
        assertEquals(null,AccountTrackLogic.qqFavoriteSongId(Track(source="wy",trackId="123",title="n",externalId="")))
    }
 @Test fun queueWrapsAndStartsAtSelectedTrack(){val q=PlaybackQueue();val a=Track(source="wy",trackId="1",title="A");val b=Track(source="wy",trackId="2",title="B");q.set(listOf(a,b),b);assertEquals("2",q.current()?.trackId);assertEquals("1",q.next()?.trackId);assertEquals("2",q.previous()?.trackId)}
 @Test fun parsesMultipleLrcTimestampsAndLocatesCurrentLine(){val lines=LrcParser.parse("[00:01.2][00:02.30]hello\n[00:03.000]world");assertEquals(listOf(1200L,2300L,3000L),lines.map{it.timeMs});assertEquals(1,LrcParser.activeIndex(lines,2500))}
}
