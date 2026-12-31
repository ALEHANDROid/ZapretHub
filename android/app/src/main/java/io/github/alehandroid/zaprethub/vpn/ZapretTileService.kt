package io.github.alehandroid.zaprethub.vpn

import android.app.PendingIntent
import android.content.Intent
import android.net.VpnService
import android.os.Build
import android.service.quicksettings.Tile
import android.service.quicksettings.TileService
import androidx.core.content.ContextCompat
import io.github.alehandroid.zaprethub.R
import io.github.alehandroid.zaprethub.ui.MainActivity

class ZapretTileService : TileService() {

    override fun onStartListening() {
        super.onStartListening()
        refreshTile()
    }

    override fun onClick() {
        super.onClick()
        val running = ZapretVpnService.status.value.state == VpnRunState.RUNNING ||
            ZapretVpnService.status.value.state == VpnRunState.STARTING

        if (running) {
            val stopIntent = Intent(this, ZapretVpnService::class.java).apply {
                action = ZapretVpnService.ACTION_STOP
            }
            startService(stopIntent)
            qsTile?.state = Tile.STATE_INACTIVE
            qsTile?.subtitle = getString(R.string.tile_off)
            qsTile?.updateTile()
            return
        }

        val prepare = VpnService.prepare(this)
        if (prepare != null) {
            val open = Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
                val pi = PendingIntent.getActivity(this, 0, open, PendingIntent.FLAG_IMMUTABLE)
                startActivityAndCollapse(pi)
            } else {
                openBeforeAndroid14(open)
            }
            return
        }

        val startIntent = Intent(this, ZapretVpnService::class.java).apply {
            action = ZapretVpnService.ACTION_START
        }
        try {
            ContextCompat.startForegroundService(this, startIntent)
            qsTile?.subtitle = "Подключение…"
            qsTile?.updateTile()
        } catch (e: RuntimeException) {
            StartupReport(this).record("tile start rejected", e)
            refreshTile()
        }
    }

    // The PendingIntent overload is unavailable on API 29–33.
    @android.annotation.SuppressLint("StartActivityAndCollapseDeprecated")
    @Suppress("DEPRECATION")
    private fun openBeforeAndroid14(intent: Intent) {
        startActivityAndCollapse(intent)
    }

    private fun refreshTile() {
        val tile = qsTile ?: return
        when (ZapretVpnService.status.value.state) {
            VpnRunState.RUNNING -> {
                tile.state = Tile.STATE_ACTIVE
                tile.subtitle = getString(R.string.tile_on)
            }
            VpnRunState.STARTING -> {
                tile.state = Tile.STATE_ACTIVE
                tile.subtitle = "..."
            }
            else -> {
                tile.state = Tile.STATE_INACTIVE
                tile.subtitle = getString(R.string.tile_off)
            }
        }
        tile.updateTile()
    }
}
