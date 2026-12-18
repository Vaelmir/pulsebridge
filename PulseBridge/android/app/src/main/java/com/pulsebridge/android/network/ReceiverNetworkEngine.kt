package com.pulsebridge.android.network

import android.content.Context
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Process
import com.pulsebridge.android.audio.AdaptiveJitterBuffer
import com.pulsebridge.android.audio.LowLatencyAudioPlayer
import com.pulsebridge.android.protocol.DiscoveredHost
import com.pulsebridge.android.protocol.MutablePacketHeader
import com.pulsebridge.android.protocol.PacketCodec
import com.pulsebridge.android.protocol.PacketFlags
import com.pulsebridge.android.protocol.PacketType
import com.pulsebridge.android.protocol.ProtocolConstants
import com.pulsebridge.android.util.DiagnosticLogBuffer
import java.io.DataInputStream
import java.io.DataOutputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.NetworkInterface
import java.net.Socket
import java.net.SocketTimeoutException
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

enum class TransportMode {
    WIFI_UDP,
    USB_ADB
}

enum class ConnectionState {
    DISCONNECTED,
    CONNECTING,
    CONNECTED,
    RECONNECTING,
    ERROR
}

data class NetworkMetricsSnapshot(
    val connectionState: ConnectionState,
    val transportMode: TransportMode,
    val activePcName: String?,
    val remoteAddress: String?,
    val rttMicros: Int,
    val clockOffsetNs: Long,
    val sampleRate: Int,
    val channels: Int,
    val testToneDetected: Boolean,
    val statusMessage: String
)

/**
 * Handles local-network discovery, UDP audio/control transport, optional USB ADB reverse TCP transport,
 * clock synchronization (RTT & offset), and automatic reconnection.
 */
