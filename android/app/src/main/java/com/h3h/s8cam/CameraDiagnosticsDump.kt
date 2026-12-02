package com.h3h.s8cam

import android.content.Context
import android.hardware.Camera
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CameraMetadata
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaCodecList
import android.media.MediaFormat
import android.os.Build
import org.json.JSONArray
import org.json.JSONObject
import kotlin.math.roundToInt

/**
 * Формирует обезличенный диагностический дамп Camera2 / CamX / CHI / Camera1 / MediaCodec.
 * Не включает серийные номера, IP-адреса, MAC и любые пользовательские данные — только
 * аппаратные профили камер и вендорные ключи для анализа поддержки 60 FPS / 4K60 на разных SoC.
 */
object CameraDiagnosticsDump {

    fun buildJson(context: Context): String {
        val root = JSONObject()
        root.put("schemaVersion", 1)
        root.put("device", buildDeviceInfo())
        root.put("camera2", buildCamera2Dump(context))
        root.put("camera1", buildCamera1Dump())
        root.put("encoders", buildEncodersDump())
        return root.toString()
    }

    private fun buildDeviceInfo(): JSONObject = JSONObject().apply {
        put("manufacturer", Build.MANUFACTURER ?: "")
        put("brand", Build.BRAND ?: "")
        put("model", Build.MODEL ?: "")
        put("device", Build.DEVICE ?: "")
        put("hardware", Build.HARDWARE ?: "")
        put("board", Build.BOARD ?: "")
        put("sdk", Build.VERSION.SDK_INT)
        put("release", Build.VERSION.RELEASE ?: "")
        if (Build.VERSION.SDK_INT >= 31) {
            put("socManufacturer", Build.SOC_MANUFACTURER ?: "")
            put("socModel", Build.SOC_MODEL ?: "")
        }
    }

    private fun buildCamera2Dump(context: Context): JSONArray {
        val array = JSONArray()
        val manager = context.getSystemService(CameraManager::class.java) ?: return array
        val publicIds = try { manager.cameraIdList.toList() } catch (_: Exception) { emptyList() }
        val publicSet = publicIds.toSet()

        for (id in publicIds) {
            try {
                val c = manager.getCameraCharacteristics(id)
                val physicalIds = if (Build.VERSION.SDK_INT >= 28) c.physicalCameraIds.sorted() else emptyList()
                array.put(describeCamera2(id, isPublic = true, parentLogicalId = null, physicalIds = physicalIds, c = c))
                for (physId in physicalIds) {
                    if (physId in publicSet) continue
                    try {
                        val pc = manager.getCameraCharacteristics(physId)
                        array.put(describeCamera2(physId, isPublic = false, parentLogicalId = id, physicalIds = emptyList(), c = pc))
                    } catch (ex: Exception) {
                        array.put(JSONObject().put("id", physId).put("isPublic", false).put("parentLogicalId", id).put("error", ex.message ?: "unavailable"))
                    }
                }
            } catch (ex: Exception) {
                array.put(JSONObject().put("id", id).put("isPublic", true).put("error", ex.message ?: "unavailable"))
            }
        }
        return array
    }

