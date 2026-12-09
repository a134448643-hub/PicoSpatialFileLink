import Foundation
import Darwin

public enum VrHttpError: LocalizedError {
    case cancelled
    case httpError(Int)
    case incompleteTransfer(Int64, Int64)
    case invalidUrl
    case ioFailed(String)

    public var errorDescription: String? {
        switch self {
        case .cancelled: return "已取消传输"
        case .httpError(let code): return "头显文件读取失败 (HTTP \(code))"
        case .incompleteTransfer(let got, let exp): return "文件传输不完整 (\(got)/\(exp) 字节)"
        case .invalidUrl: return "无效的头显地址"
        case .ioFailed(let msg): return msg
        }
    }
}

public enum VrHttpClient {
    private static let sharedSession: URLSession = {
        let cfg = URLSessionConfiguration.ephemeral
        cfg.timeoutIntervalForRequest = 10
        cfg.timeoutIntervalForResource = 600
        cfg.connectionProxyDictionary = [:] // Bypass system HTTP/SOCKS proxies for direct LAN transfer!
        cfg.httpMaximumConnectionsPerHost = 12
        return URLSession(configuration: cfg)
    }()

    public static func sendHelloAsync(
        headsetIp: String,
        vrPort: Int,
        pcIps: [String],
        pcPort: Int,
        hostName: String
    ) {
        guard let url = URL(string: "http://\(headsetIp):\(vrPort)/bridge/hello") else { return }
        let payload: [String: Any] = [
            "pcIps": pcIps,
            "pcPort": pcPort,
            "hostName": hostName
        ]
        guard let body = try? JSONSerialization.data(withJSONObject: payload, options: []) else { return }
        var req = URLRequest(url: url, timeoutInterval: 1.5)
        req.httpMethod = "POST"
        req.setValue("application/json; charset=utf-8", forHTTPHeaderField: "Content-Type")
        req.httpBody = body
        let task = sharedSession.dataTask(with: req) { _, _, _ in }
        task.resume()
    }

    public static func fetchThumbBase64(vrHost: String, vrPort: Int, vrToken: String, filePath: String) -> String {
        guard !vrHost.isEmpty, !filePath.isEmpty else { return "" }
        var comps = URLComponents()
        comps.scheme = "http"
        comps.host = vrHost
        comps.port = vrPort
        comps.path = "/api/thumb"
        comps.queryItems = [
            URLQueryItem(name: "token", value: vrToken),
            URLQueryItem(name: "path", value: filePath)
        ]
        guard let url = comps.url else { return "" }
        var req = URLRequest(url: url, timeoutInterval: 2.0)
        req.httpMethod = "GET"

        let sem = DispatchSemaphore(value: 0)
        var result = ""
        let task = sharedSession.dataTask(with: req) { data, resp, _ in
            defer { sem.signal() }
            guard let http = resp as? HTTPURLResponse, http.statusCode == 200,
                  let data = data, !data.isEmpty, data.count <= 256 * 1024 else { return }
            result = data.base64EncodedString()
        }
        task.resume()
        _ = sem.wait(timeout: .now() + 2.5)
        return result
    }

    /// Streams a file directly from the VR headset into an exclusive temp file, verifies Content-Length,
    /// supports mid-stream cancellation, and atomically commits without overwriting existing files.
    public static func pullFileToTarget(
        vrHost: String,
        vrPort: Int,
        vrToken: String,
        vrFilePath: String,
        targetRootDir: String,
        relativePath: String,
        isCancelled: @escaping () -> Bool,
        onTaskCreated: @escaping (URLSessionDataTask?) -> Void
    ) throws -> (finalPath: String, firstByteMs: Int, writtenBytes: Int64) {
        if isCancelled() { throw VrHttpError.cancelled }

        var comps = URLComponents()
        comps.scheme = "http"
        comps.host = vrHost
        comps.port = vrPort
        comps.path = "/api/file"
        comps.queryItems = [
            URLQueryItem(name: "token", value: vrToken),
            URLQueryItem(name: "path", value: vrFilePath)
        ]
        guard let url = comps.url else { throw VrHttpError.invalidUrl }

        let initialDest = NetworkHelper.uniqueTargetPath(targetRootDir: targetRootDir, relativePath: relativePath)
        let destDir = (initialDest as NSString).deletingLastPathComponent
        try FileManager.default.createDirectory(atPath: destDir, withIntermediateDirectories: true)

        let partName = ".psl_" + UUID().uuidString.replacingOccurrences(of: "-", with: "") + ".part"
        let partPath = (destDir as NSString).appendingPathComponent(partName)

        // Create exclusive temp file (O_CREAT | O_EXCL | O_WRONLY)
        let fd = open(partPath, O_CREAT | O_EXCL | O_WRONLY, mode_t(S_IRUSR | S_IWUSR))
        if fd < 0 {
            throw VrHttpError.ioFailed("无法创建临时文件")
        }

        let delegate = StreamPullDelegate(
            fileFd: fd,
            startDate: Date(),
            isCancelled: isCancelled
        )
        let cfg = URLSessionConfiguration.ephemeral
        cfg.timeoutIntervalForRequest = 15
        cfg.timeoutIntervalForResource = 600
        cfg.connectionProxyDictionary = [:]
        let session = URLSession(configuration: cfg, delegate: delegate, delegateQueue: nil)
        var req = URLRequest(url: url, timeoutInterval: 15)
        req.httpMethod = "GET"
        let task = session.dataTask(with: req)
        onTaskCreated(task)
        task.resume()
        delegate.wait()
        onTaskCreated(nil)
        session.finishTasksAndInvalidate()

        do {
            try delegate.validateAndClose()
            if isCancelled() { throw VrHttpError.cancelled }
            let finalPath = try NetworkHelper.commitTempFileNonOverwriting(
                tempPath: partPath,
                targetRootDir: targetRootDir,
                relativePath: relativePath,
                firstCandidate: initialDest
            )
            return (finalPath, delegate.firstByteMs, delegate.writtenBytes)
        } catch {
            _ = Darwin.unlink(partPath)
            if isCancelled() { throw VrHttpError.cancelled }
            throw error
        }
    }

