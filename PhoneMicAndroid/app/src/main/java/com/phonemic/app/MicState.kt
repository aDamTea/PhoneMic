// PhoneMic for Android - state shared by the service, the screen, the tile and the notification, as
// StateFlows, plus loading and saving the settings (SharedPreferences "settings").

package com.phonemic.app

import android.content.Context
import kotlinx.coroutines.flow.MutableStateFlow
import androidx.core.content.edit

/** Process-wide state shared between the service and the UI, plus the saved settings. */
object MicState {
    /** The TCP port the phone listens on for Wi-Fi and USB, unless changed in settings. */
    const val DEFAULT_PORT = 28282

    // ---- runtime state
    /** True while MicService is running (listening or streaming). */
    val running = MutableStateFlow(false)
    /** The status line shown on the main screen. */
    val status = MutableStateFlow("")
    /** Name of the connected PC; null while none is. */
    val client = MutableStateFlow<String?>(null)
    /** True while the Bluetooth (RFCOMM) listener is waiting for the PC. */
    val bluetoothReady = MutableStateFlow(false)
    /** The mute switch, shared with the PC, the notification and the Quick Settings tile. */
    val muted = MutableStateFlow(false)

    /** End-to-end delay estimated by the PC, in milliseconds; -1 = unknown. */
    val delayMs = MutableStateFlow(-1)

    /** Peak microphone level while streaming, 0.0 .. 1.0 (left channel when stereo). */
    val level = MutableStateFlow(0f)

    /** Right channel level; only meaningful while [stereoActive]. */
    val levelRight = MutableStateFlow(0f)
    /** True while the stream really is two-channel (the phone may have fallen back to mono). */
    val stereoActive = MutableStateFlow(false)

    /** null = no group; otherwise Pair(network name, passphrase). */
    val wifiDirectGroup = MutableStateFlow<Pair<String, String>?>(null)
    /** What Wi-Fi Direct is doing, for the screen (creating, up, failed, ...); null when it is off. */
    val wifiDirectStatus = MutableStateFlow<String?>(null)

    // ---- saved settings
    /** Software gain applied to the microphone signal: 0.0 .. 3.0, 1.0 = unchanged. */
    val gain = MutableStateFlow(1f)
    /**
     * Record through Android's voice-call path (VOICE_COMMUNICATION) with the phone's own echo cancellation, noise
     * suppression and gain control.
     */
    val voiceProcessing = MutableStateFlow(false)

    /** Sample rate in Hz; 0 = automatic (48 kHz, or 16 kHz over Bluetooth). */
    val sampleRate = MutableStateFlow(0)
    /** TCP port for Wi-Fi and USB connections. */
    val port = MutableStateFlow(DEFAULT_PORT)

    /** Preferred microphone, see [MicDevices]; empty = system default. */
    val micKey = MutableStateFlow("")

    /** 0 = follow system, 1 = light, 2 = dark. */
    val themeMode = MutableStateFlow(0)

    /** 0 = wallpaper colours (Material You), 1.. = preset from [palettes]. */
    val palette = MutableStateFlow(0)
    /** Keep the screen on while the app is open. */
    val keepScreenOn = MutableStateFlow(false)

    // Appearance fine-tuning (same controls as the Windows app)
    // customHue: the hue of "your own colour" (degrees); vividness: strength of the accents; surfaceTint: how much
    // colour backgrounds carry; roundness: corner radius factor; trueBlack: pure black dark theme.
    val customHue = MutableStateFlow(265f)
    val vividness = MutableStateFlow(1f)
    val surfaceTint = MutableStateFlow(1f)
    val roundness = MutableStateFlow(1f)
    val trueBlack = MutableStateFlow(false)

    /** Stop by itself after this many minutes without a PC connected; 0 = never. */
    val autoStopMinutes = MutableStateFlow(30)

    /** Secret shared with PCs the user has allowed; a PC that knows it connects without asking. */
    val pairingKey = MutableStateFlow("")

