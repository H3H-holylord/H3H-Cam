package com.h3h.s8cam

import android.content.Context
import android.content.Intent
import androidx.core.content.FileProvider
import org.json.JSONObject
import java.io.File
import java.io.FileOutputStream
import java.net.HttpURLConnection
import java.net.URL
import java.security.MessageDigest

/**
 * OTA-обновления Android-приложения через GitHub Releases с обязательной проверкой SHA256.
 * Допускает загрузку артефактов только с официальных доменов GitHub этого репозитория.
 */
object OtaUpdater {
    const val RELEASES_LATEST_API = "https://api.github.com/repos/H3H-holylord/H3H-Cam/releases/latest"
    private const val TRUSTED_REPO_PREFIX = "https://github.com/H3H-holylord/H3H-Cam/"
    private const val TRUSTED_OBJECTS_PREFIX = "https://objects.githubusercontent.com/"
    private const val TRUSTED_RELEASE_ASSETS_PREFIX = "https://release-assets.githubusercontent.com/"

    data class ReleaseInfo(
        val tag: String,
        val version: String,
        val title: String,
        val notes: String,
        val htmlUrl: String,
        val apkName: String,
        val apkUrl: String,
        val apkSize: Long,
        val sha256SumsUrl: String?
    )

    internal fun parseVersion(raw: String): Triple<Int, Int, Int>? {
        val cleaned = raw.trim().removePrefix("v").removePrefix("V")
        val match = Regex("^(\\d+)\\.(\\d+)(?:\\.(\\d+))?").find(cleaned) ?: return null
        val major = match.groupValues[1].toIntOrNull() ?: return null
        val minor = match.groupValues[2].toIntOrNull() ?: return null
        val patch = match.groupValues[3].toIntOrNull() ?: 0
        return Triple(major, minor, patch)
    }

    fun isNewerVersion(current: String, candidate: String): Boolean {
        val cur = parseVersion(current) ?: return false
        val next = parseVersion(candidate) ?: return false
        if (next.first != cur.first) return next.first > cur.first
        if (next.second != cur.second) return next.second > cur.second
        return next.third > cur.third
    }

    internal fun parseSha256Sums(content: String, fileName: String): String? {
        val target = fileName.trim()
        for (line in content.lineSequence()) {
            val trimmed = line.trim()
            if (trimmed.isEmpty() || trimmed.startsWith("#")) continue
            val match = Regex("^([0-9a-fA-F]{64})\\s+\\*?(.+)$").find(trimmed) ?: continue
            val hash = match.groupValues[1].lowercase()
            val name = match.groupValues[2].trim().substringAfterLast('/').substringAfterLast('\\')
            if (name.equals(target, ignoreCase = true)) return hash
        }
        return null
    }

    internal fun isTrustedDownloadUrl(url: String): Boolean =
        url.startsWith(TRUSTED_REPO_PREFIX, ignoreCase = false) ||
            url.startsWith(TRUSTED_OBJECTS_PREFIX, ignoreCase = false) ||
            url.startsWith(TRUSTED_RELEASE_ASSETS_PREFIX, ignoreCase = false)

    internal fun parseReleaseJson(rawJson: String): ReleaseInfo? {
        val obj = JSONObject(rawJson)
        if (obj.optBoolean("draft", false)) return null
        val tag = obj.optString("tag_name", "").trim()
        if (tag.isEmpty()) return null
        val version = tag.removePrefix("v").removePrefix("V")
        val title = obj.optString("name", tag).ifBlank { tag }
        val notes = obj.optString("body", "")
        val htmlUrl = obj.optString("html_url", "https://github.com/H3H-holylord/H3H-Cam/releases")
        val assets = obj.optJSONArray("assets") ?: return null

        var apkName = ""
        var apkUrl = ""
        var apkSize = 0L
        var sumsUrl: String? = null
        for (i in 0 until assets.length()) {
            val a = assets.optJSONObject(i) ?: continue
            val name = a.optString("name", "")
            val url = a.optString("browser_download_url", "")
            if (name.endsWith(".apk", ignoreCase = true) && isTrustedDownloadUrl(url)) {
                apkName = name
                apkUrl = url
                apkSize = a.optLong("size", 0L)
            } else if (name.equals("SHA256SUMS.txt", ignoreCase = true) && isTrustedDownloadUrl(url)) {
                sumsUrl = url
            }
        }
        if (apkUrl.isEmpty()) return null
        return ReleaseInfo(tag, version, title, notes, htmlUrl, apkName, apkUrl, apkSize, sumsUrl)
    }

