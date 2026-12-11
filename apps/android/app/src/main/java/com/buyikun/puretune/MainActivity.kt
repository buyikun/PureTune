package com.buyikun.puretune

import android.os.Bundle
import android.content.ComponentName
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
        window.statusBarColor = android.graphics.Color.rgb(13,16,27)
        setContent { PureTuneTheme { PureTuneHome(search) } }
    }
}

private val Ink = Color(0xFF0D101B)
private val SurfaceCard = Color(0xFF191E2D)
private val Mint = Color(0xFF8DE1CA)

@Composable private fun PureTuneTheme(content: @Composable () -> Unit) {
    MaterialTheme(colorScheme = darkColorScheme(primary=Mint,background=Ink,surface=SurfaceCard,onSurface=Color(0xFFF5F6FA),onBackground=Color(0xFFF5F6FA)), content=content)
}

@Composable private fun PureTuneHome(catalogSearch: CatalogSearch) {
    val context=LocalContext.current
    val vault=(context.applicationContext as PureTuneApp).sourceVault
    val controllerFuture= remember(context) { MediaController.Builder(context,SessionToken(context,ComponentName(context,com.buyikun.puretune.playback.PlaybackService::class.java))).buildAsync() }
    DisposableEffect(controllerFuture) { onDispose { MediaController.releaseFuture(controllerFuture) } }
    var page by remember { mutableStateOf("发现") }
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
    var positionMs by remember { mutableLongStateOf(0L) }
    var durationMs by remember { mutableLongStateOf(0L) }
    var isPlaying by remember { mutableStateOf(false) }
    var lyrics by remember { mutableStateOf(emptyList<com.buyikun.puretune.playback.LyricLine>()) }
    var lyricStatus by remember { mutableStateOf("") }
    var likedKeys by remember { mutableStateOf(emptySet<String>()) }
    var entitlementStatus by remember { mutableStateOf("网易云：未登录 · QQ 音乐：未登录") }
    var accountStatus by remember { mutableStateOf("未登录") }
    val scope = rememberCoroutineScope()
    fun play(track:Track,startAfterSourceId:String?=null) {
        if(queue.none{it.catalogTrackKey==track.catalogTrackKey}) queue=listOf(track)
        selected=track; positionMs=0; lyrics=emptyList(); lyricStatus="正在加载歌词…"; playbackStatus="正在解析音源…"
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
    DisposableEffect(controllerFuture) {
        val listener=object:Player.Listener {
            override fun onIsPlayingChanged(value:Boolean){isPlaying=value}
            override fun onMediaItemTransition(item:MediaItem?,reason:Int){ val c=runCatching{controllerFuture.get()}.getOrNull();positionMs=0;durationMs=c?.duration?.takeIf{it>0}?:0 }
        }
        val tick=android.os.Handler(android.os.Looper.getMainLooper()); val poll=object:Runnable{override fun run(){runCatching{controllerFuture.get()}.getOrNull()?.let{c->positionMs=c.currentPosition.coerceAtLeast(0);durationMs=c.duration.takeIf{it>0}?:0;isPlaying=c.isPlaying};tick.postDelayed(this,500)}}
        controllerFuture.addListener({runCatching{controllerFuture.get().addListener(listener);tick.post(poll)}},java.util.concurrent.Executor{it.run()})
        onDispose{tick.removeCallbacks(poll);runCatching{controllerFuture.get().removeListener(listener)}}
    }
    Scaffold(containerColor=Ink, bottomBar={
        Column(Modifier.background(Ink)) {
            selected?.let { track -> MiniPlayer(track, isPlaying, positionMs, durationMs, onToggle={runCatching{val c=controllerFuture.get();if(c.isPlaying)c.pause()else c.play()}}, onClick={page="正在播放"}) }
            NavigationBar(containerColor=Ink, contentColor=Mint) {
                listOf("发现","音源","我的").forEach { label -> NavigationBarItem(selected=page==label,onClick={page=label},icon={Text(when(label){"发现"->"⌕";"音源"->"◉";else->"♡"})},label={Text(label)},colors=NavigationBarItemDefaults.colors(selectedIconColor=Mint,selectedTextColor=Mint,indicatorColor=SurfaceCard,unselectedTextColor=Color.Gray)) }
            }
        }
    }) { padding ->
        AnimatedContent(page, modifier=Modifier.padding(padding), transitionSpec={fadeIn() togetherWith fadeOut()}, label="pages") { current ->
            when(current) {
                "发现" -> Column(Modifier.fillMaxSize().background(Brush.verticalGradient(listOf(Color(0xFF182336),Ink))).padding(horizontal=20.dp)) {
                    Spacer(Modifier.height(20.dp)); Text("PureTune", style=MaterialTheme.typography.headlineMedium, fontWeight=FontWeight.Bold); Text("你的音乐，随心而听",color=Color.LightGray)
                    Spacer(Modifier.height(20.dp))
                    Row(Modifier.fillMaxWidth().clip(RoundedCornerShape(18.dp)).background(SurfaceCard).padding(horizontal=14.dp),verticalAlignment=Alignment.CenterVertically) {
                        TextField(query,{query=it},modifier=Modifier.weight(1f),placeholder={Text("搜索歌曲、歌手")},singleLine=true,colors=TextFieldDefaults.colors(focusedContainerColor=Color.Transparent,unfocusedContainerColor=Color.Transparent,focusedIndicatorColor=Color.Transparent,unfocusedIndicatorColor=Color.Transparent))
                        TextButton(enabled=!busy,onClick={if(query.isNotBlank()){busy=true;scope.launch{runCatching{catalogSearch.search(catalog,query)}.onSuccess{tracks=it.tracks;errors=it.errors}.onFailure{errors=listOf(it.message?:"搜索失败")};busy=false}}}) { Text("搜索") }
                    }
                    Spacer(Modifier.height(12.dp)); Row(horizontalArrangement=Arrangement.spacedBy(8.dp)) { listOf("all" to "混合","wy" to "网易","kw" to "酷我","tx" to "QQ","kg" to "酷狗","mg" to "咪咕").forEach{(id,label)->FilterChip(selected=catalog==id,onClick={catalog=id},label={Text(label)},colors=FilterChipDefaults.filterChipColors(selectedContainerColor=Mint,selectedLabelColor=Ink))} }
                    if(busy) LinearProgressIndicator(Modifier.fillMaxWidth(), color=Mint)
                    errors.forEach{Text(it,color=Color(0xFFFFAA9E),style=MaterialTheme.typography.bodySmall,modifier=Modifier.padding(vertical=4.dp))}
                    if(playbackStatus.isNotBlank()) Text(playbackStatus,color=Mint,style=MaterialTheme.typography.bodySmall,modifier=Modifier.padding(top=8.dp))
                    LazyColumn(contentPadding=PaddingValues(vertical=10.dp),verticalArrangement=Arrangement.spacedBy(8.dp)) { items(tracks,key={it.catalogTrackKey}){track->TrackRow(track,liked=track.catalogTrackKey in likedKeys,onClick={play(track)},onFavorite={desired->scope.launch{val ok=kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO){com.buyikun.puretune.account.AccountRepository(context).toggleFavorite(track,desired)};if(ok)likedKeys=if(desired)likedKeys+track.catalogTrackKey else likedKeys-track.catalogTrackKey else accountStatus="收藏操作失败：请检查登录状态与 QQ songId"}})} }
                }
                "音源" -> SourcePage((LocalContext.current.applicationContext as PureTuneApp).sourceVault)
                "我的" -> AccountPage(accountStatus, entitlementStatus, onCookies={platform,cookies->scope.launch{val repo=com.buyikun.puretune.account.AccountRepository(context);val result=runCatching{kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO){repo.login(platform,cookies)}};accountStatus=result.fold({it}, {"登录失败：${it.message}"});entitlementStatus=runCatching{kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO){"网易云：${repo.neteaseEntitlement().display} · QQ 音乐：${repo.qqEntitlement().display}"}}.getOrDefault("权益状态暂不可用")}}, liked=likedKeys, onSync={scope.launch{val result=runCatching{kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO){com.buyikun.puretune.account.AccountRepository(context).syncFavorites()}};result.onSuccess{likedKeys=it;accountStatus="收藏已同步 · ${it.size} 首"}.onFailure{accountStatus="同步失败：${it.message}"}}}, onRecommendations={scope.launch{val result=runCatching{kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO){com.buyikun.puretune.account.AccountRepository(context).dailyRecommendations()}};result.onSuccess{tracks=it;queue=it;if(it.isNotEmpty())play(it.first());page="正在播放"}.onFailure{accountStatus="推荐获取失败：${it.message}"}}})
                else -> PlayerPage(selected,playbackStatus,requestedQuality,positionMs,durationMs,isPlaying,lyrics,lyricStatus,onSeek={runCatching{controllerFuture.get().seekTo(it)}},onToggle={runCatching{val c=controllerFuture.get();if(c.isPlaying)c.pause()else c.play()}},onNext={val i=queue.indexOfFirst{it.catalogTrackKey==selected?.catalogTrackKey};queue.getOrNull((i+1).mod(queue.size.coerceAtLeast(1)))?.let(::play)},onPrevious={val i=queue.indexOfFirst{it.catalogTrackKey==selected?.catalogTrackKey};queue.getOrNull(if(i<=0)queue.lastIndex else i-1)?.let(::play)},onQuality={requestedQuality=it;selected?.let{track->play(track)}},onSwitch={selected?.let{track->play(track,winningSourceId)}},onBack={page="发现"})
            }
        }
    }
}

