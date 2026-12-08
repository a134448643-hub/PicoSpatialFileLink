package io.github.picospatiallink.files;

import android.content.Context;
import android.media.MediaScannerConnection;
import android.os.Environment;
import android.os.StatFs;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.io.OutputStream;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.Comparator;
import java.util.HashSet;
import java.util.List;
import java.util.Locale;
import java.util.Set;
import java.util.UUID;

public class FileRepository {
    private static final int MAX_CATEGORY_ITEMS = 1200;

    private static final Set<String> IMAGE_EXT = new HashSet<>(Arrays.asList("png", "jpg", "jpeg", "webp", "gif", "bmp", "heic"));
    private static final Set<String> VIDEO_EXT = new HashSet<>(Arrays.asList("mp4", "mkv", "mov", "webm", "avi", "m4v", "3gp"));
    private static final Set<String> AUDIO_EXT = new HashSet<>(Arrays.asList("mp3", "wav", "flac", "m4a", "ogg", "aac", "opus"));
    private static final Set<String> DOC_EXT = new HashSet<>(Arrays.asList("pdf", "txt", "md", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "json", "csv", "xml", "log"));
    private static final Set<String> ARCHIVE_EXT = new HashSet<>(Arrays.asList("zip", "rar", "7z", "tar", "gz", "tgz"));

    public static File getRootDir() {
        File dir = Environment.getExternalStorageDirectory();
        return (dir != null && dir.exists()) ? dir : new File("/sdcard");
    }

    public static String extOf(String name) {
        if (name == null) return "";
        int dot = name.lastIndexOf('.');
        if (dot < 0 || dot == name.length() - 1) return "";
        return name.substring(dot + 1).toLowerCase(Locale.ROOT);
    }

    public static String kindOf(File f) {
        if (f.isDirectory()) return "folder";
        String ext = extOf(f.getName());
        if (IMAGE_EXT.contains(ext)) return "image";
        if (VIDEO_EXT.contains(ext)) return "video";
        if (AUDIO_EXT.contains(ext)) return "audio";
        if ("apk".equals(ext)) return "apk";
        if (ARCHIVE_EXT.contains(ext)) return "archive";
        if (DOC_EXT.contains(ext)) return "doc";
        return "file";
    }

    public static String mimeOf(String name) {
        String ext = extOf(name);
        switch (ext) {
            case "png": return "image/png";
            case "jpg":
            case "jpeg": return "image/jpeg";
            case "webp": return "image/webp";
            case "gif": return "image/gif";
            case "bmp": return "image/bmp";
            case "heic": return "image/heic";
            case "mp4":
            case "m4v": return "video/mp4";
            case "mkv": return "video/x-matroska";
            case "mov": return "video/quicktime";
            case "webm": return "video/webm";
            case "avi": return "video/x-msvideo";
            case "mp3": return "audio/mpeg";
            case "wav": return "audio/wav";
            case "flac": return "audio/flac";
            case "m4a": return "audio/mp4";
            case "ogg": return "audio/ogg";
            case "apk": return "application/vnd.android.package-archive";
            case "pdf": return "application/pdf";
            case "txt":
            case "md":
            case "log": return "text/plain";
            case "json": return "application/json";
            case "zip": return "application/zip";
            default: return "application/octet-stream";
        }
    }

    /**
     * Browse-only resolver: falls back to shared storage root for read/list views.
     * NEVER use for destructive/write/move/export operations — use strictResolve() instead!
     */
    public static File safeResolve(String rawPath) {
        File strict = strictResolve(rawPath);
        return strict != null ? strict : getRootDir();
    }

    /**
     * Strict resolver for write/rename/move/delete/export operations.
     * Returns null when path is empty, invalid, or escapes canonical shared storage root.
     */
    public static File strictResolve(String rawPath) {
        if (rawPath == null || rawPath.trim().isEmpty()) return null;
        try {
            File canonRoot = getRootDir().getCanonicalFile();
            File target = new File(rawPath.trim()).getCanonicalFile();
            if (target.equals(canonRoot) || target.getPath().startsWith(canonRoot.getPath() + File.separator)) {
                return target;
            }
        } catch (Exception ignored) {}
        return null;
    }

    public static boolean isRootDir(File f) {
        if (f == null) return true;
        try {
            return f.getCanonicalFile().equals(getRootDir().getCanonicalFile());
        } catch (Exception e) {
            return true;
        }
    }