    /** Opus compression (at 16/24/48 kHz); otherwise raw PCM. */
    val compression = MutableStateFlow(true)

    /** Two-channel capture. */
    val stereo = MutableStateFlow(false)

    /** Opus bitrate in bit/s; 0 = automatic. */
    val bitrate = MutableStateFlow(0)

    /** Desktop look: the small corners and outlines of the Windows app. */
    val desktopStyle = MutableStateFlow(false)

    // Sound effects applied on the phone (see VoiceEffects)
    // High-pass (rumble filter), noise gate with its threshold in dB, automatic gain, equalizer on/off.
    val fxHighPass = MutableStateFlow(false)
    val fxGate = MutableStateFlow(false)
    val fxGateDb = MutableStateFlow(-45)
    val fxAutoGain = MutableStateFlow(false)
    val fxEqualizer = MutableStateFlow(false)

    /** Equalizer gains in dB for [VoiceEffects.EQ_FREQUENCIES]; a new array for every change. */
    val fxEqGains = MutableStateFlow(FloatArray(6))
    // De-esser and compressor with their amounts (0..100), and the limiter's ceiling in dB.
    val fxDeEsser = MutableStateFlow(false)
    val fxDeEsserAmount = MutableStateFlow(50)
    val fxCompressor = MutableStateFlow(false)
    val fxCompressorAmount = MutableStateFlow(50)
    val fxLimiterDb = MutableStateFlow(-1)

    // Shared with the Windows app while connected. The PC does the processing then (once), and both apps
    // show and change the same settings; echo, reverb and profiles exist on the PC only.
    val fxEqFrequencies = MutableStateFlow(floatArrayOf(80f, 250f, 800f, 2500f, 6000f, 12000f))
    val fxEqWidths = MutableStateFlow(floatArrayOf(0.7f, 1f, 1f, 1f, 1f, 0.7f))
    /** Equalizer preset in use: 0 = own curve, 1.. = one of VoiceEffects.EQ_PRESETS. */
    val fxEqPreset = MutableStateFlow(0)
    // PC-only effects, shown on the phone while connected: echo cancellation, reverb reduction and its amount.
    val fxEcho = MutableStateFlow(false)
    val fxReverb = MutableStateFlow(false)
    val fxReverbAmount = MutableStateFlow(40)
    /** Settings profile selected on the PC (0..2), and which of the three profiles hold saved settings. */
    val fxProfile = MutableStateFlow(0)
    val fxProfileSaved = MutableStateFlow(BooleanArray(3))

    /** True while a PC that applies the effects itself is connected. */
    val pcEffects = MutableStateFlow(false)

    /** True while that PC applies the volume too; the phone then sends its sound as recorded. */
    val pcGain = MutableStateFlow(false)

    /** Send nothing while the phone is in a call (telephone or an app's voice call). */
    val pauseInCalls = MutableStateFlow(true)

    /** True while streaming is held back because of a call. */
    val callPaused = MutableStateFlow(false)

    /** Follow the network: lower the Opus bitrate and carry more spare copies when the PC reports losses. */
    val adaptive = MutableStateFlow(true)

    /** Audio packets lost on the way, as the PC last reported, in %; -1 = no report. */
    val netLossPercent = MutableStateFlow(-1f)

    /** The Opus bitrate in use right now (after following the network), in bit/s; 0 = not streaming Opus. */
    val netBitrate = MutableStateFlow(0)

    /** Six digits shown with "Allow this PC?"; the PC shows the same ones. */
    val pendingCode = MutableStateFlow<String?>(null)

    /** This phone's own name in PC searches, made once; lets the PC find the same phone again. */
    val phoneId = MutableStateFlow("")

    /** Either volume button turns the microphone off and on while the app is on screen and a PC is connected. */
    val volumeKeyMute = MutableStateFlow(false)

