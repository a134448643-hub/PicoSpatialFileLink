import Foundation
import AppKit
import Darwin

// Never crash when a peer closes a TCP/SSE socket mid-write
signal(SIGPIPE, SIG_IGN)

private func argValue(_ flag: String, in args: [String]) -> String? {
    guard let idx = args.firstIndex(of: flag), idx + 1 < args.count else { return nil }
    return args[idx + 1]
}

let args = CommandLine.arguments
let argSet = Set(args.dropFirst())

// 1. CLI --probe mode (non-invasive JSON status inspection)
if argSet.contains("--probe") {
    let config = AppConfig.load(customConfigPath: argValue("--config", in: args))
    let env = SystemSetup.inspectEnvironment(config: config)
    let payload: [String: Any] = [
        "ok": true,
        "platform": "macos",
        "configPath": config.configPath,
        "pcPort": config.pcPort,
        "vrPort": config.vrPort,
        "udpDiscoveryPort": config.udpDiscoveryPort,
        "localLanIps": env.localLanIps,
        "accessibilityGranted": env.accessibilityGranted,
        "finderAutomation": env.finderAutomation.rawValue,
        "autostartEnabled": env.autostartEnabled,
        "picoConnectRunning": SystemSetup.isPicoConnectRunning()
    ]
    if let data = try? JSONSerialization.data(withJSONObject: payload, options: []),
       let line = String(data: data, encoding: .utf8) {
        print(line)
    }
    exit(0)
}

// 2. CLI --headless-test mode for automated macOS CI protocol verification
if argSet.contains("--headless-test") {
    let customConfigPath = argValue("--config", in: args)
    let config = AppConfig.load(customConfigPath: customConfigPath)
    if let pStr = argValue("--port", in: args), let p = Int(pStr) { config.pcPort = p }
    if let uStr = argValue("--udp-port", in: args), let u = Int(uStr) { config.udpDiscoveryPort = u }
    if let outDir = argValue("--out-dir", in: args) { config.fallbackDropDir = outDir }
    config.enableUdpDiscovery = !argSet.contains("--no-udp")

    let watcher = NullSelectionWatcher()
    let overlay = NullOverlayPresenter()
    let engine = BridgeEngine(config: config, watcher: watcher, overlay: overlay, forceAlwaysActive: true, enableTestRoutes: true)

    let autoApprove = argSet.contains("--auto-approve-pair")
    let autoDeny = argSet.contains("--auto-deny-pair")
    engine.authorizeDeviceCallback = { _, _, _ in
        if autoDeny { return false }
        return autoApprove
    }
    engine.onLogAppended = { line in
        fputs(line + "\n", stderr)
    }
    engine.onOpenSettingsRequested = {
        fputs("[EVENT] open-settings\n", stderr)
    }

    engine.start()
    // Print ready marker for test harness
    print("READY port=\(engine.currentPort)")
    fflush(stdout)
    RunLoop.main.run()
    exit(0)
}

// 3. Normal GUI Mode with single-instance wake guard
let startHidden = argSet.contains("--background")
if let myBundleId = Bundle.main.bundleIdentifier, !myBundleId.isEmpty {
    let myPid = ProcessInfo.processInfo.processIdentifier
    let others = NSRunningApplication.runningApplications(withBundleIdentifier: myBundleId)
        .filter { $0.processIdentifier != myPid }
    if !others.isEmpty {
        if !startHidden {
            DistributedNotificationCenter.default().postNotificationName(
                AppDelegate.wakeNotificationName,
                object: nil,
                userInfo: nil,
                deliverImmediately: true
            )
        }
        exit(0)
    }
}

let config = AppConfig.load()
let app = NSApplication.shared
app.setActivationPolicy(.accessory)
let delegate = AppDelegate(config: config, startHidden: startHidden)
app.delegate = delegate
app.run()