    public static File getHubDir() {
        File dir = new File(getRootDir(), "文件互通");
        if (!dir.exists()) dir.mkdirs();
        return dir;
    }

    public static String defaultDropDir(String category, String currentPath) {
        File root = getRootDir();
        if ("all".equals(category)) {
            File cur = safeResolve(currentPath);
            if (cur.exists() && cur.isDirectory()) return cur.getAbsolutePath();
            return root.getAbsolutePath();
        }
        String sub;
        switch (category == null ? "" : category) {
            case "images": sub = "Pictures"; break;
            case "videos":
            case "captures": sub = "Movies"; break;
            case "audio": sub = "Music"; break;
            case "docs": sub = "Documents"; break;
            case "other": return getHubDir().getAbsolutePath();
            case "apk":
            case "archives":
            default: sub = "Download"; break;
        }
        File dir = new File(root, sub);
        if (!dir.exists()) dir.mkdirs();
        return dir.getAbsolutePath();
    }

    public static File smartDirForFile(String relPath, String fileName) {
        // Keep nested folders intact inside the dedicated "文件互通" folder
        if (relPath != null && relPath.replace('\\', '/').contains("/")) {
            return getHubDir();
        }
        String ext = extOf(fileName);
        if (IMAGE_EXT.contains(ext)) {
            File d = new File(getRootDir(), "Pictures");
            if (!d.exists()) d.mkdirs();
            return d;
        }
        if (VIDEO_EXT.contains(ext)) {
            File d = new File(getRootDir(), "Movies");
            if (!d.exists()) d.mkdirs();
            return d;
        }
        if (AUDIO_EXT.contains(ext)) {
            File d = new File(getRootDir(), "Music");
            if (!d.exists()) d.mkdirs();
            return d;
        }
        if (DOC_EXT.contains(ext)) {
            File d = new File(getRootDir(), "Documents");
            if (!d.exists()) d.mkdirs();
            return d;
        }
        if ("apk".equals(ext) || ARCHIVE_EXT.contains(ext)) {
            File d = new File(getRootDir(), "Download");
            if (!d.exists()) d.mkdirs();
            return d;
        }
        return getHubDir();
    }

    public static String categoryLabelForFile(String relPath, String fileName) {
        if (relPath != null && relPath.replace('\\', '/').contains("/")) return "文件夹";
        String ext = extOf(fileName);
        if (IMAGE_EXT.contains(ext)) return "图片";
        if (VIDEO_EXT.contains(ext)) return "视频";
        if (AUDIO_EXT.contains(ext)) return "音频";
        if (DOC_EXT.contains(ext)) return "文档";
        if ("apk".equals(ext)) return "安装包";
        if (ARCHIVE_EXT.contains(ext)) return "压缩包";
        return "其他";
    }

    public static JSONObject getStorageInfo() {
        JSONObject info = new JSONObject();
        try {
            File root = getRootDir();
            StatFs stat = new StatFs(root.getAbsolutePath());
            long total = stat.getTotalBytes();
            long free = stat.getAvailableBytes();
            info.put("total", total);
            info.put("free", free);
            info.put("used", Math.max(0L, total - free));
        } catch (Exception ignored) {}
        return info;
    }

