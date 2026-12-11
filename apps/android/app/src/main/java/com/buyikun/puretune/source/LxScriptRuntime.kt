package com.buyikun.puretune.source

import com.buyikun.puretune.model.LxSource
import com.buyikun.puretune.model.Track
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import org.json.JSONObject
import org.mozilla.javascript.Context
import org.mozilla.javascript.ContextFactory
import org.mozilla.javascript.EvaluatorException
import org.mozilla.javascript.Scriptable
import org.mozilla.javascript.ScriptableObject
import java.net.URI
import java.security.MessageDigest
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.ScheduledThreadPoolExecutor
import java.util.concurrent.TimeUnit as JTimeUnit
import java.util.concurrent.ConcurrentHashMap
import java.util.zip.GZIPInputStream
import java.util.zip.InflaterInputStream
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import javax.crypto.Cipher
import javax.crypto.spec.SecretKeySpec
import javax.crypto.spec.IvParameterSpec
import javax.crypto.spec.GCMParameterSpec

/** Sandboxed ECMAScript host for the LX request/inited contract. No Java packages are exposed. */
class LxScriptRuntime(private val http: OkHttpClient = OkHttpClient.Builder().callTimeout(8,TimeUnit.SECONDS).build()) {
    data class Initialized(val name:String,val description:String,val version:String,val author:String,val homepage:String,val sources:List<String>,val qualities:List<String>)
    private val ids = AtomicInteger()
    private val timers = ScheduledThreadPoolExecutor(1) { r -> Thread(r, "lx-timer").apply { isDaemon = true } }
    private val activeTimers = ConcurrentHashMap<Int, java.util.concurrent.ScheduledFuture<*>>()
    fun initialize(script: String): Initialized {
        val cx = context()
        try {
            val scope = cx.initSafeStandardObjects()
            val capture = Capture()
            ScriptableObject.putProperty(scope,"__host",Context.javaToJS(capture,scope))
            cx.evaluateString(scope, bootstrap, "puretune-host", 1, null)
            cx.evaluateString(scope, script, "user-source", 1, null)
            val init = capture.initialized ?: error("音源脚本未发送 inited 初始化声明")
            val sources = init.optJSONArray("sources").toStrings().filter(PlaybackSources::contains).distinct()
            val qualityValues = init.optJSONArray("qualitys").toStrings()
            val qualities = qualityValues.filter(setOf("128k","320k","flac","flac24bit")::contains).distinct()
            require(sources.isNotEmpty() && qualities.isNotEmpty()) { "音源 inited 声明没有有效平台或音质" }
            return Initialized(init.optString("name","未命名音源"),init.optString("description"),init.optString("version"),init.optString("author"),init.optString("homepage"),sources,qualities)
        } finally { Context.exit() }
    }

    fun resolve(source: LxSource, track: Track, quality: String): String {
        require(source.enabled && track.source in source.sources && quality in source.qualities)
        val cx=context()
        try {
            val scope=cx.initSafeStandardObjects(); val capture=Capture()
            ScriptableObject.putProperty(scope,"__host",Context.javaToJS(capture,scope))
            cx.evaluateString(scope,bootstrap,"puretune-host",1,null); cx.evaluateString(scope,source.script,"user-source",1,null)
            val info=JSONObject().put("id",track.trackId).put("songmid",if(track.source=="tx")track.externalId.ifBlank{track.trackId} else track.externalId).put("hash",if(track.source=="kg")track.trackId else "").put("strMediaMid",track.mediaMid).put("copyrightId",if(track.source=="mg")track.trackId else "").put("songId",track.externalId.takeIf{track.source=="tx"}?:track.trackId).put("rid",if(track.source=="kw")track.trackId else "").put("musicId",track.trackId).put("name",track.title).put("singer",track.artist).put("albumName",track.album).put("img",track.coverUrl).put("interval",track.durationMs/1000).put("source",track.source).put("types",org.json.JSONArray().put(JSONObject().put("type",quality).put("size",""))).put("_types",JSONObject().put(quality,JSONObject().put("size","")))
            val args=JSONObject().put("source",track.source).put("action","musicUrl").put("info",JSONObject().put("type",quality).put("musicInfo",info)).toString()
            val result=cx.evaluateString(scope,"lx.__handler(JSON.parse(${JSONObject.quote(args)}))","resolve",1,null)
            val url=Context.toString(result); require(URI(url).scheme in listOf("http","https")) { "脚本未返回有效 HTTP(S) 播放地址" }; return url
        } finally { Context.exit() }
    }

