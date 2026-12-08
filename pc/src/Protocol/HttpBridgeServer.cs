using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using PicoSpatialFileLink.Core;

namespace PicoSpatialFileLink.Protocol
{
    public sealed class HttpBridgeRequest
    {
        public string Method { get; set; }
        public string Path { get; set; }
        public Dictionary<string, string> Query { get; set; }
        public Dictionary<string, string> Headers { get; set; }
        public byte[] Body { get; set; }
        public string RemoteIp { get; set; }

        public HttpBridgeRequest()
        {
            Query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Body = new byte[0];
            RemoteIp = "";
        }

        public string GetQuery(string key)
        {
            string v;
            return Query.TryGetValue(key, out v) ? v : "";
        }

        public string GetHeader(string key)
        {
            string v;
            return Headers.TryGetValue(key, out v) ? v : "";
        }

        public Dictionary<string, object> ReadJsonBody()
        {
            if (Body == null || Body.Length == 0) return new Dictionary<string, object>();
            return SimpleJson.DeserializeDict(Encoding.UTF8.GetString(Body));
        }
    }

    public sealed class HttpBridgeServer : IDisposable
    {
        public interface IRequestHandler
        {
            string SessionToken { get; }
            void HandleRequest(HttpBridgeRequest req, NetworkStream stream, TcpClient client, out bool keepOpen);
            void OnSseClientCountChanged(int count);
            string BuildInitialSseEvents();
        }

        private sealed class SseClient
        {
            public TcpClient Client;
            public NetworkStream Stream;
            public readonly object WriteLock = new object();
        }

        private readonly int _port;
        private readonly IRequestHandler _handler;
        private TcpListener _listener;
        private Thread _acceptThread;
        private Timer _keepAliveTimer;
        private volatile bool _running;
        private readonly object _sseLock = new object();
        private readonly List<SseClient> _sseClients = new List<SseClient>();

        public int SseClientCount
        {
            get { lock (_sseLock) { return _sseClients.Count; } }
        }

        public HttpBridgeServer(int port, IRequestHandler handler)
        {
            _port = port;
            _handler = handler;
        }

        public bool Start()
        {
            if (_running) return true;
            try
            {
                _listener = new TcpListener(IPAddress.Any, _port);
                _listener.Start(64);
                _running = true;
                _acceptThread = new Thread(AcceptLoop);
                _acceptThread.IsBackground = true;
                _acceptThread.Name = "HttpBridgeAccept";
                _acceptThread.Start();
                _keepAliveTimer = new Timer(SendSseKeepAlive, null, 15000, 15000);
                return true;
            }
            catch
            {
                Stop();
                return false;
            }
        }

        public void Stop()
        {
            _running = false;
            if (_keepAliveTimer != null)
            {
                try { _keepAliveTimer.Dispose(); } catch { }
                _keepAliveTimer = null;
            }
            if (_listener != null)
            {
                try { _listener.Stop(); } catch { }
                _listener = null;
            }
            CloseAllSseClients();
        }

        public void DisconnectAllSseClients()
        {
            CloseAllSseClients();
        }

        private void CloseAllSseClients()
        {
            List<SseClient> snapshot;
            lock (_sseLock)
            {
                snapshot = new List<SseClient>(_sseClients);
                _sseClients.Clear();
            }
            for (int i = 0; i < snapshot.Count; i++)
            {
                try { snapshot[i].Client.Close(); } catch { }
            }
            if (_handler != null) _handler.OnSseClientCountChanged(0);
        }

        public void RegisterSseClient(TcpClient client, NetworkStream stream)
        {
            var sse = new SseClient { Client = client, Stream = stream };
            string header = "HTTP/1.1 200 OK\r\n"
                + "Content-Type: text/event-stream; charset=utf-8\r\n"
                + "Cache-Control: no-cache, no-transform\r\n"
                + "Connection: keep-alive\r\n"
                + "Access-Control-Allow-Origin: *\r\n\r\n";
            string initial = _handler.BuildInitialSseEvents() ?? "";
            byte[] bytes = Encoding.UTF8.GetBytes(header + initial);

            try
            {
                lock (sse.WriteLock)
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush();
                }
            }
            catch
            {
                try { client.Close(); } catch { }
                return;
            }

