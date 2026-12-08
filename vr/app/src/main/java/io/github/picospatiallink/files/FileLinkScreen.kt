package io.github.picospatiallink.files

import android.annotation.SuppressLint
import android.content.Context
import android.content.Intent
import android.graphics.Color
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import android.view.MotionEvent
import android.view.ViewGroup
import android.webkit.JavascriptInterface
import android.webkit.WebResourceRequest
import android.webkit.WebResourceResponse
import android.webkit.WebView
import android.webkit.WebViewClient
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalLifecycleOwner
import androidx.compose.ui.viewinterop.AndroidView
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import org.json.JSONArray
import org.json.JSONObject
import java.io.ByteArrayInputStream
import java.io.File
import java.io.InputStream
import java.io.RandomAccessFile
import java.util.concurrent.Executors

private const val APP_ORIGIN_HOST = "appassets.picofilelink.local"
private const val APP_ENTRY_URL = "https://$APP_ORIGIN_HOST/index.html"

private class BoundedRafInputStream(
    private val raf: RandomAccessFile,
    startOffset: Long,
    private var remaining: Long
) : InputStream() {
    init {
        raf.seek(startOffset)
    }

    override fun read(): Int {
        if (remaining <= 0L) return -1
        val b = raf.read()
        if (b >= 0) remaining--
        return b
    }

    override fun read(b: ByteArray, off: Int, len: Int): Int {
        if (remaining <= 0L) return -1
        val toRead = minOf(len.toLong(), remaining).toInt()
        val n = raf.read(b, off, toRead)
        if (n > 0) remaining -= n
        return n
    }

    override fun close() {
        try { raf.close() } catch (_: Exception) {}
    }
}

private class SpatialWebView(
    context: Context,
    private val onHoverEvent: (Float, Float, Boolean) -> Unit,
    private val onDragExit: () -> Unit,
    private val onTouchUp: (Float, Float, Boolean) -> Unit,
    private val onPointerInside: (Boolean) -> Unit,
) : WebView(context) {
    private var lastHoverForwardAt = 0L

    override fun dispatchGenericMotionEvent(ev: MotionEvent): Boolean {
        when (ev.actionMasked) {
            MotionEvent.ACTION_HOVER_ENTER -> {
                if (!isFocused) requestFocus()
                onPointerInside(true)
                forwardHover(ev, true, true)
            }
            MotionEvent.ACTION_HOVER_MOVE -> {
                onPointerInside(true)
                forwardHover(ev, true, false)
            }
            MotionEvent.ACTION_HOVER_EXIT -> {
                onPointerInside(false)
                onHoverEvent(-1f, -1f, false)
            }
        }
        return super.dispatchGenericMotionEvent(ev)
    }

    private fun forwardHover(ev: MotionEvent, inside: Boolean, force: Boolean) {
        val now = System.currentTimeMillis()
        if (!force && now - lastHoverForwardAt < 24L) return
        lastHoverForwardAt = now
        val scaleFactor = if (scale > 0f) scale else resources.displayMetrics.density
        val cssX = ev.x / maxOf(0.5f, scaleFactor)
        val cssY = ev.y / maxOf(0.5f, scaleFactor)
        onHoverEvent(cssX, cssY, inside)
    }

    override fun dispatchTouchEvent(ev: MotionEvent): Boolean {
        when (ev.actionMasked) {
            MotionEvent.ACTION_DOWN -> onPointerInside(true)
            MotionEvent.ACTION_MOVE -> {
                val outside = ev.x < 12f || ev.y < 12f || ev.x > width - 12f || ev.y > height - 12f
                onPointerInside(!outside)
                if (outside) onDragExit()
            }
            MotionEvent.ACTION_UP -> {
                val inside = ev.x >= 12f && ev.y >= 12f && ev.x <= width - 12f && ev.y <= height - 12f
                val scaleFactor = if (scale > 0f) scale else resources.displayMetrics.density
                val cssX = ev.x / maxOf(0.5f, scaleFactor)
                val cssY = ev.y / maxOf(0.5f, scaleFactor)
                onPointerInside(inside)
                onTouchUp(cssX, cssY, inside)
            }
            MotionEvent.ACTION_CANCEL -> {
                onPointerInside(false)
                onDragExit()
            }
        }
        return super.dispatchTouchEvent(ev)
    }
}

