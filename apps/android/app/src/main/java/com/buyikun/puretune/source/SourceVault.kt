package com.buyikun.puretune.source

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import com.buyikun.puretune.model.LxSource
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/** Whole source records, including script and origin URL, are AES-GCM encrypted at rest. */
class SourceVault(context: Context) {
    private val file = File(context.filesDir, "lx-sources.enc")
    private val key: SecretKey by lazy {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (ks.getKey(KEY_ALIAS, null) as? SecretKey) ?: KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore").run {
            init(KeyGenParameterSpec.Builder(KEY_ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT).setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).setRandomizedEncryptionRequired(true).build()); generateKey()
        }
    }
    @Synchronized fun load(): List<LxSource> {
        if (!file.exists()) return emptyList()
        val bytes = file.readBytes(); val iv = bytes.copyOfRange(0, 12); val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, iv))
        val arr = JSONArray(String(cipher.doFinal(bytes.copyOfRange(12, bytes.size)), Charsets.UTF_8))
        return (0 until arr.length()).map { arr.getJSONObject(it).toSource() }
    }
    @Synchronized fun save(sources: List<LxSource>) {
        val arr = JSONArray(); sources.forEach { arr.put(it.toJson()) }
        val cipher = Cipher.getInstance("AES/GCM/NoPadding"); cipher.init(Cipher.ENCRYPT_MODE, key)
        val encrypted = cipher.doFinal(arr.toString().toByteArray())
        file.writeBytes(cipher.iv + encrypted)
    }
    private fun LxSource.toJson() = JSONObject().put("id",id).put("name",name).put("description",description).put("version",version).put("author",author).put("homepage",homepage).put("sources",JSONArray(sources)).put("qualities",JSONArray(qualities)).put("qualitiesBySource",JSONObject().also { map -> qualitiesBySource.forEach { (source, values) -> map.put(source, JSONArray(values)) } }).put("script",script).put("sourceUrl",sourceUrl).put("enabled",enabled).put("order",order)
    private fun JSONObject.toSource(): LxSource {
        val perSource = linkedMapOf<String, List<String>>()
        optJSONObject("qualitiesBySource")?.let { map -> map.keys().forEach { source -> perSource[source] = map.optJSONArray(source).strings() } }
        return LxSource(getString("id"),getString("name"),optString("description"),optString("version"),optString("author"),optString("homepage"),optJSONArray("sources").strings(),optJSONArray("qualities").strings(),getString("script"),optString("sourceUrl"),optBoolean("enabled",true),optInt("order"),perSource)
    }
    private fun JSONArray?.strings() = (0 until (this?.length() ?: 0)).mapNotNull { this?.optString(it)?.takeIf(String::isNotBlank) }
    companion object { private const val KEY_ALIAS = "puretune.lx.sources.v1" }
}
