package com.h3h.s8cam

import android.content.Context
import android.os.Build
import org.json.JSONObject
import java.io.File
import java.net.HttpURLConnection
import java.net.URL

/**
 * Отправка обезличенного Camera2/CamX/CHI-профиля разработчику на Google Drive
 * (через публичный вебхук Google Apps Script, без хранения секретов в APK).
 */
object DiagnosticUploader {
    // Публичный URL веб-приложения Google Apps Script (сохраняет обезличенные дампы в Google Drive H3H-Cam-Diagnostics)
    const val DEFAULT_WEBHOOK_URL = "https://script.google.com/macros/s/AKfycbyiXWDK6HZVrEtmeGojtgNwIOOHB5bXMjyrwe-WVYxitiXx2zp14KlLx_aUKpFZFwKh5g/exec"

    data class UploadResult(
        val ok: Boolean,
        val uploadedToCloud: Boolean,
        val localFile: File,
        val sizeBytes: Int,
        val message: String
    )

    fun isCloudConfigured(endpointUrl: String = DEFAULT_WEBHOOK_URL): Boolean =
        endpointUrl.trim().startsWith("https://")

    fun buildAndSaveLocal(context: Context): Pair<File, String> {
        val rawDump = CameraDiagnosticsDump.buildJson(context)
        val envelope = JSONObject()
            .put("source", "android-app")
            .put("appVersion", OtaUpdater.currentAppVersion(context))
            .put("androidDump", JSONObject(rawDump))
            .toString()

        val safeModel = (Build.MODEL ?: "android").replace(Regex("[^A-Za-z0-9._-]"), "_").trim('_').ifEmpty { "android" }
        val dir = File(context.cacheDir, "diagnostics").apply { mkdirs() }
        val file = File(dir, "camera-dump-$safeModel.json")
        file.writeText(envelope, Charsets.UTF_8)
        return file to envelope
    }

    fun upload(context: Context, endpointUrl: String = DEFAULT_WEBHOOK_URL): UploadResult {
        val (file, payload) = buildAndSaveLocal(context)
        val bytes = payload.toByteArray(Charsets.UTF_8)
        val url = endpointUrl.trim()
        if (!isCloudConfigured(url)) {
            return UploadResult(
                ok = true,
                uploadedToCloud = false,
                localFile = file,
                sizeBytes = bytes.size,
                message = "Локальный дамп сохранён (${bytes.size / 1024} КБ)."
            )
        }

        // Google Apps Script возвращает HTTP 302 на script.googleusercontent.com/macros/echo?...
        // Обрабатываем редирект POST -> GET явно, т.к. HttpURLConnection на Android не всегда
        // переключает метод при междоменном 302.
        val conn = (URL(url).openConnection() as HttpURLConnection).apply {
            requestMethod = "POST"
            doOutput = true
            connectTimeout = 12_000
            readTimeout = 20_000
            instanceFollowRedirects = false
            setRequestProperty("Content-Type", "text/plain; charset=utf-8")
            setRequestProperty("User-Agent", "H3HCam-Android-Diagnostics")
        }
        try {
            conn.outputStream.use { it.write(bytes) }
            var code = conn.responseCode
            var responseText: String
            if (code in 301..303) {
                val location = conn.getHeaderField("Location")
                conn.disconnect()
                if (location.isNullOrBlank()) error("Пустой ответ сервера (HTTP $code)")
                val getConn = (URL(location).openConnection() as HttpURLConnection).apply {
                    requestMethod = "GET"
                    connectTimeout = 12_000
                    readTimeout = 20_000
                    setRequestProperty("User-Agent", "H3HCam-Android-Diagnostics")
                }
                try {
                    code = getConn.responseCode
                    val stream = if (code in 200..299) getConn.inputStream else getConn.errorStream
                    responseText = stream?.bufferedReader(Charsets.UTF_8)?.use { it.readText() }.orEmpty()
                } finally {
                    getConn.disconnect()
                }
            } else {
                val stream = if (code in 200..299) conn.inputStream else conn.errorStream
                responseText = stream?.bufferedReader(Charsets.UTF_8)?.use { it.readText() }.orEmpty()
            }

            if (code !in 200..299) error("Сервер вернул HTTP $code")
            val ok = responseText.isBlank() || try {
                JSONObject(responseText).optBoolean("ok", true)
            } catch (_: Exception) {
                true
            }
            if (!ok) error("Сервер отклонил дамп: ${responseText.take(160)}")

            return UploadResult(
                ok = true,
                uploadedToCloud = true,
                localFile = file,
                sizeBytes = bytes.size,
                message = "Профиль камеры отправлен разработчику (${bytes.size / 1024} КБ)."
            )
        } finally {
            conn.disconnect()
        }
    }
}
