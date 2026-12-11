package com.buyikun.puretune.account

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import com.buyikun.puretune.model.Track
import okhttp3.FormBody
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.MediaType.Companion.toMediaType
import org.json.JSONArray
import org.json.JSONObject
import java.math.BigInteger
import java.net.URLEncoder
import java.security.KeyStore
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.concurrent.TimeUnit
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.IvParameterSpec
import javax.crypto.spec.SecretKeySpec
import android.util.Base64

object AccountTrackLogic {
    fun mergeDaily(wy:List<Track>,tx:List<Track>,limit:Int=30):List<Track>{val out=mutableListOf<Track>();var i=0;while(out.size<limit&&(i<wy.size||i<tx.size)){listOfNotNull(wy.getOrNull(i),tx.getOrNull(i)).forEach{t->if(out.size<limit&&out.none{it.title.equals(t.title,true)&&it.artist.equals(t.artist,true)&&kotlin.math.abs(it.durationMs-t.durationMs)<=3000})out+=t};i++};return out}
    fun qqFavoriteSongId(track:Track):String?=track.takeIf{it.source=="tx"&&it.externalId.isNotBlank()&&it.trackId.toLongOrNull()?.let{n->n>0}==true}?.trackId
}

class AccountRepository(context:Context) {
    private val prefs=context.getSharedPreferences("account-session",Context.MODE_PRIVATE)
    private val http=OkHttpClient.Builder().cookieJar(PlatformCookieJar(prefs)).callTimeout(20,TimeUnit.SECONDS).build()
    private val vault=CookieVault(context)
    private data class Account(val loggedIn:Boolean,val name:String,val vip:Boolean,val label:String="未知",val userId:Long=0)
    data class Entitlement(val platform:String,val loggedIn:Boolean,val verified:Boolean,val label:String="未知") {
        val display:String get()=when{!loggedIn->"未登录";!verified->"权益待验证";else->"会员权益已验证：$label"}
    }
    fun login(platform:String,cookies:String):String {
        require(platform in setOf("wy","tx"))
        val clean=cookies.trim().removePrefix("Cookie:").trim().split(';').mapNotNull{part->val i=part.indexOf('=');if(i>0)part.substring(0,i).trim() to part.substring(i+1).trim() else null}.toMap()
        require(clean.isNotEmpty()){"请输入有效 Cookie"}
        if(platform=="tx") require(clean.keys.any{it in setOf("qqmusic_key","qm_keyst","qqmusic_playback_key")}) { "QQ Cookie 缺少音乐站登录票据（qqmusic_key / qm_keyst）" }
        vault.save(platform,JSONObject(clean).toString())
        val account=if(platform=="wy") neteaseAccount() else qqAccount()
        require(account.loggedIn){"Cookie 未通过平台验证"}
        return "${if(platform=="wy")"网易云" else "QQ 音乐"}：${account.name} · ${if(account.vip)"会员权益已验证" else "会员权益未验证"}"
    }
    fun syncFavorites():Set<String>{
        val result=linkedSetOf<String>()
        if(vault.load("wy")!=null){val a=neteaseAccount();if(a.loggedIn){val ids=neteasePost("/weapi/song/like/get",JSONObject().put("uid",a.userId)).optJSONArray("ids");for(i in 0 until (ids?.length()?:0))result+="wy:${ids!!.optLong(i)}"}}
        if(vault.load("tx")!=null){val req=qqReq("music.srfDissInfo.DissInfo","CgiGetDiss",JSONObject().put("disstid",0).put("dirid",201).put("tag",true).put("song_begin",0).put("song_num",1000).put("userinfo",true).put("orderlist",true).put("enc_host_uin",qqUin()));val root=qqPost(req);val rows=root.optJSONObject("req_1")?.optJSONObject("data")?.optJSONArray("songlist");for(t in parseQqSongs(rows?:JSONArray()))result+="tx:${t.externalId}"
            val legacy=root.optJSONObject("req_1")?.optJSONObject("data")?.optJSONArray("songlist");if(legacy==null)collectQqIds(root,result)}
        return result
    }
    fun dailyRecommendations():List<Track>{val wy=if(vault.load("wy")!=null)runCatching{parseNeteaseSongs(neteasePost("/weapi/v3/discovery/recommend/songs",JSONObject()).optJSONObject("data")?.optJSONArray("dailySongs"),"wy")}.getOrDefault(emptyList())else emptyList();val tx=if(vault.load("tx")!=null)runCatching{parseQqSongs(qqDaily())}.getOrDefault(emptyList())else emptyList();return mergeDaily(wy,tx)}
    fun neteaseEntitlement():Entitlement{if(vault.load("wy")==null)return Entitlement("wy",false,false);val a=neteaseAccount();return Entitlement("wy",a.loggedIn,a.loggedIn&&a.vip,"vipType=${if(a.vip)"会员" else "非会员或未验证"}")}
    fun qqEntitlement():Entitlement{if(vault.load("tx")==null)return Entitlement("tx",false,false);val a=qqAccount();return Entitlement("tx",a.loggedIn,a.loggedIn,a.label)}
    fun reportNeteasePlay(track:Track,playedSeconds:Int):Boolean{if(track.source!="wy"||playedSeconds<10||vault.load("wy")==null)return false;return runCatching{val logs=JSONArray().put(JSONObject().put("action","play").put("json",JSONObject().put("download",0).put("end","playend").put("id",track.trackId.toLong()).put("sourceId",track.externalId).put("time",playedSeconds).put("type","song").put("wifi",0).put("source","list")));neteasePost("/weapi/feedback/weblog",JSONObject().put("logs",logs.toString())).optInt("code")==200}.getOrDefault(false)}
    fun toggleFavorite(track:Track,liked:Boolean):Boolean=when(track.source){"wy"->runCatching{neteasePost("/weapi/radio/like",JSONObject().put("alg","itembased").put("trackId",track.trackId.toLong()).put("like",liked).put("time","3")).optInt("code")==200}.getOrDefault(false);"tx"->runCatching{val songId=AccountTrackLogic.qqFavoriteSongId(track)?.toLongOrNull()?:return@runCatching false;val req=qqReq("music.musicasset.PlaylistDetailWrite",if(liked)"AddSonglist" else "DelSonglist",JSONObject().put("dirId",201).put("tid",0).put("bFmtUtf8",true).put("v_songInfo",JSONArray().put(JSONObject().put("songId",songId).put("songType",0))));val root=qqPost(req);val r=root.optJSONObject("req_1")?:return@runCatching false; r.optInt("code",-1)==0&&r.optJSONObject("data")?.optInt("retCode",-1)==0}.getOrDefault(false);else->false}
    private fun neteaseAccount():Account=runCatching{val root=neteasePost("/weapi/nuser/account/get",JSONObject());val profile=root.optJSONObject("profile")?:return@runCatching Account(false,"",false);val uid=profile.optLong("userId");prefs.edit().putLong("wy.uid",uid).apply();Account(uid>0,profile.optString("nickname","网易云用户"),profile.optInt("vipType")>0,"vipType=${profile.optInt("vipType")}",uid)}.getOrDefault(Account(false,"",false))
    private fun qqAccount():Account=runCatching{val cookie=vault.load("tx")?:return@runCatching Account(false,"",false);val uin=cookie.optString("uin",cookie.optString("wxuin",cookie.optString("p_uin"))).filter(Char::isDigit);val token=cookie.optString("qm_keyst",cookie.optString("qqmusic_key",cookie.optString("qqmusic_playback_key")));if(uin.isBlank()||token.isBlank())return@runCatching Account(false,"",false);prefs.edit().putString("tx.uin",uin).apply();val root=qqPost(qqReq("music.srfDissInfo.aiDissInfo","uniform_get_Dissinfo",JSONObject().put("dirid",202).put("optype",3).put("tag",1).put("userinfo",0).put("pic_dpi",300)));val valid=root.optJSONObject("req_1")?.optInt("code",-1)==0;val profile=qqPost(qqReq("music.UserInfo.userInfoServer","GetLoginUserInfo",JSONObject()));val data=profile.optJSONObject("req_1")?.optJSONObject("data")?:JSONObject();val vip=data.optInt("is_vip")==1||data.optInt("vip_type")>0;Account(valid, data.optString("nick", "QQ $uin"),vip,if(vip)"绿钻 VIP" else "已验证登录；会员权益未确认")}.getOrDefault(Account(false,"",false))
    private fun neteasePost(path:String,payload:JSONObject):JSONObject{val encrypted=weEncrypt(payload.toString());val form=FormBody.Builder().add("params",encrypted.first).add("encSecKey",encrypted.second).build();val req=Request.Builder().url("https://music.163.com${path.replace("/api/","/weapi/")}").header("Referer","https://music.163.com/").post(form).build();return http.newCall(req).execute().use{JSONObject(it.body?.string().orEmpty())}}
    private fun qqDaily():JSONArray{val root=qqPost(qqReq("music.srfDissInfo.aiDissInfo","uniform_get_Dissinfo",JSONObject().put("dirid",202).put("optype",3).put("tag",1).put("userinfo",0).put("pic_dpi",300)));val r=root.optJSONObject("req_1");check(r?.optInt("code",-1)==0){"QQ 每日推荐接口拒绝请求（${r?.optInt("code")}）"};return r?.optJSONObject("data")?.optJSONArray("songlist")?:JSONArray()}
    private fun qqUin():String=vault.load("tx")?.let{it.optString("uin",it.optString("wxuin",it.optString("p_uin"))).filter(Char::isDigit)}?:"0"
    private fun qqReq(module:String,method:String,param:JSONObject):JSONObject{val cookies=vault.load("tx")?:JSONObject();val comm=JSONObject().put("ct",11).put("cv",14090008).put("v",14090008).put("chid","10003505").put("tmeAppID","qqmusic").put("qq",qqUin()).put("uin",qqUin()).put("authst",cookies.optString("qm_keyst",cookies.optString("qqmusic_key"))).put("tmeLoginType",if(cookies.has("wxuin"))1 else 2).put("format","json");if(cookies.has("wxopenid"))comm.put("openid",cookies.optString("wxopenid"));return JSONObject().put("comm",comm).put("req_1",JSONObject().put("module",module).put("method",method).put("param",param))}
    private fun qqPost(json:JSONObject):JSONObject{val req=Request.Builder().url("https://u.y.qq.com/cgi-bin/musicu.fcg").header("Referer","https://y.qq.com/").header("Cookie",vault.load("tx")?.let{o->o.keys().asSequence().joinToString("; "){"$it=${o.optString(it)}"}}.orEmpty()).post(json.toString().toRequestBody("application/json; charset=utf-8".toMediaType())).build();return http.newCall(req).execute().use{JSONObject(it.body?.string().orEmpty())}}
    private fun collectQqIds(root:JSONObject,out:MutableSet<String>){fun walk(value:Any?,depth:Int){if(depth>8)return;when(value){is JSONObject->{val id=value.optString("songmid").ifBlank{value.optString("mid")};if(id.isNotBlank())out+="tx:$id";val it=value.keys();while(it.hasNext())walk(value.opt(it.next()),depth+1)};is JSONArray->for(i in 0 until value.length())walk(value.opt(i),depth+1)}};walk(root,0)}
    private fun parseNeteaseSongs(rows:JSONArray?,source:String):List<Track> = (0 until (rows?.length()?:0)).mapNotNull{i->val o=rows!!.optJSONObject(i)?:return@mapNotNull null;val id=o.optString("id");if(id.isBlank())return@mapNotNull null;val artists=o.optJSONArray("ar")?:o.optJSONArray("artists");Track(source=source,trackId=id,title=o.optString("name"),artist=(0 until (artists?.length()?:0)).mapNotNull{artists!!.optJSONObject(it)?.optString("name")}.joinToString(" / "),durationMs=o.optLong("dt"),coverUrl=o.optJSONObject("al")?.optString("picUrl").orEmpty(),externalId=id)}
    private fun parseQqSongs(rows:JSONArray):List<Track> = (0 until rows.length()).mapNotNull{i->val o=rows.optJSONObject(i)?:return@mapNotNull null;val mid=o.optString("songmid").ifBlank{o.optString("mid")};if(mid.isBlank())return@mapNotNull null;val songId=o.optLong("id").takeIf{it>0}?.toString()?:"";val singers=o.optJSONArray("singer");val album=o.optJSONObject("album");val file=o.optJSONObject("file");Track(source="tx",trackId=songId,title=o.optString("name"),artist=(0 until (singers?.length()?:0)).mapNotNull{singers!!.optJSONObject(it)?.optString("name")}.joinToString(" / "),album=album?.optString("name").orEmpty(),durationMs=o.optLong("interval")*1000,coverUrl=album?.optString("mid")?.let{"https://y.gtimg.cn/music/photo_new/T002R300x300M000$it.jpg"}.orEmpty(),mediaMid=file?.optString("media_mid").orEmpty(),externalId=mid)}
    private fun mergeDaily(wy:List<Track>,tx:List<Track>)=AccountTrackLogic.mergeDaily(wy,tx)
    private fun weEncrypt(json: String): Pair<String, String> {
        val random = ByteArray(16)
        SecureRandom().nextBytes(random)
        val alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789"
        val key = String(CharArray(16) { i -> alphabet[(random[i].toInt() and 255) % 62] })
        val keyBytes: ByteArray = key.toByteArray(Charsets.UTF_8)
        val iv = "0102030405060708".toByteArray(Charsets.UTF_8)
        val preset = "0CoJUm6Qyw8W8jud".toByteArray(Charsets.UTF_8)
        val first: ByteArray = aesCbc(json.toByteArray(Charsets.UTF_8), preset, iv)
        val second: ByteArray = aesCbc(first, keyBytes, iv)
        val params = Base64.encodeToString(second, Base64.NO_WRAP)
        val modulusHex = "00e0b509f6259df8642dbc35662901477df22677ec152b5ff68ace615bb7b725152b3ab17a876aea8a5aa76d2e417629ec4ee341f56135fccf695280104e0312ecbda92557c93870114af6c9d05c4f7f0c3685b7a46bee255932575cce10b424d813cfe4875d3e82047b97ddef52741d546b8e289dc6935b3ece0462db0a22b8e7"
        val reversedKey = key.reversed().toByteArray(Charsets.UTF_8)
        val encrypted = BigInteger(1, reversedKey).modPow(BigInteger("10001", 16), BigInteger(modulusHex, 16))
            .toString(16).padStart(256, '0')
        return params to encrypted
    }

