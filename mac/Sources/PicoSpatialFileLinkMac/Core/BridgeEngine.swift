import Foundation
import CryptoKit
import Security

public final class BridgeEngine: HttpBridgeRequestHandling {
    public var onStatusChanged: ((BridgeStatusSnapshot) -> Void)?
    public var onLogAppended: ((String) -> Void)?
    public var onOpenSettingsRequested: (() -> Void)?
    public var authorizeDeviceCallback: ((String, String, String) -> Bool)?

    private let probeIntervalSec: TimeInterval = 4.0
    private let helloIntervalSec: TimeInterval = 2.5
    private let pcDragTtlSec: TimeInterval = 20.0
    private let udpPeerTtlSec: TimeInterval = 14.0

    private let config: AppConfig
    private let watcher: SelectionWatching
    private let overlay: OverlayPresenting
    private let forceAlwaysActive: Bool
    private let enableTestRoutes: Bool

    private let stateLock = NSLock()
    private let pairLock = NSLock()
    private let bgQueue = DispatchQueue(label: "io.github.picospatiallink.engine.bg", qos: .userInitiated, attributes: .concurrent)

    private var pcDrags: [String: PcDragSession] = [:]
    private var pcDragOrder: [String] = []
    private var udpPeers: [String: Date] = [:]
    private var udpPeerPorts: [String: Int] = [:]
    private var pairChallenges: [String: Date] = [:]
    private var recentlyApprovedAt: [String: Date] = [:]

    private var httpServer: HttpBridgeServer?
    private var udpDiscovery: UdpDiscovery?
    private var probeTimer: DispatchSourceTimer?
    private var helloTimer: DispatchSourceTimer?

    private var closed = false
    private var active = false
    private var probing = false
    private var exportBusy = false
    private var exportCancelRequested = false
    private weak var activeExportTask: URLSessionDataTask?

    private var missCount = 0
    private var activePcPort: Int = 19765
    private var sessionToken: String = ""
    private var peerDeviceName: String = ""
    private var lastEventSummary: String = "休眠待命中"
    private var picoConnectRunning = false

    private var activePcDrag: PcDragSession?
    private var activeVrSelection: VrDragSession?
    private var vrPointerInside = false
    private var currentSelectionKey: String = ""
    private var dismissedSelectionKey: String = ""
    private var dismissedVrSelectionKey: String = ""
    private var lastVrSelectionSeq: Int64 = 0
    private var lastVrHoverSubtitle: String = "移到桌面或 Finder 文件夹左键发送 · 右键/ESC 取消"

    public var currentPort: Int {
        stateLock.lock()
        defer { stateLock.unlock() }
        return activePcPort
    }

    public init(
        config: AppConfig,
        watcher: SelectionWatching,
        overlay: OverlayPresenting,
        forceAlwaysActive: Bool = false,
        enableTestRoutes: Bool = false
    ) {
        self.config = config
        self.watcher = watcher
        self.overlay = overlay
        self.forceAlwaysActive = forceAlwaysActive
        self.enableTestRoutes = enableTestRoutes
        self.activePcPort = config.pcPort
    }

    public func start() {
        stateLock.lock()
        if closed {
            stateLock.unlock()
            return
        }
        stateLock.unlock()

        if config.enableUdpDiscovery {
            let udp = UdpDiscovery(port: config.udpDiscoveryPort)
            udp.onPeerDiscovered = { [weak self] ip, port, name in
                self?.onUdpPeerDiscovered(remoteIp: ip, vrPort: port, deviceName: name)
            }
            if udp.start() {
                self.udpDiscovery = udp
                log("UDP 自动发现已就绪（端口 \(config.udpDiscoveryPort)），等待头显唤醒")
            } else {
                log("警告：UDP 端口 \(config.udpDiscoveryPort) 监听失败，仅保留手动连接与进程探测")
            }
        }

        if forceAlwaysActive {
            activate()
        }

        let timer = DispatchSource.makeTimerSource(queue: bgQueue)
        timer.schedule(deadline: .now() + 0.25, repeating: probeIntervalSec)
        timer.setEventHandler { [weak self] in
            self?.runProbe()
        }
        self.probeTimer = timer
        timer.resume()
        emitStatus()
    }

    public func stop() {
        stateLock.lock()
        closed = true
        let pt = probeTimer
        probeTimer = nil
        let ud = udpDiscovery
        udpDiscovery = nil
        stateLock.unlock()

        pt?.cancel()
        ud?.stop()
        deactivate()
    }

    public func forceProbeNow() {
        bgQueue.async { [weak self] in
            guard let self = self else { return }
            self.stateLock.lock()
            let isAct = self.active
            self.stateLock.unlock()
            if !isAct {
                self.log("手动唤醒跨屏桥接，等待头显握手…")
                self.activate()
            } else {
                self.sendHelloToHeadsets()
                self.emitStatus()
            }
        }
    }

    public func revokeAllTrustedDevices() {
        config.clearTrustedDevices()
        pairLock.lock()
        recentlyApprovedAt.removeAll()
        pairChallenges.removeAll()
        pairLock.unlock()

        stateLock.lock()
        sessionToken = active ? Self.generateTokenHex(byteCount: 16) : ""
        peerDeviceName = ""
        activePcDrag = nil
        pcDrags.removeAll()
        pcDragOrder.removeAll()
        activeVrSelection = nil
        dismissedVrSelectionKey = ""
        lastVrSelectionSeq = 0
        let srv = httpServer
        lastEventSummary = "已清除信任设备，等待重新授权"
        stateLock.unlock()

        watcher.setVrSelectionActive(false)
        overlay.hideOverlay()
        srv?.disconnectAllSseClients()
        log("已清除所有已信任头显，并立即撤销现有令牌与连接")
        emitStatus()
    }

