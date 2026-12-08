package io.github.picospatiallink.files;

import android.content.Context;
import android.content.SharedPreferences;
import android.os.Build;
import android.system.ErrnoException;
import android.system.Os;
import android.system.OsConstants;
import android.util.Log;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.BufferedReader;
import java.io.File;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.NetworkInterface;
import java.net.URL;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
import java.nio.file.FileAlreadyExistsException;
import java.nio.file.Files;
import java.security.MessageDigest;
import javax.crypto.Mac;
import javax.crypto.spec.SecretKeySpec;
import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import java.util.UUID;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicLong;

public class PcBridgeClient {
    public static final int DEFAULT_PC_PORT = 19765;

    public interface EventCallback {
        void onConnectionChanged(boolean connected, String hostName, String pcHost);
        void onBridgeEvent(String eventName, JSONObject data);
    }

    private static final Object COMMIT_LOCK = new Object();

    private final Context context;
    private final LocalServer localServer;
    private final EventCallback callback;
    private final ExecutorService ioPool = Executors.newCachedThreadPool();
    private final ExecutorService selExecutor = Executors.newSingleThreadExecutor();
    private final AtomicLong vrSelectionSeq = new AtomicLong(0L);
    private final String deviceId;
    private final String deviceName;

    private volatile boolean running = false;
    private volatile boolean connected = false;
    private final AtomicBoolean pairingLock = new AtomicBoolean(false);
    private volatile long pairDeniedUntilMs = 0L;
    private volatile String pcHost = "";
    private volatile int pcPort = DEFAULT_PC_PORT;
    private volatile String pcToken = "";
    private volatile String hostName = "";
    private volatile HttpURLConnection activeSseConn = null;
    private volatile HttpURLConnection activeImportConn = null;
    private volatile String cancelledImportDragId = "";
    private volatile long lastPointerSentAt = 0L;
    private volatile boolean lastPointerInside = false;

    public PcBridgeClient(Context context, LocalServer localServer, EventCallback callback) {
        this.context = context.getApplicationContext();
        this.localServer = localServer;
        this.callback = callback;
        this.deviceId = loadOrCreateDeviceId(this.context);
        this.deviceName = (Build.MODEL != null && !Build.MODEL.trim().isEmpty()) ? Build.MODEL.trim() : "PICO 头显";
    }

    private static String loadOrCreateDeviceId(Context ctx) {
        try {
            SharedPreferences sp = ctx.getSharedPreferences("file_link_device_v1", Context.MODE_PRIVATE);
            String id = sp.getString("device_id", null);
            if (id != null && !id.trim().isEmpty()) return id;
            id = "pico-" + UUID.randomUUID().toString().replace("-", "");
            sp.edit().putString("device_id", id).apply();
            return id;
        } catch (Exception e) {
            return "pico-" + UUID.randomUUID().toString().replace("-", "");
        }
    }

    public boolean isConnected() { return connected; }
    public String getHostName() { return hostName; }
    public String getPcHost() { return pcHost; }

    public synchronized void start() {
        if (running) return;
        running = true;
        Thread probeThread = new Thread(this::autoProbeLoop, "FileLinkProbe");
        probeThread.setDaemon(true);
        probeThread.start();
    }

    public synchronized void stop() {
        running = false;
        disconnectSse();
        selExecutor.shutdownNow();
        ioPool.shutdownNow();
    }

    public void onPcHello(JSONObject payload, String remoteIp) {
        if (!running || payload == null || connected) return;
        ioPool.execute(() -> {
            try {
                int port = payload.optInt("pcPort", DEFAULT_PC_PORT);
                List<String> candidates = new ArrayList<>();
                if (remoteIp != null && !remoteIp.isEmpty() && !"127.0.0.1".equals(remoteIp)) candidates.add(remoteIp);
                JSONArray ips = payload.optJSONArray("pcIps");
                if (ips != null) {
                    for (int i = 0; i < ips.length(); i++) {
                        String ip = ips.optString(i, "");
                        if (!ip.isEmpty() && !candidates.contains(ip)) candidates.add(ip);
                    }
                }
                if (!candidates.contains("127.0.0.1")) candidates.add("127.0.0.1");

                for (String host : candidates) {
                    if (connected || !running) return;
                    if (tryPairAndConnect(host, port)) return;
                }
            } catch (Exception ignored) {}
        });
    }

