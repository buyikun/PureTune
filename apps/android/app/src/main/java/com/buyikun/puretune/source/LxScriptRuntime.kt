package com.buyikun.puretune.source

import com.buyikun.puretune.model.LxSource
import com.buyikun.puretune.model.Track
import com.dokar.quickjs.QuickJs
import com.dokar.quickjs.binding.asyncFunction
import com.dokar.quickjs.binding.define
import com.dokar.quickjs.binding.function
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import okhttp3.MediaType.Companion.toMediaTypeOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import org.json.JSONArray
import org.json.JSONObject
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.net.URI
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.spec.X509EncodedKeySpec
import java.util.Base64
import java.util.concurrent.TimeUnit
import java.util.zip.DeflaterOutputStream
import java.util.zip.GZIPInputStream
import java.util.zip.GZIPOutputStream
import java.util.zip.InflaterInputStream
import javax.crypto.Cipher
import javax.crypto.spec.IvParameterSpec
import javax.crypto.spec.SecretKeySpec

/** Runs LX user scripts in the same QuickJS engine on Android and on the JVM test target. */
class LxScriptRuntime(private val http: OkHttpClient = OkHttpClient.Builder().callTimeout(8, TimeUnit.SECONDS).build()) {
    data class Initialized(
        val name: String,
        val description: String,
        val version: String,
        val author: String,
        val homepage: String,
        val sources: List<String>,
        val qualities: List<String>,
        val qualitiesBySource: Map<String, List<String>> = emptyMap(),
    )

    fun initialize(script: String): Initialized = withEngine { engine, host ->
        runCatching {
            installHost(engine, host)
            engine.evaluate<Unit>("$script\n; void 0;", filename = "user-source.js")
            val init = host.initialized ?: error("脚本执行完成，但没有发送 inited 初始化声明")
            parseInitialized(init)
        }.getOrElse { failure -> throw IllegalArgumentException("音源初始化失败：${failure.message ?: failure::class.simpleName}", failure) }
    }

    fun resolve(source: LxSource, track: Track, quality: String): String {
        require(source.enabled && track.source in source.sources && quality in source.qualities) { "当前音源、歌曲或音质不可用" }
        return withEngine { engine, host ->
            try {
                installHost(engine, host)
                engine.evaluate<Unit>("${source.script}\n; void 0;", filename = "user-source.js")
                check(host.initialized != null) { "脚本没有发送 inited 初始化声明" }
                val info = buildMusicInfo(track, quality)
                val payload = JSONObject().put("source", track.source).put("action", "musicUrl")
                    .put("info", JSONObject().put("type", quality).put("quality", quality).put("musicInfo", info)).toString()
                val script = "globalThis.__ptResult = undefined; Promise.resolve(globalThis.__requestHandler(JSON.parse(${JSONObject.quote(payload)}))).then(function(value){globalThis.__ptResult=value;},function(error){globalThis.__ptError=String(error);}); void 0;"
                engine.evaluate<Unit>(script, filename = "puretune-resolve.js")
                check(engine.evaluate<Boolean>("globalThis.__ptResult !== undefined || globalThis.__ptError !== undefined")) { "musicUrl handler 没有返回结果" }
                engine.evaluate<String?>("globalThis.__ptError || null")?.let { throw IllegalStateException(it) }
                val result = engine.evaluate<String?>("JSON.stringify(globalThis.__ptResult)")
                val url = result?.let { org.json.JSONTokener(it).nextValue() as? String }
                    ?: error("musicUrl handler 未返回播放地址")
                require(URI(url).scheme in listOf("http", "https")) { "musicUrl handler 未返回有效 HTTP(S) 播放地址" }
                url
            } catch (failure: Throwable) {
                throw IllegalArgumentException("音源解析播放地址失败：${failure.message ?: failure::class.simpleName}", failure)
            }
        }
    }

