// PhoneMic for Android - the list of microphones the user can choose from.

package com.phonemic.app

import android.content.Context
import android.media.AudioDeviceInfo
import android.media.AudioManager
import android.os.Build

/** A microphone the user can pick: [key] is what the settings keep (device type and address), [label] what the list shows. */
data class MicOption(val key: String, val label: String)

/** Lists the microphones the phone offers (built-in ones, wired headset, USB). */
object MicDevices {

    /** The device's address (tells apart the built-in microphones: bottom, back, top); empty before Android 9. */
    private fun address(device: AudioDeviceInfo): String =
        if (Build.VERSION.SDK_INT >= 28) device.address ?: "" else ""

    /** The key kept in the settings: "type:address". Device ids change between boots, these do not. */
    private fun key(device: AudioDeviceInfo) = "${device.type}:${address(device)}"

    /** Every input device Android reports right now; empty if the audio service fails. */
    private fun inputs(context: Context): Array<AudioDeviceInfo> = try {
        (context.getSystemService(Context.AUDIO_SERVICE) as AudioManager)
            .getDevices(AudioManager.GET_DEVICES_INPUTS)
    } catch (_: Exception) {
        emptyArray()
    }

    /** The microphones to offer, named for the user: built-in ones (with their position), wired headset and USB (with the product name). Other inputs (Bluetooth, telephony, ...) are left out. */
    fun list(context: Context): List<MicOption> = inputs(context).mapNotNull { device ->
        val base = when (device.type) {
            AudioDeviceInfo.TYPE_BUILTIN_MIC -> context.getString(R.string.mic_phone)
            AudioDeviceInfo.TYPE_WIRED_HEADSET -> context.getString(R.string.mic_wired)
            AudioDeviceInfo.TYPE_USB_DEVICE, AudioDeviceInfo.TYPE_USB_HEADSET -> context.getString(R.string.mic_usb)
            else -> return@mapNotNull null
        }
        val address = address(device)
        val detail = when {
            device.type == AudioDeviceInfo.TYPE_BUILTIN_MIC && address.isNotBlank() -> " ($address)"
            device.type != AudioDeviceInfo.TYPE_BUILTIN_MIC && !device.productName.isNullOrBlank() ->
                " (${device.productName})"
            else -> ""
        }
        MicOption(key(device), base + detail)
    }.distinctBy { it.key }

    /** The device for a saved key, or null for "default" (empty key) or a microphone that is no longer there. */
    fun find(context: Context, key: String): AudioDeviceInfo? =
        if (key.isEmpty()) null else inputs(context).firstOrNull { key(it) == key }
}
