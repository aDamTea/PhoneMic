// PhoneMic for Android - the user interface (Jetpack Compose): main screen with the connection steps,
// settings, the equalizer editor and the activity that hosts them.

@file:OptIn(ExperimentalMaterial3Api::class)

package com.phonemic.app

import android.Manifest
import android.app.Activity
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.Crossfade
import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.LinearOutSlowInEasing
import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.Spring
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.spring
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.scaleIn
import androidx.compose.animation.scaleOut
import androidx.compose.animation.slideInHorizontally
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.slideOutHorizontally
import androidx.compose.animation.slideOutVertically
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.background
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectDragGestures
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.TextButton
import androidx.compose.material3.ElevatedCard
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.FilledTonalIconToggleButton
import androidx.compose.material3.FilterChip
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.IconButtonDefaults
import androidx.compose.material3.LargeFloatingActionButton
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedCard
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.RadioButton
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Shapes
import androidx.compose.material3.SegmentedButton
import androidx.compose.material3.SegmentedButtonDefaults
import androidx.compose.material3.SingleChoiceSegmentedButtonRow
import androidx.compose.material3.Slider
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.dynamicDarkColorScheme
import androidx.compose.material3.dynamicLightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.Shape
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.LineHeightStyle
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.draw.clip
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.unit.sp
import androidx.core.view.WindowCompat
import java.net.Inet4Address
import java.net.NetworkInterface
import kotlin.math.roundToInt
import kotlin.time.Duration.Companion.milliseconds

/**
 * The app's only screen (main page and settings, both in Compose). It asks for permissions, starts and stops
 * [MicService] through intents, opens quick-connect codes and turns the volume keys into a mute switch when that is
 * enabled. All state lives in [MicState].
 */
class MainActivity : ComponentActivity() {

    /** What to do once the permission dialog closes (whatever the user chose: each action checks again). */
    private var afterPermissions: (() -> Unit)? = null

    /** Android's permission dialog for several permissions at once. */
    private val permissionLauncher =
        registerForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) {
            afterPermissions?.invoke()
            afterPermissions = null
        }

    /** Loads the settings, opens a quick-connect link the app was started with, and shows the UI. */
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        MicState.load(this)
        if (savedInstanceState == null) handleLink(intent)
        setContent {
            PhoneMicApp(
                onStart = { withPermissions(startPermissions()) { startMic() } },
                onStop = { sendToService(MicService.ACTION_STOP) },
                onMute = { muted ->
                    MicState.muted.value = muted
                    sendToService(MicService.ACTION_REFRESH)
                },
                onWifiDirect = { enable ->
                    if (enable) {
                        withPermissions(wifiDirectPermissions()) { sendToService(MicService.ACTION_WIFI_DIRECT_ON) }
                    } else {
                        sendToService(MicService.ACTION_WIFI_DIRECT_OFF)
                    }
                }
            )
        }
    }

    /** Saves the settings whenever the app leaves the screen. */
    override fun onStop() {
        super.onStop()
        MicState.save(this)
    }

    /** A quick-connect link opened while the app is already running. */
    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        handleLink(intent)
    }

    /** A quick-connect code opened from the camera app (phonemic://pc?…). */
    private fun handleLink(intent: Intent?) {
        if (intent == null) return
        val text = intent.data?.toString() ?: return
        intent.data = null
        connectToCode(text)
    }

    /** Opens Google's code scanner (no camera permission needed) for the PC's quick-connect code. */
    fun scanPcCode() {
        try {
            val options = com.google.mlkit.vision.codescanner.GmsBarcodeScannerOptions.Builder()
                .setBarcodeFormats(com.google.mlkit.vision.barcode.common.Barcode.FORMAT_QR_CODE)
                .build()
            com.google.mlkit.vision.codescanner.GmsBarcodeScanning.getClient(this, options)
                .startScan()
                .addOnSuccessListener { barcode -> barcode.rawValue?.let { connectToCode(it) } }
                .addOnFailureListener { error ->
                    MicState.status.value = getString(R.string.qr_scan_failed, error.message ?: "")
                }
        } catch (e: Exception) {
            MicState.status.value = getString(R.string.qr_scan_failed, e.message ?: "")
        }
    }

    /** Starts the service if needed and announces this phone to the PC in the code. */
    private fun connectToCode(text: String) {
        val target = QuickConnect.parse(text)
        if (target == null) {
            MicState.status.value = getString(R.string.qr_not_ours)
            return
        }
        withPermissions(startPermissions()) {
            // Without the microphone there is nothing to connect to: say so instead of announcing anyway.
            if (!MicState.running.value && !startMic()) return@withPermissions
            MicState.status.value = getString(R.string.qr_announcing)
            QuickConnect.announce(this, target)
        }
    }

    // Optional: either volume button is a mute switch that can be found without looking at the phone.
    private fun isMuteKey(keyCode: Int) =
        (keyCode == android.view.KeyEvent.KEYCODE_VOLUME_UP || keyCode == android.view.KeyEvent.KEYCODE_VOLUME_DOWN) &&
            MicState.volumeKeyMute.value && MicState.client.value != null

    /**
     * A volume key press toggles mute (once per press, not on key repeat) when that option is on and a PC is
     * connected.
     */
    override fun onKeyDown(keyCode: Int, event: android.view.KeyEvent?): Boolean {
        if (!isMuteKey(keyCode)) return super.onKeyDown(keyCode, event)
        if (event == null || event.repeatCount == 0) {
            MicState.muted.value = !MicState.muted.value
            sendToService(MicService.ACTION_REFRESH)
        }
        return true
    }

    /** Swallows the release of a volume key used as mute, so the volume does not change. */
    override fun onKeyUp(keyCode: Int, event: android.view.KeyEvent?): Boolean =
        if (isMuteKey(keyCode)) true else super.onKeyUp(keyCode, event)

    /** Needed to start: the microphone, notifications (Android 13+) and Bluetooth connections (Android 12+). */
    private fun startPermissions(): List<String> = buildList {
        add(Manifest.permission.RECORD_AUDIO)
        if (Build.VERSION.SDK_INT >= 33) add(Manifest.permission.POST_NOTIFICATIONS)
        if (Build.VERSION.SDK_INT >= 31) add(Manifest.permission.BLUETOOTH_CONNECT)
    }

    /** Needed for Wi-Fi Direct: "nearby Wi-Fi devices" from Android 13, location before. */
    private fun wifiDirectPermissions(): List<String> =
        if (Build.VERSION.SDK_INT >= 33) listOf(Manifest.permission.NEARBY_WIFI_DEVICES)
        else listOf(Manifest.permission.ACCESS_FINE_LOCATION)

    /** Runs [action] now if every permission is granted, otherwise after asking for the missing ones. */
    private fun withPermissions(permissions: List<String>, action: () -> Unit) {
        val missing = permissions.filter { checkSelfPermission(it) != PackageManager.PERMISSION_GRANTED }
        if (missing.isEmpty()) {
            action()
        } else {
            afterPermissions = action
            permissionLauncher.launch(missing.toTypedArray())
        }
    }

    /** Starts the service. False when it cannot run (the microphone was not allowed, or Android refused). */
    private fun startMic(): Boolean {
        if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
            MicState.status.value = getString(R.string.status_need_mic)
            return false
        }
        MicState.save(this)
        return try {
            startForegroundService(Intent(this, MicService::class.java).setAction(MicService.ACTION_START))
            true
        } catch (e: Exception) {
            MicState.status.value = getString(R.string.status_start_failed, e.message ?: "")
            false
        }
    }

    /** Sends [action] to the running service; does nothing while it is stopped. */
    private fun sendToService(action: String) {
        if (!MicState.running.value) return
        startService(Intent(this, MicService::class.java).setAction(action))
    }
}