    private fun parseInitialized(raw: JSONObject): Initialized {
        val names = PlaybackSources
        val qualitiesBySource = linkedMapOf<String, List<String>>()
        val src = raw.opt("sources")
        var legacySources: List<String>? = null
        if (src is JSONObject) {
            src.keys().forEach { key ->
                if (key in names) {
                    val value = src.optJSONObject(key)
                    val qualities = value?.optJSONArray("qualitys").strings().filter(AllowedQualities::contains).distinct()
                    if (qualities.isNotEmpty()) qualitiesBySource[key] = qualities
                }
            }
        } else if (src is JSONArray) {
            val legacyQualities = raw.optJSONArray("qualitys").strings().filter(AllowedQualities::contains).distinct()
            legacySources = src.strings().filter(names::contains).distinct()
            legacySources.forEach { key -> if (legacyQualities.isNotEmpty()) qualitiesBySource[key] = legacyQualities }
        }
        val sources = legacySources ?: SourceOrder.filter(qualitiesBySource::containsKey)
        val qualities = qualitiesBySource.values.flatten().distinct()
        require(sources.isNotEmpty() && qualities.isNotEmpty()) { "inited 声明没有有效平台或音质" }
        return Initialized(
            raw.optString("name", "未命名音源"), raw.optString("description"), raw.optString("version"),
            raw.optString("author"), raw.optString("homepage"), sources, qualities, qualitiesBySource,
        )
    }

    private fun buildMusicInfo(track: Track, quality: String): JSONObject {
        val songMid = when (track.source) {
            "tx" -> track.externalId.ifBlank { track.trackId }
            else -> track.trackId
        }
        val types = JSONArray().put(JSONObject().put("type", quality).put("size", ""))
        val typeMap = JSONObject().put(quality, JSONObject().put("size", ""))
        val common = JSONObject()
            .put("id", track.trackId).put("songmid", songMid).put("songId", track.songId ?: track.trackId.toLongOrNull() ?: track.trackId)
            .put("song_id", track.songId ?: track.trackId).put("name", track.title).put("songName", track.title)
            .put("singer", track.artist).put("artist", track.artist).put("albumName", track.album).put("album", track.album)
            .put("albumId", track.albumMid.ifBlank { track.trackId }).put("albumMid", track.albumMid.ifBlank { track.trackId })
            .put("source", track.source).put("type", "music").put("quality", quality).put("img", track.coverUrl)
            .put("interval", track.durationMs / 1000).put("types", types).put("_types", typeMap).put("typeUrl", JSONObject())
            .put("strMediaMid", track.mediaMid.ifBlank { songMid }).put("mvId", track.mvId)
            .put("hash", if (track.source == "kg") track.trackId else "")
            .put("rid", if (track.source == "kw") track.trackId else "")
            .put("copyrightId", if (track.source == "mg") track.trackId else "")
        if (track.source == "tx") {
            common.put("songId", track.songId ?: track.trackId.toLongOrNull() ?: 0L)
                .put("albumId", track.albumMid).put("albumMid", track.albumMid)
                .put("strMediaMid", track.mediaMid).put("songmid", songMid)
        }
        common.put("meta", JSONObject(common.toString()))
        return common
    }

