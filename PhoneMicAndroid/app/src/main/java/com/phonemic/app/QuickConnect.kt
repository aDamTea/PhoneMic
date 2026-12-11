// PhoneMic for Android - quick connect: reads the PC's QR code and announces the phone to it.

package com.phonemic.app

import android.content.Context
import android.net.Uri
import android.os.Build
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import kotlin.concurrent.thread

/**
 * Quick connect by QR code. The PC shows a code with its addresses, a port and a one-time token
 * (`phonemic://pc?h=192.168.0.5,10.0.0.2&p=51234&t=…`); the phone scans it - with its own scanner or the
 * camera app - and announces itself there in one small datagram. The PC then connects as usual (pairing and
 * approval included). Unlike searching, this works on networks that drop broadcasts and multicast.
 */
object QuickConnect {
    /** What a code holds: up to four PC addresses (IPv4), the UDP port the PC listens on and its one-time token. */
    data class Target(val hosts: List<String>, val port: Int, val token: String)

    /** Reads a scanned code; null for anything that is not a PhoneMic quick-connect code. */
    fun parse(text: String): Target? = try {
        val uri = Uri.parse(text.trim())
        if (uri.scheme != "phonemic" || uri.host != "pc") null
        else {
            val hosts = (uri.getQueryParameter("h") ?: "").split(',').map { it.trim() }
                .filter { it.isNotEmpty() && it.all { c -> c.isDigit() || c == '.' } }
            val port = uri.getQueryParameter("p")?.toIntOrNull() ?: 0
            val token = uri.getQueryParameter("t") ?: ""
            if (hosts.isEmpty() || port !in 1..65535 || token.isEmpty() || !token.all { it.isLetterOrDigit() }) null
            else Target(hosts.take(4), port, token)
        }
    } catch (_: Exception) {
        null
    }

    /**
     * Announces this phone to the PC from the code, after the service has started listening: a few rounds
     * to every address in the code until the PC answers. The result shows as the app's status.
     */
    fun announce(context: Context, target: Target) {
        val app = context.applicationContext
        thread(name = "pm-announce", isDaemon = true) {
            // The PC connects right after the announcement, so the phone must be listening by then.
            var waited = 0
            while (!MicState.running.value && waited < 5000) {
                Thread.sleep(100)
                waited += 100
            }
            Thread.sleep(300)
            // Said again here: a service that has just started replaces the status with "waiting".
            if (MicState.client.value == null) MicState.status.value = app.getString(R.string.qr_announcing)
            val message = "PHONEMIC_ANNOUNCE:${target.token}:${MicState.port.value}:${MicState.phoneId.value}:${Build.MODEL}"
                .toByteArray(Charsets.UTF_8)
            val expected = "PHONEMIC_ANNOUNCED:${target.token}"
            var answered = false
            try {
                DatagramSocket().use { socket ->
                    socket.soTimeout = 300
                    val buffer = ByteArray(128)
                    for (round in 0 until 10) {
                        for (host in target.hosts) {
                            try {
                                socket.send(DatagramPacket(message, message.size, InetAddress.getByName(host), target.port))
                            } catch (_: Exception) {
                                // That address is not reachable from here (another network of the PC).
                            }
                        }
                        try {
                            val reply = DatagramPacket(buffer, buffer.size)
                            socket.receive(reply)
                            if (String(reply.data, 0, reply.length, Charsets.UTF_8) == expected) {
                                answered = true
                                break
                            }
                        } catch (_: java.net.SocketTimeoutException) {
                        }
                    }
                }
            } catch (_: Exception) {
            }
            if (MicState.client.value == null) {
                MicState.status.value = app.getString(if (answered) R.string.qr_answered else R.string.qr_no_answer)
            }
        }
    }
}
