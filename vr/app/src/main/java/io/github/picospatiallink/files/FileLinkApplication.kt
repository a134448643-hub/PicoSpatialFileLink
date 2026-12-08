package io.github.picospatiallink.files

import android.app.Application
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import com.pico.spatial.ui.design.PicoTheme
import com.pico.spatial.ui.foundation.dsl.DefaultWindowContainer
import com.pico.spatial.ui.foundation.dsl.launch
import org.json.JSONObject
import java.util.concurrent.CopyOnWriteArrayList

class FileLinkApplication : Application() {
    companion object {
        @Volatile
        lateinit var instance: FileLinkApplication
            private set
    }

    lateinit var localServer: LocalServer
        private set
    lateinit var bridgeClient: PcBridgeClient
        private set
    lateinit var udpBeacon: UdpDiscoveryBeacon
        private set
    lateinit var shortcutStore: ShortcutStore
        private set

    interface UiListener {
        fun onConnectionChanged(connected: Boolean, hostName: String, pcHost: String)
        fun onBridgeEvent(eventName: String, data: JSONObject)
        fun onHostResumed()
    }

    private val listeners = CopyOnWriteArrayList<UiListener>()

    fun addUiListener(listener: UiListener) {
        listeners.addIfAbsent(listener)
    }

    fun removeUiListener(listener: UiListener) {
        listeners.remove(listener)
    }

    fun notifyHostResumed() {
        for (l in listeners) l.onHostResumed()
    }

    override fun onCreate() {
        super.onCreate()
        instance = this

        shortcutStore = ShortcutStore(this)
        localServer = LocalServer(this) { payload, remoteIp ->
            bridgeClient.onPcHello(payload, remoteIp)
        }
        bridgeClient = PcBridgeClient(this, localServer, object : PcBridgeClient.EventCallback {
            override fun onConnectionChanged(connected: Boolean, hostName: String, pcHost: String) {
                for (l in listeners) l.onConnectionChanged(connected, hostName, pcHost)
            }

            override fun onBridgeEvent(eventName: String, data: JSONObject) {
                for (l in listeners) l.onBridgeEvent(eventName, data)
            }
        })
        localServer.setBridgeClient(bridgeClient)
        localServer.start()
        bridgeClient.start()

        udpBeacon = UdpDiscoveryBeacon(19767, LocalServer.PORT)
        udpBeacon.start()

        launch {
            DefaultWindowContainer {
                PicoTheme {
                    FileLinkScreen(
                        modifier = Modifier.windowConstraints(
                            width = 1280.dp,
                            height = 760.dp
                        )
                    )
                }
            }
        }
    }

    override fun onTerminate() {
        super.onTerminate()
        udpBeacon.stop()
        bridgeClient.stop()
        localServer.stop()
    }
}