    private func onUdpPeerDiscovered(remoteIp: String, vrPort: Int, deviceName: String) {
        stateLock.lock()
        if closed {
            stateLock.unlock()
            return
        }
        let wasActive = active
        udpPeers[remoteIp] = Date()
        udpPeerPorts[remoteIp] = vrPort > 0 ? vrPort : config.vrPort
        if !deviceName.isEmpty { peerDeviceName = deviceName }
        missCount = 0
        stateLock.unlock()

        if !wasActive {
            log("通过局域网 UDP 发现头显 \(deviceName) (\(remoteIp):\(vrPort))，自动唤醒桥接")
            activate()
        } else {
            emitStatus()
        }
    }

    private func runProbe() {
        stateLock.lock()
        if closed || probing {
            stateLock.unlock()
            return
        }
        probing = true
        stateLock.unlock()

        defer {
            stateLock.lock()
            probing = false
            stateLock.unlock()
        }

        let hasUdpPeer = pruneAndCheckUdpPeers()
        let picoRunning = SystemSetup.isPicoConnectRunning()
        stateLock.lock()
        picoConnectRunning = picoRunning
        let hasSse = (httpServer?.sseClientCount ?? 0) > 0
        let isActiveNow = active
        let busy = exportBusy
        stateLock.unlock()

        let shouldBeActive = forceAlwaysActive || hasUdpPeer || picoRunning || hasSse
        if shouldBeActive {
            stateLock.lock()
            missCount = 0
            stateLock.unlock()
            if !isActiveNow {
                log(hasUdpPeer ? "检测到头显局域网广播，自动激活跨屏桥接" : "检测到 PICO 互联正在运行，自动激活跨屏桥接")
                activate()
            } else {
                emitStatus()
            }
        } else {
            stateLock.lock()
            missCount += 1
            let shouldSleep = active && missCount >= 3 && !busy
            stateLock.unlock()
            if shouldSleep {
                log("头显已断开，桥接自动进入低功耗休眠")
                deactivate()
            } else {
                emitStatus()
            }
        }
    }

    private func pruneAndCheckUdpPeers() -> Bool {
        stateLock.lock()
        defer { stateLock.unlock() }
        let now = Date()
        let expired = udpPeers.compactMap { (k, v) -> String? in
            now.timeIntervalSince(v) > udpPeerTtlSec ? k : nil
        }
        for k in expired {
            udpPeers.removeValue(forKey: k)
            udpPeerPorts.removeValue(forKey: k)
        }
        return !udpPeers.isEmpty
    }

    private func activate() {
        stateLock.lock()
        if active || closed {
            stateLock.unlock()
            return
        }
        sessionToken = Self.generateTokenHex(byteCount: 16)
        var boundSrv: HttpBridgeServer?
        var boundPort = config.pcPort
        for offset in 0...10 {
            let candidate = config.pcPort + offset
            if candidate > 65535 { break }
            let srv = HttpBridgeServer(port: candidate, handler: self)
            if srv.start() {
                boundSrv = srv
                boundPort = candidate
                break
            }
        }
        guard let srv = boundSrv else {
            httpServer = nil
            sessionToken = ""
            lastEventSummary = "TCP 端口 \(config.pcPort)-\(min(65535, config.pcPort + 10)) 均被占用"
            stateLock.unlock()
            log(lastEventSummary)
            emitStatus()
            return
        }
        httpServer = srv
        activePcPort = boundPort
        active = true
        lastEventSummary = "已激活 · 等待头显握手"
        stateLock.unlock()

        if boundPort != config.pcPort {
            log("默认端口 \(config.pcPort) 已被占用，已自动切换至端口 \(boundPort)")
        }

        watcher.setActive(true)
        sendHelloToHeadsets()

        let ht = DispatchSource.makeTimerSource(queue: bgQueue)
        ht.schedule(deadline: .now() + helloIntervalSec, repeating: helloIntervalSec)
        ht.setEventHandler { [weak self] in
            self?.sendHelloToHeadsets()
        }
        stateLock.lock()
        helloTimer?.cancel()
        helloTimer = ht
        stateLock.unlock()
        ht.resume()
        emitStatus()
    }

    private func deactivate() {
        stateLock.lock()
        if !active {
            stateLock.unlock()
            return
        }
        active = false
        let ht = helloTimer
        helloTimer = nil
        let srv = httpServer
        httpServer = nil
        activePcDrag = nil
        pcDrags.removeAll()
        pcDragOrder.removeAll()
        activeVrSelection = nil
        dismissedVrSelectionKey = ""
        lastVrSelectionSeq = 0
        vrPointerInside = false
        sessionToken = ""
        lastEventSummary = "休眠待命中"
        stateLock.unlock()

        ht?.cancel()
        srv?.stop()
        watcher.setVrSelectionActive(false)
        watcher.setVrPointerInside(false)
        watcher.setActive(false)
        overlay.hideOverlay()
        emitStatus()
    }

    private func sendHelloToHeadsets() {
        stateLock.lock()
        guard active && !closed else {
            stateLock.unlock()
            return
        }
        var targets: [String: Int] = [:]
        var preferredPeer = ""
        for (ip, _) in udpPeers {
            targets[ip] = udpPeerPorts[ip] ?? config.vrPort
            if preferredPeer.isEmpty { preferredPeer = ip }
        }
        if targets["127.0.0.1"] == nil {
            targets["127.0.0.1"] = config.vrPort
        }
        let advertisedPort = activePcPort > 0 ? activePcPort : config.pcPort
        let ignored = config.ignoredNicKeywords
        stateLock.unlock()

        var pcIps = NetworkHelper.listLocalLanIps(ignoredKeywords: ignored, preferredPeerIp: preferredPeer)
        if !pcIps.contains("127.0.0.1") { pcIps.append("127.0.0.1") }
        let hostName = Self.localHostName()

        for (ip, vrPort) in targets {
            VrHttpClient.sendHelloAsync(
                headsetIp: ip,
                vrPort: vrPort,
                pcIps: pcIps,
                pcPort: advertisedPort,
                hostName: hostName
            )
        }
    }

