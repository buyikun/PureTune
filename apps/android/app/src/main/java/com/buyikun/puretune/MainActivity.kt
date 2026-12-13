package com.buyikun.puretune

import android.os.Bundle
import android.provider.MediaStore
import android.Manifest
import android.content.pm.PackageManager
import android.content.ComponentName
import android.content.Intent
import android.net.Uri
import androidx.activity.ComponentActivity
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.compose.setContent
import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.ui.platform.LocalContext
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.lifecycle.lifecycleScope
import androidx.media3.common.Player
import androidx.media3.common.MediaItem
import androidx.media3.common.MediaMetadata
import androidx.media3.session.MediaController
import androidx.media3.session.SessionToken
import coil.compose.AsyncImage
import com.buyikun.puretune.catalog.CatalogSearch
import com.buyikun.puretune.model.Track
import com.buyikun.puretune.model.LxSource
import com.buyikun.puretune.source.LxScriptRuntime
import com.buyikun.puretune.source.SourceVault
import com.buyikun.puretune.playback.LxPlaybackResolver
import kotlinx.coroutines.launch

class MainActivity : ComponentActivity() {
    private val search by lazy { CatalogSearch() }
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.statusBarColor = android.graphics.Color.WHITE
        window.navigationBarColor = android.graphics.Color.WHITE
        setContent { PureTuneTheme { PureTuneHome(search) } }
    }
}

private val Ink = Color(0xFFFFFFFF)
private val SurfaceCard = Color(0xFFF5F5F7)
private val SurfaceRaised = Color(0xFFECECF0)
private val Mint = Color(0xFFFA2D48)
private val Warm = Color(0xFFFF375F)
private val Muted = Color(0xFF77777D)
private val TextPrimary = Color(0xFF1E1E28)
private val TextSecondary = Color(0xFF666672)
private val TextOnAccent = Color.White
private val ProgressTrack = Color(0xFFECECF0)

@Composable private fun PureTuneTheme(content: @Composable () -> Unit) {
    MaterialTheme(colorScheme = lightColorScheme(primary=Mint,background=Ink,surface=SurfaceCard,onSurface=Color(0xFF19191D),onBackground=Color(0xFF19191D)), content=content)
}

