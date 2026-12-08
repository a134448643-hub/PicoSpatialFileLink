using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using PicoSpatialFileLink.Core;
using PicoSpatialFileLink.Platform;
using PicoSpatialFileLink.UI;

namespace PicoSpatialFileLink
{
    internal static class Program
    {
        private const string MutexName = "Local\\PicoSpatialFileLink_SingleInstance_v1";
        private const string WakeEventName = "Local\\PicoSpatialFileLink_WakeUi_v1";
        private static readonly IntPtr HWND_BROADCAST = new IntPtr(0xFFFF);
        private const int ASFW_ANY = -1;

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int dwProcessId);

        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int dwProcessId);

        internal static readonly uint WakeWindowMessage = RegisterWindowMessage("PicoSpatialFileLink_WakeUi_v1");

        private static void WriteCliJson(object payload)
        {
            string line = SimpleJson.Serialize(payload) + Environment.NewLine;
            try
            {
                if (!Console.IsOutputRedirected) AttachConsole(-1);
            }
            catch { }
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(line);
                using (var stdout = Console.OpenStandardOutput())
                {
                    stdout.Write(bytes, 0, bytes.Length);
                    stdout.Flush();
                }
            }
            catch
            {
                try { Console.Write(line); } catch { }
            }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            EnableHighDpi();
            var argSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++) argSet.Add(args[i] ?? "");
            }

            AppConfig config = AppConfig.Load();

            // 1. One-shot elevated environment setup helpers
            if (argSet.Contains("--fix-firewall"))
            {
                return SystemSetup.ApplyFirewallRulesDirect(config);
            }
            if (argSet.Contains("--fix-network"))
            {
                return SystemSetup.SetConnectedPublicNetworksPrivateDirect(config.IgnoredNicKeywords);
            }

            // 2. Non-invasive diagnostic / self-check CLI modes
            if (argSet.Contains("--probe"))
            {
                return RunProbeCli(config);
            }
            if (argSet.Contains("--self-check"))
            {
                return RunSelfCheckCli(config);
            }

            // 3. Linked launcher mode (--launch-pico): start official PICO Connect and accompany it
            bool launchPico = argSet.Contains("--launch-pico");
            if (launchPico)
            {
                TryStartOfficialPicoConnect();
            }

            // 4. Single-instance guard
            bool createdNew;
            using (var mutex = new Mutex(true, MutexName, out createdNew))
            {
                EventWaitHandle wakeEvent = null;
                try { wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName); } catch { }

                if (!createdNew)
                {
                    if (!argSet.Contains("--background") && !launchPico)
                    {
                        try { AllowSetForegroundWindow(ASFW_ANY); } catch { }
                        if (wakeEvent != null)
                        {
                            try { wakeEvent.Set(); } catch { }
                        }
                        else
                        {
                            try
                            {
                                using (var existingWake = EventWaitHandle.OpenExisting(WakeEventName))
                                {
                                    existingWake.Set();
                                }
                            }
                            catch { }
                        }
                        if (WakeWindowMessage != 0)
                        {
                            try { PostMessage(HWND_BROADCAST, WakeWindowMessage, IntPtr.Zero, IntPtr.Zero); } catch { }
                        }
                    }
                    if (wakeEvent != null) try { wakeEvent.Dispose(); } catch { }
                    return 0;
                }

                bool startHidden = argSet.Contains("--background") || launchPico;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate { };
                using (var ctx = new TrayAppContext(config, startHidden, launchPico, wakeEvent))
                {
                    Application.Run(ctx);
                }

                if (wakeEvent != null) try { wakeEvent.Dispose(); } catch { }
                return 0;
            }
        }

        private static void EnableHighDpi()
        {
            try
            {
                if (!SetProcessDpiAwarenessContext(new IntPtr(-4))) SetProcessDPIAware();
            }
            catch
            {
                try { SetProcessDPIAware(); } catch { }
            }
        }

        private static void TryStartOfficialPicoConnect()
        {
            try
            {
                if (PicoDetector.IsPicoClientRunning()) return;
                string exe = PicoDetector.FindPicoConnectExePath();
                if (!string.IsNullOrEmpty(exe))
                {
                    Process.Start(new ProcessStartInfo { FileName = exe, UseShellExecute = true });
                }
            }
            catch { }
        }

        private static int RunProbeCli(AppConfig config)
        {
            var pico = PicoDetector.Probe();
            var env = SystemSetup.InspectEnvironment(config);
            var payload = new Dictionary<string, object>
            {
                { "ok", true },
                { "configPath", config.ConfigPath },
                { "pcPort", config.PcPort },
                { "vrPort", config.VrPort },
                { "udpDiscoveryPort", config.UdpDiscoveryPort },
                { "localLanIps", env.LocalLanIps },
                { "autostartEnabled", env.AutostartEnabled },
                { "firewallConfigured", env.FirewallConfigured },
                { "hasPublicNetwork", env.HasPublicNetwork },
                { "networkSummary", env.NetworkSummary },
                { "picoExePath", env.PicoExePath },
                { "picoConnected", pico.Connected },
                { "picoClientRunning", pico.HasClient },
                { "picoHeadsetIps", pico.HeadsetIps }
            };
            WriteCliJson(payload);
            return 0;
        }

        private static int RunSelfCheckCli(AppConfig config)
        {
            bool tcpOk = false;
            bool udpOk = false;
            string tcpErr = "";
            string udpErr = "";

            try
            {
                var l = new TcpListener(IPAddress.Any, config.PcPort);
                l.Start();
                l.Stop();
                tcpOk = true;
            }
            catch (Exception ex) { tcpErr = ex.Message; }

            try
            {
                using (var u = new UdpClient())
                {
                    u.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    u.Client.Bind(new IPEndPoint(IPAddress.Any, config.UdpDiscoveryPort));
                    udpOk = true;
                }
            }
            catch (Exception ex) { udpErr = ex.Message; }

            var env = SystemSetup.InspectEnvironment(config);
            var payload = new Dictionary<string, object>
            {
                { "ok", tcpOk && udpOk },
                { "tcpPortBindable", tcpOk },
                { "tcpPortError", tcpErr },
                { "udpPortBindable", udpOk },
                { "udpPortError", udpErr },
                { "pcPort", config.PcPort },
                { "udpPort", config.UdpDiscoveryPort },
                { "localLanIps", env.LocalLanIps },
                { "firewallConfigured", env.FirewallConfigured },
                { "networkSummary", env.NetworkSummary }
            };
            WriteCliJson(payload);
            return (tcpOk && udpOk) ? 0 : 1;
        }
    }
}
