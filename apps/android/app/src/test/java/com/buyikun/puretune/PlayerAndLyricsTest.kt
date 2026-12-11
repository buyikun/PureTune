package com.buyikun.puretune

import com.buyikun.puretune.model.Track
import com.buyikun.puretune.playback.PlaybackQueue
import com.buyikun.puretune.playback.LrcParser
import org.junit.Assert.*
import org.junit.Test

class PlayerAndLyricsTest {
 @Test fun queueWrapsAndStartsAtSelectedTrack(){val q=PlaybackQueue();val a=Track(source="wy",trackId="1",title="A");val b=Track(source="wy",trackId="2",title="B");q.set(listOf(a,b),b);assertEquals("2",q.current()?.trackId);assertEquals("1",q.next()?.trackId);assertEquals("2",q.previous()?.trackId)}
 @Test fun parsesMultipleLrcTimestampsAndLocatesCurrentLine(){val lines=LrcParser.parse("[00:01.2][00:02.30]hello\n[00:03.000]world");assertEquals(listOf(1200L,2300L,3000L),lines.map{it.timeMs});assertEquals(1,LrcParser.activeIndex(lines,2500))}
}