@Composable private fun TrackRow(track:Track,liked:Boolean=false,onClick:()->Unit,onFavorite:(Boolean)->Unit={}) {
    Row(Modifier.fillMaxWidth().clip(RoundedCornerShape(16.dp)).background(SurfaceCard).clickable(onClick=onClick).padding(12.dp),verticalAlignment=Alignment.CenterVertically) {
        AsyncImage(track.coverUrl,contentDescription=null,modifier=Modifier.size(52.dp).clip(RoundedCornerShape(12.dp)))
        Column(Modifier.weight(1f).padding(start=12.dp)){Text(track.title,maxLines=1,fontWeight=FontWeight.SemiBold);Text("${track.artist} · ${CatalogSearch.displayName(track.source)}",color=Color.LightGray,maxLines=1,style=MaterialTheme.typography.bodySmall)}
        Text("♡",color=if(liked)Color(0xFFFF7188) else Mint,modifier=Modifier.clickable{onFavorite(!liked)}.padding(horizontal=12.dp,vertical=8.dp));Text("▶",color=Mint,modifier=Modifier.padding(horizontal=8.dp))
    }
}

@Composable private fun MiniPlayer(track:Track,playing:Boolean,position:Long,duration:Long,onToggle:()->Unit,onClick:()->Unit) { Row(Modifier.fillMaxWidth().padding(horizontal=12.dp,vertical=4.dp).clip(RoundedCornerShape(18.dp)).background(SurfaceCard).clickable(onClick=onClick).padding(10.dp),verticalAlignment=Alignment.CenterVertically){AsyncImage(track.coverUrl,null,Modifier.size(42.dp).clip(RoundedCornerShape(12.dp)));Column(Modifier.weight(1f).padding(horizontal=10.dp)){Text(track.title,maxLines=1);Text(track.artist,color=Color.LightGray,style=MaterialTheme.typography.labelSmall)};Column(horizontalAlignment=Alignment.CenterHorizontally){Text(if(playing)"Ⅱ" else "▶",color=Mint,modifier=Modifier.clickable(onClick=onToggle).padding(10.dp));LinearProgressIndicator(progress={if(duration>0)(position.toFloat()/duration).coerceIn(0f,1f)else 0f},modifier=Modifier.width(40.dp),color=Mint,trackColor=Color.DarkGray)} } }

