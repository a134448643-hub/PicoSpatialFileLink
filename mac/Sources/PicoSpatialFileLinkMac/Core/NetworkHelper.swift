import Foundation
import Darwin

public enum NetworkHelper {
    public static func isLanIpv4(_ ip: String?) -> Bool {
        guard let ip = ip, !ip.isEmpty else { return false }
        let parts = ip.split(separator: ".")
        guard parts.count == 4,
              let a = Int(parts[0]), let b = Int(parts[1]),
              let c = Int(parts[2]), let d = Int(parts[3]),
              (0...255).contains(a), (0...255).contains(b),
              (0...255).contains(c), (0...255).contains(d) else {
            return false
        }
        if a == 10 { return true }
        if a == 172 && b >= 16 && b <= 31 { return true }
        if a == 192 && b == 168 { return true }
        return false
    }

    public static func listLocalLanIps(ignoredKeywords: [String], preferredPeerIp: String = "") -> [String] {
        var candidates: [(ip: String, score: Int)] = []
        var ifaddrPtr: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifaddrPtr) == 0, let firstAddr = ifaddrPtr else {
            return []
        }
        defer { freeifaddrs(ifaddrPtr) }

        let peerPrefix: String = {
            let p = preferredPeerIp.split(separator: ".")
            return p.count == 4 ? "\(p[0]).\(p[1]).\(p[2])." : ""
        }()

        var ptr: UnsafeMutablePointer<ifaddrs>? = firstAddr
        while let current = ptr {
            defer { ptr = current.pointee.ifa_next }
            let flags = Int32(current.pointee.ifa_flags)
            guard (flags & IFF_UP) != 0, (flags & IFF_LOOPBACK) == 0 else { continue }
            guard let addr = current.pointee.ifa_addr, addr.pointee.sa_family == UInt8(AF_INET) else { continue }

            let ifName = String(cString: current.pointee.ifa_name).lowercased()
            var skip = false
            for kw in ignoredKeywords where !kw.isEmpty {
                if ifName.contains(kw.lowercased()) {
                    skip = true
                    break
                }
            }
            if skip { continue }

            var hostname = [CChar](repeating: 0, count: Int(NI_MAXHOST))
            let res = getnameinfo(
                addr,
                socklen_t(addr.pointee.sa_len),
                &hostname,
                socklen_t(hostname.count),
                nil,
                0,
                NI_NUMERICHOST
            )
            guard res == 0 else { continue }
            let ip = String(cString: hostname)
            guard isLanIpv4(ip) else { continue }

            var score = 0
            if !peerPrefix.isEmpty && ip.hasPrefix(peerPrefix) { score += 100 }
            if ifName.hasPrefix("en") { score += 40 }
            if ip.hasPrefix("192.168.") { score += 20 }
            else if ip.hasPrefix("10.") { score += 10 }
            candidates.append((ip, score))
        }

