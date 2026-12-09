import Foundation
import AppKit
import CoreGraphics

/// No-op watcher used in headless CI self-test mode.
public final class NullSelectionWatcher: SelectionWatching {
    public var onPcSelectionChanged: (([String]) -> Void)?
    public var onVrSelectionHoverChanged: ((DropTargetInfo?) -> Void)?
    public var onVrSelectionConfirmRequested: ((DropTargetInfo) -> Void)?
    public var onVrSelectionCancelRequested: (() -> Void)?
    public var onVrPointerLeftDetected: (() -> Void)?

    public init() {}
    public func setActive(_ active: Bool) {}
    public func setVrSelectionActive(_ active: Bool) {}
    public func setVrPointerInside(_ inside: Bool) {}
    public func notifyDirectoryChanged(_ dirPath: String) {}
    public func queryActivePcSelection() -> [String] { return [] }
}

/// macOS native selection & drop target watcher:
/// 1) Executes all NSAppleScript queries strictly on the main thread (per Apple's thread-safety requirement),
///    while keeping CGEventTap callbacks completely non-blocking.
/// 2) Identifies Finder windows strictly by CGWindowNumber (`id of w`) and unique Quartz bounds — never relies on
///    kCGWindowName (which requires Screen Recording) and never guesses `front Finder window` when ambiguous.
/// 3) Strictly allows ONLY macOS Desktop & Finder folders (ignores QQ, WeChat, browsers, and all other apps).
public final class FinderWatcher: SelectionWatching {
    public var onPcSelectionChanged: (([String]) -> Void)?
    public var onVrSelectionHoverChanged: ((DropTargetInfo?) -> Void)?
    public var onVrSelectionConfirmRequested: ((DropTargetInfo) -> Void)?
    public var onVrSelectionCancelRequested: (() -> Void)?
    public var onVrPointerLeftDetected: (() -> Void)?

    private struct WindowHit {
        /// "desktop" | "finder" | "ignore"
        let kind: String
        let windowId: Int
        let windowBounds: CGRect
    }

    private enum FinderFolderResolution {
        case folder(String)
        case virtualView
        case indeterminate(String)
    }

    private let config: AppConfig
    private let stateLock = NSLock()

    private var active = false
    private var vrSelectionActive = false
    private var vrPointerInside = false
    private var vrPointerUpdatedAt = Date.distantPast

    private var pcDownPt: CGPoint = .zero
    private var pcDownHit: WindowHit?
    private var lastMousePt: CGPoint = .zero
    private var hasLastMousePt = false
    private var lastHoverPollAt = Date.distantPast
    private var lastHoverKey = ""
    private var hoverQueryInFlight = false
    private var hoverCacheAt = Date.distantPast
    private var hoverCacheWinId: Int = -1
    private var hoverCacheBounds: CGRect = .zero
    private var hoverCacheTarget: DropTargetInfo?

    private var eventTap: CFMachPort?
    private var runLoopSource: CFRunLoopSource?
    private var globalMonitor: Any?
    private var pollWorkItem: DispatchWorkItem?
    private var tapRetryTimer: Timer?

    private let selfPid = ProcessInfo.processInfo.processIdentifier

    public init(config: AppConfig) {
        self.config = config
    }

    deinit {
        let tap = eventTap
        let src = runLoopSource
        let gm = globalMonitor
        let timer = tapRetryTimer
        let poll = pollWorkItem
        let cleanup = {
            timer?.invalidate()
            poll?.cancel()
            if let t = tap {
                CGEvent.tapEnable(tap: t, enable: false)
            }
            if let s = src {
                CFRunLoopRemoveSource(CFRunLoopGetMain(), s, .commonModes)
            }
            if let m = gm {
                NSEvent.removeMonitor(m)
            }
        }
        if Thread.isMainThread {
            cleanup()
        } else {
            DispatchQueue.main.async(execute: cleanup)
        }
    }