@Composable private fun PlayerPage(track:Track?,status:String,quality:String,position:Long,duration:Long,playing:Boolean,lyrics:List<com.buyikun.puretune.playback.LyricLine>,lyricStatus:String,onSeek:(Long)->Unit,onToggle:()->Unit,onNext:()->Unit,onPrevious:()->Unit,onQuality:(String)->Unit,onSwitch:()->Unit,onBack:()->Unit){
    var expanded by remember{mutableStateOf(false)}; var dragging by remember(track?.catalogTrackKey){mutableStateOf(false)}; var seekValue by remember(track?.catalogTrackKey){mutableFloatStateOf(0f)}
    Column(Modifier.fillMaxSize().padding(horizontal=24.dp, vertical=12.dp),horizontalAlignment=Alignment.CenterHorizontally){Text("‹ 返回",Modifier.align(Alignment.Start).clickable(onClick=onBack));Spacer(Modifier.height(16.dp));AsyncImage(track?.coverUrl,null,Modifier.fillMaxWidth().weight(0.38f).clip(RoundedCornerShape(30.dp)));Spacer(Modifier.height(12.dp));Text(track?.title?:"暂无播放",style=MaterialTheme.typography.headlineSmall,fontWeight=FontWeight.Bold,maxLines=1);Text(track?.artist.orEmpty(),color=Color.LightGray);Text(status,color=Mint);Row(horizontalArrangement=Arrangement.spacedBy(12.dp),verticalAlignment=Alignment.CenterVertically){TextButton(onClick={expanded=true}){Text("音质：$quality")};DropdownMenu(expanded,{expanded=false}){listOf("128k","320k","flac","flac24bit").forEach{option->DropdownMenuItem(text={Text(option)},onClick={expanded=false;onQuality(option)})}};TextButton(onClick=onSwitch){Text("换源")}};Column(Modifier.weight(0.25f).fillMaxWidth(),horizontalAlignment=Alignment.CenterHorizontally,verticalArrangement=Arrangement.Center){if(lyrics.isEmpty())Text(lyricStatus.ifBlank{"暂无歌词"},color=Color.Gray)else{val active=com.buyikun.puretune.playback.LrcParser.activeIndex(lyrics,position);lyrics.drop((active-2).coerceAtLeast(0)).take(5).forEachIndexed{idx,line->Text(line.text,color=if(idx==(active-(active-2).coerceAtLeast(0)))Mint else Color.LightGray,maxLines=1,style=if(idx==0)MaterialTheme.typography.titleMedium else MaterialTheme.typography.bodyMedium)}}};val max=duration.coerceAtLeast(1).toFloat();Slider(value=if(dragging)seekValue else (position/max).coerceIn(0f,1f),onValueChange={dragging=true;seekValue=it},onValueChangeFinished={onSeek((seekValue*duration).toLong());dragging=false},colors=SliderDefaults.colors(thumbColor=Mint,activeTrackColor=Mint));Row(Modifier.fillMaxWidth(),horizontalArrangement=Arrangement.SpaceBetween){Text("${position/60000}:${((position/1000)%60).toString().padStart(2,'0')}",style=MaterialTheme.typography.labelSmall);Text("${duration/60000}:${((duration/1000)%60).toString().padStart(2,'0')}",style=MaterialTheme.typography.labelSmall)};Row(Modifier.fillMaxWidth(),horizontalArrangement=Arrangement.SpaceEvenly,verticalAlignment=Alignment.CenterVertically){Text("|◀",Modifier.clickable(onClick=onPrevious));Text(if(playing)"Ⅱ" else "▶",color=Mint,modifier=Modifier.clickable(onClick=onToggle));Text("▶|",Modifier.clickable(onClick=onNext))};Spacer(Modifier.height(12.dp))}
}