    // MARK: - Selection-Based Mac -> VR Sync

    private static func computeSelectionKey(_ rawPaths: [String]) -> String {
        guard !rawPaths.isEmpty else { return "" }
        return rawPaths.sorted { $0.localizedCaseInsensitiveCompare($1) == .orderedAscending }.joined(separator: "|")
    }

    public func onPcSelectionChanged(_ rawPaths: [String]) {
        stateLock.lock()
        let isAct = active
        stateLock.unlock()
        guard isAct else { return }
        syncPcSelection(rawPaths, fromVrPointerEnter: false)
    }

    private func syncPcSelection(_ rawPaths: [String], fromVrPointerEnter: Bool) {
        let fm = FileManager.default
        let fileOnlyPaths = rawPaths.filter { path in
            var isDir: ObjCBool = false
            return !path.isEmpty && fm.fileExists(atPath: path, isDirectory: &isDir) && !isDir.boolValue
        }
        let key = Self.computeSelectionKey(fileOnlyPaths)

        if key.isEmpty {
            var cancelledId: String?
            stateLock.lock()
            currentSelectionKey = ""
            dismissedSelectionKey = ""
            if let cur = activePcDrag {
                cancelledId = cur.dragId
                activePcDrag = nil
            }
            stateLock.unlock()
            if let cid = cancelledId {
                broadcastSse(eventName: "pc-drag-cancel", payload: ["dragId": cid])
            }
            return
        }

        stateLock.lock()
        let sameAsPrevious = (key == currentSelectionKey)
        currentSelectionKey = key
        if !sameAsPrevious {
            dismissedSelectionKey = ""
        } else if key == dismissedSelectionKey {
            stateLock.unlock()
            return
        }
        if sameAsPrevious, let existing = activePcDrag {
            if fromVrPointerEnter {
                stateLock.unlock()
                broadcastPcDragActive(existing)
                return
            }
            stateLock.unlock()
            return
        }
        stateLock.unlock()

        let dragId = UUID().uuidString.lowercased()
        var entries: [PcFileEntry] = []
        var totalBytes: Int64 = 0
        for (idx, path) in fileOnlyPaths.enumerated() {
            let name = (path as NSString).lastPathComponent
            let attrs = try? fm.attributesOfItem(atPath: path)
            let bytes = (attrs?[.size] as? NSNumber)?.int64Value ?? 0
            totalBytes += bytes
            entries.append(PcFileEntry(
                index: idx,
                fullPath: path,
                name: name,
                relativePath: name,
                bytes: bytes,
                mime: NetworkHelper.mimeOf(name),
                hasThumb: NetworkHelper.isThumbableImage(name)
            ))
        }
        guard !entries.isEmpty else { return }

        let session = PcDragSession(
            dragId: dragId,
            rawPaths: fileOnlyPaths,
            files: entries,
            relativeDirs: [],
            totalBytes: totalBytes,
            ttlSeconds: pcDragTtlSec
        )

        stateLock.lock()
        activePcDrag = session
        pcDrags[dragId] = session
        pcDragOrder.append(dragId)
        while pcDragOrder.count > 16 {
            let old = pcDragOrder.removeFirst()
            if activePcDrag?.dragId != old {
                pcDrags.removeValue(forKey: old)
            }
        }
        stateLock.unlock()

        log("检测到 Mac 端选中 \(entries.count) 个文件（移入头显左键导入 / 右键取消）")
        broadcastPcDragActive(session)
    }

    private func broadcastPcDragActive(_ session: PcDragSession) {
        let filesPayload = session.files.map { $0.toProtocolDict() }
        broadcastSse(eventName: "pc-drag-active", payload: [
            "dragId": session.dragId,
            "files": filesPayload,
            "dirs": session.relativeDirs,
            "totalBytes": session.totalBytes
        ])
    }

    // MARK: - Selection-Based VR -> Mac Transfer (Desktop & Finder Folders Only)

    public func onVrPointerLeftDetected() {
        stateLock.lock()
        vrPointerInside = false
        let sel = activeVrSelection
        let busy = exportBusy
        let sub = lastVrHoverSubtitle
        stateLock.unlock()

        guard let sel = sel, !sel.exporting, !busy else { return }
        let dirCount = sel.relativeDirs.count
        let title = sel.files.count == 1
            ? sel.files[0].name
            : (sel.files.count > 0 ? "\(sel.files.count) 个头显文件" : "\(dirCount) 个头显文件夹")
        overlay.showDragOverlay(
            title: title,
            subtitle: sub,
            tone: "info",
            count: max(sel.files.count, dirCount),
            thumbBase64: sel.thumbBase64,
            autoHideMs: 0
        )
    }

    public func onVrSelectionHoverChanged(_ target: DropTargetInfo?) {
        stateLock.lock()
        let sel = activeVrSelection
        let busy = exportBusy
        let inside = vrPointerInside
        stateLock.unlock()
        guard let sel = sel, !sel.exporting, !busy, !inside else { return }

        let dirCount = sel.relativeDirs.count
        let title = sel.files.count == 1
            ? sel.files[0].name
            : (sel.files.count > 0 ? "\(sel.files.count) 个头显文件" : "\(dirCount) 个头显文件夹")
        let sub: String
        let tone: String
        if let t = target, t.kind == "indeterminate", !t.label.isEmpty {
            sub = t.label
            tone = "error"
        } else if let t = target, t.kind != "ignore", !t.label.isEmpty {
            sub = "左键发送到「\(t.label)」 · 右键/ESC 取消"
            tone = "info"
        } else {
            sub = "移到桌面或 Finder 文件夹左键发送 · 右键/ESC 取消"
            tone = "info"
        }
        stateLock.lock()
        lastVrHoverSubtitle = sub
        stateLock.unlock()
        overlay.showDragOverlay(
            title: title,
            subtitle: sub,
            tone: tone,
            count: max(sel.files.count, dirCount),
            thumbBase64: sel.thumbBase64,
            autoHideMs: 0
        )
    }