/**
 * The phone's address on Wi-Fi. Mobile data, VPN and Wi-Fi Direct interfaces are left out: the PC
 * cannot use them to reach the phone, and showing them only raised the question which one to type.
 */
private fun localAddresses(): List<String> = try {
    val interfaces = NetworkInterface.getNetworkInterfaces().toList().filter { it.isUp && !it.isLoopback }
    fun addresses(list: List<NetworkInterface>) = list
        .flatMap { it.inetAddresses.toList() }
        .filterIsInstance<Inet4Address>()
        .mapNotNull { it.hostAddress }
    // Wi-Fi, and the phone's own hotspot (its interface has a different name on different phones).
    val wifi = addresses(interfaces.filter { device ->
        listOf("wlan", "swlan", "ap", "softap").any { device.name.startsWith(it) }
    }).distinct()
    wifi.ifEmpty {
        // Unusual devices name Wi-Fi differently: fall back to anything that is clearly not mobile data.
        val notMobile = interfaces.filterNot { device ->
            listOf("rmnet", "ccmni", "pdp", "p2p", "tun", "dummy", "radio").any { device.name.startsWith(it) }
        }
        addresses(notMobile).take(1)
    }
} catch (_: Exception) {
    emptyList()
}

/** One connection tab: its label and icon in the bottom bar, the card's title and its numbered steps (string ids). */
private data class Mode(val label: Int, val icon: Int, val title: Int, val steps: List<Int>)

// Same order as the connection bar in the PC app (1 is USB, which needs no special steps).
private const val TAB_WIFI = 0
private const val TAB_BLUETOOTH = 2
private const val TAB_DIRECT = 3

/** The four connection tabs: Wi-Fi, USB, Bluetooth, Wi-Fi Direct. */
private val modes = listOf(
    Mode(R.string.tab_wifi, R.drawable.ic_wifi, R.string.title_wifi,
        listOf(R.string.wifi_1, R.string.wifi_2, R.string.wifi_3)),
    Mode(R.string.tab_usb, R.drawable.ic_usb, R.string.title_usb,
        listOf(R.string.usb_1, R.string.usb_2, R.string.usb_3)),
    Mode(R.string.tab_bluetooth, R.drawable.ic_bluetooth, R.string.title_bluetooth,
        listOf(R.string.bt_1, R.string.bt_2, R.string.bt_3)),
    Mode(R.string.tab_direct, R.drawable.ic_wifi_direct, R.string.title_direct,
        listOf(R.string.direct_1, R.string.direct_2, R.string.direct_3))
)

// ------------------------------------------------------------------------ root

/**
 * The root: builds the theme (wallpaper colours, a preset or the user's own hue; shapes from the corner setting),
 * keeps the screen on while streaming if asked, shows the "Allow this PC?" dialog and switches between the main
 * screen and the settings.
 */
@Composable
private fun PhoneMicApp(
    onStart: () -> Unit,
    onStop: () -> Unit,
    onMute: (Boolean) -> Unit,
    onWifiDirect: (Boolean) -> Unit
) {
    val context = LocalContext.current
    val view = LocalView.current
    val themeMode by MicState.themeMode.collectAsState()
    val palette by MicState.palette.collectAsState()
    val keepOn by MicState.keepScreenOn.collectAsState()
    val client by MicState.client.collectAsState()

    val dark = when (themeMode) {
        1 -> false
        2 -> true
        else -> isSystemInDarkTheme()
    }
    val customHue by MicState.customHue.collectAsState()
    val vivid by MicState.vividness.collectAsState()
    val tint by MicState.surfaceTint.collectAsState()
    val round by MicState.roundness.collectAsState()
    val black by MicState.trueBlack.collectAsState()
    val desktop by MicState.desktopStyle.collectAsState()

    val colors = when {
        palette == 0 && Build.VERSION.SDK_INT >= 31 -> {
            val wallpaper = if (dark) dynamicDarkColorScheme(context) else dynamicLightColorScheme(context)
            if (dark && black) {
                wallpaper.copy(
                    background = Color.Black, surface = Color.Black, surfaceDim = Color.Black,
                    surfaceContainerLowest = Color.Black
                )
            } else wallpaper
        }
        else -> remember(palette, dark, customHue, vivid, tint, black) {
            val hue = if (palette == customPaletteIndex) customHue
            else palettes[(palette - 1).coerceIn(0, palettes.size - 1)].hue
            seedColorScheme(hue, dark, vivid, tint, black)
        }
    }
    // Corner roundness scales the standard Material shape sizes. The desktop look uses the Windows app's
    // sizes instead: 8 dp for cards and the big button, 4 dp for controls.
    val shapes = remember(round, desktop) {
        if (desktop) Shapes(
            extraSmall = RoundedCornerShape((4 * round).dp),
            small = RoundedCornerShape((4 * round).dp),
            medium = RoundedCornerShape((8 * round).dp),
            large = RoundedCornerShape((8 * round).dp),
            extraLarge = RoundedCornerShape((8 * round).dp)
        ) else Shapes(
            extraSmall = RoundedCornerShape((4 * round).dp),
            small = RoundedCornerShape((8 * round).dp),
            medium = RoundedCornerShape((12 * round).dp),
            large = RoundedCornerShape((16 * round).dp),
            extraLarge = RoundedCornerShape((28 * round).dp)
        )
    }

    SideEffect {
        view.keepScreenOn = keepOn && client != null
        (context as? Activity)?.window?.let { window ->
            val controller = WindowCompat.getInsetsController(window, view)
            controller.isAppearanceLightStatusBars = !dark
            controller.isAppearanceLightNavigationBars = !dark
        }
    }

    var showSettings by rememberSaveable { mutableStateOf(false) }
    BackHandler(enabled = showSettings) { showSettings = false }

    MaterialTheme(colorScheme = colors, shapes = shapes) {
        val asking by MicState.pendingApproval.collectAsState()
        val askingCode by MicState.pendingCode.collectAsState()
        asking?.let { pcName ->
            AlertDialog(
                onDismissRequest = { MicState.answerApproval(false) },
                title = { Text(stringResource(R.string.approve_title)) },
                text = {
                    Column(verticalArrangement = Arrangement.spacedBy(12.dp)) {
                        Text(stringResource(R.string.approve_text, pcName))
                        // The PC shows the same six digits; different ones mean someone is in between.
                        askingCode?.let { code ->
                            Text(stringResource(R.string.approve_code), style = MaterialTheme.typography.bodyMedium)
                            Text(
                                code,
                                style = MaterialTheme.typography.headlineMedium,
                                color = MaterialTheme.colorScheme.primary,
                                modifier = Modifier.fillMaxWidth(),
                                textAlign = TextAlign.Center
                            )
                        }
                    }
                },
                confirmButton = {
                    FilledTonalButton(shape = buttonShape(), onClick = { MicState.answerApproval(true) }) {
                        Text(stringResource(R.string.allow))
                    }
                },
                dismissButton = {
                    TextButton(shape = buttonShape(), onClick = { MicState.answerApproval(false) }) { Text(stringResource(R.string.deny)) }
                }
            )
        }
        // The backdrop keeps the theme colour behind the two screens while they slide and fade;
        // without it the window's own (white) background shows through during the transition.
        AnimatedContent(
            targetState = showSettings,
            modifier = Modifier
                .fillMaxSize()
                .background(MaterialTheme.colorScheme.background),
            transitionSpec = {
                if (targetState) {
                    (slideInHorizontally { it } + fadeIn()) togetherWith (slideOutHorizontally { -it / 4 } + fadeOut())
                } else {
                    (slideInHorizontally { -it / 4 } + fadeIn()) togetherWith (slideOutHorizontally { it } + fadeOut())
                }
            },
            label = "screen"
        ) { settings ->
            if (settings) {
                SettingsScreen(onBack = { showSettings = false })
            } else {
                MainScreen(onStart, onStop, onMute, onWifiDirect, onSettings = { showSettings = true })
            }
        }
    }
}