    private void autoProbeLoop() {
        while (running) {
            try {
                if (!connected) {
                    if (!pcHost.isEmpty() && !"127.0.0.1".equals(pcHost)) {
                        tryPairAndConnect(pcHost, pcPort);
                    }
                    if (!connected) {
                        tryPairAndConnect("127.0.0.1", DEFAULT_PC_PORT);
                    }
                }
                Thread.sleep(3000);
            } catch (InterruptedException e) {
                break;
            } catch (Exception ignored) {}
        }
    }

    private boolean tryPairAndConnect(String host, int port) {
        if (connected || !running) return false;
        if (System.currentTimeMillis() < pairDeniedUntilMs) return false;
        if (!pairingLock.compareAndSet(false, true)) return false;

        try {
            if (connected || !running) return false;
            JSONObject ping = pingPc(host, port);
            if (ping == null || !ping.optBoolean("ok", false)) return false;

            // Obtain authorized session token via HMAC challenge-response (never sends pairSecret in plaintext on reconnect!)
            String pingHostName = ping.optString("hostName", "").trim();
            String pairChallenge = ping.optString("pairChallenge", "").trim();
            String secretKey = pingHostName.isEmpty() ? host : pingHostName;
            String savedSecret = loadPairSecret(secretKey);
            if (savedSecret.isEmpty() && !host.equals(secretKey)) savedSecret = loadPairSecret(host);
            String pairProof = (!savedSecret.isEmpty() && !pairChallenge.isEmpty())
                    ? hmacSha256Hex(savedSecret, deviceId + "|" + pairChallenge)
                    : "";

            JSONObject pairRes = requestPairToken(host, port, pairChallenge, pairProof);
            if (pairRes == null) return false;
            if (pairRes.optBoolean("denied", false)) {
                savePairSecret(secretKey, "");
                if (!host.equals(secretKey)) savePairSecret(host, "");
                pairDeniedUntilMs = System.currentTimeMillis() + 15000L;
                try {
                    JSONObject ev = new JSONObject();
                    ev.put("reason", "电脑端已拒绝连接授权");
                    callback.onBridgeEvent("pair-denied", ev);
                } catch (Exception ignored) {}
                return false;
            }
            String token = pairRes.optString("token", "");
            if (token.isEmpty()) return false;
            String newSecret = pairRes.optString("pairSecret", "").trim();
            String pcProof = pairRes.optString("pcProof", "").trim();
            String name = pairRes.optString("hostName", pingHostName.isEmpty() ? "电脑" : pingHostName);

            if (!newSecret.isEmpty()) {
                savePairSecret(name.isEmpty() ? secretKey : name, newSecret);
                if (!secretKey.equals(name)) savePairSecret(secretKey, newSecret);
                if (!host.equals(name) && !host.equals(secretKey)) savePairSecret(host, newSecret);
            } else if (!savedSecret.isEmpty() && !pairChallenge.isEmpty()) {
                // Verify PC identity using mutual HMAC proof before trusting session token
                String expectedPcProof = hmacSha256Hex(savedSecret, "pc|" + pairChallenge + "|" + token);
                if (expectedPcProof.isEmpty() || !MessageDigest.isEqual(
                        expectedPcProof.getBytes(StandardCharsets.US_ASCII),
                        pcProof.getBytes(StandardCharsets.US_ASCII))) {
                    return false;
                }
            }
            connectToPc(host, port, token, name);
            // Hold pairingLock briefly until SSE connects so concurrent hello/probe threads cannot fire duplicate pair requests!
            long waitDeadline = System.currentTimeMillis() + 2000L;
            while (running && !connected && System.currentTimeMillis() < waitDeadline) {
                try { Thread.sleep(40); } catch (InterruptedException ignored) { break; }
            }
            return true;
        } finally {
            pairingLock.set(false);
        }
    }

    private static String hmacSha256Hex(String secret, String message) {
        try {
            Mac mac = Mac.getInstance("HmacSHA256");
            mac.init(new SecretKeySpec(secret.getBytes(StandardCharsets.UTF_8), "HmacSHA256"));
            byte[] raw = mac.doFinal(message.getBytes(StandardCharsets.UTF_8));
            StringBuilder sb = new StringBuilder(raw.length * 2);
            for (byte b : raw) sb.append(String.format("%02x", b & 0xff));
            return sb.toString();
        } catch (Exception e) {
            return "";
        }
    }

