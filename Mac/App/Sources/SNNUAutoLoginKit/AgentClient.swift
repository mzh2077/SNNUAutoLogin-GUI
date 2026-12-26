import Foundation
import Darwin

public enum AgentError: LocalizedError, Sendable {
    case unavailable(String)
    case protocolError(String)

    public var errorDescription: String? {
        switch self {
        case .unavailable(let message): return message
        case .protocolError(let message): return message
        }
    }
}

public enum AgentPaths {
    public static var appDirectory: URL {
        if let override = ProcessInfo.processInfo.environment["SNNUAUTOLOGIN_HOME"], override.hasPrefix("/") {
            return URL(fileURLWithPath: override, isDirectory: true)
        }
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Library/Application Support", isDirectory: true)
        return base.appendingPathComponent("SNNUAutoLogin", isDirectory: true)
    }

    public static var socketPath: String {
        appDirectory.appendingPathComponent("agent.sock").path
    }
}

/// 与后台的 Unix 域套接字客户端：一次连接一问一答，4 字节大端长度 + UTF-8 JSON。
public final class AgentClient: @unchecked Sendable {
    public static let shared = AgentClient()

    private let queue = DispatchQueue(label: "cn.edu.snnu.snnuautologin.socket", qos: .userInitiated)
    private let maxMessage = 1_048_576

    public init() {}

    public func send(_ request: AgentRequest) async throws -> AgentReply {
        let payload: Data
        do {
            payload = try JSONEncoder().encode(request)
        } catch {
            throw AgentError.protocolError("请求无法编码")
        }
        return try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<AgentReply, Error>) in
            queue.async {
                do {
                    let body = try Self.roundTrip(payload: payload, maxMessage: self.maxMessage)
                    let reply = try JSONDecoder().decode(AgentReply.self, from: body)
                    continuation.resume(returning: reply)
                } catch {
                    continuation.resume(throwing: error)
                }
            }
        }
    }

    private static func roundTrip(payload: Data, maxMessage: Int) throws -> Data {
        guard payload.count <= maxMessage else {
            throw AgentError.protocolError("消息过大")
        }
        let path = AgentPaths.socketPath
        let pathBytes = Array(path.utf8)

        var fd: Int32 = -1
        var lastErrno: Int32 = 0
        for attempt in 0..<8 {
            fd = socket(AF_UNIX, SOCK_STREAM, 0)
            if fd < 0 {
                throw AgentError.unavailable("无法创建本地套接字")
            }
            var noSigPipe: Int32 = 1
            setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size))
            var timeout = timeval(tv_sec: 80, tv_usec: 0)
            setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size))
            setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size))

            var address = sockaddr_un()
            address.sun_family = sa_family_t(AF_UNIX)
            let capacity = MemoryLayout.size(ofValue: address.sun_path)
            if pathBytes.count >= capacity {
                close(fd)
                fd = -1
                throw AgentError.unavailable("后台套接字路径过长")
            }
            withUnsafeMutableBytes(of: &address.sun_path) { raw in
                for (index, byte) in pathBytes.enumerated() {
                    raw[index] = byte
                }
                raw[pathBytes.count] = 0
            }
            address.sun_len = UInt8(MemoryLayout<sockaddr_un>.size)

            let result = withUnsafePointer(to: &address) { pointer in
                pointer.withMemoryRebound(to: sockaddr.self, capacity: 1) { sockaddrPointer in
                    connect(fd, sockaddrPointer, socklen_t(MemoryLayout<sockaddr_un>.size))
                }
            }
            if result == 0 {
                break
            }
            lastErrno = errno
            close(fd)
            fd = -1
            if attempt < 7 {
                usleep(200_000)
            }
        }

        guard fd >= 0 else {
            let detail = String(cString: strerror(lastErrno))
            throw AgentError.unavailable("后台进程未运行（\(detail)）")
        }
        defer { close(fd) }

        var frame = Data(capacity: 4 + payload.count)
        var length = UInt32(payload.count).bigEndian
        withUnsafeBytes(of: &length) { frame.append(contentsOf: $0) }
        frame.append(payload)
        try writeAll(fd: fd, data: frame)

        let prefix = try readExactly(fd: fd, count: 4)
        let replyLength: UInt32 = prefix.withUnsafeBytes { $0.load(as: UInt32.self) }.bigEndian
        guard replyLength > 0, Int(replyLength) <= maxMessage else {
            throw AgentError.protocolError("后台返回的消息长度无效")
        }
        return try readExactly(fd: fd, count: Int(replyLength))
    }

    private static func writeAll(fd: Int32, data: Data) throws {
        var offset = 0
        try data.withUnsafeBytes { raw in
            guard let base = raw.bindMemory(to: UInt8.self).baseAddress else { return }
            while offset < data.count {
                let written = Darwin.send(fd, base + offset, data.count - offset, 0)
                if written < 0 {
                    if errno == EINTR { continue }
                    throw AgentError.unavailable("写入后台失败：\(String(cString: strerror(errno)))")
                }
                if written == 0 {
                    throw AgentError.unavailable("后台提前关闭了连接")
                }
                offset += written
            }
        }
    }

    private static func readExactly(fd: Int32, count: Int) throws -> Data {
        var data = Data(count: count)
        var offset = 0
        try data.withUnsafeMutableBytes { raw in
            guard let base = raw.bindMemory(to: UInt8.self).baseAddress else { return }
            while offset < count {
                let received = Darwin.recv(fd, base + offset, count - offset, 0)
                if received < 0 {
                    if errno == EINTR { continue }
                    throw AgentError.unavailable("读取后台响应失败：\(String(cString: strerror(errno)))")
                }
                if received == 0 {
                    throw AgentError.unavailable("后台进程提前关闭了连接")
                }
                offset += received
            }
        }
        return data
    }
}