// ------------------------------------------------------------------------ main screen

/**
 * The main page: the big start/stop button with the delay badge and mute button beside it, status and level meters,
 * the steps for the chosen connection, the volume card and the way to the settings.
 */
@Composable
private fun MainScreen(
    onStart: () -> Unit,
    onStop: () -> Unit,
    onMute: (Boolean) -> Unit,
    onWifiDirect: (Boolean) -> Unit,
    onSettings: () -> Unit
) {
    val running by MicState.running.collectAsState()
    val status by MicState.status.collectAsState()
    val client by MicState.client.collectAsState()
    val muted by MicState.muted.collectAsState()
    val callPaused by MicState.callPaused.collectAsState()
    val gain by MicState.gain.collectAsState()
    val voice by MicState.voiceProcessing.collectAsState()
    val context = LocalContext.current
    var tab by rememberSaveable { mutableIntStateOf(0) }
    val streaming = client != null

    Scaffold(
        bottomBar = {
            NavigationBar {
                modes.forEachIndexed { index, mode ->
                    NavigationBarItem(
                        selected = tab == index,
                        onClick = { tab = index },
                        icon = { Icon(painterResource(mode.icon), contentDescription = null) },
                        label = { Text(stringResource(mode.label)) }
                    )
                }
            }
        }
    ) { padding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding)
                .verticalScroll(rememberScrollState())
                .padding(horizontal = 16.dp, vertical = 8.dp),
            verticalArrangement = Arrangement.spacedBy(16.dp)
        ) {
            // Hero: start/stop with pulse, mute next to it, status below
            val heroColor by animateColorAsState(
                when {
                    // Held back for a call: neither live nor the user's own mute.
                    streaming && callPaused -> MaterialTheme.colorScheme.tertiaryContainer
                    streaming && muted -> MaterialTheme.colorScheme.errorContainer
                    streaming -> MaterialTheme.colorScheme.primaryContainer
                    else -> MaterialTheme.colorScheme.surfaceContainerHigh
                },
                animationSpec = tween(500),
                label = "hero"
            )
            ElevatedCard(
                modifier = Modifier.fillMaxWidth(),
                shape = MaterialTheme.shapes.extraLarge,
                colors = CardDefaults.elevatedCardColors(containerColor = heroColor)
            ) {
                Column(
                    modifier = Modifier.fillMaxWidth().padding(vertical = 20.dp, horizontal = 24.dp),
                    horizontalAlignment = Alignment.CenterHorizontally
                ) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        // Delay badge on the left, mirroring the mute button on the right
                        Box(Modifier.width(72.dp), contentAlignment = Alignment.CenterStart) {
                            DelayBadge(visible = streaming)
                        }
                        Box(Modifier.size(152.dp), contentAlignment = Alignment.Center) {
                            if (running) PulseRings(fast = streaming)
                            StartStopButton(running, onStart, onStop)
                        }
                        Box(Modifier.width(72.dp), contentAlignment = Alignment.CenterEnd) {
                            FilledTonalIconToggleButton(
                                checked = muted,
                                onCheckedChange = onMute,
                                modifier = Modifier.size(56.dp),
                                // Surface-coloured when live so it stands out on the tinted card; red when muted
                                colors = IconButtonDefaults.filledTonalIconToggleButtonColors(
                                    containerColor = MaterialTheme.colorScheme.surface,
                                    contentColor = MaterialTheme.colorScheme.primary,
                                    checkedContainerColor = MaterialTheme.colorScheme.error,
                                    checkedContentColor = MaterialTheme.colorScheme.onError
                                )
                            ) {
                                Crossfade(muted, label = "muteIcon") { isMuted ->
                                    Icon(
                                        painterResource(if (isMuted) R.drawable.ic_mic_off else R.drawable.ic_mic_on),
                                        contentDescription = stringResource(if (isMuted) R.string.unmute else R.string.mute)
                                    )
                                }
                            }
                        }
                    }
                    AnimatedContent(
                        targetState = if (callPaused && running) stringResource(R.string.status_call_paused)
                        else if (muted && running) stringResource(R.string.status_muted)
                        else status.ifEmpty { stringResource(R.string.status_stopped) },
                        transitionSpec = {
                            (fadeIn() + slideInVertically { it / 2 }) togetherWith
                                (fadeOut() + slideOutVertically { -it / 2 })
                        },
                        label = "status"
                    ) { text ->
                        Text(
                            text,
                            style = MaterialTheme.typography.headlineSmall,
                            textAlign = TextAlign.Center,
                            modifier = Modifier.fillMaxWidth()
                        )
                    }
                    AnimatedVisibility(visible = streaming) {
                        val level by MicState.level.collectAsState()
                        val levelRight by MicState.levelRight.collectAsState()
                        val stereoActive by MicState.stereoActive.collectAsState()
                        Column(
                            Modifier.padding(top = 10.dp, bottom = 4.dp).fillMaxWidth(0.7f),
                            verticalArrangement = Arrangement.spacedBy(5.dp)
                        ) {
                            // One bar for mono; left over right when recording in stereo
                            LevelBar(if (muted || callPaused) 0f else level)
                            if (stereoActive) LevelBar(if (muted || callPaused) 0f else levelRight)
                        }
                    }
                    Spacer(Modifier.height(4.dp))
                    Text(
                        client ?: stringResource(if (running) R.string.hint_no_pc else R.string.hint_tap_start),
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        textAlign = TextAlign.Center
                    )
                }
            }

            // Steps for the selected connection type (slides when the tab changes)
            AnimatedContent(
                targetState = tab,
                transitionSpec = {
                    val direction = if (targetState > initialState) 1 else -1
                    (slideInHorizontally { direction * it / 3 } + fadeIn()) togetherWith
                        (slideOutHorizontally { -direction * it / 3 } + fadeOut())
                },
                label = "steps"
            ) { selected ->
                StepsCard(selected, running, onWifiDirect)
            }

            // Volume
            OutlinedCard(Modifier.fillMaxWidth()) {
                Column(Modifier.padding(start = 16.dp, end = 16.dp, top = 14.dp, bottom = 4.dp)) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Icon(
                            painterResource(R.drawable.ic_volume),
                            contentDescription = null,
                            tint = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                        Text(
                            stringResource(R.string.volume),
                            style = MaterialTheme.typography.bodyLarge,
                            modifier = Modifier.weight(1f).padding(start = 16.dp)
                        )
                        Text(
                            "${(gain * 100).roundToInt()}%",
                            style = MaterialTheme.typography.labelLarge,
                            color = MaterialTheme.colorScheme.primary
                        )
                    }
                    Slider(
                        value = gain,
                        onValueChange = { MicState.gain.value = (it * 20).roundToInt() / 20f },
                        valueRange = 0f..3f
                    )
                }
                HorizontalDivider()
                Box(Modifier.padding(horizontal = 16.dp, vertical = 12.dp)) {
                    SwitchRow(
                        stringResource(R.string.voice_processing),
                        stringResource(R.string.voice_processing_desc),
                        voice
                    ) {
                        MicState.voiceProcessing.value = it
                        MicState.save(context)
                    }
                }
            }

            FilledTonalButton(shape = buttonShape(), onClick = onSettings, modifier = Modifier.fillMaxWidth()) {
                Icon(
                    painterResource(R.drawable.ic_settings),
                    contentDescription = null,
                    modifier = Modifier.size(18.dp)
                )
                Spacer(Modifier.width(8.dp))
                Text(stringResource(R.string.advanced_settings))
            }
        }
    }
}

