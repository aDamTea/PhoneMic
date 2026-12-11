// PhoneMic for Android - the foreground service: listens for the PC on every connection, runs the
// handshake and pairing, and streams the microphone.

package com.phonemic.app

import android.Manifest
import android.annotation.SuppressLint
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothServerSocket
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaRecorder
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.PowerManager
import android.os.SystemClock
import java.io.Closeable
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.security.KeyFactory
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.spec.ECGenParameterSpec
import java.security.spec.X509EncodedKeySpec
import java.util.UUID
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong
import javax.crypto.KeyAgreement
import kotlin.concurrent.thread
import kotlin.math.abs

/**
 * Foreground service that waits for the PC and streams the microphone to it.
 *
 *  - TCP (port from settings, default 28282) -> Wi-Fi, Wi-Fi Direct and USB (via `adb forward`)
 *  - RFCOMM -> Bluetooth
 *  - UDP :28283 -> answers the PC app's search (broadcast or multicast)
 *  - UDP, a port per connection -> compressed audio over Wi-Fi as single packets (see [DatagramLink])
 *
 * Protocol "PMX2" version 3: ECDH (P-256) key exchange, then AES-256-GCM frames (see Protocol.kt). Every
 * PC - on the network, by USB or by Bluetooth - must either prove it knows the pairing key or be allowed by
 * the user on this phone (both screens show the same six-digit code meanwhile); it then receives the key
 * so it never has to ask again. The phone proves the key back, so the PC knows it reached this phone.
 */
class MicService : Service() {

    companion object {
        /** UDP port where the phone answers the PC app's search ("PHONEMIC_DISCOVER" -> "PHONEMIC_HERE:..."). */
        const val UDP_PORT = 28283

        /** The PC app also asks here: some networks drop broadcasts but pass multicast. */
        const val DISCOVERY_GROUP = "239.255.42.99"
        /** The Bluetooth service the PC connects to (RFCOMM, the same UUID in the Windows app). */
        val BT_UUID: UUID = UUID.fromString("b6f3c1a2-7d4e-4f8a-9c21-5e0a1d2b3c4d")

        // Intent actions: from the app (start, stop, Wi-Fi Direct), the notification and tile (mute, stop, allow,
        // deny) and the app's "refresh the notification".
        const val ACTION_START = "com.phonemic.app.START"
        const val ACTION_STOP = "com.phonemic.app.STOP"
        const val ACTION_WIFI_DIRECT_ON = "com.phonemic.app.WFD_ON"
        const val ACTION_WIFI_DIRECT_OFF = "com.phonemic.app.WFD_OFF"
        const val ACTION_TOGGLE_MUTE = "com.phonemic.app.TOGGLE_MUTE"
        const val ACTION_REFRESH = "com.phonemic.app.REFRESH"
        const val ACTION_ALLOW = "com.phonemic.app.ALLOW"
        const val ACTION_DENY = "com.phonemic.app.DENY"

        // The notification channel and the notification's id; MAGIC opens both hellos of the handshake.
        private const val CHANNEL_ID = "mic"
        private const val NOTIFICATION_ID = 1
        private val MAGIC = "PMX2".toByteArray(Charsets.US_ASCII)
    }

    /** True from start until onDestroy; every loop and thread ends when it turns false. */
    @Volatile private var alive = false

    /** The TCP port from the settings, read once at start. */
    private var tcpPort = MicState.DEFAULT_PORT

    // The listening sockets, kept so onDestroy (or Bluetooth going off) can close them and end their loops.
    private var tcpServer: ServerSocket? = null
    private var udpSocket: DatagramSocket? = null
    private var btServer: BluetoothServerSocket? = null

    // clientGuard protects currentClient (the connection being served); streamLock makes sure only one
    // stream holds the microphone at a time, even while the previous one is still closing.
    private val clientGuard = Any()
    private val streamLock = Any()
    private var currentClient: Closeable? = null

    // Wi-Fi Direct group (only while switched on) and the locks taken while streaming: CPU awake, Wi-Fi in
    // low-latency / no power-save mode. The multicast lock is held while waiting, so the search reaches the phone.
    private var wifiDirect: WifiDirectHost? = null
    private var wakeLock: PowerManager.WakeLock? = null
    private var multicastLock: WifiManager.MulticastLock? = null
    private var wifiLock: WifiManager.WifiLock? = null
    private var wifiAwakeLock: WifiManager.WifiLock? = null

    // Auto-stop: checked once a minute while no PC is connected.
    private val idleHandler = Handler(Looper.getMainLooper())
    @Volatile private var idleSince = 0L
    /** Once a minute: stop the service when no PC has been connected for the auto-stop time. */
    private val idleCheck = object : Runnable {
        override fun run() {
            if (!alive) return
            val limit = MicState.autoStopMinutes.value
            val idle = MicState.client.value == null
            if (!idle) idleSince = SystemClock.elapsedRealtime()
            if (limit > 0 && idle && SystemClock.elapsedRealtime() - idleSince >= limit * 60_000L) {
                autoStopped = getString(R.string.status_auto_stopped, limit)
                stopSelf()
                return
            }
            idleHandler.postDelayed(this, 60_000L)
        }
    }
    /** The status to show after an auto-stop, instead of the plain "stopped". */
    private var autoStopped: String? = null

    // Bluetooth may be switched off and on while the service runs: its listener waits here meanwhile.
    private val bluetoothWake = Object()
    /** Listens for Bluetooth being switched on or off (see [watchBluetooth]). */
    private var bluetoothReceiver: android.content.BroadcastReceiver? = null

    // The phone's audio mode (normal, ringing, in a call…). Android 12 and newer report a change at once;
    // on older versions it is looked up twice a second while streaming.
    @Volatile private var audioMode = android.media.AudioManager.MODE_NORMAL
    private var modeListener: android.media.AudioManager.OnModeChangedListener? = null

    // Announced by mDNS / DNS-SD as well ("_phonemic._tcp"): some networks pass that and drop broadcasts.
    private var nsdListener: android.net.nsd.NsdManager.RegistrationListener? = null

    /** Registers the service "PhoneMic <model>" with the phone id and model as attributes, on the TCP port. */
    private fun announceByMdns() {
        val manager = getSystemService(Context.NSD_SERVICE) as? android.net.nsd.NsdManager ?: return
        val info = android.net.nsd.NsdServiceInfo().apply {
            serviceName = "PhoneMic ${Build.MODEL}".take(60)
            serviceType = "_phonemic._tcp"
            port = tcpPort
            setAttribute("id", MicState.phoneId.value)
            setAttribute("model", Build.MODEL.take(40))
        }
        val listener = object : android.net.nsd.NsdManager.RegistrationListener {
            override fun onServiceRegistered(serviceInfo: android.net.nsd.NsdServiceInfo) {}
            override fun onRegistrationFailed(serviceInfo: android.net.nsd.NsdServiceInfo, errorCode: Int) {}
            override fun onServiceUnregistered(serviceInfo: android.net.nsd.NsdServiceInfo) {}
            override fun onUnregistrationFailed(serviceInfo: android.net.nsd.NsdServiceInfo, errorCode: Int) {}
        }
        try {
            manager.registerService(info, android.net.nsd.NsdManager.PROTOCOL_DNS_SD, listener)
            nsdListener = listener
        } catch (_: Exception) {
        }
    }

    /** Sleeps, ignoring interruption. */
    private fun pause(milliseconds: Long) {
        try { Thread.sleep(milliseconds) } catch (_: InterruptedException) {}
    }

    /** Not a bound service: everything goes through intents and [MicState]. */
    override fun onBind(intent: Intent?): IBinder? = null