    public static JSONObject listFiles(String category, String dirPath, String sortBy, boolean desc) {
        JSONObject res = new JSONObject();
        File root = getRootDir();
        List<File> files = new ArrayList<>();
        try {
            if ("all".equals(category)) {
                File dir = safeResolve(dirPath);
                if (!dir.exists() || !dir.isDirectory()) dir = root;
                res.put("path", dir.getAbsolutePath());
                res.put("root", root.getAbsolutePath());
                File[] arr = dir.listFiles();
                if (arr != null) {
                    for (File f : arr) {
                        if (f == null || f.getName().startsWith(".")) continue;
                        files.add(f);
                    }
                }
            } else {
                res.put("path", root.getAbsolutePath());
                res.put("root", root.getAbsolutePath());
                collectByCategory(root, category, files, 0);
            }

            final String by = sortBy == null ? "time" : sortBy;
            final boolean isDesc = desc;
            Collections.sort(files, new Comparator<File>() {
                @Override
                public int compare(File a, File b) {
                    if ("all".equals(category) && a.isDirectory() != b.isDirectory()) {
                        return a.isDirectory() ? -1 : 1;
                    }
                    int cmp;
                    if ("name".equals(by)) {
                        cmp = a.getName().compareToIgnoreCase(b.getName());
                    } else if ("size".equals(by)) {
                        cmp = Long.compare(a.length(), b.length());
                    } else {
                        cmp = Long.compare(a.lastModified(), b.lastModified());
                    }
                    return isDesc ? -cmp : cmp;
                }
            });

            JSONArray arr = new JSONArray();
            for (File f : files) {
                JSONObject item = new JSONObject();
                String kind = kindOf(f);
                item.put("name", f.getName());
                item.put("path", f.getAbsolutePath());
                item.put("isDir", f.isDirectory());
                item.put("kind", kind);
                item.put("bytes", f.isDirectory() ? 0L : f.length());
                item.put("modified", f.lastModified());
                item.put("hasThumb", "image".equals(kind) || "video".equals(kind));
                arr.put(item);
            }
            res.put("items", arr);
        } catch (Exception e) {
            try { res.put("error", e.getMessage()); } catch (Exception ignored) {}
        }
        return res;
    }

    private static void collectByCategory(File dir, String category, List<File> out, int depth) {
        if (dir == null || depth > 5 || out.size() >= MAX_CATEGORY_ITEMS) return;
        File[] list = dir.listFiles();
        if (list == null) return;
        for (File f : list) {
            if (out.size() >= MAX_CATEGORY_ITEMS) return;
            if (f == null) continue;
            String name = f.getName();
            if (name.startsWith(".")) continue;
            if (f.isDirectory()) {
                if ("Android".equalsIgnoreCase(name) && depth == 0) continue;
                collectByCategory(f, category, out, depth + 1);
            } else if (matchesCategory(f, category)) {
                out.add(f);
            }
        }
    }

    private static boolean matchesCategory(File f, String category) {
        String kind = kindOf(f);
        if ("images".equals(category)) return "image".equals(kind);
        if ("videos".equals(category)) return "video".equals(kind);
        if ("audio".equals(category)) return "audio".equals(kind);
        if ("docs".equals(category)) return "doc".equals(kind);
        if ("archives".equals(category)) return "archive".equals(kind);
        if ("apk".equals(category)) return "apk".equals(kind);
        if ("other".equals(category)) return "file".equals(kind);
        if ("captures".equals(category)) {
            if (!"image".equals(kind) && !"video".equals(kind)) return false;
            String p = f.getAbsolutePath().toLowerCase(Locale.ROOT);
            return p.contains("screenshot") || p.contains("screenrecord") || p.contains("capture") || p.contains("/dcim/") || p.contains("/movies/");
        }
        return true;
    }

    public static List<JSONObject> expandForExport(List<String> rawPaths) {
        return expandForExport(rawPaths, null);
    }

    public static List<JSONObject> expandForExport(List<String> rawPaths, List<String> outDirs) {
        List<JSONObject> result = new ArrayList<>();
        if (rawPaths == null) return result;
        for (String raw : rawPaths) {
            File f = strictResolve(raw);
            if (f == null || !f.exists() || isRootDir(f)) continue;
            walkExport(f, "", result, outDirs);
        }
        return result;
    }

    private static void walkExport(File f, String prefix, List<JSONObject> out, List<String> outDirs) {
        if (out.size() >= 2000) return;
        String rel = prefix.isEmpty() ? f.getName() : prefix + "/" + f.getName();
        if (f.isDirectory()) {
            if (outDirs != null && outDirs.size() < 1000) outDirs.add(rel);
            File[] children = f.listFiles();
            if (children == null) return;
            for (File c : children) {
                if (c != null && !c.getName().startsWith(".")) walkExport(c, rel, out, outDirs);
            }
        } else if (f.isFile()) {
            try {
                JSONObject obj = new JSONObject();
                obj.put("path", f.getAbsolutePath());
                obj.put("name", f.getName());
                obj.put("relativePath", rel);
                obj.put("bytes", f.length());
                out.add(obj);
            } catch (Exception ignored) {}
        }
    }

