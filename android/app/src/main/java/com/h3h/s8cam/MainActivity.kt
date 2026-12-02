package com.h3h.s8cam

import android.Manifest
import android.app.Activity
import android.content.Intent
import android.content.Context
import android.content.pm.PackageManager
import android.graphics.Color
import android.graphics.Typeface
import android.hardware.usb.UsbAccessory
import android.hardware.usb.UsbManager
import android.os.*
import android.view.Gravity
import android.view.WindowManager
import android.view.View
import android.widget.*
import org.json.JSONObject
import java.util.Locale

/** The phone is controlled by Windows so two setting screens cannot conflict. */
open class MainActivity : androidx.activity.ComponentActivity() {
    private var pairing = false
    private var pairingTarget: WifiPairTarget? = null
    private var remoteStartSettings: StreamSettings? = null
    private var phoneBeacon: WifiPhoneBeacon? = null
    private val scanner = registerForActivityResult(com.journeyapps.barcodescanner.ScanContract()) { result ->
        result.contents?.let { openPairing(it) }
    }
    override fun attachBaseContext(base: Context) = super.attachBaseContext(UiLanguage.context(base))
    private val ui = Handler(Looper.getMainLooper())
    private lateinit var root: LinearLayout
    private lateinit var status: TextView
    private lateinit var permission: TextView
    private lateinit var micPermission: TextView
    private var otaButton: Button? = null
    private var pendingInstallApk: java.io.File? = null
    private var otaBusy = false
    private var launchPending = false
    private var commandPending = false
    private var accessoryPending = false
    private var black = false
    private var wasStreaming = false
    private val muted = Color.rgb(147, 163, 186)

    override fun onCreate(saved: Bundle?) {
        super.onCreate(saved)
        if (this is ControlActivity) {
            @Suppress("DEPRECATION")
            window.addFlags(WindowManager.LayoutParams.FLAG_SHOW_WHEN_LOCKED or WindowManager.LayoutParams.FLAG_TURN_SCREEN_ON)
        }
        @Suppress("DEPRECATION")
        window.statusBarColor = Color.rgb(12, 18, 29)
        @Suppress("DEPRECATION")
        window.navigationBarColor = Color.rgb(12, 18, 29)
        buildUi()
        launchPending = saved?.getBoolean("launchPending") ?: (this is ControlActivity && intent.action == "com.h3h.s8cam.START")
        commandPending = saved?.getBoolean("commandPending") ?: launchPending
        accessoryPending = saved?.getBoolean("accessoryPending") ?: false
        if (saved == null && intent.action == UsbManager.ACTION_USB_ACCESSORY_ATTACHED) {
            accessoryPending = true
            launchPending = true
            status.text = getString(R.string.usb_attached)
        }
        if (saved == null && intent.action == Intent.ACTION_VIEW) intent.dataString?.let { openPairing(it) }
        intent.data = null
    }

    private fun dp(n: Int) = (resources.displayMetrics.density * n).toInt()

    private fun addText(text: String, size: Float = 14f, color: Int = muted): TextView =
        TextView(this).apply {
            this.text = text
            textSize = size
            setTextColor(color)
            setPadding(0, dp(9), 0, dp(7))
            root.addView(this)
        }

    private fun addButton(text: String, action: () -> Unit): Button =
        Button(this).apply {
            this.text = text
            setOnClickListener { action() }
            root.addView(this, LinearLayout.LayoutParams(-1, dp(54)).apply { topMargin = dp(8) })
        }