/** Estimated delay reported by the PC: green up to 150 ms, orange up to 250 ms, red above. */
@Composable
private fun DelayBadge(visible: Boolean) {
    val delay by MicState.delayMs.collectAsState()
    val known = visible && delay >= 0
    val target = when {
        !known -> MaterialTheme.colorScheme.surface
        delay <= 150 -> Color(0xFF2E9E44)
        delay <= 250 -> Color(0xFFF57C00)
        else -> Color(0xFFE53935)
    }
    val background by animateColorAsState(target, animationSpec = tween(400), label = "delay")
    val content = if (known) Color.White else MaterialTheme.colorScheme.onSurfaceVariant
    Box(
        Modifier
            .size(56.dp)
            .background(background, CircleShape),
        contentAlignment = Alignment.Center
    ) {
        // Number and unit sit directly under each other: line heights are trimmed to the glyphs.
        val tight = LineHeightStyle(LineHeightStyle.Alignment.Center, LineHeightStyle.Trim.Both)
        Column(
            horizontalAlignment = Alignment.CenterHorizontally,
            verticalArrangement = Arrangement.Center
        ) {
            Text(
                if (known) delay.toString() else "—",
                style = MaterialTheme.typography.labelLarge.copy(lineHeight = 15.sp, lineHeightStyle = tight),
                color = content,
                textAlign = TextAlign.Center
            )
            Text(
                stringResource(R.string.unit_ms),
                style = MaterialTheme.typography.labelSmall.copy(lineHeight = 10.sp, lineHeightStyle = tight),
                color = content,
                textAlign = TextAlign.Center
            )
        }
    }
}

/** Whether the phone is waiting for the PC on Bluetooth right now. */
@Composable
private fun BluetoothState(ready: Boolean) {
    Text(
        stringResource(if (ready) R.string.bt_listening else R.string.bt_not_listening),
        style = MaterialTheme.typography.bodySmall,
        color = MaterialTheme.colorScheme.onSurfaceVariant
    )
}

/** A level meter bar (0..1), smoothed a little. */
@Composable
private fun LevelBar(level: Float) {
    val shown by animateFloatAsState(level, tween(90), label = "level")
    Box(
        Modifier
            .fillMaxWidth()
            .height(8.dp)
            .background(MaterialTheme.colorScheme.surface.copy(alpha = 0.6f), RoundedCornerShape(3.dp))
    ) {
        Box(
            Modifier
                .fillMaxWidth(shown.coerceIn(0f, 1f))
                .height(8.dp)
                .background(MaterialTheme.colorScheme.primary, RoundedCornerShape(3.dp))
        )
    }
}

/** Two rings spreading out from the start button while running; faster while a PC is connected. */
@Composable
private fun PulseRings(fast: Boolean) {
    val transition = rememberInfiniteTransition(label = "pulse")
    val duration = if (fast) 1300 else 2600
    val color = MaterialTheme.colorScheme.primary
    listOf(0, duration / 2).forEach { delay ->
        val progress by transition.animateFloat(
            initialValue = 0f,
            targetValue = 1f,
            animationSpec = infiniteRepeatable(
                animation = tween(duration, delayMillis = delay, easing = LinearOutSlowInEasing),
                repeatMode = RepeatMode.Restart
            ),
            label = "ring"
        )
        Box(
            Modifier
                .size(96.dp)
                .graphicsLayer {
                    scaleX = 1f + progress * 0.6f
                    scaleY = 1f + progress * 0.6f
                    alpha = (1f - progress) * 0.35f
                }
                .background(color, CircleShape)
        )
    }
}

/** The big round button: play to start, stop to stop, with a small bounce when it changes. */
@Composable
private fun StartStopButton(running: Boolean, onStart: () -> Unit, onStop: () -> Unit) {
    val container by animateColorAsState(
        if (running) MaterialTheme.colorScheme.tertiaryContainer else MaterialTheme.colorScheme.primary,
        label = "fab"
    )
    val content by animateColorAsState(
        if (running) MaterialTheme.colorScheme.onTertiaryContainer else MaterialTheme.colorScheme.onPrimary,
        label = "fabContent"
    )
    val scale by animateFloatAsState(
        if (running) 0.92f else 1f,
        animationSpec = spring(dampingRatio = Spring.DampingRatioMediumBouncy, stiffness = Spring.StiffnessLow),
        label = "fabScale"
    )
    LargeFloatingActionButton(
        onClick = if (running) onStop else onStart,
        containerColor = container,
        contentColor = content,
        modifier = Modifier.graphicsLayer {
            scaleX = scale
            scaleY = scale
        }
    ) {
        AnimatedContent(
            targetState = running,
            transitionSpec = { (scaleIn() + fadeIn()) togetherWith (scaleOut() + fadeOut()) },
            label = "fabIcon"
        ) { isRunning ->
            Icon(
                painterResource(if (isRunning) R.drawable.ic_stop else R.drawable.ic_play),
                contentDescription = stringResource(if (isRunning) R.string.stop else R.string.start),
                modifier = Modifier.size(36.dp)
            )
        }
    }
}

/**
 * The steps for one connection, plus what that connection needs: the phone's address and the QR scanner (Wi-Fi),
 * the group button with network name and password (Wi-Fi Direct), the Bluetooth state.
 */