@Composable private fun AccountPage(status:String,entitlements:String,onCookies:(String,String)->Unit,liked:Set<String>,onSync:()->Unit,onRecommendations:()->Unit){var platform by remember{mutableStateOf("wy")};var cookie by remember{mutableStateOf("")};Column(Modifier.fillMaxSize().padding(24.dp),verticalArrangement=Arrangement.spacedBy(12.dp)){Text("账号与收藏",style=MaterialTheme.typography.headlineMedium);Text("登录仅用于推荐、收藏同步与播放上报；匿名曲库与音源播放保持独立。",color=Color.LightGray);Row{FilterChip(platform=="wy",{platform="wy"},label={Text("网易云")});Spacer(Modifier.width(8.dp));FilterChip(platform=="tx",{platform="tx"},label={Text("QQ 音乐")})};OutlinedTextField(cookie,{cookie=it},label={Text("粘贴 Cookie")},modifier=Modifier.fillMaxWidth(),minLines=3);Button(onClick={onCookies(platform,cookie)},colors=ButtonDefaults.buttonColors(containerColor=Mint,contentColor=Ink)){Text("加密保存并验证登录")};Text(status,color=Mint);Text(entitlements,color=Color.LightGray,style=MaterialTheme.typography.bodySmall);Row(horizontalArrangement=Arrangement.spacedBy(8.dp)){OutlinedButton(onClick=onSync){Text("同步收藏")};OutlinedButton(onClick=onRecommendations){Text("融合每日推荐")}};Text("已同步收藏匹配数：${liked.size}",color=Color.LightGray)} }