    private String loadPairSecret(String hostKey) {
        try {
            SharedPreferences sp = context.getSharedPreferences("file_link_device_v1", Context.MODE_PRIVATE);
            String s = sp.getString("pair_secret_" + hostKey, "");
            return s != null ? s.trim() : "";
        } catch (Exception e) {
            return "";
        }
    }

    private void savePairSecret(String hostKey, String secret) {
        try {
            SharedPreferences sp = context.getSharedPreferences("file_link_device_v1", Context.MODE_PRIVATE);
            if (secret == null || secret.isEmpty()) {
                sp.edit().remove("pair_secret_" + hostKey).commit();
            } else {
                sp.edit().putString("pair_secret_" + hostKey, secret).commit();
            }
        } catch (Exception ignored) {}
    }

    private JSONObject requestPairToken(String host, int port, String pairChallenge, String pairProof) {
        HttpURLConnection conn = null;
        try {
            conn = (HttpURLConnection) new URL("http://" + host + ":" + port + "/api/pair/request").openConnection();
            conn.setRequestMethod("POST");
            conn.setConnectTimeout(2000);
            // Allow up to 45s for the PC user to click Allow on the first-time pairing prompt
            conn.setReadTimeout(45000);
            conn.setDoOutput(true);
            conn.setRequestProperty("Content-Type", "application/json; charset=utf-8");
            JSONObject body = new JSONObject();
            body.put("deviceId", deviceId);
            body.put("deviceName", deviceName);
            if (pairChallenge != null && !pairChallenge.isEmpty()) body.put("pairChallenge", pairChallenge);
            if (pairProof != null && !pairProof.isEmpty()) body.put("pairProof", pairProof);
            byte[] bytes = body.toString().getBytes(StandardCharsets.UTF_8);
            conn.setFixedLengthStreamingMode(bytes.length);
            try (OutputStream os = conn.getOutputStream()) { os.write(bytes); }

            int code = conn.getResponseCode();
            if (code == 403) {
                JSONObject denied = new JSONObject();
                denied.put("denied", true);
                return denied;
            }
            if (code != 200) return null;
            try (BufferedReader br = new BufferedReader(new InputStreamReader(conn.getInputStream(), StandardCharsets.UTF_8))) {
                StringBuilder sb = new StringBuilder();
                String line;
                while ((line = br.readLine()) != null) sb.append(line);
                return new JSONObject(sb.toString());
            }
        } catch (Exception ignored) {
            return null;
        } finally {
            if (conn != null) conn.disconnect();
        }
    }

    private JSONObject pingPc(String host, int port) {
        HttpURLConnection conn = null;
        try {
            conn = (HttpURLConnection) new URL("http://" + host + ":" + port + "/api/ping").openConnection();
            conn.setConnectTimeout(1200);
            conn.setReadTimeout(1500);
            if (conn.getResponseCode() != 200) return null;
            try (BufferedReader br = new BufferedReader(new InputStreamReader(conn.getInputStream(), StandardCharsets.UTF_8))) {
                StringBuilder sb = new StringBuilder();
                String line;
                while ((line = br.readLine()) != null) sb.append(line);
                return new JSONObject(sb.toString());
            }
        } catch (Exception ignored) {
            return null;
        } finally {
            if (conn != null) conn.disconnect();
        }
    }

    private synchronized void connectToPc(String host, int port, String token, String name) {
        if (!running) return;
        if (connected && host.equals(pcHost) && port == pcPort && token.equals(pcToken)) return;
        disconnectSse();
        this.pcHost = host;
        this.pcPort = port;
        this.pcToken = token;
        this.hostName = (name == null || name.isEmpty()) ? "电脑" : name;

        Thread sseThread = new Thread(() -> runSseLoop(host, port, token), "FileLinkSSE");
        sseThread.setDaemon(true);
        sseThread.start();
    }

    private void disconnectSse() {
        HttpURLConnection conn = activeSseConn;
        activeSseConn = null;
        if (conn != null) try { conn.disconnect(); } catch (Exception ignored) {}
        if (connected) {
            connected = false;
            callback.onConnectionChanged(false, "", "");
        }
    }

