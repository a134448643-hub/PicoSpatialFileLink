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
/// 1) Tracks selected files in Finder / Desktop via AppleScript on a dedicated serial queue (ignores folders).
/// 2) Uses a listenOnly CGEventTap (with NSEvent global monitor fallback) for VR -> Mac left-click confirm / right-click & ESC cancel.
/// 3) Uses CGWindowListCopyWindowInfo in Quartz top-left coordinates to strictly allow ONLY macOS Desktop & Finder folders.
public final class FinderWatcher: SelectionWatching {
    public var onPcSelectionChanged: (([String]) -> Void)?
    public var onVrSelectionHoverChanged: ((DropTargetInfo?) -> Void)?
    public var onVrSelectionConfirmRequested: ((DropTargetInfo) -> Void)?
    public var onVrSelectionCancelRequested: (() -> Void)?
    public var onVrPointerLeftDetected: (() -> Void)?

    private let config: AppConfig
    private let stateLock = NSLock()
    private let scriptQueue = DispatchQueue(label: "io.github.picospatiallink.applescript", qos: .userInitiated)

    private var active = false
    private var vrSelectionActive = false
    private var vrPointerInside = false
    private var vrPointerUpdatedAt = Date.distantPast

    private var pcDownPt: CGPoint = .zero
    private var pcDownValidForConfirm = false
    private var lastMousePt: CGPoint = .zero
    private var hasLastMousePt = false
    private var lastHoverPollAt = Date.distantPast
    private var lastHoverKey = ""
    private var hoverCacheAt = Date.distantPast
    private var hoverCacheWinId: Int = -1
    private var hoverCacheTarget: DropTargetInfo?

    private var eventTap: CFMachPort?
    private var runLoopSource: CFRunLoopSource?
    private var globalMonitor: Any?
    private var localMonitor: Any?
    private var pollWorkItem: DispatchWorkItem?
    private var tapRetryTimer: Timer?

    private let selfPid = ProcessInfo.processInfo.processIdentifier

    public init(config: AppConfig) {
        self.config = config
    }

    deinit {
        stopMonitoringOnMain()
    }

