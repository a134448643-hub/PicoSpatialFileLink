import Foundation
import Darwin

public final class UdpDiscovery {
    public var onPeerDiscovered: ((String, Int, String) -> Void)?

    private let port: Int
    private let lock = NSLock()
    private var sockFd: Int32 = -1
    private var running = false
    private let queue = DispatchQueue(label: "io.github.picospatiallink.udp", qos: .utility)

    public init(port: Int) {
        self.port = port
    }

    public func start() -> Bool {
        lock.lock()
        if running {
            lock.unlock()
            return true
        }
        let fd = Darwin.socket(AF_INET, SOCK_DGRAM, 0)
        if fd < 0 {
            lock.unlock()
            return false
        }
        var one: Int32 = 1
        _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &one, socklen_t(MemoryLayout<Int32>.size))
        _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_REUSEPORT, &one, socklen_t(MemoryLayout<Int32>.size))

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = in_port_t(UInt16(port).bigEndian)
        addr.sin_addr = in_addr(s_addr: INADDR_ANY.bigEndian)

        let rc = withUnsafePointer(to: &addr) { ptr in
            ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sockPtr in
                Darwin.bind(fd, sockPtr, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        if rc != 0 {
            Darwin.close(fd)
            lock.unlock()
            return false
        }

        self.sockFd = fd
        self.running = true
        lock.unlock()

        queue.async { [weak self] in
            self?.listenLoop(fd: fd)
        }
        return true
    }

    public func stop() {
        lock.lock()
        running = false
        let fd = sockFd
        sockFd = -1
        lock.unlock()
        if fd >= 0 {
            _ = Darwin.shutdown(fd, SHUT_RDWR)
            Darwin.close(fd)
        }
    }

    private func listenLoop(fd: Int32) {
        var buf = [UInt8](repeating: 0, count: 8192)
        while true {
            lock.lock()
            let active = running
            lock.unlock()
            if !active { break }

            var srcAddr = sockaddr_in()
            var srcLen = socklen_t(MemoryLayout<sockaddr_in>.size)
            let n = withUnsafeMutablePointer(to: &srcAddr) { ptr in
                ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sockPtr in
                    Darwin.recvfrom(fd, &buf, buf.count, 0, sockPtr, &srcLen)
                }
            }
            if n <= 0 {
                if errno == EINTR { continue }
                lock.lock()
                let stillActive = running
                lock.unlock()
                if !stillActive { break }
                usleep(100_000)
                continue
            }

            var ipBuf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
            var addrCopy = srcAddr.sin_addr
            _ = Darwin.inet_ntop(AF_INET, &addrCopy, &ipBuf, socklen_t(INET_ADDRSTRLEN))
            let remoteIp = String(cString: ipBuf)
            guard NetworkHelper.isLanIpv4(remoteIp) else { continue }

            let data = Data(bytes: buf, count: n)
            guard let raw = try? JSONSerialization.jsonObject(with: data, options: []),
                  let dict = raw as? [String: Any] else { continue }
            guard (dict["type"] as? String) == "pico-spatial-files-discover" else { continue }
            let foreground = (dict["foreground"] as? Bool) ?? true
            guard foreground else { continue }

            let vrPort = (dict["vrPort"] as? Int) ?? 19766
            let deviceName = (dict["deviceName"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines)
            let label = (deviceName?.isEmpty == false) ? deviceName! : "PICO 头显"
            onPeerDiscovered?(remoteIp, vrPort, label)
        }
    }
}
