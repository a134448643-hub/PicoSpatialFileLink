using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using PicoSpatialFileLink.Core;

namespace PicoSpatialFileLink.Platform
{
    /// <summary>
    /// Runs on the STA UI thread when bridge is active.
    /// 1) Tracks the user's selected files/folders in Desktop or Windows Explorer (no drag interception needed!).
    /// 2) Resolves drop targets (Windows Desktop & Explorer folders only) for VR -> PC transfer.
    /// Completely stopped during Dormant mode (zero CPU).
    /// </summary>
    public sealed class ShellDragWatcher : IDragWatcherController, IDisposable
    {
        public event Action<List<string>> PcSelectionChanged;
        public event Action<DropTargetInfo> VrSelectionHoverChanged;
        public event Action<DropTargetInfo> VrSelectionConfirmRequested;
        public event Action VrSelectionCancelRequested;
        public event Action VrPointerLeftDetected;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(POINT pt);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern void SHChangeNotify(uint wEventId, uint uFlags, string dwItem1, IntPtr dwItem2);

        private const int VK_LBUTTON = 0x01;
        private const int VK_RBUTTON = 0x02;
        private const int VK_ESCAPE = 0x1B;
        private const int VK_CONTROL = 0x11;
        private const int VK_A = 0x41;
        private const uint GA_ROOT = 2;
        private const uint SHCNE_UPDATEDIR = 0x00001000;
        private const uint SHCNF_PATHW = 0x0005;