    private fun describeCamera2(
        id: String,
        isPublic: Boolean,
        parentLogicalId: String?,
        physicalIds: List<String>,
        c: CameraCharacteristics
    ): JSONObject = JSONObject().apply {
        put("id", id)
        put("isPublic", isPublic)
        if (parentLogicalId != null) put("parentLogicalId", parentLogicalId)
        if (physicalIds.isNotEmpty()) put("physicalIds", JSONArray(physicalIds))
        put("facing", facingName(c.get(CameraCharacteristics.LENS_FACING)))
        put("hardwareLevel", hardwareLevelName(c.get(CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL)))

        val caps = c.get(CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES)?.map(::capabilityName).orEmpty()
        put("capabilities", JSONArray(caps))

        val focals = c.get(CameraCharacteristics.LENS_INFO_AVAILABLE_FOCAL_LENGTHS)?.map { it.toDouble() }.orEmpty()
        put("focalLengths", JSONArray(focals))
        put("minFocusDistance", (c.get(CameraCharacteristics.LENS_INFO_MINIMUM_FOCUS_DISTANCE) ?: 0f).toDouble())
        put("flash", c.get(CameraCharacteristics.FLASH_INFO_AVAILABLE) == true)
        put("maxFaceCount", c.get(CameraCharacteristics.STATISTICS_INFO_MAX_FACE_COUNT) ?: 0)

        val aeRanges = c.get(CameraCharacteristics.CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES).orEmpty()
        put("aeFpsRanges", JSONArray().apply {
            aeRanges.forEach { put(JSONArray().put(it.lower).put(it.upper)) }
        })
        put("afModes", JSONArray(c.get(CameraCharacteristics.CONTROL_AF_AVAILABLE_MODES)?.toList().orEmpty()))
        put("videoStabModes", JSONArray(c.get(CameraCharacteristics.CONTROL_AVAILABLE_VIDEO_STABILIZATION_MODES)?.toList().orEmpty()))
        put("oisModes", JSONArray(c.get(CameraCharacteristics.LENS_INFO_AVAILABLE_OPTICAL_STABILIZATION)?.toList().orEmpty()))
        put("faceDetectModes", JSONArray(c.get(CameraCharacteristics.STATISTICS_INFO_AVAILABLE_FACE_DETECT_MODES)?.toList().orEmpty()))

        val map = c.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP)
        if (map != null) {
            val codecSizes = try { map.getOutputSizes(MediaCodec::class.java)?.toList().orEmpty() } catch (_: Exception) { emptyList() }
            put("codecVideoSizes", JSONArray().apply {
                codecSizes
                    .filter { it.width >= 640 && it.height >= 360 }
                    .sortedByDescending { it.width.toLong() * it.height }
                    .forEach { size ->
                        val minDur = try { map.getOutputMinFrameDuration(MediaCodec::class.java, size) } catch (_: Exception) { 0L }
                        put(JSONObject().apply {
                            put("size", "${size.width}x${size.height}")
                            put("minDurationNs", minDur)
                            fpsFromMinDurationNs(minDur)?.let { put("maxFps", it) }
                        })
                    }
            })

            if (Build.VERSION.SDK_INT >= 23) {
                val hsSizes = try { map.highSpeedVideoSizes?.toList().orEmpty() } catch (_: Exception) { emptyList() }
                put("highSpeedModes", JSONArray().apply {
                    hsSizes
                        .sortedByDescending { it.width.toLong() * it.height }
                        .forEach { size ->
                            val hsRanges = try { map.getHighSpeedVideoFpsRangesFor(size)?.toList().orEmpty() } catch (_: Exception) { emptyList() }
                            put(JSONObject().apply {
                                put("size", "${size.width}x${size.height}")
                                put("ranges", JSONArray().apply {
                                    hsRanges.forEach { put(JSONArray().put(it.lower).put(it.upper)) }
                                })
                            })
                        }
                })
            }
        }

        if (Build.VERSION.SDK_INT >= 28) {
            val sessionKeyNames = try { c.availableSessionKeys?.map { it.name }.orEmpty() } catch (_: Exception) { emptyList() }
            put("availableSessionKeys", JSONArray(filterSessionKeyNames(sessionKeyNames)))
        }
        val requestKeyNames = try { c.availableCaptureRequestKeys?.map { it.name }.orEmpty() } catch (_: Exception) { emptyList() }
        put("availableVendorRequestKeys", JSONArray(filterVendorKeyNames(requestKeyNames)))

