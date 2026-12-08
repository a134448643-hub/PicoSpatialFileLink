using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using PicoSpatialFileLink.Core;

namespace PicoSpatialFileLink.UI
{
    public sealed class DragOverlayForm : Form, IOverlayPresenter
    {
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int SW_SHOWNOACTIVATE = 4;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const uint SWP_NOSIZE = 0x0001;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint msg, uint action, IntPtr pChangeFilterStruct);

        private const uint MSGFLT_ALLOW = 1;

        public event Action WakeRequested;

        private string _title = "";
        private string _subtitle = "";
        private int _count;
        private Color _accent = Color.FromArgb(38, 187, 255);
        private Image _thumb;
        private string _lastThumbBase64 = "";
        private bool _visibleState;
        private readonly System.Windows.Forms.Timer _hideTimer;

        public DragOverlayForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(424, 78);
            BackColor = Color.FromArgb(18, 22, 31);
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            UpdateRoundedRegion();

            _hideTimer = new System.Windows.Forms.Timer();
            _hideTimer.Tick += delegate
            {
                _hideTimer.Stop();
                HideOverlayDirect();
            };

            // Force handle creation on STA thread while hidden
            var h = Handle;
            if (Program.WakeWindowMessage != 0)
            {
                try { ChangeWindowMessageFilterEx(h, Program.WakeWindowMessage, MSGFLT_ALLOW, IntPtr.Zero); } catch { }
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (Program.WakeWindowMessage != 0 && (uint)m.Msg == Program.WakeWindowMessage)
            {
                var handler = WakeRequested;
                if (handler != null) handler();
                return;
            }
            base.WndProc(ref m);
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT;
                return cp;
            }
        }

        private void RunUi(Action action)
        {
            if (IsDisposed) return;
            try
            {
                if (InvokeRequired) BeginInvoke(action);
                else action();
            }
            catch { }
        }

        public void ShowDragOverlay(string title, string subtitle, string tone, int count, string thumbBase64, int autoHideMs)
        {
            RunUi(delegate
            {
                _hideTimer.Stop();
                ApplyContent(title, subtitle, tone, count, thumbBase64);
                MoveBottomCenter();
                if (autoHideMs > 0)
                {
                    _hideTimer.Interval = autoHideMs;
                    _hideTimer.Start();
                }
            });
        }

        public void UpdateDragThumb(string title, string subtitle, int count, string thumbBase64)
        {
            RunUi(delegate
            {
                if (!_visibleState) return;
                ApplyContent(title, subtitle, "info", count, thumbBase64);
            });
        }

        public void HideOverlay()
        {
            RunUi(delegate
            {
                _hideTimer.Stop();
                HideOverlayDirect();
            });
        }

        private void HideOverlayDirect()
        {
            if (_visibleState)
            {
                _visibleState = false;
                Hide();
            }
        }

        private void ApplyContent(string title, string subtitle, string tone, int count, string thumbBase64)
        {
            _title = title ?? "";
            _subtitle = subtitle ?? "";
            _count = count;
            if (tone == "success") _accent = Color.FromArgb(52, 211, 153);
            else if (tone == "error") _accent = Color.FromArgb(248, 113, 113);
            else _accent = Color.FromArgb(38, 187, 255);

            if (thumbBase64 != null && thumbBase64 != _lastThumbBase64)
            {
                _lastThumbBase64 = thumbBase64;
                if (_thumb != null) { try { _thumb.Dispose(); } catch { } _thumb = null; }
                if (thumbBase64.Length > 0)
                {
                    try
                    {
                        byte[] bytes = Convert.FromBase64String(thumbBase64);
                        using (var ms = new MemoryStream(bytes))
                        {
                            _thumb = Image.FromStream(ms);
                        }
                    }
                    catch { _thumb = null; }
                }
            }
            Invalidate();
        }

        private void MoveBottomCenter()
        {
            POINT cp;
            GetCursorPos(out cp);
            Screen scr = Screen.FromPoint(new Point(cp.X, cp.Y));
            Rectangle area = scr.WorkingArea;
            int x = area.Left + (area.Width - Width) / 2;
            int y = area.Bottom - Height - 28;
            if (!_visibleState)
            {
                _visibleState = true;
                ShowWindow(Handle, SW_SHOWNOACTIVATE);
            }
            SetWindowPos(Handle, HWND_TOPMOST, x, y, Width, Height, SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOSIZE);
        }

        private void UpdateRoundedRegion()
        {
            using (var gp = RoundedRect(new Rectangle(0, 0, Width, Height), 18))
            {
                Region = new Region(gp);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var bg = new LinearGradientBrush(rect, Color.FromArgb(250, 26, 32, 46), Color.FromArgb(250, 14, 18, 27), 90f))
            using (var path = RoundedRect(rect, 18))
            {
                g.FillPath(bg, path);
            }

            using (var rimPen = new Pen(Color.FromArgb(46, 255, 255, 255), 1f))
            using (var innerPath = RoundedRect(new Rectangle(2, 2, Width - 5, Height - 5), 16))
            {
                g.DrawPath(rimPen, innerPath);
            }

            using (var borderPen = new Pen(Color.FromArgb(215, _accent), 1.8f))
            using (var borderPath = RoundedRect(new Rectangle(1, 1, Width - 3, Height - 3), 17))
            {
                g.DrawPath(borderPen, borderPath);
            }

            var thumbRect = new Rectangle(13, 14, 48, 48);
            using (var thumbPath = RoundedRect(thumbRect, 12))
            {
                using (var tb = new SolidBrush(Color.FromArgb(255, 11, 14, 21)))
                {
                    g.FillPath(tb, thumbPath);
                }
                if (_thumb != null)
                {
                    var state = g.Save();
                    g.SetClip(thumbPath);
                    float scale = Math.Max((float)thumbRect.Width / _thumb.Width, (float)thumbRect.Height / _thumb.Height);
                    int dw = (int)Math.Ceiling(_thumb.Width * scale);
                    int dh = (int)Math.Ceiling(_thumb.Height * scale);
                    int dx = thumbRect.X + (thumbRect.Width - dw) / 2;
                    int dy = thumbRect.Y + (thumbRect.Height - dh) / 2;
                    g.DrawImage(_thumb, new Rectangle(dx, dy, dw, dh));
                    g.Restore(state);
                }
                else
                {
                    using (var pen = new Pen(Color.FromArgb(220, _accent), 2f))
                    {
                        g.DrawRectangle(pen, thumbRect.X + 14, thumbRect.Y + 11, 20, 26);
                        g.DrawLine(pen, thumbRect.X + 18, thumbRect.Y + 19, thumbRect.X + 30, thumbRect.Y + 19);
                        g.DrawLine(pen, thumbRect.X + 18, thumbRect.Y + 25, thumbRect.X + 27, thumbRect.Y + 25);
                    }
                }
                using (var tpen = new Pen(Color.FromArgb(55, 255, 255, 255), 1f))
                {
                    g.DrawPath(tpen, thumbPath);
                }
            }

            if (_count > 1)
            {
                string badge = _count.ToString();
                var badgeRect = new Rectangle(47, 7, 22, 18);
                using (var bp = RoundedRect(badgeRect, 9))
                using (var bb = new SolidBrush(_accent))
                using (var bf = new Font("Segoe UI", 8.5f, FontStyle.Bold))
                using (var tf = new SolidBrush(Color.FromArgb(10, 18, 28)))
                {
                    g.FillPath(bb, bp);
                    var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    g.DrawString(badge, bf, tf, badgeRect, sf);
                }
            }

            int textLeft = 74;
            int textWidth = Width - textLeft - 14;
            var fmt = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            using (var titleFont = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold))
            using (var subFont = new Font("Microsoft YaHei UI", 8.8f, FontStyle.Regular))
            using (var titleBrush = new SolidBrush(Color.FromArgb(248, 250, 255)))
            using (var subBrush = new SolidBrush(_accent))
            {
                g.DrawString(_title, titleFont, titleBrush, new RectangleF(textLeft, 16, textWidth, 22), fmt);
                g.DrawString(_subtitle, subFont, subBrush, new RectangleF(textLeft, 40, textWidth, 20), fmt);
            }
        }

        private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
        {
            int d = radius * 2;
            var gp = new GraphicsPath();
            gp.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            gp.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            gp.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            gp.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }
    }
}
