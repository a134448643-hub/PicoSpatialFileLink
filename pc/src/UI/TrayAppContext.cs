using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using PicoSpatialFileLink.Core;
using PicoSpatialFileLink.Platform;

namespace PicoSpatialFileLink.UI
{
    public sealed class TrayAppContext : ApplicationContext
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const int SW_RESTORE = 9;

        private readonly AppConfig _config;
        private readonly DragOverlayForm _overlay;
        private readonly ShellDragWatcher _watcher;
        private readonly BridgeEngine _engine;
        private readonly SettingsForm _settingsForm;
        private readonly NotifyIcon _trayIcon;
        private readonly ToolStripMenuItem _miStatus;
        private readonly ToolStripMenuItem _miAutostart;
        private readonly EventWaitHandle _wakeSignal;
        private readonly bool _exitWithPico;
        private System.Windows.Forms.Timer _picoLifecycleTimer;
        private bool _picoEverSeen;
        private int _picoStartupGraceTicks;
        private volatile bool _disposed;
        private DateTime _lastShowSettingsUtc = DateTime.MinValue;

        private Icon _iconDormant;
        private Icon _iconActive;
        private Icon _iconLinked;

        public TrayAppContext(AppConfig config, bool startHidden, bool exitWithPico, EventWaitHandle wakeSignal)
        {
            _config = config;
            _exitWithPico = exitWithPico;
            _wakeSignal = wakeSignal;

            _overlay = new DragOverlayForm();
            _watcher = new ShellDragWatcher(_config, _overlay);
            _engine = new BridgeEngine(_config, _watcher, _overlay);

            _watcher.PcSelectionChanged += _engine.OnPcSelectionChanged;
            _watcher.VrSelectionHoverChanged += _engine.OnVrSelectionHoverChanged;
            _watcher.VrSelectionConfirmRequested += _engine.OnVrSelectionConfirmRequested;
            _watcher.VrSelectionCancelRequested += _engine.OnVrSelectionCancelRequested;
            _watcher.VrPointerLeftDetected += _engine.OnVrPointerLeftDetected;
            _engine.AuthorizeDeviceCallback = PromptAuthorizeDevice;

            _settingsForm = new SettingsForm(_config, _engine);
            _settingsForm.HideTrayChanged += delegate(bool hide)
            {
                if (_trayIcon != null && !_disposed) _trayIcon.Visible = !hide;
            };
            _engine.StatusChanged += OnStatusChanged;
            _engine.LogAppended += _settingsForm.AppendLog;
            _engine.OpenSettingsRequested += InvokeShowSettings;
            _overlay.WakeRequested += ShowSettings;

            _iconDormant = BuildTrayIcon(Color.FromArgb(148, 163, 184));
            _iconActive = BuildTrayIcon(Color.FromArgb(38, 187, 255));
            _iconLinked = BuildTrayIcon(Color.FromArgb(52, 211, 153));

            _miStatus = new ToolStripMenuItem("状态：等待连接") { Enabled = false };
            _miAutostart = new ToolStripMenuItem("开机静默自启")
            {
                Checked = SystemSetup.IsAutostartEnabled(),
                CheckOnClick = true
            };
            _miAutostart.Click += delegate
            {
                SystemSetup.SetAutostart(_miAutostart.Checked);
                _miAutostart.Checked = SystemSetup.IsAutostartEnabled();
                _settingsForm.RefreshEnvironmentUi();
            };

            var menu = new ContextMenuStrip();
            menu.Items.Add(_miStatus);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("打开主界面", null, delegate { ShowSettings(); });
            menu.Items.Add("立即连接", null, delegate { _engine.ForceProbeNow(); });
            menu.Items.Add(_miAutostart);
            menu.Items.Add("清除已信任头显", null, delegate
            {
                _engine.RevokeAllTrustedDevices();
                MessageBox.Show("已清除所有已信任头显并立即断开现有连接，下次连接时需重新授权。", "PICOSpacePro文件互传", MessageBoxButtons.OK, MessageBoxIcon.Information);
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, delegate { ExitCleanly(); });

            _trayIcon = new NotifyIcon
            {
                Icon = _iconDormant,
                Text = "PICOSpacePro文件互传（等待连接）",
                ContextMenuStrip = menu,
                Visible = !_config.HideTrayWhenClosed
            };
            _trayIcon.DoubleClick += delegate { ShowSettings(); };

            if (_wakeSignal != null)
            {
                var wakeThread = new Thread(WaitWakeLoop) { IsBackground = true };
                wakeThread.Start();
            }

            if (!startHidden)
            {
                ShowSettings();
            }

            _engine.Start();

            if (_exitWithPico)
            {
                _picoLifecycleTimer = new System.Windows.Forms.Timer { Interval = 3000 };
                _picoLifecycleTimer.Tick += OnPicoLifecycleTick;
                _picoLifecycleTimer.Start();
            }
        }

        private void OnPicoLifecycleTick(object sender, EventArgs e)
        {
            bool running = PicoDetector.IsPicoClientRunning();
            if (running)
            {
                _picoEverSeen = true;
                return;
            }
            _picoStartupGraceTicks++;
            // Wait up to 30s for PICO Connect to spawn; once it has run and closed, exit cleanly
            if ((_picoEverSeen && !_engine.IsExportBusy) || _picoStartupGraceTicks > 12)
            {
                ExitCleanly();
            }
        }

        private void InvokeShowSettings()
        {
            if (_disposed || _overlay == null || _overlay.IsDisposed) return;
            try
            {
                if (_overlay.InvokeRequired)
                {
                    _overlay.BeginInvoke((Action)ShowSettings);
                }
                else
                {
                    ShowSettings();
                }
            }
            catch { }
        }

        private void WaitWakeLoop()
        {
            while (!_disposed)
            {
                try
                {
                    if (_wakeSignal.WaitOne(1000))
                    {
                        if (_disposed) break;
                        InvokeShowSettings();
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    Thread.Sleep(200);
                }
            }
        }

        private void OnStatusChanged(BridgeStatusSnapshot snap)
        {
            _settingsForm.UpdateBridgeStatus(snap);
            if (_overlay.IsDisposed) return;
            try
            {
                _overlay.BeginInvoke((Action)delegate
                {
                    if (_disposed || _trayIcon == null) return;
                    if (snap.SseClientCount > 0)
                    {
                        _trayIcon.Icon = _iconLinked;
                        _trayIcon.Text = "PICOSpacePro文件互传（已连接）";
                        _miStatus.Text = "状态：已连接";
                    }
                    else if (snap.Active)
                    {
                        _trayIcon.Icon = _iconActive;
                        _trayIcon.Text = "PICOSpacePro文件互传（等待连接）";
                        _miStatus.Text = "状态：等待连接";
                    }
                    else
                    {
                        _trayIcon.Icon = _iconDormant;
                        _trayIcon.Text = "PICOSpacePro文件互传（等待连接）";
                        _miStatus.Text = "状态：等待连接";
                    }
                    _miAutostart.Checked = SystemSetup.IsAutostartEnabled();
                });
            }
            catch { }
        }

        private bool PromptAuthorizeDevice(string deviceId, string deviceName, string remoteIp)
        {
            if (_disposed || _overlay == null || _overlay.IsDisposed || _settingsForm == null || _settingsForm.IsDisposed) return false;
            bool allowed = false;
            var done = new ManualResetEventSlim(false);
            string displayName = string.IsNullOrEmpty(deviceName) ? "PICO 头显" : deviceName;
            string displayIp = string.IsNullOrEmpty(remoteIp) ? "局域网" : remoteIp;

            try
            {
                Action present = delegate
                {
                    if (_disposed || _settingsForm == null || _settingsForm.IsDisposed)
                    {
                        done.Set();
                        return;
                    }
                    // Bring SettingsForm right to the front on the user's current screen (TopMost while awaiting decision)
                    _lastShowSettingsUtc = DateTime.MinValue;
                    ShowSettings();
                    _settingsForm.ShowPairRequest(displayName, displayIp, delegate(bool ok)
                    {
                        allowed = ok;
                        done.Set();
                    });
                    try
                    {
                        ShowWindow(_settingsForm.Handle, SW_RESTORE);
                        BringWindowToTop(_settingsForm.Handle);
                        SetForegroundWindow(_settingsForm.Handle);
                        _settingsForm.Activate();
                    }
                    catch { }
                };
                if (_overlay.InvokeRequired) _overlay.BeginInvoke(present);
                else present();

                done.Wait(42000);
            }
            catch
            {
                allowed = false;
            }
            finally
            {
                done.Dispose();
            }
            return allowed;
        }

        private void ShowSettings()
        {
            if (_disposed || _settingsForm == null || _settingsForm.IsDisposed) return;
            DateTime now = DateTime.UtcNow;
            if (_settingsForm.Visible && (now - _lastShowSettingsUtc).TotalMilliseconds < 180) return;
            _lastShowSettingsUtc = now;

            _settingsForm.RefreshEnvironmentUi();
            _settingsForm.UpdateBridgeStatus(_engine.GetSnapshot());

            // Center on the screen where the user's cursor currently is (supports physical & virtual displays)
            bool wasHidden = !_settingsForm.Visible;
            if (wasHidden)
            {
                try
                {
                    Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
                    int x = area.Left + Math.Max(0, (area.Width - _settingsForm.Width) / 2);
                    int y = area.Top + Math.Max(0, (area.Height - _settingsForm.Height) / 2);
                    _settingsForm.StartPosition = FormStartPosition.Manual;
                    _settingsForm.Location = new Point(x, y);
                }
                catch { }
            }
            else
            {
                bool onAnyScreen = false;
                Rectangle bounds = _settingsForm.Bounds;
                Screen[] allScreens = Screen.AllScreens;
                for (int i = 0; i < allScreens.Length; i++)
                {
                    if (allScreens[i].WorkingArea.IntersectsWith(bounds))
                    {
                        onAnyScreen = true;
                        break;
                    }
                }
                if (!onAnyScreen)
                {
                    Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
                    int x = area.Left + Math.Max(0, (area.Width - _settingsForm.Width) / 2);
                    int y = area.Top + Math.Max(0, (area.Height - _settingsForm.Height) / 2);
                    _settingsForm.StartPosition = FormStartPosition.Manual;
                    _settingsForm.Location = new Point(x, y);
                }
            }

            if (wasHidden) _settingsForm.Show();
            if (_settingsForm.WindowState == FormWindowState.Minimized)
                _settingsForm.WindowState = FormWindowState.Normal;

            if (wasHidden)
            {
                // Re-center once after DPI scale adjustment on target monitor
                try
                {
                    Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
                    int x = area.Left + Math.Max(0, (area.Width - _settingsForm.Width) / 2);
                    int y = area.Top + Math.Max(0, (area.Height - _settingsForm.Height) / 2);
                    _settingsForm.Location = new Point(x, y);
                }
                catch { }
            }

            try
            {
                ShowWindow(_settingsForm.Handle, SW_RESTORE);
                SetWindowPos(_settingsForm.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                SetWindowPos(_settingsForm.Handle, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                BringWindowToTop(_settingsForm.Handle);
                SetForegroundWindow(_settingsForm.Handle);
            }
            catch { }
            _settingsForm.Activate();
            _settingsForm.ForceRepaintAll();
        }

        private void ExitCleanly()
        {
            if (_disposed) return;
            _disposed = true;
            if (_picoLifecycleTimer != null)
            {
                try { _picoLifecycleTimer.Stop(); _picoLifecycleTimer.Dispose(); } catch { }
            }
            try { _trayIcon.Visible = false; _trayIcon.Dispose(); } catch { }
            try { _engine.Dispose(); } catch { }
            try { _watcher.Dispose(); } catch { }
            try { _settingsForm.AllowRealClose(); _settingsForm.Close(); _settingsForm.Dispose(); } catch { }
            try { _overlay.Close(); _overlay.Dispose(); } catch { }
            try { if (_iconDormant != null) _iconDormant.Dispose(); } catch { }
            try { if (_iconActive != null) _iconActive.Dispose(); } catch { }
            try { if (_iconLinked != null) _iconLinked.Dispose(); } catch { }
            ExitThread();
        }

        private static Icon BuildTrayIcon(Color statusDotColor)
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.Clear(Color.Transparent);

                bool drewBase = false;
                try
                {
                    using (Icon exeIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath))
                    {
                        if (exeIcon != null)
                        {
                            using (Bitmap src = exeIcon.ToBitmap())
                            {
                                g.DrawImage(src, new Rectangle(0, 0, 32, 32));
                                drewBase = true;
                            }
                        }
                    }
                }
                catch { }

                if (!drewBase)
                {
                    using (var bg = new SolidBrush(Color.FromArgb(250, 248, 250, 255))) g.FillEllipse(bg, 1, 1, 30, 30);
                    using (var fld = new SolidBrush(Color.FromArgb(255, 245, 184, 30))) g.FillRectangle(fld, 7, 10, 18, 13);
                }

                // Subtle bottom-right live status dot synced with connection state
                using (var ring = new SolidBrush(Color.FromArgb(245, 16, 20, 30)))
                using (var dot = new SolidBrush(statusDotColor))
                {
                    g.FillEllipse(ring, 20, 20, 11, 11);
                    g.FillEllipse(dot, 22, 22, 7, 7);
                }

                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (var tmp = Icon.FromHandle(hIcon))
                    {
                        return (Icon)tmp.Clone();
                    }
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
        }
    }
}
