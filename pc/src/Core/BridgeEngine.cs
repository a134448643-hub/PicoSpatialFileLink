using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using PicoSpatialFileLink.Platform;
using PicoSpatialFileLink.Protocol;

namespace PicoSpatialFileLink.Core
{
    public sealed class BridgeEngine : HttpBridgeServer.IRequestHandler, IDisposable
    {
        public event Action<BridgeStatusSnapshot> StatusChanged;
        public event Action<string> LogAppended;
        public event Action OpenSettingsRequested;
        public Func<string, string, string, bool> AuthorizeDeviceCallback;

        private readonly object _pairLock = new object();
        private readonly Dictionary<string, DateTime> _pairChallenges = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTime> _recentlyApprovedUtc = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private long _lastVrSelectionSeq;

        private const int ProbeIntervalMs = 4000;
        private const int HelloIntervalMs = 2500;
        private const int PcDragTtlSec = 20;
        private const int VrDragTtlSec = 25;
        private const int UdpPeerTtlSec = 14;

        private readonly AppConfig _config;
        private readonly IDragWatcherController _watcher;
        private readonly IOverlayPresenter _overlay;

        private readonly object _stateLock = new object();
        private readonly Dictionary<string, PcDragSession> _pcDrags = new Dictionary<string, PcDragSession>();
        private readonly List<string> _pcDragOrder = new List<string>();
        private readonly Dictionary<string, DateTime> _udpPeers = new Dictionary<string, DateTime>();
        private readonly Dictionary<string, int> _udpPeerPorts = new Dictionary<string, int>();

        private HttpBridgeServer _httpServer;
        private UdpDiscovery _udpDiscovery;
        private Timer _probeTimer;
        private Timer _helloTimer;

        private volatile bool _closed;
        private volatile bool _active;
        private volatile bool _probing;
        private volatile bool _exportBusy;
        private volatile bool _exportCancelRequested;
        private volatile HttpWebRequest _activeExportReq;

        private int _missCount;
        private int _activePcPort;
        private string _sessionToken = "";
        private string _peerDeviceName = "";
        private string _lastEventSummary = "休眠待命中";
        private PicoProbeResult _lastProbe = new PicoProbeResult { DesktopPath = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) };

        private PcDragSession _activePcDrag;
        private VrDragSession _activeVrSelection;
        private bool _vrPointerInside;
        private DateTime _vrPointerUpdatedUtc = DateTime.MinValue;
        private string _currentSelectionKey = "";
        private string _dismissedSelectionKey = "";
        private string _dismissedVrSelectionKey = "";
        private string _lastVrHoverSubtitle = "移到桌面或文件夹左键发送 · 右键/ESC 取消";

        public string SessionToken { get { return _sessionToken; } }
        public bool IsActive { get { return _active; } }
        public bool IsExportBusy { get { return _exportBusy; } }

        public BridgeEngine(AppConfig config, IDragWatcherController watcher, IOverlayPresenter overlay)
        {
            _config = config;
            _watcher = watcher;
            _overlay = overlay;
        }

        public void Start()
        {
            if (_closed) return;
            VrHttpClient.ConfigureNetworking();
            if (_config.EnableUdpDiscovery)
            {
                _udpDiscovery = new UdpDiscovery(_config.UdpDiscoveryPort);
                _udpDiscovery.PeerDiscovered += OnUdpPeerDiscovered;
                if (_udpDiscovery.Start())
                {
                    Log(string.Format("UDP 自动发现已就绪（端口 {0}），等待头显或 PICO 互联唤醒", _config.UdpDiscoveryPort));
                }
                else
                {
                    Log(string.Format("警告：UDP 端口 {0} 监听失败，仅保留 PICO 互联进程探测", _config.UdpDiscoveryPort));
                }
            }

            _probeTimer = new Timer(OnProbeTimer, null, 200, ProbeIntervalMs);
            EmitStatus();
        }

        public void ForceProbeNow()
        {
            ThreadPool.QueueUserWorkItem(delegate { RunProbe(); });
        }

        public void RevokeAllTrustedDevices()
        {
            _config.ClearTrustedDevices();
            lock (_pairLock)
            {
                _recentlyApprovedUtc.Clear();
                _pairChallenges.Clear();
            }
            HttpBridgeServer srv;
            lock (_stateLock)
            {
                _sessionToken = _active ? GenerateTokenHex(16) : "";
                _peerDeviceName = "";
                _activePcDrag = null;
                _pcDrags.Clear();
                _pcDragOrder.Clear();
                _activeVrSelection = null;
                _dismissedVrSelectionKey = "";
                _lastVrSelectionSeq = 0;
                srv = _httpServer;
                _lastEventSummary = "已清除信任设备，等待重新授权";
            }
            _watcher.SetVrSelectionActive(false);
            _overlay.HideOverlay();
            if (srv != null)
            {
                try { srv.DisconnectAllSseClients(); } catch { }
            }
            Log("已清除所有已信任头显，并立即撤销现有令牌与连接");
            EmitStatus();
        }

        private void OnUdpPeerDiscovered(string remoteIp, int vrPort, string deviceName)
        {
            if (_closed) return;
            bool wasActive = _active;
            lock (_stateLock)
            {
                _udpPeers[remoteIp] = DateTime.UtcNow;
                _udpPeerPorts[remoteIp] = vrPort > 0 ? vrPort : _config.VrPort;
                if (!string.IsNullOrEmpty(deviceName)) _peerDeviceName = deviceName;
                _missCount = 0;
            }
            if (!wasActive)
            {
                Log(string.Format("通过局域网 UDP 发现头显 {0} ({1}:{2})，自动唤醒桥接", deviceName, remoteIp, vrPort));
                Activate();
            }
            else
            {
                EmitStatus();
            }
        }

        private void OnProbeTimer(object state)
        {
            RunProbe();
        }