    /** Handles the actions above; a start (no action) starts everything, or only re-promotes a running service. */
    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                stopSelf()
                return START_NOT_STICKY
            }
            ACTION_WIFI_DIRECT_ON -> if (alive) {
                if (wifiDirect == null) wifiDirect = WifiDirectHost(this)
                wifiDirect?.start()
            }
            ACTION_WIFI_DIRECT_OFF -> wifiDirect?.stop()
            ACTION_TOGGLE_MUTE -> {
                MicState.muted.value = !MicState.muted.value
                if (alive) refreshNotification()
            }
            ACTION_REFRESH -> if (alive) refreshNotification()
            ACTION_ALLOW -> MicState.answerApproval(true)
            ACTION_DENY -> MicState.answerApproval(false)
            // Android demands startForeground() for every startForegroundService() call, also for a second tap.
            else -> if (!alive) startEverything() else promote()
        }
        if (!alive) stopSelf()
        return START_NOT_STICKY
    }

    /** Redraws the notification and the Quick Settings tile after a change of connection, mute, call or approval. */
    private fun refreshNotification() {
        MicTileService.refresh(this)
        try {
            (getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager)
                .notify(NOTIFICATION_ID, buildNotification())
        } catch (_: Exception) {
        }
    }

    /** Puts the service in the foreground with its notification. False when Android refuses. */
    private fun promote(): Boolean {
        return try {
            val notification = buildNotification()
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE)
            } else {
                startForeground(NOTIFICATION_ID, notification)
            }
            true
        } catch (e: Exception) {
            MicState.status.value = getString(R.string.status_start_failed, e.message ?: "")
            false
        }
    }

    /**
     * Loads the settings, goes to the foreground, prepares the locks, starts the auto-stop check, the Bluetooth and
     * call watchers, the mDNS announcement and the three listener threads (TCP, UDP search, Bluetooth).
     */
    private fun startEverything() {
        MicState.load(this)
        tcpPort = MicState.port.value
        if (!promote()) return

        alive = true
        MicState.running.value = true
        MicState.status.value = getString(R.string.status_waiting)

        val power = getSystemService(Context.POWER_SERVICE) as PowerManager
        // Taken only while a PC is actually streaming, so waiting costs almost no battery.
        wakeLock = power.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "PhoneMic:stream").apply {
            setReferenceCounted(false)
        }
        val wifi = applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
        @Suppress("DEPRECATION")
        wifiLock = wifi.createWifiLock(
            if (Build.VERSION.SDK_INT >= 29) WifiManager.WIFI_MODE_FULL_LOW_LATENCY else WifiManager.WIFI_MODE_FULL_HIGH_PERF,
            "PhoneMic:stream"
        ).apply { setReferenceCounted(false) }
        // The low-latency lock only works while the app is on screen. This one keeps the Wi-Fi radio from
        // dozing (and delivering in bursts) with the screen off as well.
        @Suppress("DEPRECATION")
        wifiAwakeLock = wifi.createWifiLock(WifiManager.WIFI_MODE_FULL_HIGH_PERF, "PhoneMic:awake")
            .apply { setReferenceCounted(false) }
        multicastLock = wifi.createMulticastLock("PhoneMic:discovery").apply {
            setReferenceCounted(false)
            acquire()
        }

        idleSince = SystemClock.elapsedRealtime()
        idleHandler.postDelayed(idleCheck, 60_000L)
        MicTileService.refresh(this)
        watchBluetooth()
        watchAudioMode()
        announceByMdns()

        thread(name = "pm-tcp") { tcpLoop() }
        thread(name = "pm-udp") { udpLoop() }
        thread(name = "pm-bt") { bluetoothLoop() }
    }

    // ---------------------------------------------------------------- listeners

    /**
     * Accepts TCP connections (Wi-Fi, Wi-Fi Direct, USB through adb forward); each one is handled on a thread of
     * its own.
     */
    private fun tcpLoop() {
        // Kept up for as long as the service runs: if the port is taken, or the socket fails, it is opened
        // again a little later instead of never.
        val busy = getString(R.string.status_port_busy, tcpPort)
        while (alive) {
            var server: ServerSocket? = null
            var bound = false
            try {
                server = ServerSocket()
                server.reuseAddress = true
                server.bind(InetSocketAddress(tcpPort))
                bound = true
                tcpServer = server
                if (MicState.status.value == busy) MicState.status.value = getString(R.string.status_waiting)
                while (alive) {
                    val socket = server.accept()
                    socket.tcpNoDelay = true
                    val address = socket.inetAddress
                    val usb = address.isLoopbackAddress
                    val label = if (usb) getString(R.string.client_usb)
                    else getString(R.string.client_network, address.hostAddress ?: "")
                    thread(name = "pm-client") {
                        // USB arrives on loopback, but so could any other app on this phone, so it is not
                        // trusted by itself: every client must know the pairing key or be allowed here.
                        handleClient(socket, socket.getInputStream(), socket.getOutputStream(), label, socket)
                    }
                }
            } catch (_: IOException) {
                if (alive && !bound) MicState.status.value = busy
            } finally {
                closeQuietly(server)
            }
            if (alive) pause(3000)
        }
    }

    /**
     * Answers the PC app's search, by broadcast or by multicast to [DISCOVERY_GROUP], with this phone's TCP port,
     * id and model.
     */
    private fun udpLoop() {
        while (alive) {
            var socket: java.net.MulticastSocket? = null
            try {
                socket = java.net.MulticastSocket(null as java.net.SocketAddress?)
                socket.reuseAddress = true
                socket.bind(InetSocketAddress(UDP_PORT))
                socket.soTimeout = 20_000
                udpSocket = socket
                val group = InetSocketAddress(java.net.InetAddress.getByName(DISCOVERY_GROUP), UDP_PORT)
                val joined = HashSet<String>()
                val buffer = ByteArray(256)
                while (alive) {
                    joinDiscoveryGroup(socket, group, joined) // again every 20 s: Wi-Fi may have come up meanwhile
                    val packet = DatagramPacket(buffer, buffer.size)
                    try {
                        socket.receive(packet)
                    } catch (_: java.net.SocketTimeoutException) {
                        continue
                    }
                    val text = String(packet.data, 0, packet.length, Charsets.UTF_8)
                    if (text.startsWith("PHONEMIC_DISCOVER")) {
                        // Port, this phone's own id (so the PC finds the same phone again), model name.
                        val reply = "PHONEMIC_HERE:$tcpPort:${MicState.phoneId.value}:${Build.MODEL}".toByteArray(Charsets.UTF_8)
                        socket.send(DatagramPacket(reply, reply.size, packet.address, packet.port))
                    }
                }
            } catch (_: IOException) {
                // Discovery is optional (the IP address can still be typed); it is tried again shortly.
            } finally {
                closeQuietly(socket)
            }
            if (alive) pause(5000)
        }
    }

    /** Joins the discovery group on every network that is up and not joined yet. */
    private fun joinDiscoveryGroup(socket: java.net.MulticastSocket, group: InetSocketAddress, joined: MutableSet<String>) {
        try {
            val up = HashSet<String>()
            val networks = java.net.NetworkInterface.getNetworkInterfaces() ?: return
            for (network in java.util.Collections.list(networks)) {
                try {
                    if (!network.isUp || network.isLoopback || !network.supportsMulticast()) continue
                    val address = java.util.Collections.list(network.inetAddresses)
                        .firstOrNull { it is java.net.Inet4Address } ?: continue
                    // Name and address together: after moving to another Wi-Fi the join is made again there.
                    val key = network.name + ":" + address.hostAddress
                    up.add(key)
                    if (key in joined) continue
                    try { socket.leaveGroup(group, network) } catch (_: Exception) {}
                    socket.joinGroup(group, network)
                    joined.add(key) // only once it worked; otherwise the next round tries again
                } catch (_: Exception) {
                    // A network that does not take part (mobile data, for one).
                }
            }
            joined.retainAll(up) // a network that went away is joined afresh when it returns
        } catch (_: Exception) {
        }
    }

    /** Listens for the PC on Bluetooth (RFCOMM). Waits while Bluetooth is off or not allowed; reopens after errors. */
    @SuppressLint("MissingPermission")
    private fun bluetoothLoop() {
        val adapter = try {
            (getSystemService(Context.BLUETOOTH_SERVICE) as? BluetoothManager)?.adapter
        } catch (_: Exception) {
            null
        } ?: return // no Bluetooth on this phone
        while (alive) {
            val permitted = Build.VERSION.SDK_INT < Build.VERSION_CODES.S ||
                checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) == PackageManager.PERMISSION_GRANTED
            val enabled = permitted && try { adapter.isEnabled } catch (_: Exception) { false }
            if (!enabled) {
                // Off, or not allowed yet: wait until it is switched on (see watchBluetooth), or look again
                // in half a minute.
                synchronized(bluetoothWake) {
                    try { bluetoothWake.wait(30_000) } catch (_: InterruptedException) {}
                }
                continue
            }
            var server: BluetoothServerSocket? = null
            try {
                server = adapter.listenUsingRfcommWithServiceRecord("PhoneMic", BT_UUID)
                btServer = server
                MicState.bluetoothReady.value = true
                while (alive) {
                    val socket = server.accept()
                    val name = try { socket.remoteDevice?.name } catch (_: Exception) { null }
                    thread(name = "pm-client") {
                        handleClient(
                            socket, socket.inputStream, socket.outputStream,
                            getString(R.string.client_bt, name ?: "PC"), null
                        )
                    }
                }
            } catch (_: IOException) {
            } catch (_: SecurityException) {
            } finally {
                MicState.bluetoothReady.value = false
                closeQuietly(server)
            }
            if (alive) pause(2000)
        }
    }

    /** Wakes the Bluetooth listener when Bluetooth is switched on, and closes it when it is switched off. */
    private fun watchBluetooth() {
        val receiver = object : android.content.BroadcastReceiver() {
            override fun onReceive(context: Context, intent: Intent) {
                val state = intent.getIntExtra(android.bluetooth.BluetoothAdapter.EXTRA_STATE, -1)
                if (state == android.bluetooth.BluetoothAdapter.STATE_TURNING_OFF ||
                    state == android.bluetooth.BluetoothAdapter.STATE_OFF
                ) {
                    closeQuietly(btServer)
                }
                synchronized(bluetoothWake) { bluetoothWake.notifyAll() }
            }
        }
        try {
            val filter = android.content.IntentFilter(android.bluetooth.BluetoothAdapter.ACTION_STATE_CHANGED)
            if (Build.VERSION.SDK_INT >= 33) registerReceiver(receiver, filter, Context.RECEIVER_NOT_EXPORTED)
            else registerReceiver(receiver, filter)
            bluetoothReceiver = receiver
        } catch (_: Exception) {
        }
    }

    /** Android 12 and newer: learn about calls the moment the audio mode changes. */
    private fun watchAudioMode() {
        if (Build.VERSION.SDK_INT < 31) return
        val manager = getSystemService(Context.AUDIO_SERVICE) as? android.media.AudioManager ?: return
        try {
            audioMode = manager.mode
            val listener = android.media.AudioManager.OnModeChangedListener { mode -> audioMode = mode }
            manager.addOnModeChangedListener(mainExecutor, listener)
            modeListener = listener
        } catch (_: Exception) {
        }
    }

    /** Stops a Bluetooth device search, which disturbs the link while streaming. */
    @SuppressLint("MissingPermission")
    private fun cancelBluetoothDiscovery() {
        try {
            (getSystemService(Context.BLUETOOTH_SERVICE) as? BluetoothManager)?.adapter?.cancelDiscovery()
        } catch (_: Exception) {
        }
    }

    // ---------------------------------------------------------------- handshake

    /**
     * One PC from connecting to leaving: the handshake (10 s limit, none while the user is being asked), then the
     * stream. [socket] is null for Bluetooth.
     */
    private fun handleClient(connection: Closeable, input: InputStream, output: OutputStream, label: String, socket: Socket?) {
        val bluetooth = socket == null
        val finished = AtomicBoolean(false)
        val asking = AtomicBoolean(false)
        if (bluetooth) {
            // A Bluetooth socket has no read timeout: a PC that connects and then says nothing is let go
            // after ten seconds (unless the user is being asked about it).
            thread(name = "pm-guard", isDaemon = true) {
                val started = SystemClock.elapsedRealtime()
                while (!finished.get()) {
                    pause(500)
                    if (!finished.get() && !asking.get() && SystemClock.elapsedRealtime() - started > 10_000) {
                        closeQuietly(connection)
                        return@thread
                    }
                }
            }
        }
        try {
            socket?.soTimeout = 10_000
            val session = try {
                handshake(input, output, socket, label, asking)
            } finally {
                finished.set(true)
            }
            if (session == null) return
            // Belt and braces next to the watchdog in streamMicrophone: twelve seconds without anything from
            // the PC (it pings every two) also ends a blocked read.
            socket?.soTimeout = 12_000
            serve(connection, session, label, bluetooth, socket?.inetAddress?.isLoopbackAddress == true)
        } catch (_: Exception) {
        } finally {
            closeQuietly(connection)
        }
    }

    /**
     * An admitted PC. [keyIndex]: which of the PC's proofs matched (255: the user allowed it just now and it
     * gets the key). [transcript]: what both sides sent in the clear, for the phone's own proof.
     */
    private class Session(val channel: SecureChannel, val sendKey: Boolean, val keyIndex: Int, val transcript: ByteArray)

    /**
     * Audio as single packets (UDP) beside the connection, for compressed audio over Wi-Fi. On a
     * connection, a packet lost in the air holds back everything behind it until it has been sent again -
     * heard as a moment of delay. A lost datagram is simply patched over by the PC.
     *
     * The PC asks for it, the phone opens a port and tells its number, and the PC keeps sending "still
     * here" packets to it: they show where the audio must go, keep the way through the PC's firewall open
     * and say how many datagrams have arrived. Until that number moves, every packet goes out both ways,
     * so nothing is lost on a network that does not carry datagrams.
     */
    private class DatagramLink {
        @Volatile var socket: DatagramSocket? = null
        @Volatile var target: java.net.SocketAddress? = null
        @Volatile var helloAt = 0L      // when the PC was last heard
        @Volatile var seenByPc = -1L    // datagrams the PC has received so far, as it reported
        @Volatile var progressAt = 0L   // when that number last moved
    }

    /**
     * Receives the PC's "still here" datagrams for [link]: where to send audio and how many datagrams the PC has
     * received. Packets that do not open, or are older than the last, are ignored.
     */
    private fun datagramLoop(
        socket: DatagramSocket, channel: SecureChannel, link: DatagramLink,
        linkAlive: java.util.concurrent.atomic.AtomicBoolean
    ) {
        val buffer = ByteArray(256)
        var last = -1L
        try {
            socket.soTimeout = 1000
            while (alive && linkAlive.get()) {
                val packet = DatagramPacket(buffer, buffer.size)
                try {
                    socket.receive(packet)
                } catch (_: java.net.SocketTimeoutException) {
                    continue
                }
                // Only this session's PC can seal a packet that opens; an old one played back is ignored.
                val (counter, type, payload) = channel.openDatagram(packet.data, packet.length) ?: continue
                if (type != Frame.UDP_HELLO || counter <= last) continue
                last = counter
                val now = SystemClock.elapsedRealtime()
                val seen = if (payload.size >= 4) {
                    ((payload[0].toLong() and 0xFF) shl 24) or ((payload[1].toLong() and 0xFF) shl 16) or
                        ((payload[2].toLong() and 0xFF) shl 8) or (payload[3].toLong() and 0xFF)
                } else 0L
                if (seen != link.seenByPc) {
                    link.seenByPc = seen
                    link.progressAt = now
                }
                link.target = packet.socketAddress
                link.helloAt = now
            }
        } catch (_: Exception) {
        }
    }

    /** Key exchange plus the "may this PC connect?" decision. Returns null when the PC is turned away. */
    private fun handshake(input: InputStream, output: OutputStream, socket: Socket?, label: String, asking: AtomicBoolean): Session? {
        val random = SecureRandom()
        val keyPair = KeyPairGenerator.getInstance("EC").apply {
            initialize(ECGenParameterSpec("secp256r1"), random)
        }.generateKeyPair()
        val phonePublic = keyPair.public.encoded
        val phoneNonce = ByteArray(16).also { random.nextBytes(it) }

        val out = DataOutputStream(output)
        out.write(MAGIC)
        // Flags: bit 0 = a key or the user's approval is required (always), bits 4-7 = protocol version.
        out.writeByte(1 or (Frame.PROTOCOL shl 4))
        out.write(phoneNonce)
        out.writeShort(phonePublic.size)
        out.write(phonePublic)
        out.flush()

        val din = DataInputStream(input)
        val magic = ByteArray(4).also { din.readFully(it) }
        if (!magic.contentEquals(MAGIC)) return null
        val pcNonce = ByteArray(16).also { din.readFully(it) }
        val pcPublicLength = din.readUnsignedShort()
        if (pcPublicLength !in 32..256) return null
        val pcPublic = ByteArray(pcPublicLength).also { din.readFully(it) }
        val nameBytes = ByteArray(din.readUnsignedByte()).also { din.readFully(it) }
        val pcName = String(nameBytes, Charsets.UTF_8).filter { it.isLetterOrDigit() || it in " -_." }.take(40)
            .ifBlank { "PC" }

        val agreement = KeyAgreement.getInstance("ECDH")
        agreement.init(keyPair.private)
        agreement.doPhase(KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(pcPublic)), true)
        val shared = agreement.generateSecret()
        val sessionKey = MessageDigest.getInstance("SHA-256").run {
            update(shared); update(phoneNonce); update(pcNonce); digest()
        }
        val channel = SecureChannel(input, output, sessionKey)
        val transcript = MAGIC + phoneNonce + pcNonce + phonePublic + pcPublic

        // A PC of the same protocol version starts with VERSION; an older one goes straight to its proof.
        // Both apps must match: a mismatch is reported on both screens instead of failing in odd ways later.
        var (type, payload) = channel.receive()
        val pcVersion = if (type == Frame.VERSION && payload.isNotEmpty()) payload[0].toInt() and 0xFF else 2
        if (pcVersion != Frame.PROTOCOL) {
            if (MicState.client.value == null) {
                MicState.status.value = getString(
                    if (pcVersion < Frame.PROTOCOL) R.string.status_pc_older else R.string.status_pc_newer
                )
            }
            try { channel.send(Frame.DENIED, byteArrayOf(3, Frame.PROTOCOL.toByte())) } catch (_: Exception) {}
            return null
        }
        val request = channel.receive()
        type = request.first
        payload = request.second

        when (type) {
            Frame.AUTH -> {
                // A PC that knows several phones sends one proof per key it holds (32 bytes each).
                val expected = Pairing.pcProof(MicState.pairingKey.value, transcript)
                var index = -1
                if (payload.size % expected.size == 0 && payload.size <= expected.size * 16) {
                    var at = 0
                    var n = 0
                    while (at < payload.size) {
                        val fits = MessageDigest.isEqual(expected, payload.copyOfRange(at, at + expected.size))
                        if (fits && index < 0) index = n
                        at += expected.size
                        n++
                    }
                }
                if (index >= 0) return Session(channel, false, index, transcript)
                channel.send(Frame.DENIED, byteArrayOf(1))
                Thread.sleep(1500) // slows down guessing
                return null
            }
            Frame.REQUEST_APPROVAL -> {
                socket?.soTimeout = 0
                asking.set(true)
                when (askUser(pcName, label, Pairing.code(sessionKey), socket)) {
                    Answer.ALLOWED -> {
                        socket?.soTimeout = 10_000
                        return Session(channel, true, 255, transcript)
                    }
                    // "Busy" is not the user's no: the PC says so and may try again a little later.
                    Answer.BUSY -> channel.send(Frame.DENIED, byteArrayOf(4))
                    Answer.DECLINED -> channel.send(Frame.DENIED, byteArrayOf(2))
                    Answer.GONE -> {}
                }
                return null
            }
            else -> return null
        }
    }

    // When questions were asked lately: a stranger on the same network must not fill the screen with them.
    private val recentQuestions = java.util.ArrayDeque<Long>()

    private enum class Answer { ALLOWED, DECLINED, BUSY, GONE }

    /**
     * True while the PC that asked is still connected. It sends nothing while it waits for the answer, so a
     * read that times out at once means "still there"; the end of the stream (or anything else) means it
     * gave up. A Bluetooth socket cannot be checked this way and counts as there.
     */
    private fun stillThere(socket: Socket?): Boolean {
        if (socket == null) return true
        return try {
            socket.soTimeout = 1
            socket.getInputStream().read()
            false
        } catch (_: java.net.SocketTimeoutException) {
            true
        } catch (_: Exception) {
            false
        }
    }

    /**
     * Shows "Allow this PC?" in the app and in the notification and waits up to a minute. The question
     * names where the PC connects from and shows the six digits the PC shows as well.
     */
    private fun askUser(pcName: String, label: String, code: String, socket: Socket?): Answer {
        val shown = "$pcName ($label)"
        // A question already on screen is replaced only by the same PC asking again, never by another one.
        // Checked first: a question turned away here was never shown, so it does not count below.
        val waiting = MicState.pendingApproval.value
        if (waiting != null && waiting != shown) return Answer.BUSY
        val now = SystemClock.elapsedRealtime()
        synchronized(recentQuestions) {
            while (recentQuestions.isNotEmpty() && now - recentQuestions.first() > 60_000) recentQuestions.removeFirst()
            if (recentQuestions.size >= 4) return Answer.BUSY // a fifth question within a minute is turned away unseen
            recentQuestions.addLast(now)
        }

        // A PC that gave up and connected again must not find its question answered into the old, dead
        // connection. Every question gets a number; a waiting one leaves as soon as a newer one exists.
        val mine = approvalRound.incrementAndGet()
        synchronized(MicState.approvalAnswers) {
            if (approvalRound.get() != mine) return Answer.GONE
            MicState.approvalAnswers.clear()
            MicState.pendingCode.value = code
            MicState.pendingApproval.value = shown
            refreshNotification()
            var answer: Boolean? = null
            var gone = false
            val until = System.currentTimeMillis() + 60_000
            try {
                while (answer == null && alive && approvalRound.get() == mine && System.currentTimeMillis() < until) {
                    answer = MicState.approvalAnswers.poll(200, TimeUnit.MILLISECONDS)
                    // A PC that gave up (closed the connection) takes its question off the screen.
                    if (answer == null && !stillThere(socket)) {
                        gone = true
                        break
                    }
                }
            } catch (_: InterruptedException) {
            }
            val current = approvalRound.get() == mine
            if (current) {
                MicState.pendingApproval.value = null
                MicState.pendingCode.value = null
                refreshNotification()
            }
            return when {
                gone || !current -> Answer.GONE
                answer == true && alive -> Answer.ALLOWED
                else -> Answer.DECLINED
            }
        }
    }

    /** Numbers the approval questions, so an old one gives up when a newer one comes. */
    private val approvalRound = java.util.concurrent.atomic.AtomicInteger()
    /** A volume change from the PC not saved yet; saved at most every two seconds while streaming. */
    @Volatile private var gainUnsaved = false
    private var gainSavedAt = 0L

    // ---------------------------------------------------------------- streaming

    /** Only one PC is served at a time; a new (already accepted) connection replaces the previous one. */
    private fun serve(connection: Closeable, session: Session, label: String, bluetooth: Boolean, usb: Boolean) {
        synchronized(clientGuard) {
            closeQuietly(currentClient)
            currentClient = connection
        }
        synchronized(streamLock) {
            val superseded = synchronized(clientGuard) { currentClient !== connection }
            if (superseded || !alive) return
            MicState.client.value = label
            MicState.status.value = getString(R.string.status_streaming)
            refreshNotification() // now "connected"
            try {
                try { wakeLock?.acquire(12 * 60 * 60 * 1000L) } catch (_: Exception) {}
                // Discovery is not needed while a PC is connected; letting the Wi-Fi filter packets saves power.
                try { multicastLock?.release() } catch (_: Exception) {}
                // Stop Wi-Fi power saving from holding packets back and delivering them in bursts
                // (not during Bluetooth: the two radios share airtime).
                if (!bluetooth && !usb) {
                    try { wifiLock?.acquire() } catch (_: Exception) {}
                    try { wifiAwakeLock?.acquire() } catch (_: Exception) {}
                }
                // An ongoing Bluetooth device search badly disturbs the link.
                if (bluetooth) cancelBluetoothDiscovery()
                streamMicrophone(session, bluetooth, usb, connection)
            } catch (e: Exception) {
                if (e !is IOException && alive) {
                    MicState.status.value = getString(R.string.status_mic_error, e.message ?: "")
                }
            } finally {
                try { wakeLock?.release() } catch (_: Exception) {}
                try { if (wifiLock?.isHeld == true) wifiLock?.release() } catch (_: Exception) {}
                try { if (wifiAwakeLock?.isHeld == true) wifiAwakeLock?.release() } catch (_: Exception) {}
                try { if (alive) multicastLock?.acquire() } catch (_: Exception) {}
                closeQuietly(connection)
                synchronized(clientGuard) { if (currentClient === connection) currentClient = null }
                MicState.client.value = null
                if (alive) refreshNotification() // back to "waiting": no PC hears anything now
                idleSince = SystemClock.elapsedRealtime() // the idle time counts from now, not from the last check
                MicState.level.value = 0f
                MicState.delayMs.value = -1
                if (alive && MicState.status.value == getString(R.string.status_streaming)) {
                    MicState.status.value = getString(R.string.status_waiting)
                }
            }
        }
    }

    /**
     * The stream itself, until the PC leaves or the service stops. In order: open the recorder (rate and layout
     * that work), make the Opus encoder, send OK, start the command reader and the watchdog, then per block: pause
     * for calls, read, pass on setting changes, mute/volume/status, effects, the level meter, one-sided stereo
     * repair, encode and send.
     */
    @SuppressLint("MissingPermission")
    private fun streamMicrophone(session: Session, bluetooth: Boolean, usb: Boolean, connection: Closeable) {
        val channel = session.channel
        // Capturing and sending must not wait behind other work on the phone: late blocks become delay on the PC.
        try {
            android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_URGENT_AUDIO)
        } catch (_: Exception) {
        }
        // A cable has bandwidth to spare, so audio goes uncompressed there: no encoder delay, no quality loss.
        val compress = MicState.compression.value && !usb
        var wanted = MicState.sampleRate.value
        if (wanted <= 0) wanted = if (bluetooth && !compress) 16000 else 48000

        val source = if (MicState.voiceProcessing.value) {
            MediaRecorder.AudioSource.VOICE_COMMUNICATION
        } else {
            MediaRecorder.AudioSource.MIC
        }

        // Try the requested layout first, then mono, then rates every phone supports.
        val layouts = buildList {
            // Bluetooth is a narrow, bursty link: always mono there.
            if (MicState.stereo.value && !bluetooth) add(wanted to 2)
            add(wanted to 1); add(48000 to 1); add(44100 to 1)
        }
        var recorder: AudioRecord? = null
        var sampleRate = 0
        var channels = 1
        for ((rate, count) in layouts) {
            val mask = if (count == 2) AudioFormat.CHANNEL_IN_STEREO else AudioFormat.CHANNEL_IN_MONO
            val minBuffer = AudioRecord.getMinBufferSize(rate, mask, AudioFormat.ENCODING_PCM_16BIT)
            if (minBuffer <= 0) continue
            val candidate = try {
                AudioRecord(source, rate, mask, AudioFormat.ENCODING_PCM_16BIT, maxOf(minBuffer, rate / 5 * count))
            } catch (_: Exception) {
                null
            } ?: continue
            if (candidate.state == AudioRecord.STATE_INITIALIZED) {
                recorder = candidate
                sampleRate = rate
                channels = count
                break
            }
            candidate.release()
        }
        if (recorder == null) throw IllegalStateException("microphone is unavailable")
        MicDevices.find(this, MicState.micKey.value)?.let { recorder.setPreferredDevice(it) }

        val encoder = if (compress && OpusEncoder.supports(sampleRate)) {
            // Over Bluetooth the automatic bitrate is halved: smaller packets ride the link better.
            val bitrate = MicState.bitrate.value.let { if (it == 0 && bluetooth) 32000 else it }
            try { OpusEncoder(sampleRate, channels, bitrate, lossy = !bluetooth) } catch (_: Exception) { null }
        } else null

        // OK frame: codec, sample rate, channels, the pairing key for a PC the user just allowed, which of
        // the PC's proofs matched, this phone's own proof, this phone's id and its model name.
        val key = if (session.sendKey) MicState.pairingKey.value.toByteArray(Charsets.US_ASCII) else ByteArray(0)
        val proof = Pairing.phoneProof(MicState.pairingKey.value, session.transcript)
        val id = MicState.phoneId.value.toByteArray(Charsets.US_ASCII)
        val model = Build.MODEL.toByteArray(Charsets.UTF_8).let { if (it.size > 40) it.copyOf(40) else it }
        val ok = ByteArray(7 + key.size + 1 + proof.size + 1 + id.size + 1 + model.size)
        ok[0] = (if (encoder != null) Frame.CODEC_OPUS else Frame.CODEC_PCM).toByte()
        ok[1] = (sampleRate ushr 24).toByte(); ok[2] = (sampleRate ushr 16).toByte()
        ok[3] = (sampleRate ushr 8).toByte(); ok[4] = sampleRate.toByte()
        ok[5] = channels.toByte()
        ok[6] = key.size.toByte()
        var at = 7
        System.arraycopy(key, 0, ok, at, key.size); at += key.size
        ok[at++] = session.keyIndex.toByte()
        System.arraycopy(proof, 0, ok, at, proof.size); at += proof.size
        ok[at++] = id.size.toByte()
        System.arraycopy(id, 0, ok, at, id.size); at += id.size
        ok[at++] = model.size.toByte()
        System.arraycopy(model, 0, ok, at, model.size)

        val battery = getSystemService(Context.BATTERY_SERVICE) as? android.os.BatteryManager
        val audioManager = getSystemService(Context.AUDIO_SERVICE) as? android.media.AudioManager
        var callCheckedAt = 0L
        var inCall = false

        // The phone's own voice effects, attached to this recording. They can be switched while streaming.
        val effects = buildList<android.media.audiofx.AudioEffect> {
            val sessionId = recorder.audioSessionId
            try {
                if (android.media.audiofx.NoiseSuppressor.isAvailable())
                    android.media.audiofx.NoiseSuppressor.create(sessionId)?.let { add(it) }
            } catch (_: Exception) {}
            try {
                if (android.media.audiofx.AcousticEchoCanceler.isAvailable())
                    android.media.audiofx.AcousticEchoCanceler.create(sessionId)?.let { add(it) }
            } catch (_: Exception) {}
            try {
                if (android.media.audiofx.AutomaticGainControl.isAvailable())
                    android.media.audiofx.AutomaticGainControl.create(sessionId)?.let { add(it) }
            } catch (_: Exception) {}
        }
        var effectsOn: Boolean? = null
        val linkAlive = AtomicBoolean(true)
        val datagrams = DatagramLink()
        val datagramsAllowed = encoder != null && !bluetooth
        // When the PC was last heard (it pings every two seconds), and what it reports about lost packets.
        val lastFromPc = AtomicLong(SystemClock.elapsedRealtime())
        val lossReport = AtomicInteger(0)
        val lossReports = AtomicInteger(0)

        // A PC of this protocol version applies the effects and the volume itself (once, in full precision),
        // so the sound leaves as recorded from the very first block. Its settings follow in a moment.
        MicState.pcEffects.value = true
        MicState.pcGain.value = true
        MicState.netLossPercent.value = -1f
        MicState.netBitrate.value = encoder?.baseBitrate ?: 0
        try {
            channel.send(Frame.OK, ok)

            // Commands from the PC (mute, volume) arrive on the same connection.
            thread(name = "pm-commands") {
                try {
                    while (alive && linkAlive.get()) {
                        val (type, payload) = channel.receive()
                        lastFromPc.set(SystemClock.elapsedRealtime())
                        if (type == Frame.MUTE && payload.isNotEmpty()) {
                            // During a call the PC cannot unmute: the pause is not the user's own mute, and
                            // their own mute from before the call must still be there afterwards.
                            val mute = payload[0].toInt() != 0
                            if (mute || !MicState.callPaused.value) MicState.muted.value = mute
                            refreshNotification()
                        } else if (type == Frame.PING) {
                            channel.send(Frame.PONG, payload)
                        } else if (type == Frame.DELAY && payload.size >= 2) {
                            MicState.delayMs.value =
                                ((payload[0].toInt() and 0xFF) shl 8) or (payload[1].toInt() and 0xFF)
                        } else if (type == Frame.LINK && payload.size >= 2) {
                            lossReport.set(((payload[0].toInt() and 0xFF) shl 8) or (payload[1].toInt() and 0xFF))
                            lossReports.incrementAndGet()
                        } else if (type == Frame.GAIN && payload.size >= 2) {
                            val percent = ((payload[0].toInt() and 0xFF) shl 8) or (payload[1].toInt() and 0xFF)
                            MicState.gain.value = (percent / 100f).coerceIn(0f, 3f)
                            gainUnsaved = true // written a little later, not once per slider step
                        } else if (type == Frame.UDP && datagramsAllowed && datagrams.socket == null) {
                            // The PC can take audio as datagrams: open a port for its "still here" packets.
                            try {
                                val socket = DatagramSocket()
                                // Marked as voice: Wi-Fi then sends these ahead of downloads and the like.
                                try { socket.trafficClass = 0xB8 } catch (_: Exception) {}
                                datagrams.socket = socket
                                val port = socket.localPort
                                channel.send(Frame.UDP, byteArrayOf((port ushr 8).toByte(), port.toByte()))
                                thread(name = "pm-datagrams") { datagramLoop(socket, channel, datagrams, linkAlive) }
                            } catch (_: Exception) {
                            }
                        } else if (type == Frame.AUDIO_SETTINGS) {
                            // The PC's advanced audio settings: show the same here, and let the PC apply them.
                            try {
                                MicState.fxFromJson(String(payload, Charsets.UTF_8))
                                MicState.pcEffects.value = true
                                MicState.save(this)
                            } catch (_: Exception) {
                            }
                        }
                    }
                } catch (_: Exception) {
                }
                linkAlive.set(false)
                // The stream may be stuck writing to a PC that is gone: closing the connection frees it.
                closeQuietly(connection)
            }

            // Watchdog for every kind of connection (a Bluetooth socket has no read timeout at all): twelve
            // seconds without a word from the PC means it is gone - asleep, out of range, Wi-Fi off. Closing
            // the connection ends both a blocked read and a blocked write, and with them the stream, instead
            // of holding the microphone and the locks until Android gives the connection up minutes later.
            thread(name = "pm-watchdog", isDaemon = true) {
                while (alive && linkAlive.get()) {
                    pause(1000)
                    if (SystemClock.elapsedRealtime() - lastFromPc.get() > 12_000) {
                        linkAlive.set(false)
                        closeQuietly(connection)
                    }
                }
            }

            // Short blocks keep the delay down: 10 ms Opus packets (20 ms over Bluetooth, whose link likes
            // fewer, bigger packets), 5 ms uncompressed by cable, 10 ms uncompressed otherwise.
            val blockMs = if (encoder != null) (if (bluetooth) 20 else 10) else (if (usb) 5 else 10)
            val chunk = ByteArray(sampleRate * blockMs / 1000 * 2 * channels)
            val voiceEffects = VoiceEffects(sampleRate, channels)
            var sentFx = MicState.fxVersion.value
            val meterEvery = 60 / blockMs

            // Every block of sound carries a sequence number, the same whichever way it travels, so the PC
            // plays each one exactly once and knows exactly which are missing.
            var sequence = 0L
            // One Opus packet on its way: as a datagram when the PC is listening for them, and on the
            // connection as well until the PC has confirmed that datagrams arrive.
            var datagramSentAt = 0L
            var datagramRunAt = 0L      // since when datagrams have been going out without a pause
            var datagramProofFrom = 0L  // after a longer pause the PC must confirm again before the connection is left out
            var unconfirmed = 0
            var datagramsOff = false
            val outgoing = DatagramPacket(ByteArray(0), 0) // reused for every datagram
            val sendAudio: (ByteArray, Int) -> Unit = { packet, size ->
                val number = sequence++
                var delivered = false
                val socket = datagrams.socket
                val target = datagrams.target
                val now = SystemClock.elapsedRealtime()
                if (socket != null && target != null && !datagramsOff && now - datagrams.helloAt < 3000) {
                    if (now - datagramSentAt > 200) datagramRunAt = now
                    // The way for datagrams may have closed during a pause (muted for a while): then both
                    // ways are used until the PC's count moves again, so no first words are lost.
                    if (now - datagramSentAt > 1000) datagramProofFrom = now
                    datagramSentAt = now
                    // Confirmed: the PC has counted datagrams, and its count has moved lately while we sent.
                    // It reports four times a second, so 0.7 s without progress means they stopped arriving;
                    // the connection then carries every packet again (the PC drops whichever copy comes second).
                    val confirmed = datagrams.seenByPc > 0 && datagrams.progressAt >= datagramProofFrom &&
                        now - maxOf(datagrams.progressAt, datagramRunAt) < 700
                    if (confirmed) unconfirmed = 0
                    else if (++unconfirmed > 1500) datagramsOff = true // this network does not carry them: stop trying
                    try {
                        val sealedSize = channel.sealDatagram(number, Frame.AUDIO, packet, size)
                        outgoing.setData(channel.datagramOut, 0, sealedSize)
                        outgoing.socketAddress = target
                        socket.send(outgoing)
                        delivered = confirmed
                    } catch (_: Exception) {
                    }
                }
                if (!delivered) channel.sendAudio(number, packet, size)
            }

            // Following the network (Opus over Wi-Fi): the PC reports every two seconds how many packets went
            // missing in short holes - the kind spare copies can fill. Worse news is acted on at once, better
            // news one step per ten seconds, so the bitrate does not swing back and forth.
            val adapting = encoder != null && !bluetooth
            var seenReports = 0
            var smoothedLoss = 0.0 // in 1/1000
            var lossLevel = 0      // 0 fine, 1 some loss, 2 a lot, 3 very much
            var betterSince = 0L
            fun followNetwork(now: Long) {
                val opus = encoder ?: return
                val reports = lossReports.get()
                if (reports == seenReports) return
                seenReports = reports
                val report = lossReport.get().coerceIn(0, 1000).toDouble()
                smoothedLoss = if (report > smoothedLoss) report else smoothedLoss * 0.7 + report * 0.3
                MicState.netLossPercent.value = (smoothedLoss / 10).toFloat()
                if (!adapting) return
                val wantedLevel = when {
                    smoothedLoss >= 150 -> 3
                    smoothedLoss >= 50 -> 2
                    smoothedLoss >= 10 -> 1
                    else -> 0
                }
                if (wantedLevel > lossLevel) {
                    lossLevel = wantedLevel
                    betterSince = 0L
                } else if (wantedLevel < lossLevel) {
                    if (betterSince == 0L) betterSince = now
                    if (now - betterSince >= 10_000) {
                        lossLevel--
                        betterSince = now
                    }
                } else {
                    betterSince = 0L
                }
                val on = MicState.adaptive.value
                val level = if (on) lossLevel else 0
                val share = when (level) { 3 -> 0.5; 2 -> 0.75; else -> 1.0 }
                val floor = 16000 * channels
                val bitrate = maxOf(minOf(floor, opus.baseBitrate), (opus.baseBitrate * share).toInt())
                // How much of the bitrate goes to spare copies follows the reported loss (3 to 30 %).
                val expected = if (on) (((smoothedLoss + 9) / 10).toInt() + (if (level >= 2) 5 else 0)).coerceIn(3, 30) else 10
                // Spare copies normally only for one voice at a modest bitrate; on a bad network for all.
                val fec = opus.fecNormally || (on && level >= 2)
                opus.adapt(bitrate, expected, fec)
                MicState.netBitrate.value = bitrate
            }

            // Stereo that carries sound on one side only (many phones feed a single microphone to one
            // channel) is turned into the same sound on both sides.
            var deadLeft = 0
            var deadRight = 0
            var mirror = 0 // 0 = none, 1 = copy left to right, 2 = copy right to left
            var revive = 0
            var sentMuted: Boolean? = null
            var sentGain = -1f
            var sentBitrate = -1
            var statusAt = 0L
            var meterPeak = 0
            var meterPeakRight = 0
            var meterCount = 0

            // Status: battery level, charging, current volume, the Opus bitrate in use - on change and every
            // 30 s (during a call too).
            fun sendStatus(gain: Float, now: Long) {
                val level = try { battery?.getIntProperty(android.os.BatteryManager.BATTERY_PROPERTY_CAPACITY) } catch (_: Exception) { null }
                val charging = try { battery?.isCharging == true } catch (_: Exception) { false }
                val percent = Math.round(gain * 100).coerceIn(0, 300)
                val bitrate = MicState.netBitrate.value
                channel.send(Frame.STATUS, byteArrayOf(
                    (if (level != null && level in 0..100) level else 255).toByte(),
                    (if (charging) 1 else 0).toByte(),
                    (percent ushr 8).toByte(), percent.toByte(),
                    (bitrate ushr 24).toByte(), (bitrate ushr 16).toByte(), (bitrate ushr 8).toByte(), bitrate.toByte()
                ))
                sentGain = gain
                sentBitrate = bitrate
                statusAt = now
            }

            MicState.stereoActive.value = channels == 2
            recorder.startRecording()
            fun callGoingOn(): Boolean {
                if (!MicState.pauseInCalls.value) return false
                val mode = if (modeListener != null) audioMode
                else try { audioManager?.mode } catch (_: Exception) { null }
                return mode == android.media.AudioManager.MODE_IN_CALL || mode == android.media.AudioManager.MODE_IN_COMMUNICATION
            }
            while (alive && linkAlive.get()) {
                // A call on this phone is private, and it needs the microphone: while one is going on
                // (telephone, or a voice call in an app) the recording is stopped altogether, so the call
                // gets the microphone and nothing reaches the PC, which shows "in a call". With Android's
                // own notice (12 and newer) this is checked on every block, otherwise twice a second.
                // Afterwards recording starts again; a mute the user had set before stays.
                val clock = SystemClock.elapsedRealtime()
                if (modeListener != null || clock - callCheckedAt >= 500) {
                    callCheckedAt = clock
                    val calling = callGoingOn()
                    if (calling != inCall) {
                        inCall = calling
                        MicState.callPaused.value = calling
                        MicState.status.value = getString(if (calling) R.string.status_call_paused else R.string.status_streaming)
                        if (calling) {
                            try { recorder.stop() } catch (_: Exception) {}
                            channel.send(Frame.CALL, byteArrayOf(1))
                            MicState.level.value = 0f
                            MicState.levelRight.value = 0f
                        } else {
                            // Right after a call the phone may still be handing the microphone back:
                            // try for about a second before taking it as a failure.
                            for (attempt in 0 until 6) {
                                try { recorder.startRecording() } catch (_: Exception) {}
                                if (recorder.recordingState == AudioRecord.RECORDSTATE_RECORDING) break
                                pause(150)
                            }
                            channel.send(Frame.CALL, byteArrayOf(0))
                        }
                        refreshNotification()
                    }
                }
                if (inCall) {
                    if (clock - statusAt >= 30_000L) sendStatus(MicState.gain.value, clock)
                    pause(if (modeListener != null) 100 else 200)
                    continue
                }

                var read = 0
                while (read < chunk.size) {
                    val n = recorder.read(chunk, read, chunk.size - read)
                    if (n <= 0) break
                    read += n
                }
                if (read < chunk.size) {
                    // Some phones take the microphone away the moment a call starts: that is a pause, not
                    // the end of the connection.
                    if (callGoingOn()) {
                        callCheckedAt = 0L
                        continue
                    }
                    break
                }

                // Settings changed on the phone go to the PC, which applies them; so do profile commands.
                val fxVersion = MicState.fxVersion.value
                if (fxVersion != sentFx) {
                    sentFx = fxVersion
                    if (MicState.pcEffects.value) {
                        channel.send(Frame.AUDIO_SETTINGS, MicState.fxToJson().toByteArray(Charsets.UTF_8))
                    }
                }
                while (true) {
                    val command = MicState.fxCommands.poll() ?: break
                    if (MicState.pcEffects.value) channel.send(Frame.PROFILE, command)
                }

                val wantEffects = MicState.voiceProcessing.value
                if (wantEffects != effectsOn) {
                    effects.forEach { try { it.setEnabled(wantEffects) } catch (_: Exception) {} }
                    effectsOn = wantEffects
                }

                val muted = MicState.muted.value
                if (muted != sentMuted) {
                    channel.send(Frame.MUTE, byteArrayOf(if (muted) 1 else 0))
                    sentMuted = muted
                }
                val gain = MicState.gain.value
                val now = SystemClock.elapsedRealtime()
                if (gain != sentGain || MicState.netBitrate.value != sentBitrate || now - statusAt >= 30_000L) sendStatus(gain, now)
                if (gainUnsaved && now - gainSavedAt >= 2_000L) {
                    gainUnsaved = false
                    gainSavedAt = now
                    MicState.save(this)
                }
                followNetwork(now)
                if (muted || gain <= 0f) {
                    // Nothing is sent while muted: the PC plays silence, the phone saves battery and data.
                    if (MicState.level.value != 0f) MicState.level.value = 0f
                    if (MicState.levelRight.value != 0f) MicState.levelRight.value = 0f
                    continue
                }

                // Volume and effects. A connected PC applies the effects itself, and a current one the
                // volume too (in full precision, ahead of its limiter): the sound then leaves as recorded.
                // Otherwise the volume comes first here, so gate, compressor and limiter work on the level
                // that is sent.
                val pcEffects = MicState.pcEffects.value
                val pcGain = pcEffects && MicState.pcGain.value
                if (!pcGain) voiceEffects.process(chunk, read, gain, effects = !pcEffects)

                var peak = 0
                var peakRight = 0
                var i = 0
                while (i + 1 < read) {
                    val sample = (chunk[i + 1].toInt() shl 8) or (chunk[i].toInt() and 0xFF)
                    val magnitude = abs(sample)
                    if (channels == 2 && (i and 2) != 0) {
                        if (magnitude > peakRight) peakRight = magnitude // odd samples: right channel
                    } else if (magnitude > peak) peak = magnitude
                    i += 2
                }
                if (channels == 2) {
                    // A side counts as dead when it stays under 1/30 of the other for about two seconds.
                    val window = 2000 / blockMs
                    deadRight = if (peak > 600 && peakRight * 30 < peak) deadRight + 1 else 0
                    deadLeft = if (peakRight > 600 && peak * 30 < peakRight) deadLeft + 1 else 0
                    if (mirror == 0 && deadRight >= window) mirror = 1
                    if (mirror == 0 && deadLeft >= window) mirror = 2
                    // The quiet side has sound of its own again (the peaks are measured before copying):
                    // after a moment of that, back to real stereo.
                    val revived = (mirror == 1 && peakRight > 600 && peakRight * 30 >= peak) ||
                        (mirror == 2 && peak > 600 && peak * 30 >= peakRight)
                    revive = if (revived) revive + 1 else 0
                    if (mirror != 0 && revive >= 200 / blockMs) {
                        mirror = 0
                        revive = 0
                        deadLeft = 0
                        deadRight = 0
                    }
                    if (mirror != 0) {
                        var k = 0
                        while (k + 3 < read) {
                            if (mirror == 1) { chunk[k + 2] = chunk[k]; chunk[k + 3] = chunk[k + 1] }
                            else { chunk[k] = chunk[k + 2]; chunk[k + 1] = chunk[k + 3] }
                            k += 4
                        }
                        if (mirror == 1) peakRight = peak else peak = peakRight
                    }
                }
                if (peak > meterPeak) meterPeak = peak
                if (peakRight > meterPeakRight) meterPeakRight = peakRight
                if (++meterCount >= meterEvery) {
                    // With the volume applied on the PC, the meter still shows what the PC will make of it.
                    val shown = if (pcGain) gain else 1f
                    MicState.level.value = (meterPeak * shown / 32768f).coerceIn(0f, 1f)
                    MicState.levelRight.value = (meterPeakRight * shown / 32768f).coerceIn(0f, 1f)
                    meterPeak = 0
                    meterPeakRight = 0
                    meterCount = 0
                }

                if (encoder != null) {
                    encoder.encode(chunk, read, sendAudio)
                } else {
                    sendAudio(chunk, read)
                }
            }
        } finally {
            linkAlive.set(false)
            MicState.level.value = 0f
            MicState.levelRight.value = 0f
            MicState.stereoActive.value = false
            MicState.pcEffects.value = false
            MicState.pcGain.value = false
            MicState.netLossPercent.value = -1f
            MicState.netBitrate.value = 0
            if (inCall) {
                MicState.callPaused.value = false
                refreshNotification()
                MicState.status.value = getString(R.string.status_streaming) // the caller turns it into "waiting"
            }
            try { datagrams.socket?.close() } catch (_: Exception) {}
            if (gainUnsaved) { gainUnsaved = false; MicState.save(this) }
            effects.forEach { try { it.release() } catch (_: Exception) {} }
            try { recorder.stop() } catch (_: Exception) {}
            recorder.release()
        }
    }

    // ---------------------------------------------------------------- lifecycle

    /**
     * Stops everything: listeners, watchers, the current stream, Wi-Fi Direct and the locks, and answers a pending
     * question with no.
     */
    override fun onDestroy() {
        alive = false
        idleHandler.removeCallbacksAndMessages(null)
        bluetoothReceiver?.let { try { unregisterReceiver(it) } catch (_: Exception) {} }
        bluetoothReceiver = null
        synchronized(bluetoothWake) { bluetoothWake.notifyAll() }
        if (Build.VERSION.SDK_INT >= 31) {
            modeListener?.let { listener ->
                try {
                    (getSystemService(Context.AUDIO_SERVICE) as? android.media.AudioManager)?.removeOnModeChangedListener(listener)
                } catch (_: Exception) {
                }
            }
        }
        modeListener = null
        nsdListener?.let { listener ->
            try {
                (getSystemService(Context.NSD_SERVICE) as? android.net.nsd.NsdManager)?.unregisterService(listener)
            } catch (_: Exception) {
            }
        }
        nsdListener = null
        MicState.answerApproval(false)
        closeQuietly(tcpServer)
        closeQuietly(udpSocket)
        closeQuietly(btServer)
        synchronized(clientGuard) {
            closeQuietly(currentClient)
            currentClient = null
        }
        wifiDirect?.close()
        wifiDirect = null
        try { wakeLock?.release() } catch (_: Exception) {}
        try { multicastLock?.release() } catch (_: Exception) {}
        try { if (wifiLock?.isHeld == true) wifiLock?.release() } catch (_: Exception) {}
        try { if (wifiAwakeLock?.isHeld == true) wifiAwakeLock?.release() } catch (_: Exception) {}
        MicState.running.value = false
        MicState.client.value = null
        MicState.level.value = 0f
        MicState.bluetoothReady.value = false
        MicState.status.value = autoStopped ?: getString(R.string.status_stopped)
        MicTileService.refresh(this)
        super.onDestroy()
    }

    /** Closes, ignoring errors. */
    private fun closeQuietly(closeable: Closeable?) {
        try { closeable?.close() } catch (_: Exception) {}
    }

    /** A PendingIntent that sends [action] to this service (notification buttons). */
    private fun serviceIntent(action: String, requestCode: Int): PendingIntent = PendingIntent.getService(
        this, requestCode, Intent(this, MicService::class.java).setAction(action), PendingIntent.FLAG_IMMUTABLE
    )

    /**
     * The ongoing notification: "Allow this PC?" with the code and Allow/Deny while asking; otherwise the state
     * with Mute/Unmute and Stop.
     */
    private fun buildNotification(): Notification {
        val manager = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        manager.createNotificationChannel(
            NotificationChannel(CHANNEL_ID, getString(R.string.notif_channel), NotificationManager.IMPORTANCE_LOW)
        )
        val open = PendingIntent.getActivity(
            this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE
        )
        val paused = MicState.callPaused.value
        val muted = MicState.muted.value || paused
        val connected = MicState.client.value != null
        val asking = MicState.pendingApproval.value
        val builder = Notification.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_mic)
            .setContentIntent(open)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
        if (asking != null) {
            val code = MicState.pendingCode.value
            builder.setContentTitle(getString(R.string.approve_title))
                .setContentText(
                    if (code != null) getString(R.string.notif_approve_code, asking, code)
                    else getString(R.string.notif_approve, asking)
                )
                .addAction(Notification.Action.Builder(null, getString(R.string.allow), serviceIntent(ACTION_ALLOW, 3)).build())
                .addAction(Notification.Action.Builder(null, getString(R.string.deny), serviceIntent(ACTION_DENY, 4)).build())
        } else {
            // Shown in full on the lock screen too, so mute and unmute work without unlocking. (An approval
            // question stays private: allowing a PC must need the unlocked phone.)
            builder.setVisibility(Notification.VISIBILITY_PUBLIC)
            // What a PC hears is only said while one is connected; otherwise the phone is waiting for one.
            builder.setContentTitle(getString(
                    if (muted) R.string.notif_muted else if (connected) R.string.notif_running else R.string.notif_waiting
                ))
                .setContentText(getString(
                    when {
                        !connected -> if (MicState.muted.value) R.string.notif_waiting_muted_text else R.string.notif_waiting_text
                        paused -> R.string.status_call_paused
                        muted -> R.string.notif_muted_text
                        else -> R.string.notif_running_text
                    }
                ))
                // The button follows the switch itself, not the call: during a call it still says what a tap
                // does to the microphone afterwards ("Mute" stays "Mute", so a tap cannot leave it muted by surprise).
                .addAction(Notification.Action.Builder(
                    null, getString(if (MicState.muted.value) R.string.unmute else R.string.mute), serviceIntent(ACTION_TOGGLE_MUTE, 2)
                ).build())
                .addAction(Notification.Action.Builder(null, getString(R.string.stop), serviceIntent(ACTION_STOP, 1)).build())
        }
        return builder.build()
    }
}