    private void runSseLoop(String host, int port, String token) {
        HttpURLConnection conn = null;
        try {
            String urlStr = "http://" + host + ":" + port + "/api/events?token=" + URLEncoder.encode(token, "UTF-8");
            conn = (HttpURLConnection) new URL(urlStr).openConnection();
            conn.setConnectTimeout(3000);
            // PC sends ": keepalive" every 15s; 38s timeout eliminates zombie half-open sockets!
            conn.setReadTimeout(38000);
            conn.setRequestProperty("Accept", "text/event-stream");
            activeSseConn = conn;
            if (conn.getResponseCode() != 200) return;

            this.connected = true;
            callback.onConnectionChanged(true, this.hostName, this.pcHost);

            try (BufferedReader br = new BufferedReader(new InputStreamReader(conn.getInputStream(), StandardCharsets.UTF_8))) {
                String eventName = "message";
                StringBuilder dataBuf = new StringBuilder();
                String line;
                while (running && (line = br.readLine()) != null) {
                    if (line.startsWith(":")) continue; // keepalive comment
                    if (line.startsWith("event:")) eventName = line.substring(6).trim();
                    else if (line.startsWith("data:")) {
                        if (dataBuf.length() > 0) dataBuf.append('\n');
                        dataBuf.append(line.substring(5).trim());
                    } else if (line.isEmpty()) {
                        if (dataBuf.length() > 0) {
                            try { callback.onBridgeEvent(eventName, new JSONObject(dataBuf.toString())); } catch (Exception ignored) {}
                            dataBuf.setLength(0);
                        }
                        eventName = "message";
                    }
                }
            }
        } catch (Exception ignored) {
        } finally {
            if (conn != null) try { conn.disconnect(); } catch (Exception ignored) {}
            if (activeSseConn == conn) {
                activeSseConn = null;
                connected = false;
                callback.onConnectionChanged(false, "", "");
            }
        }
    }

    public String buildPcThumbUrl(String dragId, String index) {
        if (!connected || pcHost.isEmpty() || pcToken.isEmpty() || dragId == null || index == null) return null;
        try {
            return "http://" + pcHost + ":" + pcPort + "/api/pc/thumb?token=" + URLEncoder.encode(pcToken, "UTF-8")
                    + "&dragId=" + URLEncoder.encode(dragId, "UTF-8")
                    + "&index=" + URLEncoder.encode(index, "UTF-8");
        } catch (Exception e) { return null; }
    }

    public void notifyPointerInside(boolean inside) {
        if (!connected) return;
        long now = System.currentTimeMillis();
        if (inside == lastPointerInside && (now - lastPointerSentAt) < 120) return;
        lastPointerInside = inside;
        lastPointerSentAt = now;
        ioPool.execute(() -> {
            try {
                JSONObject body = new JSONObject();
                body.put("inside", inside);
                postJson("/api/vr/pointer", body);
            } catch (Exception ignored) {}
        });
    }

    public JSONObject queryPcActiveDirsSync() {
        if (!connected || pcHost.isEmpty() || pcToken.isEmpty()) return null;
        HttpURLConnection conn = null;
        try {
            String urlStr = "http://" + pcHost + ":" + pcPort + "/api/pc/active-dirs?token=" + URLEncoder.encode(pcToken, "UTF-8");
            conn = (HttpURLConnection) new URL(urlStr).openConnection();
            conn.setConnectTimeout(2000);
            conn.setReadTimeout(3500);
            if (conn.getResponseCode() != 200) return null;
            try (BufferedReader br = new BufferedReader(new InputStreamReader(conn.getInputStream(), StandardCharsets.UTF_8))) {
                StringBuilder sb = new StringBuilder();
                String line;
                while ((line = br.readLine()) != null) sb.append(line);
                return new JSONObject(sb.toString());
            }
        } catch (Exception ignored) {
            return null;
        } finally {
            if (conn != null) conn.disconnect();
        }
    }

    private boolean isImportCancelled(String dragId) {
        String c = cancelledImportDragId;
        return "*".equals(c) || (dragId != null && !dragId.isEmpty() && dragId.equals(c));
    }

    public void cancelActiveImport(String dragId) {
        cancelledImportDragId = (dragId != null && !dragId.isEmpty()) ? dragId : "*";
        final HttpURLConnection conn = activeImportConn;
        if (conn != null) {
            ioPool.execute(() -> {
                try { conn.disconnect(); } catch (Exception ignored) {}
            });
        }
    }