        private void RunProbe()
        {
            if (_closed || _probing) return;
            _probing = true;
            try
            {
                bool hasUdpPeer = PruneAndCheckUdpPeers();
                PicoProbeResult probe = _config.EnablePicoProcessProbe ? PicoDetector.Probe() : new PicoProbeResult { DesktopPath = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) };
                lock (_stateLock) { _lastProbe = probe; }

                bool hasSse = _httpServer != null && _httpServer.SseClientCount > 0;
                bool shouldBeActive = hasUdpPeer || probe.Connected || hasSse;

                if (shouldBeActive)
                {
                    _missCount = 0;
                    if (!_active)
                    {
                        Log(hasUdpPeer
                            ? "检测到头显局域网广播，自动激活跨屏桥接"
                            : "检测到 PICO 互联已连接，自动激活跨屏桥接");
                        Activate();
                    }
                    else
                    {
                        EmitStatus();
                    }
                }
                else
                {
                    _missCount++;
                    if (_active && _missCount >= 2 && !_exportBusy)
                    {
                        Log("头显已断开，桥接自动进入低功耗休眠");
                        Deactivate();
                    }
                    else
                    {
                        EmitStatus();
                    }
                }
            }
            catch { }
            finally
            {
                _probing = false;
            }
        }

        private bool PruneAndCheckUdpPeers()
        {
            lock (_stateLock)
            {
                var expired = new List<string>();
                DateTime now = DateTime.UtcNow;
                foreach (var kv in _udpPeers)
                {
                    if ((now - kv.Value).TotalSeconds > UdpPeerTtlSec) expired.Add(kv.Key);
                }
                for (int i = 0; i < expired.Count; i++)
                {
                    _udpPeers.Remove(expired[i]);
                    _udpPeerPorts.Remove(expired[i]);
                }
                return _udpPeers.Count > 0;
            }
        }

        private void Activate()
        {
            lock (_stateLock)
            {
                if (_active || _closed) return;
                _sessionToken = GenerateTokenHex(16);
                HttpBridgeServer boundSrv = null;
                int boundPort = _config.PcPort;
                for (int offset = 0; offset <= 10; offset++)
                {
                    int candidatePort = _config.PcPort + offset;
                    if (candidatePort > 65535) break;
                    var srv = new HttpBridgeServer(candidatePort, this);
                    if (srv.Start())
                    {
                        boundSrv = srv;
                        boundPort = candidatePort;
                        break;
                    }
                    try { srv.Dispose(); } catch { }
                }
                if (boundSrv == null)
                {
                    _httpServer = null;
                    _sessionToken = "";
                    _lastEventSummary = string.Format("TCP 端口 {0}-{1} 均被占用", _config.PcPort, Math.Min(65535, _config.PcPort + 10));
                    Log(_lastEventSummary);
                    EmitStatus();
                    return;
                }
                _httpServer = boundSrv;
                _activePcPort = boundPort;
                if (boundPort != _config.PcPort)
                {
                    Log(string.Format("默认端口 {0} 已被占用，已自动切换至端口 {1}", _config.PcPort, boundPort));
                }
                _active = true;
                _lastEventSummary = "已激活 · 等待头显握手";
            }

            _watcher.SetActive(true);
            SendHelloToHeadsets();
            _helloTimer = new Timer(delegate { SendHelloToHeadsets(); }, null, HelloIntervalMs, HelloIntervalMs);
            EmitStatus();
        }

        private void Deactivate()
        {
            HttpBridgeServer srv;
            Timer hello;
            lock (_stateLock)
            {
                if (!_active) return;
                _active = false;
                hello = _helloTimer;
                _helloTimer = null;
                srv = _httpServer;
                _httpServer = null;
                _activePcDrag = null;
                _pcDrags.Clear();
                _pcDragOrder.Clear();
                _activeVrSelection = null;
                _dismissedVrSelectionKey = "";
                _lastVrSelectionSeq = 0;
                _vrPointerInside = false;
                _sessionToken = "";
                _lastEventSummary = "休眠待命中";
            }
            if (hello != null) try { hello.Dispose(); } catch { }
            if (srv != null) try { srv.Dispose(); } catch { }
            _watcher.SetVrSelectionActive(false);
            _watcher.SetVrPointerInside(false);
            _watcher.SetActive(false);
            _overlay.HideOverlay();
            EmitStatus();
        }

        private void SendHelloToHeadsets()
        {
            if (!_active || _closed) return;
            var targets = new Dictionary<string, int>();
            string preferredPeer = "";
            string token;
            string desktopPath;
            var extraPcIps = new List<string>();

            lock (_stateLock)
            {
                token = _sessionToken;
                desktopPath = _lastProbe != null ? _lastProbe.DesktopPath : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                foreach (var kv in _udpPeers)
                {
                    int p;
                    if (!_udpPeerPorts.TryGetValue(kv.Key, out p)) p = _config.VrPort;
                    targets[kv.Key] = p;
                    if (string.IsNullOrEmpty(preferredPeer)) preferredPeer = kv.Key;
                }
                if (_lastProbe != null)
                {
                    for (int i = 0; i < _lastProbe.HeadsetIps.Count; i++)
                    {
                        string ip = _lastProbe.HeadsetIps[i];
                        if (!targets.ContainsKey(ip)) targets[ip] = _config.VrPort;
                        if (string.IsNullOrEmpty(preferredPeer)) preferredPeer = ip;
                    }
                    extraPcIps.AddRange(_lastProbe.PcIps);
                }
            }
            if (!targets.ContainsKey("127.0.0.1")) targets["127.0.0.1"] = _config.VrPort;

            var pcIps = new List<string>();
            for (int i = 0; i < extraPcIps.Count; i++)
            {
                if (!pcIps.Contains(extraPcIps[i])) pcIps.Add(extraPcIps[i]);
            }
            var localLan = NetworkHelper.ListLocalLanIps(_config.IgnoredNicKeywords, preferredPeer);
            for (int i = 0; i < localLan.Count; i++)
            {
                if (!pcIps.Contains(localLan[i])) pcIps.Add(localLan[i]);
            }
            if (!pcIps.Contains("127.0.0.1")) pcIps.Add("127.0.0.1");

            int advertisedPort = _activePcPort > 0 ? _activePcPort : _config.PcPort;
            foreach (var kv in targets)
            {
                VrHttpClient.SendHelloAsync(kv.Key, kv.Value, pcIps, advertisedPort, Environment.MachineName);
            }
        }

        // ===== Selection-based PC -> VR sync (select on PC -> hover VR -> left-click confirm / right-click cancel) =====

        private static string ComputeSelectionKey(List<string> rawPaths)
        {
            if (rawPaths == null || rawPaths.Count == 0) return "";
            var sorted = new List<string>(rawPaths);
            sorted.Sort(StringComparer.OrdinalIgnoreCase);
            return string.Join("|", sorted.ToArray());
        }

        public void OnPcSelectionChanged(List<string> rawPaths)
        {
            if (!_active) return;
            SyncPcSelection(rawPaths, false);
        }

        private void SyncPcSelection(List<string> rawPaths, bool fromVrPointerEnter)
        {
            if (!_active) return;
            // Filter to files only (skip selected folders so users never accidentally import entire directories)
            var fileOnlyPaths = new List<string>();
            if (rawPaths != null)
            {
                for (int i = 0; i < rawPaths.Count; i++)
                {
                    string p = rawPaths[i];
                    if (!string.IsNullOrEmpty(p) && File.Exists(p)) fileOnlyPaths.Add(p);
                }
            }
            rawPaths = fileOnlyPaths;
            string key = ComputeSelectionKey(rawPaths);

            if (string.IsNullOrEmpty(key))
            {
                string cancelledId = null;
                lock (_stateLock)
                {
                    _currentSelectionKey = "";
                    _dismissedSelectionKey = "";
                    if (_activePcDrag != null)
                    {
                        cancelledId = _activePcDrag.DragId;
                        _activePcDrag = null;
                    }
                }
                if (!string.IsNullOrEmpty(cancelledId))
                {
                    BroadcastSse("pc-drag-cancel", new Dictionary<string, object> { { "dragId", cancelledId } });
                }
                return;
            }

            PcDragSession existing = null;
            bool isNew = false;
            lock (_stateLock)
            {
                _currentSelectionKey = key;
                // User right-clicked to dismiss this exact selection -> do not re-prompt until PC selection changes!
                if (string.Equals(key, _dismissedSelectionKey, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                if (_activePcDrag != null && SameStringList(_activePcDrag.RawPaths, rawPaths))
                {
                    existing = _activePcDrag;
                    existing.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(5);
                }
                else
                {
                    existing = new PcDragSession
                    {
                        DragId = Guid.NewGuid().ToString("D"),
                        RawPaths = new List<string>(rawPaths),
                        Files = new List<PcFileEntry>(),
                        TotalBytes = 0,
                        EdgeHit = true,
                        CreatedAtUtc = DateTime.UtcNow,
                        ExpiresAtUtc = DateTime.UtcNow.AddMinutes(5)
                    };
                    _activePcDrag = existing;
                    RememberPcDragLocked(existing);
                    isNew = true;
                }
            }

            if (!isNew)
            {
                if (fromVrPointerEnter && existing != null)
                {
                    BroadcastSse("pc-drag-active", BuildPcDragPayload(existing, ExtractRawDirs(existing.RawPaths)));
                }
                return;
            }

            var rawDirs = ExtractRawDirs(rawPaths);
            string myDragId = existing.DragId;
            Log(string.Format("检测到电脑选中 {0} 项（移入头显左键确认 / 右键取消）", rawPaths.Count));

            ThreadPool.QueueUserWorkItem(delegate
            {
                List<string> relDirs;
                int folderCount;
                var files = NetworkHelper.ExpandPcPathsWithDirs(rawPaths, 2000, out relDirs, out folderCount);
                if (files.Count == 0) return;
                long totalBytes = 0;
                for (int i = 0; i < files.Count; i++) totalBytes += files[i].Bytes;

                bool stillCurrent;
                lock (_stateLock)
                {
                    stillCurrent = _active && _activePcDrag != null && _activePcDrag.DragId == myDragId;
                    if (stillCurrent)
                    {
                        existing.Files = files;
                        existing.RelativeDirs = relDirs;
                        existing.FolderCount = folderCount;
                        existing.TotalBytes = totalBytes;
                    }
                }
                if (stillCurrent)
                {
                    BroadcastSse("pc-drag-active", BuildPcDragPayload(existing, new List<object>()));
                }
            });
        }

        // ===== Selection-based VR -> PC sync (select in VR -> move cursor to PC -> left-click confirm / right-click or ESC cancel) =====

        public void OnVrPointerLeftDetected()
        {
            lock (_stateLock)
            {
                _vrPointerInside = false;
            }
        }

        public void OnVrSelectionHoverChanged(DropTargetInfo target)
        {
            VrDragSession sel;
            lock (_stateLock)
            {
                sel = _activeVrSelection;
                if (sel == null || sel.Exporting || _exportBusy || _vrPointerInside) return;
            }
            int dirCount = sel.RelativeDirs != null ? sel.RelativeDirs.Count : 0;
            string title = sel.Files.Count == 1
                ? sel.Files[0].Name
                : (sel.Files.Count > 0
                    ? string.Format("{0} 个头显文件", sel.Files.Count)
                    : string.Format("{0} 个头显文件夹", dirCount));
            string sub = (target == null || target.Kind == "ignore" || string.IsNullOrEmpty(target.Label))
                ? "移到桌面或文件夹左键发送 · 右键/ESC 取消"
                : string.Format("左键发送到「{0}」 · 右键/ESC 取消", target.Label);
            lock (_stateLock) { _lastVrHoverSubtitle = sub; }
            _overlay.ShowDragOverlay(title, sub, "info", Math.Max(sel.Files.Count, dirCount), sel.ThumbBase64, 0);
        }

        public void OnVrSelectionConfirmRequested(DropTargetInfo target)
        {
            VrDragSession sel;
            lock (_stateLock)
            {
                sel = _activeVrSelection;
                if (sel == null || sel.Exporting || _exportBusy) return;
                if (!string.IsNullOrEmpty(sel.SelectionKey)) _dismissedVrSelectionKey = sel.SelectionKey;
                _activeVrSelection = null;
            }
            _watcher.SetVrSelectionActive(false);
            ThreadPool.QueueUserWorkItem(delegate { ExecuteVrExport(sel, target, 0); });
        }

        public void OnVrSelectionCancelRequested()
        {
            string dragId = null;
            lock (_stateLock)
            {
                if (_activeVrSelection != null)
                {
                    dragId = _activeVrSelection.DragId;
                    if (!string.IsNullOrEmpty(_activeVrSelection.SelectionKey))
                        _dismissedVrSelectionKey = _activeVrSelection.SelectionKey;
                    _activeVrSelection = null;
                }
            }
            _watcher.SetVrSelectionActive(false);
            if (!_exportBusy) _overlay.HideOverlay();
            if (!string.IsNullOrEmpty(dragId))
            {
                BroadcastSse("vr-drag-cancelled", new Dictionary<string, object> { { "dragId", dragId } });
            }
        }

        private void ClearVrSelection(bool hideBadge, bool resetDismissed)
        {
            lock (_stateLock)
            {
                _activeVrSelection = null;
                if (resetDismissed) _dismissedVrSelectionKey = "";
            }
            _watcher.SetVrSelectionActive(false);
            if (hideBadge && !_exportBusy) _overlay.HideOverlay();
        }

        public void CancelActiveExport()
        {
            if (!_exportBusy) return;
            _exportCancelRequested = true;
            var req = _activeExportReq;
            if (req != null)
            {
                try { req.Abort(); } catch { }
            }
        }

        private void ExecuteVrExport(VrDragSession drag, DropTargetInfo target, int resolveMs)
        {
            if (drag == null || drag.Exporting || _exportBusy) return;
            drag.Exporting = true;
            _exportBusy = true;
            _exportCancelRequested = false;
            _activeExportReq = null;
            _watcher.SetVrSelectionActive(false);

            bool isVirtualExplorer = target != null && target.Kind == "explorer-virtual";
            string targetPath = (target != null && !string.IsNullOrEmpty(target.Path))
                ? target.Path
                : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string targetLabel = (target != null && !string.IsNullOrEmpty(target.Label)) ? target.Label : "桌面";
            var files = drag.Files;
            var savedPaths = new List<string>(files.Count);
            int okCount = 0;
            long totalBytes = 0;
            int firstByteMs = 0;
            int dlStartTick = Environment.TickCount;
            string firstError = "";

            _overlay.ShowDragOverlay(
                string.Format("正在导出 {0} 个头显文件…", files.Count),
                "目标：" + targetLabel,
                "info",
                files.Count,
                drag.ThumbBase64,
                0
            );
            BroadcastSse("vr-export-progress", new Dictionary<string, object>
            {
                { "dragId", drag.DragId },
                { "state", "running" },
                { "done", 0 },
                { "total", files.Count },
                { "targetLabel", targetLabel }
            });
            Log(string.Format("开始从头显导出 {0} 个文件到「{1}」({2})", files.Count, targetLabel, targetPath));
            EmitStatus();

            try
            {
                if (drag.RelativeDirs != null && drag.RelativeDirs.Count > 0)
                {
                    for (int d = 0; d < drag.RelativeDirs.Count; d++)
                    {
                        try { NetworkHelper.EnsureRelativeDir(targetPath, drag.RelativeDirs[d]); } catch { }
                    }
                }

                for (int i = 0; i < files.Count; i++)
                {
                    if (_exportCancelRequested) break;
                    var f = files[i];
                    _overlay.ShowDragOverlay(
                        string.Format("正在传输 ({0}/{1})", i + 1, files.Count),
                        string.Format("{0} → {1}", f.Name, targetLabel),
                        "info",
                        files.Count,
                        null,
                        0
                    );
                    try
                    {
                        string rel = string.IsNullOrEmpty(f.RelativePath) ? f.Name : f.RelativePath;
                        int fb;
                        string dest = VrHttpClient.PullFileToTarget(
                            drag.VrHost,
                            drag.VrPort,
                            drag.VrToken,
                            f.Path,
                            targetPath,
                            rel,
                            out fb,
                            delegate { return _exportCancelRequested; },
                            delegate(HttpWebRequest r) { _activeExportReq = r; }
                        );
                        if (i == 0) firstByteMs = fb;
                        try { totalBytes += new FileInfo(dest).Length; } catch { }
                        savedPaths.Add(dest);
                        okCount++;
                        BroadcastSse("vr-export-progress", new Dictionary<string, object>
                        {
                            { "dragId", drag.DragId },
                            { "state", "running" },
                            { "done", okCount },
                            { "total", files.Count },
                            { "targetLabel", targetLabel }
                        });
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (_exportCancelRequested) break;
                        if (string.IsNullOrEmpty(firstError)) firstError = f.Name + ": " + ex.Message;
                    }
                }

                if (_exportCancelRequested)
                {
                    _lastEventSummary = "已取消发送到电脑";
                    Log(_lastEventSummary);
                    _overlay.ShowDragOverlay("已取消传输", "已完成 " + okCount + " 个文件，其余已中止", "info", okCount, null, 2000);
                    BroadcastSse("vr-export-progress", new Dictionary<string, object>
                    {
                        { "dragId", drag.DragId },
                        { "state", "cancelled" },
                        { "done", okCount },
                        { "total", files.Count },
                        { "targetLabel", targetLabel }
                    });
                    return;
                }

                int dlMs = Math.Max(1, Environment.TickCount - dlStartTick);
                double mbps = (totalBytes / 1048576.0) / (dlMs / 1000.0);

                _watcher.NotifyShellDir(targetPath);
                Log(string.Format("[耗时诊断] 锁定={0}ms | 首字节={1}ms | 下载={2}ms ({3:F1} MB/s) | 直写目录",
                    resolveMs, firstByteMs, dlMs, mbps));

                if (string.IsNullOrEmpty(firstError))
                {
                    int dirCount = drag.RelativeDirs != null ? drag.RelativeDirs.Count : 0;
                    _lastEventSummary = okCount > 0
                        ? string.Format("已导出 {0} 个文件到「{1}」", okCount, targetLabel)
                        : string.Format("已导出 {0} 个文件夹到「{1}」", dirCount, targetLabel);
                    string sub = isVirtualExplorer ? "当前为虚拟资源管理器页面，已自动保存到「" + targetLabel + "」" : "跨屏传输完成";
                    _overlay.ShowDragOverlay(_lastEventSummary, sub, "success", Math.Max(okCount, dirCount), null, 2400);
                    BroadcastSse("vr-export-progress", new Dictionary<string, object>
                    {
                        { "dragId", drag.DragId },
                        { "state", "done" },
                        { "done", okCount > 0 ? okCount : dirCount },
                        { "total", files.Count > 0 ? files.Count : dirCount },
                        { "targetLabel", targetLabel }
                    });
                }
                else
                {
                    _lastEventSummary = string.Format("导出部分失败 ({0}/{1})", okCount, files.Count);
                    Log(_lastEventSummary + "：" + firstError);
                    _overlay.ShowDragOverlay(
                        string.Format("已导出 {0}/{1} 个文件", okCount, files.Count),
                        firstError,
                        "error",
                        files.Count,
                        null,
                        3500
                    );
                    BroadcastSse("vr-export-progress", new Dictionary<string, object>
                    {
                        { "dragId", drag.DragId },
                        { "state", "error" },
                        { "done", okCount },
                        { "total", files.Count },
                        { "targetLabel", targetLabel },
                        { "error", firstError }
                    });
                }
            }
            finally
            {
                _exportBusy = false;
                _exportCancelRequested = false;
                _activeExportReq = null;
                lock (_stateLock)
                {
                    if (_activeVrSelection != null && _activeVrSelection.DragId == drag.DragId)
                        _activeVrSelection = null;
                }
                EmitStatus();
            }
        }

        // ===== HTTP Server Request Handler =====

        public void HandleRequest(HttpBridgeRequest req, NetworkStream stream, TcpClient client, out bool keepOpen)
        {
            keepOpen = false;
            string path = req.Path ?? "/";

            if (req.Method == "GET" && path == "/api/ping")
            {
                // Discovery endpoint NEVER exposes session token; issue one-time challenge for HMAC proof!
                string challenge = IssuePairChallenge();
                HttpBridgeServer.WriteJson(stream, 200, new Dictionary<string, object>
                {
                    { "ok", true },
                    { "active", _active },
                    { "protocolVersion", 3 },
                    { "pairRequired", true },
                    { "pairChallenge", challenge },
                    { "hostName", Environment.MachineName },
                    { "pcPort", _activePcPort > 0 ? _activePcPort : _config.PcPort },
                    { "vrPort", _config.VrPort }
                });
                return;
            }

            if (req.Method == "POST" && path == "/api/pair/request")
            {
                var body = req.ReadJsonBody();
                string deviceId = SimpleJson.GetString(body, "deviceId", "").Trim();
                string deviceName = SimpleJson.GetString(body, "deviceName", "").Trim();
                string pairChallenge = SimpleJson.GetString(body, "pairChallenge", "").Trim();
                string pairProof = SimpleJson.GetString(body, "pairProof", "").Trim();
                if (string.IsNullOrEmpty(deviceId) || deviceId.Length > 128)
                {
                    HttpBridgeServer.WriteJson(stream, 400, new Dictionary<string, object> { { "ok", false }, { "error", "missing deviceId" } });
                    return;
                }
                if (string.IsNullOrEmpty(deviceName)) deviceName = "PICO 头显";

                bool authorized = false;
                bool newlyIssued = false;
                string activeSecret = "";
                lock (_pairLock)
                {
                    string storedSecret = _config.GetTrustedDeviceSecret(deviceId);
                    if (!string.IsNullOrEmpty(storedSecret)
                        && !string.IsNullOrEmpty(pairChallenge)
                        && !string.IsNullOrEmpty(pairProof)
                        && ConsumePairChallenge(pairChallenge))
                    {
                        string expected = ComputeHmacSha256Hex(storedSecret, deviceId + "|" + pairChallenge);
                        if (ConstantTimeEquals(expected, pairProof))
                        {
                            authorized = true;
                            activeSecret = storedSecret;
                        }
                    }

                    // Prevent duplicate popup if an overlapping pair request arrived right after user just approved this device
                    if (!authorized && !string.IsNullOrEmpty(storedSecret))
                    {
                        DateTime approvedAt;
                        if (_recentlyApprovedUtc.TryGetValue(deviceId, out approvedAt)
                            && (DateTime.UtcNow - approvedAt).TotalSeconds <= 20)
                        {
                            authorized = true;
                            newlyIssued = true;
                            activeSecret = storedSecret;
                        }
                    }

                    if (!authorized)
                    {
                        var cb = AuthorizeDeviceCallback;
                        if (cb != null)
                        {
                            authorized = cb(deviceId, deviceName, req.RemoteIp ?? "");
                            if (authorized)
                            {
                                activeSecret = GenerateTokenHex(16);
                                newlyIssued = true;
                                _config.TrustDeviceWithSecret(deviceId, activeSecret);
                                _recentlyApprovedUtc[deviceId] = DateTime.UtcNow;
                                Log(string.Format("已授权并记住头显「{0}」({1})", deviceName, req.RemoteIp));
                            }
                            else
                            {
                                Log(string.Format("已拒绝未知设备「{0}」({1}) 的连接请求", deviceName, req.RemoteIp));
                            }
                        }
                    }
                }

                if (authorized)
                {
                    string tokenSnapshot;
                    lock (_stateLock)
                    {
                        if (!string.IsNullOrEmpty(deviceName)) _peerDeviceName = deviceName;
                        tokenSnapshot = _sessionToken;
                    }
                    EmitStatus();
                    var resp = new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "authorized", true },
                        { "token", tokenSnapshot },
                        { "hostName", Environment.MachineName }
                    };
                    if (!string.IsNullOrEmpty(activeSecret) && !string.IsNullOrEmpty(pairChallenge))
                    {
                        resp["pcProof"] = ComputeHmacSha256Hex(activeSecret, "pc|" + pairChallenge + "|" + tokenSnapshot);
                    }
                    // Only transmit pairSecret once on explicit user-approved first-time pairing
                    if (newlyIssued)
                    {
                        resp["pairSecret"] = activeSecret;
                    }
                    HttpBridgeServer.WriteJson(stream, 200, resp);
                }
                else
                {
                    HttpBridgeServer.WriteJson(stream, 403, new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "authorized", false },
                        { "error", "denied" }
                    });
                }
                return;
            }

            string token = req.GetQuery("token");
            if (string.IsNullOrEmpty(token)) token = req.GetHeader("x-bridge-token");
            if (string.IsNullOrEmpty(_sessionToken) || token != _sessionToken)
            {
                HttpBridgeServer.WriteJson(stream, 401, new Dictionary<string, object> { { "error", "unauthorized" } });
                return;
            }

            if (req.Method == "GET" && path == "/api/events")
            {
                keepOpen = true;
                var srv = _httpServer;
                if (srv != null) srv.RegisterSseClient(client, stream);
                return;
            }

            if (req.Method == "POST" && path == "/api/pc/open-settings")
            {
                Log("头显端请求打开电脑端设置窗口");
                var handler = OpenSettingsRequested;
                if (handler != null) handler();
                HttpBridgeServer.WriteJson(stream, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }

            if (req.Method == "GET" && path == "/api/pc/file")
            {
                string dragId = req.GetQuery("dragId");
                int idx;
                if (!int.TryParse(req.GetQuery("index"), out idx)) idx = -1;
                PcFileEntry entry = FindPcDragFile(dragId, idx);
                if (entry == null)
                {
                    HttpBridgeServer.WriteText(stream, 404, "Not found");
                    return;
                }
                HttpBridgeServer.WriteFileStream(stream, entry.FullPath, entry.Name, entry.Mime);
                return;
            }

            if (req.Method == "GET" && path == "/api/pc/thumb")
            {
                string dragId = req.GetQuery("dragId");
                int idx;
                if (!int.TryParse(req.GetQuery("index"), out idx)) idx = -1;
                PcFileEntry entry = FindPcDragFile(dragId, idx);
                if (entry == null || !entry.HasThumb)
                {
                    HttpBridgeServer.WriteText(stream, 404, "");
                    return;
                }
                byte[] jpeg = ImageThumb.CreateJpegThumbnail(entry.FullPath, 180, 78L);
                if (jpeg == null || jpeg.Length == 0)
                {
                    HttpBridgeServer.WriteText(stream, 404, "");
                    return;
                }
                HttpBridgeServer.WriteBytes(stream, 200, "image/jpeg", jpeg, true);
                return;
            }

            if (req.Method == "POST" && path == "/api/vr/pointer")
            {
                var body = req.ReadJsonBody();
                bool inside = SimpleJson.GetBool(body, "inside", false);
                bool wasInside;
                lock (_stateLock)
                {
                    wasInside = _vrPointerInside;
                    _vrPointerInside = inside;
                    _vrPointerUpdatedUtc = DateTime.UtcNow;
                }
                _watcher.SetVrPointerInside(inside);
                if (inside)
                {
                    if (!_exportBusy) _overlay.HideOverlay();
                }
                // On fresh entry into VR window, immediately re-verify live PC selection so cleared selections never pop up!
                if (inside && !wasInside)
                {
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        var liveSel = _watcher.QueryActivePcSelection();
                        SyncPcSelection(liveSel, true);
                    });
                }
                HttpBridgeServer.WriteJson(stream, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }

            if (req.Method == "POST" && path == "/api/pc/drag-complete")
            {
                var body = req.ReadJsonBody();
                string dragId = SimpleJson.GetString(body, "dragId", "");
                bool done = SimpleJson.GetBool(body, "done", false);
                int okCount = SimpleJson.GetInt(body, "okCount", 0);
                string targetLabel = SimpleJson.GetString(body, "targetLabel", "头显目录");

                if (done)
                {
                    int finalCount = okCount;
                    lock (_stateLock)
                    {
                        PcDragSession drag;
                        if (finalCount <= 0 && _pcDrags.TryGetValue(dragId, out drag)) finalCount = drag.Files.Count;
                        if (finalCount <= 0) finalCount = 1;
                        if (_activePcDrag != null && (string.IsNullOrEmpty(dragId) || _activePcDrag.DragId == dragId))
                            _activePcDrag = null;
                        // Suppress re-prompting the same selection after successful import
                        if (!string.IsNullOrEmpty(_currentSelectionKey))
                            _dismissedSelectionKey = _currentSelectionKey;
                    }
                    _lastEventSummary = string.Format("已导入 {0} 个文件到头显「{1}」", finalCount, targetLabel);
                    Log(_lastEventSummary);
                    _overlay.ShowDragOverlay(
                        string.Format("已导入 {0} 个文件到头显", finalCount),
                        targetLabel,
                        "success",
                        finalCount,
                        "",
                        2000
                    );
                    EmitStatus();
                }

                HttpBridgeServer.WriteJson(stream, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }

            if (req.Method == "POST" && path == "/api/pc/drag-cancel")
            {
                var body = req.ReadJsonBody();
                string dragId = SimpleJson.GetString(body, "dragId", "");
                lock (_stateLock)
                {
                    if (_activePcDrag != null && (string.IsNullOrEmpty(dragId) || _activePcDrag.DragId == dragId))
                    {
                        _activePcDrag = null;
                    }
                    // Remember right-click dismissal for this exact selection so moving cursor around won't nag the user
                    if (!string.IsNullOrEmpty(_currentSelectionKey))
                    {
                        _dismissedSelectionKey = _currentSelectionKey;
                    }
                }
                HttpBridgeServer.WriteJson(stream, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }

            if (req.Method == "POST" && (path == "/api/vr/selection" || path == "/api/vr/drag-start"))
            {
                var body = req.ReadJsonBody();
                long seq = SimpleJson.GetLong(body, "seq", 0);
                lock (_stateLock)
                {
                    if (seq > 0 && seq < _lastVrSelectionSeq)
                    {
                        HttpBridgeServer.WriteJson(stream, 200, new Dictionary<string, object> { { "ok", true }, { "stale", true } });
                        return;
                    }
                    if (seq > _lastVrSelectionSeq) _lastVrSelectionSeq = seq;
                }
                var rawFiles = SimpleJson.GetList(body, "files");
                var files = new List<VrFileEntry>();
                var pathKeys = new List<string>();
                for (int i = 0; i < rawFiles.Count; i++)
                {
                    var item = rawFiles[i] as Dictionary<string, object>;
                    if (item == null) continue;
                    string fp = SimpleJson.GetString(item, "path", "");
                    string fn = SimpleJson.GetString(item, "name", "");
                    if (string.IsNullOrEmpty(fp) || string.IsNullOrEmpty(fn)) continue;
                    files.Add(new VrFileEntry
                    {
                        Path = fp,
                        Name = fn,
                        RelativePath = SimpleJson.GetString(item, "relativePath", fn),
                        Bytes = SimpleJson.GetLong(item, "bytes", 0)
                    });
                    pathKeys.Add(fp);
                }
                var rawDirsList = SimpleJson.GetList(body, "dirs");
                var relDirs = new List<string>();
                for (int i = 0; i < rawDirsList.Count; i++)
                {
                    string d = rawDirsList[i] as string;
                    if (!string.IsNullOrEmpty(d)) relDirs.Add(d);
                }
                if (files.Count == 0 && relDirs.Count == 0)
                {
                    ClearVrSelection(true, true);
                    HttpBridgeServer.WriteJson(stream, 200, new Dictionary<string, object> { { "ok", true }, { "cleared", true } });
                    return;
                }

                string vrHost = SimpleJson.GetString(body, "vrHost", "");
                if (string.IsNullOrEmpty(vrHost))
                {
                    if (NetworkHelper.IsLanIpv4(req.RemoteIp)) vrHost = req.RemoteIp;
                    else
                    {
                        lock (_stateLock)
                        {
                            vrHost = (_lastProbe != null && _lastProbe.HeadsetIps.Count > 0) ? _lastProbe.HeadsetIps[0] : "127.0.0.1";
                        }
                    }
                }
                int vrPort = SimpleJson.GetInt(body, "vrPort", _config.VrPort);
                string vrToken = SimpleJson.GetString(body, "vrToken", "");
                string dragId = SimpleJson.GetString(body, "dragId", Guid.NewGuid().ToString("D"));
                string selKey = SimpleJson.GetString(body, "selectionKey", "");
                if (string.IsNullOrEmpty(selKey)) selKey = ComputeSelectionKey(pathKeys);

                bool alreadyDismissed;
                bool pointerCurrentlyInside;
                lock (_stateLock)
                {
                    alreadyDismissed = !string.IsNullOrEmpty(selKey) && string.Equals(selKey, _dismissedVrSelectionKey, StringComparison.OrdinalIgnoreCase);
                    pointerCurrentlyInside = _vrPointerInside;
                }
                if (alreadyDismissed)
                {
                    HttpBridgeServer.WriteJson(stream, 200, new Dictionary<string, object> { { "ok", true }, { "dismissed", true } });
                    return;
                }

                string title = files.Count == 1
                    ? files[0].Name
                    : (files.Count > 0
                        ? string.Format("{0} 个头显文件", files.Count)
                        : string.Format("{0} 个头显文件夹", relDirs.Count));
                var session = new VrDragSession
                {
                    DragId = dragId,
                    SelectionKey = selKey,
                    Files = files,
                    RelativeDirs = relDirs,
                    VrHost = vrHost,
                    VrPort = vrPort,
                    VrToken = vrToken,
                    CreatedAtUtc = DateTime.UtcNow,
                    ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10)
                };

                lock (_stateLock)
                {
                    _activeVrSelection = session;
                    _lastVrHoverSubtitle = "移到桌面或文件夹左键发送 · 右键/ESC 取消";
                }
                _watcher.SetVrSelectionActive(true);
                Log(string.Format("检测到头显选中 {0} 项（移到电脑桌面或文件夹左键发送，右键/ESC 取消）", files.Count > 0 ? files.Count : relDirs.Count));

                if (!pointerCurrentlyInside && !_exportBusy)
                {
                    _overlay.ShowDragOverlay(title, _lastVrHoverSubtitle, "info", Math.Max(files.Count, relDirs.Count), "", 0);
                }

                if (files.Count > 0 && NetworkHelper.IsThumbableVrFile(files[0].Name))
                {
                    string firstPath = files[0].Path;
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        string b64 = VrHttpClient.FetchThumbBase64(vrHost, vrPort, vrToken, firstPath);
                        if (!string.IsNullOrEmpty(b64))
                        {
                            bool stillActive;
                            bool shouldUpdateOverlay;
                            string sub;
                            lock (_stateLock)
                            {
                                stillActive = _activeVrSelection != null && _activeVrSelection.DragId == dragId;
                                if (stillActive) _activeVrSelection.ThumbBase64 = b64;
                                shouldUpdateOverlay = stillActive && !_vrPointerInside && !_exportBusy;
                                sub = _lastVrHoverSubtitle;
                            }
                            if (shouldUpdateOverlay)
                            {
                                _overlay.UpdateDragThumb(title, sub, files.Count, b64);
                            }
                        }
                    });
                }

                HttpBridgeServer.WriteJson(stream, 200, new Dictionary<string, object> { { "ok", true }, { "dragId", dragId } });
                return;
            }

            if (req.Method == "POST" && path == "/api/vr/drag-release")
            {
                HttpBridgeServer.WriteJson(stream, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }

            if (req.Method == "POST" && path == "/api/vr/drag-cancel")
            {
                ClearVrSelection(true, true);
                HttpBridgeServer.WriteJson(stream, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }

            if (req.Method == "POST" && path == "/api/vr/export-cancel")
            {
                CancelActiveExport();
                HttpBridgeServer.WriteJson(stream, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }

            HttpBridgeServer.WriteJson(stream, 404, new Dictionary<string, object> { { "error", "not found" } });
        }

        public void OnSseClientCountChanged(int count)
        {
            if (count <= 0)
            {
                lock (_stateLock) { _lastVrSelectionSeq = 0; }
                ClearVrSelection(true, true);
            }
            _lastEventSummary = count > 0
                ? string.Format("已联动 {0} 台头显 · 选中文件移标左键即互通", count)
                : (_active ? "已激活 · 等待头显打开空间文件 App" : "休眠待命中");
            Log(_lastEventSummary);
            EmitStatus();
        }

        public string BuildInitialSseEvents()
        {
            var sb = new StringBuilder();
            sb.Append("event: hello\ndata: ");
            sb.Append(SimpleJson.Serialize(new Dictionary<string, object>
            {
                { "hostName", Environment.MachineName },
                { "connected", true },
                { "protocolVersion", 2 }
            }));
            sb.Append("\n\n");

            PcDragSession activeDrag;
            lock (_stateLock) { activeDrag = _activePcDrag; }
            if (activeDrag != null && DateTime.UtcNow < activeDrag.ExpiresAtUtc)
            {
                sb.Append("event: pc-drag-active\ndata: ");
                sb.Append(SimpleJson.Serialize(BuildPcDragPayload(activeDrag, ExtractRawDirs(activeDrag.RawPaths))));
                sb.Append("\n\n");
            }
            return sb.ToString();
        }

        private void BroadcastSse(string eventName, object payload)
        {
            var srv = _httpServer;
            if (srv != null) srv.BroadcastSse(eventName, payload);
        }

        private PcFileEntry FindPcDragFile(string dragId, int index)
        {
            lock (_stateLock)
            {
                PcDragSession drag;
                if (!_pcDrags.TryGetValue(dragId ?? "", out drag))
                {
                    if (_activePcDrag != null && _activePcDrag.DragId == dragId) drag = _activePcDrag;
                }
                if (drag == null || index < 0 || index >= drag.Files.Count) return null;
                return drag.Files[index];
            }
        }

        private void RememberPcDragLocked(PcDragSession session)
        {
            DateTime cutoff = DateTime.UtcNow.AddMinutes(-10);
            for (int i = _pcDragOrder.Count - 1; i >= 0; i--)
            {
                string id = _pcDragOrder[i];
                PcDragSession s;
                if (!_pcDrags.TryGetValue(id, out s) || s.CreatedAtUtc < cutoff)
                {
                    _pcDrags.Remove(id);
                    _pcDragOrder.RemoveAt(i);
                }
            }
            while (_pcDragOrder.Count >= 30)
            {
                string oldest = _pcDragOrder[0];
                _pcDragOrder.RemoveAt(0);
                _pcDrags.Remove(oldest);
            }
            _pcDrags[session.DragId] = session;
            _pcDragOrder.Add(session.DragId);
        }

        private static List<object> ExtractRawDirs(List<string> rawPaths)
        {
            var rawDirs = new List<object>();
            if (rawPaths == null) return rawDirs;
            var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < rawPaths.Count; i++)
            {
                string rp = rawPaths[i];
                if (string.IsNullOrEmpty(rp)) continue;
                try
                {
                    string dirPath = Directory.Exists(rp) ? rp : Path.GetDirectoryName(rp);
                    if (string.IsNullOrEmpty(dirPath) || !Directory.Exists(dirPath)) continue;
                    dirPath = dirPath.TrimEnd('\\');
                    if (dirPath.Length == 2 && dirPath[1] == ':') dirPath += "\\";
                    if (!seenDirs.Add(dirPath)) continue;
                    string label = Path.GetFileName(dirPath.TrimEnd('\\'));
                    if (string.IsNullOrEmpty(label)) label = dirPath;
                    rawDirs.Add(new Dictionary<string, object>
                    {
                        { "path", dirPath },
                        { "name", label }
                    });
                }
                catch { }
            }
            return rawDirs;
        }

        private static Dictionary<string, object> BuildPcDragPayload(PcDragSession session, List<object> rawDirs)
        {
            var list = new List<object>(session.Files.Count);
            for (int i = 0; i < session.Files.Count; i++) list.Add(session.Files[i].ToProtocolDict());

            var dirList = new List<object>(session.RelativeDirs != null ? session.RelativeDirs.Count : 0);
            if (session.RelativeDirs != null)
            {
                for (int i = 0; i < session.RelativeDirs.Count; i++) dirList.Add(session.RelativeDirs[i]);
            }

            return new Dictionary<string, object>
            {
                { "dragId", session.DragId },
                { "edgeHit", session.EdgeHit },
                { "totalBytes", session.TotalBytes },
                { "folderCount", session.FolderCount },
                { "files", list },
                { "relativeDirs", dirList },
                { "rawDirs", rawDirs ?? new List<object>() }
            };
        }

        private static bool SameStringList(List<string> a, List<string> b)
        {
            if (a == null || b == null || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }

        private static string GenerateTokenHex(int byteLen)
        {
            byte[] buf = new byte[byteLen];
            using (var rng = new RNGCryptoServiceProvider()) { rng.GetBytes(buf); }
            var sb = new StringBuilder(byteLen * 2);
            for (int i = 0; i < buf.Length; i++) sb.Append(buf[i].ToString("x2"));
            return sb.ToString();
        }

        public BridgeStatusSnapshot GetSnapshot()
        {
            var snap = new BridgeStatusSnapshot
            {
                Active = _active,
                ExportBusy = _exportBusy,
                SseClientCount = _httpServer != null ? _httpServer.SseClientCount : 0,
                PcPort = _config.PcPort,
                UdpPort = _config.UdpDiscoveryPort,
                LastEventSummary = _lastEventSummary
            };
            lock (_stateLock)
            {
                snap.PicoConnected = _lastProbe != null && _lastProbe.Connected;
                snap.UdpPeerOnline = _udpPeers.Count > 0;
                snap.PeerDeviceName = _peerDeviceName;
                foreach (var kv in _udpPeers)
                {
                    if (!snap.HeadsetIps.Contains(kv.Key)) snap.HeadsetIps.Add(kv.Key);
                }
                if (_lastProbe != null)
                {
                    for (int i = 0; i < _lastProbe.HeadsetIps.Count; i++)
                    {
                        if (!snap.HeadsetIps.Contains(_lastProbe.HeadsetIps[i]))
                            snap.HeadsetIps.Add(_lastProbe.HeadsetIps[i]);
                    }
                }
            }
            string preferred = snap.HeadsetIps.Count > 0 ? snap.HeadsetIps[0] : "";
            snap.LocalLanIps = NetworkHelper.ListLocalLanIps(_config.IgnoredNicKeywords, preferred);
            return snap;
        }

        private void EmitStatus()
        {
            var handler = StatusChanged;
            if (handler != null) handler(GetSnapshot());
        }

        private void Log(string message)
        {
            var handler = LogAppended;
            if (handler != null)
            {
                handler(string.Format("[{0}] {1}", DateTime.Now.ToString("HH:mm:ss"), message));
            }
        }

        private string IssuePairChallenge()
        {
            string ch = GenerateTokenHex(16);
            DateTime now = DateTime.UtcNow;
            lock (_pairLock)
            {
                var expired = new List<string>();
                foreach (var kv in _pairChallenges)
                {
                    if ((now - kv.Value).TotalSeconds > 45) expired.Add(kv.Key);
                }
                for (int i = 0; i < expired.Count; i++) _pairChallenges.Remove(expired[i]);
                if (_pairChallenges.Count >= 32) _pairChallenges.Clear();
                _pairChallenges[ch] = now;
            }
            return ch;
        }

        private bool ConsumePairChallenge(string challenge)
        {
            if (string.IsNullOrEmpty(challenge)) return false;
            DateTime issuedAt;
            if (!_pairChallenges.TryGetValue(challenge, out issuedAt)) return false;
            _pairChallenges.Remove(challenge);
            return (DateTime.UtcNow - issuedAt).TotalSeconds <= 45;
        }

        private static string ComputeHmacSha256Hex(string secret, string message)
        {
            try
            {
                byte[] key = Encoding.UTF8.GetBytes(secret ?? "");
                byte[] msg = Encoding.UTF8.GetBytes(message ?? "");
                using (var hmac = new HMACSHA256(key))
                {
                    byte[] raw = hmac.ComputeHash(msg);
                    var sb = new StringBuilder(raw.Length * 2);
                    for (int i = 0; i < raw.Length; i++) sb.Append(raw[i].ToString("x2"));
                    return sb.ToString();
                }
            }
            catch
            {
                return "";
            }
        }

        private static bool ConstantTimeEquals(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        public void Dispose()
        {
            _closed = true;
            if (_probeTimer != null) try { _probeTimer.Dispose(); } catch { }
            _probeTimer = null;
            if (_udpDiscovery != null) try { _udpDiscovery.Dispose(); } catch { }
            _udpDiscovery = null;
            Deactivate();
        }
    }
}