    public func setActive(_ isActive: Bool) {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.stateLock.lock()
            self.active = isActive
            if !isActive {
                self.vrSelectionActive = false
                self.vrPointerInside = false
                self.pcDownHit = nil
                self.lastHoverKey = ""
                self.hoverQueryInFlight = false
            }
            self.stateLock.unlock()

            if isActive {
                self.startMonitoringOnMain()
            } else {
                self.stopMonitoringOnMain()
            }
        }
    }

    public func setVrSelectionActive(_ isActive: Bool) {
        stateLock.lock()
        vrSelectionActive = isActive
        pcDownHit = nil
        lastHoverKey = ""
        lastHoverPollAt = .distantPast
        hoverCacheAt = .distantPast
        stateLock.unlock()
    }

    public func setVrPointerInside(_ inside: Bool) {
        stateLock.lock()
        let changed = (vrPointerInside != inside)
        vrPointerInside = inside
        vrPointerUpdatedAt = Date()
        if inside {
            pcDownHit = nil
            lastHoverKey = ""
        } else if changed {
            lastHoverKey = ""
            lastHoverPollAt = .distantPast
        }
        stateLock.unlock()
    }

    public func notifyDirectoryChanged(_ dirPath: String) {
        // Finder observes FSEvents automatically; no manual SHChangeNotify needed on macOS.
    }

    public func queryActivePcSelection() -> [String] {
        if Thread.isMainThread {
            return Self.readFinderSelectionPathsOnMain()
        }
        var result: [String] = []
        let sem = DispatchSemaphore(value: 0)
        DispatchQueue.main.async {
            result = Self.readFinderSelectionPathsOnMain()
            sem.signal()
        }
        _ = sem.wait(timeout: .now() + 1.8)
        return result
    }

    // MARK: - Event Monitoring (Main RunLoop)

    private func startMonitoringOnMain() {
        installEventTapIfPossible()
        if eventTap == nil && globalMonitor == nil {
            let mask: NSEvent.EventTypeMask = [.leftMouseDown, .leftMouseUp, .rightMouseDown, .mouseMoved, .keyDown]
            globalMonitor = NSEvent.addGlobalMonitorForEvents(matching: mask) { [weak self] ev in
                self?.handleFallbackAppKitEvent(ev)
            }
        }
        if tapRetryTimer == nil {
            tapRetryTimer = Timer.scheduledTimer(withTimeInterval: 3.0, repeats: true) { [weak self] _ in
                guard let self = self else { return }
                self.stateLock.lock()
                let isAct = self.active
                self.stateLock.unlock()
                if isAct && self.eventTap == nil && SystemSetup.isAccessibilityGranted(prompt: false) {
                    self.installEventTapIfPossible()
                }
            }
        }
    }

    private func stopMonitoringOnMain() {
        tapRetryTimer?.invalidate()
        tapRetryTimer = nil
        pollWorkItem?.cancel()
        pollWorkItem = nil

        if let tap = eventTap {
            CGEvent.tapEnable(tap: tap, enable: false)
            if let src = runLoopSource {
                CFRunLoopRemoveSource(CFRunLoopGetMain(), src, .commonModes)
            }
            eventTap = nil
            runLoopSource = nil
        }
        if let gm = globalMonitor {
            NSEvent.removeMonitor(gm)
            globalMonitor = nil
        }
    }

    private func installEventTapIfPossible() {
        guard eventTap == nil else { return }
        let mask: CGEventMask =
            (1 << CGEventType.leftMouseDown.rawValue) |
            (1 << CGEventType.leftMouseUp.rawValue) |
            (1 << CGEventType.rightMouseDown.rawValue) |
            (1 << CGEventType.mouseMoved.rawValue) |
            (1 << CGEventType.keyDown.rawValue)

        let userInfo = Unmanaged.passUnretained(self).toOpaque()
        guard let tap = CGEvent.tapCreate(
            tap: .cgSessionEventTap,
            place: .headInsertEventTap,
            options: .listenOnly,
            eventsOfInterest: mask,
            callback: { _, type, event, refcon -> Unmanaged<CGEvent>? in
                guard let refcon = refcon else { return Unmanaged.passUnretained(event) }
                let watcher = Unmanaged<FinderWatcher>.fromOpaque(refcon).takeUnretainedValue()
                if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
                    if let t = watcher.eventTap {
                        CGEvent.tapEnable(tap: t, enable: true)
                    }
                    return Unmanaged.passUnretained(event)
                }
                watcher.handleQuartzEvent(type: type, location: event.location, keyCode: event.getIntegerValueField(.keyboardEventKeycode))
                return Unmanaged.passUnretained(event)
            },
            userInfo: userInfo
        ) else {
            return
        }

        let source = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, tap, 0)
        CFRunLoopAddSource(CFRunLoopGetMain(), source, .commonModes)
        CGEvent.tapEnable(tap: tap, enable: true)
        self.eventTap = tap
        self.runLoopSource = source

        if let gm = globalMonitor {
            NSEvent.removeMonitor(gm)
            globalMonitor = nil
        }
    }

    private func handleFallbackAppKitEvent(_ event: NSEvent) {
        guard let primary = NSScreen.screens.first else { return }
        let appKitPt = NSEvent.mouseLocation
        // Convert AppKit bottom-left coordinate to Quartz top-left coordinate
        let quartzPt = CGPoint(x: appKitPt.x, y: primary.frame.height - appKitPt.y)
        let cgType: CGEventType
        switch event.type {
        case .leftMouseDown: cgType = .leftMouseDown
        case .leftMouseUp: cgType = .leftMouseUp
        case .rightMouseDown: cgType = .rightMouseDown
        case .mouseMoved: cgType = .mouseMoved
        case .keyDown: cgType = .keyDown
        default: return
        }
        handleQuartzEvent(type: cgType, location: quartzPt, keyCode: Int64(event.keyCode))
    }

    /// Runs synchronously in the event tap / global monitor callback — MUST stay ultra-fast and non-blocking.
    /// Any NSAppleScript call is deferred asynchronously onto DispatchQueue.main.
    private func handleQuartzEvent(type: CGEventType, location pt: CGPoint, keyCode: Int64) {
        stateLock.lock()
        guard active else {
            stateLock.unlock()
            return
        }
        let now = Date()
        let moved = hasLastMousePt && (abs(pt.x - lastMousePt.x) > 6 || abs(pt.y - lastMousePt.y) > 6)
        lastMousePt = pt
        hasLastMousePt = true

        // Auto-recover if VR pointer exit event was missed when cursor moved back onto Mac screen
        if vrSelectionActive && vrPointerInside && moved && now.timeIntervalSince(vrPointerUpdatedAt) > 0.28 {
            vrPointerInside = false
            lastHoverKey = ""
            lastHoverPollAt = .distantPast
            stateLock.unlock()
            DispatchQueue.main.async { [weak self] in
                self?.onVrPointerLeftDetected?()
            }
            return
        }

        let vrSel = vrSelectionActive
        let insideVr = vrPointerInside
        stateLock.unlock()

        // 1. VR -> Mac confirmation / cancellation when VR has selected items & cursor is on Mac
        if vrSel && !insideVr {
            if type == .rightMouseDown || (type == .keyDown && keyCode == 53) { // ESC = 53
                stateLock.lock()
                vrSelectionActive = false
                pcDownHit = nil
                lastHoverKey = ""
                stateLock.unlock()
                DispatchQueue.main.async { [weak self] in
                    self?.onVrSelectionCancelRequested?()
                }
                return
            }
            if type == .leftMouseDown {
                let hit = quickClassifyWindowAt(quartzPoint: pt)
                stateLock.lock()
                pcDownPt = pt
                pcDownHit = (hit.kind != "ignore") ? hit : nil
                stateLock.unlock()
                return
            }
            if type == .leftMouseUp {
                stateLock.lock()
                let downHit = pcDownHit
                let downPt = pcDownPt
                pcDownHit = nil
                stateLock.unlock()
                if let downHit = downHit, abs(pt.x - downPt.x) <= 18 && abs(pt.y - downPt.y) <= 18 {
                    let upHit = quickClassifyWindowAt(quartzPoint: pt)
                    guard upHit.kind == downHit.kind && (upHit.kind != "finder" || upHit.windowId == downHit.windowId) else {
                        return
                    }
                    // Resolve Finder target on main queue AFTER returning from event tap callback
                    DispatchQueue.main.async { [weak self] in
                        guard let self = self else { return }
                        self.stateLock.lock()
                        let stillSel = self.vrSelectionActive && !self.vrPointerInside
                        self.stateLock.unlock()
                        guard stillSel else { return }

                        let target = self.resolveDropTargetOnMain(hit: upHit)
                        if target.kind == "ignore" { return }
                        if target.kind == "indeterminate" {
                            // Do NOT clear vrSelectionActive and do NOT guess another window; notify engine to stop & warn.
                            self.onVrSelectionConfirmRequested?(target)
                            return
                        }
                        self.stateLock.lock()
                        self.vrSelectionActive = false
                        self.lastHoverKey = ""
                        self.stateLock.unlock()
                        self.onVrSelectionConfirmRequested?(target)
                    }
                }
                return
            }
            if type == .mouseMoved {
                stateLock.lock()
                let shouldPoll = !hoverQueryInFlight && now.timeIntervalSince(lastHoverPollAt) >= 0.16
                if shouldPoll {
                    lastHoverPollAt = now
                    hoverQueryInFlight = true
                }
                stateLock.unlock()
                if shouldPoll {
                    let hit = quickClassifyWindowAt(quartzPoint: pt)
                    DispatchQueue.main.async { [weak self] in
                        guard let self = self else { return }
                        defer {
                            self.stateLock.lock()
                            self.hoverQueryInFlight = false
                            self.stateLock.unlock()
                        }
                        let target = self.peekHoverTargetOnMain(hit: hit)
                        let key = "\(target.kind)|\(target.path)|\(target.label)"
                        self.stateLock.lock()
                        let stillSel = self.vrSelectionActive && !self.vrPointerInside
                        let changed = stillSel && (key != self.lastHoverKey)
                        if changed { self.lastHoverKey = key }
                        self.stateLock.unlock()
                        if changed {
                            self.onVrSelectionHoverChanged?(target)
                        }
                    }
                }
                return
            }
            return
        }

        // 2. Mac -> VR selection sync: poll Finder selection shortly after left-click on Desktop or Finder
        if !vrSel && type == .leftMouseUp {
            let hit = quickClassifyWindowAt(quartzPoint: pt)
            if hit.kind == "desktop" || hit.kind == "finder" {
                scheduleFinderSelectionPoll(delay: 0.12)
            }
        }
    }

    private func scheduleFinderSelectionPoll(delay: TimeInterval) {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.pollWorkItem?.cancel()
            let item = DispatchWorkItem { [weak self] in
                guard let self = self else { return }
                let files = Self.readFinderSelectionPathsOnMain()
                self.onPcSelectionChanged?(files)
            }
            self.pollWorkItem = item
            DispatchQueue.main.asyncAfter(deadline: .now() + delay, execute: item)
        }
    }

    // MARK: - Window Hit-Testing (Quartz Top-Left Coordinates, No Screen Recording Permission Needed)

    private func quickClassifyWindowAt(quartzPoint pt: CGPoint) -> WindowHit {
        guard let list = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] else {
            return WindowHit(kind: "desktop", windowId: 0, windowBounds: .zero)
        }

        for info in list {
            let layer = (info[kCGWindowLayer as String] as? Int) ?? -1
            if layer != 0 { continue }
            let alpha = (info[kCGWindowAlpha as String] as? Double) ?? 1.0
            if alpha <= 0.01 { continue }
            guard let boundsDict = info[kCGWindowBounds as String] as? [String: Any],
                  let rect = CGRect(dictionaryRepresentation: boundsDict as CFDictionary) else {
                continue
            }
            if rect.width < 20 || rect.height < 20 { continue }
            if !rect.contains(pt) { continue }

            let ownerPid = (info[kCGWindowOwnerPID as String] as? Int32) ?? 0
            if ownerPid == selfPid {
                return WindowHit(kind: "ignore", windowId: -1, windowBounds: rect)
            }
            let ownerName = (info[kCGWindowOwnerName as String] as? String) ?? ""
            if ownerName == "Dock" || ownerName == "Window Server" || ownerName == "Control Center" || ownerName == "Notification Center" {
                return WindowHit(kind: "ignore", windowId: -1, windowBounds: rect)
            }

            let winId = (info[kCGWindowNumber as String] as? Int) ?? 0
            if isFinderProcess(pid: ownerPid, ownerName: ownerName) {
                return WindowHit(kind: "finder", windowId: winId, windowBounds: rect)
            }
            // Any third-party app (QQ, WeChat, Safari, Chrome, etc.) is strictly ignored!
            return WindowHit(kind: "ignore", windowId: winId, windowBounds: rect)
        }

        // No normal layer-0 window covers this point -> user is pointing at macOS Desktop!
        return WindowHit(kind: "desktop", windowId: 0, windowBounds: .zero)
    }

    private func isFinderProcess(pid: Int32, ownerName: String) -> Bool {
        if ownerName == "Finder" || ownerName == "访达" { return true }
        if let app = NSRunningApplication(processIdentifier: pid), app.bundleIdentifier == "com.apple.finder" {
            return true
        }
        return false
    }

    private func peekHoverTargetOnMain(hit: WindowHit) -> DropTargetInfo {
        if hit.kind == "ignore" { return DropTargetInfo(kind: "ignore") }
        if hit.kind == "desktop" {
            return DropTargetInfo(kind: "desktop", path: AppConfig.desktopPath(), label: "桌面")
        }
        stateLock.lock()
        let sameWin = (hit.windowId == hoverCacheWinId) && (hit.windowBounds == hoverCacheBounds)
        let cachedValid = sameWin && Date().timeIntervalSince(hoverCacheAt) < 0.75
        let cached = hoverCacheTarget
        stateLock.unlock()
        if cachedValid, let c = cached { return c }

        // During hover, avoid triggering an unrequested Automation permission prompt if not yet granted
        if SystemSetup.checkFinderAutomationPermission(prompt: false) != .granted {
            return DropTargetInfo(kind: "indeterminate", path: "", label: "需授予「自动化（访达）」权限以识别目标文件夹")
        }

        let resolved = resolveDropTargetOnMain(hit: hit)
        stateLock.lock()
        hoverCacheWinId = hit.windowId
        hoverCacheBounds = hit.windowBounds
        hoverCacheAt = Date()
        hoverCacheTarget = resolved
        stateLock.unlock()
        return resolved
    }

    private func resolveDropTargetOnMain(hit: WindowHit) -> DropTargetInfo {
        let desktop = AppConfig.desktopPath()
        let fallbackDir = config.effectiveFallbackDir()
        let fallbackLabel = (fallbackDir == desktop) ? "桌面" : ((fallbackDir as NSString).lastPathComponent)

        if hit.kind == "desktop" {
            return DropTargetInfo(kind: "desktop", path: desktop, label: "桌面")
        }
        if hit.kind == "finder" {
            switch Self.queryFinderWindowFolderOnMain(windowId: hit.windowId, windowBounds: hit.windowBounds) {
            case .folder(let folder):
                let label = (folder as NSString).lastPathComponent
                return DropTargetInfo(kind: "explorer", path: folder, label: label.isEmpty ? folder : label)
            case .virtualView:
                return DropTargetInfo(kind: "explorer-virtual", path: fallbackDir, label: fallbackLabel)
            case .indeterminate(let reason):
                return DropTargetInfo(kind: "indeterminate", path: "", label: reason)
            }
        }
        return DropTargetInfo(kind: "ignore")
    }

    // MARK: - AppleScript Finder Queries (Strictly Main-Thread Only)

    private static func readFinderSelectionPathsOnMain() -> [String] {
        dispatchPrecondition(condition: .onQueue(.main))
        let scriptSource = """
        tell application "Finder"
            if not running then return ""
            try
                set sel to selection
                set outLines to {}
                repeat with itemRef in sel
                    try
                        set end of outLines to POSIX path of (itemRef as alias)
                    end try
                end repeat
                set AppleScript's text item delimiters to linefeed
                return outLines as text
            on error
                return ""
            end try
        end tell
        """
        guard let output = runAppleScriptOnMain(scriptSource), !output.isEmpty else { return [] }
        let fm = FileManager.default
        var files: [String] = []
        for rawLine in output.components(separatedBy: .newlines) {
            let trimmed = rawLine.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !trimmed.isEmpty else { continue }
            var isDir: ObjCBool = false
            // Files only (matches Windows: ignore selected folders to prevent accidental huge imports)
            if fm.fileExists(atPath: trimmed, isDirectory: &isDir) && !isDir.boolValue {
                files.append(trimmed)
            }
        }
        return files
    }

    /// Resolves the exact clicked Finder window's active tab directory using CGWindowNumber (`id of w`) first,
    /// then unique Quartz bounds (`bounds of w`) — never relies on window title and never guesses `front Finder window`.
    private static func queryFinderWindowFolderOnMain(windowId: Int, windowBounds: CGRect) -> FinderFolderResolution {
        dispatchPrecondition(condition: .onQueue(.main))
        let bx = Int(round(windowBounds.minX))
        let by = Int(round(windowBounds.minY))
        let br = Int(round(windowBounds.maxX))
        let bb = Int(round(windowBounds.maxY))

        let scriptSource = """
        tell application "Finder"
            if not running then return "ERR:NOT_RUNNING"
            set targetId to \(windowId)
            set bx to \(bx)
            set by to \(by)
            set br to \(br)
            set bb to \(bb)
            try
                set winList to every Finder window
            on error
                return "ERR:SCRIPT"
            end try
            if targetId > 0 then
                repeat with w in winList
                    try
                        if (id of w as integer) is targetId then
                            try
                                return "OK:" & POSIX path of (target of w as alias)
                            on error
                                return "VIRTUAL"
                            end try
                        end if
                    end try
                end repeat
            end if
            set matchedCount to 0
            set matchedResult to ""
            repeat with w in winList
                try
                    set wb to bounds of w
                    set wl to item 1 of wb
                    set wt to item 2 of wb
                    set wr to item 3 of wb
                    set wbBot to item 4 of wb
                    if (wl - bx) >= -6 and (wl - bx) <= 6 and (wt - by) >= -6 and (wt - by) <= 6 and (wr - br) >= -6 and (wr - br) <= 6 and (wbBot - bb) >= -6 and (wbBot - bb) <= 6 then
                        set matchedCount to matchedCount + 1
                        try
                            set matchedResult to "OK:" & POSIX path of (target of w as alias)
                        on error
                            set matchedResult to "VIRTUAL"
                        end try
                    end if
                end try
            end repeat
            if matchedCount is 1 then
                return matchedResult
            else if matchedCount > 1 then
                return "ERR:AMBIGUOUS"
            end if
            return "ERR:NOT_FOUND"
        end tell
        """

        guard let raw = runAppleScriptOnMain(scriptSource) else {
            return .indeterminate("无法读取访达窗口，请在系统设置开启「自动化 → 访达」权限")
        }
        let cleaned = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if cleaned.hasPrefix("OK:") {
            let folder = String(cleaned.dropFirst(3)).trimmingCharacters(in: .whitespacesAndNewlines)
            var isDir: ObjCBool = false
            if !folder.isEmpty && FileManager.default.fileExists(atPath: folder, isDirectory: &isDir) && isDir.boolValue {
                return .folder(folder)
            }
            return .indeterminate("目标访达目录不可访问，已停止发送")
        }
        if cleaned == "VIRTUAL" {
            return .virtualView
        }
        if cleaned == "ERR:AMBIGUOUS" {
            return .indeterminate("检测到重叠的访达窗口，无法确认目标目录，已停止发送")
        }
        return .indeterminate("无法确认所点击的访达窗口目录，已停止发送（可点击桌面或前置目标窗口重试）")
    }

    private static func runAppleScriptOnMain(_ source: String) -> String? {
        dispatchPrecondition(condition: .onQueue(.main))
        guard let script = NSAppleScript(source: source) else { return nil }
        var errDict: NSDictionary?
        let desc = script.executeAndReturnError(&errDict)
        if errDict != nil { return nil }
        return desc.stringValue
    }
}
