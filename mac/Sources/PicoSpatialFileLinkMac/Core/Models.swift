import Foundation

public struct PcFileEntry {
    public var index: Int
    public var fullPath: String
    public var name: String
    public var relativePath: String
    public var bytes: Int64
    public var mime: String
    public var hasThumb: Bool

    public func toProtocolDict() -> [String: Any] {
        return [
            "index": index,
            "name": name,
            "relativePath": relativePath.isEmpty ? name : relativePath,
            "bytes": bytes,
            "mime": mime.isEmpty ? "application/octet-stream" : mime,
            "hasThumb": hasThumb
        ]
    }
}

public final class PcDragSession {
    public var dragId: String
    public var rawPaths: [String]
    public var files: [PcFileEntry]
    public var relativeDirs: [String]
    public var totalBytes: Int64
    public var createdAt: Date
    public var expiresAt: Date

    public init(
        dragId: String,
        rawPaths: [String],
        files: [PcFileEntry],
        relativeDirs: [String] = [],
        totalBytes: Int64,
        ttlSeconds: TimeInterval = 20
    ) {
        self.dragId = dragId
        self.rawPaths = rawPaths
        self.files = files
        self.relativeDirs = relativeDirs
        self.totalBytes = totalBytes
        let now = Date()
        self.createdAt = now
        self.expiresAt = now.addingTimeInterval(ttlSeconds)
    }
}

public struct VrFileEntry {
    public var path: String
    public var name: String
    public var relativePath: String
    public var bytes: Int64
}

public final class VrDragSession {
    public var dragId: String
    public var selectionKey: String
    public var files: [VrFileEntry]
    public var relativeDirs: [String]
    public var vrHost: String
    public var vrPort: Int
    public var vrToken: String
    public var thumbBase64: String
    public var createdAt: Date
    public var expiresAt: Date
    public var exporting: Bool = false

    public init(
        dragId: String,
        selectionKey: String,
        files: [VrFileEntry],
        relativeDirs: [String],
        vrHost: String,
        vrPort: Int,
        vrToken: String
    ) {
        self.dragId = dragId
        self.selectionKey = selectionKey
        self.files = files
        self.relativeDirs = relativeDirs
        self.vrHost = vrHost
        self.vrPort = vrPort
        self.vrToken = vrToken
        self.thumbBase64 = ""
        let now = Date()
        self.createdAt = now
        self.expiresAt = now.addingTimeInterval(600)
    }
}

public struct DropTargetInfo {
    /// "desktop" | "explorer" | "explorer-virtual" | "ignore"
    public var kind: String
    public var path: String
    public var label: String

    public init(kind: String = "ignore", path: String = "", label: String = "") {
        self.kind = kind
        self.path = path
        self.label = label
    }
}

public struct BridgeStatusSnapshot {
    public var active: Bool = false
    public var sseClientCount: Int = 0
    public var udpPeerOnline: Bool = false
    public var picoConnectRunning: Bool = false
    public var peerDeviceName: String = ""
    public var headsetIps: [String] = []
    public var localLanIps: [String] = []
    public var activePcPort: Int = 19765
    public var lastEventSummary: String = "休眠待命中"
}

public protocol OverlayPresenting: AnyObject {
    func showDragOverlay(title: String, subtitle: String, tone: String, count: Int, thumbBase64: String?, autoHideMs: Int)
    func updateDragThumb(title: String, subtitle: String, count: Int, thumbBase64: String)
    func hideOverlay()
}

public protocol SelectionWatching: AnyObject {
    var onPcSelectionChanged: (([String]) -> Void)? { get set }
    var onVrSelectionHoverChanged: ((DropTargetInfo?) -> Void)? { get set }
    var onVrSelectionConfirmRequested: ((DropTargetInfo) -> Void)? { get set }
    var onVrSelectionCancelRequested: (() -> Void)? { get set }
    var onVrPointerLeftDetected: (() -> Void)? { get set }

    func setActive(_ active: Bool)
    func setVrSelectionActive(_ active: Bool)
    func setVrPointerInside(_ inside: Bool)
    func notifyDirectoryChanged(_ dirPath: String)
    func queryActivePcSelection() -> [String]
}