    /** Counts changes made on the phone; the streaming loop sends the settings when it moves. */
    val fxVersion = MutableStateFlow(0)
    /** Marks a change made on the phone, so the settings are sent to the PC. */
    fun fxTouch() { fxVersion.value = fxVersion.value + 1 }

    /** Profile commands waiting to go to the PC: (1 = load | 2 = save, profile number). */
    val fxCommands = java.util.concurrent.ConcurrentLinkedQueue<ByteArray>()

    /** The effect settings as the JSON of AUDIO_SETTINGS. Keys are short and shared with the Windows app. */
    fun fxToJson(): String {
        fun floats(values: FloatArray) = org.json.JSONArray().also { array -> values.forEach { array.put(it.toDouble()) } }
        return org.json.JSONObject()
            .put("hp", fxHighPass.value).put("gate", fxGate.value).put("gateDb", fxGateDb.value)
            .put("agc", fxAutoGain.value)
            .put("eq", fxEqualizer.value).put("eqF", floats(fxEqFrequencies.value))
            .put("eqG", floats(fxEqGains.value)).put("eqQ", floats(fxEqWidths.value))
            .put("eqPreset", fxEqPreset.value)
            .put("de", fxDeEsser.value).put("deAmt", fxDeEsserAmount.value)
            .put("comp", fxCompressor.value).put("compAmt", fxCompressorAmount.value).put("lim", fxLimiterDb.value)
            .put("echo", fxEcho.value).put("rev", fxReverb.value).put("revAmt", fxReverbAmount.value)
            .put("profile", fxProfile.value)
            .toString()
    }

    /** Takes over the settings the PC sent. Does not count as a change made on the phone. */
    fun fxFromJson(text: String) {
        val json = org.json.JSONObject(text)
        pcGain.value = json.optBoolean("pcGain", false)
        // Checked like the saved settings in load(): a value out of range (or not a number) would draw the
        // equalizer's points off the graph.
        fun floats(key: String, current: FloatArray, low: Float, high: Float): FloatArray {
            val array = json.optJSONArray(key) ?: return current
            if (array.length() != current.size) return current
            return FloatArray(current.size) {
                val value = array.optDouble(it, current[it].toDouble()).toFloat()
                (if (value.isNaN()) current[it] else value).coerceIn(low, high)
            }
        }
        fxHighPass.value = json.optBoolean("hp", fxHighPass.value)
        fxGate.value = json.optBoolean("gate", fxGate.value)
        fxGateDb.value = json.optInt("gateDb", fxGateDb.value).coerceIn(-60, -20)
        fxAutoGain.value = json.optBoolean("agc", fxAutoGain.value)
        fxEqualizer.value = json.optBoolean("eq", fxEqualizer.value)
        fxEqFrequencies.value = floats("eqF", fxEqFrequencies.value, 20f, 20000f)
        fxEqGains.value = floats("eqG", fxEqGains.value, -12f, 12f)
        fxEqWidths.value = floats("eqQ", fxEqWidths.value, 0.3f, 6f)
        fxEqPreset.value = json.optInt("eqPreset", 0).coerceIn(0, 5)
        fxDeEsser.value = json.optBoolean("de", fxDeEsser.value)
        fxDeEsserAmount.value = json.optInt("deAmt", fxDeEsserAmount.value).coerceIn(0, 100)
        fxCompressor.value = json.optBoolean("comp", fxCompressor.value)
        fxCompressorAmount.value = json.optInt("compAmt", fxCompressorAmount.value).coerceIn(0, 100)
        fxLimiterDb.value = json.optInt("lim", fxLimiterDb.value).coerceIn(-12, 0)
        fxEcho.value = json.optBoolean("echo", false)
        fxReverb.value = json.optBoolean("rev", false)
        fxReverbAmount.value = json.optInt("revAmt", 40).coerceIn(0, 100)
        fxProfile.value = json.optInt("profile", 0).coerceIn(0, 2)
        json.optJSONArray("saved")?.let { saved ->
            fxProfileSaved.value = BooleanArray(3) { saved.optBoolean(it, false) }
        }
    }

