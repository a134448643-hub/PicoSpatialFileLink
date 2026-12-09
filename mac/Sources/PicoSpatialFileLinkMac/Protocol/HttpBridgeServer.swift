import Foundation
import Darwin

public struct HttpBridgeRequest {
    public var method: String
    public var path: String
    public var query: [String: String]
    public var headers: [String: String]
    public var body: Data
    public var remoteIp: String

    public func getQuery(_ key: String) -> String {
        let lower = key.lowercased()
        for (k, v) in query where k.lowercased() == lower {
            return v
        }
        return ""
    }

    public func getHeader(_ key: String) -> String {
        return headers[key.lowercased()] ?? ""
    }

    public func readJsonBody() -> [String: Any] {
        guard !body.isEmpty,
              let obj = try? JSONSerialization.jsonObject(with: body, options: []),
              let dict = obj as? [String: Any] else {
            return [:]
        }
        return dict
    }
}

public protocol HttpBridgeRequestHandling: AnyObject {
    func handleRequest(_ req: HttpBridgeRequest, clientFd: Int32, keepOpen: inout Bool)
    func onSseClientCountChanged(_ count: Int)
    func buildInitialSseEvents() -> String
}

public final class HttpBridgeServer {
    private final class SseClient {
        let fd: Int32
        let writeLock = NSLock()
        var closed = false

        init(fd: Int32) {
            self.fd = fd
        }
    }

    public let port: Int
    private weak var handler: HttpBridgeRequestHandling?
    private var serverFd: Int32 = -1
    private let stateLock = NSLock()
    private var running = false
    private let sseLock = NSLock()
    private var sseClients: [SseClient] = []
    private var keepAliveTimer: DispatchSourceTimer?
    private let acceptQueue = DispatchQueue(label: "io.github.picospatiallink.http.accept", qos: .userInitiated)
    private let workerQueue = DispatchQueue(label: "io.github.picospatiallink.http.worker", qos: .userInitiated, attributes: .concurrent)

    public var sseClientCount: Int {
        sseLock.lock()
        defer { sseLock.unlock() }
        return sseClients.count
    }

    public init(port: Int, handler: HttpBridgeRequestHandling) {
        self.port = port
        self.handler = handler
    }