    private final class StreamPullDelegate: NSObject, URLSessionDataDelegate {
        private var fileFd: Int32
        private let startDate: Date
        private let isCancelled: () -> Bool
        private let sem = DispatchSemaphore(value: 0)
        private let lock = NSLock()

        private var statusCode: Int = 0
        private var expectedLen: Int64 = -1
        private(set) var writtenBytes: Int64 = 0
        private(set) var firstByteMs: Int = 0
        private var gotFirst = false
        private var streamError: Error?
        private var completed = false

        init(fileFd: Int32, startDate: Date, isCancelled: @escaping () -> Bool) {
            self.fileFd = fileFd
            self.startDate = startDate
            self.isCancelled = isCancelled
        }

        func wait() {
            sem.wait()
        }

        func urlSession(
            _ session: URLSession,
            dataTask: URLSessionDataTask,
            didReceive response: URLResponse,
            completionHandler: @escaping (URLSession.ResponseDisposition) -> Void
        ) {
            if isCancelled() {
                setError(VrHttpError.cancelled)
                completionHandler(.cancel)
                return
            }
            if let http = response as? HTTPURLResponse {
                statusCode = http.statusCode
                expectedLen = http.expectedContentLength
                if statusCode != 200 {
                    setError(VrHttpError.httpError(statusCode))
                    completionHandler(.cancel)
                    return
                }
            }
            completionHandler(.allow)
        }

        func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
            if isCancelled() {
                setError(VrHttpError.cancelled)
                dataTask.cancel()
                return
            }
            if !gotFirst {
                gotFirst = true
                firstByteMs = max(0, Int(Date().timeIntervalSince(startDate) * 1000))
            }
            lock.lock()
            let fd = fileFd
            lock.unlock()
            guard fd >= 0 else { return }

            let ok = data.withUnsafeBytes { rawBuf -> Bool in
                guard let base = rawBuf.baseAddress else { return true }
                var offset = 0
                let total = data.count
                while offset < total {
                    let n = Darwin.write(fd, base.advanced(by: offset), total - offset)
                    if n <= 0 {
                        if errno == EINTR { continue }
                        return false
                    }
                    offset += n
                }
                return true
            }
            if ok {
                writtenBytes += Int64(data.count)
            } else {
                setError(VrHttpError.ioFailed("写入磁盘失败"))
                dataTask.cancel()
            }
        }

        func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
            if let err = error {
                if (err as NSError).code == NSURLErrorCancelled || isCancelled() {
                    setError(VrHttpError.cancelled)
                } else {
                    setError(err)
                }
            }
            closeFdIfNeeded()
            lock.lock()
            if !completed {
                completed = true
                sem.signal()
            }
            lock.unlock()
        }

        func validateAndClose() throws {
            closeFdIfNeeded()
            if let err = streamError { throw err }
            if statusCode != 200 { throw VrHttpError.httpError(statusCode) }
            if expectedLen >= 0 && writtenBytes != expectedLen {
                throw VrHttpError.incompleteTransfer(writtenBytes, expectedLen)
            }
        }

        private func setError(_ err: Error) {
            lock.lock()
            if streamError == nil { streamError = err }
            lock.unlock()
        }

        private func closeFdIfNeeded() {
            lock.lock()
            if fileFd >= 0 {
                _ = Darwin.fsync(fileFd)
                Darwin.close(fileFd)
                fileFd = -1
            }
            lock.unlock()
        }
    }
}