        [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IServiceProvider
        {
            [PreserveSig]
            int QueryService(ref Guid guidService, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppvObject);
        }

        [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellBrowser
        {
            [PreserveSig] int GetWindow(out IntPtr phwnd);
            [PreserveSig] int ContextSensitiveHelp(bool fEnterMode);
            [PreserveSig] int InsertMenusSB(IntPtr hmenuShared, IntPtr lpMenuWidths);
            [PreserveSig] int SetMenuSB(IntPtr hmenuShared, IntPtr holemenuRes, IntPtr hwndActiveObject);
            [PreserveSig] int RemoveMenusSB(IntPtr hmenuShared);
            [PreserveSig] int SetStatusTextSB([MarshalAs(UnmanagedType.LPWStr)] string pszStatusText);
            [PreserveSig] int EnableModelessSB(bool fEnable);
            [PreserveSig] int TranslateAcceleratorSB(IntPtr pmsg, ushort wID);
            [PreserveSig] int BrowseObject(IntPtr pidl, uint wFlags);
            [PreserveSig] int GetViewStateStream(uint grfMode, out IntPtr ppStrm);
            [PreserveSig] int GetControlWindow(uint id, out IntPtr lphwnd);
            [PreserveSig] int SendControlMsg(uint id, uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr pret);
            [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out IShellView ppshv);
            [PreserveSig] int OnViewWindowActive(IShellView pshv);
            [PreserveSig] int SetToolbarItems(IntPtr lpButtons, uint nButtons, uint uFlags);
        }

        [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellView
        {
            [PreserveSig] int GetWindow(out IntPtr phwnd);
            [PreserveSig] int ContextSensitiveHelp(bool fEnterMode);
            [PreserveSig] int TranslateAccelerator(IntPtr pmsg);
            [PreserveSig] int EnableModeless(bool fEnable);
            [PreserveSig] int UIActivate(uint uState);
            [PreserveSig] int Refresh();
            [PreserveSig] int CreateViewWindow(IShellView psvPrevious, IntPtr pfs, IShellBrowser psb, IntPtr prcView, out IntPtr phWnd);
            [PreserveSig] int DestroyViewWindow();
            [PreserveSig] int GetCurrentInfo(IntPtr pfs);
            [PreserveSig] int AddPropertySheetPages(uint dwReserved, IntPtr pfn, IntPtr lparam);
            [PreserveSig] int SaveViewState();
            [PreserveSig] int SelectItem(IntPtr pidlItem, uint uFlags);
            [PreserveSig] int GetItemObject(uint uItem, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppv);
        }

        [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
        private interface IShellWindows
        {
            int Count { get; }
            [return: MarshalAs(UnmanagedType.IDispatch)]
            object Item([In, MarshalAs(UnmanagedType.Struct)] object index);
            [return: MarshalAs(UnmanagedType.IDispatch)]
            object FindWindowSW([In, MarshalAs(UnmanagedType.Struct)] ref object pvarLoc, [In, MarshalAs(UnmanagedType.Struct)] ref object pvarLocRoot, [In] int swClass, out int pHWND, [In] int swfwOptions);
        }

        private static readonly Guid SID_STopLevelBrowser = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");
        private static readonly Guid IID_IShellBrowser = new Guid("000214E2-0000-0000-C000-000000000046");
        private static readonly Guid IID_IDispatch = new Guid("00020400-0000-0000-C000-000000000046");
        private const uint SVGIO_SELECTION = 1;
        private const int CSIDL_DESKTOP = 0;
        private const int SWC_DESKTOP = 8;
        private const int SWFO_NEEDDISPATCH = 1;

        private readonly AppConfig _config;
        private readonly Control _staInvoker;
        private readonly System.Windows.Forms.Timer _timer;

        private bool _active;
        private bool _vrSelectionActive;
        private bool _vrPointerInside;
        private int _vrPointerUpdatedTick;

        private bool _prevLeft;
        private bool _prevRight;
        private bool _prevEsc;
        private bool _prevCtrlA;
        private POINT _lastCursorPt;
        private bool _hasLastCursorPt;

        // PC click confirmation state for VR -> PC selection transfer
        private POINT _pcDownPt;
        private bool _pcDownValidForConfirm;
        private int _lastHoverPollTick;
        private string _lastHoverKey = "";
        private IntPtr _hoverCacheRoot = IntPtr.Zero;
        private string _hoverCacheTitle = "";
        private int _hoverCacheTick;
        private DropTargetInfo _hoverCacheTarget;

        // Tracks the last Explorer or Desktop shell window interacted with by the user
        private IntPtr _lastShellRoot = IntPtr.Zero;
        private bool _lastShellIsDesktop;
        private bool _pendingSelectionPoll;
        private int _selectionPollAtTick;

        public ShellDragWatcher(AppConfig config, Control staInvoker)
        {
            _config = config;
            _staInvoker = staInvoker;
            _timer = new System.Windows.Forms.Timer { Interval = 24 };
            _timer.Tick += OnTick;
        }

        private void RunOnSta(Action action)
        {
            if (_staInvoker == null || _staInvoker.IsDisposed) return;
            try
            {
                if (_staInvoker.InvokeRequired) _staInvoker.BeginInvoke(action);
                else action();
            }
            catch { }
        }

        public void SetActive(bool active)
        {
            RunOnSta(delegate
            {
                _active = active;
                if (active)
                {
                    if (!_timer.Enabled) _timer.Start();
                }
                else
                {
                    if (_timer.Enabled) _timer.Stop();
                    _vrSelectionActive = false;
                    _vrPointerInside = false;
                    _pcDownValidForConfirm = false;
                    _lastHoverKey = "";
                    _pendingSelectionPoll = false;
                }
            });
        }

        public void SetVrSelectionActive(bool active)
        {
            RunOnSta(delegate
            {
                _vrSelectionActive = active;
                _pcDownValidForConfirm = false;
                _lastHoverKey = "";
                _lastHoverPollTick = 0;
            });
        }

        public void SetVrPointerInside(bool inside)
        {
            RunOnSta(delegate
            {
                bool changed = _vrPointerInside != inside;
                _vrPointerInside = inside;
                _vrPointerUpdatedTick = Environment.TickCount;
                if (inside)
                {
                    _pcDownValidForConfirm = false;
                    _lastHoverKey = "";
                }
                else if (changed)
                {
                    _lastHoverKey = "";
                    _lastHoverPollTick = 0;
                }
            });
        }

        public void NotifyShellDir(string dirPath)
        {
            try
            {
                if (!string.IsNullOrEmpty(dirPath) && Directory.Exists(dirPath))
                {
                    SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW, dirPath, IntPtr.Zero);
                }
            }
            catch { }
        }

        public List<string> QueryActivePcSelection()
        {
            if (_staInvoker == null || _staInvoker.IsDisposed) return new List<string>();
            List<string> result = null;
            try
            {
                if (_staInvoker.InvokeRequired)
                {
                    _staInvoker.Invoke((Action)delegate { result = ReadLatestShellSelectionOnSta(); });
                }
                else
                {
                    result = ReadLatestShellSelectionOnSta();
                }
            }
            catch { }
            return result ?? new List<string>();
        }

        public List<string> QueryActivePcDirs()
        {
            if (_staInvoker == null || _staInvoker.IsDisposed) return new List<string>();
            List<string> result = null;
            try
            {
                if (_staInvoker.InvokeRequired)
                {
                    _staInvoker.Invoke((Action)delegate { result = ReadActivePcDirsOnSta(); });
                }
                else
                {
                    result = ReadActivePcDirsOnSta();
                }
            }
            catch { }
            return result ?? new List<string>();
        }

        private List<string> ReadActivePcDirsOnSta()
        {
            var dirs = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Prefer explicitly selected folders in Desktop / active Explorer
            var selected = ReadLatestShellSelectionOnSta();
            for (int i = 0; i < selected.Count; i++)
            {
                string p = selected[i];
                if (Directory.Exists(p) && seen.Add(p)) dirs.Add(p);
            }
            if (dirs.Count > 0) return dirs;

            // 2. If only files are selected, use their parent folder(s)
            for (int i = 0; i < selected.Count; i++)
            {
                try
                {
                    string parent = Path.GetDirectoryName(selected[i]);
                    if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent) && seen.Add(parent))
                        dirs.Add(parent);
                }
                catch { }
            }
            if (dirs.Count > 0) return dirs;

            // 3. Fallback: currently open folder in the last interacted or foreground Explorer window
            IntPtr expRoot = IntPtr.Zero;
            IntPtr fg = GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                IntPtr fgRoot = GetAncestor(fg, GA_ROOT);
                if (IsExplorerWindow(fgRoot)) expRoot = fgRoot;
            }
            if (expRoot == IntPtr.Zero && !_lastShellIsDesktop && _lastShellRoot != IntPtr.Zero && IsWindow(_lastShellRoot) && IsWindowVisible(_lastShellRoot))
            {
                expRoot = _lastShellRoot;
            }
            string openDir = GetExplorerCurrentDir(expRoot);
            if (!string.IsNullOrEmpty(openDir) && Directory.Exists(openDir))
            {
                dirs.Add(openDir);
                return dirs;
            }

            // 4. Fallback: Desktop itself if Desktop was the last shell interacted with
            if (_lastShellIsDesktop)
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (!string.IsNullOrEmpty(desktop) && Directory.Exists(desktop)) dirs.Add(desktop);
            }
            return dirs;
        }