    public func onVrSelectionConfirmRequested(_ target: DropTargetInfo) {
        guard target.kind != "ignore" else { return }
        if target.kind == "indeterminate" {
            let reason = target.label.isEmpty ? "无法确认目标访达窗口，已停止发送" : target.label
            log("停止发送：\(reason)")
            overlay.showDragOverlay(
                title: "已停止发送（目标窗口不明确）",
                subtitle: reason,
                tone: "error",
                count: 0,
                thumbBase64: nil,
                autoHideMs: 3200
            )
            return
        }
        stateLock.lock()
        guard let sel = activeVrSelection, !sel.exporting, !exportBusy else {
            stateLock.unlock()
            return
        }
        if !sel.selectionKey.isEmpty { dismissedVrSelectionKey = sel.selectionKey }
        activeVrSelection = nil
        stateLock.unlock()

        watcher.setVrSelectionActive(false)
        bgQueue.async { [weak self] in
            self?.executeVrExport(drag: sel, target: target)
        }
    }

    public func onVrSelectionCancelRequested() {
        var dragId: String?
        stateLock.lock()
        if let sel = activeVrSelection {
            dragId = sel.dragId
            if !sel.selectionKey.isEmpty { dismissedVrSelectionKey = sel.selectionKey }
            activeVrSelection = nil
        }
        let busy = exportBusy
        stateLock.unlock()

        watcher.setVrSelectionActive(false)
        if !busy { overlay.hideOverlay() }
        if let did = dragId {
            broadcastSse(eventName: "vr-drag-cancelled", payload: ["dragId": did])
        }
    }

    private func clearVrSelection(hideBadge: Bool, resetDismissed: Bool) {
        stateLock.lock()
        activeVrSelection = nil
        if resetDismissed { dismissedVrSelectionKey = "" }
        let busy = exportBusy
        stateLock.unlock()

        watcher.setVrSelectionActive(false)
        if hideBadge && !busy { overlay.hideOverlay() }
    }

    public func cancelActiveExport() {
        stateLock.lock()
        if !exportBusy {
            stateLock.unlock()
            return
        }
        exportCancelRequested = true
        let task = activeExportTask
        stateLock.unlock()
        task?.cancel()
    }

    private func executeVrExport(drag: VrDragSession, target: DropTargetInfo) {
        stateLock.lock()
        if drag.exporting || exportBusy {
            stateLock.unlock()
            return
        }
        drag.exporting = true
        exportBusy = true
        exportCancelRequested = false
        activeExportTask = nil
        stateLock.unlock()

        defer {
            stateLock.lock()
            exportBusy = false
            exportCancelRequested = false
            activeExportTask = nil
            stateLock.unlock()
            emitStatus()
        }

        watcher.setVrSelectionActive(false)
        let isVirtualExplorer = target.kind == "explorer-virtual"
        let targetPath = !target.path.isEmpty ? target.path : config.effectiveFallbackDir()
        let targetLabel = !target.label.isEmpty ? target.label : "桌面"
        let files = drag.files
        var okCount = 0
        var totalBytes: Int64 = 0
        var firstByteMs = 0
        var firstError = ""
        let startDate = Date()

        overlay.showDragOverlay(
            title: "正在导出 \(files.count) 个头显文件…",
            subtitle: "目标：\(targetLabel)",
            tone: "info",
            count: max(files.count, drag.relativeDirs.count),
            thumbBase64: drag.thumbBase64,
            autoHideMs: 0
        )
        broadcastSse(eventName: "vr-export-progress", payload: [
            "dragId": drag.dragId,
            "state": "running",
            "done": 0,
            "total": files.count,
            "targetLabel": targetLabel
        ])
        log("开始从头显导出 \(files.count) 个文件到「\(targetLabel)」(\(targetPath))")
        emitStatus()

        for relDir in drag.relativeDirs {
            _ = NetworkHelper.ensureRelativeDir(targetRootDir: targetPath, relativeDir: relDir)
        }

        for f in files {
            if isExportCancelled() { break }
            do {
                let res = try VrHttpClient.pullFileToTarget(
                    vrHost: drag.vrHost,
                    vrPort: drag.vrPort,
                    vrToken: drag.vrToken,
                    vrFilePath: f.path,
                    targetRootDir: targetPath,
                    relativePath: f.relativePath.isEmpty ? f.name : f.relativePath,
                    isCancelled: { [weak self] in self?.isExportCancelled() ?? true },
                    onTaskCreated: { [weak self] t in
                        self?.stateLock.lock()
                        self?.activeExportTask = t
                        self?.stateLock.unlock()
                    }
                )
                if firstByteMs == 0 && res.firstByteMs > 0 { firstByteMs = res.firstByteMs }
                totalBytes += res.writtenBytes
                okCount += 1
                broadcastSse(eventName: "vr-export-progress", payload: [
                    "dragId": drag.dragId,
                    "state": "running",
                    "done": okCount,
                    "total": files.count,
                    "targetLabel": targetLabel
                ])
            } catch VrHttpError.cancelled {
                break
            } catch {
                if isExportCancelled() { break }
                if firstError.isEmpty { firstError = "\(f.name): \(error.localizedDescription)" }
            }
        }

        if isExportCancelled() {
            stateLock.lock()
            lastEventSummary = "已取消发送到 Mac"
            stateLock.unlock()
            log("已取消发送到 Mac")
            overlay.showDragOverlay(title: "已取消传输", subtitle: "已完成 \(okCount) 个文件，其余已中止", tone: "info", count: okCount, thumbBase64: nil, autoHideMs: 2000)
            broadcastSse(eventName: "vr-export-progress", payload: [
                "dragId": drag.dragId,
                "state": "cancelled",
                "done": okCount,
                "total": files.count,
                "targetLabel": targetLabel
            ])
            return
        }

        watcher.notifyDirectoryChanged(targetPath)
        let dlSec = max(0.001, Date().timeIntervalSince(startDate))
        let mbps = (Double(totalBytes) / 1_048_576.0) / dlSec
        log(String(format: "[耗时诊断] 首字节=%dms | 下载=%.0fms (%.1f MB/s) | 直写目录", firstByteMs, dlSec * 1000, mbps))

        if firstError.isEmpty {
            let dirCount = drag.relativeDirs.count
            let summary = okCount > 0 ? "已导出 \(okCount) 个文件到「\(targetLabel)」" : "已导出 \(dirCount) 个文件夹到「\(targetLabel)」"
            stateLock.lock()
            lastEventSummary = summary
            stateLock.unlock()
            let sub = isVirtualExplorer ? "当前为虚拟 Finder 视图，已自动保存到「\(targetLabel)」" : "跨屏传输完成"
            overlay.showDragOverlay(title: summary, subtitle: sub, tone: "success", count: max(okCount, dirCount), thumbBase64: nil, autoHideMs: 2400)
            broadcastSse(eventName: "vr-export-progress", payload: [
                "dragId": drag.dragId,
                "state": "done",
                "done": okCount > 0 ? okCount : dirCount,
                "total": files.count > 0 ? files.count : dirCount,
                "targetLabel": targetLabel
            ])
        } else {
            let summary = "导出部分失败 (\(okCount)/\(files.count))"
            stateLock.lock()
            lastEventSummary = summary
            stateLock.unlock()
            log("\(summary)：\(firstError)")
            overlay.showDragOverlay(title: "已导出 \(okCount)/\(files.count) 个文件", subtitle: firstError, tone: "error", count: files.count, thumbBase64: nil, autoHideMs: 3500)
            broadcastSse(eventName: "vr-export-progress", payload: [
                "dragId": drag.dragId,
                "state": "error",
                "done": okCount,
                "total": files.count,
                "targetLabel": targetLabel,
                "error": firstError
            ])
        }
    }