    public void cancelActiveVrExport() {
        if (!connected) return;
        ioPool.execute(() -> {
            try {
                postJson("/api/vr/export-cancel", new JSONObject());
            } catch (Exception ignored) {}
        });
    }

    public void acceptPcDrag(String dragId, JSONArray files, JSONArray relativeDirs, String targetDir, String targetLabel, boolean smartCategorize) {
        if (!connected || dragId == null) return;
        final JSONArray safeFiles = files != null ? files : new JSONArray();
        if (safeFiles.length() == 0) return;
        cancelledImportDragId = "";

        ioPool.execute(() -> {
            int total = safeFiles.length();
            int ok = 0;
            String lastErr = "";
            String activeLabel = smartCategorize ? "按类型自动分类" : targetLabel;
            List<String> savedPaths = new ArrayList<>();
            java.util.LinkedHashMap<String, Integer> catCounts = new java.util.LinkedHashMap<>();

            long totalBytes = 0L;
            for (int i = 0; i < total; i++) {
                JSONObject it = safeFiles.optJSONObject(i);
                if (it != null) totalBytes += Math.max(0L, it.optLong("bytes", 0L));
            }
            long bytesDone = 0L;
            long lastEmitAt = 0L;

            try {
                File fixedDestRoot = null;
                if (!smartCategorize) {
                    fixedDestRoot = FileRepository.strictResolve(targetDir);
                    if (fixedDestRoot == null || !fixedDestRoot.exists() || !fixedDestRoot.isDirectory()) {
                        emitImportProgress(dragId, "error", 0, total, 0, activeLabel, "目标目录无效或不存在，已取消导入");
                        return;
                    }
                }

                emitImportProgress(dragId, "running", 0, total, 0, activeLabel, "");
                try {
                    JSONObject ack = new JSONObject();
                    ack.put("dragId", dragId);
                    ack.put("done", false);
                    postJson("/api/pc/drag-complete", ack);
                } catch (Exception ignored) {}

                for (int i = 0; i < total; i++) {
                    if (isImportCancelled(dragId)) break;
                    JSONObject item = safeFiles.optJSONObject(i);
                    if (item == null) continue;
                    int index = item.optInt("index", i);
                    String name = item.optString("name", "file_" + i);
                    String rel = item.optString("relativePath", name);
                    File destRoot = smartCategorize ? FileRepository.smartDirForFile(rel, name) : fixedDestRoot;
                    File outFile = null;
                    File partFile = null;
                    Exception attemptErr = null;
                    long fileBaseBytes = bytesDone;

                    for (int attempt = 0; attempt < 2; attempt++) {
                        if (isImportCancelled(dragId)) break;
                        HttpURLConnection conn = null;
                        long thisFileBytes = 0L;
                        try {
                            String urlStr = "http://" + pcHost + ":" + pcPort + "/api/pc/file?token=" + URLEncoder.encode(pcToken, "UTF-8")
                                    + "&dragId=" + URLEncoder.encode(dragId, "UTF-8")
                                    + "&index=" + index;
                            conn = (HttpURLConnection) new URL(urlStr).openConnection();
                            conn.setConnectTimeout(5000);
                            conn.setReadTimeout(60000);
                            activeImportConn = conn;
                            int code = conn.getResponseCode();
                            if (code != 200) throw new Exception("HTTP " + code);
                            long expectedLen = conn.getContentLengthLong();
                            outFile = FileRepository.uniqueFile(destRoot, rel);
                            File outParent = outFile.getParentFile();
                            if (outParent != null && !outParent.exists()) outParent.mkdirs();
                            // Exclusive per-task temp file (never collides with another task or user .part file)
                            partFile = new File(outParent != null ? outParent : destRoot, ".psl_" + UUID.randomUUID().toString().replace("-", "") + ".part");
                            try (InputStream is = conn.getInputStream(); FileOutputStream fos = new FileOutputStream(partFile)) {
                                byte[] buf = new byte[65536];
                                int n;
                                while ((n = is.read(buf)) >= 0) {
                                    if (isImportCancelled(dragId)) throw new InterruptedException("cancelled");
                                    fos.write(buf, 0, n);
                                    thisFileBytes += n;
                                    long now = System.currentTimeMillis();
                                    if (totalBytes > 0 && (now - lastEmitAt) >= 160L) {
                                        lastEmitAt = now;
                                        int pct = (int) Math.min(99L, ((fileBaseBytes + thisFileBytes) * 100L) / totalBytes);
                                        emitImportProgress(dragId, "running", ok, total, pct, activeLabel, "");
                                    }
                                }
                                fos.flush();
                            }
                            if (isImportCancelled(dragId)) throw new InterruptedException("cancelled");
                            if (expectedLen >= 0L && thisFileBytes != expectedLen) {
                                throw new Exception("文件接收不完整 (" + thisFileBytes + "/" + expectedLen + ")");
                            }
                            File committed = commitTempNonOverwriting(partFile, destRoot, rel, outFile);
                            if (committed == null) throw new Exception("写入目标文件失败");
                            bytesDone = fileBaseBytes + thisFileBytes;
                            savedPaths.add(committed.getAbsolutePath());
                            ok++;
                            if (smartCategorize) {
                                String cl = FileRepository.categoryLabelForFile(rel, name);
                                Integer prev = catCounts.get(cl);
                                catCounts.put(cl, prev == null ? 1 : prev + 1);
                            }
                            attemptErr = null;
                            int pct = totalBytes > 0 ? (int) Math.min(100L, (bytesDone * 100L) / totalBytes) : ((ok * 100) / Math.max(1, total));
                            emitImportProgress(dragId, "running", ok, total, pct, activeLabel, "");
                            break;
                        } catch (Exception e) {
                            attemptErr = e;
                            try { if (partFile != null && partFile.exists()) partFile.delete(); } catch (Exception ignored) {}
                            if (isImportCancelled(dragId)) break;
                            Log.e("FileLinkBridge", "Import failed index=" + index + " rel=" + rel, e);
                            if (attempt == 0) {
                                try { Thread.sleep(250); } catch (InterruptedException ignored) { break; }
                            }
                        } finally {
                            if (activeImportConn == conn) activeImportConn = null;
                            if (conn != null) conn.disconnect();
                        }
                    }
                    if (isImportCancelled(dragId)) break;
                    if (attemptErr != null) {
                        lastErr = attemptErr.getMessage() != null ? attemptErr.getMessage() : "传输失败";
                    }
                }

                if (!savedPaths.isEmpty()) FileRepository.scanMedia(context, savedPaths);

                if (isImportCancelled(dragId)) {
                    try {
                        JSONObject cancelBody = new JSONObject();
                        cancelBody.put("dragId", dragId);
                        postJson("/api/pc/drag-cancel", cancelBody);
                    } catch (Exception ignored) {}
                    emitImportProgress(dragId, "cancelled", ok, total, 0, activeLabel, "");
                    return;
                }

                String summaryLabel = activeLabel;
                if (smartCategorize && !catCounts.isEmpty()) {
                    StringBuilder sb = new StringBuilder();
                    for (java.util.Map.Entry<String, Integer> entry : catCounts.entrySet()) {
                        if (sb.length() > 0) sb.append(" · ");
                        sb.append(entry.getKey()).append(" ").append(entry.getValue());
                    }
                    summaryLabel = sb.toString();
                }

                try {
                    JSONObject done = new JSONObject();
                    done.put("dragId", dragId);
                    done.put("done", true);
                    done.put("okCount", ok);
                    done.put("targetLabel", summaryLabel);
                    postJson("/api/pc/drag-complete", done);
                } catch (Exception ignored) {}

                emitImportProgress(dragId, lastErr.isEmpty() ? "done" : "error", ok, total, 100, summaryLabel, lastErr);
            } catch (Exception e) {
                emitImportProgress(dragId, "error", ok, total, 0, activeLabel, e.getMessage() != null ? e.getMessage() : "导入失败");
            } finally {
                activeImportConn = null;
            }
        });
    }

