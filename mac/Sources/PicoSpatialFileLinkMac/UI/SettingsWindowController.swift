import Foundation
import AppKit

public final class SettingsWindowController: NSWindowController, NSWindowDelegate {
    public var onHideMenuBarChanged: ((Bool) -> Void)?

    private let config: AppConfig
    private let engine: BridgeEngine
    private var logBuffer: [String] = []
    private var awaitingPairedSseUntil: Date = .distantPast

    // Pair prompt state
    private var pairActive = false
    private var pairSecondsLeft = 38
    private var pairRemoteIp = ""
    private var pairTimer: Timer?
    private var pairDecisionCallback: ((Bool) -> Void)?

    // Colors matching Windows dark theme
    private let bgColor = NSColor(srgbRed: 0.055, green: 0.071, blue: 0.106, alpha: 1.0)
    private let heroBg = NSColor(srgbRed: 0.094, green: 0.125, blue: 0.188, alpha: 1.0)
    private let cardBg = NSColor(srgbRed: 0.086, green: 0.110, blue: 0.161, alpha: 1.0)
    private let pairBg = NSColor(srgbRed: 0.094, green: 0.188, blue: 0.322, alpha: 1.0)
    private let logBg = NSColor(srgbRed: 0.063, green: 0.078, blue: 0.118, alpha: 1.0)
    private let textPrimary = NSColor(srgbRed: 0.957, green: 0.973, blue: 1.0, alpha: 1.0)
    private let textMuted = NSColor(srgbRed: 0.573, green: 0.635, blue: 0.737, alpha: 1.0)
    private let accentCyan = NSColor(srgbRed: 0.149, green: 0.733, blue: 1.0, alpha: 1.0)
    private let accentGreen = NSColor(srgbRed: 0.204, green: 0.827, blue: 0.600, alpha: 1.0)
    private let accentAmber = NSColor(srgbRed: 0.984, green: 0.749, blue: 0.141, alpha: 1.0)

    // UI Controls
    private var statusDotView: NSView!
    private var lblStatusTitle: NSTextField!
    private var lblLanInfo: NSTextField!
    private var lblSubHint: NSTextField!
    private var btnConnect: NSButton!
    private var btnAbout: NSButton!

    private var pairCard: NSView!
    private var lblPairTitle: NSTextField!
    private var lblPairSub: NSTextField!
    private var btnPairAllow: NSButton!
    private var btnPairDeny: NSButton!

    private var badgeAx: NSTextField!
    private var btnAx: NSButton!
    private var badgeAuto: NSTextField!
    private var btnAuto: NSButton!
    private var swAutostart: NSSwitch!
    private var swHideMenu: NSSwitch!

    private var lblFallbackDir: NSTextField!
    private var txtLog: NSTextView!

