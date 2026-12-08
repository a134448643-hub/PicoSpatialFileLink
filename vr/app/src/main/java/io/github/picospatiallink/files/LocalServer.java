package io.github.picospatiallink.files;

import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.media.MediaMetadataRetriever;
import android.media.ThumbnailUtils;
import android.os.Build;
import android.util.Size;

import org.json.JSONObject;

import java.io.BufferedInputStream;
import java.io.BufferedOutputStream;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.io.RandomAccessFile;
import java.net.HttpURLConnection;
import java.net.InetAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.net.URL;
import java.net.URLDecoder;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.HashMap;
import java.util.Locale;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public class LocalServer {
    public static final int PORT = 19766;

    public interface HelloListener {
        void onPcHello(JSONObject payload, String remoteIp);
    }

    private final Context context;
    private final String vrToken;
    private final File thumbCacheDir;
    private final HelloListener helloListener;
    private volatile PcBridgeClient bridgeClient;
    private volatile boolean running = false;
    private ServerSocket serverSocket;
    private ExecutorService pool;

    public LocalServer(Context context, HelloListener helloListener) {
        this.context = context.getApplicationContext();
        this.vrToken = UUID.randomUUID().toString().replace("-", "");
        this.helloListener = helloListener;
        this.thumbCacheDir = new File(this.context.getCacheDir(), "thumbs");
        if (!this.thumbCacheDir.exists()) this.thumbCacheDir.mkdirs();
    }

    public String getVrToken() { return vrToken; }
    public void setBridgeClient(PcBridgeClient client) { this.bridgeClient = client; }

    public byte[] getThumbnailBytesForPath(String rawPath) {
        File file = FileRepository.strictResolve(rawPath);
        if (file == null || !file.exists() || !file.isFile()) return null;
        return getOrCreateThumbnail(file);
    }

    public byte[] fetchPcThumbBytes(String dragId, String index) {
        if (bridgeClient == null) return null;
        String urlStr = bridgeClient.buildPcThumbUrl(dragId, index);
        if (urlStr == null) return null;
        return fetchBytes(urlStr);
    }

    public synchronized void start() {
        if (running) return;
        running = true;
        pool = Executors.newCachedThreadPool();
        Thread acceptThread = new Thread(this::acceptLoop, "FileLinkLocalServer");
        acceptThread.setDaemon(true);
        acceptThread.start();
    }

    public synchronized void stop() {
        running = false;
        try { if (serverSocket != null) serverSocket.close(); } catch (Exception ignored) {}
        serverSocket = null;
        if (pool != null) { pool.shutdownNow(); pool = null; }
    }

    private void acceptLoop() {
        try {
            serverSocket = new ServerSocket(PORT, 50, InetAddress.getByName("0.0.0.0"));
            while (running) {
                Socket socket = serverSocket.accept();
                if (pool != null && !pool.isShutdown()) pool.execute(() -> handleClient(socket));
                else try { socket.close(); } catch (Exception ignored) {}
            }
        } catch (Exception ignored) {}
    }

    private void handleClient(Socket socket) {
        try {
            socket.setSoTimeout(30000);
            InputStream in = new BufferedInputStream(socket.getInputStream());
            OutputStream out = new BufferedOutputStream(socket.getOutputStream());

            String requestLine = readLine(in);
            if (requestLine == null || requestLine.isEmpty()) return;
            String[] parts = requestLine.split(" ");
            if (parts.length < 2) return;
            String method = parts[0].toUpperCase(Locale.ROOT);
            String fullTarget = parts[1];

            Map<String, String> headers = new HashMap<>();
            String line;
            while ((line = readLine(in)) != null && !line.isEmpty()) {
                int colon = line.indexOf(':');
                if (colon > 0) headers.put(line.substring(0, colon).trim().toLowerCase(Locale.ROOT), line.substring(colon + 1).trim());
            }

            String path = fullTarget;
            Map<String, String> query = new HashMap<>();
            int qIdx = fullTarget.indexOf('?');
            if (qIdx >= 0) {
                path = fullTarget.substring(0, qIdx);
                parseQuery(fullTarget.substring(qIdx + 1), query);
            }

            String remoteIp = socket.getInetAddress() != null ? socket.getInetAddress().getHostAddress() : "";
            boolean isLoopback = "127.0.0.1".equals(remoteIp) || "::1".equals(remoteIp);

            if ("POST".equals(method) && "/bridge/hello".equals(path)) {
                int len = 0;
                try { len = Integer.parseInt(headers.getOrDefault("content-length", "0")); } catch (Exception ignored) {}
                if (len > 0 && len <= 65536) {
                    byte[] bodyBytes = readExact(in, len);
                    JSONObject json = new JSONObject(new String(bodyBytes, StandardCharsets.UTF_8));
                    if (helloListener != null) helloListener.onPcHello(json, remoteIp);
                }
                sendJson(out, 200, "{\"ok\":true,\"vrPort\":" + PORT + "}");
                return;
            }

            if ("GET".equals(method) && "/api/file".equals(path)) {
                if (!vrToken.equals(query.getOrDefault("token", ""))) { sendJson(out, 401, "{\"error\":\"unauthorized\"}"); return; }
                File file = FileRepository.safeResolve(query.get("path"));
                if (!file.exists() || !file.isFile()) { sendJson(out, 404, "{\"error\":\"not found\"}"); return; }
                sendFileStream(out, file, headers.get("range"), FileRepository.mimeOf(file.getName()));
                return;
            }

            if ("GET".equals(method) && "/api/thumb".equals(path)) {
                if (!vrToken.equals(query.getOrDefault("token", ""))) { sendStatus(out, 401, "Unauthorized"); return; }
                File file = FileRepository.safeResolve(query.get("path"));
                if (!file.exists() || !file.isFile()) { sendStatus(out, 404, "Not Found"); return; }
                byte[] jpeg = getOrCreateThumbnail(file);
                if (jpeg == null || jpeg.length == 0) { sendStatus(out, 404, "No Thumb"); return; }
                sendBytes(out, 200, "image/jpeg", jpeg, true);
                return;
            }

            if ("GET".equals(method) && "/local/thumb".equals(path)) {
                if (!isLoopback) { sendJson(out, 403, "{\"error\":\"forbidden\"}"); return; }
                File file = FileRepository.safeResolve(query.get("path"));
                if (!file.exists() || !file.isFile()) { sendStatus(out, 404, "Not Found"); return; }
                byte[] jpeg = getOrCreateThumbnail(file);
                if (jpeg == null || jpeg.length == 0) { sendStatus(out, 404, "No Thumb"); return; }
                sendBytes(out, 200, "image/jpeg", jpeg, true);
                return;
            }

            if ("GET".equals(method) && "/local/media".equals(path)) {
                if (!isLoopback) { sendJson(out, 403, "{\"error\":\"forbidden\"}"); return; }
                File file = FileRepository.safeResolve(query.get("path"));
                if (!file.exists() || !file.isFile()) { sendStatus(out, 404, "Not Found"); return; }
                sendFileStream(out, file, headers.get("range"), FileRepository.mimeOf(file.getName()));
                return;
            }

            if ("GET".equals(method) && "/local/pc-thumb".equals(path)) {
                if (!isLoopback || bridgeClient == null) { sendStatus(out, 404, "Not Found"); return; }
                String urlStr = bridgeClient.buildPcThumbUrl(query.get("dragId"), query.get("index"));
                if (urlStr == null) { sendStatus(out, 404, "No PC"); return; }
                byte[] data = fetchBytes(urlStr);
                if (data == null || data.length == 0) { sendStatus(out, 404, "No Thumb"); return; }
                sendBytes(out, 200, "image/jpeg", data, false);
                return;
            }

            sendStatus(out, 404, "Not Found");
        } catch (Exception ignored) {
        } finally {
            try { socket.close(); } catch (Exception ignored) {}
        }
    }

    private byte[] fetchBytes(String urlStr) {
        HttpURLConnection conn = null;
        try {
            conn = (HttpURLConnection) new URL(urlStr).openConnection();
            conn.setConnectTimeout(2000);
            conn.setReadTimeout(3000);
            if (conn.getResponseCode() != 200) return null;
            try (InputStream is = conn.getInputStream(); ByteArrayOutputStream baos = new ByteArrayOutputStream()) {
                byte[] buf = new byte[8192];
                int n;
                while ((n = is.read(buf)) >= 0) baos.write(buf, 0, n);
                return baos.toByteArray();
            }
        } catch (Exception ignored) {
            return null;
        } finally {
            if (conn != null) conn.disconnect();
        }
    }

    private byte[] getOrCreateThumbnail(File file) {
        try {
            String key = sha1(file.getAbsolutePath() + ":" + file.length() + ":" + file.lastModified());
            File cached = new File(thumbCacheDir, key + ".jpg");
            if (cached.exists() && cached.length() > 0) return readFileBytes(cached);

            String kind = FileRepository.kindOf(file);
            Bitmap bmp = null;
            if ("image".equals(kind)) {
                BitmapFactory.Options opts = new BitmapFactory.Options();
                opts.inJustDecodeBounds = true;
                BitmapFactory.decodeFile(file.getAbsolutePath(), opts);
                int maxDim = Math.max(opts.outWidth, opts.outHeight);
                int sample = 1;
                while (maxDim / sample > 360) sample *= 2;
                opts.inJustDecodeBounds = false;
                opts.inSampleSize = Math.max(1, sample);
                bmp = BitmapFactory.decodeFile(file.getAbsolutePath(), opts);
            } else if ("video".equals(kind)) {
                try {
                    if (Build.VERSION.SDK_INT >= 29) bmp = ThumbnailUtils.createVideoThumbnail(file, new Size(360, 240), null);
                } catch (Exception ignored) {}
                if (bmp == null) {
                    MediaMetadataRetriever mmr = new MediaMetadataRetriever();
                    try {
                        mmr.setDataSource(file.getAbsolutePath());
                        bmp = mmr.getFrameAtTime(500000L, MediaMetadataRetriever.OPTION_CLOSEST_SYNC);
                    } catch (Exception ignored) {
                    } finally {
                        try { mmr.release(); } catch (Exception ignored) {}
                    }
                }
            }

            if (bmp == null) return null;
            if (bmp.getWidth() > 320 || bmp.getHeight() > 320) {
                float scale = Math.min(320f / bmp.getWidth(), 320f / bmp.getHeight());
                int w = Math.max(1, Math.round(bmp.getWidth() * scale));
                int h = Math.max(1, Math.round(bmp.getHeight() * scale));
                Bitmap scaled = Bitmap.createScaledBitmap(bmp, w, h, true);
                if (scaled != bmp) bmp.recycle();
                bmp = scaled;
            }
            ByteArrayOutputStream baos = new ByteArrayOutputStream();
            bmp.compress(Bitmap.CompressFormat.JPEG, 80, baos);
            bmp.recycle();
            byte[] bytes = baos.toByteArray();
            try (FileOutputStream fos = new FileOutputStream(cached)) { fos.write(bytes); } catch (Exception ignored) {}
            return bytes;
        } catch (Exception ignored) {
            return null;
        }
    }

    private void sendFileStream(OutputStream out, File file, String rangeHeader, String mime) throws IOException {
        long fileLen = file.length();
        long start = 0;
        long end = fileLen > 0 ? fileLen - 1 : 0;
        boolean partial = false;
        if (rangeHeader != null && rangeHeader.startsWith("bytes=") && fileLen > 0) {
            String spec = rangeHeader.substring(6).trim();
            int dash = spec.indexOf('-');
            if (dash >= 0) {
                String a = spec.substring(0, dash).trim();
                String b = spec.substring(dash + 1).trim();
                try {
                    if (!a.isEmpty()) start = Long.parseLong(a);
                    if (!b.isEmpty()) end = Math.min(fileLen - 1, Long.parseLong(b));
                    if (start <= end && start < fileLen) partial = true;
                } catch (Exception ignored) { start = 0; end = fileLen - 1; }
            }
        }
        long contentLen = fileLen == 0 ? 0 : (end - start + 1);
        StringBuilder sb = new StringBuilder();
        sb.append(partial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
        sb.append("Content-Type: ").append(mime).append("\r\n");
        sb.append("Accept-Ranges: bytes\r\n");
        sb.append("Access-Control-Allow-Origin: *\r\n");
        if (partial) sb.append("Content-Range: bytes ").append(start).append("-").append(end).append("/").append(fileLen).append("\r\n");
        sb.append("Content-Length: ").append(contentLen).append("\r\n");
        sb.append("Connection: close\r\n\r\n");
        out.write(sb.toString().getBytes(StandardCharsets.US_ASCII));
        if (contentLen > 0) {
            try (RandomAccessFile raf = new RandomAccessFile(file, "r")) {
                raf.seek(start);
                byte[] buf = new byte[65536];
                long remaining = contentLen;
                while (remaining > 0) {
                    int n = raf.read(buf, 0, (int) Math.min(buf.length, remaining));
                    if (n < 0) break;
                    out.write(buf, 0, n);
                    remaining -= n;
                }
            }
        }
        out.flush();
    }

    private void sendBytes(OutputStream out, int code, String mime, byte[] data, boolean cache) throws IOException {
        String header = "HTTP/1.1 " + code + " OK\r\n"
                + "Content-Type: " + mime + "\r\n"
                + "Content-Length: " + data.length + "\r\n"
                + "Access-Control-Allow-Origin: *\r\n"
                + (cache ? "Cache-Control: private, max-age=3600\r\n" : "Cache-Control: no-store\r\n")
                + "Connection: close\r\n\r\n";
        out.write(header.getBytes(StandardCharsets.US_ASCII));
        out.write(data);
        out.flush();
    }

    private void sendJson(OutputStream out, int code, String json) throws IOException {
        sendBytes(out, code, "application/json; charset=utf-8", json.getBytes(StandardCharsets.UTF_8), false);
    }

    private void sendStatus(OutputStream out, int code, String text) throws IOException {
        out.write(("HTTP/1.1 " + code + " " + text + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n").getBytes(StandardCharsets.US_ASCII));
        out.flush();
    }

    private static String readLine(InputStream in) throws IOException {
        ByteArrayOutputStream baos = new ByteArrayOutputStream();
        int b;
        while ((b = in.read()) != -1) {
            if (b == '\n') break;
            if (b != '\r') baos.write(b);
        }
        if (b == -1 && baos.size() == 0) return null;
        return new String(baos.toByteArray(), StandardCharsets.UTF_8);
    }

    private static byte[] readExact(InputStream in, int len) throws IOException {
        byte[] buf = new byte[len];
        int off = 0;
        while (off < len) {
            int n = in.read(buf, off, len - off);
            if (n < 0) break;
            off += n;
        }
        return buf;
    }

    private static void parseQuery(String qs, Map<String, String> out) {
        for (String pair : qs.split("&")) {
            if (pair.isEmpty()) continue;
            int eq = pair.indexOf('=');
            try {
                if (eq >= 0) out.put(URLDecoder.decode(pair.substring(0, eq), "UTF-8"), URLDecoder.decode(pair.substring(eq + 1), "UTF-8"));
                else out.put(URLDecoder.decode(pair, "UTF-8"), "");
            } catch (Exception ignored) {}
        }
    }

    private static byte[] readFileBytes(File f) throws IOException {
        try (FileInputStream fis = new FileInputStream(f); ByteArrayOutputStream baos = new ByteArrayOutputStream()) {
            byte[] buf = new byte[16384];
            int n;
            while ((n = fis.read(buf)) >= 0) baos.write(buf, 0, n);
            return baos.toByteArray();
        }
    }

    private static String sha1(String input) {
        try {
            MessageDigest md = MessageDigest.getInstance("SHA-1");
            byte[] digest = md.digest(input.getBytes(StandardCharsets.UTF_8));
            StringBuilder sb = new StringBuilder();
            for (byte b : digest) sb.append(String.format("%02x", b));
            return sb.toString();
        } catch (Exception e) {
            return String.valueOf(input.hashCode());
        }
    }
}
