package com.pulsebridge.android.util

import android.os.Build
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.TimeZone

class DiagnosticLogBuffer(private val maxEntries: Int = 1200) {
    private val entries = ArrayDeque<String>(maxEntries)
    private val lock = Any()
    private val timeFormat = SimpleDateFormat("yyyy-MM-dd HH:mm:ss.SSS'Z'", Locale.US).apply {
        timeZone = TimeZone.getTimeZone("UTC")
    }

    @Volatile
    var enabled: Boolean = false

    fun log(category: String, message: String) {
        if (!enabled) return
        synchronized(lock) {
            val stamp = timeFormat.format(Date())
            val formatted = "$stamp [$category] $message"
            if (entries.size >= maxEntries) entries.removeFirst()
            entries.addLast(formatted)
        }
    }

    fun exportText(): String {
        val sb = StringBuilder()
        sb.appendLine("# PulseBridge Android Receiver Diagnostic Log")
        sb.appendLine("# Device: ${Build.MANUFACTURER} ${Build.MODEL} (Android ${Build.VERSION.RELEASE}, API ${Build.VERSION.SDK_INT})")
        sb.appendLine("# Note: Audio sample data is never recorded in diagnostic logs.")
        sb.appendLine()
        synchronized(lock) {
            for (line in entries) {
                sb.appendLine(line)
            }
        }
        return sb.toString()
    }
}