    inner class Capture {
        var initialized:JSONObject?=null
        @Suppress("unused") fun send(name:String,json:String) {
            if(name=="inited") {
                val raw=JSONObject(json)
                initialized=raw
            }
        }
        @Suppress("unused") fun md5(value:String):String = MessageDigest.getInstance("MD5").digest(value.toByteArray()).joinToString(""){"%02x".format(it)}
        @Suppress("unused") fun base64(value:String):String = java.util.Base64.getEncoder().encodeToString(value.toByteArray())
        @Suppress("unused") fun crypto(algorithm:String, key:String, iv:String, value:String):String {
            val decrypt=algorithm.contains("decrypt",true)
            val normalized=algorithm.uppercase().replace("-DECRYPT","").replace("AES-", "AES/").let { if(it=="AES/CBC"||it=="AES/CTR") "$it/PKCS5Padding" else it }
            val cipher=Cipher.getInstance(normalized)
            val rawKey=decodeBytes(key)
            val keySpec=SecretKeySpec(rawKey,normalized.substringBefore('/'))
            if(normalized.endsWith("GCM/NoPadding")) cipher.init(if(decrypt)Cipher.DECRYPT_MODE else Cipher.ENCRYPT_MODE,keySpec,GCMParameterSpec(128,decodeBytes(iv)))
            else { val ivBytes=decodeBytes(iv); cipher.init(if(decrypt)Cipher.DECRYPT_MODE else Cipher.ENCRYPT_MODE,keySpec,if(ivBytes.isNotEmpty()) IvParameterSpec(ivBytes) else null) }
            val result=cipher.doFinal(decodeBytes(value))
            return if(decrypt)result.toString(Charsets.UTF_8) else java.util.Base64.getEncoder().encodeToString(result)
        }
        @Suppress("unused") fun inflate(kind:String, encoded:String):String {
            val bytes=if(encoded.all{it.code in 0..255})encoded.toByteArray(Charsets.ISO_8859_1) else java.util.Base64.getDecoder().decode(encoded)
            val stream=ByteArrayInputStream(bytes)
            val input=if(kind.equals("gzip",true)) GZIPInputStream(stream) else InflaterInputStream(stream)
            return input.use{it.readBytes().toString(Charsets.UTF_8)}
        }
        @Suppress("unused") fun timer(id:Int, delay:Int, repeat:Boolean) {
            if(repeat) activeTimers[id]=timers.scheduleAtFixedRate({ },delay.toLong().coerceAtLeast(1),delay.toLong().coerceAtLeast(1),JTimeUnit.MILLISECONDS)
            else activeTimers[id]=timers.schedule({activeTimers.remove(id)},delay.toLong().coerceAtLeast(0),JTimeUnit.MILLISECONDS)
        }
        @Suppress("unused") fun clearTimer(id:Int) { activeTimers.remove(id)?.cancel(false) }
        private fun decodeBytes(v:String)=runCatching{java.util.Base64.getDecoder().decode(v)}.getOrElse{v.toByteArray()}
        @Suppress("unused") fun request(url:String,options:String):String {
            val opt=JSONObject(options); val builder=Request.Builder().url(url)
            val headers=opt.optJSONObject("headers"); headers?.keys()?.forEach { key -> builder.header(key,headers.optString(key)) }
            val method=opt.optString("method","GET").uppercase()
            if(method=="GET" || method=="HEAD") builder.method(method,null) else builder.method(method,opt.optString("body").toRequestBody())
            return http.newCall(builder.build()).execute().use { response -> val body=response.body?.string().orEmpty(); JSONObject().put("response",JSONObject().put("status",response.code).put("headers",JSONObject())).put("body",body).toString() }
        }
    }
    private fun context()=limitedFactory.enterContext().apply { optimizationLevel=-1; languageVersion=Context.VERSION_ES6; instructionObserverThreshold=10_000; setMaximumInterpreterStackDepth(256); setClassShutter { it == Capture::class.java.name }; setWrapFactory(org.mozilla.javascript.WrapFactory().apply { isJavaPrimitiveWrap=false }) }
    private fun org.json.JSONArray?.toStrings()=(0 until (this?.length()?:0)).mapNotNull{this?.optString(it)}
    private fun JSONObject?.keysAsStrings()=this?.keys()?.asSequence()?.toList().orEmpty()
    companion object {
        private val PlaybackSources=setOf("kw","kg","tx","wy","mg","local")
        private val limitedFactory=object:ContextFactory(){override fun observeInstructionCount(cx:Context,instructionCount:Int){throw EvaluatorException("音源脚本执行超时")}}
        private const val bootstrap="""
          function Promise(executor){var state=0,value;var callbacks=[];function settle(s,v){if(state)return;state=s;value=v;callbacks.forEach(function(c){s===1?c.ok(v):c.fail(v)})};this.then=function(ok,fail){return new Promise(function(resolve,reject){var c={ok:function(v){try{resolve(ok?ok(v):v)}catch(e){reject(e)}},fail:function(e){try{if(fail)resolve(fail(e));else reject(e)}catch(x){reject(x)}}};if(!state)callbacks.push(c);else(state===1?c.ok:c.fail)(value)})};this.catch=function(f){return this.then(null,f)};try{executor(function(v){settle(1,v)},function(e){settle(2,e)})}catch(e){settle(2,e)}}
          Promise.resolve=function(v){return new Promise(function(resolve){resolve(v)})}; Promise.reject=function(e){return new Promise(function(_,reject){reject(e)})};
          var __events=[]; var lx={EVENT_NAMES:{request:'request',inited:'inited',updateAlert:'updateAlert'},version:'2.0.0',env:'android',currentScriptInfo:{},__handler:null,
            on:function(n,f){if(n==='request')this.__handler=f;return Promise.resolve()},
            send:function(n,d){if(n==='inited'&&d){var src=d.sources,q=d.qualitys;var ss=Array.isArray(src)?src:(src&&typeof src==='object'?Object.keys(src):[]);var qs=Array.isArray(q)?q:(q&&typeof q==='object'?Object.keys(q):[]);__host.send(n,'{"name":"'+String(d.name||'')+'","sources":['+ss.map(function(x){return '"'+x+'"'}).join(',')+'],"qualitys":['+qs.map(function(x){return '"'+x+'"'}).join(',')+']}');}else __host.send(n,JSON.stringify(d||{}));return Promise.resolve()},
            request:function(url,opts,cb){var r=JSON.parse(__host.request(String(url),JSON.stringify(opts||{}))); if(cb)cb(null,r.response,r.body);return Promise.resolve(r.body)},
            utils:{crypto:{md5:function(s){return __host.md5(String(s))},base64Encode:function(s){return __host.base64(String(s))},aesEncrypt:function(k,i,v){return __host.crypto('AES/CBC/PKCS5Padding',k,i,v)},aesDecrypt:function(k,i,v){return __host.crypto('AES/CBC/PKCS5Padding-decrypt',k,i,v)}},buffer:{Buffer:null,bufToString:function(b){return Buffer(b).toString()},toBuf:function(s){return Buffer.from(s)},from:function(v){return Buffer.from(v)}},zlib:{gzip:function(v){return __host.inflate('gzip',Buffer(v).toString())},ungzip:function(v){return __host.inflate('gzip',Buffer(v).toString())},inflate:function(v){return __host.inflate('deflate',Buffer(v).toString())},unzip:function(v){return __host.inflate('gzip',Buffer(v).toString())}}}};
          function Buffer(v,enc){var a;if(enc==='base64'){var alpha='ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';var clean=String(v).replace(/[^A-Za-z0-9+/]/g,'');a=[];for(var bi=0;bi<clean.length;bi+=4){var n=(alpha.indexOf(clean[bi])<<18)|(alpha.indexOf(clean[bi+1])<<12)|((alpha.indexOf(clean[bi+2])&63)<<6)|(alpha.indexOf(clean[bi+3])&63);a.push((n>>16)&255);if(clean[bi+2]!=='=')a.push((n>>8)&255);if(clean[bi+3]!=='=')a.push(n&255)}}else a=typeof v==='string'?Array.from(unescape(encodeURIComponent(v))).map(function(c){return c.charCodeAt(0)}):(v||[]);a=Array.prototype.slice.call(a);a.toString=function(format){if(format==='base64')return __host.base64(String.fromCharCode.apply(null,this));return String.fromCharCode.apply(null,this)};a.toJSON=function(){return {type:'Buffer',data:Array.prototype.slice.call(this)}};return a}; Buffer.from=function(v,enc){return Buffer(v,enc)}; Buffer.alloc=function(n){return Buffer(Array(n).fill(0))}; lx.utils.buffer.Buffer=Buffer;
          var __timerId=0,__timers={};function __schedule(fn,ms,repeat){var id=++__timerId;__timers[id]=fn;__host.timer(id,ms|0,repeat);return id};function setTimeout(fn,ms){return __schedule(fn,ms,false)};function setInterval(fn,ms){return __schedule(fn,ms,true)};function clearTimeout(id){delete __timers[id];__host.clearTimer(id)};function clearInterval(id){clearTimeout(id)};
          function __invokeTimer(id){if(__timers[id])__timers[id]()};
        """
    }
}
