// PhoneMic for Android - the Quick Settings tile (mute switch while running, opens the app otherwise).

package com.phonemic.app

import android.app.PendingIntent
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.os.Build
import android.service.quicksettings.Tile
import android.service.quicksettings.TileService

/**
 * Quick Settings tile. While PhoneMic is running it toggles mute; while it is stopped it opens the app
 * (Android does not let a tile start microphone capture in the background).
 */
class MicTileService : TileService() {

    companion object {
        /** Asks Android to redraw the tile (it calls onStartListening). Called whenever running or mute changes. */
        fun refresh(context: Context) {
            try {
                TileService.requestListeningState(context, ComponentName(context, MicTileService::class.java))
            } catch (_: Exception) {
            }
        }
    }

    /** The tile has become visible: show the current state. */
    override fun onStartListening() = render()

    /**
     * Running: toggle mute through the service, during a call too, like the app's switch, the volume keys and
     * the notification (the subtitle then shows both). Stopped: open the app, which starts capture.
     */
    override fun onClick() {
        if (MicState.running.value) {
            try {
                startService(Intent(this, MicService::class.java).setAction(MicService.ACTION_TOGGLE_MUTE))
            } catch (_: Exception) {
                render() // the service stopped at this very moment
                return
            }
            // The service flips the state; show the expected result immediately.
            render(mutedOverride = !MicState.muted.value)
        } else {
            val open = Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            if (Build.VERSION.SDK_INT >= 34) {
                startActivityAndCollapse(
                    PendingIntent.getActivity(this, 0, open, PendingIntent.FLAG_IMMUTABLE)
                )
            } else {
                @Suppress("DEPRECATION", "StartActivityAndCollapseDeprecated")
                startActivityAndCollapse(open)
            }
        }
    }

    /**
     * Shows the state: active while running and not muted, with a subtitle (Off, Waiting for the PC, Live,
     * Muted, In a call, In a call · muted) from Android 10. [mutedOverride] shows the result of a tap before the
     * service has applied it.
     */
    private fun render(mutedOverride: Boolean? = null) {
        val tile = qsTile ?: return
        val running = MicState.running.value
        // Held back during a phone call counts as muted here, whatever the switch says.
        val muted = (mutedOverride ?: MicState.muted.value) || MicState.callPaused.value
        tile.state = if (running && !muted) Tile.STATE_ACTIVE else Tile.STATE_INACTIVE
        tile.label = "PhoneMic"
        if (Build.VERSION.SDK_INT >= 29) {
            tile.subtitle = when {
                !running -> getString(R.string.tile_off)
                MicState.callPaused.value ->
                    getString(if (mutedOverride ?: MicState.muted.value) R.string.tile_call_muted else R.string.tile_call)
                muted -> getString(R.string.tile_muted)
                MicState.client.value == null -> getString(R.string.tile_waiting) // running, but no PC hears it yet
                else -> getString(R.string.tile_live)
            }
        }
        tile.updateTile()
    }
}
