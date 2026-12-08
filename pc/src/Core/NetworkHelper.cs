using System;
using System.Collections.Generic;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PicoSpatialFileLink.Core
{
    public static class NetworkHelper
    {
        public static bool IsLanIpv4(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return false;
            if (ip == "0.0.0.0" || ip == "127.0.0.1" || ip.StartsWith("127.")) return false;
            if (ip.StartsWith("169.254.") || ip.StartsWith("198.18.") || ip.StartsWith("198.19.")) return false;
            return ip.StartsWith("192.168.") || ip.StartsWith("10.") || ip.StartsWith("172.");
        }

        public static List<string> ListLocalLanIps(List<string> ignoredKeywords, string preferredPeerIp)
        {
            var result = new List<string>();
            try
            {
                var nics = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < nics.Length; i++)
                {
                    var nic = nics[i];
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                    string nameLower = ((nic.Name ?? "") + " " + (nic.Description ?? "")).ToLowerInvariant();
                    bool skip = false;
                    if (ignoredKeywords != null)
                    {
                        for (int k = 0; k < ignoredKeywords.Count; k++)
                        {
                            string kw = ignoredKeywords[k];
                            if (!string.IsNullOrEmpty(kw) && nameLower.IndexOf(kw.ToLowerInvariant(), StringComparison.Ordinal) >= 0)
                            {
                                skip = true;
                                break;
                            }
                        }
                    }
                    if (skip) continue;

                    var props = nic.GetIPProperties();
                    if (props == null) continue;
                    foreach (var ua in props.UnicastAddresses)
                    {
                        if (ua.Address == null || ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ip = ua.Address.ToString();
                        if (IsLanIpv4(ip) && !result.Contains(ip))
                        {
                            result.Add(ip);
                        }
                    }
                }
            }
            catch { }

            if (!string.IsNullOrEmpty(preferredPeerIp))
            {
                string prefix = SubnetPrefix24(preferredPeerIp);
                if (!string.IsNullOrEmpty(prefix))
                {
                    result.Sort(delegate(string a, string b)
                    {
                        bool am = a.StartsWith(prefix, StringComparison.Ordinal);
                        bool bm = b.StartsWith(prefix, StringComparison.Ordinal);
                        if (am == bm) return string.CompareOrdinal(a, b);
                        return am ? -1 : 1;
                    });
                }
            }

            return result;
        }

        private static string SubnetPrefix24(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return "";
            int lastDot = ip.LastIndexOf('.');
            if (lastDot <= 0) return "";
            return ip.Substring(0, lastDot + 1);
        }

        public static string GuessMime(string fileName)
        {
            string ext = (Path.GetExtension(fileName ?? "") ?? "").ToLowerInvariant();
            switch (ext)
            {
                case ".png": return "image/png";
                case ".jpg":
                case ".jpeg": return "image/jpeg";
                case ".webp": return "image/webp";
                case ".gif": return "image/gif";
                case ".bmp": return "image/bmp";
                case ".heic": return "image/heic";
                case ".mp4": return "video/mp4";
                case ".mkv": return "video/x-matroska";
                case ".mov": return "video/quicktime";
                case ".webm": return "video/webm";
                case ".avi": return "video/x-msvideo";
                case ".m4v": return "video/x-m4v";
                case ".mp3": return "audio/mpeg";
                case ".wav": return "audio/wav";
                case ".flac": return "audio/flac";
                case ".m4a": return "audio/mp4";
                case ".ogg": return "audio/ogg";
                case ".apk": return "application/vnd.android.package-archive";
                case ".pdf": return "application/pdf";
                case ".txt": return "text/plain";
                case ".md": return "text/markdown";
                case ".json": return "application/json";
                case ".zip": return "application/zip";
                case ".rar": return "application/vnd.rar";
                case ".7z": return "application/x-7z-compressed";
                default: return "application/octet-stream";
            }
        }

        public static bool IsImagePath(string fileName)
        {
            string ext = (Path.GetExtension(fileName ?? "") ?? "").ToLowerInvariant();
            return ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".webp" || ext == ".gif" || ext == ".bmp";
        }

        public static bool IsThumbableVrFile(string fileName)
        {
            string ext = (Path.GetExtension(fileName ?? "") ?? "").ToLowerInvariant();
            return ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".webp" || ext == ".gif" || ext == ".bmp" || ext == ".heic"
                || ext == ".mp4" || ext == ".mkv" || ext == ".mov" || ext == ".webm" || ext == ".avi" || ext == ".m4v";
        }

        public static List<PcFileEntry> ExpandPcPaths(List<string> rawPaths, int maxFiles)
        {
            List<string> unusedDirs;
            int unusedFolders;
            return ExpandPcPathsWithDirs(rawPaths, maxFiles, out unusedDirs, out unusedFolders);
        }

        public static List<PcFileEntry> ExpandPcPathsWithDirs(List<string> rawPaths, int maxFiles, out List<string> relativeDirs, out int topFolderCount)
        {
            var files = new List<PcFileEntry>();
            relativeDirs = new List<string>();
            topFolderCount = 0;
            if (rawPaths == null) return files;
            // Only import files (skip folders to prevent accidental bulk-folder imports)
            for (int i = 0; i < rawPaths.Count; i++)
            {
                if (files.Count >= maxFiles) break;
                string p = rawPaths[i];
                if (string.IsNullOrEmpty(p)) continue;
                string trimmed = p.Trim();
                if (!File.Exists(trimmed)) continue;
                try
                {
                    var fi = new FileInfo(trimmed);
                    string baseName = fi.Name;
                    files.Add(new PcFileEntry
                    {
                        FullPath = trimmed,
                        Name = baseName,
                        RelativePath = baseName,
                        Bytes = fi.Length,
                        Mime = GuessMime(baseName),
                        HasThumb = IsImagePath(baseName)
                    });
                }
                catch { }
            }
            for (int i = 0; i < files.Count; i++) files[i].Index = i;
            return files;
        }

        public static string EnsureRelativeDir(string baseDir, string relDir)
        {
            string normalized = (relDir ?? "").Replace('\\', '/');
            string[] rawParts = normalized.Split(new char[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            string current = baseDir;
            for (int i = 0; i < rawParts.Length; i++)
            {
                string part = rawParts[i].Trim();
                if (string.IsNullOrEmpty(part) || part == "." || part == "..") continue;
                current = Path.Combine(current, SanitizeName(part));
            }
            Directory.CreateDirectory(current);
            return current;
        }

        public static string UniqueTargetPath(string dir, string relPath)
        {
            string normalized = (relPath ?? "file").Replace('\\', '/');
            string[] rawParts = normalized.Split(new char[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var safeParts = new List<string>();
            for (int i = 0; i < rawParts.Length; i++)
            {
                string part = rawParts[i].Trim();
                if (string.IsNullOrEmpty(part) || part == "." || part == "..") continue;
                safeParts.Add(SanitizeName(part));
            }
            if (safeParts.Count == 0) safeParts.Add("file");

            string subDir = dir;
            for (int i = 0; i < safeParts.Count - 1; i++)
            {
                subDir = Path.Combine(subDir, safeParts[i]);
            }
            Directory.CreateDirectory(subDir);

            string rawName = safeParts[safeParts.Count - 1];
            string ext = Path.GetExtension(rawName) ?? "";
            string stem = ext.Length > 0 ? rawName.Substring(0, rawName.Length - ext.Length) : rawName;
            string candidate = Path.Combine(subDir, rawName);
            int idx = 2;
            while (File.Exists(candidate) || Directory.Exists(candidate))
            {
                candidate = Path.Combine(subDir, string.Format("{0}_{1}{2}", stem, idx, ext));
                idx++;
            }
            return candidate;
        }

        private static string SanitizeName(string name)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            var chars = name.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                for (int j = 0; j < invalid.Length; j++)
                {
                    if (chars[i] == invalid[j])
                    {
                        chars[i] = '_';
                        break;
                    }
                }
            }
            return new string(chars);
        }
    }
}