@Composable private fun SourcePage(vault:SourceVault){
    val context= LocalContext.current
    var sources by remember { mutableStateOf(runCatching{vault.load()}.getOrDefault(emptyList())) }
    var error by remember { mutableStateOf("") }; var message by remember { mutableStateOf("") }; var url by remember { mutableStateOf("") }; var showUrl by remember { mutableStateOf(false) }
    val picker= rememberLauncherForActivityResult(ActivityResultContracts.OpenMultipleDocuments()) { uris ->
        var added=0;var duplicates=0; val failures=mutableListOf<String>(); val existing=sources.map{hash(it.script)}.toMutableSet()
        uris.forEachIndexed { index,uri -> runCatching {
            val script=context.contentResolver.openInputStream(uri)?.bufferedReader()?.use{it.readText()} ?: error("无法读取")
            require(script.isNotBlank() && script.length<=2_000_000){"脚本为空或超过 2 MB"}
            val digest=hash(script); if(!existing.add(digest)){duplicates++;return@runCatching}
            val metadata=LxScriptRuntime().initialize(script)
            sources=sources+LxSource(java.util.UUID.randomUUID().toString(),metadata.name,metadata.description,metadata.version,metadata.author,metadata.homepage,metadata.sources,metadata.qualities,script,enabled=true,order=sources.size)
            added++
        }.onFailure{failures+="文件 ${index+1}: ${it.message}"} }
        runCatching{vault.save(sources)}.onFailure{failures+="存储失败：${it.message}"}
        message="成功导入 $added 个，重复 $duplicates 个";error=failures.joinToString("；")
    }
    Column(Modifier.fillMaxSize().padding(24.dp)) {
        Text("洛雪音源",style=MaterialTheme.typography.headlineMedium,fontWeight=FontWeight.Bold)
        Text("脚本和来源 URL 通过 Android KeyStore 加密保存。",color=Color.LightGray)
        Spacer(Modifier.height(16.dp))
        Row(horizontalArrangement=Arrangement.spacedBy(8.dp)){Button(onClick={picker.launch(arrayOf("text/*","application/javascript","application/json"))},colors=ButtonDefaults.buttonColors(containerColor=Mint,contentColor=Ink)){Text("选择本地脚本")};OutlinedButton(onClick={showUrl=true}){Text("从 URL 导入")}}
        if(message.isNotBlank()) Text(message,color=Mint,modifier=Modifier.padding(top=8.dp)); if(error.isNotBlank()) Text(error,color=Color(0xFFFFAA9E),style=MaterialTheme.typography.bodySmall,modifier=Modifier.padding(top=4.dp))
        Spacer(Modifier.height(12.dp))
        LazyColumn(verticalArrangement=Arrangement.spacedBy(8.dp)) { items(sources,key={it.id}) { source ->
            Row(Modifier.fillMaxWidth().clip(RoundedCornerShape(16.dp)).background(SurfaceCard).padding(12.dp),verticalAlignment=Alignment.CenterVertically){Column(Modifier.weight(1f)){Text(source.name,fontWeight=FontWeight.SemiBold);Text("${source.sources.joinToString()} · ${source.qualities.joinToString()}",color=Color.LightGray,style=MaterialTheme.typography.bodySmall)};Column(horizontalAlignment=Alignment.CenterHorizontally){Text("↑",Modifier.clickable{moveSource(sources,source.id,-1){sources=it;vault.save(it)}}.padding(4.dp),color=Mint);Text("↓",Modifier.clickable{moveSource(sources,source.id,1){sources=it;vault.save(it)}}.padding(4.dp),color=Mint)};Switch(source.enabled,{enabled->sources=sources.map{if(it.id==source.id)it.copy(enabled=enabled)else it};runCatching{vault.save(sources)}})}
        } }
    }
    if(showUrl) AlertDialog(onDismissRequest={showUrl=false},title={Text("导入音源 URL")},text={OutlinedTextField(url,{url=it},label={Text("https://…")},singleLine=true)},confirmButton={TextButton(onClick={
        val target=url.trim(); showUrl=false
        kotlinx.coroutines.CoroutineScope(kotlinx.coroutines.Dispatchers.IO).launch {
            runCatching {
                val request=okhttp3.Request.Builder().url(target).build();val script=okhttp3.OkHttpClient().newCall(request).execute().use{r->require(r.isSuccessful){"HTTP ${r.code}"};r.body?.string()?.takeIf{it.length<=2_000_000}?:error("空响应或超过 2 MB")}
                val meta=LxScriptRuntime().initialize(script); val digest=hash(script)
                if(sources.none{hash(it.script)==digest}){sources=sources+LxSource(java.util.UUID.randomUUID().toString(),meta.name,meta.description,meta.version,meta.author,meta.homepage,meta.sources,meta.qualities,script,target,order=sources.size);vault.save(sources);message="已导入 ${meta.name}"}else message="该音源已存在"
                error=""
            }.onFailure{error="导入失败：${it.message}"}
        }
    }){Text("导入")}},dismissButton={TextButton(onClick={showUrl=false}){Text("取消")}})
}

private fun hash(value:String)=java.security.MessageDigest.getInstance("SHA-256").digest(value.toByteArray()).joinToString(""){"%02x".format(it)}

private fun moveSource(sources:List<LxSource>,id:String,step:Int,onMoved:(List<LxSource>)->Unit){
    val index=sources.indexOfFirst{it.id==id};val target=index+step
    if(index<0||target !in sources.indices)return
    val moved=sources.toMutableList();java.util.Collections.swap(moved,index,target);onMoved(moved.mapIndexed{order,source->source.copy(order=order)})
}