    private void emitImportProgress(String dragId, String state, int done, int total, int percent, String targetLabel, String error) {
        try {
            JSONObject ev = new JSONObject();
            ev.put("dragId", dragId);
            ev.put("state", state);
            ev.put("done", done);
            ev.put("total", total);
            ev.put("percent", percent);
            ev.put("targetLabel", targetLabel);
            ev.put("error", error);
            callback.onBridgeEvent("pc-import-progress", ev);
        } catch (Exception ignored) {}
    }

    public void cancelPcDrag(String dragId) {
        if (!connected) return;
        ioPool.execute(() -> {
            try {
                JSONObject body = new JSONObject();
                body.put("dragId", dragId);
                postJson("/api/pc/drag-cancel", body);
            } catch (Exception ignored) {}
        });
    }

    private static File commitTempNonOverwriting(File tempFile, File destRoot, String relPath, File firstCandidate) {
        synchronized (COMMIT_LOCK) {
            File candidate = firstCandidate;
            for (int i = 0; i < 64; i++) {
                if (i > 0 || candidate == null || candidate.exists()) {
                    candidate = FileRepository.uniqueFile(destRoot, relPath);
                }
                // 1. Prefer POSIX atomic link(2) which fails with EEXIST even against external processes
                try {
                    Os.link(tempFile.getAbsolutePath(), candidate.getAbsolutePath());
                    try { tempFile.delete(); } catch (Exception ignored) {}
                    return candidate;
                } catch (ErrnoException e) {
                    if (e.errno == OsConstants.EEXIST) continue;
                    // On FUSE/FAT shared storage where hardlink is unsupported (EPERM/EXDEV/ENOSYS),
                    // fall through to NIO Files.move WITHOUT REPLACE_EXISTING
                } catch (Throwable ignored) {}

                // 2. Non-replacing NIO move (throws FileAlreadyExistsException on collision — never silently overwrites)
                try {
                    Files.move(tempFile.toPath(), candidate.toPath());
                    return candidate;
                } catch (FileAlreadyExistsException e) {
                    continue;
                } catch (Exception ignored) {
                    continue;
                }
            }
            return null;
        }
    }