@Composable private fun PureTuneHome(catalogSearch: CatalogSearch) {
    val context=LocalContext.current
    val vault=(context.applicationContext as PureTuneApp).sourceVault
    val controllerFuture= remember(context) { MediaController.Builder(context,SessionToken(context,ComponentName(context,com.buyikun.puretune.playback.PlaybackService::class.java))).buildAsync() }
    DisposableEffect(controllerFuture) { onDispose { MediaController.releaseFuture(controllerFuture) } }
    var page by remember { mutableStateOf("主页") }
    var catalog by remember { mutableStateOf("all") }
    var query by remember { mutableStateOf("") }
    var tracks by remember { mutableStateOf(emptyList<Track>()) }
    var errors by remember { mutableStateOf(emptyList<String>()) }
    var busy by remember { mutableStateOf(false) }
    var selected by remember { mutableStateOf<Track?>(null) }
    var playbackStatus by remember { mutableStateOf("") }
    var requestedQuality by remember { mutableStateOf("320k") }
    var winningSourceId by remember { mutableStateOf<String?>(null) }
    var queue by remember { mutableStateOf(emptyList<Track>()) }
    val historyPrefs = remember(context) { context.getSharedPreferences("recent-tracks", android.content.Context.MODE_PRIVATE) }
    var recentTracks by remember { mutableStateOf(loadRecentTracks(historyPrefs)) }
    var positionMs by remember { mutableLongStateOf(0L) }
    var durationMs by remember { mutableLongStateOf(0L) }
    var isPlaying by remember { mutableStateOf(false) }
    val reportedTracks=remember{androidx.compose.runtime.mutableStateOf(emptySet<String>())}
    var reportStatus by remember{mutableStateOf("")}
    var lyrics by remember { mutableStateOf(emptyList<com.buyikun.puretune.playback.LyricLine>()) }
    var lyricStatus by remember { mutableStateOf("") }
    var likedKeys by remember { mutableStateOf(emptySet<String>()) }
    var favoriteTracks by remember { mutableStateOf(emptyList<Track>()) }
    var localTracks by remember { mutableStateOf(emptyList<Track>()) }
    var importText by remember { mutableStateOf("") }
    var importStatus by remember { mutableStateOf("") }
    var downloads by remember { mutableStateOf(emptyList<Track>()) }
    var playlistPreview by remember { mutableStateOf<com.buyikun.puretune.features.PlaylistPreview?>(null) }
    var privateLibraryEntries by remember { mutableStateOf(emptyList<String>()) }
    var privateLibraryStatus by remember { mutableStateOf("") }
    var eqEnabled by remember { mutableStateOf(true) }
    var eqBands by remember { mutableStateOf(emptyList<Triple<Int,Int,Int>>()) }
    var eqPresets by remember { mutableStateOf(emptyList<Pair<Int,String>>()) }
    var importedPlaylists by remember { mutableStateOf(emptyMap<String,com.buyikun.puretune.features.PlaylistPreview>()) }
    var playlistName by remember { mutableStateOf("") }
    var playlistStatus by remember { mutableStateOf("") }
    var updateStatus by remember { mutableStateOf("") }
    var downloadStatus by remember { mutableStateOf("") }
    val privateLibraryVault=remember(context){com.buyikun.puretune.features.PrivateLibraryVault(context)}
    val uiPrefs=remember(context){context.getSharedPreferences("ui-settings",android.content.Context.MODE_PRIVATE)}
    var settingsQuality by remember { mutableStateOf(uiPrefs.getString("quality","320k")?:"320k") }
    var settingsTheme by remember { mutableStateOf(uiPrefs.getString("theme","雅致红白")?:"雅致红白") }
    val localPermission = if (android.os.Build.VERSION.SDK_INT >= 33) Manifest.permission.READ_MEDIA_AUDIO else Manifest.permission.READ_EXTERNAL_STORAGE
    val localPermissionLauncher = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted -> if (granted) localTracks = scanLocalTracks(context) }
    var entitlementStatus by remember { mutableStateOf("网易云：未登录 · QQ 音乐：未登录") }
    var accountStatus by remember { mutableStateOf("未登录") }
    val scope = rememberCoroutineScope()
    LaunchedEffect(Unit) {
        val prefs=context.getSharedPreferences("imported-playlists",0)
        importedPlaylists=prefs.all.keys.filterNot{it.endsWith(":title")}.mapNotNull { id -> runCatching { val arr=org.json.JSONArray(prefs.getString(id,"[]")); val rows=(0 until arr.length()).mapNotNull{arr.optJSONObject(it)}.map{row->Track(source=row.optString("source"),trackId=row.optString("id"),title=row.optString("title"),artist=row.optString("artist"),album=row.optString("album"),durationMs=row.optLong("duration"),coverUrl=row.optString("cover"),mediaMid=row.optString("media"),externalId=row.optString("external"))}; com.buyikun.puretune.features.PlaylistPreview("local",id,prefs.getString("$id:title",id)?:id,rows) }.getOrNull() }.associateBy{it.id}
    }
    fun play(track:Track,startAfterSourceId:String?=null) {
        if(track.source=="local") {
            selected=track; queue=listOf(track); playbackStatus="本地曲库"; positionMs=0
            controllerFuture.addListener({ runCatching { val c=controllerFuture.get(); c.setMediaItem(MediaItem.Builder().setUri(track.externalId).setMediaMetadata(MediaMetadata.Builder().setTitle(track.title).setArtist(track.artist).build()).build()); c.prepare(); c.play() }.onFailure{playbackStatus="本地文件无法播放：${it.message}"} },java.util.concurrent.Executor{it.run()})
            return
        }
        if(queue.none{it.catalogTrackKey==track.catalogTrackKey}) queue=listOf(track)
        selected=track; recentTracks=(listOf(track)+recentTracks.filterNot{it.catalogTrackKey==track.catalogTrackKey}).take(30); saveRecentTracks(historyPrefs,recentTracks); positionMs=0; lyrics=emptyList(); lyricStatus="正在加载歌词…"; playbackStatus="正在解析音源…"
        scope.launch {
            runCatching { kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO){LxPlaybackResolver(vault).resolve(track,requestedQuality,startAfterSourceId)} }
                .onSuccess { resolved -> controllerFuture.addListener({ runCatching {
                    val controller=controllerFuture.get()
                    val metadata=MediaMetadata.Builder().setTitle(track.title).setArtist(track.artist).apply{if(track.coverUrl.isNotBlank())setArtworkUri(android.net.Uri.parse(track.coverUrl))}.build()
                    controller.setMediaItem(MediaItem.Builder().setUri(resolved.url).setMediaMetadata(metadata).build());controller.prepare();controller.play()
                    winningSourceId=resolved.sourceId;playbackStatus="${resolved.sourceName} · ${resolved.quality}"
                }.onFailure{playbackStatus="播放启动失败：${it.message}"} },java.util.concurrent.Executor{it.run()}) }
                .onFailure { playbackStatus=it.message?:"音源解析失败" }
        }
    }
    fun loadRecommendations() {
        scope.launch {
            val result = runCatching { kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) { com.buyikun.puretune.account.AccountRepository(context).dailyRecommendations() } }
            result.onSuccess { recommended ->
                tracks = recommended
                queue = recommended
                if (recommended.isNotEmpty()) play(recommended.first()) else playbackStatus = "暂无每日推荐"
            }.onFailure { playbackStatus = "推荐获取失败：${it.message}" }
        }
    }
    DisposableEffect(controllerFuture) {
        val listener=object:Player.Listener {
            override fun onIsPlayingChanged(value:Boolean){isPlaying=value}
            override fun onMediaItemTransition(item:MediaItem?,reason:Int){ val c=runCatching{controllerFuture.get()}.getOrNull();positionMs=0;durationMs=c?.duration?.takeIf{it>0}?:0 }
        }
        val tick=android.os.Handler(android.os.Looper.getMainLooper()); val poll=object:Runnable{override fun run(){val active=runCatching{controllerFuture.get()}.getOrNull();if(active!=null){positionMs=active.currentPosition.coerceAtLeast(0);durationMs=active.duration.takeIf{it>0}?:0;isPlaying=active.isPlaying;val playingTrack=selected;if(playingTrack!=null&&active.isPlaying&&active.currentPosition>=10_000&&playingTrack.source=="wy"&&playingTrack.catalogTrackKey !in reportedTracks.value){reportedTracks.value=reportedTracks.value+playingTrack.catalogTrackKey;scope.launch{val success=kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO){com.buyikun.puretune.account.AccountRepository(context).reportNeteasePlay(playingTrack,(active.currentPosition/1000).toInt())};reportStatus=if(success)"已向网易云上报播放" else "播放上报未完成"}}};tick.postDelayed(this,500)}}
        controllerFuture.addListener({runCatching{controllerFuture.get().addListener(listener);tick.post(poll)}},java.util.concurrent.Executor{it.run()})
        onDispose{tick.removeCallbacks(poll);runCatching{controllerFuture.get().removeListener(listener)}}
    }
    Scaffold(containerColor=Ink, bottomBar={
        Column(Modifier.background(Ink)) {
            selected?.let { track -> MiniPlayer(track, isPlaying, positionMs, durationMs, onToggle={runCatching{val c=controllerFuture.get();if(c.isPlaying)c.pause()else c.play()}}, onClick={page="正在播放"}) }
            NavigationBar(containerColor=Ink, contentColor=Mint) {
                listOf("主页","每日推荐","搜索","歌单","我的").forEach { label -> NavigationBarItem(selected=page==label,onClick={page=label},icon={Text(when(label){"主页"->"⌂";"每日推荐"->"★";"搜索"->"⌕";"歌单"->"♫";else->"●"})},label={Text(label)},colors=NavigationBarItemDefaults.colors(selectedIconColor=Mint,selectedTextColor=Mint,indicatorColor=SurfaceCard,unselectedTextColor=Color.Gray)) }
            }
        }
    }) { padding ->
        AnimatedContent(page, modifier=Modifier.padding(padding), transitionSpec={fadeIn() togetherWith fadeOut()}, label="pages") { current ->
            when(current) {
                "主页", "每日推荐", "搜索" -> {
                    val searching = current == "搜索"
                    val daily = current == "每日推荐"
                    Column(Modifier.fillMaxSize().background(Ink).padding(horizontal=20.dp)) {
                        Column(Modifier.weight(1f).fillMaxWidth().verticalScroll(rememberScrollState())) {
                            Spacer(Modifier.height(20.dp))
                            Row(Modifier.fillMaxWidth(), verticalAlignment=Alignment.Bottom, horizontalArrangement=Arrangement.SpaceBetween) {
                                Column { Text(if(searching) "曲库搜索" else if (daily) "每日推荐" else "${greeting()}，听点喜欢的", style=MaterialTheme.typography.headlineMedium, fontWeight=FontWeight.Bold); Text(if(searching) "跨目录发现你想听的音乐" else if (daily) "今天为你精选的音乐" else "把喜欢的声音，留在日常",color=Muted) }
                                if (!searching) Text("今日 · ${java.time.LocalDate.now().monthValue}.${java.time.LocalDate.now().dayOfMonth}", color=Warm, style=MaterialTheme.typography.labelMedium)
                            }
                            Spacer(Modifier.height(18.dp))
                            Row(Modifier.fillMaxWidth().clip(RoundedCornerShape(18.dp)).background(SurfaceCard).padding(horizontal=14.dp),verticalAlignment=Alignment.CenterVertically) {
                                TextField(query,{query=it},modifier=Modifier.weight(1f),placeholder={Text("搜索歌曲、歌手或专辑")},singleLine=true,colors=TextFieldDefaults.colors(focusedContainerColor=Color.Transparent,unfocusedContainerColor=Color.Transparent,focusedIndicatorColor=Color.Transparent,unfocusedIndicatorColor=Color.Transparent))
                                TextButton(enabled=!busy,onClick={if(query.isNotBlank()){busy=true;scope.launch{runCatching{catalogSearch.search(catalog,query)}.onSuccess{tracks=it.tracks;errors=it.errors}.onFailure{errors=listOf(it.message?:"搜索失败")};busy=false}}}) { Text("搜索") }
                            }
                            Spacer(Modifier.height(10.dp)); Row(Modifier.horizontalScroll(rememberScrollState()),horizontalArrangement=Arrangement.spacedBy(8.dp)) { listOf("all" to "混合","wy" to "网易","kw" to "酷我","tx" to "QQ","kg" to "酷狗","mg" to "咪咕").forEach{(id,label)->FilterChip(selected=catalog==id,onClick={catalog=id},label={Text(label)},colors=FilterChipDefaults.filterChipColors(selectedContainerColor=Mint,selectedLabelColor=Ink))} }
                            if(busy) LinearProgressIndicator(Modifier.fillMaxWidth(), color=Mint)
                            errors.forEach{Text(it,color=Color(0xFFB42332),style=MaterialTheme.typography.bodySmall,modifier=Modifier.padding(vertical=4.dp))}
                            if(playbackStatus.isNotBlank()) Text(playbackStatus,color=Mint,style=MaterialTheme.typography.bodySmall,modifier=Modifier.padding(top=8.dp))
                            if ((!searching || daily) && query.isBlank() && tracks.isEmpty()) {
                                Spacer(Modifier.height(18.dp)); DailyBanner(onClick={loadRecommendations()})
                                Spacer(Modifier.height(22.dp)); SectionHeading("为你推荐", "精选入口")
                                LazyRow(Modifier.padding(top=12.dp),horizontalArrangement=Arrangement.spacedBy(12.dp)) {
                                    items(3) { index ->
                                        val title=listOf("每日推荐","最近播放","我的收藏")[index]; val subtitle=listOf("双账号 · 今日精选","接着上次听","你的心动歌单")[index]
                                        val cover=when(index){0->tracks.firstOrNull()?.coverUrl.orEmpty();1->recentTracks.firstOrNull()?.coverUrl.orEmpty();else->recentTracks.getOrNull(1)?.coverUrl.orEmpty()}
                                        PlaylistCard(title,subtitle,cover,onClick={when(index){0->loadRecommendations();1->recentTracks.firstOrNull()?.let(::play)?:run{page="最近播放"};else->page="我的"}})
                                    }
                                }
                                Spacer(Modifier.height(22.dp)); SectionHeading("快捷入口", "常用功能")
                                Column(Modifier.padding(top=12.dp),verticalArrangement=Arrangement.spacedBy(10.dp)) {
                                    Row(horizontalArrangement=Arrangement.spacedBy(10.dp)) { QuickEntry("最近播放","${recentTracks.size} 首曲目","◷",{page="最近播放"}); QuickEntry("歌单导入","链接 / 分享口令","⇧",{page="歌单导入"}) }
                                    Row(horizontalArrangement=Arrangement.spacedBy(10.dp)) { QuickEntry("本地曲库","设备中的音乐","♫",{page="本地曲库"}); QuickEntry("音源管理","管理播放来源","♬",{page="音源"}) }
                                }
                                Spacer(Modifier.height(22.dp)); SectionHeading("最近播放", "查看全部", {page="最近播放"})
                                if(recentTracks.isEmpty()) RecentEmptyCard() else recentTracks.take(4).forEachIndexed { index,recent -> TrackRow(recent,liked=recent.catalogTrackKey in likedKeys,onClick={play(recent)},compactCover=index>0) }
                            } else if (searching && query.isBlank()) {
                                Spacer(Modifier.height(24.dp)); SectionHeading("热门曲库", "选择音源后搜索")
                                SearchHintCard()
                            } else if (!busy && tracks.isEmpty()) EmptySearchState()
                        }
                        if (searching && tracks.isNotEmpty()) {
                            Text("搜索结果 · ${tracks.size} 首",style=MaterialTheme.typography.titleMedium,fontWeight=FontWeight.Bold,modifier=Modifier.padding(top=12.dp,bottom=6.dp))
                            LazyColumn(Modifier.weight(1f),contentPadding=PaddingValues(bottom=12.dp),verticalArrangement=Arrangement.spacedBy(8.dp)) { items(tracks,key={it.catalogTrackKey}){track->TrackRow(track,liked=track.catalogTrackKey in likedKeys,onClick={play(track)},onFavorite={desired->scope.launch{val ok=kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO){com.buyikun.puretune.account.AccountRepository(context).toggleFavorite(track,desired)};if(ok)likedKeys=if(desired)likedKeys+track.catalogTrackKey else likedKeys-track.catalogTrackKey else accountStatus="收藏操作失败：请检查登录状态与 QQ songId"}})} }
                        }
                    }
                }
                "音源" -> SourcePage((LocalContext.current.applicationContext as PureTuneApp).sourceVault)
                "歌单" -> PlaylistHomePage(importedPlaylists.values.toList(), recentTracks, favoriteTracks, playlistName, { playlistName=it }, playlistStatus, onCreate={
                    val name=playlistName.trim()
                    if(name.isBlank()) playlistStatus="请先输入歌单名称" else {
                        val id="local-${java.util.UUID.randomUUID()}"
                val p=com.buyikun.puretune.features.PlaylistPreview("local",id,name,emptyList())
                        importedPlaylists=importedPlaylists+(id to p)
                        context.getSharedPreferences("imported-playlists",0).edit().putString(id,org.json.JSONArray().toString()).putString("$id:title",name).apply()
                        playlistName="";playlistStatus="已创建歌单：$name"
                    }
                }, onPlay={play(it)}, onImport={page="歌单导入"}, onFavorites={page="我的收藏"})
                "我的" -> AccountPage(accountStatus, entitlementStatus, reportStatus,
                    onCookies={platform,cookies->scope.launch {
                        val repo=com.buyikun.puretune.account.AccountRepository(context)
                        val result=runCatching{kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO){repo.login(platform,cookies)}}
                        accountStatus=result.fold({it},{"登录失败：${it.message}"})
                        entitlementStatus=runCatching{kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO){"网易云：${repo.neteaseEntitlement().display} · QQ 音乐：${repo.qqEntitlement().display}"}}.getOrDefault("权益状态暂不可用")
                    }}, liked=likedKeys,
                    onNavigate={page=if(it=="音源管理")"音源" else it},
                    onSync={scope.launch {
                        val result=runCatching{kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO){com.buyikun.puretune.account.AccountRepository(context).syncFavorites()}}
                        result.onSuccess{likedKeys=it;favoriteTracks=(recentTracks+tracks).distinctBy{track->track.catalogTrackKey}.filter{track->track.catalogTrackKey in it||"${track.source}:${track.trackId}" in it};accountStatus="收藏已同步 · ${it.size} 首（当前可见 ${favoriteTracks.size} 首）"}.onFailure{accountStatus="同步失败：${it.message}"}
                    }},
                    onRecommendations={scope.launch {
                        val result=runCatching{kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO){com.buyikun.puretune.account.AccountRepository(context).dailyRecommendations()}}
                        result.onSuccess{tracks=it;queue=it;if(it.isNotEmpty())play(it.first());page="正在播放"}.onFailure{accountStatus="推荐获取失败：${it.message}"}
                    }}, updateStatus=updateStatus, onCheckUpdate={checkForUpdate(context,scope,{updateStatus=it})})
                "正在播放" -> PlayerPage(selected,playbackStatus,requestedQuality,positionMs,durationMs,isPlaying,lyrics,lyricStatus,onSeek={runCatching{controllerFuture.get().seekTo(it)}},onToggle={runCatching{val c=controllerFuture.get();if(c.isPlaying)c.pause()else c.play()}},onNext={val i=queue.indexOfFirst{it.catalogTrackKey==selected?.catalogTrackKey};queue.getOrNull((i+1).mod(queue.size.coerceAtLeast(1)))?.let(::play)},onPrevious={val i=queue.indexOfFirst{it.catalogTrackKey==selected?.catalogTrackKey};queue.getOrNull(if(i<=0)queue.lastIndex else i-1)?.let(::play)},onQuality={requestedQuality=it;selected?.let{track->play(track)}},onSwitch={selected?.let{track->play(track,winningSourceId)}},onBack={page="主页"})
                else -> UtilityPage(page, recentTracks, likedKeys.size, onOpen={page=it}, onPlay={play(it)}, localTracks=localTracks, onScan={ if(androidx.core.content.ContextCompat.checkSelfPermission(context,localPermission)==PackageManager.PERMISSION_GRANTED) localTracks=scanLocalTracks(context) else localPermissionLauncher.launch(localPermission) }, importText=importText, onImportText={importText=it}, importStatus=importStatus, preview=playlistPreview,onImport={ scope.launch { importStatus="正在联系歌单平台…";runCatching{kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO){com.buyikun.puretune.features.PlaylistImporter().parse(importText)}}.onSuccess{playlistPreview=it;importStatus="${it.title} · ${it.tracks.size} 首，可预览并加入本地歌单"}.onFailure{importStatus="解析失败：${it.message}"} } }, onDownload={ track -> scope.launch { downloadStatus="正在下载 ${track.title}…";runCatching{kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO){val resolved=LxPlaybackResolver(vault).resolve(track,settingsQuality);val dir=java.io.File(context.getExternalFilesDir(android.os.Environment.DIRECTORY_MUSIC),"PureTune").apply{mkdirs()};val file=java.io.File(dir,"${track.trackId.replace(Regex("[^\\w-]"),"_")}.mp3");val request=okhttp3.Request.Builder().url(resolved.url).build();okhttp3.OkHttpClient().newCall(request).execute().use{response->require(response.isSuccessful){"下载 HTTP ${response.code}"};file.outputStream().use{out->response.body?.byteStream()?.copyTo(out)?:error("空音频")}};file.absolutePath}}.onSuccess{ downloads=downloads+(track.copy(source="local",externalId=it));downloadStatus="已完成：${track.title}";localTracks=scanLocalTracks(context) }.onFailure{downloadStatus="下载失败：${it.message}"} } }, downloads=downloads, quality=settingsQuality, onQuality={settingsQuality=it;uiPrefs.edit().putString("quality",it).apply()}, theme=settingsTheme, onTheme={settingsTheme=it;uiPrefs.edit().putString("theme",it).apply()},privateLibraryVault=privateLibraryVault,privateEntries=privateLibraryEntries,privateStatus=privateLibraryStatus,onConnectPrivate={url,user,password-> scope.launch { runCatching { val settings=com.buyikun.puretune.features.WebDavSettings(url.trim(),user,password);privateLibraryVault.save(settings);kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO){com.buyikun.puretune.features.WebDavLibrary().list(settings)} }.onSuccess{privateLibraryEntries=it;privateLibraryStatus="连接成功 · ${it.size} 个目录/文件"}.onFailure{privateLibraryStatus="连接失败：${it.message}"} } },eqEnabled=eqEnabled,onEqualizer={enabled->eqEnabled=enabled;controllerFuture.addListener({runCatching{com.buyikun.puretune.playback.PlaybackService.activeService?.setEqualizerEnabled(enabled);eqBands=com.buyikun.puretune.playback.PlaybackService.activeService?.equalizerBands().orEmpty();eqPresets=com.buyikun.puretune.playback.PlaybackService.activeService?.equalizerPresets().orEmpty()}},java.util.concurrent.Executor{it.run()})},eqBands=eqBands,eqPresets=eqPresets,onBandLevel={band,level->com.buyikun.puretune.playback.PlaybackService.activeService?.setEqualizerBand(band,level)},onPreset={preset->com.buyikun.puretune.playback.PlaybackService.activeService?.setEqualizerPreset(preset)},onAddPlaylist={p->importedPlaylists=importedPlaylists+(p.id to p);context.getSharedPreferences("imported-playlists",0).edit().putString("${p.id}:title",p.title).putString(p.id,org.json.JSONArray().also{array->p.tracks.forEach{t->array.put(org.json.JSONObject().put("source",t.source).put("id",t.trackId).put("title",t.title).put("artist",t.artist).put("album",t.album).put("duration",t.durationMs).put("cover",t.coverUrl).put("media",t.mediaMid).put("external",t.externalId))}}.toString()).apply();importStatus="已导入歌单：${p.title}"},downloadStatus=downloadStatus)
            }
        }
    }
}

