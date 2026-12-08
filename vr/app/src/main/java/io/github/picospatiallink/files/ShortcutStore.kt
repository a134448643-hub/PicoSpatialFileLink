package io.github.picospatiallink.files

import android.content.Context
import org.json.JSONArray
import org.json.JSONObject

/**
 * Persists user-pinned PC destination folders ("电脑快捷目录") and custom VR folders ("头显快捷位置").
 */
class ShortcutStore(context: Context) {
    private val prefs = context.getSharedPreferences("file_link_shortcuts_v1", Context.MODE_PRIVATE)

    fun getAllJson(): JSONObject {
        return JSONObject().apply {
            put("pcShortcuts", getPcShortcuts())
            put("vrShortcuts", getVrShortcuts())
        }
    }

    fun getPcShortcuts(): JSONArray {
        val raw = prefs.getString("pc_shortcuts", "[]") ?: "[]"
        return try { JSONArray(raw) } catch (_: Exception) { JSONArray() }
    }

    fun addPcShortcut(path: String, label: String): JSONArray {
        val cleanPath = path.trim()
        if (cleanPath.isEmpty()) return getPcShortcuts()
        val cleanLabel = label.trim().ifEmpty { cleanPath.substringAfterLast('\\').substringAfterLast('/').ifEmpty { cleanPath } }
        val arr = getPcShortcuts()
        val next = JSONArray()
        for (i in 0 until arr.length()) {
            val item = arr.optJSONObject(i) ?: continue
            if (!item.optString("path", "").equals(cleanPath, ignoreCase = true)) {
                next.put(item)
            }
        }
        next.put(JSONObject().apply {
            put("path", cleanPath)
            put("label", cleanLabel)
        })
        prefs.edit().putString("pc_shortcuts", next.toString()).apply()
        return next
    }

    fun removePcShortcut(path: String): JSONArray {
        val arr = getPcShortcuts()
        val next = JSONArray()
        for (i in 0 until arr.length()) {
            val item = arr.optJSONObject(i) ?: continue
            if (!item.optString("path", "").equals(path, ignoreCase = true)) {
                next.put(item)
            }
        }
        prefs.edit().putString("pc_shortcuts", next.toString()).apply()
        return next
    }

    fun getVrShortcuts(): JSONArray {
        val hubPath = FileRepository.getHubDir().absolutePath
        val raw = prefs.getString("vr_shortcuts", null)
        if (raw != null) {
            try {
                val arr = JSONArray(raw)
                // Ensure dedicated "文件互通" folder is always pinned first
                var hasHub = false
                for (i in 0 until arr.length()) {
                    if (arr.optJSONObject(i)?.optString("path", "") == hubPath) {
                        hasHub = true
                        break
                    }
                }
                if (hasHub) return arr
                val next = JSONArray()
                next.put(JSONObject().apply { put("path", hubPath); put("label", "文件互通"); put("builtin", true) })
                for (i in 0 until arr.length()) next.put(arr.get(i))
                prefs.edit().putString("vr_shortcuts", next.toString()).apply()
                return next
            } catch (_: Exception) {}
        }
        val root = FileRepository.getRootDir().absolutePath
        return JSONArray().apply {
            put(JSONObject().apply { put("path", hubPath); put("label", "文件互通"); put("builtin", true) })
            put(JSONObject().apply { put("path", root); put("label", "共享存储"); put("builtin", true) })
            put(JSONObject().apply { put("path", "$root/Download"); put("label", "下载"); put("builtin", true) })
            put(JSONObject().apply { put("path", "$root/Pictures"); put("label", "相册"); put("builtin", true) })
            put(JSONObject().apply { put("path", "$root/Movies"); put("label", "视频目录"); put("builtin", true) })
        }
    }

    fun addVrShortcut(path: String, label: String): JSONArray {
        val resolved = FileRepository.safeResolve(path).absolutePath
        val cleanLabel = label.trim().ifEmpty { resolved.substringAfterLast('/').ifEmpty { "目录" } }
        val arr = getVrShortcuts()
        val next = JSONArray()
        var exists = false
        for (i in 0 until arr.length()) {
            val item = arr.optJSONObject(i) ?: continue
            if (item.optString("path", "") == resolved) exists = true
            next.put(item)
        }
        if (!exists) {
            next.put(JSONObject().apply {
                put("path", resolved)
                put("label", cleanLabel)
                put("builtin", false)
            })
        }
        prefs.edit().putString("vr_shortcuts", next.toString()).apply()
        return next
    }

    fun removeVrShortcut(path: String): JSONArray {
        val arr = getVrShortcuts()
        val next = JSONArray()
        for (i in 0 until arr.length()) {
            val item = arr.optJSONObject(i) ?: continue
            if (item.optString("path", "") != path || item.optBoolean("builtin", false)) {
                next.put(item)
            }
        }
        prefs.edit().putString("vr_shortcuts", next.toString()).apply()
        return next
    }
}
