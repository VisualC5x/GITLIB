package com.gitdrop.app

import android.app.*
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.IBinder
import android.os.PowerManager
import android.graphics.Bitmap
import android.graphics.Canvas
import androidx.core.app.NotificationCompat

const val CH_DONE = "gd_done"
const val CH_PROG = "gd_progress"

fun ensureChannels(c: Context) {
    val nm = c.getSystemService(NotificationManager::class.java)
    nm.createNotificationChannel(NotificationChannel(CH_PROG, "Push progress", NotificationManager.IMPORTANCE_LOW))
    nm.createNotificationChannel(NotificationChannel(CH_DONE, "Push finished", NotificationManager.IMPORTANCE_HIGH))
}

/** Keeps the process alive while a push is running. Stops when the task is swiped away. */
class PushService : Service() {
    private var wl: PowerManager.WakeLock? = null

    override fun onBind(i: Intent?): IBinder? = null

    override fun onStartCommand(i: Intent?, flags: Int, startId: Int): Int {
        when (i?.action) {
            "STOP" -> {
                stopForeground(STOP_FOREGROUND_REMOVE)
                stopSelf()
                return START_NOT_STICKY
            }
            "CANCEL" -> {
                MainActivity.instance?.runJs("window.cancelPush&&window.cancelPush()")
                return START_NOT_STICKY
            }
        }
        ensureChannels(this)
        val title = i?.getStringExtra("title") ?: "GITLIB"
        val text = i?.getStringExtra("text") ?: "Pushing…"
        val pct = i?.getIntExtra("pct", -1) ?: -1

        val open = PendingIntent.getActivity(
            this, 0, Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP),
            PendingIntent.FLAG_IMMUTABLE
        )
        val cancel = PendingIntent.getService(
            this, 1, Intent(this, PushService::class.java).setAction("CANCEL"), PendingIntent.FLAG_IMMUTABLE
        )
        val b = NotificationCompat.Builder(this, CH_PROG)
            .setSmallIcon(R.drawable.ic_stat)
            .setLargeIcon(largeIcon(this))
            .setColor(0xFF8B949E.toInt())
            .setContentTitle(title)
            .setContentText(text)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setContentIntent(open)
            .addAction(0, "Cancel", cancel)
        if (pct in 0..100) b.setProgress(100, pct, false) else b.setProgress(0, 0, true)
        val n = b.build()

        if (Build.VERSION.SDK_INT >= 29) startForeground(1, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC)
        else startForeground(1, n)

        if (wl == null) {
            wl = getSystemService(PowerManager::class.java)
                .newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "gitlib:push").also { it.acquire(30 * 60 * 1000L) }
        }
        return START_NOT_STICKY
    }

    override fun onDestroy() {
        try { wl?.release() } catch (_: Exception) {}
        super.onDestroy()
    }
}

/** Gray 4-block logo shown big inside the notification. */
fun largeIcon(c: Context): Bitmap? = try {
    val d = androidx.core.content.ContextCompat.getDrawable(c, R.drawable.ic_notif_large)!!
    val b = Bitmap.createBitmap(192, 192, Bitmap.Config.ARGB_8888)
    val cv = Canvas(b); d.setBounds(0, 0, 192, 192); d.draw(cv); b
} catch (e: Exception) { null }
