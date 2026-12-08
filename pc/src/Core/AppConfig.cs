using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace PicoSpatialFileLink.Core
{
    public sealed class AppConfig
    {
        public int PcPort { get; set; }
        public int VrPort { get; set; }
        public int UdpDiscoveryPort { get; set; }
        public int EdgeMarginPx { get; set; }
        public int DropResolveDelayMs { get; set; }
        public bool EnablePicoProcessProbe { get; set; }
        public bool EnableUdpDiscovery { get; set; }
        public bool HideTrayWhenClosed { get; set; }
        public string FallbackDropDir { get; set; }
        public List<string> IgnoredNicKeywords { get; set; }
        public List<string> TrustedDevices { get; set; }
        public Dictionary<string, string> TrustedDeviceSecrets { get; set; }
        public string ConfigPath { get; private set; }

        public AppConfig()
        {
            PcPort = 19765;
            VrPort = 19766;
            UdpDiscoveryPort = 19767;
            EdgeMarginPx = 6;
            DropResolveDelayMs = 90;
            EnablePicoProcessProbe = true;
            EnableUdpDiscovery = true;
            HideTrayWhenClosed = false;
            FallbackDropDir = "";
            IgnoredNicKeywords = new List<string>
            {
                "clash", "tap", "tun", "vpn", "wintun", "vethernet", "wsl", "vmware", "virtualbox", "mihomo", "tailscale", "zerotier"
            };
            TrustedDevices = new List<string>();
            TrustedDeviceSecrets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            ConfigPath = ResolveConfigPath();
        }

        private static string ResolveConfigPath()
        {
            // Always persist in %APPDATA%\PicoSpatialFileLink\config.json so moving/re-extracting
            // the single EXE never loses trusted devices or leaves stray config.json files on Desktop.
            string appData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "PicoSpatialFileLink"
            );
            try { Directory.CreateDirectory(appData); } catch { }
            return Path.Combine(appData, "config.json");
        }

        public static AppConfig Load()
        {
            var cfg = new AppConfig();
            try
            {
                if (File.Exists(cfg.ConfigPath))
                {
                    string text = File.ReadAllText(cfg.ConfigPath, Encoding.UTF8);
                    var dict = SimpleJson.DeserializeDict(text);
                    cfg.PcPort = Clamp(SimpleJson.GetInt(dict, "pcPort", cfg.PcPort), 1024, 65535);
                    cfg.VrPort = Clamp(SimpleJson.GetInt(dict, "vrPort", cfg.VrPort), 1024, 65535);
                    cfg.UdpDiscoveryPort = Clamp(SimpleJson.GetInt(dict, "udpDiscoveryPort", cfg.UdpDiscoveryPort), 1024, 65535);
                    // Migrate legacy 18765-18767 defaults so PICOSpacePro文件互传 never collides with PersonalDevPlatform
                    if (cfg.PcPort == 18765 && cfg.VrPort == 18766 && cfg.UdpDiscoveryPort == 18767)
                    {
                        cfg.PcPort = 19765;
                        cfg.VrPort = 19766;
                        cfg.UdpDiscoveryPort = 19767;
                        cfg.Save();
                    }
                    cfg.EdgeMarginPx = Clamp(SimpleJson.GetInt(dict, "edgeMarginPx", cfg.EdgeMarginPx), 1, 64);
                    cfg.DropResolveDelayMs = Clamp(SimpleJson.GetInt(dict, "dropResolveDelayMs", cfg.DropResolveDelayMs), 20, 500);
                    cfg.EnablePicoProcessProbe = SimpleJson.GetBool(dict, "enablePicoProcessProbe", cfg.EnablePicoProcessProbe);
                    cfg.EnableUdpDiscovery = SimpleJson.GetBool(dict, "enableUdpDiscovery", cfg.EnableUdpDiscovery);
                    cfg.HideTrayWhenClosed = SimpleJson.GetBool(dict, "hideTrayWhenClosed", cfg.HideTrayWhenClosed);
                    cfg.FallbackDropDir = SimpleJson.GetString(dict, "fallbackDropDir", "");
                    var nics = SimpleJson.GetStringList(dict, "ignoredNicKeywords");
                    if (nics.Count > 0) cfg.IgnoredNicKeywords = nics;
                    var trusted = SimpleJson.GetStringList(dict, "trustedDevices");
                    if (trusted.Count > 0) cfg.TrustedDevices = trusted;
                    object rawSecrets;
                    if (dict != null && dict.TryGetValue("trustedDeviceSecrets", out rawSecrets))
                    {
                        var secDict = rawSecrets as Dictionary<string, object>;
                        if (secDict != null)
                        {
                            foreach (var kv in secDict)
                            {
                                string sv = kv.Value as string;
                                if (!string.IsNullOrEmpty(kv.Key) && !string.IsNullOrEmpty(sv))
                                {
                                    cfg.TrustedDeviceSecrets[kv.Key] = sv;
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            return cfg;
        }

        public string GetTrustedDeviceSecret(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId) || TrustedDeviceSecrets == null) return "";
            string stored;
            return TrustedDeviceSecrets.TryGetValue(deviceId, out stored) ? (stored ?? "") : "";
        }

        public bool VerifyTrustedDeviceSecret(string deviceId, string providedSecret)
        {
            if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(providedSecret) || TrustedDeviceSecrets == null)
                return false;
            string stored;
            if (!TrustedDeviceSecrets.TryGetValue(deviceId, out stored) || string.IsNullOrEmpty(stored))
                return false;
            if (stored.Length != providedSecret.Length) return false;
            int diff = 0;
            for (int i = 0; i < stored.Length; i++) diff |= stored[i] ^ providedSecret[i];
            return diff == 0;
        }

        public void TrustDeviceWithSecret(string deviceId, string pairSecret)
        {
            if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(pairSecret)) return;
            if (TrustedDevices == null) TrustedDevices = new List<string>();
            if (TrustedDeviceSecrets == null) TrustedDeviceSecrets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            bool found = false;
            for (int i = 0; i < TrustedDevices.Count; i++)
            {
                if (string.Equals(TrustedDevices[i], deviceId, StringComparison.OrdinalIgnoreCase)) { found = true; break; }
            }
            if (!found) TrustedDevices.Add(deviceId);
            TrustedDeviceSecrets[deviceId] = pairSecret;
            Save();
        }

        public void ClearTrustedDevices()
        {
            if (TrustedDevices == null) TrustedDevices = new List<string>();
            if (TrustedDeviceSecrets == null) TrustedDeviceSecrets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            TrustedDevices.Clear();
            TrustedDeviceSecrets.Clear();
            Save();
        }

        public void Save()
        {
            try
            {
                string dir = Path.GetDirectoryName(ConfigPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var payload = new Dictionary<string, object>
                {
                    { "pcPort", PcPort },
                    { "vrPort", VrPort },
                    { "udpDiscoveryPort", UdpDiscoveryPort },
                    { "edgeMarginPx", EdgeMarginPx },
                    { "dropResolveDelayMs", DropResolveDelayMs },
                    { "enablePicoProcessProbe", EnablePicoProcessProbe },
                    { "enableUdpDiscovery", EnableUdpDiscovery },
                    { "hideTrayWhenClosed", HideTrayWhenClosed },
                    { "fallbackDropDir", FallbackDropDir ?? "" },
                    { "ignoredNicKeywords", IgnoredNicKeywords },
                    { "trustedDevices", TrustedDevices ?? new List<string>() },
                    { "trustedDeviceSecrets", TrustedDeviceSecrets ?? new Dictionary<string, string>() }
                };
                File.WriteAllText(ConfigPath, SimpleJson.Serialize(payload), Encoding.UTF8);
            }
            catch { }
        }

        private static int Clamp(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }
}