@Composable
private fun StepsCard(tab: Int, running: Boolean, onWifiDirect: (Boolean) -> Unit) {
    val btReady by MicState.bluetoothReady.collectAsState()
    val group by MicState.wifiDirectGroup.collectAsState()
    val groupStatus by MicState.wifiDirectStatus.collectAsState()
    val port by MicState.port.collectAsState()
    val mode = modes[tab]
    val context = LocalContext.current

    OutlinedCard(Modifier.fillMaxWidth()) {
        Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Text(stringResource(mode.title), style = MaterialTheme.typography.titleMedium)
            mode.steps.forEachIndexed { index, step ->
                Text("${index + 1}. ${stringResource(step)}", style = MaterialTheme.typography.bodyMedium)
            }
            if (port != MicState.DEFAULT_PORT && tab != TAB_BLUETOOTH) {
                Text(
                    stringResource(R.string.custom_port, port),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.primary
                )
            }
            when (tab) {
                TAB_WIFI -> {
                    // Looked up again every few seconds: joining Wi-Fi while this screen is open shows up.
                    val addresses by produceState(initialValue = localAddresses(), running) {
                        while (true) {
                            value = localAddresses()
                            kotlinx.coroutines.delay(3000.milliseconds)
                        }
                    }
                    Text(
                        stringResource(R.string.phone_address),
                        style = MaterialTheme.typography.labelLarge,
                        color = MaterialTheme.colorScheme.primary
                    )
                    SelectionContainer {
                        Text(
                            if (addresses.isEmpty()) stringResource(R.string.no_network) else addresses.joinToString("\n"),
                            style = MaterialTheme.typography.titleLarge
                        )
                    }
                    // Where searching finds nothing: the PC shows a code (the QR button next to its search).
                    OutlinedButton(
                        shape = buttonShape(),
                        onClick = { (context as? MainActivity)?.scanPcCode() }
                    ) {
                        Text(stringResource(R.string.qr_scan))
                    }
                }
                TAB_DIRECT -> {
                    if (group == null) {
                        FilledTonalButton(shape = buttonShape(), onClick = { onWifiDirect(true) }, enabled = running) {
                            Text(stringResource(R.string.create_group))
                        }
                    } else {
                        OutlinedButton(shape = buttonShape(), onClick = { onWifiDirect(false) }) { Text(stringResource(R.string.remove_group)) }
                    }
                    groupStatus?.let {
                        Text(
                            it,
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                    }
                    AnimatedVisibility(visible = group != null) {
                        SelectionContainer {
                            Column {
                                Text(stringResource(R.string.network_name, group?.first ?: ""), style = MaterialTheme.typography.titleMedium)
                                Text(stringResource(R.string.network_password, group?.second ?: ""), style = MaterialTheme.typography.titleMedium)
                            }
                        }
                    }
                }
                TAB_BLUETOOTH -> {
                    Text(
                        stringResource(R.string.bt_fallback),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.error
                    )
                    if (running) BluetoothState(btReady)
                }
            }
        }
    }
}

// ------------------------------------------------------------------------ advanced settings

/**
 * The settings page: audio quality, sound effects, microphone, connection, appearance and behaviour, battery, and About. Every
 * change is saved at once; audio settings also go to a connected PC.
 */