    public init(config: AppConfig, engine: BridgeEngine) {
        self.config = config
        self.engine = engine

        let win = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 540, height: 548),
            styleMask: [.titled, .closable, .miniaturizable],
            backing: .buffered,
            defer: false
        )
        win.title = "PICOSpacePro文件互传 (macOS Beta)"
        win.appearance = NSAppearance(named: .darkAqua)
        win.backgroundColor = bgColor
        win.isReleasedWhenClosed = false
        win.titlebarAppearsTransparent = false

        super.init(window: win)
        win.delegate = self
        buildUI()
        refreshEnvironmentUI()
        updateBridgeStatus(engine.getSnapshot())
    }

    required init?(coder: NSCoder) {
        fatalError("init(coder:) has not been implemented")
    }

    public func showAndBringToFront() {
        guard let win = window else { return }
        if !win.isVisible {
            centerOnMouseScreen(win)
        }
        refreshEnvironmentUI()
        updateBridgeStatus(engine.getSnapshot())
        NSApp.activate(ignoringOtherApps: true)
        win.makeKeyAndOrderFront(nil)
        win.orderFrontRegardless()
    }

    public func windowDidBecomeKey(_ notification: Notification) {
        refreshEnvironmentUI()
        updateBridgeStatus(engine.getSnapshot())
    }

    public func windowShouldClose(_ sender: NSWindow) -> Bool {
        sender.orderOut(nil)
        return false
    }

    private func centerOnMouseScreen(_ win: NSWindow) {
        let mouse = NSEvent.mouseLocation
        let scr = NSScreen.screens.first(where: { $0.frame.contains(mouse) }) ?? NSScreen.main ?? NSScreen.screens.first
        guard let area = scr?.visibleFrame else {
            win.center()
            return
        }
        let x = area.minX + (area.width - win.frame.width) / 2
        let y = area.minY + (area.height - win.frame.height) / 2
        win.setFrameOrigin(NSPoint(x: round(x), y: round(y)))
    }

    // MARK: - Build Dark Card UI

    private func buildUI() {
        guard let root = window?.contentView else { return }
        root.wantsLayer = true
        root.layer?.backgroundColor = bgColor.cgColor

        let pad: CGFloat = 18
        let cardW: CGFloat = 540 - pad * 2
        var yTop: CGFloat = 548 - 16 // AppKit bottom-left coordinates

        // ===== Card 1: Connection Hero =====
        let heroH: CGFloat = 104
        yTop -= heroH
        let heroCard = makeCard(frame: NSRect(x: pad, y: yTop, width: cardW, height: heroH), bg: heroBg, border: NSColor(srgbRed: 0.188, green: 0.259, blue: 0.384, alpha: 1.0))
        root.addSubview(heroCard)

        statusDotView = NSView(frame: NSRect(x: 18, y: heroH - 32, width: 12, height: 12))
        statusDotView.wantsLayer = true
        statusDotView.layer?.cornerRadius = 6
        statusDotView.layer?.backgroundColor = NSColor.gray.cgColor
        heroCard.addSubview(statusDotView)

        lblStatusTitle = makeLabel("等待连接", size: 15, weight: .bold, color: textPrimary, frame: NSRect(x: 38, y: heroH - 38, width: cardW - 196, height: 24))
        heroCard.addSubview(lblStatusTitle)

        btnConnect = makeActionButton("立即连接", primary: true, frame: NSRect(x: cardW - 148, y: heroH - 42, width: 92, height: 30), action: #selector(onConnectClicked))
        heroCard.addSubview(btnConnect)

        btnAbout = makeActionButton("!", primary: false, frame: NSRect(x: cardW - 48, y: heroH - 42, width: 32, height: 30), action: #selector(onAboutClicked))
        heroCard.addSubview(btnAbout)

        lblLanInfo = makeLabel("本机：检测中…", size: 11.5, weight: .regular, color: NSColor(srgbRed: 0.486, green: 0.761, blue: 0.941, alpha: 1.0), frame: NSRect(x: 38, y: heroH - 64, width: cardW - 56, height: 18), mono: true)
        heroCard.addSubview(lblLanInfo)

        lblSubHint = makeLabel("支持桌面与 Finder 文件夹双向文件互传 · 端口 19765", size: 11, weight: .regular, color: textMuted, frame: NSRect(x: 38, y: 12, width: cardW - 56, height: 18))
        heroCard.addSubview(lblSubHint)

        // ===== Inline Pairing Overlay Card (covers Card 1 cleanly when awaiting approval) =====
        pairCard = makeCard(frame: heroCard.frame, bg: pairBg, border: accentCyan)
        pairCard.isHidden = true
        lblPairTitle = makeLabel("头显请求连接", size: 14, weight: .bold, color: textPrimary, frame: NSRect(x: 18, y: heroH - 34, width: cardW - 36, height: 22))
        lblPairSub = makeLabel("允许互传并记住此设备？", size: 11.5, weight: .regular, color: NSColor(srgbRed: 0.73, green: 0.88, blue: 1.0, alpha: 1.0), frame: NSRect(x: 18, y: 16, width: cardW - 210, height: 42))
        lblPairSub.maximumNumberOfLines = 2
        btnPairAllow = makeActionButton("允许并记住", primary: true, frame: NSRect(x: cardW - 188, y: 20, width: 100, height: 30), action: #selector(onPairAllow))
        btnPairDeny = makeActionButton("拒绝", primary: false, frame: NSRect(x: cardW - 80, y: 20, width: 64, height: 30), action: #selector(onPairDeny))
        pairCard.addSubview(lblPairTitle)
        pairCard.addSubview(lblPairSub)
        pairCard.addSubview(btnPairAllow)
        pairCard.addSubview(btnPairDeny)
        root.addSubview(pairCard)

        // ===== Card 2: macOS Permissions + Startup Toggles =====
        let permH: CGFloat = 148
        yTop -= (12 + permH)
        let permCard = makeCard(frame: NSRect(x: pad, y: yTop, width: cardW, height: permH), bg: cardBg, border: NSColor(srgbRed: 0.165, green: 0.212, blue: 0.298, alpha: 1.0))
        root.addSubview(permCard)

        permCard.addSubview(makeLabel("辅助功能（全局点击确认）", size: 12.5, weight: .semibold, color: textPrimary, frame: NSRect(x: 18, y: permH - 34, width: 170, height: 22)))
        badgeAx = makeBadge("未授权", frame: NSRect(x: 194, y: permH - 33, width: 72, height: 20))
        permCard.addSubview(badgeAx)
        btnAx = makeActionButton("前往授权", primary: true, frame: NSRect(x: cardW - 108, y: permH - 38, width: 92, height: 28), action: #selector(onRequestAccessibility))
        permCard.addSubview(btnAx)

        permCard.addSubview(makeLabel("自动化（读取访达选中）", size: 12.5, weight: .semibold, color: textPrimary, frame: NSRect(x: 18, y: permH - 72, width: 170, height: 22)))
        badgeAuto = makeBadge("未授权", frame: NSRect(x: 194, y: permH - 71, width: 72, height: 20))
        permCard.addSubview(badgeAuto)
        btnAuto = makeActionButton("触发授权", primary: false, frame: NSRect(x: cardW - 108, y: permH - 76, width: 92, height: 28), action: #selector(onRequestAutomation))
        permCard.addSubview(btnAuto)

        let div = NSView(frame: NSRect(x: 16, y: 52, width: cardW - 32, height: 1))
        div.wantsLayer = true
        div.layer?.backgroundColor = NSColor(srgbRed: 0.15, green: 0.19, blue: 0.27, alpha: 1.0).cgColor
        permCard.addSubview(div)

        swAutostart = NSSwitch(frame: NSRect(x: 18, y: 14, width: 42, height: 24))
        swAutostart.target = self
        swAutostart.action = #selector(onToggleAutostart)
        permCard.addSubview(swAutostart)
        permCard.addSubview(makeLabel("开机静默自启", size: 12.5, weight: .regular, color: textPrimary, frame: NSRect(x: 68, y: 16, width: 120, height: 20)))

        swHideMenu = NSSwitch(frame: NSRect(x: cardW / 2 + 12, y: 14, width: 42, height: 24))
        swHideMenu.target = self
        swHideMenu.action = #selector(onToggleHideMenu)
        permCard.addSubview(swHideMenu)
        permCard.addSubview(makeLabel("关闭后隐藏菜单栏图标", size: 12.5, weight: .regular, color: textPrimary, frame: NSRect(x: cardW / 2 + 62, y: 16, width: 156, height: 20)))

        // ===== Card 3: Default Save Path =====
        let pathH: CGFloat = 64
        yTop -= (12 + pathH)
        let pathCard = makeCard(frame: NSRect(x: pad, y: yTop, width: cardW, height: pathH), bg: cardBg, border: NSColor(srgbRed: 0.165, green: 0.212, blue: 0.298, alpha: 1.0))
        root.addSubview(pathCard)

        pathCard.addSubview(makeLabel("默认保存路径", size: 12.5, weight: .semibold, color: textPrimary, frame: NSRect(x: 18, y: 34, width: 140, height: 20)))
        lblFallbackDir = makeLabel(displayFallbackDir(), size: 11.5, weight: .regular, color: textMuted, frame: NSRect(x: 18, y: 12, width: cardW - 216, height: 18))
        pathCard.addSubview(lblFallbackDir)
        pathCard.addSubview(makeActionButton("更改目录", primary: false, frame: NSRect(x: cardW - 190, y: 18, width: 82, height: 28), action: #selector(onPickDir)))
        pathCard.addSubview(makeActionButton("打开目录", primary: false, frame: NSRect(x: cardW - 100, y: 18, width: 82, height: 28), action: #selector(onOpenDir)))

        // ===== Card 4: Live Log + Copy Diagnostic Log =====
        yTop -= 28
        root.addSubview(makeLabel("实时诊断日志", size: 11.5, weight: .medium, color: textMuted, frame: NSRect(x: pad + 4, y: yTop, width: 120, height: 18)))
        let btnCopyLog = makeActionButton("复制诊断日志", primary: false, frame: NSRect(x: pad + cardW - 102, y: yTop - 3, width: 102, height: 24), action: #selector(onCopyDiagnostics))
        root.addSubview(btnCopyLog)

        let footH: CGFloat = 20
        let logH = max(100, yTop - footH - 22)
        let logY = footH + 14
        let logCard = makeCard(frame: NSRect(x: pad, y: logY, width: cardW, height: logH), bg: logBg, border: NSColor(srgbRed: 0.141, green: 0.180, blue: 0.259, alpha: 1.0))
        root.addSubview(logCard)

        let scroll = NSScrollView(frame: NSRect(x: 8, y: 8, width: cardW - 16, height: logH - 16))
        scroll.hasVerticalScroller = true
        scroll.drawsBackground = false
        let tv = NSTextView(frame: scroll.bounds)
        tv.isEditable = false
        tv.isSelectable = true
        tv.drawsBackground = false
        tv.isVerticallyResizable = true
        tv.isHorizontallyResizable = false
        tv.minSize = NSSize(width: 0, height: scroll.bounds.height)
        tv.maxSize = NSSize(width: CGFloat.greatestFiniteMagnitude, height: CGFloat.greatestFiniteMagnitude)
        tv.textContainer?.widthTracksTextView = true
        tv.textContainer?.containerSize = NSSize(width: scroll.bounds.width, height: CGFloat.greatestFiniteMagnitude)
        tv.font = NSFont.monospacedSystemFont(ofSize: 11, weight: .regular)
        tv.textColor = NSColor(srgbRed: 0.659, green: 0.729, blue: 0.839, alpha: 1.0)
        tv.autoresizingMask = [.width]
        scroll.documentView = tv
        logCard.addSubview(scroll)
        txtLog = tv

        let lblFoot = makeLabel("关闭窗口后后台静默运行 · 头显左下角点击「已联动」可随时唤出此窗口", size: 10.5, weight: .regular, color: NSColor(srgbRed: 0.42, green: 0.48, blue: 0.57, alpha: 1.0), frame: NSRect(x: pad, y: 8, width: cardW, height: 16))
        lblFoot.alignment = .center
        root.addSubview(lblFoot)
    }

    private func makeCard(frame: NSRect, bg: NSColor, border: NSColor) -> NSView {
        let v = NSView(frame: frame)
        v.wantsLayer = true
        v.layer?.backgroundColor = bg.cgColor
        v.layer?.cornerRadius = 14
        v.layer?.borderWidth = 1
        v.layer?.borderColor = border.cgColor
        return v
    }

    private func makeLabel(_ text: String, size: CGFloat, weight: NSFont.Weight, color: NSColor, frame: NSRect, mono: Bool = false) -> NSTextField {
        let tf = NSTextField(labelWithString: text)
        tf.frame = frame
        tf.font = mono ? NSFont.monospacedSystemFont(ofSize: size, weight: weight) : NSFont.systemFont(ofSize: size, weight: weight)
        tf.textColor = color
        tf.lineBreakMode = .byTruncatingTail
        return tf
    }

    private func makeBadge(_ text: String, frame: NSRect) -> NSTextField {
        let tf = NSTextField(labelWithString: text)
        tf.frame = frame
        tf.alignment = .center
        tf.font = NSFont.systemFont(ofSize: 11, weight: .bold)
        tf.wantsLayer = true
        tf.layer?.cornerRadius = 10
        return tf
    }

    private func makeActionButton(_ title: String, primary: Bool, frame: NSRect, action: Selector) -> NSButton {
        let btn = NSButton(title: title, target: self, action: action)
        btn.frame = frame
        btn.bezelStyle = .rounded
        btn.isBordered = false
        btn.wantsLayer = true
        btn.layer?.cornerRadius = frame.height / 2
        btn.font = NSFont.systemFont(ofSize: 12, weight: .semibold)
        styleButton(btn, title: title, primary: primary, success: false)
        return btn
    }

    private func styleButton(_ btn: NSButton, title: String? = nil, primary: Bool, success: Bool) {
        let fg: NSColor
        if success {
            btn.layer?.backgroundColor = NSColor(srgbRed: 0.08, green: 0.50, blue: 0.37, alpha: 1.0).cgColor
            btn.layer?.borderWidth = 1
            btn.layer?.borderColor = accentGreen.cgColor
            fg = .white
        } else if primary {
            btn.layer?.backgroundColor = accentCyan.cgColor
            btn.layer?.borderWidth = 0
            fg = NSColor(srgbRed: 0.04, green: 0.07, blue: 0.11, alpha: 1.0)
        } else {
            btn.layer?.backgroundColor = NSColor(srgbRed: 0.12, green: 0.15, blue: 0.22, alpha: 1.0).cgColor
            btn.layer?.borderWidth = 1
            btn.layer?.borderColor = NSColor(srgbRed: 0.22, green: 0.27, blue: 0.36, alpha: 1.0).cgColor
            fg = textPrimary
        }
        let text = title ?? btn.attributedTitle.string
        let effectiveText = text.isEmpty ? btn.title : text
        let para = NSMutableParagraphStyle()
        para.alignment = .center
        btn.attributedTitle = NSAttributedString(string: effectiveText, attributes: [
            .foregroundColor: fg,
            .font: NSFont.systemFont(ofSize: 12, weight: .semibold),
            .paragraphStyle: para
        ])
    }

    // MARK: - Live Updates

    public func refreshEnvironmentUI() {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            let env = SystemSetup.inspectEnvironment(config: self.config)
            self.swAutostart.state = env.autostartEnabled ? .on : .off
            self.swHideMenu.state = self.config.hideMenuBarWhenClosed ? .on : .off

            if env.accessibilityGranted {
                self.badgeAx.stringValue = "已授权"
                self.badgeAx.textColor = self.accentGreen
                self.badgeAx.layer?.backgroundColor = NSColor(srgbRed: 0.08, green: 0.20, blue: 0.18, alpha: 1.0).cgColor
                self.styleButton(self.btnAx, title: "查看设置", primary: false, success: false)
            } else {
                self.badgeAx.stringValue = "未授权"
                self.badgeAx.textColor = self.accentAmber
                self.badgeAx.layer?.backgroundColor = NSColor(srgbRed: 0.23, green: 0.18, blue: 0.09, alpha: 1.0).cgColor
                self.styleButton(self.btnAx, title: "前往授权", primary: true, success: false)
            }

            switch env.finderAutomation {
            case .granted:
                self.badgeAuto.stringValue = "已授权"
                self.badgeAuto.textColor = self.accentGreen
                self.badgeAuto.layer?.backgroundColor = NSColor(srgbRed: 0.08, green: 0.20, blue: 0.18, alpha: 1.0).cgColor
                self.styleButton(self.btnAuto, title: "查看设置", primary: false, success: false)
            case .denied:
                self.badgeAuto.stringValue = "已拒绝"
                self.badgeAuto.textColor = self.accentAmber
                self.badgeAuto.layer?.backgroundColor = NSColor(srgbRed: 0.23, green: 0.18, blue: 0.09, alpha: 1.0).cgColor
                self.styleButton(self.btnAuto, title: "打开设置", primary: true, success: false)
            default:
                self.badgeAuto.stringValue = "待授权"
                self.badgeAuto.textColor = self.accentAmber
                self.badgeAuto.layer?.backgroundColor = NSColor(srgbRed: 0.23, green: 0.18, blue: 0.09, alpha: 1.0).cgColor
                self.styleButton(self.btnAuto, title: "触发授权", primary: true, success: false)
            }

            self.lblFallbackDir.stringValue = self.displayFallbackDir()
        }
    }

    public func updateBridgeStatus(_ snap: BridgeStatusSnapshot) {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            if snap.sseClientCount > 0 {
                self.awaitingPairedSseUntil = .distantPast
                self.statusDotView.layer?.backgroundColor = self.accentGreen.cgColor
                self.lblStatusTitle.stringValue = snap.peerDeviceName.isEmpty ? "已连接" : "已连接 · \(snap.peerDeviceName)"
                self.styleButton(self.btnConnect, title: "已连接", primary: false, success: true)
            } else if Date() < self.awaitingPairedSseUntil {
                self.statusDotView.layer?.backgroundColor = self.accentCyan.cgColor
                self.lblStatusTitle.stringValue = "已授权 · 正在连接…"
                self.styleButton(self.btnConnect, title: "连接中…", primary: false, success: false)
            } else if snap.active {
                self.statusDotView.layer?.backgroundColor = self.accentCyan.cgColor
                self.lblStatusTitle.stringValue = "等待连接"
                self.styleButton(self.btnConnect, title: "立即连接", primary: true, success: false)
            } else {
                self.statusDotView.layer?.backgroundColor = NSColor(srgbRed: 0.46, green: 0.52, blue: 0.61, alpha: 1.0).cgColor
                self.lblStatusTitle.stringValue = "等待连接"
                self.styleButton(self.btnConnect, title: "立即连接", primary: true, success: false)
            }

            let pcIpText = snap.localLanIps.isEmpty ? "未检测到局域网 IP" : snap.localLanIps.joined(separator: ", ")
            let vrIpText = snap.headsetIps.isEmpty ? "" : "  |  头显 " + snap.headsetIps.joined(separator: ", ")
            self.lblLanInfo.stringValue = "本机 \(pcIpText)\(vrIpText)"
            self.lblSubHint.stringValue = "支持桌面与 Finder 文件夹双向文件互传 · 端口 \(snap.activePcPort)"
        }
    }

    public func showPairRequest(deviceName: String, remoteIp: String, onDecision: @escaping (Bool) -> Void) {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else {
                onDecision(false)
                return
            }
            self.completePairRequest(allowed: false)
            self.pairDecisionCallback = onDecision
            self.pairRemoteIp = remoteIp.isEmpty ? "局域网" : remoteIp
            self.pairSecondsLeft = 38
            self.pairActive = true
            let name = deviceName.isEmpty ? "PICO 头显" : deviceName
            self.lblPairTitle.stringValue = "头显「\(name)」请求连接"
            self.lblPairSub.stringValue = "来自 \(self.pairRemoteIp) · 允许互传并记住？（38s 后自动拒绝）"
            self.pairCard.isHidden = false
            self.window?.level = .floating
            self.showAndBringToFront()

            self.pairTimer?.invalidate()
            self.pairTimer = Timer.scheduledTimer(withTimeInterval: 1.0, repeats: true) { [weak self] _ in
                guard let self = self else { return }
                self.pairSecondsLeft -= 1
                if self.pairSecondsLeft <= 0 {
                    self.completePairRequest(allowed: false)
                } else {
                    self.lblPairSub.stringValue = "来自 \(self.pairRemoteIp) · 允许互传并记住？（\(self.pairSecondsLeft)s 后自动拒绝）"
                }
            }
            self.appendLog("头显「\(name)」(\(self.pairRemoteIp)) 请求配对，请在顶部点击「允许并记住」")
        }
    }

    private func completePairRequest(allowed: Bool) {
        guard pairActive || pairDecisionCallback != nil else { return }
        let cb = pairDecisionCallback
        pairDecisionCallback = nil
        pairActive = false
        pairTimer?.invalidate()
        pairTimer = nil

        if allowed {
            awaitingPairedSseUntil = Date().addingTimeInterval(6.0)
        } else {
            awaitingPairedSseUntil = .distantPast
        }
        pairCard.isHidden = true
        window?.level = .normal
        updateBridgeStatus(engine.getSnapshot())
        cb?(allowed)
    }

    public func appendLog(_ line: String) {
        guard !line.isEmpty else { return }
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.logBuffer.append(line)
            if self.logBuffer.count > 80 { self.logBuffer.removeFirst() }
            self.txtLog.string = self.logBuffer.joined(separator: "\n")
            self.txtLog.scrollToEndOfDocument(nil)
        }
    }

    private func displayFallbackDir() -> String {
        let fm = FileManager.default
        var isDir: ObjCBool = false
        if !config.fallbackDropDir.isEmpty && fm.fileExists(atPath: config.fallbackDropDir, isDirectory: &isDir) && isDir.boolValue {
            return config.fallbackDropDir
        }
        return "macOS 桌面（默认）"
    }

    // MARK: - Button Actions

    @objc private func onConnectClicked() {
        engine.forceProbeNow()
        refreshEnvironmentUI()
    }

    @objc private func onAboutClicked() {
        let alert = NSAlert()
        alert.messageText = "关于 PICOSpacePro文件互传 (macOS Beta)"
        alert.informativeText = "本项目由 UEXM（B站晓梦 · 一名VR个人开发者）个人开发的免费开源项目（MIT License）。\n\n联系方式：\nQQ：1072858513\n微信：a1072858513\n邮箱：a134448643@gmail.com"
        alert.addButton(withTitle: "好的")
        if let win = window {
            alert.beginSheetModal(for: win, completionHandler: nil)
        } else {
            alert.runModal()
        }
    }

    @objc private func onPairAllow() {
        completePairRequest(allowed: true)
    }

    @objc private func onPairDeny() {
        completePairRequest(allowed: false)
    }

    @objc private func onRequestAccessibility() {
        _ = SystemSetup.isAccessibilityGranted(prompt: true)
        SystemSetup.openAccessibilitySettings()
        appendLog("已打开「系统设置 → 隐私与安全性 → 辅助功能」，请勾选 PICOSpacePro文件互传")
    }

    @objc private func onRequestAutomation() {
        let state = SystemSetup.checkFinderAutomationPermission(prompt: true)
        if state == .denied {
            SystemSetup.openAutomationSettings()
            appendLog("请在「系统设置 → 隐私与安全性 → 自动化」中允许本应用控制访达 (Finder)")
        } else if state == .granted {
            appendLog("访达 (Finder) 自动化权限已就绪")
        } else {
            SystemSetup.openAutomationSettings()
        }
        refreshEnvironmentUI()
    }

    @objc private func onToggleAutostart() {
        let desired = (swAutostart.state == .on)
        _ = SystemSetup.setAutostart(desired)
        refreshEnvironmentUI()
    }

    @objc private func onToggleHideMenu() {
        config.hideMenuBarWhenClosed = (swHideMenu.state == .on)
        config.save()
        onHideMenuBarChanged?(config.hideMenuBarWhenClosed)
    }

    @objc private func onPickDir() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.allowsMultipleSelection = false
        panel.prompt = "选择默认保存目录"
        if panel.runModal() == .OK, let url = panel.url {
            config.fallbackDropDir = url.path
            config.save()
            lblFallbackDir.stringValue = displayFallbackDir()
            appendLog("已更新默认保存路径：\(url.path)")
        }
    }

    @objc private func onOpenDir() {
        let dir = config.effectiveFallbackDir()
        NSWorkspace.shared.open(URL(fileURLWithPath: dir))
    }

    @objc private func onCopyDiagnostics() {
        let env = SystemSetup.inspectEnvironment(config: config)
        let snap = engine.getSnapshot()
        let report = """
        === PICOSpacePro文件互传 macOS Beta 诊断报告 ===
        macOS: \(ProcessInfo.processInfo.operatingSystemVersionString)
        Port: \(snap.activePcPort) (active=\(snap.active), sse=\(snap.sseClientCount), pico=\(snap.picoConnectRunning))
        LAN IPs: \(snap.localLanIps.joined(separator: ", "))
        Headset IPs: \(snap.headsetIps.joined(separator: ", "))
        Accessibility: \(env.accessibilityGranted)
        Finder Automation: \(env.finderAutomation.rawValue)
        --- Recent Logs ---
        \(logBuffer.joined(separator: "\n"))
        """
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(report, forType: .string)
        appendLog("已复制诊断日志到剪贴板，可直接发给作者定位问题")
    }
}
