import Foundation
import AppKit

public final class AppDelegate: NSObject, NSApplicationDelegate {
    public static let wakeNotificationName = Notification.Name("io.github.picospatiallink.mac.wake")

    private let config: AppConfig
    private let startHidden: Bool

    private var overlay: DragOverlayPanel!
    private var watcher: FinderWatcher!
    private var engine: BridgeEngine!
    private var settingsController: SettingsWindowController!

    private var statusItem: NSStatusItem?
    private var miStatus: NSMenuItem!
    private var miAutostart: NSMenuItem!

    public init(config: AppConfig, startHidden: Bool) {
        self.config = config
        self.startHidden = startHidden
        super.init()
    }

    public func applicationDidFinishLaunching(_ notification: Notification) {
        overlay = DragOverlayPanel()
        watcher = FinderWatcher(config: config)
        engine = BridgeEngine(config: config, watcher: watcher, overlay: overlay, forceAlwaysActive: false)

        watcher.onPcSelectionChanged = { [weak self] paths in self?.engine.onPcSelectionChanged(paths) }
        watcher.onVrSelectionHoverChanged = { [weak self] target in self?.engine.onVrSelectionHoverChanged(target) }
        watcher.onVrSelectionConfirmRequested = { [weak self] target in self?.engine.onVrSelectionConfirmRequested(target) }
        watcher.onVrSelectionCancelRequested = { [weak self] in self?.engine.onVrSelectionCancelRequested() }
        watcher.onVrPointerLeftDetected = { [weak self] in self?.engine.onVrPointerLeftDetected() }

        settingsController = SettingsWindowController(config: config, engine: engine)
        settingsController.onHideMenuBarChanged = { [weak self] hide in
            self?.setMenuBarVisible(!hide)
        }

        engine.authorizeDeviceCallback = { [weak self] deviceId, deviceName, remoteIp in
            return self?.promptAuthorizeDevice(deviceId: deviceId, deviceName: deviceName, remoteIp: remoteIp) ?? false
        }
        engine.onStatusChanged = { [weak self] snap in
            self?.handleStatusChanged(snap)
        }
        engine.onLogAppended = { [weak self] line in
            self?.settingsController.appendLog(line)
        }
        engine.onOpenSettingsRequested = { [weak self] in
            DispatchQueue.main.async {
                self?.settingsController.showAndBringToFront()
            }
        }

        setupMenuBar()
        setMenuBarVisible(!config.hideMenuBarWhenClosed)

        DistributedNotificationCenter.default().addObserver(
            self,
            selector: #selector(onWakeNotification),
            name: AppDelegate.wakeNotificationName,
            object: nil
        )

        if !startHidden {
            settingsController.showAndBringToFront()
        }
        engine.start()
    }