@Composable
private fun SettingsScreen(onBack: () -> Unit) {
    val context = LocalContext.current
    val sampleRate by MicState.sampleRate.collectAsState()
    val micKey by MicState.micKey.collectAsState()
    val port by MicState.port.collectAsState()
    val themeMode by MicState.themeMode.collectAsState()
    val palette by MicState.palette.collectAsState()
    val keepOn by MicState.keepScreenOn.collectAsState()
    val mics = remember { MicDevices.list(context) }
    var portText by rememberSaveable { mutableStateOf(port.toString()) }
    val portValid = portText.toIntOrNull()?.let { it in 1024..65535 } == true

    fun save() = MicState.save(context)

    Scaffold(
        topBar = {
            TopAppBar(
                title = { Text(stringResource(R.string.advanced_settings)) },
                navigationIcon = {
                    IconButton(onClick = onBack) {
                        Icon(painterResource(R.drawable.ic_back), contentDescription = stringResource(R.string.back))
                    }
                }
            )
        }
    ) { padding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding)
                .verticalScroll(rememberScrollState())
                .padding(horizontal = 16.dp, vertical = 8.dp),
            verticalArrangement = Arrangement.spacedBy(16.dp)
        ) {
            // Audio: sample rate, compression (Opus) with its bitrate and network following, stereo.
            SettingsCard(stringResource(R.string.set_audio)) {
                val rates = listOf(0 to stringResource(R.string.rate_auto), 16000 to "16 kHz", 24000 to "24 kHz", 32000 to "32 kHz",
                    44100 to "44.1 kHz", 48000 to "48 kHz")
                Row(
                    Modifier.horizontalScroll(rememberScrollState()),
                    horizontalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    rates.forEach { (rate, label) ->
                        FilterChip(
                            selected = sampleRate == rate,
                            onClick = { MicState.sampleRate.value = rate; save() },
                            label = { Text(label) }
                        )
                    }
                }
                Note(stringResource(R.string.set_quality_note))
                HorizontalDivider()
                val compression by MicState.compression.collectAsState()
                SwitchRow(
                    stringResource(R.string.set_compression),
                    stringResource(R.string.set_compression_desc),
                    compression
                ) { MicState.compression.value = it; save() }
                if (compression) {
                    val bitrate by MicState.bitrate.collectAsState()
                    Text(stringResource(R.string.bitrate), style = MaterialTheme.typography.bodyLarge)
                    Row(
                        Modifier.horizontalScroll(rememberScrollState()),
                        horizontalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        listOf(0, 32, 64, 96, 128, 192).forEach { kbps ->
                            FilterChip(
                                selected = bitrate == kbps * 1000,
                                onClick = { MicState.bitrate.value = kbps * 1000; save() },
                                label = { Text(if (kbps == 0) stringResource(R.string.rate_auto) else "$kbps kbps") }
                            )
                        }
                    }
                    Note(stringResource(R.string.bitrate_note))
                    val adaptive by MicState.adaptive.collectAsState()
                    SwitchRow(
                        stringResource(R.string.set_adaptive),
                        stringResource(R.string.set_adaptive_desc),
                        adaptive
                    ) { MicState.adaptive.value = it; save() }
                    val netLoss by MicState.netLossPercent.collectAsState()
                    val netBitrate by MicState.netBitrate.collectAsState()
                    if (netLoss >= 0f && netBitrate > 0) {
                        Note(stringResource(R.string.net_now, "%.1f".format(netLoss), netBitrate / 1000))
                    }
                }
                HorizontalDivider()
                val stereo by MicState.stereo.collectAsState()
                SwitchRow(stringResource(R.string.stereo), stringResource(R.string.stereo_desc), stereo) {
                    MicState.stereo.value = it; save()
                }
            }

            // Sound effects. On the phone while no PC is connected; while one is, the same switches are shown and
            // the PC
            // applies them, and its own echo, reverb and profile settings appear here too.
            SettingsCard(stringResource(R.string.set_effects)) {
                val shared by MicState.pcEffects.collectAsState()
                Note(stringResource(if (shared) R.string.fx_note_shared else R.string.fx_note))
                val fxHighPass by MicState.fxHighPass.collectAsState()
                SwitchRow(stringResource(R.string.fx_highpass), stringResource(R.string.fx_highpass_desc), fxHighPass) {
                    MicState.fxHighPass.value = it; save(); MicState.fxTouch()
                }
                val fxGate by MicState.fxGate.collectAsState()
                SwitchRow(stringResource(R.string.fx_gate), stringResource(R.string.fx_gate_desc), fxGate) {
                    MicState.fxGate.value = it; save(); MicState.fxTouch()
                }
                if (fxGate) {
                    val gateDb by MicState.fxGateDb.collectAsState()
                    LookSlider(stringResource(R.string.fx_gate_level, gateDb), gateDb.toFloat(), -60f..-20f, syncAudio = true) {
                        MicState.fxGateDb.value = Math.round(it)
                    }
                }
                val fxAutoGain by MicState.fxAutoGain.collectAsState()
                SwitchRow(stringResource(R.string.fx_autogain), stringResource(R.string.fx_autogain_desc), fxAutoGain) {
                    MicState.fxAutoGain.value = it; save(); MicState.fxTouch()
                }
                val fxCompressor by MicState.fxCompressor.collectAsState()
                SwitchRow(stringResource(R.string.fx_compressor), stringResource(R.string.fx_compressor_desc), fxCompressor) {
                    MicState.fxCompressor.value = it; save(); MicState.fxTouch()
                }
                if (fxCompressor) {
                    val amount by MicState.fxCompressorAmount.collectAsState()
                    LookSlider(stringResource(R.string.fx_amount, amount), amount.toFloat(), 0f..100f, syncAudio = true) {
                        MicState.fxCompressorAmount.value = Math.round(it)
                    }
                    val limiter by MicState.fxLimiterDb.collectAsState()
                    LookSlider(stringResource(R.string.fx_limiter, limiter), limiter.toFloat(), -12f..0f, syncAudio = true) {
                        MicState.fxLimiterDb.value = Math.round(it)
                    }
                }
                val fxDeEsser by MicState.fxDeEsser.collectAsState()
                SwitchRow(stringResource(R.string.fx_deesser), stringResource(R.string.fx_deesser_desc), fxDeEsser) {
                    MicState.fxDeEsser.value = it; save(); MicState.fxTouch()
                }
                if (fxDeEsser) {
                    val amount by MicState.fxDeEsserAmount.collectAsState()
                    LookSlider(stringResource(R.string.fx_amount, amount), amount.toFloat(), 0f..100f, syncAudio = true) {
                        MicState.fxDeEsserAmount.value = Math.round(it)
                    }
                }
                val fxEqualizer by MicState.fxEqualizer.collectAsState()
                SwitchRow(stringResource(R.string.fx_equalizer), stringResource(R.string.fx_equalizer_desc), fxEqualizer) {
                    MicState.fxEqualizer.value = it; save(); MicState.fxTouch()
                }
                if (fxEqualizer) EqEditor()
                if (shared) {
                    HorizontalDivider()
                    val fxEcho by MicState.fxEcho.collectAsState()
                    SwitchRow(stringResource(R.string.fx_echo), stringResource(R.string.fx_echo_desc), fxEcho) {
                        MicState.fxEcho.value = it; MicState.fxTouch()
                    }
                    val fxReverb by MicState.fxReverb.collectAsState()
                    SwitchRow(stringResource(R.string.fx_reverb), stringResource(R.string.fx_reverb_desc), fxReverb) {
                        MicState.fxReverb.value = it; MicState.fxTouch()
                    }
                    if (fxReverb) {
                        val amount by MicState.fxReverbAmount.collectAsState()
                        LookSlider(stringResource(R.string.fx_amount, amount), amount.toFloat(), 0f..100f, syncAudio = true) {
                            MicState.fxReverbAmount.value = Math.round(it)
                        }
                    }
                    HorizontalDivider()
                    Text(stringResource(R.string.fx_profiles), style = MaterialTheme.typography.bodyLarge)
                    val profile by MicState.fxProfile.collectAsState()
                    val saved by MicState.fxProfileSaved.collectAsState()
                    Row(
                        Modifier.horizontalScroll(rememberScrollState()),
                        horizontalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        listOf(R.string.fx_profile_call, R.string.fx_profile_recording, R.string.fx_profile_streaming)
                            .forEachIndexed { index, label ->
                                FilterChip(
                                    selected = profile == index,
                                    onClick = {
                                        // The PC keeps the profiles: it loads this one and sends the result back.
                                        MicState.fxProfile.value = index
                                        MicState.fxCommands.add(byteArrayOf(1, index.toByte()))
                                    },
                                    label = { Text(stringResource(label)) }
                                )
                            }
                    }
                    Note(stringResource(if (saved[profile.coerceIn(0, 2)]) R.string.fx_profile_saved else R.string.fx_profile_empty))
                    OutlinedButton(
                        shape = buttonShape(),
                        onClick = { MicState.fxCommands.add(byteArrayOf(2, profile.toByte())) },
                        modifier = Modifier.fillMaxWidth()
                    ) { Text(stringResource(R.string.fx_profile_save)) }
                } else {
                    Note(stringResource(R.string.fx_pc_only))
                }
            }

            // Which microphone to record from.
            SettingsCard(stringResource(R.string.set_microphone)) {
                (listOf(MicOption("", stringResource(R.string.mic_auto))) + mics).forEach { option ->
                    Row(
                        Modifier
                            .fillMaxWidth()
                            .clickable { MicState.micKey.value = option.key; save() },
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        RadioButton(
                            selected = micKey == option.key,
                            onClick = { MicState.micKey.value = option.key; save() }
                        )
                        Text(option.label, style = MaterialTheme.typography.bodyLarge)
                    }
                }
                Note(
                    stringResource(if (mics.size <= 1) R.string.mic_only_one else R.string.mic_next)
                )
            }

            // Connection: the TCP port, and forgetting every PC that was allowed.
            SettingsCard(stringResource(R.string.set_connection)) {
                OutlinedTextField(
                    value = portText,
                    onValueChange = { text ->
                        portText = text.filter { it.isDigit() }.take(5)
                        portText.toIntOrNull()?.takeIf { it in 1024..65535 }?.let {
                            MicState.port.value = it
                            save()
                        }
                    },
                    label = { Text(stringResource(R.string.port)) },
                    singleLine = true,
                    isError = !portValid,
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                    modifier = Modifier.fillMaxWidth()
                )
                Note(
                    if (!portValid) stringResource(R.string.port_invalid)
                    else stringResource(R.string.port_note, MicState.DEFAULT_PORT)
                )
                HorizontalDivider()
                OutlinedButton(shape = buttonShape(), onClick = { MicState.forgetPcs(context) }, modifier = Modifier.fillMaxWidth()) {
                    Text(stringResource(R.string.forget_pcs))
                }
                Note(stringResource(R.string.forget_pcs_note))
            }

            // Appearance and behaviour: theme, colours, corners, desktop look, language, screen on, calls, volume keys.
            SettingsCard(stringResource(R.string.set_appearance)) {
                SingleChoiceSegmentedButtonRow(Modifier.fillMaxWidth()) {
                    listOf(R.string.theme_system, R.string.theme_light, R.string.theme_dark).forEachIndexed { index, label ->
                        SegmentedButton(
                            selected = themeMode == index,
                            onClick = { MicState.themeMode.value = index; save() },
                            shape = SegmentedButtonDefaults.itemShape(index = index, count = 3)
                        ) {
                            Text(stringResource(label))
                        }
                    }
                }
                Text(stringResource(R.string.palette), style = MaterialTheme.typography.bodyLarge)
                val customHue by MicState.customHue.collectAsState()
                Row(
                    Modifier.horizontalScroll(rememberScrollState()),
                    horizontalArrangement = Arrangement.spacedBy(10.dp)
                ) {
                    val wallpaper = Build.VERSION.SDK_INT >= 31
                    for (index in 0..customPaletteIndex) {
                        if (index == 0 && !wallpaper) continue
                        val selected = palette == index || (!wallpaper && palette == 0 && index == 1)
                        val fill = when (index) {
                            0 -> Brush.sweepGradient(listOf(Color(0xFF7E57C2), Color(0xFF29B6F6), Color(0xFF66BB6A),
                                Color(0xFFFFCA28), Color(0xFFEF5350), Color(0xFF7E57C2)))
                            customPaletteIndex -> SolidColor(swatchColor(customHue))
                            else -> SolidColor(swatchColor(palettes[index - 1].hue))
                        }
                        Box(
                            Modifier
                                .size(44.dp)
                                .border(
                                    width = if (selected) 3.dp else 0.dp,
                                    color = if (selected) MaterialTheme.colorScheme.onSurface else Color.Transparent,
                                    shape = CircleShape
                                )
                                .padding(6.dp)
                                .background(fill, CircleShape)
                                .clickable { MicState.palette.value = index; save() }
                        )
                    }
                }
                if (palette == 0 && Build.VERSION.SDK_INT >= 31) Note(stringResource(R.string.palette_wallpaper))

                val vivid by MicState.vividness.collectAsState()
                val tint by MicState.surfaceTint.collectAsState()
                val round by MicState.roundness.collectAsState()
                val black by MicState.trueBlack.collectAsState()
                LookSlider(stringResource(R.string.custom_colour), customHue, 0f..359f) {
                    MicState.customHue.value = it
                    MicState.palette.value = customPaletteIndex // moving it selects "your own colour"
                }
                LookSlider(stringResource(R.string.colour_intensity), vivid, 0f..1.6f) { MicState.vividness.value = it }
                LookSlider(stringResource(R.string.background_tint), tint, 0f..2.5f) { MicState.surfaceTint.value = it }
                Note(stringResource(R.string.tint_note))
                LookSlider(stringResource(R.string.corner_roundness), round, 0f..1.5f) { MicState.roundness.value = it }
                SwitchRow(stringResource(R.string.pure_black), stringResource(R.string.pure_black_desc), black) {
                    MicState.trueBlack.value = it; save()
                }
                val desktopLook by MicState.desktopStyle.collectAsState()
                SwitchRow(stringResource(R.string.desktop_style), stringResource(R.string.desktop_style_desc), desktopLook) {
                    MicState.desktopStyle.value = it; save()
                }
                if (Build.VERSION.SDK_INT >= 33) {
                    OutlinedButton(shape = buttonShape(), onClick = {
                            try {
                                context.startActivity(
                                    Intent(android.provider.Settings.ACTION_APP_LOCALE_SETTINGS)
                                        .setData(android.net.Uri.fromParts("package", context.packageName, null))
                                )
                            } catch (_: Exception) {
                            }
                        },
                        modifier = Modifier.fillMaxWidth()
                    ) { Text(stringResource(R.string.app_language)) }
                }
                HorizontalDivider()
                SwitchRow(stringResource(R.string.keep_screen_on), stringResource(R.string.keep_screen_on_desc), keepOn) {
                    MicState.keepScreenOn.value = it; save()
                }
                HorizontalDivider()
                val pauseInCalls by MicState.pauseInCalls.collectAsState()
                SwitchRow(stringResource(R.string.pause_in_calls), stringResource(R.string.pause_in_calls_desc), pauseInCalls) {
                    MicState.pauseInCalls.value = it; save()
                }
                HorizontalDivider()
                val volumeKeys by MicState.volumeKeyMute.collectAsState()
                SwitchRow(stringResource(R.string.volume_key_mute), stringResource(R.string.volume_key_mute_desc), volumeKeys) {
                    MicState.volumeKeyMute.value = it; save()
                }
            }

            // Battery: asks to be left out of battery optimisation (shown only while it is not).
            SettingsCard(stringResource(R.string.set_battery)) {
                // Some phones stop apps in the background to save battery, whatever they are doing. Shown
                // only while PhoneMic is not exempt; the list that opens is Android's own.
                val power = context.getSystemService(android.content.Context.POWER_SERVICE) as? android.os.PowerManager
                fun isExempt() = try { power?.isIgnoringBatteryOptimizations(context.packageName) != false } catch (_: Exception) { true }
                var exempt by remember { mutableStateOf(isExempt()) }
                // Looked at again when coming back from Android's list, where the user may just have allowed it.
                val lifecycleOwner = androidx.compose.ui.platform.LocalLifecycleOwner.current
                androidx.compose.runtime.DisposableEffect(lifecycleOwner) {
                    val observer = androidx.lifecycle.LifecycleEventObserver { _, event ->
                        if (event == androidx.lifecycle.Lifecycle.Event.ON_RESUME) exempt = isExempt()
                    }
                    lifecycleOwner.lifecycle.addObserver(observer)
                    onDispose { lifecycleOwner.lifecycle.removeObserver(observer) }
                }
                if (!exempt) {
                    OutlinedButton(
                        shape = buttonShape(),
                        onClick = {
                            try {
                                context.startActivity(
                                    Intent(android.provider.Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS)
                                        .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                                )
                            } catch (_: Exception) {
                            }
                        },
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        Text(stringResource(R.string.battery_exempt))
                    }
                    Note(stringResource(R.string.battery_exempt_note))
                    HorizontalDivider()
                }
                val autoStop by MicState.autoStopMinutes.collectAsState()
                Text(stringResource(R.string.auto_stop), style = MaterialTheme.typography.bodyLarge)
                Row(
                    Modifier.horizontalScroll(rememberScrollState()),
                    horizontalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    listOf(
                        0 to R.string.never, 5 to R.string.min_5, 10 to R.string.min_10, 15 to R.string.min_15,
                        30 to R.string.min_30, 60 to R.string.hour_1
                    ).forEach { (minutes, label) ->
                        FilterChip(
                            selected = autoStop == minutes,
                            onClick = { MicState.autoStopMinutes.value = minutes; save() },
                            label = { Text(stringResource(label)) }
                        )
                    }
                }
                Note(stringResource(R.string.tile_tip))
            }
            // About: name, version, licence and the work of others the app is built on.
            SettingsCard(stringResource(R.string.set_about)) {
                val version = remember {
                    try {
                        context.packageManager.getPackageInfo(context.packageName, 0).versionName ?: ""
                    } catch (_: Exception) {
                        ""
                    }
                }
                Text("PhoneMic $version", style = MaterialTheme.typography.bodyLarge)
                Note(stringResource(R.string.about_text))
                Note(stringResource(R.string.about_licence))
                Note(stringResource(R.string.about_credits))
            }
            Spacer(Modifier.height(8.dp))
        }
    }
}

