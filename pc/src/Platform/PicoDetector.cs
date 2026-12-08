using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using PicoSpatialFileLink.Core;

namespace PicoSpatialFileLink.Platform
{
    public static class PicoDetector
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MIB_TCPROW_OWNER_PID
        {
            public uint state;
            public uint localAddr;
            public uint localPort;
            public uint remoteAddr;
            public uint remotePort;
            public uint owningPid;
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int dwOutBufLen, bool sort, int ipVersion, int tblClass, uint reserved);

        private const int AF_INET = 2;
        private const int TCP_TABLE_OWNER_PID_ALL = 5;
        private const uint MIB_TCP_STATE_ESTAB = 5;

        public static PicoProbeResult Probe()
        {
            var result = new PicoProbeResult
            {
                DesktopPath = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
            };

            var streamingPids = new HashSet<uint>();
            Process[] procs;
            try { procs = Process.GetProcesses(); }
            catch { return result; }

            for (int i = 0; i < procs.Length; i++)
            {
                var proc = procs[i];
                try
                {
                    string name = proc.ProcessName ?? "";
                    if (name.IndexOf("PICO Connect", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        result.HasClient = true;
                        if (name.IndexOf("Remote Control", StringComparison.OrdinalIgnoreCase) >= 0)
                            result.HasRemoteControl = true;
                        streamingPids.Add((uint)proc.Id);
                    }
                    else if (name.IndexOf("PICO Streaming Service", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        result.HasStreamingService = true;
                        if (name.IndexOf(".Host", StringComparison.OrdinalIgnoreCase) >= 0)
                            result.HasStreamingHost = true;
                        streamingPids.Add((uint)proc.Id);
                    }
                }
                catch { }
                finally { try { proc.Dispose(); } catch { } }
            }

            if (streamingPids.Count > 0)
            {
                int bufSize = 0;
                GetExtendedTcpTable(IntPtr.Zero, ref bufSize, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
                if (bufSize > 0)
                {
                    IntPtr ptr = Marshal.AllocHGlobal(bufSize);
                    try
                    {
                        if (GetExtendedTcpTable(ptr, ref bufSize, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0) == 0)
                        {
                            int count = Marshal.ReadInt32(ptr);
                            IntPtr rowPtr = IntPtr.Add(ptr, 4);
                            int rowSize = Marshal.SizeOf(typeof(MIB_TCPROW_OWNER_PID));
                            for (int i = 0; i < count; i++)
                            {
                                var row = (MIB_TCPROW_OWNER_PID)Marshal.PtrToStructure(rowPtr, typeof(MIB_TCPROW_OWNER_PID));
                                rowPtr = IntPtr.Add(rowPtr, rowSize);
                                if (row.state != MIB_TCP_STATE_ESTAB) continue;
                                if (!streamingPids.Contains(row.owningPid)) continue;
                                string localIp = new IPAddress(row.localAddr).ToString();
                                string remoteIp = new IPAddress(row.remoteAddr).ToString();
                                if (NetworkHelper.IsLanIpv4(remoteIp) && NetworkHelper.IsLanIpv4(localIp) && localIp != remoteIp)
                                {
                                    if (!result.HeadsetIps.Contains(remoteIp)) result.HeadsetIps.Add(remoteIp);
                                    if (!result.PcIps.Contains(localIp)) result.PcIps.Add(localIp);
                                }
                            }
                        }
                    }
                    finally { Marshal.FreeHGlobal(ptr); }
                }
            }

            result.Connected = result.HeadsetIps.Count > 0 || (result.HasStreamingHost && result.HasRemoteControl);
            return result;
        }

        public static bool IsPicoClientRunning()
        {
            try
            {
                var procs = Process.GetProcesses();
                for (int i = 0; i < procs.Length; i++)
                {
                    bool hit = false;
                    try
                    {
                        string name = procs[i].ProcessName ?? "";
                        hit = name.IndexOf("PICO Connect", StringComparison.OrdinalIgnoreCase) >= 0;
                    }
                    catch { }
                    finally { try { procs[i].Dispose(); } catch { } }
                    if (hit) return true;
                }
            }
            catch { }
            return false;
        }

        public static string FindPicoConnectExePath()
        {
            string[] candidates = new string[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PICO Connect", "PICO Connect.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "PICO Connect", "PICO Connect.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "PICO Connect", "PICO Connect.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PICO Connect", "PICO Connect.exe")
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                try { if (File.Exists(candidates[i])) return candidates[i]; } catch { }
            }

            string fromReg = SearchUninstallRegistry(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall");
            if (!string.IsNullOrEmpty(fromReg)) return fromReg;
            fromReg = SearchUninstallRegistry(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (!string.IsNullOrEmpty(fromReg)) return fromReg;
            fromReg = SearchUninstallRegistry(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall");
            return fromReg ?? "";
        }

        private static string SearchUninstallRegistry(RegistryKey root, string subKeyPath)
        {
            try
            {
                using (var key = root.OpenSubKey(subKeyPath))
                {
                    if (key == null) return "";
                    string[] names = key.GetSubKeyNames();
                    for (int i = 0; i < names.Length; i++)
                    {
                        try
                        {
                            using (var sub = key.OpenSubKey(names[i]))
                            {
                                if (sub == null) continue;
                                string display = Convert.ToString(sub.GetValue("DisplayName") ?? "");
                                if (display.IndexOf("PICO Connect", StringComparison.OrdinalIgnoreCase) < 0 &&
                                    display.IndexOf("PICO 互联", StringComparison.OrdinalIgnoreCase) < 0) continue;

                                string loc = Convert.ToString(sub.GetValue("InstallLocation") ?? "").Trim('"');
                                if (!string.IsNullOrEmpty(loc))
                                {
                                    string exe = Path.Combine(loc, "PICO Connect.exe");
                                    if (File.Exists(exe)) return exe;
                                }
                                string icon = Convert.ToString(sub.GetValue("DisplayIcon") ?? "").Trim('"');
                                int comma = icon.IndexOf(',');
                                if (comma > 0) icon = icon.Substring(0, comma).Trim('"');
                                if (icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(icon)) return icon;
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return "";
        }
    }
}