    public func setActive(_ isActive: Bool) {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.stateLock.lock()
            self.active = isActive
            if !isActive {
                self.vrSelectionActive = false
                self.vrPointerInside = false
                self.pcDownValidForConfirm = false
                self.lastHoverKey = ""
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
        pcDownValidForConfirm = false
        lastHoverKey = ""
        lastHoverPollAt = .distantPast
        stateLock.unlock()
    }

    public func setVrPointerInside(_ inside: Bool) {
        stateLock.lock()
        let changed = (vrPointerInside != inside)
        vrPointerInside = inside
        vrPointerUpdatedAt = Date()
        if inside {
            pcDownValidForConfirm = false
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
        var result: [String] = []
        let sem = DispatchSemaphore(value: 0)
        scriptQueue.async {
            result = Self.readFinderSelectionPathsSync()
            sem.signal()
        }
        _ = sem.wait(timeout: .now() + 1.8)
        return result
    }

    // MARK: - Event Monitoring (Main RunLoop)

    private func startMonitoringOnMain() {
        installEventTapIfPossible()
        if eventTap == nil && globalMonitor == nil {
            // Fallback global monitor if Accessibility has not been granted yet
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
        if let lm = localMonitor {
            NSEvent.removeMonitor(lm)
            localMonitor = nil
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
            onVrPointerLeftDetected?()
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
                pcDownValidForConfirm = false
                lastHoverKey = ""
                stateLock.unlock()
                onVrSelectionCancelRequested?()
                return
            }
            if type == .leftMouseDown {
                let hit = quickClassifyWindowAt(quartzPoint: pt)
                stateLock.lock()
                pcDownPt = pt
                pcDownValidForConfirm = (hit.kind != "ignore")
                stateLock.unlock()
                return
            }
            if type == .leftMouseUp {
                stateLock.lock()
                let valid = pcDownValidForConfirm
                let downPt = pcDownPt
                pcDownValidForConfirm = false
                stateLock.unlock()
                if valid && abs(pt.x - downPt.x) <= 18 && abs(pt.y - downPt.y) <= 18 {
                    scriptQueue.async { [weak self] in
                        guard let self = self else { return }
                        let target = self.resolveDropTarget(quartzPoint: pt)
                        if target.kind != "ignore" {
                            self.stateLock.lock()
                            self.vrSelectionActive = false
                            self.lastHoverKey = ""
                            self.stateLock.unlock()
                            self.onVrSelectionConfirmRequested?(target)
                        }
                    }
                }
                return
            }
            if type == .mouseMoved {
                stateLock.lock()
                let shouldPoll = now.timeIntervalSince(lastHoverPollAt) >= 0.12
                if shouldPoll { lastHoverPollAt = now }
                stateLock.unlock()
                if shouldPoll {
                    scriptQueue.async { [weak self] in
                        guard let self = self else { return }
                        let target = self.peekHoverTarget(quartzPoint: pt)
                        let key = "\(target.kind)|\(target.label)"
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
                scheduleFinderSelectionPoll(delay: 0.11)
            }
        }
    }

    private func scheduleFinderSelectionPoll(delay: TimeInterval) {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.pollWorkItem?.cancel()
            let item = DispatchWorkItem { [weak self] in
                guard let self = self else { return }
                self.scriptQueue.async { [weak self] in
                    guard let self = self else { return }
                    let files = Self.readFinderSelectionPathsSync()
                    self.onPcSelectionChanged?(files)
                }
            }
            self.pollWorkItem = item
            DispatchQueue.main.asyncAfter(deadline: .now() + delay, execute: item)
        }
    }

    // MARK: - Window Hit-Testing (Quartz Top-Left Coordinates)

    private struct WindowHit {
        /// "desktop" | "finder" | "ignore"
        let kind: String
        let windowId: Int
        let windowName: String
    }

    private func quickClassifyWindowAt(quartzPoint pt: CGPoint) -> WindowHit {
        guard let list = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] else {
            return WindowHit(kind: "desktop", windowId: 0, windowName: "")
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
                return WindowHit(kind: "ignore", windowId: -1, windowName: "")
            }
            let ownerName = (info[kCGWindowOwnerName as String] as? String) ?? ""
            if ownerName == "Dock" || ownerName == "Window Server" || ownerName == "Control Center" || ownerName == "Notification Center" {
                return WindowHit(kind: "ignore", windowId: -1, windowName: "")
            }

            let winId = (info[kCGWindowNumber as String] as? Int) ?? 0
            let winName = (info[kCGWindowName as String] as? String) ?? ""
            if isFinderProcess(pid: ownerPid, ownerName: ownerName) {
                return WindowHit(kind: "finder", windowId: winId, windowName: winName)
            }
            // Any third-party app (QQ, WeChat, Safari, Chrome, etc.) is strictly ignored!
            return WindowHit(kind: "ignore", windowId: winId, windowName: winName)
        }

        // No normal layer-0 window covers this point -> user is pointing at macOS Desktop!
        return WindowHit(kind: "desktop", windowId: 0, windowName: "")
    }

    private func isFinderProcess(pid: Int32, ownerName: String) -> Bool {
        if ownerName == "Finder" || ownerName == "访达" { return true }
        if let app = NSRunningApplication(processIdentifier: pid), app.bundleIdentifier == "com.apple.finder" {
            return true
        }
        return false
    }

    private func peekHoverTarget(quartzPoint pt: CGPoint) -> DropTargetInfo {
        let hit = quickClassifyWindowAt(quartzPoint: pt)
        if hit.kind == "ignore" { return DropTargetInfo(kind: "ignore") }
        if hit.kind == "desktop" {
            return DropTargetInfo(kind: "desktop", path: AppConfig.desktopPath(), label: "桌面")
        }
        stateLock.lock()
        let cachedValid = (hit.windowId == hoverCacheWinId) && Date().timeIntervalSince(hoverCacheAt) < 0.8
        let cached = hoverCacheTarget
        stateLock.unlock()
        if cachedValid, let c = cached { return c }

        let resolved = resolveDropTarget(quartzPoint: pt)
        stateLock.lock()
        hoverCacheWinId = hit.windowId
        hoverCacheAt = Date()
        hoverCacheTarget = resolved
        stateLock.unlock()
        return resolved
    }

    private func resolveDropTarget(quartzPoint pt: CGPoint) -> DropTargetInfo {
        let hit = quickClassifyWindowAt(quartzPoint: pt)
        let desktop = AppConfig.desktopPath()
        let fallbackDir = config.effectiveFallbackDir()
        let fallbackLabel = (fallbackDir == desktop) ? "桌面" : ((fallbackDir as NSString).lastPathComponent)

        if hit.kind == "desktop" {
            return DropTargetInfo(kind: "desktop", path: desktop, label: "桌面")
        }
        if hit.kind == "finder" {
            if let folder = Self.queryFinderWindowFolderSync(preferredWindowName: hit.windowName) {
                let label = (folder as NSString).lastPathComponent
                return DropTargetInfo(kind: "explorer", path: folder, label: label.isEmpty ? folder : label)
            }
            return DropTargetInfo(kind: "explorer-virtual", path: fallbackDir, label: fallbackLabel)
        }
        return DropTargetInfo(kind: "ignore")
    }

    // MARK: - AppleScript Finder Queries (Always Called on scriptQueue)

    private static func readFinderSelectionPathsSync() -> [String] {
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
        guard let output = runAppleScript(scriptSource), !output.isEmpty else { return [] }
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

    private static func queryFinderWindowFolderSync(preferredWindowName: String) -> String? {
        let escapedName = preferredWindowName
            .replacingOccurrences(of: "\\", with: "\\\\")
            .replacingOccurrences(of: "\"", with: "\\\"")
        let scriptSource = """
        tell application "Finder"
            if not running then return ""
            try
                set targetName to "\(escapedName)"
                if targetName is not "" then
                    repeat with w in Finder windows
                        try
                            if (name of w as text) is targetName then
                                return POSIX path of (target of w as alias)
                            end if
                        end try
                    end repeat
                end if
                if (count of Finder windows) > 0 then
                    return POSIX path of (target of front Finder window as alias)
                end if
            on error
                return ""
            end try
            return ""
        end tell
        """
        guard let raw = runAppleScript(scriptSource) else { return nil }
        let cleaned = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !cleaned.isEmpty else { return nil }
        var isDir: ObjCBool = false
        if FileManager.default.fileExists(atPath: cleaned, isDirectory: &isDir) && isDir.boolValue {
            return cleaned
        }
        return nil
    }

    private static func runAppleScript(_ source: String) -> String? {
        guard let script = NSAppleScript(source: source) else { return nil }
        var errDict: NSDictionary?
        let desc = script.executeAndReturnError(&errDict)
        if errDict != nil { return nil }
        return desc.stringValue
    }
}
