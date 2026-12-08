using System;
using System.Collections.Generic;

namespace PicoSpatialFileLink.Core
{
    public sealed class PcFileEntry
    {
        public int Index { get; set; }
        public string FullPath { get; set; }
        public string Name { get; set; }
        public string RelativePath { get; set; }
        public long Bytes { get; set; }
        public string Mime { get; set; }
        public bool HasThumb { get; set; }

        public Dictionary<string, object> ToProtocolDict()
        {
            return new Dictionary<string, object>
            {
                { "index", Index },
                { "name", Name ?? "" },
                { "relativePath", RelativePath ?? (Name ?? "") },
                { "bytes", Bytes },
                { "mime", Mime ?? "application/octet-stream" },
                { "hasThumb", HasThumb }
            };
        }
    }

    public sealed class PcDragSession
    {
        public long GestureId { get; set; }
        public string DragId { get; set; }
        public List<string> RawPaths { get; set; }
        public List<PcFileEntry> Files { get; set; }
        public List<string> RelativeDirs { get; set; }
        public int FolderCount { get; set; }
        public long TotalBytes { get; set; }
        public bool EdgeHit { get; set; }
        public bool WindowsDragCancelled { get; set; }
        public bool OleDropAccepted { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public DateTime ExpiresAtUtc { get; set; }

        public PcDragSession()
        {
            RawPaths = new List<string>();
            Files = new List<PcFileEntry>();
            RelativeDirs = new List<string>();
        }
    }

    public sealed class VrFileEntry
    {
        public string Path { get; set; }
        public string Name { get; set; }
        public string RelativePath { get; set; }
        public long Bytes { get; set; }
    }

    public sealed class VrDragSession
    {
        public string DragId { get; set; }
        public string SelectionKey { get; set; }
        public List<VrFileEntry> Files { get; set; }
        public List<string> RelativeDirs { get; set; }
        public string VrHost { get; set; }
        public int VrPort { get; set; }
        public string VrToken { get; set; }
        public string ThumbBase64 { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public DateTime ExpiresAtUtc { get; set; }
        public volatile bool Exporting;

        public VrDragSession()
        {
            SelectionKey = "";
            Files = new List<VrFileEntry>();
            RelativeDirs = new List<string>();
            ThumbBase64 = "";
        }
    }

    public sealed class DropTargetInfo
    {
        public string Kind { get; set; }
        public string Path { get; set; }
        public string Label { get; set; }
        public IntPtr WindowHwnd { get; set; }
        public IntPtr RootHwnd { get; set; }
        public int DropX { get; set; }
        public int DropY { get; set; }
        public string ProcessName { get; set; }
        public string WindowTitle { get; set; }
        public uint TargetPid { get; set; }
        public int WinLeft { get; set; }
        public int WinTop { get; set; }
        public int WinRight { get; set; }
        public int WinBottom { get; set; }

        public DropTargetInfo()
        {
            Kind = "other";
            Path = "";
            Label = "桌面";
            ProcessName = "";
            WindowTitle = "";
        }
    }

    public sealed class AppDropResult
    {
        public bool Delivered { get; set; }
        public string Method { get; set; }
        public string Detail { get; set; }

        public AppDropResult()
        {
            Method = "none";
            Detail = "";
        }
    }

    public sealed class PicoProbeResult
    {
        public bool Connected { get; set; }
        public bool HasClient { get; set; }
        public bool HasStreamingService { get; set; }
        public bool HasStreamingHost { get; set; }
        public bool HasRemoteControl { get; set; }
        public List<string> HeadsetIps { get; set; }
        public List<string> PcIps { get; set; }
        public string DesktopPath { get; set; }

        public PicoProbeResult()
        {
            HeadsetIps = new List<string>();
            PcIps = new List<string>();
            DesktopPath = "";
        }
    }

    public sealed class EnvironmentStatus
    {
        public bool AutostartEnabled { get; set; }
        public bool FirewallConfigured { get; set; }
        public bool HasPublicNetwork { get; set; }
        public string NetworkSummary { get; set; }
        public List<string> LocalLanIps { get; set; }
        public string PicoExePath { get; set; }

        public EnvironmentStatus()
        {
            NetworkSummary = "未知";
            LocalLanIps = new List<string>();
            PicoExePath = "";
        }
    }

    public sealed class BridgeStatusSnapshot
    {
        public bool Active { get; set; }
        public bool PicoConnected { get; set; }
        public bool UdpPeerOnline { get; set; }
        public string PeerDeviceName { get; set; }
        public List<string> HeadsetIps { get; set; }
        public List<string> LocalLanIps { get; set; }
        public int SseClientCount { get; set; }
        public bool ExportBusy { get; set; }
        public int PcPort { get; set; }
        public int UdpPort { get; set; }
        public string LastEventSummary { get; set; }

        public BridgeStatusSnapshot()
        {
            PeerDeviceName = "";
            HeadsetIps = new List<string>();
            LocalLanIps = new List<string>();
            LastEventSummary = "休眠待命中";
        }
    }

    public interface IOverlayPresenter
    {
        void ShowDragOverlay(string title, string subtitle, string tone, int count, string thumbBase64, int autoHideMs);
        void UpdateDragThumb(string title, string subtitle, int count, string thumbBase64);
        void HideOverlay();
    }

    public interface IDragWatcherController
    {
        void SetActive(bool active);
        void SetVrSelectionActive(bool active);
        void SetVrPointerInside(bool inside);
        void NotifyShellDir(string dirPath);
        List<string> QueryActivePcSelection();
        List<string> QueryActivePcDirs();
    }
}
