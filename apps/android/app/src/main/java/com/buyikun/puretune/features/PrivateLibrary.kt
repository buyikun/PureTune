package com.buyikun.puretune.features

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import okhttp3.Credentials
import okhttp3.OkHttpClient
import okhttp3.Request
import java.net.URLEncoder
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

data class WebDavSettings(val url:String,val username:String,val password:String)
class PrivateLibraryVault(context:Context) {
    private val prefs=context.getSharedPreferences("private-library",Context.MODE_PRIVATE)
    fun load():WebDavSettings?=runCatching { val raw=prefs.getString("secret",null)?:return null;val parts=Base64.decode(raw,Base64.NO_WRAP);val iv=parts.copyOfRange(0,12);val cipher=Cipher.getInstance("AES/GCM/NoPadding");cipher.init(Cipher.DECRYPT_MODE,key(),GCMParameterSpec(128,iv));val fields=String(cipher.doFinal(parts.copyOfRange(12,parts.size))).split('\n',limit=3);WebDavSettings(fields[0],fields[1],fields[2]) }.getOrNull()
    fun save(value:WebDavSettings) { require(value.url.startsWith("https://")){"私人曲库地址必须使用 HTTPS"};val cipher=Cipher.getInstance("AES/GCM/NoPadding");cipher.init(Cipher.ENCRYPT_MODE,key());val encrypted=cipher.doFinal("${value.url}\n${value.username}\n${value.password}".toByteArray());prefs.edit().putString("secret",Base64.encodeToString(cipher.iv+encrypted,Base64.NO_WRAP)).apply() }
    private fun key():SecretKey { val store=KeyStore.getInstance("AndroidKeyStore").apply{load(null)}; (store.getKey("puretune_webdav",null) as? SecretKey)?.let{return it};return KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES,"AndroidKeyStore").apply{init(KeyGenParameterSpec.Builder("puretune_webdav",KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT).setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).build())}.generateKey() }
}
class WebDavLibrary(private val client:OkHttpClient=OkHttpClient()) {
    fun list(settings:WebDavSettings):List<String> {
        require(settings.url.startsWith("https://")){"仅支持 HTTPS WebDAV 地址"}
        val url=settings.url.trimEnd('/')+"/"
        val request=Request.Builder().url(url).method("PROPFIND",okhttp3.RequestBody.create(null,ByteArray(0))).header("Depth","1").header("Authorization",Credentials.basic(settings.username,settings.password)).header("Content-Type","application/xml; charset=utf-8").build()
        return client.newCall(request).execute().use { response -> require(response.code==207||response.isSuccessful){"WebDAV 连接失败：HTTP ${response.code}"};val xml=response.body?.string().orEmpty();Regex("<d:href>(.*?)</d:href>|<href>(.*?)</href>",setOf(RegexOption.IGNORE_CASE)).findAll(xml).mapNotNull{it.groupValues.drop(1).firstOrNull{v->v.isNotBlank()}}.map{it.replace("&amp;","&")}.filter{it!=url&&it.trimEnd('/')!=url.trimEnd('/')}.toList() }
    }
}
