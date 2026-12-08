using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using PicoSpatialFileLink.Core;

namespace PicoSpatialFileLink.Protocol
{
    public static class VrHttpClient
    {
        public static void SendHelloAsync(
            string headsetIp,
            int vrPort,
            List<string> pcIps,
            int pcPort,
            string hostName)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    var payload = new Dictionary<string, object>
                    {
                        { "pcIps", pcIps },
                        { "pcPort", pcPort },
                        { "hostName", hostName }
                    };
                    byte[] body = Encoding.UTF8.GetBytes(SimpleJson.Serialize(payload));
                    string url = string.Format("http://{0}:{1}/bridge/hello", headsetIp, vrPort);
                    var req = (HttpWebRequest)WebRequest.Create(url);
                    req.Method = "POST";
                    req.Proxy = null;
                    req.Timeout = 1500;
                    req.ReadWriteTimeout = 1500;
                    req.ContentType = "application/json; charset=utf-8";
                    req.ContentLength = body.Length;
                    using (var rs = req.GetRequestStream())
                    {
                        rs.Write(body, 0, body.Length);
                    }
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    {
                        resp.Close();
                    }
                }
                catch { }
            });
        }

        public static string FetchThumbBase64(string vrHost, int vrPort, string vrToken, string filePath)
        {
            if (string.IsNullOrEmpty(vrHost) || string.IsNullOrEmpty(filePath)) return "";
            try
            {
                string url = string.Format(
                    "http://{0}:{1}/api/thumb?token={2}&path={3}",
                    vrHost,
                    vrPort,
                    Uri.EscapeDataString(vrToken ?? ""),
                    Uri.EscapeDataString(filePath)
                );
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Proxy = null;
                req.Timeout = 1800;
                req.ReadWriteTimeout = 2000;
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    if (resp.StatusCode != HttpStatusCode.OK) return "";
                    using (var stream = resp.GetResponseStream())
                    using (var ms = new MemoryStream())
                    {
                        byte[] buf = new byte[8192];
                        int n;
                        int total = 0;
                        while (stream != null && (n = stream.Read(buf, 0, buf.Length)) > 0)
                        {
                            total += n;
                            if (total > 256 * 1024) return "";
                            ms.Write(buf, 0, n);
                        }
                        if (ms.Length == 0) return "";
                        return Convert.ToBase64String(ms.ToArray());
                    }
                }
            }
            catch
            {
                return "";
            }
        }

        public static void ConfigureNetworking()
        {
            try
            {
                ServicePointManager.UseNagleAlgorithm = false;
                ServicePointManager.Expect100Continue = false;
                if (ServicePointManager.DefaultConnectionLimit < 16)
                    ServicePointManager.DefaultConnectionLimit = 16;
            }
            catch { }
        }

        public static string PullFileToTarget(
            string vrHost,
            int vrPort,
            string vrToken,
            string vrFilePath,
            string targetRootDir,
            string relativePath,
            out int firstByteMs,
            Func<bool> isCancelled,
            Action<HttpWebRequest> onRequestCreated)
        {
            firstByteMs = 0;
            int startTick = Environment.TickCount;
            if (isCancelled != null && isCancelled()) throw new OperationCanceledException();

            string url = string.Format(
                "http://{0}:{1}/api/file?token={2}&path={3}",
                vrHost,
                vrPort,
                Uri.EscapeDataString(vrToken ?? ""),
                Uri.EscapeDataString(vrFilePath ?? "")
            );

            string initialDest = NetworkHelper.UniqueTargetPath(targetRootDir, relativePath);
            string destDir = Path.GetDirectoryName(initialDest);
            if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir)) Directory.CreateDirectory(destDir);
            string partPath = Path.Combine(destDir ?? targetRootDir, ".psl_" + Guid.NewGuid().ToString("N") + ".part");

            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Proxy = null;
            req.Timeout = 10000;
            req.ReadWriteTimeout = 60000;
            if (onRequestCreated != null) onRequestCreated(req);

            try
            {
                long expectedLen = -1;
                long written = 0;
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    if (resp.StatusCode != HttpStatusCode.OK)
                    {
                        throw new Exception("头显文件读取失败 (HTTP " + (int)resp.StatusCode + ")");
                    }
                    expectedLen = resp.ContentLength;
                    using (var src = resp.GetResponseStream())
                    using (var dst = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                    {
                        byte[] buf = new byte[65536];
                        int n;
                        bool gotFirst = false;
                        while (src != null && (n = src.Read(buf, 0, buf.Length)) > 0)
                        {
                            if (isCancelled != null && isCancelled()) throw new OperationCanceledException();
                            if (!gotFirst)
                            {
                                gotFirst = true;
                                firstByteMs = Math.Max(0, Environment.TickCount - startTick);
                            }
                            dst.Write(buf, 0, n);
                            written += n;
                        }
                        dst.Flush();
                    }
                }
                if (isCancelled != null && isCancelled()) throw new OperationCanceledException();
                if (expectedLen >= 0 && written != expectedLen)
                {
                    throw new IOException(string.Format("文件传输不完整 ({0}/{1} 字节)", written, expectedLen));
                }

                // Non-overwriting atomic commit: never delete an existing file if a collision appeared during download!
                string finalDest = CommitTempFileNonOverwriting(partPath, targetRootDir, relativePath, initialDest);
                return finalDest;
            }
            catch
            {
                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                if (isCancelled != null && isCancelled()) throw new OperationCanceledException();
                throw;
            }
            finally
            {
                if (onRequestCreated != null) onRequestCreated(null);
            }
        }

        private static string CommitTempFileNonOverwriting(string tempPath, string targetRootDir, string relativePath, string firstCandidate)
        {
            string candidate = firstCandidate;
            for (int attempt = 0; attempt < 50; attempt++)
            {
                if (attempt > 0)
                {
                    candidate = NetworkHelper.UniqueTargetPath(targetRootDir, relativePath);
                }
                if (File.Exists(candidate) || Directory.Exists(candidate)) continue;
                try
                {
                    File.Move(tempPath, candidate);
                    return candidate;
                }
                catch (IOException)
                {
                    if (!File.Exists(tempPath)) throw;
                }
            }
            throw new IOException("无法分配不冲突的目标文件名");
        }
    }
}