    /** Name of a PC waiting for the user to allow it, or null. */
    val pendingApproval = MutableStateFlow<String?>(null)
    /** The user's answers to "Allow this PC?", taken by the connection waiting for them. */
    val approvalAnswers = java.util.concurrent.LinkedBlockingQueue<Boolean>()

    /** Answers the pending question (Allow or Decline). Does nothing if no question is open. */
    fun answerApproval(allow: Boolean) {
        if (pendingApproval.value == null) return
        pendingApproval.value = null
        pendingCode.value = null
        approvalAnswers.offer(allow)
    }

    /** A new random pairing key: 16 bytes as 32 hex digits. */
    private fun newKey(): String {
        val bytes = ByteArray(16).also { java.security.SecureRandom().nextBytes(it) }
        return bytes.joinToString("") { "%02x".format(it) }
    }

    /** Makes every PC ask for permission again. */
    fun forgetPcs(context: Context) {
        pairingKey.value = newKey()
        save(context)
    }

    /** Settings are read once per process. */
    private var loaded = false

    /**
     * Reads the saved settings (each value checked against its range) and makes the pairing key and phone id on
     * first start.
     */
    fun load(context: Context) {
        if (loaded) return
        loaded = true
        val p = context.applicationContext.getSharedPreferences("settings", Context.MODE_PRIVATE)
        gain.value = p.getFloat("gain", 1f).coerceIn(0f, 3f)
        voiceProcessing.value = p.getBoolean("voice", false)
        sampleRate.value = p.getInt("sampleRate", 0)
        port.value = p.getInt("port", DEFAULT_PORT).let { if (it in 1024..65535) it else DEFAULT_PORT }
        micKey.value = p.getString("mic", "") ?: ""
        themeMode.value = p.getInt("theme", 0).coerceIn(0, 2)
        palette.value = p.getInt("palette", 0).coerceIn(0, palettes.size + 1)
        customHue.value = p.getFloat("customHue", 265f).coerceIn(0f, 359f)
        vividness.value = p.getFloat("vividness", 1f).coerceIn(0f, 1.6f)
        surfaceTint.value = p.getFloat("surfaceTint", 1f).coerceIn(0f, 2.5f)
        roundness.value = p.getFloat("roundness", 1f).coerceIn(0f, 1.5f)
        trueBlack.value = p.getBoolean("trueBlack", false)
        keepScreenOn.value = p.getBoolean("keepScreenOn", false)
        volumeKeyMute.value = p.getBoolean("volumeKeyMute", false)
        pauseInCalls.value = p.getBoolean("pauseInCalls", true)
        autoStopMinutes.value = p.getInt("autoStop", 30).coerceIn(0, 600)
        compression.value = p.getBoolean("compression", true)
        stereo.value = p.getBoolean("stereo", false)
        bitrate.value = p.getInt("bitrate", 0)
        desktopStyle.value = p.getBoolean("desktopStyle", false)
        fxHighPass.value = p.getBoolean("fxHighPass", false)
        fxGate.value = p.getBoolean("fxGate", false)
        fxGateDb.value = p.getInt("fxGateDb", -45).coerceIn(-60, -20)
        fxAutoGain.value = p.getBoolean("fxAutoGain", false)
        fxEqualizer.value = p.getBoolean("fxEqualizer", false)
        fxEqGains.value = FloatArray(6).also { gains ->
            (p.getString("fxEqGains", "") ?: "").split(',').forEachIndexed { index, text ->
                if (index < gains.size) gains[index] = (text.toFloatOrNull() ?: 0f).coerceIn(-12f, 12f)
            }
        }
        fun stored(key: String, fallback: FloatArray, low: Float, high: Float): FloatArray {
            val parts = (p.getString(key, "") ?: "").split(',')
            if (parts.size != fallback.size) return fallback
            return FloatArray(fallback.size) { (parts[it].toFloatOrNull() ?: fallback[it]).coerceIn(low, high) }
        }
        fxEqFrequencies.value = stored("fxEqFrequencies", fxEqFrequencies.value, 20f, 20000f)
        fxEqWidths.value = stored("fxEqWidths", fxEqWidths.value, 0.3f, 6f)
        fxEqPreset.value = p.getInt("fxEqPreset", 0).coerceIn(0, 5)
        fxDeEsser.value = p.getBoolean("fxDeEsser", false)
        fxDeEsserAmount.value = p.getInt("fxDeEsserAmount", 50).coerceIn(0, 100)
        fxCompressor.value = p.getBoolean("fxCompressor", false)
        fxCompressorAmount.value = p.getInt("fxCompressorAmount", 50).coerceIn(0, 100)
        fxLimiterDb.value = p.getInt("fxLimiterDb", -1).coerceIn(-12, 0)
        var key = p.getString("pairingKey", "") ?: ""
        if (key.length != 32) {
            key = newKey()
            p.edit { putString("pairingKey", key) }
        }
        pairingKey.value = key
        var id = p.getString("phoneId", "") ?: ""
        if (id.length != 16) {
            id = ByteArray(8).also { java.security.SecureRandom().nextBytes(it) }.joinToString("") { "%02x".format(it) }
            p.edit { putString("phoneId", id) }
        }
        phoneId.value = id
        adaptive.value = p.getBoolean("adaptive", true)
    }

