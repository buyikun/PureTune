package com.buyikun.puretune.playback

import androidx.media3.exoplayer.ExoPlayer
import android.media.audiofx.Equalizer
import androidx.media3.session.MediaSession
import androidx.media3.session.MediaSessionService

class PlaybackService : MediaSessionService() {
    private var session: MediaSession? = null
    private var equalizer: Equalizer? = null
    companion object { @Volatile var activeService: PlaybackService? = null; private set }
    override fun onCreate() {
        super.onCreate()
        activeService = this
        val player = ExoPlayer.Builder(this).build()
        player.addListener(object : androidx.media3.common.Player.Listener {
            override fun onAudioSessionIdChanged(audioSessionId: Int) {
                equalizer?.release(); equalizer = if (audioSessionId > 0) runCatching { Equalizer(0, audioSessionId).apply { enabled = true } }.getOrNull() else null
            }
        })
        session = MediaSession.Builder(this, player).build()
    }
    override fun onGetSession(controllerInfo: MediaSession.ControllerInfo) = session
    fun setEqualizerEnabled(enabled: Boolean): Boolean = runCatching { equalizer?.enabled = enabled; equalizer != null }.getOrDefault(false)
    fun equalizerBands(): List<Triple<Int, Int, Int>> = runCatching { val eq=equalizer?:return emptyList(); (0 until eq.numberOfBands).map { band -> val range=eq.bandLevelRange;Triple(band,range[0].toInt(),range[1].toInt()) } }.getOrDefault(emptyList())
    fun setEqualizerBand(band:Int,level:Short):Boolean=runCatching{val eq=equalizer?:return false;eq.setBandLevel(band.toShort(),level);true}.getOrDefault(false)
    fun equalizerPresets():List<Pair<Int,String>> = runCatching { val eq=equalizer?:return emptyList();(0 until eq.numberOfPresets).map{it to eq.getPresetName(it.toShort())} }.getOrDefault(emptyList())
    fun setEqualizerPreset(preset:Int):Boolean=runCatching{val eq=equalizer?:return false;eq.usePreset(preset.toShort());true}.getOrDefault(false)
    override fun onDestroy() { activeService = null; equalizer?.release(); equalizer = null; session?.run { player.release(); release() }; session = null; super.onDestroy() }
}
