package io.github.picospatiallink.files

import android.os.Build
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.NetworkInterface
import java.nio.charset.StandardCharsets
import java.util.Collections

/**
 * Sends lightweight v2 UDP discovery beacons (port 19767) while foreground so PC companion
 * wakes up automatically without depending on PICO Connect process names or ADB.
 */
class UdpDiscoveryBeacon(
    private val udpPort: Int = 19767,
    private val vrHttpPort: Int = LocalServer.PORT
) {
    @Volatile
    private var running = false

    @Volatile
    var isForeground: Boolean = true

    private var thread: Thread? = null

    @Synchronized
    fun start() {
        if (running) return
        running = true
        thread = Thread({ loop() }, "UdpDiscoveryBeacon").apply {
            isDaemon = true
            start()
        }
    }

    @Synchronized
    fun stop() {
        running = false
        thread?.interrupt()
        thread = null
    }

    private fun loop() {
        var socket: DatagramSocket? = null
        try {
            socket = DatagramSocket().apply { broadcast = true }
            while (running) {
                if (isForeground) {
                    sendOnce(socket)
                }
                try {
                    Thread.sleep(2000L)
                } catch (_: InterruptedException) {
                    break
                }
            }
        } catch (_: Exception) {
        } finally {
            try { socket?.close() } catch (_: Exception) {}
        }
    }

    private fun sendOnce(socket: DatagramSocket) {
        try {
            val payload = JSONObject().apply {
                put("type", "pico-spatial-files-discover")
                put("version", 2)
                put("vrPort", vrHttpPort)
                put("deviceName", Build.MODEL ?: "PICO")
                put("appVersion", "1.0.0")
                put("foreground", isForeground)
            }.toString().toByteArray(StandardCharsets.UTF_8)

            // 1. Global LAN broadcast
            try {
                val pkt = DatagramPacket(payload, payload.size, InetAddress.getByName("255.255.255.255"), udpPort)
                socket.send(pkt)
            } catch (_: Exception) {}

            // 2. Per-interface directed subnet broadcasts (more reliable across routers & USB virtual NICs)
            for (nif in Collections.list(NetworkInterface.getNetworkInterfaces())) {
                if (!nif.isUp || nif.isLoopback) continue
                for (ia in nif.interfaceAddresses) {
                    val bcast = ia.broadcast ?: continue
                    try {
                        val pkt = DatagramPacket(payload, payload.size, bcast, udpPort)
                        socket.send(pkt)
                    } catch (_: Exception) {}
                }
            }
        } catch (_: Exception) {}
    }
}