    private suspend fun installHost(engine: QuickJs, host: Host) {
        engine.define("__host") {
            function("send") { args -> host.send(args[0].toString(), args.getOrNull(1)?.toString().orEmpty()); null }
            function("request") { args -> host.request(args[0].toString(), args.getOrNull(1)?.toString().orEmpty()) }
            function("md5") { args -> host.md5(args[0].toString()) }
            function("randomBytes") { args -> host.randomBytes((args.firstOrNull() as? Number)?.toInt() ?: 16) }
            function("aes") { args -> host.aes(args.getOrNull(0)?.toString().orEmpty(), args.getOrNull(1)?.toString().orEmpty(), args.getOrNull(2)?.toString().orEmpty(), args.getOrNull(3)?.toString().orEmpty(), args.getOrNull(4)?.toString() == "true") }
            function("aesDecrypt") { args -> host.aesDecrypt(args.getOrNull(0)?.toString().orEmpty(), args.getOrNull(1)?.toString().orEmpty(), args.getOrNull(2)?.toString().orEmpty(), args.getOrNull(3)?.toString().orEmpty()) }
            function("rsa") { args -> host.rsa(args.getOrNull(0)?.toString().orEmpty(), args.getOrNull(1)?.toString().orEmpty()) }
            function("compress") { args -> host.compress(args.getOrNull(0)?.toString().orEmpty(), args.getOrNull(1)?.toString().orEmpty(), args.getOrNull(2)?.toString().orEmpty()) }
            asyncFunction("requestAsync") { args -> host.request(args[0].toString(), args.getOrNull(1)?.toString().orEmpty()) }
            asyncFunction("sleep") { args -> delay(((args.getOrNull(1) as? Number)?.toLong() ?: 0L).coerceIn(0L, 60_000L)); true }
        }
        engine.evaluate<Unit>("$bootstrap\nvoid 0;", filename = "puretune-host.js")
    }

    private interface Host {
        fun send(name: String, payload: String)
        fun request(url: String, options: String): String
        fun md5(value: String): String
        fun randomBytes(size: Int): String
        fun aes(mode: String, key: String, iv: String, value: String, decrypt: Boolean): String
        fun aesDecrypt(mode: String, key: String, iv: String, value: String): String
        fun rsa(publicKey: String, value: String): String
        fun compress(kind: String, operation: String, value: String): String
    }

    private inner class HostImpl : Host {
        var initialized: JSONObject? = null
        override fun send(name: String, payload: String) {
            if (name == "inited") initialized = runCatching { JSONObject(payload) }.getOrElse { throw IllegalArgumentException("inited 数据格式错误：${it.message}") }
        }
        override fun md5(value: String) = MessageDigest.getInstance("MD5").digest(value.toByteArray()).joinToString("") { "%02x".format(it) }
        override fun randomBytes(size: Int): String {
            require(size in 1..4096) { "randomBytes 长度无效" }
            return Base64.getEncoder().encodeToString(ByteArray(size).also(SecureRandom()::nextBytes))
        }
        override fun request(url: String, options: String): String {
            val opt = JSONObject(options)
            val builder = Request.Builder().url(url)
            opt.optJSONObject("headers")?.let { headers -> headers.keys().forEach { builder.header(it, headers.optString(it)) } }
            val method = opt.optString("method", "GET").uppercase()
            val body = opt.opt("body")?.toString()?.toRequestBody(opt.optString("contentType", "application/json; charset=utf-8").toMediaTypeOrNull())
            if (method == "GET" || method == "HEAD") builder.method(method, null) else builder.method(method, body ?: ByteArray(0).toRequestBody())
            return http.newCall(builder.build()).execute().use { response ->
                val responseHeaders = JSONObject().also { target -> response.headers.forEach { (key, value) -> target.put(key, value) } }
                JSONObject().put("response", JSONObject().put("status", response.code).put("headers", responseHeaders)).put("body", response.body?.string().orEmpty()).toString()
            }
        }
        override fun aes(mode: String, key: String, iv: String, value: String, decrypt: Boolean): String {
            val parts = mode.lowercase().removePrefix("aes-").split('-')
            val cipherMode = parts.lastOrNull()?.uppercase()?.takeIf { it == "CBC" || it == "ECB" } ?: "CBC"
            val cipherName = "AES/$cipherMode/PKCS5Padding"
            val cipher = Cipher.getInstance(cipherName)
            val keyBytes = decodeInput(key)
            val ivBytes = decodeInput(iv)
            val keySpec = SecretKeySpec(keyBytes, "AES")
            val operation = if (decrypt) Cipher.DECRYPT_MODE else Cipher.ENCRYPT_MODE
            if (cipherMode == "ECB") cipher.init(operation, keySpec)
            else cipher.init(operation, keySpec, IvParameterSpec(ivBytes))
            val output = cipher.doFinal(decodeInput(value))
            return if (decrypt) output.toString(Charsets.UTF_8) else Base64.getEncoder().encodeToString(output)
        }
        override fun aesDecrypt(mode: String, key: String, iv: String, value: String): String = aes(mode, key, iv, value, true)
        override fun rsa(publicKey: String, value: String): String {
            val normalizedKey = publicKey.replace(Regex("-----BEGIN [^-]+-----|-----END [^-]+-----|\\s"), "")
            val keyBytes = Base64.getDecoder().decode(normalizedKey)
            val key = java.security.KeyFactory.getInstance("RSA").generatePublic(X509EncodedKeySpec(keyBytes))
            return Base64.getEncoder().encodeToString(Cipher.getInstance("RSA/ECB/PKCS1Padding").run { init(Cipher.ENCRYPT_MODE, key); doFinal(value.toByteArray()) })
        }
        override fun compress(kind: String, operation: String, value: String): String {
            val bytes = decodeInput(value)
            return if (operation == "deflate" || operation == "gzip") {
                val output = ByteArrayOutputStream()
                val stream = if (operation == "gzip") GZIPOutputStream(output) else DeflaterOutputStream(output)
                stream.use { it.write(bytes) }
                Base64.getEncoder().encodeToString(output.toByteArray())
            } else {
                val input = ByteArrayInputStream(bytes)
                val stream = if (operation == "gunzip" || kind == "gzip") GZIPInputStream(input) else InflaterInputStream(input)
                Base64.getEncoder().encodeToString(stream.use { it.readBytes() })
            }
        }
    }