    public func start() -> Bool {
        stateLock.lock()
        if running {
            stateLock.unlock()
            return true
        }
        let fd = Darwin.socket(AF_INET, SOCK_STREAM, 0)
        if fd < 0 {
            stateLock.unlock()
            return false
        }
        var one: Int32 = 1
        _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &one, socklen_t(MemoryLayout<Int32>.size))
        _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &one, socklen_t(MemoryLayout<Int32>.size))

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = in_port_t(UInt16(port).bigEndian)
        addr.sin_addr = in_addr(s_addr: INADDR_ANY.bigEndian)

        let bindRc = withUnsafePointer(to: &addr) { ptr in
            ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sockPtr in
                Darwin.bind(fd, sockPtr, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        if bindRc != 0 || Darwin.listen(fd, 64) != 0 {
            Darwin.close(fd)
            stateLock.unlock()
            return false
        }

        self.serverFd = fd
        self.running = true
        stateLock.unlock()

        startKeepAliveTimer()
        acceptQueue.async { [weak self] in
            self?.acceptLoop(listenFd: fd)
        }
        return true
    }

    public func stop() {
        stateLock.lock()
        running = false
        let fd = serverFd
        serverFd = -1
        let timer = keepAliveTimer
        keepAliveTimer = nil
        stateLock.unlock()

        timer?.cancel()
        if fd >= 0 {
            _ = Darwin.shutdown(fd, SHUT_RDWR)
            Darwin.close(fd)
        }
        disconnectAllSseClients()
    }

    public func disconnectAllSseClients() {
        sseLock.lock()
        let snapshot = sseClients
        sseClients.removeAll()
        sseLock.unlock()

        for c in snapshot {
            c.writeLock.lock()
            if !c.closed {
                c.closed = true
                _ = Darwin.shutdown(c.fd, SHUT_RDWR)
                Darwin.close(c.fd)
            }
            c.writeLock.unlock()
        }
        if !snapshot.isEmpty {
            handler?.onSseClientCountChanged(0)
        }
    }

    public func registerSseClient(fd: Int32) {
        let client = SseClient(fd: fd)
        let initial = handler?.buildInitialSseEvents() ?? ""
        let header = "HTTP/1.1 200 OK\r\n"
            + "Content-Type: text/event-stream; charset=utf-8\r\n"
            + "Cache-Control: no-cache, no-transform\r\n"
            + "Connection: keep-alive\r\n"
            + "Access-Control-Allow-Origin: *\r\n\r\n"
        guard let bytes = (header + initial).data(using: .utf8) else {
            Darwin.close(fd)
            return
        }

        // Disable receive timeout on long-lived SSE socket; keep write timeout reasonable
        var noTimeout = timeval(tv_sec: 0, tv_usec: 0)
        _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &noTimeout, socklen_t(MemoryLayout<timeval>.size))
        var sendTimeout = timeval(tv_sec: 10, tv_usec: 0)
        _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &sendTimeout, socklen_t(MemoryLayout<timeval>.size))

        client.writeLock.lock()
        let ok = HttpBridgeServer.writeAll(fd: fd, data: bytes)
        client.writeLock.unlock()
        if !ok {
            Darwin.close(fd)
            return
        }

        sseLock.lock()
        sseClients.append(client)
        let count = sseClients.count
        sseLock.unlock()
        handler?.onSseClientCountChanged(count)

        // Monitor socket EOF in background so disconnects are detected immediately
        workerQueue.async { [weak self] in
            var buf = [UInt8](repeating: 0, count: 64)
            while true {
                let n = Darwin.recv(fd, &buf, buf.count, 0)
                if n <= 0 { break }
            }
            self?.removeSseClient(client)
        }
    }

    public func broadcastSse(eventName: String, payload: [String: Any]) {
        guard let jsonData = try? JSONSerialization.data(withJSONObject: payload, options: []),
              let jsonStr = String(data: jsonData, encoding: .utf8) else {
            return
        }
        let frame = "event: \(eventName)\ndata: \(jsonStr)\n\n"
        guard let bytes = frame.data(using: .utf8) else { return }
        broadcastRawSse(bytes)
    }

    private func startKeepAliveTimer() {
        let timer = DispatchSource.makeTimerSource(queue: workerQueue)
        timer.schedule(deadline: .now() + 15, repeating: 15)
        timer.setEventHandler { [weak self] in
            guard let self = self else { return }
            if let ka = ": keepalive\n\n".data(using: .utf8) {
                self.broadcastRawSse(ka)
            }
        }
        stateLock.lock()
        self.keepAliveTimer = timer
        stateLock.unlock()
        timer.resume()
    }

    private func broadcastRawSse(_ bytes: Data) {
        sseLock.lock()
        let snapshot = sseClients
        sseLock.unlock()
        if snapshot.isEmpty { return }

        var dead: [SseClient] = []
        for client in snapshot {
            client.writeLock.lock()
            let ok = !client.closed && HttpBridgeServer.writeAll(fd: client.fd, data: bytes)
            client.writeLock.unlock()
            if !ok {
                dead.append(client)
            }
        }
        for d in dead {
            removeSseClient(d)
        }
    }

    private func removeSseClient(_ target: SseClient) {
        var removed = false
        var remaining = 0
        sseLock.lock()
        if let idx = sseClients.firstIndex(where: { $0 === target }) {
            sseClients.remove(at: idx)
            removed = true
        }
        remaining = sseClients.count
        sseLock.unlock()

        target.writeLock.lock()
        if !target.closed {
            target.closed = true
            _ = Darwin.shutdown(target.fd, SHUT_RDWR)
            Darwin.close(target.fd)
        }
        target.writeLock.unlock()

        if removed {
            handler?.onSseClientCountChanged(remaining)
        }
    }

    private func acceptLoop(listenFd: Int32) {
        while true {
            stateLock.lock()
            let isRunning = running
            stateLock.unlock()
            if !isRunning { break }

            var clientAddr = sockaddr_in()
            var clientLen = socklen_t(MemoryLayout<sockaddr_in>.size)
            let clientFd = withUnsafeMutablePointer(to: &clientAddr) { ptr in
                ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sockPtr in
                    Darwin.accept(listenFd, sockPtr, &clientLen)
                }
            }
            if clientFd < 0 {
                if errno == EINTR { continue }
                stateLock.lock()
                let stillRunning = running
                stateLock.unlock()
                if !stillRunning { break }
                usleep(50_000)
                continue
            }

            var one: Int32 = 1
            _ = Darwin.setsockopt(clientFd, SOL_SOCKET, SO_NOSIGPIPE, &one, socklen_t(MemoryLayout<Int32>.size))
            _ = Darwin.setsockopt(clientFd, IPPROTO_TCP, TCP_NODELAY, &one, socklen_t(MemoryLayout<Int32>.size))

            var ipBuf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
            var addrCopy = clientAddr.sin_addr
            _ = Darwin.inet_ntop(AF_INET, &addrCopy, &ipBuf, socklen_t(INET_ADDRSTRLEN))
            let remoteIp = String(cString: ipBuf)

            workerQueue.async { [weak self] in
                self?.handleClient(fd: clientFd, remoteIp: remoteIp)
            }
        }
    }

    private func handleClient(fd: Int32, remoteIp: String) {
        var rcvTimeout = timeval(tv_sec: 15, tv_usec: 0)
        _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &rcvTimeout, socklen_t(MemoryLayout<timeval>.size))
        var sndTimeout = timeval(tv_sec: 30, tv_usec: 0)
        _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &sndTimeout, socklen_t(MemoryLayout<timeval>.size))

        var keepOpen = false
        defer {
            if !keepOpen {
                _ = Darwin.shutdown(fd, SHUT_RDWR)
                Darwin.close(fd)
            }
        }

        guard let req = readHttpRequest(fd: fd, remoteIp: remoteIp) else { return }
        if req.method == "OPTIONS" {
            HttpBridgeServer.writeCorsOptions(fd: fd)
            return
        }
        handler?.handleRequest(req, clientFd: fd, keepOpen: &keepOpen)
    }

    private func readHttpRequest(fd: Int32, remoteIp: String) -> HttpBridgeRequest? {
        var raw = Data()
        var buf = [UInt8](repeating: 0, count: 8192)
        let sep = Data([13, 10, 13, 10]) // \r\n\r\n
        var headerRange: Range<Data.Index>?

        while headerRange == nil {
            let n = Darwin.recv(fd, &buf, buf.count, 0)
            if n <= 0 { return nil }
            raw.append(buf, count: n)
            headerRange = raw.range(of: sep)
            if raw.count > 65536 && headerRange == nil { return nil }
        }

        guard let hRange = headerRange else { return nil }
        let headerData = raw.subdata(in: 0..<hRange.lowerBound)
        guard let headerText = String(data: headerData, encoding: .utf8) else { return nil }
        let lines = headerText.components(separatedBy: "\r\n")
        guard let firstLine = lines.first else { return nil }
        let parts = firstLine.split(separator: " ")
        guard parts.count >= 2 else { return nil }

        let method = String(parts[0]).uppercased()
        let fullTarget = String(parts[1])
        var path = fullTarget
        var query: [String: String] = [:]
        if let qIdx = fullTarget.firstIndex(of: "?") {
            path = String(fullTarget[..<qIdx])
            let qs = String(fullTarget[fullTarget.index(after: qIdx)...])
            for pair in qs.split(separator: "&") {
                if let eq = pair.firstIndex(of: "=") {
                    let k = percentDecode(String(pair[..<eq]))
                    let v = percentDecode(String(pair[pair.index(after: eq)...]))
                    query[k] = v
                } else {
                    query[percentDecode(String(pair))] = ""
                }
            }
        }

        var headers: [String: String] = [:]
        for i in 1..<lines.count {
            let line = lines[i]
            if let colon = line.firstIndex(of: ":") {
                let k = line[..<colon].trimmingCharacters(in: .whitespaces).lowercased()
                let v = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
                headers[k] = v
            }
        }

        var body = Data()
        if hRange.upperBound < raw.endIndex {
            body.append(raw.subdata(in: hRange.upperBound..<raw.endIndex))
        }
        let contentLength = Int(headers["content-length"] ?? "0") ?? 0
        if contentLength > 0 && contentLength <= 8 * 1024 * 1024 {
            while body.count < contentLength {
                let remaining = contentLength - body.count
                let toRead = min(buf.count, remaining)
                let n = Darwin.recv(fd, &buf, toRead, 0)
                if n <= 0 { break }
                body.append(buf, count: n)
            }
            if body.count > contentLength {
                body = body.subdata(in: 0..<contentLength)
            }
        }

        return HttpBridgeRequest(
            method: method,
            path: path,
            query: query,
            headers: headers,
            body: body,
            remoteIp: remoteIp
        )
    }

    private func percentDecode(_ s: String) -> String {
        let plusFixed = s.replacingOccurrences(of: "+", with: " ")
        return plusFixed.removingPercentEncoding ?? plusFixed
    }

    // MARK: - HTTP Response Writers

    public static func writeCorsOptions(fd: Int32) {
        let resp = "HTTP/1.1 204 No Content\r\n"
            + "Access-Control-Allow-Origin: *\r\n"
            + "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n"
            + "Access-Control-Allow-Headers: Content-Type, X-Bridge-Token\r\n"
            + "Content-Length: 0\r\n"
            + "Connection: close\r\n\r\n"
        if let data = resp.data(using: .utf8) {
            _ = writeAll(fd: fd, data: data)
        }
    }

    public static func writeJson(fd: Int32, statusCode: Int, payload: [String: Any]) {
        let bodyData = (try? JSONSerialization.data(withJSONObject: payload, options: [])) ?? Data("{}".utf8)
        writeBytes(fd: fd, statusCode: statusCode, contentType: "application/json; charset=utf-8", data: bodyData, cache: false)
    }

    public static func writeText(fd: Int32, statusCode: Int, text: String) {
        writeBytes(fd: fd, statusCode: statusCode, contentType: "text/plain; charset=utf-8", data: Data(text.utf8), cache: false)
    }

    public static func writeBytes(fd: Int32, statusCode: Int, contentType: String, data: Data, cache: Bool) {
        let reason = statusReason(statusCode)
        let header = "HTTP/1.1 \(statusCode) \(reason)\r\n"
            + "Content-Type: \(contentType)\r\n"
            + "Content-Length: \(data.count)\r\n"
            + "Access-Control-Allow-Origin: *\r\n"
            + (cache ? "Cache-Control: private, max-age=3600\r\n" : "Cache-Control: no-store\r\n")
            + "Connection: close\r\n\r\n"
        guard let hData = header.data(using: .utf8) else { return }
        if writeAll(fd: fd, data: hData) && !data.isEmpty {
            _ = writeAll(fd: fd, data: data)
        }
    }

    public static func writeFileStream(fd: Int32, fullPath: String, fileName: String, mime: String) {
        guard let attrs = try? FileManager.default.attributesOfItem(atPath: fullPath),
              let fileSize = (attrs[.size] as? NSNumber)?.int64Value,
              let fh = FileHandle(forReadingAtPath: fullPath) else {
            writeText(fd: fd, statusCode: 404, text: "Not found")
            return
        }
        defer { try? fh.close() }

        let safeAsciiName = fileName.replacingOccurrences(of: "\"", with: "_")
        let encodedName = fileName.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed) ?? "file"
        let header = "HTTP/1.1 200 OK\r\n"
            + "Content-Type: \(mime)\r\n"
            + "Content-Length: \(fileSize)\r\n"
            + "Content-Disposition: attachment; filename=\"\(safeAsciiName)\"; filename*=UTF-8''\(encodedName)\r\n"
            + "Access-Control-Allow-Origin: *\r\n"
            + "Connection: close\r\n\r\n"
        guard let hData = header.data(using: .utf8), writeAll(fd: fd, data: hData) else { return }

        while true {
            let chunk = fh.readData(ofLength: 65536)
            if chunk.isEmpty { break }
            if !writeAll(fd: fd, data: chunk) { break }
        }
    }

    private static func statusReason(_ code: Int) -> String {
        switch code {
        case 200: return "OK"
        case 204: return "No Content"
        case 400: return "Bad Request"
        case 401: return "Unauthorized"
        case 403: return "Forbidden"
        case 404: return "Not Found"
        default: return "Error"
        }
    }

    @discardableResult
    public static func writeAll(fd: Int32, data: Data) -> Bool {
        return data.withUnsafeBytes { rawBuf -> Bool in
            guard let base = rawBuf.baseAddress else { return true }
            var sent = 0
            let total = data.count
            while sent < total {
                let n = Darwin.send(fd, base.advanced(by: sent), total - sent, 0)
                if n <= 0 {
                    if errno == EINTR { continue }
                    return false
                }
                sent += n
            }
            return true
        }
    }
}