    public void syncVrSelection(String dragId, String selectionKey, List<String> rawPaths) {
        if (!connected) return;
        final long seq = vrSelectionSeq.incrementAndGet();
        final List<String> snapshotPaths = rawPaths != null ? new ArrayList<>(rawPaths) : Collections.emptyList();
        selExecutor.execute(() -> {
            if (seq != vrSelectionSeq.get()) return; // Superseded by a newer selection/clear
            try {
                JSONObject body = new JSONObject();
                body.put("seq", seq);
                body.put("dragId", dragId != null ? dragId : "");
                body.put("selectionKey", selectionKey != null ? selectionKey : "");
                JSONArray arr = new JSONArray();
                JSONArray dirArr = new JSONArray();
                if (!snapshotPaths.isEmpty()) {
                    List<String> dirs = new ArrayList<>();
                    List<JSONObject> expanded = FileRepository.expandForExport(snapshotPaths, dirs);
                    if (seq != vrSelectionSeq.get()) return; // Re-check after directory walk
                    for (JSONObject item : expanded) arr.put(item);
                    for (String d : dirs) dirArr.put(d);
                }
                body.put("files", arr);
                body.put("dirs", dirArr);
                body.put("vrPort", LocalServer.PORT);
                body.put("vrToken", localServer.getVrToken());
                if ("127.0.0.1".equals(pcHost)) body.put("vrHost", "127.0.0.1");
                else {
                    String myIp = getLocalLanIp();
                    if (!myIp.isEmpty()) body.put("vrHost", myIp);
                }
                postJson("/api/vr/selection", body);
            } catch (Exception ignored) {}
        });
    }

    public void startVrDrag(String dragId, List<String> rawPaths) {
        if (!connected || rawPaths == null || rawPaths.isEmpty()) return;
        ioPool.execute(() -> {
            try {
                List<JSONObject> expanded = FileRepository.expandForExport(rawPaths);
                if (expanded.isEmpty()) return;
                JSONArray arr = new JSONArray();
                for (JSONObject item : expanded) arr.put(item);
                JSONObject body = new JSONObject();
                body.put("dragId", dragId);
                body.put("files", arr);
                body.put("vrPort", LocalServer.PORT);
                body.put("vrToken", localServer.getVrToken());
                if ("127.0.0.1".equals(pcHost)) body.put("vrHost", "127.0.0.1");
                else {
                    String myIp = getLocalLanIp();
                    if (!myIp.isEmpty()) body.put("vrHost", myIp);
                }
                postJson("/api/vr/drag-start", body);
            } catch (Exception ignored) {}
        });
    }