@Composable private fun SectionHeading(title:String, action:String, onAction:(()->Unit)?=null) { Row(Modifier.fillMaxWidth(),verticalAlignment=Alignment.CenterVertically,horizontalArrangement=Arrangement.SpaceBetween){Text(title,style=MaterialTheme.typography.titleLarge,fontWeight=FontWeight.Bold);Text(action,color=Muted,style=MaterialTheme.typography.labelMedium,modifier=if(onAction!=null)Modifier.clickable(onClick=onAction).padding(4.dp)else Modifier.padding(4.dp))} }
@Composable private fun DailyBanner(onClick:()->Unit) { Box(Modifier.fillMaxWidth().height(184.dp).clip(RoundedCornerShape(24.dp)).background(Brush.linearGradient(listOf(Color(0xFFFA2D48),Color(0xFFF04458),Color(0xFFFF8A96)))).clickable(onClick=onClick)) { Box(Modifier.align(Alignment.CenterEnd).size(180.dp).offset(x=26.dp).clip(RoundedCornerShape(90.dp)).background(Color.White.copy(alpha=.07f))); Column(Modifier.align(Alignment.CenterStart).padding(horizontal=22.dp,vertical=18.dp)) { Text("PURETUNE  ·  DAILY MIX", color=TextOnAccent, style=MaterialTheme.typography.labelMedium, fontWeight=FontWeight.Bold); Text("每日推荐", color=TextOnAccent, style=MaterialTheme.typography.headlineLarge, fontWeight=FontWeight.Bold, modifier=Modifier.padding(top=8.dp)); Text("从熟悉的旋律开始今天", color=TextOnAccent.copy(alpha=.9f), modifier=Modifier.padding(top=4.dp)); Row(Modifier.padding(top=14.dp).clip(RoundedCornerShape(20.dp)).background(Color.White.copy(alpha=.2f)).padding(horizontal=14.dp,vertical=7.dp),verticalAlignment=Alignment.CenterVertically){Text("▶",color=TextOnAccent,style=MaterialTheme.typography.labelMedium);Text(" 立即聆听", color=TextOnAccent, fontWeight=FontWeight.SemiBold)} } } }
@Composable private fun PlaylistCard(title:String, subtitle:String, cover:String, onClick:()->Unit) { Column(Modifier.width(154.dp).clip(RoundedCornerShape(18.dp)).background(SurfaceCard).clickable(onClick=onClick).padding(9.dp)) { Box(Modifier.fillMaxWidth().height(136.dp).clip(RoundedCornerShape(14.dp)).background(SurfaceRaised)) { if(cover.isNotBlank()) AsyncImage(cover,contentDescription=null,modifier=Modifier.fillMaxSize()) else Box(Modifier.fillMaxSize().background(Brush.linearGradient(listOf(Color(0xFFFA2D48),Color(0xFFFF9AA6))))){ Text(if(title=="最近播放")"◷" else "♫", color=TextOnAccent, style=MaterialTheme.typography.headlineLarge, modifier=Modifier.align(Alignment.Center)) };Box(Modifier.align(Alignment.BottomEnd).padding(8.dp).size(34.dp).clip(RoundedCornerShape(17.dp)).background(Mint),contentAlignment=Alignment.Center){Text("▶",color=TextOnAccent,style=MaterialTheme.typography.labelMedium)} }; Text(title, fontWeight=FontWeight.SemiBold, maxLines=1, modifier=Modifier.padding(top=9.dp)); Text(subtitle, color=Muted, style=MaterialTheme.typography.labelSmall, maxLines=1) } }
@Composable private fun RowScope.QuickEntry(title:String, subtitle:String, icon:String, onClick:()->Unit) { Row(Modifier.weight(1f).height(76.dp).clip(RoundedCornerShape(17.dp)).background(SurfaceCard).clickable(onClick=onClick).padding(horizontal=13.dp,vertical=11.dp), verticalAlignment=Alignment.CenterVertically) { Box(Modifier.size(42.dp).clip(RoundedCornerShape(14.dp)).background(SurfaceRaised),contentAlignment=Alignment.Center){Text(icon,color=Mint,style=MaterialTheme.typography.titleLarge)}; Column(Modifier.padding(start=10.dp)) { Text(title, fontWeight=FontWeight.SemiBold, maxLines=1); Text(subtitle, color=Muted, style=MaterialTheme.typography.labelSmall,maxLines=1) } } }
@Composable private fun RecentEmptyCard() { Row(Modifier.fillMaxWidth().padding(top=10.dp,bottom=16.dp).clip(RoundedCornerShape(18.dp)).background(SurfaceCard).padding(18.dp),verticalAlignment=Alignment.CenterVertically){Box(Modifier.size(48.dp).clip(RoundedCornerShape(15.dp)).background(SurfaceRaised),contentAlignment=Alignment.Center){Text("◷",color=Mint,style=MaterialTheme.typography.headlineSmall)};Column(Modifier.padding(start=14.dp)){Text("从一首歌开始",fontWeight=FontWeight.SemiBold);Text("听过的音乐会收录在这里，随时接着听。",color=Muted,style=MaterialTheme.typography.bodySmall)} } }
@Composable private fun SearchHintCard() { Row(Modifier.fillMaxWidth().padding(top=12.dp).clip(RoundedCornerShape(18.dp)).background(SurfaceCard).padding(18.dp),verticalAlignment=Alignment.CenterVertically){Text("⌕",color=Mint,style=MaterialTheme.typography.headlineMedium);Column(Modifier.padding(start=14.dp)){Text("海量曲库，随心搜索",fontWeight=FontWeight.SemiBold);Text("输入歌名、歌手或专辑名开始发现",color=Muted,style=MaterialTheme.typography.bodySmall)} } }
@Composable private fun EmptySearchState() { Column(Modifier.fillMaxWidth().padding(vertical=44.dp), horizontalAlignment=Alignment.CenterHorizontally) { Text("⌕", color=Mint, style=MaterialTheme.typography.displaySmall); Text("还没有找到相关歌曲", style=MaterialTheme.typography.titleMedium, fontWeight=FontWeight.SemiBold); Text("换个关键词试试，或切换音源", color=Muted, style=MaterialTheme.typography.bodySmall) } }
@Composable private fun TrackRow(track:Track,liked:Boolean=false,onClick:()->Unit,onFavorite:(Boolean)->Unit={},compactCover:Boolean=false) { Row(Modifier.fillMaxWidth().clip(RoundedCornerShape(16.dp)).background(SurfaceCard).clickable(onClick=onClick).padding(10.dp),verticalAlignment=Alignment.CenterVertically) { Box(Modifier.size(if(compactCover)54.dp else 62.dp).clip(RoundedCornerShape(12.dp)).background(SurfaceRaised)){AsyncImage(track.coverUrl,contentDescription=null,modifier=Modifier.fillMaxSize());if(track.coverUrl.isBlank())Text("♫",color=Mint,modifier=Modifier.align(Alignment.Center))}; Column(Modifier.weight(1f).padding(start=12.dp)) { Text(track.title.ifBlank { "未知歌曲" }, maxLines=1, fontWeight=FontWeight.SemiBold); Text("${track.artist.ifBlank { "未知歌手" }} · ${track.album.ifBlank { CatalogSearch.displayName(track.source) }}", color=Muted, maxLines=1, style=MaterialTheme.typography.bodySmall); Text(CatalogSearch.displayName(track.source), color=Mint, style=MaterialTheme.typography.labelSmall) }; Text(if(track.durationMs>0) "${track.durationMs/60000}:${((track.durationMs/1000)%60).toString().padStart(2,'0')}" else "--:--", color=Color.Gray, style=MaterialTheme.typography.labelSmall); Text(if(liked)"♥" else "♡",color=if(liked)Warm else Mint,modifier=Modifier.clickable{onFavorite(!liked)}.padding(horizontal=9.dp,vertical=8.dp)); Text("▶",color=Mint,modifier=Modifier.clickable(onClick=onClick).padding(horizontal=5.dp)) } }