            int count;
            lock (_sseLock)
            {
                _sseClients.Add(sse);
                count = _sseClients.Count;
            }
            _handler.OnSseClientCountChanged(count);

            // Monitor socket disconnect in background
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    byte[] probe = new byte[16];
                    client.ReceiveTimeout = 0;
                    while (_running && client.Connected)
                    {
                        int n = stream.Read(probe, 0, probe.Length);
                        if (n <= 0) break;
                    }
                }
                catch { }
                finally
                {
                    RemoveSseClient(sse);
                }
            });
        }

        private void RemoveSseClient(SseClient sse)
        {
            int count;
            bool removed;
            lock (_sseLock)
            {
                removed = _sseClients.Remove(sse);
                count = _sseClients.Count;
            }
            try { sse.Client.Close(); } catch { }
            if (removed && _handler != null) _handler.OnSseClientCountChanged(count);
        }

        public void BroadcastSse(string eventName, object payload)
        {
            string line = string.Format("event: {0}\ndata: {1}\n\n", eventName, SimpleJson.Serialize(payload));
            BroadcastRawSse(Encoding.UTF8.GetBytes(line));
        }

        private void SendSseKeepAlive(object state)
        {
            if (!_running) return;
            BroadcastRawSse(Encoding.ASCII.GetBytes(": keepalive\n\n"));
        }

        private void BroadcastRawSse(byte[] bytes)
        {
            List<SseClient> snapshot;
            lock (_sseLock)
            {
                if (_sseClients.Count == 0) return;
                snapshot = new List<SseClient>(_sseClients);
            }
            for (int i = 0; i < snapshot.Count; i++)
            {
                var sse = snapshot[i];
                try
                {
                    lock (sse.WriteLock)
                    {
                        sse.Stream.Write(bytes, 0, bytes.Length);
                        sse.Stream.Flush();
                    }
                }
                catch
                {
                    RemoveSseClient(sse);
                }
            }
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    var client = _listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(HandleClient, client);
                }
                catch (SocketException)
                {
                    if (!_running) break;
                    Thread.Sleep(100);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    if (!_running) break;
                }
            }
        }

        private void HandleClient(object state)
        {
            var client = (TcpClient)state;
            bool keepOpen = false;
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = 15000;
                client.SendTimeout = 60000;
                var stream = client.GetStream();
                var req = ReadRequest(stream, client);
                if (req == null) return;
                _handler.HandleRequest(req, stream, client, out keepOpen);
            }
            catch { }
            finally
            {
                if (!keepOpen)
                {
                    try { client.Close(); } catch { }
                }
            }
        }

        private static HttpBridgeRequest ReadRequest(NetworkStream stream, TcpClient client)
        {
            string requestLine = ReadLine(stream, 8192);
            if (string.IsNullOrEmpty(requestLine)) return null;
            string[] parts = requestLine.Split(' ');
            if (parts.Length < 2) return null;

            var req = new HttpBridgeRequest();
            req.Method = parts[0].Trim().ToUpperInvariant();
            string target = parts[1].Trim();
            int qIdx = target.IndexOf('?');
            if (qIdx >= 0)
            {
                req.Path = target.Substring(0, qIdx);
                ParseQuery(target.Substring(qIdx + 1), req.Query);
            }
            else
            {
                req.Path = target;
            }

            try
            {
                var ep = client.Client.RemoteEndPoint as IPEndPoint;
                if (ep != null) req.RemoteIp = ep.Address.ToString().Replace("::ffff:", "");
            }
            catch { }

            int headerCount = 0;
            while (headerCount < 64)
            {
                string line = ReadLine(stream, 8192);
                if (line == null || line.Length == 0) break;
                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    string k = line.Substring(0, colon).Trim().ToLowerInvariant();
                    string v = line.Substring(colon + 1).Trim();
                    req.Headers[k] = v;
                }
                headerCount++;
            }

            int contentLen = 0;
            string clStr = req.GetHeader("content-length");
            if (!string.IsNullOrEmpty(clStr)) int.TryParse(clStr, out contentLen);
            if (contentLen > 0)
            {
                if (contentLen > 4 * 1024 * 1024) return null;
                byte[] buf = new byte[contentLen];
                int offset = 0;
                while (offset < contentLen)
                {
                    int n = stream.Read(buf, offset, contentLen - offset);
                    if (n <= 0) return null; // Reject truncated request body
                    offset += n;
                }
                req.Body = buf;
            }

            return req;
        }

        private static string ReadLine(NetworkStream stream, int maxLen)
        {
            using (var ms = new MemoryStream())
            {
                int b;
                while ((b = stream.ReadByte()) != -1)
                {
                    if (b == '\n') break;
                    if (b != '\r') ms.WriteByte((byte)b);
                    if (ms.Length > maxLen) break;
                }
                if (b == -1 && ms.Length == 0) return null;
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        private static void ParseQuery(string qs, Dictionary<string, string> output)
        {
            if (string.IsNullOrEmpty(qs)) return;
            string[] pairs = qs.Split('&');
            for (int i = 0; i < pairs.Length; i++)
            {
                string pair = pairs[i];
                if (string.IsNullOrEmpty(pair)) continue;
                int eq = pair.IndexOf('=');
                try
                {
                    if (eq >= 0)
                    {
                        string k = UrlDecode(pair.Substring(0, eq));
                        string v = UrlDecode(pair.Substring(eq + 1));
                        output[k] = v;
                    }
                    else
                    {
                        output[UrlDecode(pair)] = "";
                    }
                }
                catch { }
            }
        }

        private static string UrlDecode(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return Uri.UnescapeDataString(s.Replace('+', ' '));
        }

        public static void WriteJson(NetworkStream stream, int statusCode, object payload)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(SimpleJson.Serialize(payload));
            WriteBytes(stream, statusCode, "application/json; charset=utf-8", bytes, false);
        }

        public static void WriteText(NetworkStream stream, int statusCode, string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text ?? "");
            WriteBytes(stream, statusCode, "text/plain; charset=utf-8", bytes, false);
        }

        public static void WriteBytes(NetworkStream stream, int statusCode, string contentType, byte[] data, bool cache60)
        {
            string reason = statusCode == 200 ? "OK" : (statusCode == 401 ? "Unauthorized" : (statusCode == 404 ? "Not Found" : "Error"));
            string header = string.Format(
                "HTTP/1.1 {0} {1}\r\nContent-Type: {2}\r\nContent-Length: {3}\r\nAccess-Control-Allow-Origin: *\r\n{4}Connection: close\r\n\r\n",
                statusCode,
                reason,
                contentType,
                data != null ? data.Length : 0,
                cache60 ? "Cache-Control: private, max-age=60\r\n" : "Cache-Control: no-store\r\n"
            );
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            stream.Write(headerBytes, 0, headerBytes.Length);
            if (data != null && data.Length > 0) stream.Write(data, 0, data.Length);
            stream.Flush();
        }

        public static void WriteFileStream(NetworkStream stream, string fullPath, string fileName, string mime)
        {
            var fi = new FileInfo(fullPath);
            if (!fi.Exists)
            {
                WriteText(stream, 404, "Missing file");
                return;
            }
            string encodedName = Uri.EscapeDataString(fileName ?? fi.Name);
            string header = string.Format(
                "HTTP/1.1 200 OK\r\nContent-Type: {0}\r\nContent-Length: {1}\r\nContent-Disposition: attachment; filename*=UTF-8''{2}\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n",
                string.IsNullOrEmpty(mime) ? "application/octet-stream" : mime,
                fi.Length,
                encodedName
            );
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            stream.Write(headerBytes, 0, headerBytes.Length);
            using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536))
            {
                byte[] buf = new byte[65536];
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    stream.Write(buf, 0, n);
                }
            }
            stream.Flush();
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
