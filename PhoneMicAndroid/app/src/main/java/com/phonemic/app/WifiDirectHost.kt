// PhoneMic for Android - Wi-Fi Direct: the phone makes its own network for the PC to join.

package com.phonemic.app

import android.annotation.SuppressLint
import android.content.Context
import android.net.wifi.p2p.WifiP2pManager
import android.os.Handler
import android.os.Looper

/**
 * Makes the phone a Wi-Fi Direct group owner. The PC joins the group like a normal
 * Wi-Fi network (name + password shown in the app) and then reaches the phone at 192.168.49.1.
 */
@SuppressLint("MissingPermission")
class WifiDirectHost(private val context: Context) {
    /** Android's Wi-Fi Direct service; null on phones without it. */
    private val manager = context.getSystemService(Context.WIFI_P2P_SERVICE) as? WifiP2pManager
    /** The connection to that service, with callbacks on the main thread. */
    private val channel = manager?.initialize(context, Looper.getMainLooper(), null)
    /** For the delayed retries of [pollGroupInfo]. */
    private val handler = Handler(Looper.getMainLooper())
    /** True from [start] to [stop]: callbacks that arrive after a stop are ignored. */
    private var active = false

    /** Starts the group: removes any group left over (from this or another app), then creates a new one. Progress and errors show in MicState.wifiDirectStatus. */
    fun start() {
        val m = manager
        val c = channel
        if (m == null || c == null) {
            MicState.wifiDirectStatus.value = context.getString(R.string.wfd_unsupported)
            return
        }
        active = true
        MicState.wifiDirectStatus.value = context.getString(R.string.wfd_creating)
        // Remove any stale group first, then create a fresh one.
        try {
            m.removeGroup(c, object : WifiP2pManager.ActionListener {
                override fun onSuccess() = create()
                override fun onFailure(reason: Int) = create()
            })
        } catch (e: SecurityException) {
            denied()
        }
    }

    /** The "nearby devices" (or location) permission was refused: say so instead of crashing. */
    private fun denied() {
        active = false
        MicState.wifiDirectStatus.value = context.getString(R.string.wfd_failed)
    }

    /** Ends the group and gives the Wi-Fi Direct channel back. The object cannot be used afterwards. */
    fun close() {
        stop()
        if (android.os.Build.VERSION.SDK_INT >= 27) {
            try { channel?.close() } catch (_: Exception) {}
        }
    }

    /** Creates the group with this phone as owner, then waits for its name and password. */
    private fun create() {
        val m = manager ?: return
        val c = channel ?: return
        if (!active) return
        try {
            m.createGroup(c, object : WifiP2pManager.ActionListener {
                override fun onSuccess() = pollGroupInfo(0)
                override fun onFailure(reason: Int) {
                    MicState.wifiDirectStatus.value = context.getString(
                        if (reason == WifiP2pManager.P2P_UNSUPPORTED) R.string.wfd_unsupported else R.string.wfd_failed
                    )
                }
            })
        } catch (e: SecurityException) {
            denied()
        }
    }

    /** Reads the group's name and password into MicState.wifiDirectGroup. Right after creation Android may not have them yet: retried every 0.5 s, up to 10 times. */
    private fun pollGroupInfo(attempt: Int) {
        val m = manager ?: return
        val c = channel ?: return
        if (!active) return
        try {
            m.requestGroupInfo(c) { group ->
                val name = group?.networkName
                val pass = group?.passphrase
                if (!active) return@requestGroupInfo
                if (name != null && pass != null) {
                    MicState.wifiDirectGroup.value = name to pass
                    MicState.wifiDirectStatus.value = context.getString(R.string.wfd_up)
                } else if (attempt < 10) {
                    handler.postDelayed({ pollGroupInfo(attempt + 1) }, 500)
                } else {
                    MicState.wifiDirectStatus.value = context.getString(R.string.wfd_no_details)
                }
            }
        } catch (e: SecurityException) {
            MicState.wifiDirectStatus.value = context.getString(R.string.wfd_failed)
        }
    }

    /** Removes the group and clears what the app shows about it. The object can be started again. */
    fun stop() {
        active = false
        handler.removeCallbacksAndMessages(null)
        val m = manager
        val c = channel
        if (m != null && c != null) {
            try { m.removeGroup(c, null) } catch (_: Exception) {}
        }
        MicState.wifiDirectGroup.value = null
        MicState.wifiDirectStatus.value = null
    }
}