    public func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        settingsController.showAndBringToFront()
        return true
    }

    public func applicationWillTerminate(_ notification: Notification) {
        DistributedNotificationCenter.default().removeObserver(self)
        engine?.stop()
    }

    private func setupMenuBar() {
        let menu = NSMenu()
        miStatus = NSMenuItem(title: "状态：等待连接", action: nil, keyEquivalent: "")
        miStatus.isEnabled = false
        menu.addItem(miStatus)
        menu.addItem(NSMenuItem.separator())

        let miOpen = NSMenuItem(title: "打开主界面", action: #selector(onMenuOpenSettings), keyEquivalent: "")
        miOpen.target = self
        menu.addItem(miOpen)

        let miConn = NSMenuItem(title: "立即连接", action: #selector(onMenuConnectNow), keyEquivalent: "")
        miConn.target = self
        menu.addItem(miConn)

        miAutostart = NSMenuItem(title: "开机静默自启", action: #selector(onMenuToggleAutostart), keyEquivalent: "")
        miAutostart.target = self
        miAutostart.state = SystemSetup.isAutostartEnabled() ? .on : .off
        menu.addItem(miAutostart)

        let miClear = NSMenuItem(title: "清除已信任头显", action: #selector(onMenuClearTrusted), keyEquivalent: "")
        miClear.target = self
        menu.addItem(miClear)

        menu.addItem(NSMenuItem.separator())
        let miQuit = NSMenuItem(title: "退出", action: #selector(onMenuQuit), keyEquivalent: "q")
        miQuit.target = self
        menu.addItem(miQuit)

        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        item.menu = menu
        item.button?.image = buildMenuBarIcon(dotColor: NSColor(srgbRed: 0.58, green: 0.64, blue: 0.72, alpha: 1.0))
        item.button?.toolTip = "PICOSpacePro文件互传（等待连接）"
        self.statusItem = item
    }

    private func setMenuBarVisible(_ visible: Bool) {
        statusItem?.isVisible = visible
    }

    private func handleStatusChanged(_ snap: BridgeStatusSnapshot) {
        settingsController.updateBridgeStatus(snap)
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            if snap.sseClientCount > 0 {
                self.miStatus.title = "状态：已连接"
                self.statusItem?.button?.toolTip = "PICOSpacePro文件互传（已连接）"
                self.statusItem?.button?.image = self.buildMenuBarIcon(dotColor: NSColor(srgbRed: 0.20, green: 0.83, blue: 0.60, alpha: 1.0))
            } else if snap.active {
                self.miStatus.title = "状态：等待连接"
                self.statusItem?.button?.toolTip = "PICOSpacePro文件互传（等待连接）"
                self.statusItem?.button?.image = self.buildMenuBarIcon(dotColor: NSColor(srgbRed: 0.15, green: 0.73, blue: 1.0, alpha: 1.0))
            } else {
                self.miStatus.title = "状态：休眠待命"
                self.statusItem?.button?.toolTip = "PICOSpacePro文件互传（等待连接）"
                self.statusItem?.button?.image = self.buildMenuBarIcon(dotColor: NSColor(srgbRed: 0.58, green: 0.64, blue: 0.72, alpha: 1.0))
            }
            self.miAutostart.state = SystemSetup.isAutostartEnabled() ? .on : .off
        }
    }

    private func promptAuthorizeDevice(deviceId: String, deviceName: String, remoteIp: String) -> Bool {
        let sem = DispatchSemaphore(value: 0)
        var allowed = false
        settingsController.showPairRequest(deviceName: deviceName, remoteIp: remoteIp) { decision in
            allowed = decision
            sem.signal()
        }
        _ = sem.wait(timeout: .now() + 42.0)
        return allowed
    }

    private func buildMenuBarIcon(dotColor: NSColor) -> NSImage {
        let size = NSSize(width: 18, height: 18)
        let img = NSImage(size: size, flipped: false) { rect in
            // Crisp folder glyph + live connection status dot
            let folderPath = NSBezierPath()
            folderPath.move(to: NSPoint(x: 2, y: 4))
            folderPath.line(to: NSPoint(x: 15, y: 4))
            folderPath.line(to: NSPoint(x: 15, y: 12.5))
            folderPath.line(to: NSPoint(x: 8.5, y: 12.5))
            folderPath.line(to: NSPoint(x: 7, y: 14.5))
            folderPath.line(to: NSPoint(x: 2, y: 14.5))
            folderPath.close()

            NSColor(srgbRed: 0.96, green: 0.72, blue: 0.12, alpha: 1.0).setFill()
            folderPath.fill()

            // Bidirectional mini arrows inside folder
            NSColor.white.setStroke()
            let arrow = NSBezierPath()
            arrow.lineWidth = 1.2
            arrow.move(to: NSPoint(x: 5, y: 9.5))
            arrow.line(to: NSPoint(x: 12, y: 9.5))
            arrow.move(to: NSPoint(x: 5, y: 6.8))
            arrow.line(to: NSPoint(x: 12, y: 6.8))
            arrow.stroke()

            // Status indicator dot at bottom-right
            let ring = NSBezierPath(ovalIn: NSRect(x: 11.5, y: 1.5, width: 6.2, height: 6.2))
            NSColor(srgbRed: 0.08, green: 0.10, blue: 0.15, alpha: 0.95).setFill()
            ring.fill()

            let dot = NSBezierPath(ovalIn: NSRect(x: 12.6, y: 2.6, width: 4.0, height: 4.0))
            dotColor.setFill()
            dot.fill()
            return true
        }
        img.isTemplate = false
        return img
    }

    @objc private func onWakeNotification() {
        DispatchQueue.main.async { [weak self] in
            self?.settingsController.showAndBringToFront()
        }
    }

    @objc private func onMenuOpenSettings() {
        settingsController.showAndBringToFront()
    }

    @objc private func onMenuConnectNow() {
        engine.forceProbeNow()
    }

    @objc private func onMenuToggleAutostart() {
        let next = !SystemSetup.isAutostartEnabled()
        _ = SystemSetup.setAutostart(next)
        miAutostart.state = SystemSetup.isAutostartEnabled() ? .on : .off
        settingsController.refreshEnvironmentUI()
    }

    @objc private func onMenuClearTrusted() {
        engine.revokeAllTrustedDevices()
        let alert = NSAlert()
        alert.messageText = "已清除所有已信任头显"
        alert.informativeText = "已立即断开现有连接并轮换令牌，下次连接时需重新授权。"
        alert.addButton(withTitle: "好的")
        alert.runModal()
    }

    @objc private func onMenuQuit() {
        engine.stop()
        NSApp.terminate(nil)
    }
}