// The equalizer graph's axes: x is logarithmic from 20 Hz to 20 kHz across the width; y is linear, ±15 dB
// over the height with 0 dB in the middle.
private fun eqX(frequency: Float, width: Float): Float =
    (Math.log(frequency / 20.0) / Math.log(1000.0) * width).toFloat()

private fun eqFrequencyAt(x: Float, width: Float): Float =
    (20.0 * Math.pow(1000.0, (x / maxOf(width, 1f)).coerceIn(0f, 1f).toDouble())).toFloat()

private fun eqY(db: Float, height: Float): Float = height / 2 - db / 15f * (height / 2)

/**
 * The equalizer as in the Windows app: the curve that is applied (20 Hz to 20 kHz, ±12 dB) with six points
 * to drag - sideways for frequency, up and down for gain - ready-made curves, and a width control for the
 * point touched last. The same values are shared with the PC while it is connected.
 */
@Composable
private fun EqEditor() {
    val context = LocalContext.current
    val frequencies by MicState.fxEqFrequencies.collectAsState()
    val gains by MicState.fxEqGains.collectAsState()
    val widths by MicState.fxEqWidths.collectAsState()
    val preset by MicState.fxEqPreset.collectAsState()
    var selected by remember { mutableIntStateOf(-1) }

    val accent = MaterialTheme.colorScheme.primary
    val grid = MaterialTheme.colorScheme.outlineVariant
    val zeroLine = MaterialTheme.colorScheme.outline
    val knob = MaterialTheme.colorScheme.surface
    val back = MaterialTheme.colorScheme.surfaceContainerHighest

    Canvas(
        Modifier
            .fillMaxWidth()
            .height(190.dp)
            .clip(MaterialTheme.shapes.small)
            .background(back)
            .pointerInput(Unit) {
                detectDragGestures(
                    onDragStart = { start ->
                        // The nearest point within reach of a finger.
                        val f = MicState.fxEqFrequencies.value
                        val g = MicState.fxEqGains.value
                        var best = -1
                        var bestDistance = 48.dp.toPx() * 48.dp.toPx()
                        for (i in g.indices) {
                            val dx = eqX(f[i], size.width.toFloat()) - start.x
                            val dy = eqY(g[i], size.height.toFloat()) - start.y
                            val distance = dx * dx + dy * dy
                            if (distance < bestDistance) {
                                bestDistance = distance
                                best = i
                            }
                        }
                        selected = best
                    },
                    onDragEnd = { MicState.save(context); MicState.fxTouch() },
                    onDragCancel = { MicState.save(context); MicState.fxTouch() },
                    onDrag = { change, _ ->
                        val index = selected
                        if (index >= 0) {
                            change.consume()
                            // New arrays for every move: the screen and the audio thread notice the swap.
                            val f = MicState.fxEqFrequencies.value.copyOf()
                            val g = MicState.fxEqGains.value.copyOf()
                            val low = if (index > 0) f[index - 1] * 1.15f else 30f
                            val high = if (index < f.size - 1) f[index + 1] / 1.15f else 16000f
                            f[index] = eqFrequencyAt(
                                change.position.x,
                                size.width.toFloat()
                            ).coerceIn(low, maxOf(low, high)).roundToInt().toFloat()
                            val half = size.height / 2f
                            val gain = ((half - change.position.y) / half * 15f).coerceIn(-12f, 12f)
                            g[index] = if (gain > -0.4f && gain < 0.4f) 0f else Math.round(gain * 2) / 2f
                            MicState.fxEqFrequencies.value = f
                            MicState.fxEqGains.value = g
                            MicState.fxEqPreset.value = 0
                        }
                    }
                )
            }
    ) {
        val w = size.width
        val h = size.height
        for (frequency in listOf(100f, 1000f, 10000f)) {
            val x = eqX(frequency, w)
            drawLine(grid, Offset(x, 0f), Offset(x, h), 1f)
        }
        for (db in listOf(-12f, -6f, 6f, 12f)) {
            val y = eqY(db, h)
            drawLine(grid, Offset(0f, y), Offset(w, y), 1f)
        }
        drawLine(zeroLine, Offset(0f, h / 2), Offset(w, h / 2), 1.5f)

        val curve = Path()
        val area = Path()
        area.moveTo(0f, h / 2)
        val filters = VoiceEffects.coefficients(48000, frequencies, gains, widths) // once per drawing
        var x = 0f
        while (x <= w) {
            val db = VoiceEffects.responseDb(filters, 48000, eqFrequencyAt(x, w).toDouble())
                .toFloat().coerceIn(-15f, 15f)
            val y = eqY(db, h)
            if (x == 0f) curve.moveTo(x, y) else curve.lineTo(x, y)
            area.lineTo(x, y)
            x += 4f
        }
        area.lineTo(w, h / 2)
        area.close()
        drawPath(area, accent.copy(alpha = 0.18f))
        drawPath(curve, accent, style = Stroke(width = 2.dp.toPx()))

        for (i in gains.indices) {
            val center = Offset(eqX(frequencies[i], w), eqY(gains[i], h))
            val radius = (if (i == selected) 10 else 8).dp.toPx()
            drawCircle(knob, radius, center)
            drawCircle(accent, radius, center, style = Stroke(width = 2.dp.toPx()))
            drawCircle(accent, (if (i == selected) 4 else 3).dp.toPx(), center)
        }
    }

    val index = selected
    if (index in gains.indices) {
        val frequency = frequencies[index].roundToInt()
        val name = if (frequency >= 1000) "${(frequency / 100f).roundToInt() / 10f} kHz".replace(".0 ", " ") else "$frequency Hz"
        val gain = gains[index]
        val gainText = (if (gain > 0) "+" else "") + (if (gain == gain.roundToInt().toFloat()) gain.roundToInt()
            .toString() else gain.toString())
        Text("$name   $gainText dB", style = MaterialTheme.typography.bodyMedium)
        LookSlider(stringResource(R.string.fx_eq_width), widths[index], 0.3f..6f, syncAudio = true) { moved ->
            MicState.fxEqWidths.value = MicState.fxEqWidths.value.copyOf().also { it[index] = moved }
            MicState.fxEqPreset.value = 0
        }
    } else {
        Note(stringResource(R.string.fx_eq_hint))
    }

    Row(
        Modifier.horizontalScroll(rememberScrollState()),
        horizontalArrangement = Arrangement.spacedBy(8.dp)
    ) {
        val names = listOf(
            R.string.fx_eq_reset, R.string.fx_eq_voice, R.string.fx_eq_warm, R.string.fx_eq_bright,
            R.string.fx_eq_basscut, R.string.fx_eq_radio
        )
        names.forEachIndexed { number, label ->
            FilterChip(
                selected = number != 0 && preset == number,
                onClick = {
                    MicState.fxEqGains.value = VoiceEffects.EQ_PRESETS[number].copyOf()
                    MicState.fxEqFrequencies.value = FloatArray(6) { VoiceEffects.EQ_FREQUENCIES[it].toFloat() }
                    MicState.fxEqWidths.value = VoiceEffects.EQ_WIDTHS.copyOf()
                    MicState.fxEqPreset.value = number
                    selected = -1
                    MicState.save(context)
                    MicState.fxTouch()
                },
                label = { Text(stringResource(label)) }
            )
        }
    }
}