    private fun buildUi() {
        root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(24), dp(20), dp(24), dp(30))
            setBackgroundColor(Color.rgb(12, 18, 29))
        }
        setContentView(ScrollView(this).apply { addView(root); isFillViewport = true })
        addText("H3H CAM", 34f, Color.WHITE).setTypeface(null, Typeface.BOLD)
        addText(getString(R.string.language_label), 12f)
        val languageValues = listOf("auto", "ru", "en")
        val languagePicker = Spinner(this).apply {
            id = R.id.language_picker
            setPopupBackgroundDrawable(android.graphics.drawable.ColorDrawable(Color.rgb(28, 40, 57)))
            adapter = object : ArrayAdapter<String>(this@MainActivity, android.R.layout.simple_spinner_dropdown_item,
                listOf(getString(R.string.language_auto), "Русский", "English")) {
                override fun getView(position: Int, convertView: View?, parent: android.view.ViewGroup): View =
                    super.getView(position, convertView, parent).apply { (this as TextView).setTextColor(Color.WHITE) }
                override fun getDropDownView(position: Int, convertView: View?, parent: android.view.ViewGroup): View =
                    super.getDropDownView(position, convertView, parent).apply { (this as TextView).setTextColor(Color.WHITE) }
            }
            setSelection(languageValues.indexOf(UiLanguage.selection(this@MainActivity)))
            onItemSelectedListener = object : AdapterView.OnItemSelectedListener {
                override fun onNothingSelected(parent: AdapterView<*>?) {}
                override fun onItemSelected(parent: AdapterView<*>?, view: View?, position: Int, id: Long) {
                    val value = languageValues[position]
                    if (value == UiLanguage.selection(this@MainActivity)) return
                    UiLanguage.save(this@MainActivity, value)
                    if (StreamStats.running) startService(Intent(this@MainActivity, StreamService::class.java).setAction("UI_LANGUAGE_CHANGED"))
                    recreate()
                }
            }
        }
        root.addView(languagePicker, LinearLayout.LayoutParams(-1, dp(48)))
        addText(getString(R.string.camera_api_label), 12f)
        val cameraApiValues = listOf("auto", "camera2", "camera1")
        val currentApi = StreamSettings.load(this).effectiveCameraApi
        val cameraApiPicker = Spinner(this).apply {
            setPopupBackgroundDrawable(android.graphics.drawable.ColorDrawable(Color.rgb(28, 40, 57)))
            adapter = object : ArrayAdapter<String>(this@MainActivity, android.R.layout.simple_spinner_dropdown_item,
                listOf(
                    getString(R.string.camera_api_auto),
                    getString(R.string.camera_api_camera2),
                    getString(R.string.camera_api_camera1)
                )) {
                override fun getView(position: Int, convertView: View?, parent: android.view.ViewGroup): View =
                    super.getView(position, convertView, parent).apply { (this as TextView).setTextColor(Color.WHITE) }
                override fun getDropDownView(position: Int, convertView: View?, parent: android.view.ViewGroup): View =
                    super.getDropDownView(position, convertView, parent).apply { (this as TextView).setTextColor(Color.WHITE) }
            }
            setSelection(cameraApiValues.indexOf(currentApi).coerceAtLeast(0))
            onItemSelectedListener = object : AdapterView.OnItemSelectedListener {
                override fun onNothingSelected(parent: AdapterView<*>?) {}
                override fun onItemSelected(parent: AdapterView<*>?, view: View?, position: Int, id: Long) {
                    val value = cameraApiValues[position]
                    val loaded = StreamSettings.load(this@MainActivity)
                    if (value == loaded.effectiveCameraApi) return
                    loaded.copy(cameraApi = value, forceSamsungLegacy = (value == "camera1")).save(this@MainActivity)
                    recreate()
                }
            }
        }
        root.addView(cameraApiPicker, LinearLayout.LayoutParams(-1, dp(48)))
        addText(getString(R.string.controlled_by_windows), 12f, Color.rgb(54, 215, 180))
        addText(getString(R.string.camera_settings_hint), 16f, Color.WHITE)

        permission = addText(permissionText(), 14f,
            if (hasCameraPermission()) Color.rgb(112, 229, 195) else Color.rgb(245, 184, 92))
        if (!hasCameraPermission()) addButton(getString(R.string.camera_allow)) {
            requestPermissions(arrayOf(Manifest.permission.CAMERA, Manifest.permission.RECORD_AUDIO), 10)
        }
        micPermission = addText(micPermissionText(), 13f,
            if (hasMicPermission()) Color.rgb(112, 229, 195) else muted)
        if (!hasMicPermission()) addButton(getString(R.string.mic_allow)) {
            requestPermissions(arrayOf(Manifest.permission.RECORD_AUDIO), 11)
        }

        val routes = try { CameraCatalog.list(this, currentApi) } catch (_: Exception) { emptyList() }
        val modeCount = routes.sumOf { it.modes.size }
        val sixtyCount = routes.sumOf { camera -> camera.modes.count { 60 in it.fps } }
        val wifiIp = WifiNetBinder.localWifiIpv4(this)
        val ipLine = if (wifiIp != null) " · Wi-Fi IP: $wifiIp" else ""
        addText(getString(R.string.camera_catalog_summary, routes.size, modeCount, sixtyCount) + ipLine)

        status = addText(if (StreamStats.running) UiLanguage.state(this@MainActivity, StreamStats.state) else
            getString(R.string.ready_hint), 16f, Color.WHITE)
        addButton(getString(R.string.scan_qr)) {
            if (StreamStats.running || pairing) Toast.makeText(this, getString(R.string.pair_stop_first), Toast.LENGTH_LONG).show()
            else scanner.launch(com.journeyapps.barcodescanner.ScanOptions()
                .setDesiredBarcodeFormats(com.journeyapps.barcodescanner.ScanOptions.QR_CODE)
                .setPrompt(getString(R.string.scan_prompt)).setBeepEnabled(false).setOrientationLocked(false))
        }
        addButton(getString(R.string.connection_help)) {
            android.app.AlertDialog.Builder(this).setTitle(R.string.connection_help)
                .setMessage(R.string.connection_steps).setPositiveButton(android.R.string.ok, null).show()
        }
        addButton(getString(R.string.stop)) {
            launchPending = false
            stopService(Intent(this, StreamService::class.java))
            status.text = getString(R.string.state_stopped)
        }
        addButton(getString(R.string.find_computer)) { discoverWifiPc() }
        addButton(getString(R.string.black_screen)) { showBlackScreen() }
        otaButton = addButton(getString(R.string.ota_check)) { checkForUpdates(silent = false) }
        addButton(getString(R.string.diag_send_btn)) { confirmAndSendDiagnostics() }
        addText(getString(R.string.transport_hint))
        if (this !is ControlActivity) {
            ui.postDelayed({ checkForUpdates(silent = true) }, 2000)
        }
    }

    private fun openPairing(value: String) {
        if (pairing || StreamStats.running) { Toast.makeText(this, getString(R.string.pair_stop_first), Toast.LENGTH_LONG).show(); return }
        val target = try { WifiPairTarget.parse(value) } catch (_: Exception) {
            Toast.makeText(this, getString(R.string.qr_invalid), Toast.LENGTH_LONG).show(); return
        }
        android.app.AlertDialog.Builder(this).setTitle(R.string.wifi_found_title)
            .setMessage(getString(R.string.qr_confirm, target.ip))
            .setPositiveButton(R.string.start) { _, _ ->
                pairingTarget = target
                if (!hasCameraPermission()) requestPermissions(arrayOf(Manifest.permission.CAMERA), 10)
                else connectPairedWifi()
            }.setNegativeButton(R.string.cancel, null).show()
    }

    private fun showWifiError(e: Throwable) {
        val msg = WifiNetBinder.formatError(this, e)
        status.text = getString(R.string.wifi_search_failed, msg)
        if (WifiNetBinder.isEperm(e) && !isFinishing && !isDestroyed) {
            android.app.AlertDialog.Builder(this)
                .setTitle("Wi-Fi заблокирован системой (EPERM)")
                .setMessage(msg)
                .setPositiveButton(android.R.string.ok, null)
                .show()
        }
    }

    private fun connectPairedWifi() {
        val target = pairingTarget ?: return
        pairingTarget = null
        pairing = true
        status.text = getString(R.string.wifi_searching)
        Thread {
            try {
                val settings = WifiPairClient.connect(applicationContext, target)
                ui.post {
                    pairing = false
                    if (isFinishing || isDestroyed || !lifecycle.currentState.isAtLeast(androidx.lifecycle.Lifecycle.State.RESUMED)) return@post
                    try {
                        settings.save(this)
                        startForegroundService(settings.applyTo(Intent(this, StreamService::class.java)))
                        status.text = getString(R.string.wifi_started, settings.ip, settings.wifiPort)
                    } catch (e: Exception) { showWifiError(e) }
                }
            } catch (e: Exception) {
                ui.post { pairing = false; if (!isFinishing && !isDestroyed) showWifiError(e) }
            }
        }.start()
    }

    private fun discoverWifiPc() {
        status.text = getString(R.string.wifi_searching)
        Thread {
            try {
                java.net.DatagramSocket().apply {
                    broadcast = true
                    soTimeout = 2500
                    WifiNetBinder.bind(applicationContext, this)
                }.use { socket ->
                val pingObj = JSONObject()
                    .put("model", Build.MODEL ?: "Android")
                    .put("manufacturer", Build.MANUFACTURER ?: "Android")
                    .put("phone_port", WifiPhoneBeacon.PHONE_PORT)
                WifiNetBinder.localWifiIpv4(applicationContext)?.let { pingObj.put("phone_ip", it) }
                val pingBytes = ("H3HCAM_DISCOVERY_PING " + pingObj.toString()).toByteArray(Charsets.UTF_8)

                var sentOk = false
                var sendErr: Exception? = null
                for (bcast in WifiNetBinder.wifiBroadcastAddresses(applicationContext)) {
                    for (pcPort in intArrayOf(5005, 5015, 5025)) {
                        try {
                            socket.send(java.net.DatagramPacket(pingBytes, pingBytes.size, bcast, pcPort))
                            sentOk = true
                        } catch (ex: Exception) {
                            sendErr = ex
                        }
                    }
                }
                if (!sentOk && sendErr != null) throw sendErr!!

                val buf = ByteArray(2048)
                val packet = java.net.DatagramPacket(buf, buf.size)
                val deadline = System.currentTimeMillis() + 2500
                while (System.currentTimeMillis() < deadline) {
                    socket.receive(packet)
                    val reply = String(packet.data, 0, packet.length, Charsets.UTF_8)
                    if (reply.contains("H3HCAM_PONG") || reply.contains("H3HCAM_BEACON")) {
                        val jsonStart = reply.indexOf('{')
                        if (jsonStart >= 0) {
                            val obj = JSONObject(reply.substring(jsonStart))
                            val pcName = obj.optString("pc_name", getString(R.string.computer))
                            val rawPcIp = obj.optString("pc_ip", "").trim()
                            val pcIp = if (rawPcIp.isNotEmpty() && rawPcIp != "127.0.0.1" && rawPcIp != "0.0.0.0") rawPcIp else (packet.address.hostAddress ?: "")

                            ui.post {
                                if (isFinishing || isDestroyed) return@post
                                status.text = getString(R.string.wifi_found, pcName, pcIp)
                                val dialog = android.app.AlertDialog.Builder(this)
                                    .setTitle(getString(R.string.wifi_found_title))
                                    .setMessage(getString(R.string.wifi_use_qr, pcName))
                                    .setPositiveButton(android.R.string.ok, null)
                                    .setNegativeButton(getString(R.string.cancel), null)
                                    .create()
                                dialog.show()
                            }
                            return@Thread
                        }
                    }
                }
                }
                ui.post { if (!isFinishing && !isDestroyed) status.text = getString(R.string.wifi_no_response) }
            } catch (e: Exception) {
                ui.post {
                    if (!isFinishing && !isDestroyed) {
                        if (e is java.net.SocketTimeoutException) status.text = getString(R.string.wifi_no_response)
                        else showWifiError(e)
                    }
                }
            }
        }.start()
    }

    private fun hasCameraPermission() =
        checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED
    private fun hasMicPermission() =
        checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED
    private fun permissionText() =
        if (hasCameraPermission()) getString(R.string.camera_allowed) else getString(R.string.camera_permission_needed)
    private fun micPermissionText() =
        if (hasMicPermission()) getString(R.string.mic_allowed) else getString(R.string.mic_optional)

    private fun showBlackScreen() {
        black = true
        window.attributes = window.attributes.apply { screenBrightness = 0f }
        setContentView(TextView(this).apply {
            setBackgroundColor(Color.BLACK)
            setTextColor(Color.DKGRAY)
            text = getString(R.string.black_screen_hint)
            gravity = Gravity.CENTER
            setOnClickListener {
                black = false
                window.attributes = window.attributes.apply { screenBrightness = -1f }
                buildUi()
            }
        })
    }

    private fun startIfReady() {
        if (!launchPending) return
        if (!hasCameraPermission()) {
            requestPermissions(arrayOf(Manifest.permission.CAMERA), 10)
            return
        }
        launchPending = false
        try {
            if (accessoryPending) {
                val accessory = if (Build.VERSION.SDK_INT >= 33)
                    intent.getParcelableExtra(UsbManager.EXTRA_ACCESSORY, UsbAccessory::class.java)
                else @Suppress("DEPRECATION") intent.getParcelableExtra<UsbAccessory>(UsbManager.EXTRA_ACCESSORY)
                requireNotNull(accessory) { getString(R.string.usb_accessory_missing) }
                accessoryPending = false
                val settings = StreamSettings.load(this).copy(transport = "direct", sessionId = "aoa")
                startForegroundService(settings.applyTo(Intent(this, StreamService::class.java))
                    .putExtra(UsbManager.EXTRA_ACCESSORY, accessory))
                status.text = getString(R.string.usb_waiting)
                return
            }
            if (!commandPending) return
            commandPending = false
            val settings = StreamSettings.load(this).withIntent(intent)
            settings.save(this)
            startForegroundService(settings.applyTo(Intent(this, StreamService::class.java)))
            status.text = getString(R.string.settings_received)
        } catch (e: Exception) {
            Toast.makeText(this, e.message ?: getString(R.string.start_failed), Toast.LENGTH_LONG).show()
        }
    }

    private fun applyRemoteWifiStart(cfg: StreamSettings) {
        if (isFinishing || isDestroyed) return
        if (!hasCameraPermission()) {
            remoteStartSettings = cfg
            requestPermissions(arrayOf(Manifest.permission.CAMERA, Manifest.permission.RECORD_AUDIO), 10)
            return
        }
        try {
            cfg.save(this)
            startForegroundService(cfg.applyTo(Intent(this, StreamService::class.java)))
            status.text = getString(R.string.wifi_started, cfg.ip, cfg.wifiPort)
        } catch (e: Exception) {
            showWifiError(e)
        }
    }

    override fun onResume() {
        super.onResume()
        if (phoneBeacon == null) {
            phoneBeacon = WifiPhoneBeacon(applicationContext) { cfg ->
                ui.post { applyRemoteWifiStart(cfg) }
            }
        }
        phoneBeacon?.start()
        val pendingApk = pendingInstallApk
        if (pendingApk != null && pendingApk.exists() && (Build.VERSION.SDK_INT < 26 || packageManager.canRequestPackageInstalls())) {
            pendingInstallApk = null
            startActivity(OtaUpdater.buildInstallIntent(this, pendingApk))
        }
        ui.post { startIfReady() }
        ui.post(refresh)
    }

    override fun onPause() {
        phoneBeacon?.stop()
        ui.removeCallbacks(refresh)
        super.onPause()
    }

    override fun onSaveInstanceState(out: Bundle) {
        out.putBoolean("launchPending", launchPending)
        out.putBoolean("commandPending", commandPending)
        out.putBoolean("accessoryPending", accessoryPending)
        super.onSaveInstanceState(out)
    }

    override fun onNewIntent(next: Intent) {
        super.onNewIntent(next)
        setIntent(next)
        if (next.action == Intent.ACTION_VIEW) {
            next.dataString?.let { openPairing(it) }
            next.data = null
        }
        if (this is ControlActivity) {
            launchPending = next.action == "com.h3h.s8cam.START"
            commandPending = launchPending
            ui.post { startIfReady() }
        }
    }

    override fun onRequestPermissionsResult(code: Int, permissions: Array<out String>, results: IntArray) {
        super.onRequestPermissionsResult(code, permissions, results)
        if (::permission.isInitialized) {
            permission.text = permissionText()
            permission.setTextColor(if (hasCameraPermission()) Color.rgb(112, 229, 195) else Color.rgb(245, 184, 92))
        }
        if (::micPermission.isInitialized) {
            micPermission.text = micPermissionText()
            micPermission.setTextColor(if (hasMicPermission()) Color.rgb(112, 229, 195) else muted)
        }
        if (code == 10 && hasCameraPermission()) {
            val remoteCfg = remoteStartSettings
            if (remoteCfg != null) {
                remoteStartSettings = null
                applyRemoteWifiStart(remoteCfg)
            } else if (pairingTarget != null) connectPairedWifi() else startIfReady()
        }
        else if (code == 10) {
            launchPending = false
            pairingTarget = null
            Toast.makeText(this, getString(R.string.camera_permission_error), Toast.LENGTH_LONG).show()
        }
    }

    private fun checkForUpdates(silent: Boolean) {
        if (otaBusy) return
        otaBusy = true
        val current = OtaUpdater.currentAppVersion(this)
        if (!silent && ::status.isInitialized) status.text = getString(R.string.ota_checking)
        Thread {
            try {
                val release = OtaUpdater.checkLatest()
                ui.post {
                    otaBusy = false
                    if (isFinishing || isDestroyed) return@post
                    if (release != null && OtaUpdater.isNewerVersion(current, release.version)) {
                        otaButton?.text = getString(R.string.ota_available_btn, release.version)
                        if (!silent) showOtaDialog(current, release)
                    } else if (!silent) {
                        status.text = getString(R.string.ota_up_to_date, current)
                        Toast.makeText(this, getString(R.string.ota_up_to_date, current), Toast.LENGTH_SHORT).show()
                    }
                }
            } catch (e: Exception) {
                ui.post {
                    otaBusy = false
                    if (!silent && !isFinishing && !isDestroyed) {
                        val msg = getString(R.string.ota_failed, e.message ?: e.javaClass.simpleName)
                        status.text = msg
                        Toast.makeText(this, msg, Toast.LENGTH_LONG).show()
                    }
                }
            }
        }.start()
    }

    private fun showOtaDialog(current: String, release: OtaUpdater.ReleaseInfo) {
        val summary = release.notes.trim().take(700)
        android.app.AlertDialog.Builder(this)
            .setTitle(getString(R.string.ota_dialog_title, release.version))
            .setMessage(getString(R.string.ota_dialog_message, current, release.version, summary))
            .setPositiveButton(R.string.ota_download_install) { _, _ -> downloadAndInstallOta(release) }
            .setNegativeButton(R.string.cancel, null)
            .show()
    }

    private fun downloadAndInstallOta(release: OtaUpdater.ReleaseInfo) {
        if (otaBusy) return
        otaBusy = true
        status.text = getString(R.string.ota_downloading, 0)
        Thread {
            try {
                val apkFile = OtaUpdater.downloadAndVerifyApk(this, release) { pct ->
                    ui.post {
                        if (!isFinishing && !isDestroyed && ::status.isInitialized) {
                            status.text = getString(R.string.ota_downloading, pct)
                        }
                    }
                }
                ui.post {
                    otaBusy = false
                    if (isFinishing || isDestroyed) return@post
                    launchApkInstaller(apkFile, release.version)
                }
            } catch (e: Exception) {
                ui.post {
                    otaBusy = false
                    if (!isFinishing && !isDestroyed) {
                        val msg = getString(R.string.ota_failed, e.message ?: e.javaClass.simpleName)
                        status.text = msg
                        Toast.makeText(this, msg, Toast.LENGTH_LONG).show()
                    }
                }
            }
        }.start()
    }

    private fun launchApkInstaller(apkFile: java.io.File, versionLabel: String) {
        if (Build.VERSION.SDK_INT >= 26 && !packageManager.canRequestPackageInstalls()) {
            pendingInstallApk = apkFile
            android.app.AlertDialog.Builder(this)
                .setTitle(R.string.ota_install_perm_title)
                .setMessage(getString(R.string.ota_install_perm_msg, versionLabel))
                .setPositiveButton(android.R.string.ok) { _, _ ->
                    startActivity(Intent(
                        android.provider.Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                        android.net.Uri.parse("package:$packageName")
                    ))
                }
                .setNegativeButton(R.string.cancel) { _, _ -> pendingInstallApk = null }
                .show()
            return
        }
        pendingInstallApk = null
        startActivity(OtaUpdater.buildInstallIntent(this, apkFile))
    }

    private fun confirmAndSendDiagnostics() {
        android.app.AlertDialog.Builder(this)
            .setTitle(R.string.diag_confirm_title)
            .setMessage(R.string.diag_confirm_msg)
            .setPositiveButton(R.string.diag_send_action) { _, _ -> sendDiagnosticsNow() }
            .setNegativeButton(R.string.cancel, null)
            .show()
    }

    private fun sendDiagnosticsNow() {
        status.text = getString(R.string.diag_sending)
        Thread {
            try {
                val result = DiagnosticUploader.upload(this)
                ui.post {
                    if (isFinishing || isDestroyed) return@post
                    val kb = maxOf(1, result.sizeBytes / 1024)
                    if (result.uploadedToCloud) {
                        val msg = getString(R.string.diag_sent, kb)
                        status.text = msg
                        Toast.makeText(this, msg, Toast.LENGTH_LONG).show()
                    } else {
                        val msg = getString(R.string.diag_saved_share, kb)
                        status.text = msg
                        val uri = androidx.core.content.FileProvider.getUriForFile(
                            this, "$packageName.ota.provider", result.localFile
                        )
                        val share = Intent(Intent.ACTION_SEND).apply {
                            type = "application/json"
                            putExtra(Intent.EXTRA_STREAM, uri)
                            putExtra(Intent.EXTRA_SUBJECT, "H3H Cam Camera2/CamX Diagnostics (${Build.MODEL})")
                            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                        }
                        startActivity(Intent.createChooser(share, getString(R.string.diag_send_btn)))
                    }
                }
            } catch (e: Exception) {
                ui.post {
                    if (!isFinishing && !isDestroyed) {
                        val msg = getString(R.string.diag_failed, e.message ?: e.javaClass.simpleName)
                        status.text = msg
                        Toast.makeText(this, msg, Toast.LENGTH_LONG).show()
                    }
                }
            }
        }.start()
    }

    private val refresh = object : Runnable {
        override fun run() {
            if (!black && ::status.isInitialized) {
                if (!StreamStats.running && wasStreaming) {
                    wasStreaming = false
                    status.text = getString(R.string.state_stopped)
                }
                if (StreamStats.running) wasStreaming = true
                if (!StreamStats.running && launchPending) status.text = UiLanguage.state(this@MainActivity, StreamStats.state)
                else if (!StreamStats.running) { /* Keep connection instructions and errors visible. */ }
                else try {
                    val j = JSONObject(StreamStats.snapshot)
                    status.text = String.format(
                        Locale.US,
                        getString(R.string.stream_summary),
                        UiLanguage.state(this@MainActivity, StreamStats.state),
                        UiLanguage.camera(this@MainActivity, j.optString("camera", "—")), j.optString("resolution", "—"),
                        j.optInt("requestedFps"), j.optDouble("fps", 0.0), j.optDouble("bitrateMbps", 0.0),
                        j.optLong("packets"), j.optLong("dropped"), StreamStats.codec,
                        j.optString("batteryPercent", "—"), j.optString("batteryStatus", "N/A"),
                        j.optString("batteryTemperatureC", "—")
                    )
                } catch (_: Exception) { status.text = UiLanguage.state(this@MainActivity, StreamStats.state) }
            }
            ui.postDelayed(this, 1000)
        }
    }
}

/** Only ADB shell/system can invoke this entry point (manifest DUMP permission). */
class ControlActivity : MainActivity()