        private static string GetExplorerCurrentDir(IntPtr root)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null) return "";
                dynamic shell = Activator.CreateInstance(shellType);
                try
                {
                    long targetHwnd = root != IntPtr.Zero ? root.ToInt64() : 0;
                    dynamic windows = shell.Windows();
                    int count = windows.Count;
                    string singleFallback = "";
                    string anyFallback = "";
                    int matchCount = 0;
                    for (int i = 0; i < count; i++)
                    {
                        try
                        {
                            dynamic win = windows.Item(i);
                            if (win == null) continue;
                            string folderPath = win.Document.Folder.Self.Path;
                            if (string.IsNullOrEmpty(folderPath) || !Directory.Exists(folderPath)) continue;
                            if (string.IsNullOrEmpty(anyFallback)) anyFallback = folderPath;
                            if (targetHwnd != 0 && (long)win.HWND != targetHwnd) continue;
                            matchCount++;
                            if (IsShellTabVisible(win)) return folderPath;
                            if (string.IsNullOrEmpty(singleFallback)) singleFallback = folderPath;
                        }
                        catch { }
                    }
                    if (matchCount == 1 && !string.IsNullOrEmpty(singleFallback)) return singleFallback;
                    if (targetHwnd == 0 && !string.IsNullOrEmpty(anyFallback)) return anyFallback;
                }
                finally { try { Marshal.ReleaseComObject(shell); } catch { } }
            }
            catch { }
            return "";
        }

        private List<string> ReadLatestShellSelectionOnSta()
        {
            // Prefer foreground Explorer/Desktop if active right now; otherwise use last interacted shell window
            IntPtr fg = GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                IntPtr fgRoot = GetAncestor(fg, GA_ROOT);
                if (IsDesktopWindow(fg, fgRoot))
                {
                    _lastShellRoot = fgRoot;
                    _lastShellIsDesktop = true;
                }
                else if (IsExplorerWindow(fgRoot))
                {
                    _lastShellRoot = fgRoot;
                    _lastShellIsDesktop = false;
                }
            }

            if (_lastShellIsDesktop)
            {
                return GetSelectedFiles(_lastShellRoot, true);
            }
            if (_lastShellRoot != IntPtr.Zero && IsWindow(_lastShellRoot) && IsWindowVisible(_lastShellRoot))
            {
                return GetSelectedFiles(_lastShellRoot, false);
            }
            return new List<string>();
        }

        private void OnTick(object sender, EventArgs e)
        {
            if (!_active) return;

            int now = Environment.TickCount;
            POINT pt;
            GetCursorPos(out pt);
            bool cursorMoved = _hasLastCursorPt && (Math.Abs(pt.X - _lastCursorPt.X) > 6 || Math.Abs(pt.Y - _lastCursorPt.Y) > 6);
            _lastCursorPt = pt;
            _hasLastCursorPt = true;

            bool leftDown = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
            bool rightDown = (GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0;
            bool escDown = (GetAsyncKeyState(VK_ESCAPE) & 0x8000) != 0;
            bool ctrlADown = ((GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0) && ((GetAsyncKeyState(VK_A) & 0x8000) != 0);

            // Auto-recover if Android HOVER_EXIT was missed when cursor moved back onto PC screen
            if (_vrSelectionActive && _vrPointerInside && cursorMoved && (now - _vrPointerUpdatedTick) > 280)
            {
                _vrPointerInside = false;
                _lastHoverKey = "";
                _lastHoverPollTick = 0;
                var leftHandler = VrPointerLeftDetected;
                if (leftHandler != null) leftHandler();
            }

            // 1. VR -> PC selection-based click-to-confirm when VR has selected items & cursor is on PC
            if (_vrSelectionActive && !_vrPointerInside)
            {
                if ((!_prevRight && rightDown) || (!_prevEsc && escDown))
                {
                    _vrSelectionActive = false;
                    _pcDownValidForConfirm = false;
                    _lastHoverKey = "";
                    var cancelHandler = VrSelectionCancelRequested;
                    if (cancelHandler != null) cancelHandler();
                }
                else
                {
                    if (!_prevLeft && leftDown)
                    {
                        IntPtr downHwnd = WindowFromPoint(pt);
                        IntPtr downRoot = downHwnd != IntPtr.Zero ? GetAncestor(downHwnd, GA_ROOT) : IntPtr.Zero;
                        _pcDownPt = pt;
                        _pcDownValidForConfirm = !IsIgnoredPcTarget(downRoot);
                    }
                    else if (_prevLeft && !leftDown && _pcDownValidForConfirm)
                    {
                        _pcDownValidForConfirm = false;
                        if (Math.Abs(pt.X - _pcDownPt.X) <= 18 && Math.Abs(pt.Y - _pcDownPt.Y) <= 18)
                        {
                            IntPtr dropHwnd = WindowFromPoint(pt);
                            IntPtr dropRoot = dropHwnd != IntPtr.Zero ? GetAncestor(dropHwnd, GA_ROOT) : IntPtr.Zero;
                            if (!IsIgnoredPcTarget(dropRoot))
                            {
                                DropTargetInfo target = ResolveDropTarget(dropHwnd, dropRoot, pt);
                                if (target != null && target.Kind != "ignore")
                                {
                                    _vrSelectionActive = false;
                                    _lastHoverKey = "";
                                    var confirmHandler = VrSelectionConfirmRequested;
                                    if (confirmHandler != null) confirmHandler(target);
                                }
                            }
                        }
                    }

                    if (_vrSelectionActive && (now - _lastHoverPollTick) >= 85)
                    {
                        _lastHoverPollTick = now;
                        DropTargetInfo hover = PeekHoverTarget(pt, now);
                        string hKey = hover == null ? "none" : (hover.Kind + "|" + hover.Label);
                        if (hKey != _lastHoverKey)
                        {
                            _lastHoverKey = hKey;
                            var hoverHandler = VrSelectionHoverChanged;
                            if (hoverHandler != null) hoverHandler(hover);
                        }
                    }
                }
            }
            else if (!_vrSelectionActive)
            {
                // 2. PC selection tracking: update when user clicks/box-selects/deselects in Explorer or Desktop
                if (_prevLeft && !leftDown)
                {
                    IntPtr hwnd = WindowFromPoint(pt);
                    IntPtr root = hwnd != IntPtr.Zero ? GetAncestor(hwnd, GA_ROOT) : IntPtr.Zero;
                    bool isDesk = IsDesktopWindow(hwnd, root);
                    bool isExp = !isDesk && IsExplorerWindow(root);
                    if (isDesk || isExp)
                    {
                        _lastShellRoot = root;
                        _lastShellIsDesktop = isDesk;
                        _pendingSelectionPoll = true;
                        _selectionPollAtTick = now + 90;
                    }
                }
                else if (!_prevCtrlA && ctrlADown)
                {
                    IntPtr fg = GetForegroundWindow();
                    IntPtr fgRoot = fg != IntPtr.Zero ? GetAncestor(fg, GA_ROOT) : IntPtr.Zero;
                    if (IsDesktopWindow(fg, fgRoot) || IsExplorerWindow(fgRoot))
                    {
                        _lastShellRoot = fgRoot;
                        _lastShellIsDesktop = IsDesktopWindow(fg, fgRoot);
                        _pendingSelectionPoll = true;
                        _selectionPollAtTick = now + 110;
                    }
                }

                if (_pendingSelectionPoll && (now - _selectionPollAtTick) >= 0)
                {
                    _pendingSelectionPoll = false;
                    var files = ReadLatestShellSelectionOnSta();
                    var selHandler = PcSelectionChanged;
                    if (selHandler != null) selHandler(files);
                }
            }

            _prevLeft = leftDown;
            _prevRight = rightDown;
            _prevEsc = escDown;
            _prevCtrlA = ctrlADown;
        }

        private static bool IsIgnoredPcTarget(IntPtr root)
        {
            if (root == IntPtr.Zero) return false;
            string rootClass = GetWindowClass(root);
            if (rootClass == "Shell_TrayWnd" || rootClass == "Shell_SecondaryTrayWnd" || rootClass == "NotifyIconOverflowWindow")
                return true;
            uint pid;
            GetWindowThreadProcessId(root, out pid);
            return pid != 0 && (int)pid == Process.GetCurrentProcess().Id;
        }

        private DropTargetInfo PeekHoverTarget(POINT pt, int now)
        {
            IntPtr hwnd = WindowFromPoint(pt);
            IntPtr root = hwnd != IntPtr.Zero ? GetAncestor(hwnd, GA_ROOT) : IntPtr.Zero;
            if (IsIgnoredPcTarget(root))
            {
                return new DropTargetInfo { Kind = "ignore", Label = "" };
            }
            if (IsExplorerWindow(root))
            {
                string title = GetWindowTitle(root);
                if (root == _hoverCacheRoot && title == _hoverCacheTitle && _hoverCacheTarget != null && (now - _hoverCacheTick) < 500)
                {
                    return _hoverCacheTarget;
                }
                DropTargetInfo resolved = ResolveDropTarget(hwnd, root, pt);
                _hoverCacheRoot = root;
                _hoverCacheTitle = title;
                _hoverCacheTick = now;
                _hoverCacheTarget = resolved;
                return resolved;
            }
            return ResolveDropTarget(hwnd, root, pt);
        }

        private static string GetWindowClass(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return "";
            var sb = new StringBuilder(128);
            GetClassName(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        private static bool IsDesktopWindow(IntPtr hwnd, IntPtr root)
        {
            string rc = GetWindowClass(root);
            string wc = GetWindowClass(hwnd);
            return rc == "Progman" || rc == "WorkerW" || (wc == "SysListView32" && (rc == "Progman" || rc == "WorkerW"));
        }

        private static bool IsExplorerWindow(IntPtr root)
        {
            string rc = GetWindowClass(root);
            return rc == "CabinetWClass" || rc == "ExploreWClass";
        }

        private static bool IsShellTabVisible(object win)
        {
            try
            {
                var sp = win as IServiceProvider;
                if (sp == null) return true;
                Guid sid = SID_STopLevelBrowser;
                Guid iid = IID_IShellBrowser;
                object browserObj;
                if (sp.QueryService(ref sid, ref iid, out browserObj) != 0 || browserObj == null) return true;
                var browser = (IShellBrowser)browserObj;
                IShellView view;
                if (browser.QueryActiveShellView(out view) != 0 || view == null) return true;
                IntPtr viewHwnd;
                if (view.GetWindow(out viewHwnd) == 0 && viewHwnd != IntPtr.Zero)
                    return IsWindowVisible(viewHwnd);
            }
            catch { }
            return true;
        }

        private static List<string> GetSelectedFiles(IntPtr root, bool isDesktop)
        {
            var result = new List<string>();
            try
            {
                Type shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null) return result;
                dynamic shell = Activator.CreateInstance(shellType);
                try
                {
                    if (isDesktop)
                    {
                        var sw = (IShellWindows)shell.Windows();
                        object loc = CSIDL_DESKTOP;
                        object rootLoc = Type.Missing;
                        int desktopHwnd;
                        object disp = sw.FindWindowSW(ref loc, ref rootLoc, SWC_DESKTOP, out desktopHwnd, SWFO_NEEDDISPATCH);
                        if (disp != null)
                        {
                            var sp = disp as IServiceProvider;
                            if (sp != null)
                            {
                                Guid sid = SID_STopLevelBrowser;
                                Guid iid = IID_IShellBrowser;
                                object browserObj;
                                if (sp.QueryService(ref sid, ref iid, out browserObj) == 0 && browserObj != null)
                                {
                                    var browser = (IShellBrowser)browserObj;
                                    IShellView view;
                                    if (browser.QueryActiveShellView(out view) == 0 && view != null)
                                    {
                                        Guid dispId = IID_IDispatch;
                                        object viewDisp;
                                        if (view.GetItemObject(SVGIO_SELECTION, ref dispId, out viewDisp) == 0 && viewDisp != null)
                                        {
                                            dynamic items = viewDisp;
                                            int count = items.Count;
                                            for (int i = 0; i < count; i++)
                                            {
                                                dynamic item = items.Item(i);
                                                string p = item.Path;
                                                if (!string.IsNullOrEmpty(p) && (File.Exists(p) || Directory.Exists(p)))
                                                    result.Add(p);
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    else
                    {
                        long targetHwnd = root.ToInt64();
                        dynamic windows = shell.Windows();
                        int count = windows.Count;
                        List<string> singleFallback = null;
                        int matchCount = 0;
                        for (int i = 0; i < count; i++)
                        {
                            try
                            {
                                dynamic win = windows.Item(i);
                                if (win == null || (long)win.HWND != targetHwnd) continue;
                                matchCount++;
                                bool tabVisible = IsShellTabVisible(win);
                                dynamic doc = win.Document;
                                if (doc == null) continue;
                                dynamic selected = doc.SelectedItems();
                                if (selected == null) continue;
                                int sc = selected.Count;
                                var tabFiles = new List<string>();
                                for (int j = 0; j < sc; j++)
                                {
                                    dynamic item = selected.Item(j);
                                    string p = item.Path;
                                    if (!string.IsNullOrEmpty(p) && (File.Exists(p) || Directory.Exists(p)))
                                        tabFiles.Add(p);
                                }
                                if (tabVisible)
                                {
                                    result.AddRange(tabFiles);
                                    return result;
                                }
                                if (singleFallback == null) singleFallback = tabFiles;
                            }
                            catch { }
                        }
                        if (matchCount == 1 && singleFallback != null) result.AddRange(singleFallback);
                    }
                }
                finally { try { Marshal.ReleaseComObject(shell); } catch { } }
            }
            catch { }
            return result;
        }

        private DropTargetInfo ResolveDropTarget(IntPtr hwnd, IntPtr root, POINT dropPt)
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string fallbackDir = (!string.IsNullOrEmpty(_config.FallbackDropDir) && Directory.Exists(_config.FallbackDropDir))
                ? _config.FallbackDropDir
                : desktop;
            string fallbackLabel = fallbackDir == desktop ? "桌面" : (Path.GetFileName(fallbackDir.TrimEnd('\\')) ?? fallbackDir);

            if (IsDesktopWindow(hwnd, root))
            {
                return new DropTargetInfo { Kind = "desktop", Path = desktop, Label = "桌面", WindowHwnd = hwnd, RootHwnd = root, DropX = dropPt.X, DropY = dropPt.Y };
            }
            if (IsExplorerWindow(root))
            {
                try
                {
                    Type shellType = Type.GetTypeFromProgID("Shell.Application");
                    if (shellType != null)
                    {
                        dynamic shell = Activator.CreateInstance(shellType);
                        try
                        {
                            long targetHwnd = root.ToInt64();
                            dynamic windows = shell.Windows();
                            int count = windows.Count;
                            DropTargetInfo singleMatchFallback = null;
                            int matchCount = 0;
                            for (int i = 0; i < count; i++)
                            {
                                try
                                {
                                    dynamic win = windows.Item(i);
                                    if (win == null || (long)win.HWND != targetHwnd) continue;
                                    matchCount++;
                                    bool tabVisible = IsShellTabVisible(win);
                                    string folderPath = win.Document.Folder.Self.Path;
                                    if (!string.IsNullOrEmpty(folderPath) && Directory.Exists(folderPath))
                                    {
                                        string label = Path.GetFileName(folderPath.TrimEnd('\\'));
                                        if (string.IsNullOrEmpty(label)) label = folderPath;
                                        var candidate = new DropTargetInfo { Kind = "explorer", Path = folderPath, Label = label, WindowHwnd = hwnd, RootHwnd = root, DropX = dropPt.X, DropY = dropPt.Y };
                                        if (tabVisible) return candidate;
                                        if (singleMatchFallback == null) singleMatchFallback = candidate;
                                    }
                                }
                                catch { }
                            }
                            if (matchCount == 1 && singleMatchFallback != null) return singleMatchFallback;
                        }
                        finally { try { Marshal.ReleaseComObject(shell); } catch { } }
                    }
                }
                catch { }
                return new DropTargetInfo { Kind = "explorer-virtual", Path = fallbackDir, Label = fallbackLabel, WindowHwnd = hwnd, RootHwnd = root, DropX = dropPt.X, DropY = dropPt.Y };
            }

            // Only Windows Desktop and Explorer folders are valid drop targets (ignore QQ/WeChat/other apps)
            return new DropTargetInfo { Kind = "ignore" };
        }

        private static string GetWindowTitle(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return "";
            var sb = new StringBuilder(256);
            GetWindowText(hwnd, sb, sb.Capacity);
            return sb.ToString().Trim();
        }

        private static string FriendlyAppLabel(string procName, string title)
        {
            string p = (procName ?? "").ToLowerInvariant();
            if (p == "wechat" || p == "weixin" || p == "wechatappex") return "微信";
            if (p == "qq" || p == "qqnt" || p == "qqex" || p == "tim") return "QQ";
            if (p == "wxwork") return "企业微信";
            if (p == "feishu" || p == "lark") return "飞书";
            if (p == "dingtalk") return "钉钉";
            if (p == "telegram") return "Telegram";
            if (p == "discord") return "Discord";
            if (p == "chrome") return "Chrome";
            if (p == "msedge") return "Edge";
            if (p == "firefox") return "Firefox";
            if (p == "photoshop") return "Photoshop";
            if (p == "unrealeditor" || p == "ue4editor") return "Unreal Engine";
            if (p == "blender") return "Blender";
            if (p == "code") return "VS Code";
            if (!string.IsNullOrEmpty(title))
            {
                return title.Length > 18 ? title.Substring(0, 18) + "…" : title;
            }
            return string.IsNullOrEmpty(procName) ? "目标应用" : procName;
        }

        public void Dispose()
        {
            try { _timer.Stop(); _timer.Dispose(); } catch { }
        }
    }
}