class ReceiverNetworkEngine(
    private val context: Context,
    private val jitterBuffer: AdaptiveJitterBuffer,
    private val audioPlayer: LowLatencyAudioPlayer,
    private val logger: DiagnosticLogBuffer,
    private val onStateChanged: (NetworkMetricsSnapshot) -> Unit
) {
    private val active = AtomicBoolean(false)
    private val manualDisconnect = AtomicBoolean(false)
    private val clockOffsetNs = AtomicLong(0L)

    @Volatile
    private var currentState: ConnectionState = ConnectionState.DISCONNECTED

    @Volatile
    private var currentTransport: TransportMode = TransportMode.WIFI_UDP

    @Volatile
    private var activeSessionId: UUID? = null

    @Volatile
    private var activePcName: String? = null

    @Volatile
    private var targetHostIp: String = ""

    @Volatile
    private var targetPort: Int = ProtocolConstants.DEFAULT_UDP_PORT

    @Volatile
    private var latestRttMicros: Int = 0

    @Volatile
    private var activeSampleRate: Int = ProtocolConstants.PRIMARY_SAMPLE_RATE

    @Volatile
    private var activeChannels: Int = ProtocolConstants.PRIMARY_CHANNELS

    @Volatile
    private var testToneActive: Boolean = false

    @Volatile
    private var statusMessage: String = "Disconnected"

    private var workerThread: Thread? = null
    private var heartbeatThread: Thread? = null
    private var udpSocket: DatagramSocket? = null
    private var usbSocket: Socket? = null

    init {
        audioPlayer.setClockOffsetProvider { clockOffsetNs.get() }
    }

    fun scanForSenders(timeoutMs: Int = 1400): List<DiscoveredHost> {
        val found = LinkedHashMap<String, DiscoveredHost>()
        val wifiManager = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
        val multicastLock = wifiManager?.createMulticastLock("PulseBridgeDiscovery")?.apply {
            setReferenceCounted(false)
            acquire()
        }

        var sock: DatagramSocket? = null
        try {
            sock = DatagramSocket()
            sock.broadcast = true
            sock.soTimeout = 250

            val probe = PacketCodec.buildDiscoverRequest(
                sock.localPort,
                "${Build.MANUFACTURER} ${Build.MODEL}"
            )

            val broadcastTargets = collectBroadcastAddresses()
            for (addr in broadcastTargets) {
                try {
                    sock.send(DatagramPacket(probe, probe.size, addr, ProtocolConstants.DEFAULT_UDP_PORT))
                } catch (_: Throwable) {
                }
            }

            val rx = ByteArray(1024)
            val rxPacket = DatagramPacket(rx, rx.size)
            val header = MutablePacketHeader()
            val deadline = System.currentTimeMillis() + timeoutMs

            while (System.currentTimeMillis() < deadline) {
                try {
                    sock.receive(rxPacket)
                    if (PacketCodec.tryReadHeader(rx, rxPacket.length, header) &&
                        header.packetType == PacketType.DISCOVER_RESPONSE
                    ) {
                        val ip = rxPacket.address.hostAddress ?: continue
                        val host = PacketCodec.tryReadDiscoverResponse(rx, rxPacket.length, ip)
                        if (host != null) {
                            found[ip] = host
                        }
                    }
                } catch (_: SocketTimeoutException) {
                    // Continue polling until deadline
                }
            }
            logger.log("Discovery", "Scan complete: found ${found.size} PulseBridge sender(s)")
        } catch (t: Throwable) {
            logger.log("Discovery", "Discovery scan error: ${t.message}")
        } finally {
            try { sock?.close() } catch (_: Throwable) {}
            try { multicastLock?.release() } catch (_: Throwable) {}
        }

        return found.values.toList()
    }

    fun connectUdp(hostIp: String, port: Int = ProtocolConstants.DEFAULT_UDP_PORT) {
        disconnect()
        targetHostIp = hostIp.trim()
        targetPort = port
        currentTransport = TransportMode.WIFI_UDP
        manualDisconnect.set(false)
        active.set(true)
        jitterBuffer.setAutoFloorMs(20)
        jitterBuffer.reset()
        publishState(ConnectionState.CONNECTING, "Connecting to $targetHostIp:$targetPort...")

        workerThread = Thread({ runUdpSessionLoop() }, "PulseBridge-UDP-Rx").apply {
            isDaemon = true
            start()
        }
    }

    fun connectUsbAdb(port: Int = ProtocolConstants.DEFAULT_USB_TCP_PORT) {
        disconnect()
        targetHostIp = "127.0.0.1"
        targetPort = port
        currentTransport = TransportMode.USB_ADB
        manualDisconnect.set(false)
        active.set(true)
        jitterBuffer.setAutoFloorMs(10)
        jitterBuffer.reset()
        publishState(ConnectionState.CONNECTING, "Connecting via USB ADB reverse...")

        workerThread = Thread({ runUsbSessionLoop() }, "PulseBridge-USB-Rx").apply {
            isDaemon = true
            start()
        }
    }

    fun disconnect() {
        manualDisconnect.set(true)
        if (!active.getAndSet(false)) {
            audioPlayer.stop()
            publishState(ConnectionState.DISCONNECTED, "Disconnected")
            return
        }

        sendDisconnectNotice()
        closeSockets()

        try { heartbeatThread?.join(600) } catch (_: InterruptedException) {}
        try { workerThread?.join(800) } catch (_: InterruptedException) {}
        heartbeatThread = null
        workerThread = null

        audioPlayer.stop()
        activeSessionId = null
        activePcName = null
        latestRttMicros = 0
        testToneActive = false
        publishState(ConnectionState.DISCONNECTED, "Disconnected")
        logger.log("Network", "Session disconnected")
    }

private fun runUdpSessionLoop() {
        // Arrival timestamps feed the RFC 3550 jitter estimate; keep this reader
        // schedulable so CPU/audio scheduling does not inflate the reported jitter.
        Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO)
        val rxBuf = ByteArray(2048)
        val rxPacket = DatagramPacket(rxBuf, rxBuf.size)
        val header = MutablePacketHeader()

        while (active.get() && !manualDisconnect.get()) {
            try {
                val targetAddr = InetAddress.getByName(targetHostIp)
                val sock = DatagramSocket()
                sock.receiveBufferSize = 131_072
                sock.soTimeout = 1000
                udpSocket = sock

                val handshakeDone = performUdpHandshake(sock, targetAddr, targetPort, rxBuf, rxPacket, header)
                if (!handshakeDone) {
                    closeSockets()
                    if (!active.get() || manualDisconnect.get()) break
                    publishState(ConnectionState.RECONNECTING, "Waiting for $targetHostIp...")
                    Thread.sleep(1500)
                    continue
                }

                audioPlayer.start(activeSampleRate)
                startUdpHeartbeatLoop(sock, targetAddr, targetPort)

                var lastServerContactMs = System.currentTimeMillis()
                while (active.get() && !manualDisconnect.get()) {
                    try {
                        sock.receive(rxPacket)
                        val arrivalNs = System.nanoTime()
                        val len = rxPacket.length
                        if (!PacketCodec.tryReadHeader(rxBuf, len, header)) continue

                        val sid = activeSessionId ?: continue
                        if (!header.matchesSession(sid)) continue
                        lastServerContactMs = System.currentTimeMillis()

                        when (header.packetType) {
                            PacketType.AUDIO_DATA -> {
                                val expectedBytes = header.expectedAudioPayloadBytes()
                                val availableBytes = len - ProtocolConstants.HEADER_SIZE
                                if (expectedBytes > 0 && availableBytes >= expectedBytes) {
                                    jitterBuffer.offerPacket(
                                        sequence = header.sequenceNumber,
                                        captureTimestampNs = header.captureTimestampNs,
                                        arrivalNs = arrivalNs,
                                        src = rxBuf,
                                        srcOffset = ProtocolConstants.HEADER_SIZE,
                                        payloadLength = expectedBytes
                                    )
                                    val isTone = (header.flags and PacketFlags.TEST_TONE) != 0
                                    if (isTone != testToneActive) {
                                        testToneActive = isTone
                                        publishState(ConnectionState.CONNECTED, statusMessage)
                                    }
                                }
                            }
                            PacketType.HEARTBEAT_RESPONSE -> {
                                val hb = PacketCodec.tryReadHeartbeatResponse(rxBuf, len)
                                if (hb != null) {
                                    updateClockMetrics(hb.echoedClientSendNs, hb.serverReceiveNs, hb.serverSendNs, arrivalNs)
                                }
                            }
                            PacketType.DISCONNECT -> {
                                logger.log("Network", "Sender closed session")
                                break
                            }
                            else -> {}
                        }
                    } catch (_: SocketTimeoutException) {
                        if (System.currentTimeMillis() - lastServerContactMs > 6000L) {
                            logger.log("Network", "Heartbeat/stream timeout (6s); attempting reconnect")
                            break
                        }
                    }
                }
            } catch (t: Throwable) {
                logger.log("Network", "UDP session error: ${t.message}")
            } finally {
                closeSockets()
                try { heartbeatThread?.join(400) } catch (_: InterruptedException) {}
                heartbeatThread = null
            }

            if (active.get() && !manualDisconnect.get()) {
                activeSessionId = null
                publishState(ConnectionState.RECONNECTING, "Reconnecting to $targetHostIp...")
                try { Thread.sleep(1000) } catch (_: InterruptedException) { break }
            }
        }
    }

    private fun performUdpHandshake(
        sock: DatagramSocket,
        targetAddr: InetAddress,
        port: Int,
        rxBuf: ByteArray,
        rxPacket: DatagramPacket,
        header: MutablePacketHeader
    ): Boolean {
        val req = PacketCodec.buildConnectRequest(
            listenPort = sock.localPort,
            preferredSampleRate = ProtocolConstants.PRIMARY_SAMPLE_RATE,
            preferredChannels = ProtocolConstants.PRIMARY_CHANNELS,
            deviceName = "${Build.MANUFACTURER} ${Build.MODEL}"
        )

        repeat(3) {
            if (!active.get() || manualDisconnect.get()) return false
            sock.send(DatagramPacket(req, req.size, targetAddr, port))
            val deadline = System.currentTimeMillis() + 900
            while (System.currentTimeMillis() < deadline && active.get()) {
                try {
                    sock.receive(rxPacket)
                    if (!PacketCodec.tryReadHeader(rxBuf, rxPacket.length, header)) continue
                    when (header.packetType) {
                        PacketType.CONNECT_ACCEPTED -> {
                            val accepted = PacketCodec.tryReadConnectAccepted(rxBuf, rxPacket.length, header)
                            if (accepted != null) {
                                activeSessionId = accepted.sessionId
                                activePcName = accepted.machineName
                                activeSampleRate = accepted.sampleRate
                                activeChannels = accepted.channels
                                logger.log("Network", "Connected to ${accepted.machineName} (${accepted.sampleRate}Hz/${accepted.channels}ch)")
                                publishState(ConnectionState.CONNECTED, "Streaming from ${accepted.machineName}")
                                return true
                            }
                        }
                        PacketType.CONNECT_REJECTED -> {
                            val msg = PacketCodec.tryReadConnectRejected(rxBuf, rxPacket.length) ?: "Rejected"
                            logger.log("Network", "Connection rejected: $msg")
                            publishState(ConnectionState.ERROR, msg)
                            return false
                        }
                        else -> {}
                    }
                } catch (_: SocketTimeoutException) {
                }
            }
        }
        return false
    }

    private fun startUdpHeartbeatLoop(sock: DatagramSocket, targetAddr: InetAddress, port: Int) {
        heartbeatThread = Thread({
            val hbBuf = ByteArray(ProtocolConstants.HEADER_SIZE + 24)
            val statsBuf = ByteArray(ProtocolConstants.HEADER_SIZE + 28)
            var seq = 0L

            while (active.get() && !manualDisconnect.get() && !sock.isClosed) {
                val sid = activeSessionId ?: break
                try {
                    val nowNs = System.nanoTime()
                    val hbLen = PacketCodec.writeHeartbeatInto(
                        hbBuf,
                        sid,
                        seq++,
                        nowNs,
                        0L,
                        0L,
                        jitterBuffer.getTargetMs() * 1000
                    )
                    sock.send(DatagramPacket(hbBuf, hbLen, targetAddr, port))

                    val statsLen = PacketCodec.writeStreamStatsInto(
                        statsBuf,
                        sid,
                        latestRttMicros,
                        jitterBuffer.getJitterMicros(),
                        jitterBuffer.getPacketLossPermille(),
                        jitterBuffer.getLatePackets().toInt(),
                        audioPlayer.getUnderrunCount(),
                        jitterBuffer.getTargetMs() * 1000,
                        audioPlayer.getEstimatedSubmissionDelayMicros()
                    )
                    sock.send(DatagramPacket(statsBuf, statsLen, targetAddr, port))
                } catch (_: Throwable) {
                    break
                }

                try { Thread.sleep(500) } catch (_: InterruptedException) { break }
            }
        }, "PulseBridge-UDP-HB").apply {
            isDaemon = true
            start()
        }
    }

