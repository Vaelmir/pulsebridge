package com.pulsebridge.android.audio

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.net.wifi.WifiManager
import android.os.Build
import android.os.IBinder
import android.os.PowerManager
import androidx.core.app.NotificationCompat
import com.pulsebridge.android.MainActivity

class AudioReceiverService : Service() {
    companion object {
        const val CHANNEL_ID = "pulsebridge_playback"
        const val NOTIFICATION_ID = 39200
        const val ACTION_CONNECT_UDP = "com.pulsebridge.android.CONNECT_UDP"
        const val ACTION_CONNECT_USB = "com.pulsebridge.android.CONNECT_USB"
        const val ACTION_DISCONNECT = "com.pulsebridge.android.DISCONNECT"
        const val EXTRA_HOST_IP = "host_ip"
        const val EXTRA_PORT = "port"

        fun startUdp(context: Context, hostIp: String, port: Int) {
            val intent = Intent(context, AudioReceiverService::class.java).apply {
                action = ACTION_CONNECT_UDP
                putExtra(EXTRA_HOST_IP, hostIp)
                putExtra(EXTRA_PORT, port)
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                context.startForegroundService(intent)
            } else {
                context.startService(intent)
            }
        }

        fun startUsb(context: Context) {
            val intent = Intent(context, AudioReceiverService::class.java).apply {
                action = ACTION_CONNECT_USB
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                context.startForegroundService(intent)
            } else {
                context.startService(intent)
            }
        }

        fun stopStreaming(context: Context) {
            val intent = Intent(context, AudioReceiverService::class.java).apply {
                action = ACTION_DISCONNECT
            }
            context.startService(intent)
        }
    }

    private var wakeLock: PowerManager.WakeLock? = null
    private var wifiLock: WifiManager.WifiLock? = null

    override fun onCreate() {
        super.onCreate()
        AudioEngineHolder.ensureInitialized(this)
        createNotificationChannel()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_CONNECT_UDP -> {
                val hostIp = intent.getStringExtra(EXTRA_HOST_IP).orEmpty()
                val port = intent.getIntExtra(EXTRA_PORT, 39200)
                if (hostIp.isNotBlank()) {
                    startForeground(NOTIFICATION_ID, buildNotification("Connecting to $hostIp"))
                    acquireLocks()
                    AudioEngineHolder.networkEngine.connectUdp(hostIp, port)
                }
            }
            ACTION_CONNECT_USB -> {
                startForeground(NOTIFICATION_ID, buildNotification("Connecting via USB ADB"))
                acquireLocks()
                AudioEngineHolder.networkEngine.connectUsbAdb()
            }
            ACTION_DISCONNECT -> {
                AudioEngineHolder.networkEngine.disconnect()
                releaseLocks()
                stopForeground(STOP_FOREGROUND_REMOVE)
                stopSelf()
            }
        }
        return START_NOT_STICKY
    }

    override fun onDestroy() {
        AudioEngineHolder.networkEngine.disconnect()
        releaseLocks()
        super.onDestroy()
    }

    override fun onBind(intent: Intent?): IBinder? = null

    private fun acquireLocks() {
        if (wakeLock == null) {
            val pm = getSystemService(Context.POWER_SERVICE) as PowerManager
            wakeLock = pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "PulseBridge::AudioReceiver").apply {
                setReferenceCounted(false)
                acquire()
            }
        }
        if (wifiLock == null) {
            val wm = applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
            val mode = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                WifiManager.WIFI_MODE_FULL_LOW_LATENCY
            } else {
                @Suppress("DEPRECATION")
                WifiManager.WIFI_MODE_FULL_HIGH_PERF
            }
            wifiLock = wm?.createWifiLock(mode, "PulseBridge::LowLatencyWifi")?.apply {
                setReferenceCounted(false)
                acquire()
            }
        }
    }

    private fun releaseLocks() {
        try { wakeLock?.release() } catch (_: Throwable) {}
        try { wifiLock?.release() } catch (_: Throwable) {}
        wakeLock = null
        wifiLock = null
    }

    private fun createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val channel = NotificationChannel(
                CHANNEL_ID,
                "PulseBridge Audio Playback",
                NotificationManager.IMPORTANCE_LOW
            ).apply {
                description = "Keeps low-latency desktop audio playback active when the screen is off."
            }
            val nm = getSystemService(NotificationManager::class.java)
            nm.createNotificationChannel(channel)
        }
    }

    private fun buildNotification(statusText: String): Notification {
        val openIntent = PendingIntent.getActivity(
            this,
            0,
            Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )
        val stopIntent = PendingIntent.getService(
            this,
            1,
            Intent(this, AudioReceiverService::class.java).apply { action = ACTION_DISCONNECT },
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )

        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(android.R.drawable.ic_media_play)
            .setContentTitle("PulseBridge Audio Receiver")
            .setContentText(statusText)
            .setOngoing(true)
            .setContentIntent(openIntent)
            .addAction(android.R.drawable.ic_media_pause, "Disconnect", stopIntent)
            .build()
    }
}