/** Pill-shaped buttons normally; small rounded corners in the desktop look. */
@Composable
private fun buttonShape(): Shape {
    val desktop by MicState.desktopStyle.collectAsState()
    return if (desktop) MaterialTheme.shapes.extraSmall else ButtonDefaults.shape
}

/** A settings section: an outlined card with a coloured title. */
@Composable
private fun SettingsCard(title: String, content: @Composable () -> Unit) {
    OutlinedCard(Modifier.fillMaxWidth()) {
        Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
            Text(title, style = MaterialTheme.typography.titleMedium, color = MaterialTheme.colorScheme.primary)
            content()
        }
    }
}

/** A labelled slider; the value is saved (and, for audio, sent to the PC) when the finger lifts. */
@Composable
private fun LookSlider(
    label: String,
    value: Float,
    range: ClosedFloatingPointRange<Float>,
    syncAudio: Boolean = false,
    onChange: (Float) -> Unit
) {
    val context = LocalContext.current
    Column {
        Text(label, style = MaterialTheme.typography.bodyMedium)
        Slider(
            value = value,
            onValueChange = onChange,
            valueRange = range,
            // Only the audio sliders concern the PC; colours and corners stay on the phone.
            onValueChangeFinished = { MicState.save(context); if (syncAudio) MicState.fxTouch() }
        )
    }
}

/** A small grey explanation under a setting. */
@Composable
private fun Note(text: String) {
    Text(text, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
}

/** A setting with a title, a one-line explanation and a switch. */
@Composable
private fun SwitchRow(title: String, subtitle: String, checked: Boolean, onChange: (Boolean) -> Unit) {
    Row(verticalAlignment = Alignment.CenterVertically) {
        Column(Modifier.weight(1f).padding(end = 12.dp)) {
            Text(title, style = MaterialTheme.typography.bodyLarge)
            Text(
                subtitle,
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant
            )
        }
        Switch(checked = checked, onCheckedChange = onChange)
    }
}