@Composable private fun MiniPlayer(track:Track,playing:Boolean,position:Long,duration:Long,onToggle:()->Unit,onClick:()->Unit) { Row(Modifier.fillMaxWidth().padding(horizontal=12.dp,vertical=4.dp).clip(RoundedCornerShape(18.dp)).background(SurfaceCard).clickable(onClick=onClick).padding(10.dp),verticalAlignment=Alignment.CenterVertically){AsyncImage(track.coverUrl,null,Modifier.size(42.dp).clip(RoundedCornerShape(12.dp)));Column(Modifier.weight(1f).padding(horizontal=10.dp)){Text(track.title,maxLines=1);Text(track.artist,color=Muted,style=MaterialTheme.typography.labelSmall)};Column(horizontalAlignment=Alignment.CenterHorizontally){Text(if(playing)"Ⅱ" else "▶",color=Mint,modifier=Modifier.clickable(onClick=onToggle).padding(10.dp));LinearProgressIndicator(progress={if(duration>0)(position.toFloat()/duration).coerceIn(0f,1f)else 0f},modifier=Modifier.width(40.dp),color=Mint,trackColor=ProgressTrack)} } }

@Composable private fun PlayerPage(track:Track?,status:String,quality:String,position:Long,duration:Long,playing:Boolean,lyrics:List<com.buyikun.puretune.playback.LyricLine>,lyricStatus:String,onSeek:(Long)->Unit,onToggle:()->Unit,onNext:()->Unit,onPrevious:()->Unit,onQuality:(String)->Unit,onSwitch:()->Unit,onBack:()->Unit){
    var expanded by remember{mutableStateOf(false)}; var dragging by remember(track?.catalogTrackKey){mutableStateOf(false)}; var seekValue by remember(track?.catalogTrackKey){mutableFloatStateOf(0f)}
    Column(Modifier.fillMaxSize().background(Ink).padding(horizontal=24.dp, vertical=10.dp),horizontalAlignment=Alignment.CenterHorizontally){
        Row(Modifier.fillMaxWidth(),verticalAlignment=Alignment.CenterVertically){Text("⌄",style=MaterialTheme.typography.headlineMedium,color=Mint,modifier=Modifier.clickable(onClick=onBack).padding(horizontal=8.dp));Column(Modifier.weight(1f),horizontalAlignment=Alignment.CenterHorizontally){Text("正在播放",style=MaterialTheme.typography.titleMedium,fontWeight=FontWeight.Bold);Text("${CatalogSearch.displayName(track?.source.orEmpty())} · 音乐",color=Muted,style=MaterialTheme.typography.labelSmall)};Text("⋯",color=Mint,style=MaterialTheme.typography.headlineSmall,modifier=Modifier.padding(horizontal=8.dp))}
        BoxWithConstraints(Modifier.fillMaxWidth().weight(.53f).padding(top=14.dp,bottom=12.dp),contentAlignment=Alignment.Center){
            val coverSize=maxWidth.coerceAtMost(maxHeight)
            Box(Modifier.size(coverSize).clip(RoundedCornerShape(28.dp)).background(SurfaceRaised)){
                AsyncImage(track?.coverUrl,null,Modifier.fillMaxSize())
                if(track?.coverUrl.isNullOrBlank()) Box(Modifier.fillMaxSize().background(Brush.linearGradient(listOf(Color(0xFFFA2D48),Color(0xFFFF9AA6)))),contentAlignment=Alignment.Center){Text("♫",color=TextOnAccent,style=MaterialTheme.typography.displayLarge)}
                Box(Modifier.align(Alignment.BottomCenter).fillMaxWidth().height(92.dp).background(Brush.verticalGradient(listOf(Color.Transparent,Color(0xCC1E1E28)))))
                Column(Modifier.align(Alignment.BottomStart).padding(18.dp)){Text("PURETUNE  ·  NOW PLAYING",color=TextOnAccent,style=MaterialTheme.typography.labelSmall,fontWeight=FontWeight.Bold);Text(track?.album.orEmpty().ifBlank{"正在播放"},color=TextOnAccent,style=MaterialTheme.typography.titleMedium,fontWeight=FontWeight.SemiBold,maxLines=1)}
            }
        }
        Row(Modifier.fillMaxWidth(),verticalAlignment=Alignment.CenterVertically){Column(Modifier.weight(1f)){Text(track?.title?:"暂无播放",style=MaterialTheme.typography.headlineSmall,fontWeight=FontWeight.Bold,maxLines=1);Text(track?.artist.orEmpty(),color=Muted,maxLines=1);Text(status,color=Mint,style=MaterialTheme.typography.labelSmall,maxLines=1)};Text("♡",color=Warm,style=MaterialTheme.typography.headlineMedium,modifier=Modifier.padding(start=12.dp))}
        Row(Modifier.fillMaxWidth().padding(top=8.dp),horizontalArrangement=Arrangement.SpaceBetween,verticalAlignment=Alignment.CenterVertically){Text("歌词",style=MaterialTheme.typography.titleSmall,fontWeight=FontWeight.Bold);Row(verticalAlignment=Alignment.CenterVertically){TextButton(onClick={expanded=true}){Text("音质：$quality")};DropdownMenu(expanded,{expanded=false}){listOf("128k","320k","flac","flac24bit").forEach{option->DropdownMenuItem(text={Text(option)},onClick={expanded=false;onQuality(option)})}};TextButton(onClick=onSwitch){Text("换源")}}}
        Column(Modifier.fillMaxWidth().weight(.25f).clip(RoundedCornerShape(18.dp)).background(SurfaceCard).padding(horizontal=16.dp,vertical=9.dp),horizontalAlignment=Alignment.CenterHorizontally,verticalArrangement=Arrangement.Center){
            if(lyrics.isEmpty()) { Text(lyricStatus.ifBlank{"暂无歌词"},color=Muted,style=MaterialTheme.typography.bodyMedium);Text("歌曲歌词将在这里逐行显示",color=Muted.copy(alpha=.7f),style=MaterialTheme.typography.labelSmall,modifier=Modifier.padding(top=4.dp)) }
            else { val active=com.buyikun.puretune.playback.LrcParser.activeIndex(lyrics,position);val first=(active-1).coerceAtLeast(0);lyrics.drop(first).take(3).forEachIndexed{idx,line->Text(line.text,color=if(idx==1||active==0&&idx==0)Mint else Muted,maxLines=1,style=if(idx==1||active==0&&idx==0)MaterialTheme.typography.titleMedium else MaterialTheme.typography.bodySmall,fontWeight=if(idx==1)FontWeight.SemiBold else FontWeight.Normal,modifier=Modifier.padding(vertical=3.dp))} }
        }
        val max=duration.coerceAtLeast(1).toFloat();Slider(value=if(dragging)seekValue else (position/max).coerceIn(0f,1f),onValueChange={dragging=true;seekValue=it},onValueChangeFinished={onSeek((seekValue*duration).toLong());dragging=false},colors=SliderDefaults.colors(thumbColor=Mint,activeTrackColor=Mint));Row(Modifier.fillMaxWidth(),horizontalArrangement=Arrangement.SpaceBetween){Text("${position/60000}:${((position/1000)%60).toString().padStart(2,'0')}",style=MaterialTheme.typography.labelSmall);Text("${duration/60000}:${((duration/1000)%60).toString().padStart(2,'0')}",style=MaterialTheme.typography.labelSmall)}
        Row(Modifier.fillMaxWidth().padding(top=4.dp,bottom=8.dp),horizontalArrangement=Arrangement.SpaceEvenly,verticalAlignment=Alignment.CenterVertically){Text("|◀",color=TextPrimary,style=MaterialTheme.typography.titleLarge,modifier=Modifier.clickable(onClick=onPrevious).padding(12.dp));Box(Modifier.size(62.dp).clip(RoundedCornerShape(31.dp)).background(Mint).clickable(onClick=onToggle),contentAlignment=Alignment.Center){Text(if(playing)"Ⅱ" else "▶",color=TextOnAccent,style=MaterialTheme.typography.headlineSmall,fontWeight=FontWeight.Bold)};Text("▶|",color=TextPrimary,style=MaterialTheme.typography.titleLarge,modifier=Modifier.clickable(onClick=onNext).padding(12.dp))}
    }
}