@SuppressLint("SetJavaScriptEnabled")
@Composable
fun FileLinkScreen(modifier: Modifier = Modifier) {
    val context = LocalContext.current
    val lifecycleOwner = LocalLifecycleOwner.current
    val app = FileLinkApplication.instance
    val mainHandler = remember { Handler(Looper.getMainLooper()) }
    val ioExecutor = remember { Executors.newSingleThreadExecutor() }
    val webViewHolder = remember { mutableStateOf<WebView?>(null) }
    val pageReady = remember { mutableStateOf(false) }
    val lastPermGranted = remember { mutableStateOf(if (Build.VERSION.SDK_INT >= 30) Environment.isExternalStorageManager() else true) }

    fun hasStoragePermission(): Boolean {
        return if (Build.VERSION.SDK_INT >= 30) Environment.isExternalStorageManager() else true
    }

    fun evalJs(script: String) {
        mainHandler.post {
            webViewHolder.value?.evaluateJavascript(script, null)
        }
    }

    fun pushStatus() {
        val perm = hasStoragePermission()
        lastPermGranted.value = perm
        val status = JSONObject().apply {
            put("connected", app.bridgeClient.isConnected)
            put("hostName", app.bridgeClient.hostName)
            put("pcHost", app.bridgeClient.pcHost)
            put("hasPermission", perm)
        }
        evalJs("window.onBridgeStatus && window.onBridgeStatus($status);")
    }

    val mediaWatcher = remember {
        MediaAutoWatcher(context) {
            if (pageReady.value) {
                evalJs("window.onMediaAutoChanged && window.onMediaAutoChanged();")
            }
        }
    }

    fun syncPermissionAndRefresh(forceReload: Boolean) {
        val nowGranted = hasStoragePermission()
        val flippedToGranted = !lastPermGranted.value && nowGranted
        lastPermGranted.value = nowGranted
        if (flippedToGranted) {
            mediaWatcher.stop()
            mediaWatcher.start()
        }
        if (pageReady.value && (forceReload || flippedToGranted)) {
            evalJs("window.onNativeResume && window.onNativeResume($nowGranted);")
        } else if (pageReady.value) {
            pushStatus()
        }
    }

    val permPollRunnable = remember {
        object : Runnable {
            override fun run() {
                if (hasStoragePermission()) {
                    syncPermissionAndRefresh(true)
                } else {
                    mainHandler.postDelayed(this, 1000L)
                }
            }
        }
    }

    fun startPermPollIfNeeded() {
        mainHandler.removeCallbacks(permPollRunnable)
        if (!hasStoragePermission()) {
            mainHandler.postDelayed(permPollRunnable, 800L)
        }
    }

    val listener = remember {
        object : FileLinkApplication.UiListener {
            override fun onConnectionChanged(connected: Boolean, hostName: String, pcHost: String) {
                if (pageReady.value) pushStatus()
            }

            override fun onBridgeEvent(eventName: String, data: JSONObject) {
                if (!pageReady.value) return
                val safeName = JSONObject.quote(eventName)
                evalJs("window.onBridgeEvent && window.onBridgeEvent($safeName, $data);")
            }

            override fun onHostResumed() {
                mainHandler.post {
                    syncPermissionAndRefresh(false)
                    startPermPollIfNeeded()
                }
            }
        }
    }

    DisposableEffect(lifecycleOwner) {
        val observer = LifecycleEventObserver { _, event ->
            when (event) {
                Lifecycle.Event.ON_RESUME -> {
                    app.udpBeacon.isForeground = true
                    mediaWatcher.start()
                    syncPermissionAndRefresh(false)
                    startPermPollIfNeeded()
                }
                Lifecycle.Event.ON_PAUSE -> {
                    app.udpBeacon.isForeground = false
                }
                else -> {}
            }
        }
        lifecycleOwner.lifecycle.addObserver(observer)
        app.addUiListener(listener)
        mediaWatcher.start()
        startPermPollIfNeeded()

        onDispose {
            mainHandler.removeCallbacks(permPollRunnable)
            lifecycleOwner.lifecycle.removeObserver(observer)
            app.removeUiListener(listener)
            mediaWatcher.stop()
            ioExecutor.shutdownNow()
            webViewHolder.value?.destroy()
            webViewHolder.value = null
        }
    }

    // Rely on PICO OS 6's native single-layer materialbackground window container (no duplicate outer clip/border)
    Box(
        modifier = modifier.fillMaxSize()
    ) {
        AndroidView(
            modifier = Modifier.fillMaxSize(),
            factory = { ctx ->
                SpatialWebView(
                    context = ctx,
                    onHoverEvent = { x, y, inside ->
                        if (pageReady.value) evalJs("window.onNativeHover && window.onNativeHover($x,$y,$inside);")
                    },
                    onDragExit = {
                        if (pageReady.value) evalJs("window.onNativeDragExit && window.onNativeDragExit();")
                    },
                    onTouchUp = { x, y, inside ->
                        if (pageReady.value) evalJs("window.onNativeTouchUp && window.onNativeTouchUp($x,$y,$inside);")
                    },
                    onPointerInside = { inside ->
                        app.bridgeClient.notifyPointerInside(inside)
                    }
                ).apply {
                    layoutParams = ViewGroup.LayoutParams(
                        ViewGroup.LayoutParams.MATCH_PARENT,
                        ViewGroup.LayoutParams.MATCH_PARENT
                    )
                    setBackgroundColor(Color.TRANSPARENT)

                    settings.javaScriptEnabled = true
                    settings.domStorageEnabled = true
                    settings.allowFileAccess = true
                    @Suppress("DEPRECATION")
                    settings.allowFileAccessFromFileURLs = false
                    @Suppress("DEPRECATION")
                    settings.allowUniversalAccessFromFileURLs = false
                    settings.mediaPlaybackRequiresUserGesture = false

                    addJavascriptInterface(object {
                        @JavascriptInterface
                        fun getInitialState(): String {
                            return JSONObject().apply {
                                put("hasPermission", hasStoragePermission())
                                put("connected", app.bridgeClient.isConnected)
                                put("hostName", app.bridgeClient.hostName)
                                put("pcHost", app.bridgeClient.pcHost)
                                put("localPort", LocalServer.PORT)
                                put("storage", FileRepository.getStorageInfo())
                                put("shortcuts", app.shortcutStore.getAllJson())
                            }.toString()
                        }

                        @JavascriptInterface
                        fun requestStoragePermission() {
                            mainHandler.post {
                                startPermPollIfNeeded()
                                if (Build.VERSION.SDK_INT >= 30 && !Environment.isExternalStorageManager()) {
                                    try {
                                        val intent = Intent(Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION).apply {
                                            data = Uri.parse("package:${context.packageName}")
                                            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                                        }
                                        context.startActivity(intent)
                                    } catch (_: Exception) {
                                        try {
                                            context.startActivity(
                                                Intent(Settings.ACTION_MANAGE_ALL_FILES_ACCESS_PERMISSION).apply {
                                                    addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                                                }
                                            )
                                        } catch (_: Exception) {}
                                    }
                                }
                            }
                        }

                        @JavascriptInterface
                        fun listFilesAsync(reqId: String, category: String, dirPath: String, sortBy: String, desc: Boolean) {
                            if (category == "all" && dirPath.isNotEmpty()) {
                                mediaWatcher.watchActiveDir(dirPath)
                            }
                            ioExecutor.execute {
                                val data = FileRepository.listFiles(category, dirPath, sortBy, desc)
                                val storage = FileRepository.getStorageInfo()
                                val payload = JSONObject().apply {
                                    put("reqId", reqId)
                                    put("data", data)
                                    put("storage", storage)
                                }
                                evalJs("window.onFilesLoaded && window.onFilesLoaded($payload);")
                            }
                        }

                        @JavascriptInterface
                        fun getDefaultDropDir(category: String, currentPath: String): String {
                            return FileRepository.defaultDropDir(category, currentPath)
                        }

                        @JavascriptInterface
                        fun createFolderAsync(parentPath: String, folderName: String) {
                            ioExecutor.execute {
                                val res = JSONObject()
                                try {
                                    val clean = folderName.trim().replace(Regex("[/\\\\<>:\"|?*]"), "_")
                                    if (clean.isEmpty()) throw Exception("文件夹名称不能为空")
                                    val parent = FileRepository.strictResolve(parentPath)
                                        ?: throw Exception("无效目标目录")
                                    if (!parent.exists() || !parent.isDirectory) throw Exception("父目录不存在")
                                    val target = File(parent, clean)
                                    if (target.exists()) throw Exception("同名文件夹已存在")
                                    val ok = target.mkdirs()
                                    res.put("ok", ok)
                                    res.put("name", clean)
                                    res.put("path", target.absolutePath)
                                    if (!ok) res.put("error", "创建文件夹失败")
                                } catch (e: Exception) {
                                    res.put("ok", false)
                                    res.put("error", e.message ?: "创建失败")
                                }
                                evalJs("window.onFolderCreated && window.onFolderCreated($res);")
                            }
                        }

                        @JavascriptInterface
                        fun renamePathAsync(oldPath: String, newName: String) {
                            ioExecutor.execute {
                                val res = FileRepository.renamePath(context, oldPath, newName)
                                evalJs("window.onPathRenamed && window.onPathRenamed($res);")
                            }
                        }

                        @JavascriptInterface
                        fun movePathsAsync(pathsJson: String, targetDir: String, targetLabel: String) {
                            ioExecutor.execute {
                                val list = ArrayList<String>()
                                try {
                                    val arr = JSONArray(pathsJson)
                                    for (i in 0 until arr.length()) {
                                        val p = arr.optString(i, "")
                                        if (p.isNotEmpty()) list.add(p)
                                    }
                                } catch (_: Exception) {}
                                val res = FileRepository.movePaths(context, list, targetDir)
                                res.put("targetLabel", targetLabel)
                                evalJs("window.onPathsMoved && window.onPathsMoved($res);")
                            }
                        }

                        @JavascriptInterface
                        fun deletePathsAsync(pathsJson: String) {
                            ioExecutor.execute {
                                val res = JSONObject()
                                var removed = 0
                                val deletedList = ArrayList<String>()
                                try {
                                    val arr = JSONArray(pathsJson)
                                    for (i in 0 until arr.length()) {
                                        val f = FileRepository.strictResolve(arr.optString(i, "")) ?: continue
                                        if (f.exists() && !FileRepository.isRootDir(f)) {
                                            val p = f.absolutePath
                                            if (FileRepository.deleteRecursive(f)) {
                                                removed++
                                                deletedList.add(p)
                                            }
                                        }
                                    }
                                    if (deletedList.isNotEmpty()) FileRepository.scanMedia(context, deletedList)
                                    res.put("ok", removed > 0)
                                    res.put("removed", removed)
                                    if (removed == 0) res.put("error", "未删除任何文件，请检查存储权限")
                                } catch (e: Exception) {
                                    res.put("ok", false)
                                    res.put("error", e.message ?: "删除失败")
                                }
                                evalJs("window.onPathsDeleted && window.onPathsDeleted($res);")
                            }
                        }

                        // ===== Custom Shortcuts (PC & VR) =====
                        @JavascriptInterface
                        fun addPcShortcut(path: String, label: String): String {
                            return app.shortcutStore.addPcShortcut(path, label).toString()
                        }

                        @JavascriptInterface
                        fun pinActivePcDirAsync() {
                            ioExecutor.execute {
                                val res = JSONObject()
                                try {
                                    val data = app.bridgeClient.queryPcActiveDirsSync()
                                    val dirs = data?.optJSONArray("dirs")
                                    if (dirs != null && dirs.length() > 0) {
                                        var updated = app.shortcutStore.getPcShortcuts()
                                        var firstName = ""
                                        for (i in 0 until dirs.length()) {
                                            val item = dirs.optJSONObject(i) ?: continue
                                            val p = item.optString("path", "")
                                            val n = item.optString("name", "")
                                            if (p.isNotEmpty()) {
                                                if (firstName.isEmpty()) firstName = n.ifEmpty { p }
                                                updated = app.shortcutStore.addPcShortcut(p, n)
                                            }
                                        }
                                        res.put("ok", firstName.isNotEmpty())
                                        res.put("name", firstName)
                                        res.put("count", dirs.length())
                                        res.put("pcShortcuts", updated)
                                    } else {
                                        res.put("ok", false)
                                        res.put("error", "未检测到电脑文件夹：请先在电脑资源管理器中打开或选中目标文件夹")
                                    }
                                } catch (e: Exception) {
                                    res.put("ok", false)
                                    res.put("error", e.message ?: "获取电脑文件夹失败")
                                }
                                evalJs("window.onPcShortcutPinned && window.onPcShortcutPinned($res);")
                            }
                        }

                        @JavascriptInterface
                        fun removePcShortcut(path: String): String {
                            return app.shortcutStore.removePcShortcut(path).toString()
                        }

                        @JavascriptInterface
                        fun addVrShortcut(path: String, label: String): String {
                            return app.shortcutStore.addVrShortcut(path, label).toString()
                        }

                        @JavascriptInterface
                        fun removeVrShortcut(path: String): String {
                            return app.shortcutStore.removeVrShortcut(path).toString()
                        }

                        // ===== Transfer & Bridge Actions =====
                        @JavascriptInterface
                        fun acceptPcDrag(dragId: String, filesJson: String, dirsJson: String, targetDir: String, targetLabel: String, smartCategorize: Boolean) {
                            try {
                                val filesArr = if (filesJson.isNotEmpty()) JSONArray(filesJson) else JSONArray()
                                val dirsArr = if (dirsJson.isNotEmpty()) JSONArray(dirsJson) else JSONArray()
                                app.bridgeClient.acceptPcDrag(dragId, filesArr, dirsArr, targetDir, targetLabel, smartCategorize)
                            } catch (_: Exception) {}
                        }

                        @JavascriptInterface
                        fun cancelPcDrag(dragId: String) {
                            app.bridgeClient.cancelPcDrag(dragId)
                        }

                        @JavascriptInterface
                        fun cancelActiveTransfer(dragId: String) {
                            app.bridgeClient.cancelActiveImport(dragId)
                            app.bridgeClient.cancelActiveVrExport()
                        }

                        @JavascriptInterface
                        fun syncVrSelection(dragId: String, selectionKey: String, pathsJson: String) {
                            try {
                                val list = ArrayList<String>()
                                if (pathsJson.isNotEmpty()) {
                                    val arr = JSONArray(pathsJson)
                                    for (i in 0 until arr.length()) {
                                        val p = arr.optString(i, "")
                                        if (p.isNotEmpty()) list.add(p)
                                    }
                                }
                                app.bridgeClient.syncVrSelection(dragId, selectionKey, list)
                            } catch (_: Exception) {}
                        }

                        @JavascriptInterface
                        fun startVrDrag(dragId: String, pathsJson: String) {
                            try {
                                val arr = JSONArray(pathsJson)
                                val list = ArrayList<String>(arr.length())
                                for (i in 0 until arr.length()) {
                                    val p = arr.optString(i, "")
                                    if (p.isNotEmpty()) list.add(p)
                                }
                                app.bridgeClient.startVrDrag(dragId, list)
                            } catch (_: Exception) {}
                        }

                        @JavascriptInterface
                        fun exportToPcDir(dragId: String, pathsJson: String, targetDir: String, targetLabel: String) {
                            try {
                                val arr = JSONArray(pathsJson)
                                val list = ArrayList<String>(arr.length())
                                for (i in 0 until arr.length()) {
                                    val p = arr.optString(i, "")
                                    if (p.isNotEmpty()) list.add(p)
                                }
                                app.bridgeClient.exportToPcDir(dragId, list, targetDir, targetLabel)
                            } catch (_: Exception) {}
                        }

                        @JavascriptInterface
                        fun releaseVrDrag(dragId: String) {
                            app.bridgeClient.releaseVrDrag(dragId)
                        }

                        @JavascriptInterface
                        fun cancelVrDrag(dragId: String) {
                            app.bridgeClient.cancelVrDrag(dragId)
                        }

                        @JavascriptInterface
                        fun openPcSettings() {
                            app.bridgeClient.openPcSettings()
                        }

                        @JavascriptInterface
                        fun setPointerInside(inside: Boolean) {
                            app.bridgeClient.notifyPointerInside(inside)
                        }
                    }, "NativeBridge")

                    webViewClient = object : WebViewClient() {
                        override fun shouldInterceptRequest(view: WebView?, request: WebResourceRequest?): WebResourceResponse? {
                            val uri = request?.url ?: return null
                            if (!APP_ORIGIN_HOST.equals(uri.host, ignoreCase = true)) {
                                return WebResourceResponse("text/plain", "UTF-8", 403, "Forbidden", emptyMap(), ByteArrayInputStream(ByteArray(0)))
                            }
                            val reqPath = uri.path ?: ""
                            if (reqPath == "/index.html" || reqPath == "/") {
                                return try {
                                    val stream = ctx.assets.open("index.html")
                                    WebResourceResponse("text/html", "UTF-8", 200, "OK", mapOf("Cache-Control" to "no-store"), stream)
                                } catch (_: Exception) {
                                    WebResourceResponse("text/plain", "UTF-8", 404, "Not Found", emptyMap(), ByteArrayInputStream(ByteArray(0)))
                                }
                            }
                            if (reqPath == "/local/thumb") {
                                val bytes = app.localServer.getThumbnailBytesForPath(uri.getQueryParameter("path"))
                                return if (bytes != null && bytes.isNotEmpty()) {
                                    WebResourceResponse(
                                        "image/jpeg",
                                        null,
                                        200,
                                        "OK",
                                        mapOf("Cache-Control" to "private, max-age=3600"),
                                        ByteArrayInputStream(bytes)
                                    )
                                } else {
                                    WebResourceResponse("text/plain", "UTF-8", 404, "Not Found", emptyMap(), ByteArrayInputStream(ByteArray(0)))
                                }
                            }
                            if (reqPath == "/local/pc-thumb") {
                                val bytes = app.localServer.fetchPcThumbBytes(uri.getQueryParameter("dragId"), uri.getQueryParameter("index"))
                                return if (bytes != null && bytes.isNotEmpty()) {
                                    WebResourceResponse(
                                        "image/jpeg",
                                        null,
                                        200,
                                        "OK",
                                        mapOf("Cache-Control" to "no-store"),
                                        ByteArrayInputStream(bytes)
                                    )
                                } else {
                                    WebResourceResponse("text/plain", "UTF-8", 404, "Not Found", emptyMap(), ByteArrayInputStream(ByteArray(0)))
                                }
                            }
                            if (reqPath == "/local/media") {
                                val file = FileRepository.strictResolve(uri.getQueryParameter("path"))
                                if (file == null || !file.exists() || !file.isFile) {
                                    return WebResourceResponse("text/plain", "UTF-8", 404, "Not Found", emptyMap(), ByteArrayInputStream(ByteArray(0)))
                                }
                                return try {
                                    val mime = FileRepository.mimeOf(file.name)
                                    val fileLen = file.length()
                                    val rangeHeader = request.requestHeaders?.entries
                                        ?.firstOrNull { it.key.equals("Range", ignoreCase = true) }?.value
                                    var start = 0L
                                    var end = if (fileLen > 0L) fileLen - 1L else 0L
                                    var partial = false
                                    if (rangeHeader != null && rangeHeader.startsWith("bytes=") && fileLen > 0L) {
                                        val spec = rangeHeader.substring(6).trim()
                                        val dash = spec.indexOf('-')
                                        if (dash >= 0) {
                                            val a = spec.substring(0, dash).trim()
                                            val b = spec.substring(dash + 1).trim()
                                            val parsedStart = if (a.isNotEmpty()) a.toLongOrNull() ?: 0L else 0L
                                            val parsedEnd = if (b.isNotEmpty()) minOf(fileLen - 1L, b.toLongOrNull() ?: (fileLen - 1L)) else fileLen - 1L
                                            if (parsedStart in 0..parsedEnd && parsedStart < fileLen) {
                                                start = parsedStart
                                                end = parsedEnd
                                                partial = true
                                            }
                                        }
                                    }
                                    val contentLen = if (fileLen == 0L) 0L else (end - start + 1L)
                                    val headers = HashMap<String, String>()
                                    headers["Accept-Ranges"] = "bytes"
                                    headers["Content-Length"] = contentLen.toString()
                                    if (partial) {
                                        headers["Content-Range"] = "bytes $start-$end/$fileLen"
                                    }
                                    val stream: InputStream = if (contentLen > 0L) {
                                        BoundedRafInputStream(RandomAccessFile(file, "r"), start, contentLen)
                                    } else {
                                        ByteArrayInputStream(ByteArray(0))
                                    }
                                    WebResourceResponse(
                                        mime,
                                        null,
                                        if (partial) 206 else 200,
                                        if (partial) "Partial Content" else "OK",
                                        headers,
                                        stream
                                    )
                                } catch (_: Exception) {
                                    WebResourceResponse("text/plain", "UTF-8", 500, "Error", emptyMap(), ByteArrayInputStream(ByteArray(0)))
                                }
                            }
                            return WebResourceResponse("text/plain", "UTF-8", 404, "Not Found", emptyMap(), ByteArrayInputStream(ByteArray(0)))
                        }

                        override fun shouldOverrideUrlLoading(view: WebView?, request: WebResourceRequest?): Boolean {
                            val url = request?.url?.toString() ?: return true
                            return url != APP_ENTRY_URL
                        }

                        @Suppress("DEPRECATION")
                        override fun shouldOverrideUrlLoading(view: WebView?, url: String?): Boolean {
                            return url != APP_ENTRY_URL
                        }

                        override fun onPageFinished(view: WebView?, url: String?) {
                            if (url == APP_ENTRY_URL) {
                                pageReady.value = true
                                pushStatus()
                            }
                        }
                    }

                    webViewHolder.value = this
                    loadUrl(APP_ENTRY_URL)
                }
            }
        )
    }
}