    private func isExportCancelled() -> Bool {
        stateLock.lock()
        defer { stateLock.unlock() }
        return exportCancelRequested
    }

    // MARK: - HttpBridgeRequestHandling

    public func handleRequest(_ req: HttpBridgeRequest, clientFd: Int32, keepOpen: inout Bool) {
        let path = req.path
        let hostName = Self.localHostName()

        if req.method == "GET" && path == "/api/ping" {
            let challenge = issuePairChallenge()
            stateLock.lock()
            let isAct = active
            let curPort = activePcPort > 0 ? activePcPort : config.pcPort
            stateLock.unlock()
            HttpBridgeServer.writeJson(fd: clientFd, statusCode: 200, payload: [
                "ok": true,
                "active": isAct,
                "protocolVersion": 3,
                "pairRequired": true,
                "pairChallenge": challenge,
                "hostName": hostName,
                "pcPort": curPort,
                "vrPort": config.vrPort
            ])
            return
        }

        if req.method == "POST" && path == "/api/pair/request" {
            let body = req.readJsonBody()
            let deviceId = ((body["deviceId"] as? String) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            let rawName = ((body["deviceName"] as? String) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            let deviceName = rawName.isEmpty ? "PICO 头显" : rawName
            let pairChallenge = ((body["pairChallenge"] as? String) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            let pairProof = ((body["pairProof"] as? String) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)

            if deviceId.isEmpty || deviceId.count > 128 {
                HttpBridgeServer.writeJson(fd: clientFd, statusCode: 400, payload: ["ok": false, "error": "missing deviceId"])
                return
            }

            var authorized = false
            var newlyIssued = false
            var activeSecret = ""

            pairLock.lock()
            let storedSecret = config.getTrustedDeviceSecret(deviceId)
            var rejectImmediately = false

            if !storedSecret.isEmpty {
                if !pairProof.isEmpty {
                    if !pairChallenge.isEmpty && consumePairChallengeLocked(pairChallenge) {
                        let expected = Self.computeHmacSha256Hex(secret: storedSecret, message: "\(deviceId)|\(pairChallenge)")
                        if Self.constantTimeEquals(expected, pairProof) {
                            authorized = true
                            activeSecret = storedSecret
                        }
                    }
                    if !authorized {
                        // Trusted device presented an invalid or replayed HMAC proof: reject immediately.
                        rejectImmediately = true
                    }
                } else if let approvedAt = recentlyApprovedAt[deviceId], Date().timeIntervalSince(approvedAt) <= 5.0 {
                    // Never auto-authorize or re-send pairSecret without valid HMAC proof; reject rapid duplicate retry.
                    rejectImmediately = true
                }
            }

            if !authorized && !rejectImmediately, let cb = authorizeDeviceCallback {
                authorized = cb(deviceId, deviceName, req.remoteIp)
                if authorized {
                    if !pairChallenge.isEmpty {
                        _ = consumePairChallengeLocked(pairChallenge)
                    }
                    activeSecret = Self.generateTokenHex(byteCount: 16)
                    newlyIssued = true
                    config.trustDeviceWithSecret(deviceId: deviceId, pairSecret: activeSecret)
                    recentlyApprovedAt[deviceId] = Date()
                    log("已授权并记住头显「\(deviceName)」(\(req.remoteIp))")
                } else {
                    log("已拒绝未知设备「\(deviceName)」(\(req.remoteIp)) 的连接请求")
                }
            }
            pairLock.unlock()

            if authorized {
                stateLock.lock()
                if !deviceName.isEmpty { peerDeviceName = deviceName }
                let tokenSnapshot = sessionToken
                stateLock.unlock()
                emitStatus()

                var resp: [String: Any] = [
                    "ok": true,
                    "authorized": true,
                    "token": tokenSnapshot,
                    "hostName": hostName
                ]
                if !activeSecret.isEmpty && !pairChallenge.isEmpty {
                    resp["pcProof"] = Self.computeHmacSha256Hex(secret: activeSecret, message: "pc|\(pairChallenge)|\(tokenSnapshot)")
                }
                if newlyIssued {
                    resp["pairSecret"] = activeSecret
                }
                HttpBridgeServer.writeJson(fd: clientFd, statusCode: 200, payload: resp)
            } else {
                HttpBridgeServer.writeJson(fd: clientFd, statusCode: 403, payload: [
                    "ok": false,
                    "authorized": false,
                    "error": "denied"
                ])
            }
            return
        }

        // Token authentication for all subsequent endpoints
        var token = req.getQuery("token")
        if token.isEmpty { token = req.getHeader("x-bridge-token") }
        stateLock.lock()
        let currentToken = sessionToken
        stateLock.unlock()
        if currentToken.isEmpty || !Self.constantTimeEquals(token, currentToken) {
            HttpBridgeServer.writeJson(fd: clientFd, statusCode: 401, payload: ["error": "unauthorized"])
            return
        }

        if req.method == "GET" && path == "/api/events" {
            keepOpen = true
            stateLock.lock()
            let srv = httpServer
            stateLock.unlock()
            srv?.registerSseClient(fd: clientFd)
            return
        }

        if req.method == "POST" && path == "/api/pc/open-settings" {
            log("头显端请求打开 Mac 端设置窗口")
            onOpenSettingsRequested?()
            HttpBridgeServer.writeJson(fd: clientFd, statusCode: 200, payload: ["ok": true])
            return
        }

        if req.method == "GET" && path == "/api/pc/file" {
            let dragId = req.getQuery("dragId")
            let idx = Int(req.getQuery("index")) ?? -1
            guard let entry = findPcDragFile(dragId: dragId, index: idx) else {
                HttpBridgeServer.writeText(fd: clientFd, statusCode: 404, text: "Not found")
                return
            }
            HttpBridgeServer.writeFileStream(fd: clientFd, fullPath: entry.fullPath, fileName: entry.name, mime: entry.mime)
            return
        }

        if req.method == "GET" && path == "/api/pc/thumb" {
            let dragId = req.getQuery("dragId")
            let idx = Int(req.getQuery("index")) ?? -1
            guard let entry = findPcDragFile(dragId: dragId, index: idx), entry.hasThumb,
                  let jpeg = ImageThumb.createJpegThumbnail(path: entry.fullPath, maxEdge: 180, quality: 0.78),
                  !jpeg.isEmpty else {
                HttpBridgeServer.writeText(fd: clientFd, statusCode: 404, text: "")
                return
            }
            HttpBridgeServer.writeBytes(fd: clientFd, statusCode: 200, contentType: "image/jpeg", data: jpeg, cache: true)
            return
        }

        if req.method == "POST" && path == "/api/vr/pointer" {
            let body = req.readJsonBody()
            let inside = (body["inside"] as? Bool) ?? false
            stateLock.lock()
            let wasInside = vrPointerInside
            vrPointerInside = inside
            let busy = exportBusy
            stateLock.unlock()

            watcher.setVrPointerInside(inside)
            if inside && !busy {
                overlay.hideOverlay()
            }
            if inside && !wasInside {
                bgQueue.async { [weak self] in
                    guard let self = self else { return }
                    let liveSel = self.watcher.queryActivePcSelection()
                    self.syncPcSelection(liveSel, fromVrPointerEnter: true)
                }
            }
            HttpBridgeServer.writeJson(fd: clientFd, statusCode: 200, payload: ["ok": true])
            return
        }

        if req.method == "POST" && path == "/api/pc/drag-complete" {
            let body = req.readJsonBody()
            let dragId = (body["dragId"] as? String) ?? ""
            let done = (body["done"] as? Bool) ?? false
            let okCount = (body["okCount"] as? Int) ?? 0
            let targetLabel = (body["targetLabel"] as? String) ?? "头显目录"

            if done {
                var finalCount = okCount
                stateLock.lock()
                if finalCount <= 0, let drag = pcDrags[dragId] { finalCount = drag.files.count }
                if finalCount <= 0 { finalCount = 1 }
                if let cur = activePcDrag, dragId.isEmpty || cur.dragId == dragId {
                    activePcDrag = nil
                }
                if !currentSelectionKey.isEmpty {
                    dismissedSelectionKey = currentSelectionKey
                }
                lastEventSummary = "已导入 \(finalCount) 个文件到头显「\(targetLabel)」"
                let msg = lastEventSummary
                stateLock.unlock()

                log(msg)
                overlay.showDragOverlay(title: "已导入 \(finalCount) 个文件到头显", subtitle: targetLabel, tone: "success", count: finalCount, thumbBase64: "", autoHideMs: 2000)
                emitStatus()
            }
            HttpBridgeServer.writeJson(fd: clientFd, statusCode: 200, payload: ["ok": true])
            return
        }

        if req.method == "POST" && path == "/api/pc/drag-cancel" {
            let body = req.readJsonBody()
            let dragId = (body["dragId"] as? String) ?? ""
            stateLock.lock()
            if let cur = activePcDrag, dragId.isEmpty || cur.dragId == dragId {
                activePcDrag = nil
            }
            if !currentSelectionKey.isEmpty {
                dismissedSelectionKey = currentSelectionKey
            }
            stateLock.unlock()
            HttpBridgeServer.writeJson(fd: clientFd, statusCode: 200, payload: ["ok": true])
            return
        }

        if req.method == "POST" && (path == "/api/vr/selection" || path == "/api/vr/drag-start") {
            let body = req.readJsonBody()
            let seq = (body["seq"] as? NSNumber)?.int64Value ?? 0
            stateLock.lock()
            if seq > 0 && seq < lastVrSelectionSeq {
                stateLock.unlock()
                HttpBridgeServer.writeJson(fd: clientFd, statusCode: 200, payload: ["ok": true, "stale": true])
                return
            }
            if seq > lastVrSelectionSeq { lastVrSelectionSeq = seq }
            stateLock.unlock()

            let rawFiles = (body["files"] as? [[String: Any]]) ?? []
            var files: [VrFileEntry] = []
            var pathKeys: [String] = []
            for item in rawFiles {
                guard let fp = item["path"] as? String, !fp.isEmpty,
                      let fn = item["name"] as? String, !fn.isEmpty else { continue }
                let rel = (item["relativePath"] as? String) ?? fn
                let bytes = (item["bytes"] as? NSNumber)?.int64Value ?? 0
                files.append(VrFileEntry(path: fp, name: fn, relativePath: rel, bytes: bytes))
                pathKeys.append(fp)
            }
            let relDirs = ((body["dirs"] as? [String]) ?? []).filter { !$0.isEmpty }

            if files.isEmpty && relDirs.isEmpty {
                clearVrSelection(hideBadge: true, resetDismissed: true)
                HttpBridgeServer.writeJson(fd: clientFd, statusCode: 200, payload: ["ok": true, "cleared": true])
                return
            }

            var vrHost = (body["vrHost"] as? String) ?? ""
            if vrHost.isEmpty {
                if NetworkHelper.isLanIpv4(req.remoteIp) {
                    vrHost = req.remoteIp
                } else {
                    stateLock.lock()
                    vrHost = udpPeers.keys.first ?? "127.0.0.1"
                    stateLock.unlock()
                }
            }
            let vrPort = (body["vrPort"] as? Int) ?? config.vrPort
            let vrToken = (body["vrToken"] as? String) ?? ""
            let dragId = ((body["dragId"] as? String)?.isEmpty == false) ? (body["dragId"] as! String) : UUID().uuidString.lowercased()
            let rawKey = (body["selectionKey"] as? String) ?? ""
            let selKey = rawKey.isEmpty ? Self.computeSelectionKey(pathKeys) : rawKey

            stateLock.lock()
            let alreadyDismissed = !selKey.isEmpty && selKey.caseInsensitiveCompare(dismissedVrSelectionKey) == .orderedSame
            let pointerCurrentlyInside = vrPointerInside
            let busy = exportBusy
            stateLock.unlock()

            if alreadyDismissed {
                HttpBridgeServer.writeJson(fd: clientFd, statusCode: 200, payload: ["ok": true, "dismissed": true])
                return
            }

            let title = files.count == 1
                ? files[0].name
                : (files.count > 0 ? "\(files.count) 个头显文件" : "\(relDirs.count) 个头显文件夹")
            let session = VrDragSession(
                dragId: dragId,
                selectionKey: selKey,
                files: files,
                relativeDirs: relDirs,
                vrHost: vrHost,
                vrPort: vrPort,
                vrToken: vrToken
            )

            stateLock.lock()
            activeVrSelection = session
            lastVrHoverSubtitle = "移到桌面或 Finder 文件夹左键发送 · 右键/ESC 取消"
            let sub = lastVrHoverSubtitle
            stateLock.unlock()

            watcher.setVrSelectionActive(true)
            log("检测到头显选中 \(files.count > 0 ? files.count : relDirs.count) 项（移到 Mac 桌面或 Finder 文件夹左键发送，右键/ESC 取消）")

            if !pointerCurrentlyInside && !busy {
                overlay.showDragOverlay(title: title, subtitle: sub, tone: "info", count: max(files.count, relDirs.count), thumbBase64: "", autoHideMs: 0)
            }

            if let firstFile = files.first, NetworkHelper.isThumbableVrFile(firstFile.name) {
                let firstPath = firstFile.path
                bgQueue.async { [weak self] in
                    let b64 = VrHttpClient.fetchThumbBase64(vrHost: vrHost, vrPort: vrPort, vrToken: vrToken, filePath: firstPath)
                    guard !b64.isEmpty, let self = self else { return }
                    self.stateLock.lock()
                    let stillActive = self.activeVrSelection?.dragId == dragId
                    if stillActive { self.activeVrSelection?.thumbBase64 = b64 }
                    let shouldUpdate = stillActive && !self.vrPointerInside && !self.exportBusy
                    let curSub = self.lastVrHoverSubtitle
                    self.stateLock.unlock()
                    if shouldUpdate {
                        self.overlay.updateDragThumb(title: title, subtitle: curSub, count: files.count, thumbBase64: b64)
                    }
                }
            }

            HttpBridgeServer.writeJson(fd: clientFd, statusCode: 200, payload: ["ok": true, "dragId": dragId])
            return
        }

        if req.method == "POST" && path == "/api/vr/drag-release" {
            HttpBridgeServer.writeJson(fd: clientFd, statusCode: 200, payload: ["ok": true])
            return
        }

        if req.method == "POST" && path == "/api/vr/drag-cancel" {
            clearVrSelection(hideBadge: true, resetDismissed: true)
            HttpBridgeServer.writeJson(fd: clientFd, statusCode: 200, payload: ["ok": true])
            return
        }

        if req.method == "POST" && path == "/api/vr/export-cancel" {
            cancelActiveExport()
            HttpBridgeServer.writeJson(fd: clientFd, statusCode: 200, payload: ["ok": true])
            return
        }

        // Test-only trigger helpers when running in headless CI self-test mode
        if enableTestRoutes && req.method == "POST" && path == "/api/test/confirm-export" {
            let body = req.readJsonBody()
            let dir = (body["targetDir"] as? String) ?? config.effectiveFallbackDir()
            let label = (body["targetLabel"] as? String) ?? "测试目录"
            let kind = (body["targetKind"] as? String) ?? "explorer"
            onVrSelectionConfirmRequested(DropTargetInfo(kind: kind, path: dir, label: label))
            HttpBridgeServer.writeJson(fd: clientFd, statusCode: 200, payload: ["ok": true])
            return
        }
        if enableTestRoutes && req.method == "POST" && path == "/api/test/select-files" {
            let body = req.readJsonBody()
            let paths = (body["paths"] as? [String]) ?? []
            onPcSelectionChanged(paths)
            HttpBridgeServer.writeJson(fd: clientFd, statusCode: 200, payload: ["ok": true])
            return
        }

        HttpBridgeServer.writeJson(fd: clientFd, statusCode: 404, payload: ["error": "not found"])
    }

    public func onSseClientCountChanged(_ count: Int) {
        if count <= 0 {
            stateLock.lock()
            lastVrSelectionSeq = 0
            stateLock.unlock()
            clearVrSelection(hideBadge: true, resetDismissed: true)
        }
        stateLock.lock()
        lastEventSummary = count > 0
            ? "已联动 \(count) 台头显 · 选中文件移标左键即互通"
            : (active ? "已激活 · 等待头显打开空间文件 App" : "休眠待命中")
        let summary = lastEventSummary
        stateLock.unlock()
        log(summary)
        emitStatus()
    }

    public func buildInitialSseEvents() -> String {
        stateLock.lock()
        let cur = activePcDrag
        stateLock.unlock()
        guard let drag = cur, !drag.files.isEmpty else { return "" }
        let payload: [String: Any] = [
            "dragId": drag.dragId,
            "files": drag.files.map { $0.toProtocolDict() },
            "dirs": drag.relativeDirs,
            "totalBytes": drag.totalBytes
        ]
        guard let data = try? JSONSerialization.data(withJSONObject: payload, options: []),
              let json = String(data: data, encoding: .utf8) else { return "" }
        return "event: pc-drag-active\ndata: \(json)\n\n"
    }

    public func getSnapshot() -> BridgeStatusSnapshot {
        stateLock.lock()
        var snap = BridgeStatusSnapshot()
        snap.active = active
        snap.sseClientCount = httpServer?.sseClientCount ?? 0
        snap.udpPeerOnline = !udpPeers.isEmpty
        snap.picoConnectRunning = picoConnectRunning
        snap.peerDeviceName = peerDeviceName
        snap.headsetIps = Array(udpPeers.keys).sorted()
        snap.activePcPort = activePcPort
        snap.lastEventSummary = lastEventSummary
        let ignored = config.ignoredNicKeywords
        stateLock.unlock()

        let preferred = snap.headsetIps.first ?? ""
        snap.localLanIps = NetworkHelper.listLocalLanIps(ignoredKeywords: ignored, preferredPeerIp: preferred)
        return snap
    }

    private func findPcDragFile(dragId: String, index: Int) -> PcFileEntry? {
        guard index >= 0 else { return nil }
        stateLock.lock()
        defer { stateLock.unlock() }
        let session = pcDrags[dragId] ?? activePcDrag
        guard let s = session, index < s.files.count else { return nil }
        return s.files[index]
    }

    private func broadcastSse(eventName: String, payload: [String: Any]) {
        stateLock.lock()
        let srv = httpServer
        stateLock.unlock()
        srv?.broadcastSse(eventName: eventName, payload: payload)
    }

    private func emitStatus() {
        let snap = getSnapshot()
        onStatusChanged?(snap)
    }

    private func log(_ message: String) {
        let df = DateFormatter()
        df.dateFormat = "HH:mm:ss"
        let line = "[\(df.string(from: Date()))] \(message)"
        onLogAppended?(line)
    }

    private static func localHostName() -> String {
        let raw = ProcessInfo.processInfo.hostName.trimmingCharacters(in: .whitespacesAndNewlines)
        if raw.lowercased().hasSuffix(".local") && raw.count > 6 {
            return String(raw.dropLast(6))
        }
        return raw.isEmpty ? "Mac" : raw
    }

    // MARK: - Crypto & Challenge Helpers

    private func issuePairChallenge() -> String {
        let ch = Self.generateTokenHex(byteCount: 16)
        let now = Date()
        pairLock.lock()
        for (k, v) in pairChallenges where now.timeIntervalSince(v) > 45.0 {
            pairChallenges.removeValue(forKey: k)
        }
        if pairChallenges.count >= 32 { pairChallenges.removeAll() }
        pairChallenges[ch] = now
        pairLock.unlock()
        return ch
    }

    private func consumePairChallengeLocked(_ challenge: String) -> Bool {
        guard let issuedAt = pairChallenges.removeValue(forKey: challenge) else { return false }
        return Date().timeIntervalSince(issuedAt) <= 45.0
    }

    public static func generateTokenHex(byteCount: Int) -> String {
        var bytes = [UInt8](repeating: 0, count: byteCount)
        let rc = SecRandomCopyBytes(kSecRandomDefault, byteCount, &bytes)
        if rc != errSecSuccess {
            for i in 0..<byteCount { bytes[i] = UInt8.random(in: 0...255) }
        }
        return bytes.map { String(format: "%02x", $0) }.joined()
    }

    public static func computeHmacSha256Hex(secret: String, message: String) -> String {
        let key = SymmetricKey(data: Data(secret.utf8))
        let mac = HMAC<SHA256>.authenticationCode(for: Data(message.utf8), using: key)
        return mac.map { String(format: "%02x", $0) }.joined()
    }

    public static func constantTimeEquals(_ a: String, _ b: String) -> Bool {
        let ba = Array(a.utf8)
        let bb = Array(b.utf8)
        guard !ba.isEmpty && ba.count == bb.count else { return false }
        var diff: UInt8 = 0
        for i in 0..<ba.count { diff |= ba[i] ^ bb[i] }
        return diff == 0
    }
}
