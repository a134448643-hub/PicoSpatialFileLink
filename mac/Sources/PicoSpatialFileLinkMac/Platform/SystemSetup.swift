import Foundation
import AppKit
import ApplicationServices

public enum AutomationPermissionState: String {
    case granted
    case denied
    case notDetermined
    case targetNotRunning
}

public struct MacEnvironmentStatus {
    public var accessibilityGranted: Bool
    public var finderAutomation: AutomationPermissionState
    public var autostartEnabled: Bool
    public var localLanIps: [String]
}

public enum SystemSetup {
    private static let launchAgentLabel = "io.github.picospatiallink.mac"

    public static func launchAgentPlistPath() -> String {
        let dir = (NSHomeDirectory() as NSString).appendingPathComponent("Library/LaunchAgents")
        return (dir as NSString).appendingPathComponent("\(launchAgentLabel).plist")
    }

    public static func currentExecutablePath() -> String {
        return Bundle.main.executablePath ?? CommandLine.arguments.first ?? ""
    }

    public static func isAccessibilityGranted(prompt: Bool = false) -> Bool {
        let key = kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String
        let opts = [key: prompt] as CFDictionary
        return AXIsProcessTrustedWithOptions(opts)
    }

    public static func openAccessibilitySettings() {
        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility") {
            NSWorkspace.shared.open(url)
        }
    }

    public static func checkFinderAutomationPermission(prompt: Bool = false) -> AutomationPermissionState {
        let bundleId = "com.apple.finder"
        guard let data = bundleId.data(using: .utf8) else { return .notDetermined }
        // Explicit AppleEvent constants so builds stay SDK-independent across macOS 12-15
        let typeAppBundleId: DescType = 0x62756E64 // 'bund'
        let typeWild: FourCharCode = 0x2A2A2A2A    // '****'
        let kParamErr: OSStatus = -50
        let kProcNotFound: OSStatus = -600
        let kErrAENotPermitted: OSStatus = -1743

        var desc = AEDesc()
        let createRc = data.withUnsafeBytes { rawBuf -> OSStatus in
            guard let ptr = rawBuf.baseAddress else { return kParamErr }
            return OSStatus(AECreateDesc(typeAppBundleId, ptr, data.count, &desc))
        }
        guard createRc == 0 else { return .notDetermined }
        defer { AEDisposeDesc(&desc) }

        let status = AEDeterminePermissionToAutomateTarget(
            &desc,
            AEEventClass(typeWild),
            AEEventID(typeWild),
            prompt
        )
        switch status {
        case 0:
            return .granted
        case kErrAENotPermitted:
            return .denied
        case kProcNotFound:
            return .targetNotRunning
        default:
            return .notDetermined
        }
    }

    public static func openAutomationSettings() {
        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Automation") {
            NSWorkspace.shared.open(url)
        }
    }

    public static func isAutostartEnabled() -> Bool {
        return FileManager.default.fileExists(atPath: launchAgentPlistPath())
    }

    @discardableResult
    public static func setAutostart(_ enabled: Bool) -> Bool {
        let plistPath = launchAgentPlistPath()
        let fm = FileManager.default
        if !enabled {
            if fm.fileExists(atPath: plistPath) {
                try? fm.removeItem(atPath: plistPath)
            }
            return true
        }
        let exe = currentExecutablePath()
        guard !exe.isEmpty else { return false }
        let dir = (plistPath as NSString).deletingLastPathComponent
        do {
            try fm.createDirectory(atPath: dir, withIntermediateDirectories: true)
            let plist: [String: Any] = [
                "Label": launchAgentLabel,
                "ProgramArguments": [exe, "--background"],
                "RunAtLoad": true,
                "KeepAlive": false,
                "ProcessType": "Interactive"
            ]
            let data = try PropertyListSerialization.data(fromPropertyList: plist, format: .xml, options: 0)
            try data.write(to: URL(fileURLWithPath: plistPath), options: .atomic)
            return true
        } catch {
            return false
        }
    }

    public static func isPicoConnectRunning() -> Bool {
        for app in NSWorkspace.shared.runningApplications {
            let bid = (app.bundleIdentifier ?? "").lowercased()
            let name = (app.localizedName ?? "").lowercased()
            if bid.contains("pico") && (bid.contains("connect") || bid.contains("stream") || bid.contains("assistant")) {
                return true
            }
            if name.contains("pico") && (name.contains("connect") || name.contains("互联") || name.contains("stream")) {
                return true
            }
        }
        return false
    }

    public static func inspectEnvironment(config: AppConfig) -> MacEnvironmentStatus {
        return MacEnvironmentStatus(
            accessibilityGranted: isAccessibilityGranted(prompt: false),
            finderAutomation: checkFinderAutomationPermission(prompt: false),
            autostartEnabled: isAutostartEnabled(),
            localLanIps: NetworkHelper.listLocalLanIps(ignoredKeywords: config.ignoredNicKeywords)
        )
    }
}