    /** Writes the settings. The phone id is written only when it is made. */
    fun save(context: Context) {
        context.applicationContext.getSharedPreferences("settings", Context.MODE_PRIVATE).edit {
            putFloat("gain", gain.value)
                .putBoolean("voice", voiceProcessing.value)
                .putInt("sampleRate", sampleRate.value)
                .putInt("port", port.value)
                .putString("mic", micKey.value)
                .putInt("theme", themeMode.value)
                .putInt("palette", palette.value)
                .putFloat("customHue", customHue.value)
                .putFloat("vividness", vividness.value)
                .putFloat("surfaceTint", surfaceTint.value)
                .putFloat("roundness", roundness.value)
                .putBoolean("trueBlack", trueBlack.value)
                .putBoolean("keepScreenOn", keepScreenOn.value)
                .putBoolean("volumeKeyMute", volumeKeyMute.value)
                .putBoolean("pauseInCalls", pauseInCalls.value)
                .putInt("autoStop", autoStopMinutes.value)
                .putBoolean("compression", compression.value)
                .putBoolean("stereo", stereo.value)
                .putInt("bitrate", bitrate.value)
                .putBoolean("desktopStyle", desktopStyle.value)
                .putBoolean("fxHighPass", fxHighPass.value)
                .putBoolean("fxGate", fxGate.value)
                .putInt("fxGateDb", fxGateDb.value)
                .putBoolean("fxAutoGain", fxAutoGain.value)
                .putBoolean("fxEqualizer", fxEqualizer.value)
                .putString("fxEqGains", fxEqGains.value.joinToString(","))
                .putString("fxEqFrequencies", fxEqFrequencies.value.joinToString(","))
                .putString("fxEqWidths", fxEqWidths.value.joinToString(","))
                .putInt("fxEqPreset", fxEqPreset.value)
                .putBoolean("fxDeEsser", fxDeEsser.value)
                .putInt("fxDeEsserAmount", fxDeEsserAmount.value)
                .putBoolean("fxCompressor", fxCompressor.value)
                .putInt("fxCompressorAmount", fxCompressorAmount.value)
                .putInt("fxLimiterDb", fxLimiterDb.value)
                .putString("pairingKey", pairingKey.value)
                .putBoolean("adaptive", adaptive.value)
        }
    }
}