private fun checkForUpdate(context:android.content.Context,scope:kotlinx.coroutines.CoroutineScope,onStatus:(String)->Unit) {
    scope.launch {
        onStatus("正在检查 GitHub Releases…")
        val result=runCatching {
            kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
                val request=okhttp3.Request.Builder()
                    .url("https://api.github.com/repos/buyikun/PureTune/releases/latest")
                    .header("Accept","application/vnd.github+json").build()
                okhttp3.OkHttpClient().newCall(request).execute().use { response ->
                    require(response.isSuccessful) { "GitHub HTTP ${response.code}" }
                    org.json.JSONObject(response.body?.string().orEmpty())
                }
            }
        }
        result.onFailure { onStatus("检查更新失败：${it.message}") }
        result.onSuccess { release ->
            val assets=release.optJSONArray("assets") ?: org.json.JSONArray()
            val apk=(0 until assets.length()).mapNotNull { assets.optJSONObject(it) }
                .firstOrNull { it.optString("name").endsWith(".apk",true) }
                ?.optString("browser_download_url")
            val tag=release.optString("tag_name")
            if(apk.isNullOrBlank()) { onStatus("已检查（$tag），Release 没有 APK 附件"); return@onSuccess }
            onStatus("发现版本 $tag，正在下载 APK…")
            runCatching {
                kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
                    val directory=java.io.File(context.getExternalFilesDir(null),"updates").apply{mkdirs()}
                    val file=java.io.File(directory,"PureTune-${tag.replace(Regex("[^A-Za-z0-9._-]"),"_")}.apk")
                    okhttp3.OkHttpClient().newCall(okhttp3.Request.Builder().url(apk).build()).execute().use { response ->
                        require(response.isSuccessful) { "APK 下载 HTTP ${response.code}" }
                        file.outputStream().use { output -> response.body?.byteStream()?.copyTo(output) ?: error("APK 内容为空") }
                    }
                    file
                }
            }.onSuccess { file ->
                runCatching {
                    val uri=androidx.core.content.FileProvider.getUriForFile(context,"${context.packageName}.fileprovider",file)
                    context.startActivity(Intent(Intent.ACTION_VIEW).setDataAndType(uri,"application/vnd.android.package-archive")
                        .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_GRANT_READ_URI_PERMISSION))
                }.onSuccess { onStatus("APK 已下载，已打开系统安装器") }
                    .onFailure { onStatus("已下载 APK，但无法启动安装器：${it.message}") }
            }.onFailure { onStatus("下载失败：${it.message}") }
        }
    }
}