    public void exportToPcDir(String dragId, List<String> rawPaths, String targetDir, String targetLabel) {
        if (!connected || rawPaths == null || rawPaths.isEmpty() || targetDir == null || targetDir.isEmpty()) return;
        ioPool.execute(() -> {
            try {
                List<String> dirs = new ArrayList<>();
                List<JSONObject> expanded = FileRepository.expandForExport(rawPaths, dirs);
                if (expanded.isEmpty() && dirs.isEmpty()) return;
                JSONArray arr = new JSONArray();
                for (JSONObject item : expanded) arr.put(item);
                JSONArray dirArr = new JSONArray();
                for (String d : dirs) dirArr.put(d);
                JSONObject body = new JSONObject();
                body.put("dragId", dragId);
                body.put("targetDir", targetDir);
                body.put("targetLabel", targetLabel != null ? targetLabel : "");
                body.put("files", arr);
                body.put("dirs", dirArr);
                body.put("vrPort", LocalServer.PORT);
                body.put("vrToken", localServer.getVrToken());
                if ("127.0.0.1".equals(pcHost)) body.put("vrHost", "127.0.0.1");
                else {
                    String myIp = getLocalLanIp();
                    if (!myIp.isEmpty()) body.put("vrHost", myIp);
                }
                postJson("/api/vr/export-to-dir", body);
            } catch (Exception e) {
                try {
                    JSONObject ev = new JSONObject();
                    ev.put("dragId", dragId);
                    ev.put("state", "error");
                    ev.put("done", 0);
                    ev.put("total", rawPaths.size());
                    ev.put("targetLabel", targetLabel != null ? targetLabel : targetDir);
                    ev.put("error", e.getMessage() != null ? e.getMessage() : "发送失败");
                    callback.onBridgeEvent("vr-export-progress", ev);
                } catch (Exception ignored) {}
            }
        });
    }

    public void releaseVrDrag(String dragId) {
        if (!connected) return;
        ioPool.execute(() -> {
            try {
                JSONObject body = new JSONObject();
                body.put("dragId", dragId);
                postJson("/api/vr/drag-release", body);
            } catch (Exception ignored) {}
        });
    }

    public void cancelVrDrag(String dragId) {
        if (!connected) return;
        ioPool.execute(() -> {
            try {
                JSONObject body = new JSONObject();
                body.put("dragId", dragId);
                postJson("/api/vr/drag-cancel", body);
            } catch (Exception ignored) {}
        });
    }

    public void openPcSettings() {
        if (!connected) return;
        ioPool.execute(() -> {
            try {
                postJson("/api/pc/open-settings", new JSONObject());
            } catch (Exception e) {
                try {
                    JSONObject ev = new JSONObject();
                    ev.put("ok", false);
                    ev.put("error", e.getMessage() != null ? e.getMessage() : "请求失败");
                    callback.onBridgeEvent("pc-open-settings-result", ev);
                } catch (Exception ignored) {}
            }
        });
    }

    private void postJson(String endpoint, JSONObject body) throws Exception {
        if (!connected || pcHost.isEmpty()) return;
        String urlStr = "http://" + pcHost + ":" + pcPort + endpoint + "?token=" + URLEncoder.encode(pcToken, "UTF-8");
        HttpURLConnection conn = (HttpURLConnection) new URL(urlStr).openConnection();
        conn.setRequestMethod("POST");
        conn.setConnectTimeout(2500);
        conn.setReadTimeout(8000);
        conn.setDoOutput(true);
        conn.setRequestProperty("Content-Type", "application/json; charset=utf-8");
        byte[] bytes = body.toString().getBytes(StandardCharsets.UTF_8);
        conn.setFixedLengthStreamingMode(bytes.length);
        try (OutputStream os = conn.getOutputStream()) { os.write(bytes); }
        try {
            int code = conn.getResponseCode();
            if (code >= 400) throw new Exception("HTTP " + code);
        } finally {
            conn.disconnect();
        }
    }

    private static String getLocalLanIp() {
        try {
            for (NetworkInterface nif : Collections.list(NetworkInterface.getNetworkInterfaces())) {
                if (!nif.isUp() || nif.isLoopback()) continue;
                for (InetAddress addr : Collections.list(nif.getInetAddresses())) {
                    if (addr instanceof Inet4Address && !addr.isLoopbackAddress()) {
                        String ip = addr.getHostAddress();
                        if (ip != null && (ip.startsWith("192.168.") || ip.startsWith("10.") || ip.startsWith("172."))) return ip;
                    }
                }
            }
        } catch (Exception ignored) {}
        return "";
    }
}