    private fun aesCbc(data:ByteArray,key:ByteArray,iv:ByteArray)=Cipher.getInstance("AES/CBC/PKCS5Padding").run{init(Cipher.ENCRYPT_MODE,SecretKeySpec(key,"AES"),IvParameterSpec(iv));doFinal(data)}
}

private class PlatformCookieJar(private val prefs:android.content.SharedPreferences):okhttp3.CookieJar {
 override fun saveFromResponse(url:okhttp3.HttpUrl,cookies:List<okhttp3.Cookie>){val name=if(url.host.contains("163.com"))"wy" else "tx";val old=runCatching{JSONObject(prefs.getString("$name.cookies", "{}"))}.getOrDefault(JSONObject());cookies.forEach{old.put(it.name,it.value)};prefs.edit().putString("$name.cookies",old.toString()).apply()}
 override fun loadForRequest(url:okhttp3.HttpUrl):List<okhttp3.Cookie>{val name=if(url.host.contains("163.com"))"wy" else "tx";val obj=runCatching{JSONObject(prefs.getString("$name.cookies", "{}"))}.getOrDefault(JSONObject());return obj.keys().asSequence().mapNotNull{k->runCatching{okhttp3.Cookie.Builder().name(k).value(obj.getString(k)).domain(url.host).build()}.getOrNull()}.toList()}
}
private class CookieVault(context:Context){private val prefs=context.getSharedPreferences("encrypted-account",0);private val key:SecretKey by lazy{val ks=KeyStore.getInstance("AndroidKeyStore").apply{load(null)};(ks.getKey("puretune.account.cookies.v1",null) as? SecretKey)?:KeyGenerator.getInstance("AES","AndroidKeyStore").run{init(KeyGenParameterSpec.Builder("puretune.account.cookies.v1",KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT).setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).build());generateKey()}};fun save(platform:String,value:String){val c=Cipher.getInstance("AES/GCM/NoPadding");c.init(Cipher.ENCRYPT_MODE,key);prefs.edit().putString(platform,Base64.encodeToString(c.iv+c.doFinal(value.toByteArray()),Base64.NO_WRAP)).apply()};fun load(platform:String):JSONObject?{val raw=prefs.getString(platform,null)?:return null;return runCatching{val bytes=Base64.decode(raw,Base64.DEFAULT);val c=Cipher.getInstance("AES/GCM/NoPadding");c.init(Cipher.DECRYPT_MODE,key,javax.crypto.spec.GCMParameterSpec(128,bytes.copyOfRange(0,12)));JSONObject(String(c.doFinal(bytes.copyOfRange(12,bytes.size))))}.getOrNull()}}