    public static File ensureRelativeDir(File destRoot, String relDir) {
        if (destRoot == null || relDir == null || relDir.trim().isEmpty()) return destRoot;
        String norm = relDir.replace('\\', '/');
        String[] parts = norm.split("/");
        File dir = destRoot;
        for (String p : parts) {
            if (p == null || p.isEmpty() || ".".equals(p) || "..".equals(p)) continue;
            dir = new File(dir, p.replaceAll("[<>:\"|?*]", "_"));
        }
        if (!dir.exists()) dir.mkdirs();
        return dir;
    }

    public static File uniqueFile(File destRoot, String relPath) {
        String norm = (relPath == null ? "file" : relPath).replace('\\', '/');
        String[] parts = norm.split("/");
        List<String> safe = new ArrayList<>();
        for (String p : parts) {
            if (p == null || p.isEmpty() || ".".equals(p) || "..".equals(p)) continue;
            safe.add(p.replaceAll("[<>:\"|?*]", "_"));
        }
        if (safe.isEmpty()) safe.add("file");
        File dir = destRoot;
        for (int i = 0; i < safe.size() - 1; i++) dir = new File(dir, safe.get(i));
        if (!dir.exists()) dir.mkdirs();

        String name = safe.get(safe.size() - 1);
        int dot = name.lastIndexOf('.');
        String stem = dot > 0 ? name.substring(0, dot) : name;
        String ext = dot > 0 ? name.substring(dot) : "";
        File candidate = new File(dir, name);
        int idx = 2;
        while (candidate.exists()) {
            candidate = new File(dir, stem + "_" + idx + ext);
            idx++;
        }
        return candidate;
    }

    public static JSONObject renamePath(Context context, String rawPath, String rawNewName) {
        JSONObject res = new JSONObject();
        try {
            File src = strictResolve(rawPath);
            if (src == null || !src.exists() || isRootDir(src)) {
                throw new Exception("源文件不存在或不可重命名");
            }
            String clean = (rawNewName == null ? "" : rawNewName.trim()).replaceAll("[/\\\\<>:\"|?*]", "_");
            if (clean.isEmpty() || ".".equals(clean) || "..".equals(clean)) {
                throw new Exception("名称不能为空");
            }
            File parent = src.getParentFile();
            if (parent == null) throw new Exception("无效父目录");
            File dst = new File(parent, clean);
            if (dst.equals(src)) {
                res.put("ok", true);
                res.put("path", src.getAbsolutePath());
                res.put("name", src.getName());
                return res;
            }
            if (dst.exists()) {
                throw new Exception("已存在同名文件或文件夹");
            }
            if (!src.renameTo(dst)) {
                throw new Exception("重命名失败，请检查权限");
            }
            List<String> scanList = new ArrayList<>();
            scanList.add(src.getAbsolutePath());
            scanList.add(dst.getAbsolutePath());
            scanMedia(context, scanList);
            res.put("ok", true);
            res.put("path", dst.getAbsolutePath());
            res.put("name", dst.getName());
        } catch (Exception e) {
            try {
                res.put("ok", false);
                res.put("error", e.getMessage() != null ? e.getMessage() : "重命名失败");
            } catch (Exception ignored) {}
        }
        return res;
    }

    private static final int MOVE_OK = 1;
    private static final int MOVE_COPIED_SOURCE_KEPT = 2;
    private static final int MOVE_FAILED = 0;

