package com.buyikun.puretune.playback

import com.buyikun.puretune.model.Track

/** Queue navigation rules kept independent of Media3 for deterministic tests. */
class PlaybackQueue {
    private var entries: List<Track> = emptyList()
    private var current = -1
    @Synchronized fun set(tracks: List<Track>, selected: Track) { entries=tracks.toList();current=entries.indexOfFirst{it.catalogTrackKey==selected.catalogTrackKey}.takeIf{it>=0}?:0 }
    @Synchronized fun current(): Track? = entries.getOrNull(current)
    @Synchronized fun next(): Track? { if(entries.isEmpty())return null;current=(current+1)%entries.size;return entries[current] }
    @Synchronized fun previous(): Track? { if(entries.isEmpty())return null;current=if(current<=0)entries.lastIndex else current-1;return entries[current] }
    @Synchronized fun snapshot()=entries.toList()
}