@Composable private fun AccountPage(status:String,entitlements:String,reportStatus:String,onCookies:(String,String)->Unit,liked:Set<String>,onNavigate:(String)->Unit,onSync:()->Unit,onRecommendations:()->Unit,updateStatus:String,onCheckUpdate:()->Unit){var platform by remember{mutableStateOf("wy")};var cookie by remember{mutableStateOf("")};Column(Modifier.fillMaxSize().padding(24.dp).verticalScroll(rememberScrollState()),verticalArrangement=Arrangement.spacedBy(12.dp)){Text("我的",style=MaterialTheme.typography.headlineMedium,fontWeight=FontWeight.Bold);Text("账号与收藏",style=MaterialTheme.typography.titleMedium);Text("登录仅用于推荐、收藏同步与播放上报；匿名曲库与音源播放保持独立。",color=Muted);Row{FilterChip(platform=="wy",{platform="wy"},label={Text("网易云")});Spacer(Modifier.width(8.dp));FilterChip(platform=="tx",{platform="tx"},label={Text("QQ 音乐")})};OutlinedTextField(cookie,{cookie=it},label={Text("粘贴 Cookie")},modifier=Modifier.fillMaxWidth(),minLines=2);Button(onClick={onCookies(platform,cookie)},colors=ButtonDefaults.buttonColors(containerColor=Mint,contentColor=Ink)){Text("加密保存并验证登录")};Text(status,color=Mint);Text(entitlements,color=Muted,style=MaterialTheme.typography.bodySmall);if(reportStatus.isNotBlank())Text(reportStatus,color=Muted,style=MaterialTheme.typography.bodySmall);Row(horizontalArrangement=Arrangement.spacedBy(8.dp)){OutlinedButton(onClick=onSync){Text("同步收藏")};OutlinedButton(onClick=onRecommendations){Text("每日推荐")}};Text("已同步收藏匹配数：${liked.size}",color=Muted)
    listOf("最近播放","歌单","歌单导入","本地曲库","下载管理","音效","私人曲库","音源管理","设置").forEach { label -> Surface(Modifier.fillMaxWidth().clickable{onNavigate(label)},shape=RoundedCornerShape(14.dp),color=SurfaceCard,border=androidx.compose.foundation.BorderStroke(1.dp,SurfaceRaised)){Row(Modifier.padding(16.dp),verticalAlignment=Alignment.CenterVertically){Text(label,Modifier.weight(1f),fontWeight=FontWeight.SemiBold);Text("›",color=Mint)}} }
    OutlinedButton(onClick=onCheckUpdate,modifier=Modifier.fillMaxWidth()){Text("检查更新")};if(updateStatus.isNotBlank())Text(updateStatus,color=Muted);if(android.os.Build.VERSION.SDK_INT>=26 && !LocalContext.current.packageManager.canRequestPackageInstalls()) Text("下载后需在系统设置中允许 PureTune 安装未知应用。",color=Muted,style=MaterialTheme.typography.bodySmall)
} }

@Composable private fun PlaylistHomePage(playlists:List<com.buyikun.puretune.features.PlaylistPreview>,recent:List<Track>,favorites:List<Track>,name:String,onName:(String)->Unit,status:String,onCreate:()->Unit,onPlay:(Track)->Unit,onImport:()->Unit,onFavorites:()->Unit){Column(Modifier.fillMaxSize().padding(20.dp).verticalScroll(rememberScrollState())){Text("我的歌单",style=MaterialTheme.typography.headlineMedium,fontWeight=FontWeight.Bold);Text("收藏与本地创建的歌单",color=Muted,modifier=Modifier.padding(top=4.dp,bottom=18.dp));Surface(Modifier.fillMaxWidth().clickable(onClick=onFavorites),shape=RoundedCornerShape(18.dp),color=SurfaceCard){Column(Modifier.padding(16.dp)){Text("我的收藏",fontWeight=FontWeight.Bold);Text("${favorites.size} 首",color=Muted,modifier=Modifier.padding(top=4.dp));favorites.take(5).forEach{TrackRow(it,onClick={onPlay(it)})};if(favorites.isEmpty())Text("登录并同步收藏后，这里会显示收藏曲目",color=Muted,modifier=Modifier.padding(top=8.dp))}};Text("创建歌单",style=MaterialTheme.typography.titleLarge,fontWeight=FontWeight.Bold,modifier=Modifier.padding(top=24.dp,bottom=8.dp));Row(verticalAlignment=Alignment.CenterVertically){OutlinedTextField(name,onName,modifier=Modifier.weight(1f),singleLine=true,label={Text("歌单名称")});TextButton(onClick=onCreate){Text("创建")}};if(status.isNotBlank())Text(status,color=Mint,modifier=Modifier.padding(top=4.dp));Text("我的歌单 · ${playlists.size}",style=MaterialTheme.typography.titleLarge,fontWeight=FontWeight.Bold,modifier=Modifier.padding(top=20.dp,bottom=8.dp));playlists.forEach{p->Surface(Modifier.fillMaxWidth().padding(vertical=4.dp),shape=RoundedCornerShape(16.dp),color=SurfaceCard){Column(Modifier.padding(16.dp)){Text(p.title,fontWeight=FontWeight.SemiBold);Text("${p.tracks.size} 首歌曲",color=Muted,style=MaterialTheme.typography.bodySmall);p.tracks.forEach{track->TrackRow(track,onClick={onPlay(track)})}}}};if(playlists.isEmpty())UtilityEmpty("还没有本地歌单，输入名称即可创建");OutlinedButton(onClick=onImport,modifier=Modifier.fillMaxWidth().padding(top=12.dp)){Text("从网易云 / QQ 音乐导入歌单")};if(recent.isNotEmpty())Text("最近播放 ${recent.size} 首",color=Muted,modifier=Modifier.padding(top=12.dp))}}

private fun greeting():String=when(java.time.LocalTime.now().hour){in 5..10->"早上好";in 11..13->"中午好";in 14..17->"下午好";else->"晚上好"}

