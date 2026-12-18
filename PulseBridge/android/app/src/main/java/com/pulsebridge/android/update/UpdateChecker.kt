package com.pulsebridge.android.update

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.provider.Settings
import android.util.Log
import androidx.core.content.FileProvider
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.net.HttpURLConnection
import java.security.MessageDigest

data class RemoteUpdate(
    val versionName: String,
    val apkUrl: String,
    val sha256: String,
    val notes: String?
)

object UpdateChecker {
    private const val TAG = "PulseBridgeUpdate"
    private const val OWNER = "Vaelmir"
    private const val REPO = "pulsebridge"
    private const val API_URL = "https://api.github.com/repos/$OWNER/$REPO/releases/latest"
    private const val SUMS_NAME = "SHA256SUMS.txt"
    private const val APK_NAME = "PulseBridge.apk"
    private const val TIMEOUT_MS = 15_000

    suspend fun checkLatest(context: Context): RemoteUpdate? = withContext(Dispatchers.IO) {
        val installed = runCatching {
            context.packageManager.getPackageInfo(context.packageName, 0).versionName
        }.getOrNull() ?: return@withContext null

        val release = fetchJson(API_URL) ?: return@withContext null
        val tag = release.optString("tag_name")
        val version = parseSemver(tag) ?: return@withContext null
        val installedVersion = parseSemver(installed) ?: return@withContext null
        if (!isNewer(version, installedVersion)) return@withContext null

        val assets = release.optJSONArray("assets") ?: JSONArray()
        var apkUrl: String? = null
        var sumsUrl: String? = null
        for (i in 0 until assets.length()) {
            val asset = assets.optJSONObject(i) ?: continue
            when (asset.optString("name")) {
                APK_NAME -> apkUrl = asset.optString("browser_download_url")
                SUMS_NAME -> sumsUrl = asset.optString("browser_download_url")
            }
        }
        val url = apkUrl ?: return@withContext null
        val sumsText = sumsUrl?.let { fetchText(it) } ?: return@withContext null
        val sha = parseSha256(sumsText, APK_NAME) ?: return@withContext null

        RemoteUpdate(
            versionName = tag.removePrefix("v").removePrefix("V"),
            apkUrl = url,
            sha256 = sha,
            notes = if (release.isNull("body")) null else release.optString("body").ifBlank { null }
        )
    }

    suspend fun downloadApk(update: RemoteUpdate, context: Context): File = withContext(Dispatchers.IO) {
        val base = context.getExternalFilesDir(null) ?: context.filesDir
        val dir = File(base, "updates").apply { mkdirs() }
        val target = File(dir, "PulseBridge.apk")
        download(update.apkUrl, target)
        val actual = sha256(target)
        if (!actual.equals(update.sha256, ignoreCase = true)) {
            target.delete()
            throw IllegalStateException("SHA-256 verification failed for the downloaded update.")
        }
        target
    }

    fun launchInstall(context: Context, apk: File): Boolean {
        return try {
            val uri = FileProvider.getUriForFile(context, "${context.packageName}.fileprovider", apk)
            val intent = Intent(Intent.ACTION_VIEW).apply {
                setDataAndType(uri, "application/vnd.android.package-archive")
                addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            }
            context.startActivity(intent)
            true
        } catch (e: Exception) {
            Log.w(TAG, "Could not launch package installer", e)
            false
        }
    }

    fun openUnknownAppsSettings(context: Context) {
        try {
            val intent = Intent(
                Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                Uri.parse("package:${context.packageName}")
            )
            context.startActivity(intent)
        } catch (e: Exception) {
            Log.w(TAG, "Could not open unknown apps settings", e)
        }
    }

    internal fun parseSemver(value: String?): Triple<Int, Int, Int>? {
        if (value.isNullOrBlank()) return null
        val cleaned = value.trim().removePrefix("v").removePrefix("V")
        val parts = cleaned.split('.', '-').mapNotNull { it.toIntOrNull() }
        if (parts.size < 3) return null
        return Triple(parts[0], parts[1], parts[2])
    }

    internal fun isNewer(candidate: Triple<Int, Int, Int>, current: Triple<Int, Int, Int>): Boolean =
        candidate.first > current.first ||
            (candidate.first == current.first && candidate.second > current.second) ||
            (candidate.first == current.first && candidate.second == current.second && candidate.third > current.third)

    internal fun parseSha256(text: String, fileName: String): String? {
        for (raw in text.lines()) {
            val line = raw.trim()
            if (line.isEmpty()) continue
            val parts = line.split(Regex("[\\s*]+")).filter { it.isNotEmpty() }
            if (parts.size < 2) continue
            if (parts.last() != fileName) continue
            val hash = parts.first()
            if (hash.length == 64 && hash.all { it.isDigit() || it.lowercaseChar() in 'a'..'f' })
                return hash.lowercase()
        }
        return null
    }

    private fun fetchJson(url: String): JSONObject? {
        return try {
            val conn = open(url, "application/vnd.github+json") ?: return null
            val text = conn.inputStream.bufferedReader().use { it.readText() }
            JSONObject(text)
        } catch (e: Exception) {
            Log.w(TAG, "GET failed: $url", e)
            null
        }
    }

    private fun fetchText(url: String): String? {
        return try {
            val conn = open(url, "*/*") ?: return null
            conn.inputStream.bufferedReader().use { it.readText() }
        } catch (e: Exception) {
            Log.w(TAG, "GET failed: $url", e)
            null
        }
    }

    private fun open(url: String, accept: String): HttpURLConnection? {
        return try {
            val conn = (java.net.URL(url).openConnection() as HttpURLConnection).apply {
                requestMethod = "GET"
                connectTimeout = TIMEOUT_MS
                readTimeout = TIMEOUT_MS
                setRequestProperty("User-Agent", "PulseBridge-Android")
                setRequestProperty("Accept", accept)
            }
            if (conn.responseCode / 100 != 2) {
                conn.disconnect()
                null
            } else conn
        } catch (e: Exception) {
            null
        }
    }

    private suspend fun download(url: String, target: File) = withContext(Dispatchers.IO) {
        val conn = open(url, "*/*") ?: throw IllegalStateException("Download failed: $url")
        conn.inputStream.use { input ->
            target.outputStream().use { output -> input.copyTo(output) }
        }
    }

    private fun sha256(file: File): String {
        val digest = MessageDigest.getInstance("SHA-256")
        file.inputStream().use { input ->
            val buffer = ByteArray(8192)
            while (true) {
                val read = input.read(buffer)
                if (read == -1) break
                digest.update(buffer, 0, read)
            }
        }
        return digest.digest().joinToString("") { "%02x".format(it) }
    }
}