        candidates.sort { $0.score > $1.score }
        var unique: [String] = []
        for item in candidates {
            if !unique.contains(item.ip) {
                unique.append(item.ip)
            }
        }
        return unique
    }

    public static func mimeOf(_ fileName: String) -> String {
        let ext = ((fileName as NSString).pathExtension).lowercased()
        switch ext {
        case "png": return "image/png"
        case "jpg", "jpeg": return "image/jpeg"
        case "webp": return "image/webp"
        case "gif": return "image/gif"
        case "bmp": return "image/bmp"
        case "heic": return "image/heic"
        case "mp4", "m4v": return "video/mp4"
        case "mkv": return "video/x-matroska"
        case "mov": return "video/quicktime"
        case "webm": return "video/webm"
        case "avi": return "video/x-msvideo"
        case "mp3": return "audio/mpeg"
        case "wav": return "audio/wav"
        case "flac": return "audio/flac"
        case "m4a": return "audio/mp4"
        case "ogg": return "audio/ogg"
        case "pdf": return "application/pdf"
        case "txt", "md", "log": return "text/plain"
        case "json": return "application/json"
        case "zip": return "application/zip"
        case "apk": return "application/vnd.android.package-archive"
        default: return "application/octet-stream"
        }
    }

    public static func isThumbableImage(_ fileName: String) -> Bool {
        let ext = ((fileName as NSString).pathExtension).lowercased()
        return ["png", "jpg", "jpeg", "bmp", "gif", "webp", "heic", "tiff", "tif"].contains(ext)
    }

    public static func isThumbableVrFile(_ fileName: String) -> Bool {
        if isThumbableImage(fileName) { return true }
        let ext = ((fileName as NSString).pathExtension).lowercased()
        return ["mp4", "mov", "mkv", "webm", "avi", "m4v", "3gp"].contains(ext)
    }

    /// Sanitizes relative path segments and guarantees the result stays strictly inside targetRootDir.
    public static func sanitizeRelativePath(_ rawRelative: String) -> [String] {
        let normalized = rawRelative.replacingOccurrences(of: "\\", with: "/")
        let rawSegs = normalized.split(separator: "/")
        var clean: [String] = []
        for seg in rawSegs {
            var s = String(seg).trimmingCharacters(in: .whitespacesAndNewlines)
            if s.isEmpty || s == "." || s == ".." { continue }
            s = s.replacingOccurrences(of: "\0", with: "")
            s = s.replacingOccurrences(of: ":", with: "_")
            if !s.isEmpty && s != "." && s != ".." {
                clean.append(s)
            }
        }
        return clean
    }

    public static func ensureRelativeDir(targetRootDir: String, relativeDir: String) -> String? {
        let segs = sanitizeRelativePath(relativeDir)
        guard !segs.isEmpty else { return nil }
        let rootURL = URL(fileURLWithPath: targetRootDir).standardizedFileURL
        var curURL = rootURL
        for seg in segs {
            curURL.appendPathComponent(seg, isDirectory: true)
        }
        let resolved = curURL.standardizedFileURL
        let rootPrefix = rootURL.path.hasSuffix("/") ? rootURL.path : (rootURL.path + "/")
        guard resolved.path.hasPrefix(rootPrefix) else { return nil }
        try? FileManager.default.createDirectory(at: resolved, withIntermediateDirectories: true)
        return resolved.path
    }

    public static func uniqueTargetPath(targetRootDir: String, relativePath: String) -> String {
        let rootURL = URL(fileURLWithPath: targetRootDir).standardizedFileURL
        let segs = sanitizeRelativePath(relativePath)
        let safeSegs = segs.isEmpty ? ["file_\(Int(Date().timeIntervalSince1970))"] : segs

        var parentURL = rootURL
        if safeSegs.count > 1 {
            for i in 0..<(safeSegs.count - 1) {
                parentURL.appendPathComponent(safeSegs[i], isDirectory: true)
            }
        }
        let fileName = safeSegs.last!
        let nsName = fileName as NSString
        let ext = nsName.pathExtension
        let stem = ext.isEmpty ? fileName : nsName.deletingPathExtension

        let fm = FileManager.default
        let rootPrefix = rootURL.path.hasSuffix("/") ? rootURL.path : (rootURL.path + "/")
        let firstURL = parentURL.appendingPathComponent(fileName).standardizedFileURL
        guard firstURL.path.hasPrefix(rootPrefix) else {
            return rootURL.appendingPathComponent("file_\(UUID().uuidString.prefix(8))").path
        }

        if !fm.fileExists(atPath: firstURL.path) {
            return firstURL.path
        }
        for i in 1...9999 {
            let candidateName = ext.isEmpty ? "\(stem) (\(i))" : "\(stem) (\(i)).\(ext)"
            let candidateURL = parentURL.appendingPathComponent(candidateName).standardizedFileURL
            if candidateURL.path.hasPrefix(rootPrefix) && !fm.fileExists(atPath: candidateURL.path) {
                return candidateURL.path
            }
        }
        let fallbackName = ext.isEmpty
            ? "\(stem)_\(UUID().uuidString.prefix(8))"
            : "\(stem)_\(UUID().uuidString.prefix(8)).\(ext)"
        return parentURL.appendingPathComponent(fallbackName).standardizedFileURL.path
    }

    /// Kernel-atomic non-overwriting commit on macOS APFS/HFS+ using POSIX link(2) + unlink(2).
    /// Fails with EEXIST if another process created the file concurrently; never overwrites!
    public static func commitTempFileNonOverwriting(
        tempPath: String,
        targetRootDir: String,
        relativePath: String,
        firstCandidate: String
    ) throws -> String {
        var candidate = firstCandidate
        for attempt in 0..<64 {
            if attempt > 0 || FileManager.default.fileExists(atPath: candidate) {
                candidate = uniqueTargetPath(targetRootDir: targetRootDir, relativePath: relativePath)
            }
            let rc = Darwin.link(tempPath, candidate)
            if rc == 0 {
                _ = Darwin.unlink(tempPath)
                return candidate
            }
            let err = errno
            if err == EEXIST {
                continue
            }
            // Fallback for filesystems where hardlink is unsupported (e.g., exFAT external volume)
            if err == ENOTSUP || err == EOPNOTSUPP || err == EPERM || err == EXDEV {
                if !FileManager.default.fileExists(atPath: candidate) {
                    do {
                        try FileManager.default.moveItem(atPath: tempPath, toPath: candidate)
                        return candidate
                    } catch {
                        continue
                    }
                }
            }
        }
        throw NSError(domain: "PicoSpatialFileLink", code: 500, userInfo: [
            NSLocalizedDescriptionKey: "无法分配不冲突的目标文件名"
        ])
    }
}