    private fun <T> withEngine(block: suspend (QuickJs, HostImpl) -> T): T = runBlocking {
        val host = HostImpl()
        val engine = QuickJs.create(Dispatchers.IO)
        try { block(engine, host) } finally { engine.close() }
    }

    private fun decodeInput(value: String): ByteArray = runCatching { Base64.getDecoder().decode(value) }.getOrElse { value.toByteArray() }
    private fun JSONArray?.strings(): List<String> = (0 until (this?.length() ?: 0)).mapNotNull { this?.optString(it)?.takeIf(String::isNotBlank) }

    companion object {
        private val PlaybackSources = setOf("kw", "kg", "tx", "wy", "mg", "local")
        private val SourceOrder = listOf("kw", "kg", "tx", "wy", "mg", "local")
        private val AllowedQualities = setOf("128k", "320k", "flac", "flac24bit")
        private const val bootstrap = """
            globalThis.__requestHandler = null;
            globalThis.lx = {
              EVENT_NAMES: {request:'request', inited:'inited', updateAlert:'updateAlert'},
              version:'2.0.0', env:'mobile', currentScriptInfo:{},
              on:function(name, handler){ if(name==='request') globalThis.__requestHandler=handler; return Promise.resolve(); },
              send:function(name,data){ __host.send(name, JSON.stringify(data || {})); return Promise.resolve(); },
              request:function(url,options,callback){
                var task=__host.requestAsync(String(url), JSON.stringify(options || {})).then(function(raw){
                  var result=JSON.parse(raw); if(callback) callback(null,result.response,result.body); return result.body;
                }, function(error){ if(callback) callback(error); throw error; });
                task.cancel=function(){return true;}; return task;
              },
              utils:{
                crypto:{
                  md5:function(v){return __host.md5(String(v));},
                  randomBytes:function(n){return Buffer.from(__host.randomBytes(n),'base64');},
                  aesEncrypt:function(mode,key,iv,value){if(arguments.length===3){value=iv;iv=key;key=mode;mode='aes-128-cbc';}var payload=typeof value==='string'?value:Buffer.from(value).toString('base64');return __host.aes(mode || 'aes-128-cbc',String(key),String(iv),payload,false);},
                  aesDecrypt:function(mode,key,iv,value){if(arguments.length===3){value=iv;iv=key;key=mode;mode='aes-128-cbc';}return __host.aesDecrypt(mode || 'aes-128-cbc',String(key),String(iv),String(value));},
                  rsaEncrypt:function(key,value){return __host.rsa(String(key),String(value));}
                },
                buffer:{Buffer:null,from:function(v,e){return Buffer.from(v,e);},concat:function(a){return Buffer.concat(a);},toBuf:function(v){return Buffer.from(v);},bufToString:function(v,e){return Buffer.from(v).toString(e);}},
                zlib:{inflate:function(v){return Buffer.from(__host.compress('deflate','inflate',Buffer.from(v).toString('base64')),'base64');},deflate:function(v){return Buffer.from(__host.compress('deflate','deflate',Buffer.from(v).toString('base64')),'base64');},gzip:function(v){return Buffer.from(__host.compress('gzip','gzip',Buffer.from(v).toString('base64')),'base64');},ungzip:function(v){return Buffer.from(__host.compress('gzip','ungzip',Buffer.from(v).toString('base64')),'base64');},unzip:function(v){return Buffer.from(__host.compress('gzip','ungzip',Buffer.from(v).toString('base64')),'base64');}}
              }
            };
            function Buffer(value, encoding){
              var bytes;
              if (typeof value==='string') {
                if(encoding==='base64'){var alpha='ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';var clean=String(value).replace(/[^A-Za-z0-9+/=]/g,'');bytes=[];for(var i=0;i<clean.length;i+=4){var n=(alpha.indexOf(clean[i])<<18)|(alpha.indexOf(clean[i+1])<<12)|((alpha.indexOf(clean[i+2])&63)<<6)|(alpha.indexOf(clean[i+3])&63);bytes.push((n>>16)&255);if(clean[i+2]!=='=')bytes.push((n>>8)&255);if(clean[i+3]!=='=')bytes.push(n&255);}}
                else if(encoding==='hex'){bytes=[];for(var i=0;i<value.length;i+=2)bytes.push(parseInt(value.slice(i,i+2),16));}
                else if(encoding==='hex'){}
                else if(value && value.type==='Buffer' && value.data)bytes=Array.from(value.data);
                else bytes=Array.from(unescape(encodeURIComponent(value)),function(c){return c.charCodeAt(0);});
              } else bytes=Array.from(value || []);
              bytes.toString=function(enc){if(enc==='base64'){var alpha='ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';var out='';for(var i=0;i<this.length;i+=3){var n=(this[i]<<16)|((this[i+1]||0)<<8)|(this[i+2]||0);out+=alpha[(n>>18)&63]+alpha[(n>>12)&63]+(i+1<this.length?alpha[(n>>6)&63]:'=')+(i+2<this.length?alpha[n&63]:'=');}return out;}if(enc==='hex')return Array.from(this,function(b){return ('0'+b.toString(16)).slice(-2);}).join('');var text='';for(var i=0;i<this.length;i++)text+=String.fromCharCode(this[i]);try{return decodeURIComponent(escape(text));}catch(e){return text;}};
              return bytes;
            }
            Buffer.from=function(v,e){return Buffer(v,e);}; Buffer.alloc=function(n){return Buffer(new Array(n).fill(0));};
            Buffer.concat=function(parts){return Buffer([].concat.apply([],parts.map(function(x){return Array.from(x);})));};
            lx.utils.buffer.Buffer=Buffer;
            var __timerId=0,__timerTasks={};
            globalThis.setTimeout=function(fn,ms){var id=++__timerId;__timerTasks[id]=true;__host.sleep(id,ms).then(function(){if(__timerTasks[id]){delete __timerTasks[id];fn();}});return id;};
            globalThis.setInterval=function(fn,ms){var id=++__timerId;__timerTasks[id]=true;function tick(){if(!__timerTasks[id])return;__host.sleep(id,ms).then(function(){if(__timerTasks[id]){fn();tick();}});}tick();return id;};
            globalThis.clearTimeout=function(id){delete __timerTasks[id];}; globalThis.clearInterval=globalThis.clearTimeout;
            globalThis.console=globalThis.console || {log:function(){}};
        """
    }
}