private fun runUsbSessionLoop() {
      // Arrival timestamps feed the RFC 3550 jitter estimate; keep this reader
      // schedulable so CPU/audio scheduling does not inflate the reported jitter.
      Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO)
      val rxBuf = ByteArray(4096)
        val header = MutablePacketHeader()

        try {
            val sock = Socket("127.0.0.1", targetPort)
            sock.tcpNoDelay = true
            sock.soTimeout = 3000
            usbSocket = sock

            val input = DataInputStream(sock.getInputStream())
            val output = DataOutputStream(sock.getOutputStream())
            val writeLock = Any()

            val req = PacketCodec.buildConnectRequest(
                listenPort = targetPort,
                preferredSampleRate = ProtocolConstants.PRIMARY_SAMPLE_RATE,
                preferredChannels = ProtocolConstants.PRIMARY_CHANNELS,
                deviceName = "${Build.MANUFACTURER} ${Build.MODEL}"
            )
            synchronized(writeLock) {
                output.writeInt(req.size)
                output.write(req)
                output.flush()
            }

            // Wait for CONNECT_ACCEPTED
            val firstLen = input.readInt()
            if (firstLen < ProtocolConstants.HEADER_SIZE || firstLen > rxBuf.size) {
                publishState(ConnectionState.ERROR, "Invalid USB handshake frame")
                return
            }
            input.readFully(rxBuf, 0, firstLen)
            if (!PacketCodec.tryReadHeader(rxBuf, firstLen, header) ||
                header.packetType != PacketType.CONNECT_ACCEPTED
            ) {
                publishState(ConnectionState.ERROR, "USB handshake rejected")
                return
            }

            val accepted = PacketCodec.tryReadConnectAccepted(rxBuf, firstLen, header) ?: return
            activeSessionId = accepted.sessionId
            activePcName = "${accepted.machineName} (USB)"
            activeSampleRate = accepted.sampleRate
            activeChannels = accepted.channels
            publishState(ConnectionState.CONNECTED, "USB streaming from ${accepted.machineName}")
            audioPlayer.start(activeSampleRate)

            heartbeatThread = Thread({
                val hbBuf = ByteArray(ProtocolConstants.HEADER_SIZE + 24)
                val statsBuf = ByteArray(ProtocolConstants.HEADER_SIZE + 28)
                var seq = 0L
                while (active.get() && !manualDisconnect.get() && !sock.isClosed) {
                    val sid = activeSessionId ?: break
                    try {
                        val hbLen = PacketCodec.writeHeartbeatInto(
                            hbBuf, sid, seq++, System.nanoTime(), 0L, 0L, jitterBuffer.getTargetMs() * 1000
                        )
                        val statsLen = PacketCodec.writeStreamStatsInto(
                            statsBuf,
                            sid,
                            latestRttMicros,
                            jitterBuffer.getJitterMicros(),
                            jitterBuffer.getPacketLossPermille(),
                            jitterBuffer.getLatePackets().toInt(),
                            audioPlayer.getUnderrunCount(),
                            jitterBuffer.getTargetMs() * 1000,
                            audioPlayer.getEstimatedSubmissionDelayMicros()
                        )
                        synchronized(writeLock) {
                            output.writeInt(hbLen)
                            output.write(hbBuf, 0, hbLen)
                            output.writeInt(statsLen)
                            output.write(statsBuf, 0, statsLen)
                            output.flush()
                        }
                    } catch (_: Throwable) {
                        break
                    }
                    try { Thread.sleep(500) } catch (_: InterruptedException) { break }
                }
            }, "PulseBridge-USB-HB").apply {
                isDaemon = true
                start()
            }

            while (active.get() && !manualDisconnect.get()) {
                val frameLen = input.readInt()
                if (frameLen < ProtocolConstants.HEADER_SIZE || frameLen > rxBuf.size) break
                input.readFully(rxBuf, 0, frameLen)
                val arrivalNs = System.nanoTime()

                if (!PacketCodec.tryReadHeader(rxBuf, frameLen, header)) continue
                val sid = activeSessionId ?: continue
                if (!header.matchesSession(sid)) continue

                when (header.packetType) {
                    PacketType.AUDIO_DATA -> {
                        val expectedBytes = header.expectedAudioPayloadBytes()
                        if (expectedBytes > 0 && frameLen - ProtocolConstants.HEADER_SIZE >= expectedBytes) {
                            jitterBuffer.offerPacket(
                                header.sequenceNumber,
                                header.captureTimestampNs,
                                arrivalNs,
                                rxBuf,
                                ProtocolConstants.HEADER_SIZE,
                                expectedBytes
                            )
                        }
                    }
                    PacketType.HEARTBEAT_RESPONSE -> {
                        val hb = PacketCodec.tryReadHeartbeatResponse(rxBuf, frameLen)
                        if (hb != null) {
                            updateClockMetrics(hb.echoedClientSendNs, hb.serverReceiveNs, hb.serverSendNs, arrivalNs)
                        }
                    }
                    PacketType.DISCONNECT -> break
                    else -> {}
                }
            }
        } catch (t: Throwable) {
            if (!manualDisconnect.get()) {
                logger.log("USB", "USB ADB connection error: ${t.message}")
                publishState(ConnectionState.ERROR, "USB ADB failed: ${t.message}. Ensure 'adb reverse tcp:39201 tcp:39201' is active on PC.")
            }
        } finally {
            closeSockets()
            audioPlayer.stop()
        }
    }

    private fun updateClockMetrics(t1: Long, t2: Long, t3: Long, t4: Long) {
        val rttNs = ((t4 - t1) - (t3 - t2)).coerceAtLeast(0L)
        latestRttMicros = (rttNs / 1000L).toInt()
        val offsetNs = ((t2 - t1) + (t3 - t4)) / 2L
        clockOffsetNs.set(offsetNs)
    }

    private fun sendDisconnectNotice() {
        val sid = activeSessionId ?: return
        val pkt = PacketCodec.buildDisconnect(sid, 0)
        try {
            val sock = udpSocket
            if (sock != null && !sock.isClosed && targetHostIp.isNotBlank()) {
                val addr = InetAddress.getByName(targetHostIp)
                sock.send(DatagramPacket(pkt, pkt.size, addr, targetPort))
            }
        } catch (_: Throwable) {
        }
    }

    private fun closeSockets() {
        try { udpSocket?.close() } catch (_: Throwable) {}
        try { usbSocket?.close() } catch (_: Throwable) {}
        udpSocket = null
        usbSocket = null
    }

    private fun collectBroadcastAddresses(): List<InetAddress> {
        val result = ArrayList<InetAddress>()
        try {
            val interfaces = NetworkInterface.getNetworkInterfaces()
            while (interfaces.hasMoreElements()) {
                val ni = interfaces.nextElement()
                if (!ni.isUp || ni.isLoopback) continue
                for (ifaceAddr in ni.interfaceAddresses) {
                    val bcast = ifaceAddr.broadcast
                    if (bcast is Inet4Address) {
                        result.add(bcast)
                    }
                }
            }
        } catch (_: Throwable) {
        }
        try {
            result.add(InetAddress.getByName("255.255.255.255"))
        } catch (_: Throwable) {
        }
        return result.distinct()
    }

    private fun publishState(state: ConnectionState, message: String) {
        currentState = state
        statusMessage = message
        onStateChanged(
            NetworkMetricsSnapshot(
                connectionState = state,
                transportMode = currentTransport,
                activePcName = activePcName,
                remoteAddress = if (targetHostIp.isBlank()) null else "$targetHostIp:$targetPort",
                rttMicros = latestRttMicros,
                clockOffsetNs = clockOffsetNs.get(),
                sampleRate = activeSampleRate,
                channels = activeChannels,
                testToneDetected = testToneActive,
                statusMessage = message
            )
        )
    }
}