@Composable private fun UtilityPage(
    title:String,recent:List<Track>,likedCount:Int,onOpen:(String)->Unit,onPlay:(Track)->Unit,
    localTracks:List<Track>,onScan:()->Unit,importText:String,onImportText:(String)->Unit,
    importStatus:String,preview:com.buyikun.puretune.features.PlaylistPreview?,onImport:()->Unit,
    downloads:List<Track>,onDownload:(Track)->Unit,quality:String,onQuality:(String)->Unit,
    theme:String,onTheme:(String)->Unit,privateLibraryVault:com.buyikun.puretune.features.PrivateLibraryVault,
    privateEntries:List<String>,privateStatus:String,onConnectPrivate:(String,String,String)->Unit,
    eqEnabled:Boolean,onEqualizer:(Boolean)->Unit,onAddPlaylist:(com.buyikun.puretune.features.PlaylistPreview)->Unit,
    downloadStatus:String,eqBands:List<Triple<Int,Int,Int>>,eqPresets:List<Pair<Int,String>>,onBandLevel:(Int,Short)->Unit,onPreset:(Int)->Unit
) {
    var davUrl by remember { mutableStateOf(privateLibraryVault.load()?.url.orEmpty()) }
    var davUser by remember { mutableStateOf(privateLibraryVault.load()?.username.orEmpty()) }
    var davPassword by remember { mutableStateOf(privateLibraryVault.load()?.password.orEmpty()) }
    val description=when(title){
        "歌单导入"->"解析网易云音乐或 QQ 音乐分享链接，预览后保存到本地歌单。"
        "下载管理"->"通过已配置的洛雪音源解析并保存到应用音乐目录。"
        "私人曲库"->"通过 HTTPS WebDAV 连接个人音乐服务。"
        "音效"->"使用 Android 系统均衡器处理当前播放器音频。"
        else->"管理你的音乐与播放偏好。"
    }
    Column(Modifier.fillMaxSize().padding(20.dp).verticalScroll(rememberScrollState())) {
        Text(title,style=MaterialTheme.typography.headlineMedium,fontWeight=FontWeight.Bold)
        Text(description,color=Muted,modifier=Modifier.padding(top=4.dp,bottom=16.dp))
        when(title) {
            "最近播放" -> if(recent.isEmpty()) UtilityEmpty("还没有播放记录") else recent.forEach { TrackRow(it,onClick={onPlay(it)}) }
            "我的收藏" -> if(likedCount==0) UtilityEmpty("还没有同步收藏") else UtilityEmpty("已同步收藏 $likedCount 首")
            "歌单导入" -> {
                OutlinedTextField(importText,onImportText,modifier=Modifier.fillMaxWidth(),label={Text("网易云/QQ 音乐分享链接")})
                Button(onClick=onImport,modifier=Modifier.padding(top=12.dp),colors=ButtonDefaults.buttonColors(containerColor=Mint,contentColor=Ink)){Text("解析并预览")}
                if(importStatus.isNotBlank()) Text(importStatus,color=Mint,modifier=Modifier.padding(top=12.dp))
                preview?.let { p ->
                    Text("${p.title} · ${p.tracks.size} 首",style=MaterialTheme.typography.titleMedium,modifier=Modifier.padding(top=12.dp))
                    p.tracks.forEach { track -> Row(verticalAlignment=Alignment.CenterVertically) { Box(Modifier.weight(1f)){TrackRow(track,onClick={onPlay(track)})};Text("下载",color=Mint,modifier=Modifier.clickable{onDownload(track)}.padding(10.dp)) } }
                    Button(onClick={onAddPlaylist(p)},colors=ButtonDefaults.buttonColors(containerColor=Mint,contentColor=Ink)){Text("导入到本地歌单")}
                }
            }
            "本地曲库" -> {
                Button(onClick=onScan,colors=ButtonDefaults.buttonColors(containerColor=Mint,contentColor=Ink)){Text("扫描设备音频")}
                if(localTracks.isEmpty()) UtilityEmpty("尚未扫描或没有可用音频") else localTracks.forEach{TrackRow(it,onClick={onPlay(it)})}
            }
            "下载管理" -> {
                if(downloadStatus.isNotBlank()) Text(downloadStatus,color=Mint)
                if(downloads.isEmpty()) UtilityEmpty("尚无下载记录。可从歌单预览曲目触发下载。") else downloads.forEach{Row(verticalAlignment=Alignment.CenterVertically){Box(Modifier.weight(1f)){TrackRow(it,onClick={onPlay(it)})};Text("已保存",color=Mint)}}
            }
            "设置" -> {
                Text("默认音质",color=Muted);Row(horizontalArrangement=Arrangement.spacedBy(8.dp)){listOf("128k","320k","flac").forEach{FilterChip(quality==it,{onQuality(it)},label={Text(it)})}}
                Text("外观",color=Muted,modifier=Modifier.padding(top=12.dp));Column{listOf("雅致红白","极简纯白","暖纸素白","石墨深灰","纯粹极黑","流光沉浸").chunked(3).forEach{row->Row{row.forEach{option->FilterChip(theme==option,{onTheme(option)},label={Text(option)})}}}}
            }
            "音效" -> {
                Text("系统均衡器已绑定播放器音频会话。",color=Muted);Switch(eqEnabled,onEqualizer)
                eqPresets.forEach{(index,name)->TextButton(onClick={onPreset(index)}){Text(name)}}
                eqBands.forEach{(band,min,max)->var level by remember(band){mutableFloatStateOf(0f)};Text("频段 ${band+1} · ${level.toInt()} mB",color=Muted);Slider(value=level,onValueChange={level=it},valueRange=min.toFloat()..max.toFloat(),onValueChangeFinished={onBandLevel(band,level.toInt().toShort())})}
                if(eqBands.isEmpty()) Text("播放开始后加载设备支持的频段和预设。",color=Muted)
            }
            "私人曲库" -> {
                Text("仅支持 HTTPS；凭据通过 Android Keystore 加密。",color=Muted)
                OutlinedTextField(davUrl,{davUrl=it},label={Text("WebDAV HTTPS 地址")},modifier=Modifier.fillMaxWidth())
                OutlinedTextField(davUser,{davUser=it},label={Text("用户名")},modifier=Modifier.fillMaxWidth())
                OutlinedTextField(davPassword,{davPassword=it},label={Text("密码 / 应用令牌")},modifier=Modifier.fillMaxWidth())
                Button(onClick={onConnectPrivate(davUrl,davUser,davPassword)},colors=ButtonDefaults.buttonColors(containerColor=Mint,contentColor=Ink)){Text("加密保存并连接")}
                Text(privateStatus,color=Mint);privateEntries.forEach{Text(it,style=MaterialTheme.typography.bodySmall,color=Muted)}
            }
            else -> UtilityEmpty("功能入口已就位")
        }
    }
}

@Composable private fun UtilityEmpty(text:String){Column(Modifier.fillMaxWidth().padding(vertical=48.dp),horizontalAlignment=Alignment.CenterHorizontally){Text("♫",color=Mint,style=MaterialTheme.typography.headlineLarge);Text(text,color=Muted,modifier=Modifier.padding(top=8.dp))}}

