using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using PicoSpatialFileLink.Core;
using PicoSpatialFileLink.Platform;

namespace PicoSpatialFileLink.UI
{
    internal sealed class PillButton : Control
    {
        private bool _hover;
        private bool _pressed;
        public bool Primary { get; set; }
        public bool SuccessTone { get; set; }
        public Color AccentColor { get; set; }

        public PillButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            TabStop = false;
            Cursor = Cursors.Hand;
            Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            AccentColor = Color.FromArgb(38, 187, 255);
            Size = new Size(96, 32);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }

        public void ResetVisualState()
        {
            _hover = false;
            _pressed = false;
            Invalidate();
        }

        protected override void OnPaintBackground(PaintEventArgs pevent) { }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            var rect = new Rectangle(1, 1, Math.Max(4, Width - 3), Math.Max(4, Height - 3));
            int radius = Math.Max(4, rect.Height / 2);
            using (var gp = UiDraw.RoundedRect(rect, radius))
            {
                Color bg;
                Color border;
                Color fg;
                if (!Enabled)
                {
                    bg = Color.FromArgb(30, 38, 54);
                    border = Color.FromArgb(46, 56, 76);
                    fg = Color.FromArgb(118, 130, 152);
                }
                else if (SuccessTone)
                {
                    bg = _pressed ? Color.FromArgb(16, 118, 86) : (_hover ? Color.FromArgb(24, 146, 108) : Color.FromArgb(20, 128, 94));
                    border = Color.FromArgb(52, 211, 153);
                    fg = Color.FromArgb(236, 255, 246);
                }
                else if (Primary)
                {
                    bg = _pressed ? ControlPaint.Dark(AccentColor, 0.08f) : (_hover ? ControlPaint.Light(AccentColor, 0.12f) : AccentColor);
                    border = bg;
                    fg = Color.FromArgb(10, 17, 28);
                }
                else
                {
                    bg = _pressed ? Color.FromArgb(46, 58, 80) : (_hover ? Color.FromArgb(40, 50, 70) : Color.FromArgb(31, 39, 56));
                    border = _hover ? Color.FromArgb(92, 114, 148) : Color.FromArgb(56, 68, 92);
                    fg = Color.FromArgb(236, 242, 252);
                }

                using (var br = new SolidBrush(bg)) g.FillPath(br, gp);
                using (var pen = new Pen(border, 1f)) g.DrawPath(pen, gp);
                using (var tb = new SolidBrush(fg))
                {
                    var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
                    g.DrawString(Text, Font, tb, rect, sf);
                }
            }
        }
    }

    internal sealed class ModernToggle : Control
    {
        private bool _checked;
        private bool _hover;
        public event EventHandler CheckedChanged;

        public bool Checked
        {
            get { return _checked; }
            set
            {
                if (_checked == value) return;
                _checked = value;
                Invalidate();
            }
        }

        public ModernToggle()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            TabStop = false;
            Cursor = Cursors.Hand;
            Size = new Size(44, 24);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        public void ResetVisualState()
        {
            _hover = false;
            Invalidate();
        }

        protected override void OnClick(EventArgs e)
        {
            _checked = !_checked;
            Invalidate();
            var handler = CheckedChanged;
            if (handler != null) handler(this, EventArgs.Empty);
            base.OnClick(e);
        }

        protected override void OnPaintBackground(PaintEventArgs pevent) { }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new Rectangle(1, 1, Math.Max(8, Width - 3), Math.Max(8, Height - 3));
            Color track = _checked
                ? (_hover ? Color.FromArgb(72, 200, 255) : Color.FromArgb(38, 187, 255))
                : (_hover ? Color.FromArgb(62, 74, 98) : Color.FromArgb(46, 56, 76));

            using (var gp = UiDraw.RoundedRect(rect, rect.Height / 2))
            using (var br = new SolidBrush(track))
            {
                g.FillPath(br, gp);
            }

            int pad = Math.Max(2, rect.Height / 7);
            int knobSize = Math.Max(4, rect.Height - pad * 2);
            int knobX = _checked ? (rect.Right - knobSize - pad) : (rect.Left + pad);
            int knobY = rect.Top + pad;
            using (var kb = new SolidBrush(Color.White))
            {
                g.FillEllipse(kb, knobX, knobY, knobSize, knobSize);
            }
        }
    }

    internal sealed class StatusBadge : Control
    {
        public Color PillBackColor { get; set; }
        public Color PillTextColor { get; set; }

        public StatusBadge()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            TabStop = false;
            Font = new Font("Microsoft YaHei UI", 8f, FontStyle.Bold);
            PillBackColor = Color.FromArgb(20, 52, 46);
            PillTextColor = Color.FromArgb(52, 211, 153);
            Size = new Size(76, 22);
        }

        protected override void OnPaintBackground(PaintEventArgs pevent) { }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            var rect = new Rectangle(0, 1, Math.Max(4, Width - 1), Math.Max(4, Height - 3));
            using (var gp = UiDraw.RoundedRect(rect, Math.Max(4, rect.Height / 2)))
            using (var br = new SolidBrush(PillBackColor))
            using (var tb = new SolidBrush(PillTextColor))
            {
                g.FillPath(br, gp);
                var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
                g.DrawString(Text, Font, tb, rect, sf);
            }
        }
    }

    internal sealed class GlassCard : Panel
    {
        public Color CardBackColor { get; set; }
        public Color CardBorderColor { get; set; }
        public int CornerRadius { get; set; }

        public GlassCard()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            CardBackColor = Color.FromArgb(22, 28, 41);
            CardBorderColor = Color.FromArgb(42, 54, 76);
            CornerRadius = 14;
            BackColor = Color.FromArgb(14, 18, 27);
        }

        protected override void OnPaintBackground(PaintEventArgs pevent) { }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new Rectangle(0, 0, Math.Max(4, Width - 1), Math.Max(4, Height - 1));
            int rad = Math.Min(CornerRadius, Math.Min(rect.Width / 2, rect.Height / 2));
            using (var gp = UiDraw.RoundedRect(rect, rad))
            using (var br = new SolidBrush(CardBackColor))
            using (var pen = new Pen(CardBorderColor, 1f))
            {
                g.FillPath(br, gp);
                g.DrawPath(pen, gp);
            }
        }
    }

    internal static class UiDraw
    {
        public static GraphicsPath RoundedRect(Rectangle bounds, int radius)
        {
            int r = Math.Max(1, Math.Min(radius, Math.Min(bounds.Width / 2, bounds.Height / 2)));
            int d = r * 2;
            var gp = new GraphicsPath();
            gp.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            gp.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            gp.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            gp.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }
    }

    public sealed class SettingsForm : Form
    {
        private const int WM_DPICHANGED = 0x02E0;
        private const int WM_SYSCOMMAND = 0x0112;
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_DWMCOMPOSITIONCHANGED = 0x031E;
        private const int SC_MAXIMIZE = 0xF030;
        private const int GWL_STYLE = -16;
        private const int GWL_EXSTYLE = -20;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        private const uint RDW_INVALIDATE = 0x0001;
        private const uint RDW_ERASE = 0x0004;
        private const uint RDW_ALLCHILDREN = 0x0080;
        private const uint RDW_UPDATENOW = 0x0100;
        private const uint RDW_FRAME = 0x0400;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool AdjustWindowRectExForDpi(ref RECT lpRect, uint dwStyle, bool bMenu, uint dwExStyle, uint dpi);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

        private static readonly Color BgColor = Color.FromArgb(14, 18, 27);
        private static readonly Color HeroBg = Color.FromArgb(24, 32, 48);
        private static readonly Color HeroBorder = Color.FromArgb(48, 66, 98);
        private static readonly Color CardBg = Color.FromArgb(22, 28, 41);
        private static readonly Color CardBorder = Color.FromArgb(42, 54, 76);
        private static readonly Color LogBg = Color.FromArgb(16, 20, 30);
        private static readonly Color TextPrimary = Color.FromArgb(244, 248, 255);
        private static readonly Color TextMuted = Color.FromArgb(146, 162, 188);
        private static readonly Color DividerColor = Color.FromArgb(38, 48, 68);
        private static readonly Color PairBg = Color.FromArgb(24, 48, 82);
        private static readonly Color PairBorder = Color.FromArgb(56, 189, 248);

        private readonly AppConfig _config;
        private readonly BridgeEngine _engine;
        private readonly List<string> _logBuffer = new List<string>();

        private float _scale = 1f;
        private float _fontScaleApplied = -1f;
        private bool _uiBuilt;
        private bool _applyingLayout;
        private bool _allowCloseExit;
        private bool _hasPublicNet;
        private Color _dotColor = Color.FromArgb(118, 132, 156);
        private readonly List<Font> _ownedFonts = new List<Font>();

        // Inline Pairing Authorization Banner (shown at top of SettingsForm, never buried behind Explorer)
        private GlassCard _pairCard;
        private Label _lblPairTitle;
        private Label _lblPairSub;
        private PillButton _btnPairAllow;
        private PillButton _btnPairDeny;
        private System.Windows.Forms.Timer _pairTimer;
        private bool _pairActive;
        private int _pairSecondsLeft;
        private string _pairRemoteIp = "";
        private Action<bool> _pairDecisionCallback;
        private DateTime _awaitingPairedSseUntilUtc = DateTime.MinValue;
        private DateTime _lastActivateEnvRefreshUtc = DateTime.MinValue;
        private volatile bool _envRefreshRunning;

        // Card 1: Status + IP + LAN Profile + Connect Button + About Icon
        private GlassCard _heroCard;
        private Panel _statusDot;
        private Label _lblStatusTitle;
        private PillButton _btnConnect;
        private PillButton _btnAbout;
        private Label _lblLanInfo;
        private Label _lblNetLabel;
        private StatusBadge _badgeNet;
        private PillButton _btnFixNet;

        // Floating About Popover (hover or click "!")
        private GlassCard _aboutPopup;
        private Label _lblAboutTitle;
        private Label _lblAboutText;
        private System.Windows.Forms.Timer _aboutHideTimer;
        private bool _aboutPinned;

        // Card 2: Quick Settings (Firewall on top, Toggles together below)
        private GlassCard _envCard;
        private Label _lblFwTitle;
        private StatusBadge _badgeFw;
        private PillButton _btnFixFw;
        private Panel _envDivider;
        private ModernToggle _toggleAutostart;
        private Label _lblAutostart;
        private ModernToggle _toggleHideTray;
        private Label _lblHideTray;
        public event Action<bool> HideTrayChanged;

        // Card 3: Default Save Path
        private GlassCard _pathCard;
        private Label _lblPathTitle;
        private Label _lblFallbackDir;
        private PillButton _btnPickDir;
        private PillButton _btnOpenDir;

        // Card 4: Live Log
        private Label _lblLogHeader;
        private GlassCard _logCard;
        private TextBox _txtLog;
        private Label _lblFoot;

        public SettingsForm(AppConfig config, BridgeEngine engine)
        {
            _config = config;
            _engine = engine;

            AutoScaleMode = AutoScaleMode.None;
            Text = "PICOSpacePro文件互传";
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            BackColor = BgColor;
            ForeColor = TextPrimary;
            DoubleBuffered = true;

            try
            {
                Icon exeIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (exeIcon != null) Icon = exeIcon;
            }
            catch { }

            BuildControls();
            _scale = ReadCurrentDpiScale();
            ApplyDpiWindowSizeAndLayout(false, 0, 0);
            ApplyDarkTitleBar();
            RefreshEnvironmentUi();
            UpdateBridgeStatus(_engine.GetSnapshot());
        }

        private float ReadCurrentDpiScale()
        {
            try
            {
                uint dpi = GetDpiForWindow(Handle);
                if (dpi >= 72 && dpi <= 384) return dpi / 96f;
            }
            catch { }
            try
            {
                using (var g = CreateGraphics())
                {
                    if (g.DpiX >= 72f && g.DpiX <= 384f) return g.DpiX / 96f;
                }
            }
            catch { }
            return 1f;
        }

        private int S(float logicalPx)
        {
            return (int)Math.Round(logicalPx * _scale);
        }

        private Size ComputeOuterSizeForClient(int clientW, int clientH, uint dpi)
        {
            try
            {
                var r = new RECT { Left = 0, Top = 0, Right = clientW, Bottom = clientH };
                uint style = (uint)GetWindowLong(Handle, GWL_STYLE);
                uint exStyle = (uint)GetWindowLong(Handle, GWL_EXSTYLE);
                if (AdjustWindowRectExForDpi(ref r, style, false, exStyle, dpi))
                {
                    return new Size(r.Right - r.Left, r.Bottom - r.Top);
                }
            }
            catch { }
            return SizeFromClientSize(new Size(clientW, clientH));
        }

        private void ApplyDpiWindowSizeAndLayout(bool moveToPos, int posX, int posY)
        {
            if (!_uiBuilt || _applyingLayout) return;
            _applyingLayout = true;
            try
            {
                if (WindowState == FormWindowState.Maximized) WindowState = FormWindowState.Normal;
                int idealClientW = S(530);
                int idealClientH = S(472);
                uint dpi = (uint)Math.Max(96, (int)Math.Round(_scale * 96f));
                Size outer = ComputeOuterSizeForClient(idealClientW, idealClientH, dpi);

                SuspendLayout();
                MinimumSize = Size.Empty;
                MaximumSize = Size.Empty;

                if (moveToPos && IsHandleCreated)
                {
                    SetWindowPos(Handle, IntPtr.Zero, posX, posY, outer.Width, outer.Height, SWP_NOZORDER | SWP_NOACTIVATE);
                }
                else
                {
                    Size = outer;
                }

                MinimumSize = outer;
                MaximumSize = outer;
                LayoutControlsToClient();
                ResumeLayout(true);
                Invalidate(true);
            }
            finally
            {
                _applyingLayout = false;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyDarkTitleBar();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            float liveScale = ReadCurrentDpiScale();
            if (Math.Abs(liveScale - _scale) > 0.01f || Math.Abs(ClientSize.Width - S(530)) > 8 || Math.Abs(ClientSize.Height - S(472)) > 8)
            {
                _scale = liveScale;
                ApplyDpiWindowSizeAndLayout(false, 0, 0);
            }
            ForceRepaintAll();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible && _uiBuilt)
            {
                float liveScale = ReadCurrentDpiScale();
                if (Math.Abs(liveScale - _scale) > 0.01f || Math.Abs(ClientSize.Width - S(530)) > 8 || Math.Abs(ClientSize.Height - S(472)) > 8)
                {
                    _scale = liveScale;
                    ApplyDpiWindowSizeAndLayout(false, 0, 0);
                }
                ForceRepaintAll();
            }
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            if (!_uiBuilt || IsDisposed) return;
            RecoverWindowPresentation(true);
        }

        public void RecoverWindowPresentation(bool refreshEnvAsync)
        {
            if (!_uiBuilt || IsDisposed) return;
            ResetAllInteractiveStates();
            float liveScale = ReadCurrentDpiScale();
            if (Math.Abs(liveScale - _scale) > 0.01f || Math.Abs(ClientSize.Width - S(530)) > 8 || Math.Abs(ClientSize.Height - S(472)) > 8)
            {
                _scale = liveScale;
                ApplyDpiWindowSizeAndLayout(false, 0, 0);
            }
            UpdateBridgeStatus(_engine.GetSnapshot());
            ForceRepaintAll();

            if (refreshEnvAsync && !_envRefreshRunning && (DateTime.UtcNow - _lastActivateEnvRefreshUtc).TotalMilliseconds >= 1500)
            {
                _lastActivateEnvRefreshUtc = DateTime.UtcNow;
                RefreshEnvironmentUiAsync();
            }
        }

        private void ResetAllInteractiveStates()
        {
            if (_btnConnect != null) _btnConnect.ResetVisualState();
            if (_btnAbout != null) _btnAbout.ResetVisualState();
            if (_btnFixNet != null) _btnFixNet.ResetVisualState();
            if (_btnFixFw != null) _btnFixFw.ResetVisualState();
            if (_btnPickDir != null) _btnPickDir.ResetVisualState();
            if (_btnOpenDir != null) _btnOpenDir.ResetVisualState();
            if (_btnPairAllow != null) _btnPairAllow.ResetVisualState();
            if (_btnPairDeny != null) _btnPairDeny.ResetVisualState();
            if (_toggleAutostart != null) _toggleAutostart.ResetVisualState();
            if (_toggleHideTray != null) _toggleHideTray.ResetVisualState();
        }

        public void RefreshEnvironmentUiAsync()
        {
            if (IsDisposed || _envRefreshRunning) return;
            _envRefreshRunning = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    var env = SystemSetup.InspectEnvironment(_config);
                    if (IsDisposed) return;
                    BeginInvoke((Action)delegate
                    {
                        if (IsDisposed) return;
                        ApplyEnvironmentSnapshot(env);
                        ForceRepaintAll();
                    });
                }
                catch { }
                finally
                {
                    _envRefreshRunning = false;
                }
            });
        }

        private void SetWindowTopMostNoRecreate(bool topMost)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                SetWindowPos(
                    Handle,
                    topMost ? HWND_TOPMOST : HWND_NOTOPMOST,
                    0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE
                );
            }
            catch { }
        }

        public void ForceRepaintAll()
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                Invalidate(true);
                RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ERASE | RDW_ALLCHILDREN | RDW_FRAME | RDW_UPDATENOW);
                Update();
            }
            catch { }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (!_uiBuilt || _applyingLayout || WindowState == FormWindowState.Minimized) return;
            if (WindowState == FormWindowState.Maximized)
            {
                ApplyDpiWindowSizeAndLayout(false, 0, 0);
                return;
            }
            LayoutControlsToClient();
        }

        protected override void WndProc(ref Message m)
        {
            // Prevent Aero Snap / titlebar double-click from maximizing this compact utility window
            if (m.Msg == WM_SYSCOMMAND && ((m.WParam.ToInt32() & 0xFFF0) == SC_MAXIMIZE))
            {
                return;
            }
            if (m.Msg == WM_DPICHANGED && _uiBuilt)
            {
                int newDpi = (int)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                if (newDpi >= 72 && newDpi <= 384)
                {
                    _scale = newDpi / 96f;
                    RECT suggested = (RECT)Marshal.PtrToStructure(m.LParam, typeof(RECT));
                    ApplyDpiWindowSizeAndLayout(true, suggested.Left, suggested.Top);
                    return;
                }
            }
            if (m.Msg == WM_DISPLAYCHANGE || m.Msg == WM_DWMCOMPOSITIONCHANGED)
            {
                base.WndProc(ref m);
                if (_uiBuilt && Visible) RecoverWindowPresentation(false);
                return;
            }
            base.WndProc(ref m);
        }

        public void AllowRealClose()
        {
            _allowCloseExit = true;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_allowCloseExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }

        private void ApplyDarkTitleBar()
        {
            try
            {
                int useDark = 1;
                if (DwmSetWindowAttribute(Handle, 20, ref useDark, sizeof(int)) != 0)
                {
                    DwmSetWindowAttribute(Handle, 19, ref useDark, sizeof(int));
                }
            }
            catch { }
        }

        private void BuildControls()
        {
            // ===== Inline Pairing Authorization Banner (hidden until a new headset requests pairing) =====
            _pairCard = new GlassCard
            {
                BackColor = BgColor,
                CardBackColor = PairBg,
                CardBorderColor = PairBorder,
                Visible = false
            };
            _lblPairTitle = new Label
            {
                Text = "新头显请求连接",
                ForeColor = TextPrimary,
                BackColor = PairBg,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft
            };
            _lblPairSub = new Label
            {
                Text = "允许此头显与电脑互传文件并记住信任吗？",
                ForeColor = Color.FromArgb(186, 224, 255),
                BackColor = PairBg,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft
            };
            _btnPairAllow = new PillButton
            {
                Text = "允许并记住",
                Primary = true,
                BackColor = PairBg
            };
            _btnPairAllow.Click += delegate { CompletePairRequest(true); };
            _btnPairDeny = new PillButton
            {
                Text = "拒绝",
                Primary = false,
                BackColor = PairBg
            };
            _btnPairDeny.Click += delegate { CompletePairRequest(false); };
            _pairTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _pairTimer.Tick += delegate
            {
                _pairSecondsLeft--;
                if (_pairSecondsLeft <= 0)
                {
                    CompletePairRequest(false);
                }
                else
                {
                    _lblPairSub.Text = string.Format("来自 {0} · 允许互传并记住？（{1}s 后自动拒绝）", _pairRemoteIp, _pairSecondsLeft);
                }
            };
            _pairCard.Controls.Add(_lblPairTitle);
            _pairCard.Controls.Add(_lblPairSub);
            _pairCard.Controls.Add(_btnPairAllow);
            _pairCard.Controls.Add(_btnPairDeny);
            Controls.Add(_pairCard);

            // ===== Card 1: Connection Status + IP + LAN Profile =====
            _heroCard = new GlassCard { BackColor = BgColor, CardBackColor = HeroBg, CardBorderColor = HeroBorder };

            _statusDot = new Panel { BackColor = HeroBg };
            _statusDot.Paint += delegate(object s, PaintEventArgs pe)
            {
                pe.Graphics.Clear(HeroBg);
                pe.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                int sz = Math.Max(6, Math.Min(_statusDot.Width, _statusDot.Height) - 2);
                using (var br = new SolidBrush(_dotColor)) pe.Graphics.FillEllipse(br, 1, 1, sz, sz);
            };

            _lblStatusTitle = new Label
            {
                Text = "等待连接",
                ForeColor = TextPrimary,
                BackColor = HeroBg,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft
            };

            _btnConnect = new PillButton
            {
                Text = "立即连接",
                Primary = true,
                BackColor = HeroBg
            };
            _btnConnect.Click += delegate
            {
                _engine.ForceProbeNow();
                RefreshEnvironmentUi();
            };

            _btnAbout = new PillButton
            {
                Text = "!",
                Primary = false,
                BackColor = HeroBg
            };
            _aboutHideTimer = new System.Windows.Forms.Timer { Interval = 260 };
            _aboutHideTimer.Tick += delegate
            {
                _aboutHideTimer.Stop();
                if (!_aboutPinned && _aboutPopup != null && _aboutPopup.Visible)
                {
                    Point p = PointToClient(Cursor.Position);
                    if (!_btnAbout.Bounds.Contains(_heroCard.PointToClient(Cursor.Position)) && !_aboutPopup.Bounds.Contains(p))
                    {
                        _aboutPopup.Visible = false;
                    }
                }
            };
            _btnAbout.MouseEnter += delegate
            {
                _aboutHideTimer.Stop();
                if (_aboutPopup != null) { _aboutPopup.Visible = true; _aboutPopup.BringToFront(); }
            };
            _btnAbout.MouseLeave += delegate
            {
                if (!_aboutPinned) _aboutHideTimer.Start();
            };
            _btnAbout.Click += delegate
            {
                _aboutHideTimer.Stop();
                if (_aboutPopup != null)
                {
                    if (_aboutPopup.Visible && _aboutPinned)
                    {
                        _aboutPinned = false;
                        _aboutPopup.Visible = false;
                    }
                    else
                    {
                        _aboutPinned = true;
                        _aboutPopup.Visible = true;
                        _aboutPopup.BringToFront();
                    }
                }
            };

            _lblLanInfo = new Label
            {
                Text = "本机：检测中…",
                ForeColor = Color.FromArgb(124, 194, 240),
                BackColor = HeroBg,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft
            };

            _lblNetLabel = new Label
            {
                Text = "局域网",
                ForeColor = TextMuted,
                BackColor = HeroBg,
                TextAlign = ContentAlignment.MiddleLeft
            };

            _badgeNet = new StatusBadge
            {
                Text = "检测中",
                BackColor = HeroBg
            };

            _btnFixNet = new PillButton
            {
                Text = "改为专用",
                Primary = true,
                BackColor = HeroBg,
                Visible = false
            };
            _btnFixNet.Click += delegate
            {
                if (!_btnFixNet.Enabled) return;
                _btnFixNet.Enabled = false;
                _btnFixNet.Text = "切换中…";
                _btnFixNet.Invalidate();
                ThreadPool.QueueUserWorkItem(delegate
                {
                    bool ok = SystemSetup.RunElevatedAction("--fix-network");
                    if (IsDisposed) return;
                    try
                    {
                        BeginInvoke((Action)delegate
                        {
                            if (IsDisposed) return;
                            _btnFixNet.Enabled = true;
                            _btnFixNet.Text = "改为专用";
                            RefreshEnvironmentUi();
                            ForceRepaintAll();
                            if (!ok) MessageBox.Show(this, "未能自动切换网络类型，请在 Windows 设置 → 网络和 Internet 中改为“专用网络”。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                            ForceRepaintAll();
                        });
                    }
                    catch { }
                });
            };

            _heroCard.Controls.Add(_statusDot);
            _heroCard.Controls.Add(_lblStatusTitle);
            _heroCard.Controls.Add(_btnConnect);
            _heroCard.Controls.Add(_btnAbout);
            _heroCard.Controls.Add(_lblLanInfo);
            _heroCard.Controls.Add(_lblNetLabel);
            _heroCard.Controls.Add(_badgeNet);
            _heroCard.Controls.Add(_btnFixNet);
            Controls.Add(_heroCard);

            // ===== Card 2: Firewall (Top) + Toggles Together (Row 2) =====
            _envCard = new GlassCard { BackColor = BgColor, CardBackColor = CardBg, CardBorderColor = CardBorder };

            _lblFwTitle = new Label
            {
                Text = "防火墙放行",
                ForeColor = TextPrimary,
                BackColor = CardBg,
                TextAlign = ContentAlignment.MiddleLeft
            };

            _badgeFw = new StatusBadge
            {
                Text = "未配置",
                BackColor = CardBg
            };

            _btnFixFw = new PillButton
            {
                Text = "一键放行",
                Primary = true,
                BackColor = CardBg
            };
            _btnFixFw.Click += delegate
            {
                if (!_btnFixFw.Enabled) return;
                _btnFixFw.Enabled = false;
                _btnFixFw.Text = "放行中…";
                _btnFixFw.Invalidate();
                ThreadPool.QueueUserWorkItem(delegate
                {
                    bool ok = SystemSetup.RunElevatedAction("--fix-firewall");
                    if (IsDisposed) return;
                    try
                    {
                        BeginInvoke((Action)delegate
                        {
                            if (IsDisposed) return;
                            _btnFixFw.Enabled = true;
                            RefreshEnvironmentUi();
                            ForceRepaintAll();
                            if (!ok) MessageBox.Show(this, "未完成防火墙放行（可能取消了系统 UAC 授权）。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                            ForceRepaintAll();
                        });
                    }
                    catch { }
                });
            };

            _envDivider = new Panel { BackColor = DividerColor };

            _toggleAutostart = new ModernToggle { BackColor = CardBg };
            _toggleAutostart.CheckedChanged += delegate
            {
                bool ok = SystemSetup.SetAutostart(_toggleAutostart.Checked);
                if (!ok) _toggleAutostart.Checked = SystemSetup.IsAutostartEnabled();
                RefreshEnvironmentUi();
            };

            _lblAutostart = new Label
            {
                Text = "开机静默自启",
                ForeColor = TextPrimary,
                BackColor = CardBg,
                Cursor = Cursors.Hand,
                TextAlign = ContentAlignment.MiddleLeft
            };
            _lblAutostart.Click += delegate
            {
                _toggleAutostart.Checked = !_toggleAutostart.Checked;
                bool ok = SystemSetup.SetAutostart(_toggleAutostart.Checked);
                if (!ok) _toggleAutostart.Checked = SystemSetup.IsAutostartEnabled();
                RefreshEnvironmentUi();
            };

            _toggleHideTray = new ModernToggle { BackColor = CardBg, Checked = _config.HideTrayWhenClosed };
            _toggleHideTray.CheckedChanged += delegate
            {
                _config.HideTrayWhenClosed = _toggleHideTray.Checked;
                _config.Save();
                var h = HideTrayChanged;
                if (h != null) h(_config.HideTrayWhenClosed);
            };

            _lblHideTray = new Label
            {
                Text = "关闭后隐藏托盘",
                ForeColor = TextPrimary,
                BackColor = CardBg,
                Cursor = Cursors.Hand,
                TextAlign = ContentAlignment.MiddleLeft
            };
            _lblHideTray.Click += delegate
            {
                _toggleHideTray.Checked = !_toggleHideTray.Checked;
                _config.HideTrayWhenClosed = _toggleHideTray.Checked;
                _config.Save();
                var h = HideTrayChanged;
                if (h != null) h(_config.HideTrayWhenClosed);
            };

            _envCard.Controls.Add(_lblFwTitle);
            _envCard.Controls.Add(_badgeFw);
            _envCard.Controls.Add(_btnFixFw);
            _envCard.Controls.Add(_envDivider);
            _envCard.Controls.Add(_toggleAutostart);
            _envCard.Controls.Add(_lblAutostart);
            _envCard.Controls.Add(_toggleHideTray);
            _envCard.Controls.Add(_lblHideTray);
            Controls.Add(_envCard);

            // ===== Card 3: Default Save Path =====
            _pathCard = new GlassCard { BackColor = BgColor, CardBackColor = CardBg, CardBorderColor = CardBorder };

            _lblPathTitle = new Label
            {
                Text = "默认保存路径",
                ForeColor = TextPrimary,
                BackColor = CardBg,
                TextAlign = ContentAlignment.MiddleLeft
            };

            _lblFallbackDir = new Label
            {
                Text = DisplayFallbackDir(),
                ForeColor = TextMuted,
                BackColor = CardBg,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft
            };

            _btnPickDir = new PillButton { Text = "更改目录", BackColor = CardBg };
            _btnPickDir.Click += delegate
            {
                using (var dlg = new FolderBrowserDialog())
                {
                    dlg.Description = "选择默认保存路径";
                    if (!string.IsNullOrEmpty(_config.FallbackDropDir) && Directory.Exists(_config.FallbackDropDir))
                        dlg.SelectedPath = _config.FallbackDropDir;
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                    {
                        _config.FallbackDropDir = dlg.SelectedPath;
                        _config.Save();
                        _lblFallbackDir.Text = DisplayFallbackDir();
                        AppendLog("已更新默认保存路径：" + _config.FallbackDropDir);
                    }
                }
            };

            _btnOpenDir = new PillButton { Text = "打开目录", BackColor = CardBg };
            _btnOpenDir.Click += delegate
            {
                try
                {
                    string dir = (!string.IsNullOrEmpty(_config.FallbackDropDir) && Directory.Exists(_config.FallbackDropDir))
                        ? _config.FallbackDropDir
                        : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    Process.Start("explorer.exe", "\"" + dir + "\"");
                }
                catch { }
            };

            _pathCard.Controls.Add(_lblPathTitle);
            _pathCard.Controls.Add(_lblFallbackDir);
            _pathCard.Controls.Add(_btnPickDir);
            _pathCard.Controls.Add(_btnOpenDir);
            Controls.Add(_pathCard);

            // ===== Card 4: Live Log =====
            _lblLogHeader = new Label
            {
                Text = "实时日志",
                ForeColor = TextMuted,
                BackColor = BgColor,
                TextAlign = ContentAlignment.MiddleLeft
            };
            Controls.Add(_lblLogHeader);

            _logCard = new GlassCard { BackColor = BgColor, CardBackColor = LogBg, CardBorderColor = Color.FromArgb(36, 46, 66) };
            _txtLog = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                BorderStyle = BorderStyle.None,
                ScrollBars = ScrollBars.Vertical,
                BackColor = LogBg,
                ForeColor = Color.FromArgb(168, 186, 214)
            };
            _logCard.Controls.Add(_txtLog);
            Controls.Add(_logCard);

            _lblFoot = new Label
            {
                Text = "关闭窗口后在后台静默运行 · 双击程序图标可再次打开",
                ForeColor = Color.FromArgb(108, 122, 146),
                BackColor = BgColor,
                TextAlign = ContentAlignment.MiddleCenter
            };
            Controls.Add(_lblFoot);

            // Floating About Popover Card
            Color popBg = Color.FromArgb(28, 36, 54);
            _aboutPopup = new GlassCard
            {
                BackColor = BgColor,
                CardBackColor = popBg,
                CardBorderColor = Color.FromArgb(68, 96, 138),
                Visible = false
            };
            _lblAboutTitle = new Label
            {
                Text = "关于 PICOSpacePro文件互传",
                ForeColor = TextPrimary,
                BackColor = popBg,
                TextAlign = ContentAlignment.MiddleLeft
            };
            _lblAboutText = new Label
            {
                Text = "本项目由B站晓梦个人开发的免费开源项目\r\n联系方式  QQ：1072858513  微信：a1072858513",
                ForeColor = Color.FromArgb(198, 214, 238),
                BackColor = popBg,
                TextAlign = ContentAlignment.TopLeft
            };
            _aboutPopup.Controls.Add(_lblAboutTitle);
            _aboutPopup.Controls.Add(_lblAboutText);
            _aboutPopup.MouseEnter += delegate { _aboutHideTimer.Stop(); };
            _aboutPopup.MouseLeave += delegate { if (!_aboutPinned) _aboutHideTimer.Start(); };
            _lblAboutTitle.MouseEnter += delegate { _aboutHideTimer.Stop(); };
            _lblAboutText.MouseEnter += delegate { _aboutHideTimer.Stop(); };
            Controls.Add(_aboutPopup);
            _aboutPopup.BringToFront();

            EventHandler closeAboutOnClick = delegate
            {
                if (_aboutPopup != null && _aboutPopup.Visible)
                {
                    _aboutPinned = false;
                    _aboutPopup.Visible = false;
                }
            };
            Click += closeAboutOnClick;
            _heroCard.Click += closeAboutOnClick;
            _envCard.Click += closeAboutOnClick;
            _pathCard.Click += closeAboutOnClick;
            _logCard.Click += closeAboutOnClick;

            _uiBuilt = true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                for (int i = 0; i < _ownedFonts.Count; i++)
                {
                    try { _ownedFonts[i].Dispose(); } catch { }
                }
                _ownedFonts.Clear();
                if (_aboutHideTimer != null) try { _aboutHideTimer.Dispose(); } catch { }
                if (_pairTimer != null) try { _pairTimer.Stop(); _pairTimer.Dispose(); } catch { }
                CompletePairRequest(false);
            }
            base.Dispose(disposing);
        }

        private Font TrackFont(string family, float px, FontStyle style)
        {
            var f = new Font(family, Math.Max(8f, px), style, GraphicsUnit.Pixel);
            _ownedFonts.Add(f);
            return f;
        }

        private void LayoutControlsToClient()
        {
            bool updateFonts = Math.Abs(_fontScaleApplied - _scale) > 0.01f;
            if (updateFonts)
            {
                _fontScaleApplied = _scale;
                Font fHero = TrackFont("Microsoft YaHei UI", 16f * _scale, FontStyle.Bold);
                Font fTitle = TrackFont("Microsoft YaHei UI", 13.5f * _scale, FontStyle.Bold);
                Font fBody = TrackFont("Microsoft YaHei UI", 12.5f * _scale, FontStyle.Regular);
                Font fSub = TrackFont("Microsoft YaHei UI", 11.5f * _scale, FontStyle.Regular);
                Font fMono = TrackFont("Consolas", 12f * _scale, FontStyle.Regular);
                Font fBtn = TrackFont("Microsoft YaHei UI", 12.5f * _scale, FontStyle.Bold);
                Font fBadge = TrackFont("Microsoft YaHei UI", 11f * _scale, FontStyle.Bold);
                Font fFoot = TrackFont("Microsoft YaHei UI", 11f * _scale, FontStyle.Regular);

                _lblStatusTitle.Font = fHero;
                _lblPairTitle.Font = fTitle;
                _lblPairSub.Font = fSub;
                _btnPairAllow.Font = fBtn;
                _btnPairDeny.Font = fBtn;
                _btnConnect.Font = fBtn;
                _btnAbout.Font = fBtn;
                _lblAboutTitle.Font = fTitle;
                _lblAboutText.Font = fSub;
                _lblLanInfo.Font = fMono;
                _lblNetLabel.Font = fSub;
                _badgeNet.Font = fBadge;
                _btnFixNet.Font = fBadge;
                _lblFwTitle.Font = fTitle;
                _badgeFw.Font = fBadge;
                _btnFixFw.Font = fBtn;
                _lblAutostart.Font = fBody;
                _lblHideTray.Font = fBody;
                _lblPathTitle.Font = fTitle;
                _lblFallbackDir.Font = fSub;
                _btnPickDir.Font = fBtn;
                _btnOpenDir.Font = fBtn;
                _lblLogHeader.Font = fSub;
                _txtLog.Font = fMono;
                _lblFoot.Font = fFoot;
            }

            int pad = S(18);
            int clientW = Math.Max(S(500), ClientSize.Width);
            int clientH = Math.Max(S(440), ClientSize.Height);
            int cardW = clientW - pad * 2;
            int y = S(16);

            // Card 1: Status + IP + LAN Type
            int heroH = S(106);
            _heroCard.CornerRadius = S(14);
            _heroCard.Bounds = new Rectangle(pad, y, cardW, heroH);

            // Inline Pairing Card overlays Card 1 cleanly (zero window height resize / zero handle churn!)
            _pairCard.CornerRadius = S(14);
            _pairCard.Bounds = new Rectangle(pad, y, cardW, heroH);
            _lblPairTitle.Bounds = new Rectangle(S(18), S(14), cardW - S(36), S(26));
            _lblPairSub.Bounds = new Rectangle(S(18), S(42), cardW - S(214), S(48));
            _btnPairAllow.Bounds = new Rectangle(cardW - S(196), S(56), S(106), S(32));
            _btnPairDeny.Bounds = new Rectangle(cardW - S(82), S(56), S(64), S(32));
            _pairCard.Visible = _pairActive;
            if (_pairActive) _pairCard.BringToFront();

            _statusDot.Bounds = new Rectangle(S(18), S(23), S(12), S(12));
            _lblStatusTitle.Bounds = new Rectangle(S(38), S(14), Math.Max(S(120), cardW - S(200)), S(28));
            _btnConnect.Bounds = new Rectangle(cardW - S(152), S(14), S(96), S(32));
            _btnAbout.Bounds = new Rectangle(cardW - S(48), S(14), S(32), S(32));

            int popW = Math.Min(cardW - S(20), S(356));
            int popH = S(86);
            _aboutPopup.CornerRadius = S(12);
            _aboutPopup.Bounds = new Rectangle(pad + cardW - popW - S(14), y + S(52), popW, popH);
            _lblAboutTitle.Bounds = new Rectangle(S(14), S(10), popW - S(28), S(22));
            _lblAboutText.Bounds = new Rectangle(S(14), S(35), popW - S(28), S(42));
            _aboutPopup.BringToFront();

            _lblLanInfo.Bounds = new Rectangle(S(38), S(46), cardW - S(56), S(22));
            _lblNetLabel.Bounds = new Rectangle(S(38), S(73), S(50), S(22));
            _badgeNet.Bounds = new Rectangle(S(90), S(73), S(116), S(22));
            _btnFixNet.Bounds = new Rectangle(cardW - S(98), S(71), S(80), S(24));

            y += heroH + S(12);

            // Card 2: Firewall (Top) + Toggles Together (Row 2)
            int envH = S(106);
            _envCard.CornerRadius = S(14);
            _envCard.Bounds = new Rectangle(pad, y, cardW, envH);

            _lblFwTitle.Bounds = new Rectangle(S(18), S(14), S(92), S(26));
            _badgeFw.Bounds = new Rectangle(S(112), S(16), S(64), S(22));
            _btnFixFw.Bounds = new Rectangle(cardW - S(114), S(12), S(96), S(30));
            _envDivider.Bounds = new Rectangle(S(16), S(54), cardW - S(32), Math.Max(1, S(1)));

            int halfX = Math.Max(S(246), cardW / 2 + S(6));
            _toggleAutostart.Bounds = new Rectangle(S(18), S(69), S(42), S(22));
            _lblAutostart.Bounds = new Rectangle(S(68), S(68), halfX - S(76), S(24));
            _toggleHideTray.Bounds = new Rectangle(halfX, S(69), S(42), S(22));
            _lblHideTray.Bounds = new Rectangle(halfX + S(50), S(68), cardW - halfX - S(62), S(24));

            y += envH + S(12);

            // Card 3: Default Save Path
            int pathH = S(64);
            _pathCard.CornerRadius = S(14);
            _pathCard.Bounds = new Rectangle(pad, y, cardW, pathH);

            _lblPathTitle.Bounds = new Rectangle(S(18), S(11), S(140), S(22));
            _lblFallbackDir.Bounds = new Rectangle(S(18), S(35), Math.Max(S(120), cardW - S(224)), S(20));
            _btnPickDir.Bounds = new Rectangle(cardW - S(196), S(17), S(84), S(30));
            _btnOpenDir.Bounds = new Rectangle(cardW - S(104), S(17), S(86), S(30));

            y += pathH + S(12);

            // Card 4: Live Log (stretches cleanly to fill remaining height with zero empty gutter!)
            _lblLogHeader.Bounds = new Rectangle(pad + S(4), y, S(120), S(20));
            y += S(22);

            int footH = S(20);
            int logH = Math.Max(S(88), clientH - y - footH - S(18));
            _logCard.CornerRadius = S(10);
            _logCard.Bounds = new Rectangle(pad, y, cardW, logH);
            _txtLog.Bounds = new Rectangle(S(10), S(8), cardW - S(20), logH - S(16));

            y += logH + S(8);

            _lblFoot.Bounds = new Rectangle(pad, y, cardW, footH);
        }

        private string DisplayFallbackDir()
        {
            if (!string.IsNullOrEmpty(_config.FallbackDropDir) && Directory.Exists(_config.FallbackDropDir))
                return _config.FallbackDropDir;
            return "Windows 桌面（默认）";
        }

        public void RefreshEnvironmentUi()
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke((Action)RefreshEnvironmentUi); return; }
            var env = SystemSetup.InspectEnvironment(_config);
            ApplyEnvironmentSnapshot(env);
        }

        private void ApplyEnvironmentSnapshot(EnvironmentStatus env)
        {
            if (IsDisposed || env == null) return;
            _toggleAutostart.Checked = env.AutostartEnabled;
            _toggleHideTray.Checked = _config.HideTrayWhenClosed;

            if (env.FirewallConfigured)
            {
                _badgeFw.Text = "已放行";
                _badgeFw.PillTextColor = Color.FromArgb(52, 211, 153);
                _badgeFw.PillBackColor = Color.FromArgb(20, 52, 46);
                _btnFixFw.Text = "重新放行";
                _btnFixFw.Primary = false;
            }
            else
            {
                _badgeFw.Text = "未放行";
                _badgeFw.PillTextColor = Color.FromArgb(251, 191, 36);
                _badgeFw.PillBackColor = Color.FromArgb(58, 46, 22);
                _btnFixFw.Text = "一键放行";
                _btnFixFw.Primary = true;
            }
            _badgeFw.Invalidate();
            _btnFixFw.Invalidate();

            _hasPublicNet = env.HasPublicNetwork;
            if (_hasPublicNet)
            {
                _badgeNet.Text = "公用网络（拦截）";
                _badgeNet.PillTextColor = Color.FromArgb(251, 191, 36);
                _badgeNet.PillBackColor = Color.FromArgb(58, 46, 22);
                _btnFixNet.Visible = true;
            }
            else
            {
                _badgeNet.Text = "专用网络（正常）";
                _badgeNet.PillTextColor = Color.FromArgb(52, 211, 153);
                _badgeNet.PillBackColor = Color.FromArgb(20, 52, 46);
                _btnFixNet.Visible = false;
            }
            _badgeNet.Invalidate();
        }

        public void UpdateBridgeStatus(BridgeStatusSnapshot snap)
        {
            if (IsDisposed || snap == null) return;
            if (InvokeRequired) { BeginInvoke((Action<BridgeStatusSnapshot>)UpdateBridgeStatus, snap); return; }

            if (snap.SseClientCount > 0)
            {
                _awaitingPairedSseUntilUtc = DateTime.MinValue;
                _dotColor = Color.FromArgb(52, 211, 153);
                _lblStatusTitle.Text = string.IsNullOrEmpty(snap.PeerDeviceName)
                    ? "已连接"
                    : "已连接 · " + snap.PeerDeviceName;
                _btnConnect.Text = "已连接";
                _btnConnect.Primary = false;
                _btnConnect.SuccessTone = true;
            }
            else if (DateTime.UtcNow < _awaitingPairedSseUntilUtc)
            {
                _dotColor = Color.FromArgb(38, 187, 255);
                _lblStatusTitle.Text = "已授权 · 正在连接…";
                _btnConnect.Text = "连接中…";
                _btnConnect.Primary = false;
                _btnConnect.SuccessTone = false;
            }
            else if (snap.Active)
            {
                _dotColor = Color.FromArgb(38, 187, 255);
                _lblStatusTitle.Text = "等待连接";
                _btnConnect.Text = "立即连接";
                _btnConnect.Primary = true;
                _btnConnect.SuccessTone = false;
            }
            else
            {
                _dotColor = Color.FromArgb(118, 132, 156);
                _lblStatusTitle.Text = "等待连接";
                _btnConnect.Text = "立即连接";
                _btnConnect.Primary = true;
                _btnConnect.SuccessTone = false;
            }
            _statusDot.Invalidate();
            _btnConnect.Invalidate();

            string pcIpText = snap.LocalLanIps.Count > 0 ? string.Join(", ", snap.LocalLanIps.ToArray()) : "未检测到 IP";
            string vrIpText = snap.HeadsetIps.Count > 0 ? "  |  头显 " + string.Join(", ", snap.HeadsetIps.ToArray()) : "";
            _lblLanInfo.Text = "本机 " + pcIpText + vrIpText;
        }

        public void ShowPairRequest(string deviceName, string remoteIp, Action<bool> onDecision)
        {
            if (IsDisposed)
            {
                if (onDecision != null) onDecision(false);
                return;
            }
            if (InvokeRequired)
            {
                BeginInvoke((Action)delegate { ShowPairRequest(deviceName, remoteIp, onDecision); });
                return;
            }

            CompletePairRequest(false);
            _pairDecisionCallback = onDecision;
            _pairRemoteIp = string.IsNullOrEmpty(remoteIp) ? "局域网" : remoteIp;
            _pairSecondsLeft = 38;
            _pairActive = true;
            _lblPairTitle.Text = string.Format("头显「{0}」请求连接", string.IsNullOrEmpty(deviceName) ? "PICO 头显" : deviceName);
            _lblPairSub.Text = string.Format("来自 {0} · 允许互传并记住？（{1}s 后自动拒绝）", _pairRemoteIp, _pairSecondsLeft);
            _pairCard.Visible = true;
            _pairCard.BringToFront();
            SetWindowTopMostNoRecreate(true);
            _pairTimer.Start();
            AppendLog(string.Format("头显「{0}」({1}) 请求配对，请在顶部点击「允许并记住」", string.IsNullOrEmpty(deviceName) ? "PICO 头显" : deviceName, _pairRemoteIp));
            ForceRepaintAll();
        }

        private void CompletePairRequest(bool allowed)
        {
            if (!_pairActive && _pairDecisionCallback == null) return;
            var cb = _pairDecisionCallback;
            _pairDecisionCallback = null;
            _pairActive = false;
            try { if (_pairTimer != null) _pairTimer.Stop(); } catch { }
            if (!IsDisposed)
            {
                if (allowed) _awaitingPairedSseUntilUtc = DateTime.UtcNow.AddSeconds(6);
                else _awaitingPairedSseUntilUtc = DateTime.MinValue;
                _pairCard.Visible = false;
                SetWindowTopMostNoRecreate(false);
                ResetAllInteractiveStates();
                UpdateBridgeStatus(_engine.GetSnapshot());
                ForceRepaintAll();
            }
            if (cb != null)
            {
                try { cb(allowed); } catch { }
            }
        }

        public void AppendLog(string line)
        {
            if (IsDisposed || string.IsNullOrEmpty(line)) return;
            if (InvokeRequired) { BeginInvoke((Action<string>)AppendLog, line); return; }

            _logBuffer.Add(line);
            if (_logBuffer.Count > 40) _logBuffer.RemoveAt(0);
            _txtLog.Text = string.Join(Environment.NewLine, _logBuffer.ToArray());
            _txtLog.SelectionStart = _txtLog.Text.Length;
            _txtLog.ScrollToCaret();
        }
    }
}
