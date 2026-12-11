# PureTune for Android

Native Kotlin and Jetpack Compose Android client (`com.buyikun.puretune`). The app keeps anonymous catalog search independent from account state and stores user LX scripts and source URLs encrypted with Android Keystore AES-GCM.

Build the debug APK with `gradle -p apps/android :app:assembleDebug` (JDK 17+ and Android SDK 35). GitHub Actions builds and uploads the APK. Windows behavior remains in the existing WPF project.

The project currently delivers the native shell, five-catalog search adapters, encrypted source vault with local/URL import, deduplication, enable toggles and priority ordering, an instruction-limited Rhino script protocol layer, quality/source fallback resolution, and resolved playback through a Media3 background session. Account login, recommendations/favorites, lyrics and seek controls, and complete LX crypto/buffer/zlib/timer compatibility remain follow-up MVP work.