        val charKeyNames = try { c.keys?.map { it.name }.orEmpty() } catch (_: Exception) { emptyList() }
        put("availableVendorCharacteristicsKeys", JSONArray(filterVendorKeyNames(charKeyNames)))
    }

    @Suppress("DEPRECATION")
    private fun buildCamera1Dump(): JSONArray {
        val array = JSONArray()
        val count = try { Camera.getNumberOfCameras() } catch (_: Exception) { 0 }
        for (i in 0 until count) {
            var cam: Camera? = null
            try {
                val info = Camera.CameraInfo()
                Camera.getCameraInfo(i, info)
                cam = Camera.open(i)
                val p = cam.parameters
                val ranges = p.supportedPreviewFpsRange.orEmpty().filter { it != null && it.size >= 2 }
                val sizes = p.supportedPreviewSizes.orEmpty()
                    .filter { it.width >= 1280 && it.height >= 720 }
                    .sortedByDescending { it.width.toLong() * it.height }
                    .take(12)
                    .map { "${it.width}x${it.height}" }
                array.put(JSONObject().apply {
                    put("index", i)
                    put("facing", if (info.facing == Camera.CameraInfo.CAMERA_FACING_FRONT) "front" else "back")
                    put("videoHsrValues", p.get("video-hsr-values") ?: "")
                    put("videoHfrValues", p.get("video-hfr-values") ?: "")
                    put("previewFpsRanges", JSONArray().apply {
                        ranges.forEach { put(JSONArray().put(it[0]).put(it[1])) }
                    })
                    put("topPreviewSizes", JSONArray(sizes))
                })
            } catch (ex: Exception) {
                array.put(JSONObject().put("index", i).put("error", ex.message ?: "unavailable"))
            } finally {
                try { cam?.release() } catch (_: Exception) {}
            }
        }
        return array
    }

    private fun buildEncodersDump(): JSONArray {
        val array = JSONArray()
        val mimes = setOf(MediaFormat.MIMETYPE_VIDEO_AVC, MediaFormat.MIMETYPE_VIDEO_HEVC)
        val infos = try { MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos.toList() } catch (_: Exception) { emptyList() }
        for (info in infos) {
            if (!info.isEncoder) continue
            for (type in info.supportedTypes) {
                if (type.lowercase() !in mimes) continue
                try {
                    val caps = info.getCapabilitiesForType(type)
                    if (!caps.colorFormats.contains(MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)) continue
                    val video = caps.videoCapabilities
                    val enc = caps.encoderCapabilities
                    val bitrateModes = mutableListOf<String>()
                    if (enc?.isBitrateModeSupported(MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_VBR) == true) bitrateModes += "VBR"
                    if (enc?.isBitrateModeSupported(MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR) == true) bitrateModes += "CBR"
                    if (enc?.isBitrateModeSupported(MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CQ) == true) bitrateModes += "CQ"

                    array.put(JSONObject().apply {
                        put("name", info.name)
                        put("mime", type)
                        put("hardware", if (Build.VERSION.SDK_INT >= 29) info.isHardwareAccelerated else !info.name.lowercase().startsWith("omx.google."))
                        if (Build.VERSION.SDK_INT >= 29) put("alias", info.isAlias)
                        put("bitrateModes", JSONArray(bitrateModes))
                        if (Build.VERSION.SDK_INT >= 30) {
                            put("lowLatencyFeature", caps.isFeatureSupported(MediaCodecInfo.CodecCapabilities.FEATURE_LowLatency))
                        }
                        if (video != null) {
                            put("maxWidth", video.supportedWidths.upper)
                            put("maxHeight", video.supportedHeights.upper)
                            put("maxFrameRate", video.supportedFrameRates.upper)
                            put("bitrateRange", "${video.bitrateRange.lower}..${video.bitrateRange.upper}")
                            put("supports1080p60", try { video.areSizeAndRateSupported(1920, 1080, 60.0) } catch (_: Exception) { false })
                            put("supports4k60", try { video.areSizeAndRateSupported(3840, 2160, 60.0) } catch (_: Exception) { false })
                        }
                    })
                } catch (_: Exception) {}
            }
        }
        return array
    }

    internal fun filterVendorKeyNames(keys: Collection<String>): List<String> =
        keys.asSequence()
            .map { it.trim() }
            .filter { it.isNotEmpty() && !it.startsWith("android.") }
            .distinct()
            .sorted()
            .toList()

    internal fun filterSessionKeyNames(keys: Collection<String>): List<String> =
        keys.asSequence()
            .map { it.trim() }
            .filter { it.isNotEmpty() }
            .distinct()
            .sorted()
            .toList()

    internal fun fpsFromMinDurationNs(durationNs: Long): Double? {
        if (durationNs <= 0L) return null
        val fps = 1_000_000_000.0 / durationNs.toDouble()
        return (fps * 10.0).roundToInt() / 10.0
    }

    internal fun hardwareLevelName(level: Int?): String = when (level) {
        CameraMetadata.INFO_SUPPORTED_HARDWARE_LEVEL_LEGACY -> "LEGACY"
        CameraMetadata.INFO_SUPPORTED_HARDWARE_LEVEL_LIMITED -> "LIMITED"
        CameraMetadata.INFO_SUPPORTED_HARDWARE_LEVEL_FULL -> "FULL"
        CameraMetadata.INFO_SUPPORTED_HARDWARE_LEVEL_3 -> "LEVEL_3"
        CameraMetadata.INFO_SUPPORTED_HARDWARE_LEVEL_EXTERNAL -> "EXTERNAL"
        null -> "UNKNOWN"
        else -> "LEVEL_$level"
    }

    internal fun capabilityName(cap: Int): String = when (cap) {
        0 -> "BACKWARD_COMPATIBLE"
        1 -> "MANUAL_SENSOR"
        2 -> "MANUAL_POST_PROCESSING"
        3 -> "RAW"
        4 -> "PRIVATE_REPROCESSING"
        5 -> "READ_SENSOR_SETTINGS"
        6 -> "BURST_CAPTURE"
        7 -> "YUV_REPROCESSING"
        8 -> "DEPTH_OUTPUT"
        9 -> "CONSTRAINED_HIGH_SPEED_VIDEO"
        10 -> "MOTION_TRACKING"
        11 -> "LOGICAL_MULTI_CAMERA"
        12 -> "MONOCHROME"
        13 -> "SECURE_IMAGE_DATA"
        14 -> "SYSTEM_CAMERA"
        15 -> "OFFLINE_PROCESSING"
        16 -> "ULTRA_HIGH_RESOLUTION_SENSOR"
        17 -> "REMOSAIC_REPROCESSING"
        18 -> "DYNAMIC_RANGE_TEN_BIT"
        19 -> "STREAM_USE_CASE"
        20 -> "COLOR_SPACE_PROFILES"
        else -> "CAP_$cap"
    }

    private fun facingName(value: Int?): String = when (value) {
        CameraCharacteristics.LENS_FACING_BACK -> "back"
        CameraCharacteristics.LENS_FACING_FRONT -> "front"
        CameraCharacteristics.LENS_FACING_EXTERNAL -> "external"
        else -> "unknown"
    }
}