    public static JSONObject movePaths(Context context, List<String> rawPaths, String rawTargetDir) {
        JSONObject res = new JSONObject();
        try {
            File targetDir = strictResolve(rawTargetDir);
            if (targetDir == null || !targetDir.exists() || !targetDir.isDirectory()) {
                throw new Exception("目标文件夹不存在或路径无效");
            }
            String targetCanon = targetDir.getCanonicalPath();
            int moved = 0;
            int copiedOnly = 0;
            int skippedSame = 0;
            String firstErr = "";
            List<String> scanList = new ArrayList<>();

            if (rawPaths != null) {
                for (String raw : rawPaths) {
                    File src = strictResolve(raw);
                    if (src == null || !src.exists() || isRootDir(src)) {
                        if (firstErr.isEmpty()) firstErr = "包含无效路径，已跳过";
                        continue;
                    }
                    String srcCanon = src.getCanonicalPath();
                    if (src.isDirectory() && (targetCanon.equals(srcCanon) || targetCanon.startsWith(srcCanon + File.separator))) {
                        if (firstErr.isEmpty()) firstErr = "不能将文件夹移动到自身或其子目录中";
                        continue;
                    }
                    File parent = src.getParentFile();
                    if (parent != null && parent.getCanonicalPath().equals(targetCanon)) {
                        skippedSame++;
                        continue;
                    }
                    File dst = uniqueFile(targetDir, src.getName());
                    int status = moveFileOrDir(src, dst);
                    if (status == MOVE_OK) {
                        moved++;
                        scanList.add(src.getAbsolutePath());
                        scanList.add(dst.getAbsolutePath());
                    } else if (status == MOVE_COPIED_SOURCE_KEPT) {
                        copiedOnly++;
                        scanList.add(dst.getAbsolutePath());
                        if (firstErr.isEmpty()) firstErr = "已复制到目标文件夹，但原文件未能删除：" + src.getName();
                    } else if (firstErr.isEmpty()) {
                        firstErr = "移动失败：" + src.getName();
                    }
                }
            }

            if (!scanList.isEmpty()) scanMedia(context, scanList);
            if (moved > 0 && copiedOnly == 0) {
                res.put("ok", true);
                res.put("moved", moved);
                if (!firstErr.isEmpty()) res.put("warning", firstErr);
            } else if (copiedOnly > 0) {
                res.put("ok", false);
                res.put("moved", moved + copiedOnly);
                res.put("error", firstErr);
            } else if (skippedSame > 0 && firstErr.isEmpty()) {
                res.put("ok", false);
                res.put("error", "文件已在目标文件夹中");
            } else {
                res.put("ok", false);
                res.put("error", firstErr.isEmpty() ? "未移动任何文件" : firstErr);
            }
        } catch (Exception e) {
            try {
                res.put("ok", false);
                res.put("error", e.getMessage() != null ? e.getMessage() : "移动失败");
            } catch (Exception ignored) {}
        }
        return res;
    }

    private static int moveFileOrDir(File src, File dst) {
        if (!dst.exists() && src.renameTo(dst)) return MOVE_OK;
        File parentDir = dst.getParentFile();
        if (parentDir == null) return MOVE_FAILED;
        File staging = new File(parentDir, ".mv_" + UUID.randomUUID().toString().replace("-", ""));
        try {
            if (!copyRecursive(src, staging)) {
                deleteRecursive(staging);
                return MOVE_FAILED;
            }
            File finalDst = dst.exists() ? uniqueFile(parentDir, dst.getName()) : dst;
            if (!staging.renameTo(finalDst)) {
                deleteRecursive(staging);
                return MOVE_FAILED;
            }
            if (deleteRecursive(src)) return MOVE_OK;
            return MOVE_COPIED_SOURCE_KEPT;
        } catch (Exception ignored) {
            try { deleteRecursive(staging); } catch (Exception ignored2) {}
            return MOVE_FAILED;
        }
    }

    private static boolean copyRecursive(File src, File dst) throws Exception {
        if (src.isDirectory()) {
            if (!dst.exists() && !dst.mkdirs()) return false;
            File[] children = src.listFiles();
            if (children == null) return false;
            for (File c : children) {
                if (c == null) continue;
                if (!copyRecursive(c, new File(dst, c.getName()))) return false;
            }
            return true;
        }
        File parent = dst.getParentFile();
        if (parent != null && !parent.exists() && !parent.mkdirs()) return false;
        long expected = src.length();
        long written = 0L;
        try (InputStream is = new FileInputStream(src); OutputStream os = new FileOutputStream(dst)) {
            byte[] buf = new byte[65536];
            int n;
            while ((n = is.read(buf)) >= 0) {
                os.write(buf, 0, n);
                written += n;
            }
            os.flush();
        }
        return written == expected;
    }

    public static boolean deleteRecursive(File f) {
        if (f == null || !f.exists()) return false;
        if (f.isDirectory()) {
            File[] children = f.listFiles();
            if (children != null) {
                for (File c : children) deleteRecursive(c);
            }
        }
        return f.delete();
    }

    public static void scanMedia(Context context, List<String> paths) {
        if (context == null || paths == null || paths.isEmpty()) return;
        try {
            MediaScannerConnection.scanFile(context.getApplicationContext(), paths.toArray(new String[0]), null, null);
        } catch (Exception ignored) {}
    }
}