    fun currentAppVersion(context: Context): String = try {
        @Suppress("DEPRECATION")
        context.packageManager.getPackageInfo(context.packageName, 0).versionName ?: "5.0.5"
    } catch (_: Exception) {
        "5.0.5"
    }

    fun checkLatest(): ReleaseInfo? {
        val json = fetchText(RELEASES_LATEST_API, accept = "application/vnd.github+json")
        return parseReleaseJson(json)
    }

    fun downloadAndVerifyApk(
        context: Context,
        release: ReleaseInfo,
        onProgress: (Int) -> Unit = {}
    ): File {
        require(isTrustedDownloadUrl(release.apkUrl)) { "Недоверенный URL загрузки APK" }
        val sumsUrl = release.sha256SumsUrl
            ?: error("В релизе ${release.tag} отсутствует SHA256SUMS.txt — установка отменена ради безопасности.")
        val sumsText = fetchText(sumsUrl)
        val expectedSha = parseSha256Sums(sumsText, release.apkName)
            ?: error("В SHA256SUMS.txt не найдена контрольная сумма для ${release.apkName}.")

        val otaDir = File(context.cacheDir, "ota").apply { mkdirs() }
        // Удаляем старые кэшированные APK перед загрузкой нового
        otaDir.listFiles()?.forEach { if (it.name.endsWith(".apk")) it.delete() }

        val target = File(otaDir, release.apkName)
        val digest = MessageDigest.getInstance("SHA-256")
        val conn = openFollowedConnection(release.apkUrl)
        try {
            val total = conn.contentLengthLong.takeIf { it > 0 } ?: release.apkSize
            var downloaded = 0L
            var lastPct = -1
            conn.inputStream.use { input ->
                FileOutputStream(target).use { output ->
                    val buf = ByteArray(32 * 1024)
                    while (true) {
                        val n = input.read(buf)
                        if (n <= 0) break
                        output.write(buf, 0, n)
                        digest.update(buf, 0, n)
                        downloaded += n
                        if (total > 0) {
                            val pct = ((downloaded * 100L) / total).toInt().coerceIn(0, 100)
                            if (pct != lastPct) {
                                lastPct = pct
                                onProgress(pct)
                            }
                        }
                    }
                }
            }
        } catch (ex: Exception) {
            target.delete()
            throw ex
        } finally {
            conn.disconnect()
        }

        val actualSha = digest.digest().joinToString("") { "%02x".format(it) }
        if (!actualSha.equals(expectedSha, ignoreCase = true)) {
            target.delete()
            throw SecurityException("Ошибка проверки SHA256: файл повреждён или подменён.")
        }
        onProgress(100)
        return target
    }

    fun buildInstallIntent(context: Context, apkFile: File): Intent {
        val uri = FileProvider.getUriForFile(context, "${context.packageName}.ota.provider", apkFile)
        return Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, "application/vnd.android.package-archive")
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
        }
    }

    private fun fetchText(url: String, accept: String? = null): String {
        val conn = openFollowedConnection(url, accept)
        try {
            return conn.inputStream.bufferedReader(Charsets.UTF_8).use { it.readText() }
        } finally {
            conn.disconnect()
        }
    }

    private fun openFollowedConnection(initialUrl: String, accept: String? = null): HttpURLConnection {
        var current = initialUrl
        for (hop in 0 until 5) {
            val conn = (URL(current).openConnection() as HttpURLConnection).apply {
                connectTimeout = 10_000
                readTimeout = 20_000
                instanceFollowRedirects = false
                setRequestProperty("User-Agent", "H3HCam-Android-OTA")
                if (accept != null) setRequestProperty("Accept", accept)
            }
            val code = conn.responseCode
            if (code in 301..303 || code == 307 || code == 308) {
                val next = conn.getHeaderField("Location")
                conn.disconnect()
                if (next.isNullOrBlank()) error("Пустой redirect Location (HTTP $code)")
                if (!isTrustedDownloadUrl(next) && !next.startsWith("https://api.github.com/")) {
                    throw SecurityException("Заблокирован переход на недоверенный URL: $next")
                }
                current = next
                continue
            }
            if (code !in 200..299) {
                conn.disconnect()
                error("HTTP $code при обращении к GitHub Releases")
            }
            return conn
        }
        error("Слишком много перенаправлений при загрузке обновления")
    }
}
