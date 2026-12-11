package com.buyikun.puretune

import android.app.Application
import com.buyikun.puretune.source.SourceVault

class PureTuneApp : Application() {
    lateinit var sourceVault: SourceVault
        private set
    override fun onCreate() { super.onCreate(); sourceVault = SourceVault(this) }
}