@Composable private fun SourcePage(vault:SourceVault){
    val context= LocalContext.current
    var sources by remember { mutableStateOf(runCatching{vault.load()}.getOrDefault(emptyList())) }
    val scope= rememberCoroutineScope()
    var pastedScript by remember { mutableStateOf("") }
    var error by remember { mutableStateOf("") }; var message by remember { mutableStateOf("") }; var url by remember { mutableStateOf("") }; var showUrl by remember { mutableStateOf(false) }
    val picker= rememberLauncherForActivityResult(ActivityResultContracts.OpenMultipleDocuments()) { uris ->
        var added=0;var duplicates=0; val failures=mutableListOf<String>(); val existing=sources.map{hash(it.script)}.toMutableSet()
        uris.forEachIndexed { index,uri -> runCatching {
            val script=context.contentResolver.openInputStream(uri)?.bufferedReader()?.use{it.readText()} ?: error("无法读取")
            require(script.isNotBlank() && script.length<=2_000_000){"脚本为空或超过 2 MB"}
            val digest=hash(script); if(!existing.add(digest)){duplicates++;return@runCatching}
            val metadata=LxScriptRuntime().initialize(script)
            sources=sources+LxSource(java.util.UUID.randomUUID().toString(),metadata.name,metadata.description,metadata.version,metadata.author,metadata.homepage,metadata.sources,metadata.qualities,script,enabled=true,order=sources.size,qualitiesBySource=metadata.qualitiesBySource)
            added++
        }.onFailure{failures+="文件 ${index+1}: ${it.message}"} }
        runCatching{vault.save(sources)}.onFailure{failures+="存储失败：${it.message}"}
        message="成功导入 $added 个，重复 $duplicates 个";error=failures.joinToString("；")
    }
    Column(Modifier.fillMaxSize().padding(24.dp)) {
        Text("洛雪音源",style=MaterialTheme.typography.headlineMedium,fontWeight=FontWeight.Bold)
        Text("脚本和来源 URL 通过 Android KeyStore 加密保存。",color=Muted)
        Spacer(Modifier.height(16.dp))
        Row(horizontalArrangement=Arrangement.spacedBy(8.dp)){Button(onClick={picker.launch(arrayOf("text/*","application/javascript","application/json"))},colors=ButtonDefaults.buttonColors(containerColor=Mint,contentColor=Ink)){Text("选择本地脚本")};OutlinedButton(onClick={showUrl=true}){Text("从 URL 导入")}}
        OutlinedTextField(pastedScript,{pastedScript=it},modifier=Modifier.fillMaxWidth(),label={Text("粘贴 LX 脚本全文")},minLines=3,maxLines=6)
        Button(onClick={
            runCatching { require(pastedScript.isNotBlank()) { "请先粘贴脚本全文" }; require(pastedScript.length<=2_000_000) { "脚本超过 2 MB" }; val meta=LxScriptRuntime().initialize(pastedScript); val digest=hash(pastedScript); if(sources.any{hash(it.script)==digest}) { message="该音源已存在" } else { sources=sources+LxSource(java.util.UUID.randomUUID().toString(),meta.name,meta.description,meta.version,meta.author,meta.homepage,meta.sources,meta.qualities,pastedScript,order=sources.size,qualitiesBySource=meta.qualitiesBySource); vault.save(sources); message="已导入 ${meta.name}" }; pastedScript="" }.onFailure { error="导入失败：${it.message}" }
        },enabled=pastedScript.isNotBlank(),colors=ButtonDefaults.buttonColors(containerColor=Mint,contentColor=Ink)){Text("导入脚本全文")}
        if(message.isNotBlank()) Text(message,color=Mint,modifier=Modifier.padding(top=8.dp)); if(error.isNotBlank()) Text(error,color=Color(0xFFFFAA9E),style=MaterialTheme.typography.bodySmall,modifier=Modifier.padding(top=4.dp))
        Spacer(Modifier.height(12.dp))
        LazyColumn(verticalArrangement=Arrangement.spacedBy(8.dp)) { items(sources,key={it.id}) { source ->
            Row(Modifier.fillMaxWidth().clip(RoundedCornerShape(16.dp)).background(SurfaceCard).padding(12.dp),verticalAlignment=Alignment.CenterVertically){Column(Modifier.weight(1f)){Text(source.name,fontWeight=FontWeight.SemiBold);Text("${source.sources.joinToString()} · ${source.qualities.joinToString()}",color=Muted,style=MaterialTheme.typography.bodySmall);Text(source.sourceUrl.ifBlank{"本地脚本"},color=Muted,style=MaterialTheme.typography.labelSmall)};Column(horizontalAlignment=Alignment.CenterHorizontally){Text("↑",Modifier.clickable{moveSource(sources,source.id,-1){sources=it;vault.save(it)}}.padding(4.dp),color=Mint);Text("↓",Modifier.clickable{moveSource(sources,source.id,1){sources=it;vault.save(it)}}.padding(4.dp),color=Mint);Text("更新",Modifier.clickable{if(source.sourceUrl.isBlank())error="该音源来自本地，没有更新链接" else scope.launch { runCatching { val request=okhttp3.Request.Builder().url(source.sourceUrl).build(); val script=okhttp3.OkHttpClient().newCall(request).execute().use{r->require(r.isSuccessful){"HTTP ${r.code}"};r.body?.string()?.takeIf{it.length<=2_000_000}?:error("空响应或超过 2 MB")};val meta=LxScriptRuntime().initialize(script);val replacement=source.copy(name=meta.name,description=meta.description,version=meta.version,author=meta.author,homepage=meta.homepage,sources=meta.sources,qualities=meta.qualities,qualitiesBySource=meta.qualitiesBySource,script=script);sources=sources.map{if(it.id==source.id)replacement else it};vault.save(sources);message="已更新 ${meta.name}" }.onFailure{error="更新失败：${it.message}"} }}.padding(4.dp),color=Mint);Text("删除",Modifier.clickable{sources=sources.filterNot{it.id==source.id};vault.save(sources);message="已删除 ${source.name}"}.padding(4.dp),color=Mint)};Switch(source.enabled,{enabled->sources=sources.map{if(it.id==source.id)it.copy(enabled=enabled)else it};runCatching{vault.save(sources)}})}
        } }
    }
    if(showUrl) AlertDialog(onDismissRequest={showUrl=false},title={Text("导入音源 URL")},text={OutlinedTextField(url,{url=it},label={Text("https://…")},singleLine=true)},confirmButton={TextButton(onClick={
        val target=url.trim(); showUrl=false
        kotlinx.coroutines.CoroutineScope(kotlinx.coroutines.Dispatchers.IO).launch {
            runCatching {
                val request=okhttp3.Request.Builder().url(target).build();val script=okhttp3.OkHttpClient().newCall(request).execute().use{r->require(r.isSuccessful){"HTTP ${r.code}"};r.body?.string()?.takeIf{it.length<=2_000_000}?:error("空响应或超过 2 MB")}
                val meta=LxScriptRuntime().initialize(script); val digest=hash(script)
                if(sources.none{hash(it.script)==digest}){sources=sources+LxSource(java.util.UUID.randomUUID().toString(),meta.name,meta.description,meta.version,meta.author,meta.homepage,meta.sources,meta.qualities,script,target,order=sources.size,qualitiesBySource=meta.qualitiesBySource);vault.save(sources);message="已导入 ${meta.name}"}else message="该音源已存在"
                error=""
            }.onFailure{error="导入失败：${it.message}"}
        }
    }){Text("导入")}},dismissButton={TextButton(onClick={showUrl=false}){Text("取消")}})
}

private fun hash(value:String)=java.security.MessageDigest.getInstance("SHA-256").digest(value.toByteArray()).joinToString(""){"%02x".format(it)}

private fun saveRecentTracks(prefs:android.content.SharedPreferences,tracks:List<Track>){val array=org.json.JSONArray();tracks.forEach{t->array.put(org.json.JSONObject().put("source",t.source).put("id",t.trackId).put("title",t.title).put("artist",t.artist).put("album",t.album).put("duration",t.durationMs).put("cover",t.coverUrl).put("media",t.mediaMid).put("external",t.externalId))};prefs.edit().putString("items",array.toString()).apply()}
private fun loadRecentTracks(prefs:android.content.SharedPreferences):List<Track> = runCatching{val array=org.json.JSONArray(prefs.getString("items","[]"));(0 until array.length()).mapNotNull{i->val o=array.optJSONObject(i)?:return@mapNotNull null;Track(source=o.optString("source"),trackId=o.optString("id"),title=o.optString("title"),artist=o.optString("artist"),album=o.optString("album"),durationMs=o.optLong("duration"),coverUrl=o.optString("cover"),mediaMid=o.optString("media"),externalId=o.optString("external"))}}.getOrDefault(emptyList())

private fun moveSource(sources:List<LxSource>,id:String,step:Int,onMoved:(List<LxSource>)->Unit){
    val index=sources.indexOfFirst{it.id==id};val target=index+step
    if(index<0||target !in sources.indices)return
    val moved=sources.toMutableList();java.util.Collections.swap(moved,index,target);onMoved(moved.mapIndexed{order,source->source.copy(order=order)})
}

private fun scanLocalTracks(context:android.content.Context):List<Track> {
 val collection=MediaStore.Audio.Media.EXTERNAL_CONTENT_URI
 val projection=arrayOf(MediaStore.Audio.Media._ID,MediaStore.Audio.Media.TITLE,MediaStore.Audio.Media.ARTIST,MediaStore.Audio.Media.ALBUM,MediaStore.Audio.Media.DURATION)
 return runCatching { context.contentResolver.query(collection,projection,"${MediaStore.Audio.Media.IS_MUSIC} != 0",null,"${MediaStore.Audio.Media.TITLE} COLLATE NOCASE ASC")?.use { c ->
 val id=c.getColumnIndexOrThrow(MediaStore.Audio.Media._ID);val title=c.getColumnIndexOrThrow(MediaStore.Audio.Media.TITLE);val artist=c.getColumnIndexOrThrow(MediaStore.Audio.Media.ARTIST);val album=c.getColumnIndexOrThrow(MediaStore.Audio.Media.ALBUM);val duration=c.getColumnIndexOrThrow(MediaStore.Audio.Media.DURATION)
 buildList { while(c.moveToNext()){val fileId=c.getLong(id).toString();add(Track(source="local",trackId=fileId,title=c.getString(title).orEmpty(),artist=c.getString(artist).orEmpty(),album=c.getString(album).orEmpty(),durationMs=c.getLong(duration),externalId=collection.toString()+"/"+fileId))} }
 }.orEmpty() }.getOrDefault(emptyList())
}
