package io.github.picospatiallink.files

import android.content.Context
import android.database.ContentObserver
import android.net.Uri
import android.os.Build
import android.os.FileObserver
import android.os.Handler
import android.os.Looper
import android.provider.MediaStore
import java.io.File

/**
 * Watches MediaStore (screenshots, screen recordings, downloads) AND FileObserver (inotify)
 * on key directories + the currently browsed directory, firing a 350ms debounced refresh callback.
 */
class MediaAutoWatcher(
    private val context: Context,
    private val onChanged: () -> Unit
) {
    private val handler = Handler(Looper.getMainLooper())
    private val debounceTask = Runnable { onChanged() }
    private val fixedObservers = ArrayList<FileObserver>()
    private var activeDirObserver: FileObserver? = null
    private var activeDirPath: String = ""
    private var started = false

    private val contentObserver = object : ContentObserver(handler) {
        override fun onChange(selfChange: Boolean) {
            scheduleNotify()
        }

        override fun onChange(selfChange: Boolean, uri: Uri?) {
            scheduleNotify()
        }
    }

    private fun scheduleNotify() {
        handler.removeCallbacks(debounceTask)
        handler.postDelayed(debounceTask, 350L)
    }

    @Synchronized
    fun start() {
        if (started) return
        started = true
        try {
            val cr = context.contentResolver
            cr.registerContentObserver(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, true, contentObserver)
            cr.registerContentObserver(MediaStore.Video.Media.EXTERNAL_CONTENT_URI, true, contentObserver)
            cr.registerContentObserver(MediaStore.Files.getContentUri("external"), true, contentObserver)
        } catch (_: Exception) {}

        val root = FileRepository.getRootDir()
        val watchDirs = listOf(
            FileRepository.getHubDir(),
            File(root, "Pictures"),
            File(root, "Pictures/Screenshots"),
            File(root, "DCIM"),
            File(root, "DCIM/Screenshots"),
            File(root, "Movies"),
            File(root, "Documents"),
            File(root, "Download")
        )
        for (dir in watchDirs) {
            if (dir.exists() && dir.isDirectory) {
                createObserver(dir)?.let {
                    it.startWatching()
                    fixedObservers.add(it)
                }
            }
        }
    }

    @Synchronized
    fun watchActiveDir(path: String) {
        if (path == activeDirPath) return
        activeDirPath = path
        try { activeDirObserver?.stopWatching() } catch (_: Exception) {}
        activeDirObserver = null
        val dir = FileRepository.safeResolve(path)
        if (dir.exists() && dir.isDirectory) {
            activeDirObserver = createObserver(dir)?.also { it.startWatching() }
        }
    }

    @Synchronized
    fun stop() {
        if (!started) return
        started = false
        handler.removeCallbacks(debounceTask)
        try { context.contentResolver.unregisterContentObserver(contentObserver) } catch (_: Exception) {}
        for (obs in fixedObservers) {
            try { obs.stopWatching() } catch (_: Exception) {}
        }
        fixedObservers.clear()
        try { activeDirObserver?.stopWatching() } catch (_: Exception) {}
        activeDirObserver = null
    }

    private fun createObserver(dir: File): FileObserver? {
        val mask = FileObserver.CREATE or FileObserver.CLOSE_WRITE or FileObserver.MOVED_TO or FileObserver.MOVED_FROM or FileObserver.DELETE
        return try {
            if (Build.VERSION.SDK_INT >= 29) {
                object : FileObserver(dir, mask) {
                    override fun onEvent(event: Int, path: String?) {
                        if (path != null && !path.startsWith(".") && !path.endsWith(".part")) {
                            scheduleNotify()
                        }
                    }
                }
            } else {
                @Suppress("DEPRECATION")
                object : FileObserver(dir.absolutePath, mask) {
                    override fun onEvent(event: Int, path: String?) {
                        if (path != null && !path.startsWith(".") && !path.endsWith(".part")) {
                            scheduleNotify()
                        }
                    }
                }
            }
        } catch (_: Exception) {
            null
        }
    }
}
