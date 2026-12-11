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
    val scope = rememberCoroutineScope()
    fun play(track:Track,startAfterSourceId:String?=null) {
        selected=track; playbackStatus="正在解析音源…"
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
    Scaffold(containerColor=Ink, bottomBar={
        Column(Modifier.background(Ink)) {
            selected?.let { track -> MiniPlayer(track, onClick={page="正在播放"}) }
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
                    LazyColumn(contentPadding=PaddingValues(vertical=10.dp),verticalArrangement=Arrangement.spacedBy(8.dp)) { items(tracks,key={it.catalogTrackKey}){track->TrackRow(track,onClick={play(track)})} }
                }
                "音源" -> SourcePage((LocalContext.current.applicationContext as PureTuneApp).sourceVault)
                "我的" -> Column(Modifier.fillMaxSize().padding(24.dp)){Text("我的音乐",style=MaterialTheme.typography.headlineMedium);Text("账号与收藏同步正在接入",color=Color.LightGray)}
                else -> PlayerPage(selected,playbackStatus,requestedQuality,onQuality={requestedQuality=it;selected?.let{track->play(track)}},onSwitch={selected?.let{track->play(track,winningSourceId)}},onBack={page="发现"})
            }
        }
    }
}

@Composable private fun TrackRow(track:Track,onClick:()->Unit) {
    Row(Modifier.fillMaxWidth().clip(RoundedCornerShape(16.dp)).background(SurfaceCard).clickable(onClick=onClick).padding(12.dp),verticalAlignment=Alignment.CenterVertically) {
        AsyncImage(track.coverUrl,contentDescription=null,modifier=Modifier.size(52.dp).clip(RoundedCornerShape(12.dp)))
        Column(Modifier.weight(1f).padding(start=12.dp)){Text(track.title,maxLines=1,fontWeight=FontWeight.SemiBold);Text("${track.artist} · ${CatalogSearch.displayName(track.source)}",color=Color.LightGray,maxLines=1,style=MaterialTheme.typography.bodySmall)}
        Text("▶",color=Mint,modifier=Modifier.padding(horizontal=8.dp))
    }
}

@Composable private fun MiniPlayer(track:Track,onClick:()->Unit) { Row(Modifier.fillMaxWidth().padding(horizontal=12.dp,vertical=4.dp).clip(RoundedCornerShape(18.dp)).background(SurfaceCard).clickable(onClick=onClick).padding(10.dp),verticalAlignment=Alignment.CenterVertically){AsyncImage(track.coverUrl,null,Modifier.size(42.dp).clip(RoundedCornerShape(12.dp)));Column(Modifier.weight(1f).padding(horizontal=10.dp)){Text(track.title,maxLines=1);Text(track.artist,color=Color.LightGray,style=MaterialTheme.typography.labelSmall)};Text("▶",color=Mint,modifier=Modifier.padding(10.dp))} }

@Composable private fun PlayerPage(track:Track?,status:String,quality:String,onQuality:(String)->Unit,onSwitch:()->Unit,onBack:()->Unit){ Column(Modifier.fillMaxSize().padding(24.dp),horizontalAlignment=Alignment.CenterHorizontally){Text("‹ 返回",Modifier.align(Alignment.Start).clickable(onClick=onBack));Spacer(Modifier.height(42.dp));AsyncImage(track?.coverUrl,null,Modifier.fillMaxWidth().aspectRatio(1f).clip(RoundedCornerShape(30.dp)));Spacer(Modifier.height(24.dp));Text(track?.title?:"暂无播放",style=MaterialTheme.typography.headlineSmall,fontWeight=FontWeight.Bold);Text(track?.artist.orEmpty(),color=Color.LightGray);Text(status,color=Mint);Row(horizontalArrangement=Arrangement.spacedBy(12.dp),verticalAlignment=Alignment.CenterVertically){var expanded by remember{mutableStateOf(false)};TextButton(onClick={expanded=true}){Text("音质：$quality")};DropdownMenu(expanded,{expanded=false}){listOf("128k","320k","flac","flac24bit").forEach{option->DropdownMenuItem(text={Text(option)},onClick={expanded=false;onQuality(option)})}};TextButton(onClick=onSwitch){Text("换源")}};Spacer(Modifier.height(20.dp));Text("歌词将在播放解析后显示",color=Color.Gray);Spacer(Modifier.weight(1f));Slider(value=0f,onValueChange={},colors=SliderDefaults.colors(thumbColor=Mint,activeTrackColor=Mint));Row(Modifier.fillMaxWidth(),horizontalArrangement=Arrangement.SpaceEvenly){Text("◀");Text("Ⅱ",color=Mint);Text("▶")};Spacer(Modifier.height(48.dp))} }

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
