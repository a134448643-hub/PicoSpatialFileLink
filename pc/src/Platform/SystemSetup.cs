using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;
using PicoSpatialFileLink.Core;

namespace PicoSpatialFileLink.Platform
{
    public static class SystemSetup
    {
        private const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "PicoSpatialFileLink";
        private const string FirewallRuleTcp = "PicoSpatialFileLink-TCP";
        private const string FirewallRuleUdp = "PicoSpatialFileLink-UDP";
        private const string FirewallRuleApp = "PicoSpatialFileLink-App";

        public static string CurrentExePath()
        {
            return Application.ExecutablePath;
        }

        public static bool IsAutostartEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunRegPath, true))
                {
                    if (key == null) return false;
                    string val = Convert.ToString(key.GetValue(RunValueName) ?? "");
                    if (string.IsNullOrEmpty(val)) return false;
                    // Auto-migrate old exe name in the same folder if user already enabled autostart
                    string curExe = CurrentExePath();
                    if (val.IndexOf("PicoSpatialFileLink.exe", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        val.IndexOf(curExe, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        key.SetValue(RunValueName, string.Format("\"{0}\" --background", curExe), RegistryValueKind.String);
                    }
                    return true;
                }
            }
            catch { return false; }
        }

        public static bool SetAutostart(bool enabled)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunRegPath, true))
                {
                    if (key == null) return false;
                    if (enabled)
                    {
                        string cmd = string.Format("\"{0}\" --background", CurrentExePath());
                        key.SetValue(RunValueName, cmd, RegistryValueKind.String);
                    }
                    else
                    {
                        if (key.GetValue(RunValueName) != null) key.DeleteValue(RunValueName, false);
                    }
                    return true;
                }
            }
            catch { return false; }
        }

        public static bool IsFirewallConfigured()
        {
            // 1. Fast & accurate check via Windows Firewall COM API (recognizes BOTH our custom rules
            //    AND Windows Defender's native "允许访问" rule for this exact EXE path!)
            try
            {
                bool byCom;
                if (TryCheckFirewallViaCom(CurrentExePath(), out byCom))
                {
                    if (byCom) return true;
                }
            }
            catch { }

            // 2. Fallback to our explicit named netsh rules
            return HasFirewallRule(FirewallRuleTcp) && HasFirewallRule(FirewallRuleUdp);
        }

        private static bool TryCheckFirewallViaCom(string exePath, out bool allowed)
        {
            allowed = false;
            if (string.IsNullOrEmpty(exePath)) return false;
            object policy = null;
            try
            {
                Type t = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
                if (t == null) return false;
                policy = Activator.CreateInstance(t);
                if (policy == null) return false;

                object rulesObj = t.InvokeMember("Rules", System.Reflection.BindingFlags.GetProperty, null, policy, null);
                var enumerable = rulesObj as System.Collections.IEnumerable;
                if (enumerable == null) return false;

                string normExe = Path.GetFullPath(exePath);
                bool hasCustomTcp = false;
                bool hasCustomUdp = false;

                foreach (object rule in enumerable)
                {
                    if (rule == null) continue;
                    try
                    {
                        Type rt = rule.GetType();
                        bool enabled = Convert.ToBoolean(rt.InvokeMember("Enabled", System.Reflection.BindingFlags.GetProperty, null, rule, null));
                        if (!enabled) continue;
                        int dir = Convert.ToInt32(rt.InvokeMember("Direction", System.Reflection.BindingFlags.GetProperty, null, rule, null));
                        int action = Convert.ToInt32(rt.InvokeMember("Action", System.Reflection.BindingFlags.GetProperty, null, rule, null));
                        // NET_FW_RULE_DIR_IN = 1, NET_FW_ACTION_ALLOW = 1
                        if (dir != 1 || action != 1) continue;

                        string name = Convert.ToString(rt.InvokeMember("Name", System.Reflection.BindingFlags.GetProperty, null, rule, null) ?? "");
                        if (string.Equals(name, FirewallRuleTcp, StringComparison.OrdinalIgnoreCase)) hasCustomTcp = true;
                        else if (string.Equals(name, FirewallRuleUdp, StringComparison.OrdinalIgnoreCase)) hasCustomUdp = true;

                        string appName = Convert.ToString(rt.InvokeMember("ApplicationName", System.Reflection.BindingFlags.GetProperty, null, rule, null) ?? "");
                        if (!string.IsNullOrEmpty(appName))
                        {
                            string expanded = Environment.ExpandEnvironmentVariables(appName);
                            if (string.Equals(expanded, normExe, StringComparison.OrdinalIgnoreCase))
                            {
                                // Ensure rule covers Private profile (bit 2) or All profiles (0x7fffffff)
                                int profiles = Convert.ToInt32(rt.InvokeMember("Profiles", System.Reflection.BindingFlags.GetProperty, null, rule, null));
                                if ((profiles & 2) != 0)
                                {
                                    allowed = true;
                                    return true;
                                }
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        try { Marshal.ReleaseComObject(rule); } catch { }
                    }
                }
                if (hasCustomTcp && hasCustomUdp)
                {
                    allowed = true;
                }
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (policy != null) try { Marshal.ReleaseComObject(policy); } catch { }
            }
        }

        private static bool HasFirewallRule(string ruleName)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "netsh",
                    Arguments = string.Format("advfirewall firewall show rule name=\"{0}\"", ruleName),
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using (var proc = Process.Start(psi))
                {
                    if (proc == null) return false;
                    string stdout = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit(3000);
                    return proc.ExitCode == 0 && stdout.IndexOf(ruleName, StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch { return false; }
        }

        public static bool RunElevatedAction(string arg)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = CurrentExePath(),
                    Arguments = arg,
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using (var proc = Process.Start(psi))
                {
                    if (proc == null) return false;
                    proc.WaitForExit(15000);
                    return proc.ExitCode == 0;
                }
            }
            catch
            {
                return false;
            }
        }

        public static int ApplyFirewallRulesDirect(AppConfig config)
        {
            string exe = CurrentExePath();
            bool ok = true;
            RunNetsh(string.Format("advfirewall firewall delete rule name=\"{0}\"", FirewallRuleTcp));
            RunNetsh(string.Format("advfirewall firewall delete rule name=\"{0}\"", FirewallRuleUdp));
            RunNetsh(string.Format("advfirewall firewall delete rule name=\"{0}\"", FirewallRuleApp));

            ok &= RunNetsh(string.Format(
                "advfirewall firewall add rule name=\"{0}\" dir=in action=allow protocol=TCP localport={1} profile=private,domain enable=yes",
                FirewallRuleTcp, config.PcPort));
            ok &= RunNetsh(string.Format(
                "advfirewall firewall add rule name=\"{0}\" dir=in action=allow protocol=UDP localport={1} profile=private,domain enable=yes",
                FirewallRuleUdp, config.UdpDiscoveryPort));
            ok &= RunNetsh(string.Format(
                "advfirewall firewall add rule name=\"{0}\" dir=in action=allow program=\"{1}\" profile=private,domain enable=yes",
                FirewallRuleApp, exe));

            return ok ? 0 : 1;
        }

        private static bool RunNetsh(string args)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "netsh",
                    Arguments = args,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using (var proc = Process.Start(psi))
                {
                    if (proc == null) return false;
                    proc.WaitForExit(5000);
                    return proc.ExitCode == 0;
                }
            }
            catch { return false; }
        }

        private static bool IsIgnoredNetworkName(string name, List<string> ignoredKeywords)
        {
            if (string.IsNullOrEmpty(name) || ignoredKeywords == null) return false;
            string lower = name.ToLowerInvariant();
            for (int i = 0; i < ignoredKeywords.Count; i++)
            {
                string kw = ignoredKeywords[i];
                if (!string.IsNullOrEmpty(kw) && lower.IndexOf(kw.ToLowerInvariant(), StringComparison.Ordinal) >= 0)
                    return true;
            }
            return false;
        }

        public static void InspectNetworkProfile(List<string> ignoredKeywords, out bool hasPublic, out string summary)
        {
            hasPublic = false;
            summary = "已连接专用局域网";
            try
            {
                Type nlmType = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"));
                if (nlmType == null) return;
                dynamic nlm = Activator.CreateInstance(nlmType);
                try
                {
                    // NLM_ENUM_NETWORK_CONNECTED = 1
                    dynamic networks = nlm.GetNetworks(1);
                    int privateCount = 0;
                    int publicCount = 0;
                    int domainCount = 0;
                    var publicNames = new List<string>();
                    foreach (dynamic net in networks)
                    {
                        try
                        {
                            string name = Convert.ToString(net.GetName() ?? "");
                            if (IsIgnoredNetworkName(name, ignoredKeywords)) continue;
                            int cat = (int)net.GetCategory();
                            if (cat == 0)
                            {
                                publicCount++;
                                if (!string.IsNullOrEmpty(name)) publicNames.Add(name);
                            }
                            else if (cat == 1) privateCount++;
                            else if (cat == 2) domainCount++;
                        }
                        catch { }
                    }
                    if (publicCount > 0)
                    {
                        hasPublic = true;
                        summary = "公用网络（" + string.Join("、", publicNames.ToArray()) + "）可能拦截头显连接";
                    }
                    else if (privateCount > 0 || domainCount > 0)
                    {
                        summary = domainCount > 0 ? "专用 / 域网络（正常）" : "专用网络（正常）";
                    }
                    else
                    {
                        summary = "未检测到已连接局域网";
                    }
                }
                finally { try { Marshal.ReleaseComObject(nlm); } catch { } }
            }
            catch
            {
                summary = "无法读取网络配置文件";
            }
        }

        public static int SetConnectedPublicNetworksPrivateDirect(List<string> ignoredKeywords)
        {
            try
            {
                Type nlmType = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"));
                if (nlmType == null) return 1;
                dynamic nlm = Activator.CreateInstance(nlmType);
                try
                {
                    dynamic networks = nlm.GetNetworks(1);
                    foreach (dynamic net in networks)
                    {
                        try
                        {
                            string name = Convert.ToString(net.GetName() ?? "");
                            if (IsIgnoredNetworkName(name, ignoredKeywords)) continue;
                            int cat = (int)net.GetCategory();
                            if (cat == 0) net.SetCategory(1); // Private
                        }
                        catch { }
                    }
                    return 0;
                }
                finally { try { Marshal.ReleaseComObject(nlm); } catch { } }
            }
            catch { return 1; }
        }

        public static string CreateLinkedDesktopShortcut()
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string lnkPath = Path.Combine(desktop, "PICO 互联（含文件联动）.lnk");
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) throw new Exception("无法创建快捷方式（WScript.Shell 不可用）");
            dynamic shell = Activator.CreateInstance(shellType);
            try
            {
                dynamic sc = shell.CreateShortcut(lnkPath);
                sc.TargetPath = CurrentExePath();
                sc.Arguments = "--launch-pico";
                sc.WorkingDirectory = Path.GetDirectoryName(CurrentExePath());
                sc.Description = "启动 PICO 互联并自动伴随运行空间文件跨屏拖拽，关闭 PICO 互联时自动退出";
                string picoExe = PicoDetector.FindPicoConnectExePath();
                if (!string.IsNullOrEmpty(picoExe)) sc.IconLocation = picoExe + ",0";
                sc.Save();
            }
            finally { try { Marshal.ReleaseComObject(shell); } catch { } }
            return lnkPath;
        }

        public static EnvironmentStatus InspectEnvironment(AppConfig config)
        {
            bool hasPublic;
            string netSummary;
            InspectNetworkProfile(config.IgnoredNicKeywords, out hasPublic, out netSummary);
            return new EnvironmentStatus
            {
                AutostartEnabled = IsAutostartEnabled(),
                FirewallConfigured = IsFirewallConfigured(),
                HasPublicNetwork = hasPublic,
                NetworkSummary = netSummary,
                LocalLanIps = NetworkHelper.ListLocalLanIps(config.IgnoredNicKeywords, ""),
                PicoExePath = PicoDetector.FindPicoConnectExePath()
            };
        }
    }
}
