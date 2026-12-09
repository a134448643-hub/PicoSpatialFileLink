import Foundation

public final class AppConfig {
    private let lock = NSLock()

    public var pcPort: Int = 19765
    public var vrPort: Int = 19766
    public var udpDiscoveryPort: Int = 19767
    public var enableUdpDiscovery: Bool = true
    public var hideMenuBarWhenClosed: Bool = false
    public var fallbackDropDir: String = ""
    public var ignoredNicKeywords: [String] = [
        "clash", "tap", "tun", "utun", "vpn", "wintun", "awdl", "llw",
        "bridge", "vmnet", "vnic", "tailscale", "zerotier", "mihomo"
    ]
    public var trustedDevices: [String] = []
    public var trustedDeviceSecrets: [String: String] = [:]
    public let configPath: String

    public init(customConfigPath: String? = nil) {
        if let custom = customConfigPath, !custom.isEmpty {
            self.configPath = custom
        } else {
            self.configPath = AppConfig.resolveDefaultConfigPath()
        }
    }

    public static func resolveDefaultConfigPath() -> String {
        let fm = FileManager.default
        let appSupport = fm.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Library/Application Support")
        let dir = appSupport.appendingPathComponent("PicoSpatialFileLink", isDirectory: true)
        try? fm.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir.appendingPathComponent("config.json").path
    }

    public static func load(customConfigPath: String? = nil) -> AppConfig {
        let cfg = AppConfig(customConfigPath: customConfigPath)
        guard let data = FileManager.default.contents(atPath: cfg.configPath),
              let raw = try? JSONSerialization.jsonObject(with: data, options: []),
              let dict = raw as? [String: Any] else {
            return cfg
        }

        if let v = dict["pcPort"] as? Int { cfg.pcPort = clamp(v, 1024, 65535) }
        if let v = dict["vrPort"] as? Int { cfg.vrPort = clamp(v, 1024, 65535) }
        if let v = dict["udpDiscoveryPort"] as? Int { cfg.udpDiscoveryPort = clamp(v, 1024, 65535) }
        if cfg.pcPort == 18765 && cfg.vrPort == 18766 && cfg.udpDiscoveryPort == 18767 {
            cfg.pcPort = 19765
            cfg.vrPort = 19766
            cfg.udpDiscoveryPort = 19767
            cfg.save()
        }
        if let v = dict["enableUdpDiscovery"] as? Bool { cfg.enableUdpDiscovery = v }
        if let v = dict["hideMenuBarWhenClosed"] as? Bool { cfg.hideMenuBarWhenClosed = v }
        if let v = dict["fallbackDropDir"] as? String { cfg.fallbackDropDir = v }
        if let nics = dict["ignoredNicKeywords"] as? [String], !nics.isEmpty {
            cfg.ignoredNicKeywords = nics
        }
        if let trusted = dict["trustedDevices"] as? [String] {
            cfg.trustedDevices = trusted
        }
        if let secrets = dict["trustedDeviceSecrets"] as? [String: String] {
            cfg.trustedDeviceSecrets = secrets
        }
        return cfg
    }

    public func getTrustedDeviceSecret(_ deviceId: String) -> String {
        lock.lock()
        defer { lock.unlock() }
        if let exact = trustedDeviceSecrets[deviceId] { return exact }
        let lower = deviceId.lowercased()
        for (k, v) in trustedDeviceSecrets {
            if k.lowercased() == lower { return v }
        }
        return ""
    }

    public func trustDeviceWithSecret(deviceId: String, pairSecret: String) {
        guard !deviceId.isEmpty, !pairSecret.isEmpty else { return }
        lock.lock()
        let lower = deviceId.lowercased()
        if !trustedDevices.contains(where: { $0.lowercased() == lower }) {
            trustedDevices.append(deviceId)
        }
        // Remove any case-differing duplicate key
        for k in Array(trustedDeviceSecrets.keys) where k.lowercased() == lower && k != deviceId {
            trustedDeviceSecrets.removeValue(forKey: k)
        }
        trustedDeviceSecrets[deviceId] = pairSecret
        lock.unlock()
        save()
    }

    public func clearTrustedDevices() {
        lock.lock()
        trustedDevices.removeAll()
        trustedDeviceSecrets.removeAll()
        lock.unlock()
        save()
    }

    public func effectiveFallbackDir() -> String {
        let fm = FileManager.default
        var isDir: ObjCBool = false
        if !fallbackDropDir.isEmpty && fm.fileExists(atPath: fallbackDropDir, isDirectory: &isDir) && isDir.boolValue {
            return fallbackDropDir
        }
        return Self.desktopPath()
    }

    public static func desktopPath() -> String {
        return FileManager.default.urls(for: .desktopDirectory, in: .userDomainMask).first?.path
            ?? (NSHomeDirectory() + "/Desktop")
    }

    public func save() {
        lock.lock()
        let payload: [String: Any] = [
            "pcPort": pcPort,
            "vrPort": vrPort,
            "udpDiscoveryPort": udpDiscoveryPort,
            "enableUdpDiscovery": enableUdpDiscovery,
            "hideMenuBarWhenClosed": hideMenuBarWhenClosed,
            "fallbackDropDir": fallbackDropDir,
            "ignoredNicKeywords": ignoredNicKeywords,
            "trustedDevices": trustedDevices,
            "trustedDeviceSecrets": trustedDeviceSecrets
        ]
        let path = configPath
        lock.unlock()

        do {
            let dir = (path as NSString).deletingLastPathComponent
            try FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true)
            let data = try JSONSerialization.data(withJSONObject: payload, options: [.prettyPrinted, .sortedKeys])
            try data.write(to: URL(fileURLWithPath: path), options: .atomic)
        } catch {
            // Non-fatal persistence error
        }
    }

    private static func clamp(_ v: Int, _ minV: Int, _ maxV: Int) -> Int {
        return max(minV, min(maxV, v))
    }
}
