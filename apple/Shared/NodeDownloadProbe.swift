import Foundation
import Network
import Security

enum NodeDownloadProbe {
    static let host = "speed.cloudflare.com"
    static let workers = 4
    private static let sampleBytes = 512 * 1024

    static func measure(port: UInt16) async -> Double? {
        guard let port = NWEndpoint.Port(rawValue: port) else { return nil }
        let transfer = Transfer(port: port)
        return await withTaskCancellationHandler {
            await withCheckedContinuation { transfer.start($0) }
        } onCancel: {
            transfer.cancel()
        }
    }

    // All transfer state and Network callbacks are owned by this connection's serial queue.
    private final class Transfer: @unchecked Sendable {
        private static let headerEnd = Data([13, 10, 13, 10])
        private static let bufferSize = 16 * 1024
        private let queue = DispatchQueue(label: "biu.download")
        private let connection: NWConnection
        private var completion: CheckedContinuation<Double?, Never>?
        private var finished = false
        private var header = Data()
        private var received = 0
        private var bodyStarted: UInt64?

        init(port: NWEndpoint.Port) {
            let tls = NWProtocolTLS.Options()
            NodeDownloadProbe.host.withCString { sec_protocol_options_set_tls_server_name(tls.securityProtocolOptions, $0) }
            sec_protocol_options_set_min_tls_protocol_version(tls.securityProtocolOptions, .TLSv12)
            connection = NWConnection(host: "127.0.0.1", port: port, using: NWParameters(tls: tls, tcp: .init()))
        }

        func start(_ result: CheckedContinuation<Double?, Never>) {
            queue.async {
                guard !self.finished else { result.resume(returning: nil); return }
                self.completion = result
                self.queue.asyncAfter(deadline: .now() + .seconds(8)) { [weak self] in self?.finish(nil) }
                self.connection.stateUpdateHandler = { [weak self] state in
                    switch state {
                    case .ready: self?.send()
                    case .failed, .cancelled: self?.finish(nil)
                    default: break
                    }
                }
                self.connection.start(queue: self.queue)
            }
        }

        func cancel() { queue.async { self.finish(nil) } }

        private func send() {
            let request = "GET /__down?bytes=\(NodeDownloadProbe.sampleBytes) HTTP/1.0\r\nHost: \(NodeDownloadProbe.host)\r\n" +
                "Accept-Encoding: identity\r\nConnection: close\r\n\r\n"
            connection.send(content: Data(request.utf8), completion: .contentProcessed { [weak self] error in
                if error == nil { self?.receive() }
                else { self?.finish(nil) }
            })
        }

        private func receive() {
            guard !finished else { return }
            connection.receive(minimumIncompleteLength: 1, maximumLength: Self.bufferSize) { [weak self] data, _, complete, error in
                guard let self, !finished else { return }
                if let data { consume(data) }
                if complete || error != nil { finish(nil) }
                else { receive() }
            }
        }

        private func consume(_ data: Data) {
            if bodyStarted != nil {
                received += data.count
            } else {
                header.append(data)
                guard let end = header.range(of: Self.headerEnd) else {
                    if header.count >= Self.bufferSize { finish(nil) }
                    return
                }
                guard end.lowerBound < Self.bufferSize, validHeader(header[..<end.lowerBound]) else { finish(nil); return }
                received = header.count - end.upperBound
                header.removeAll()
                bodyStarted = DispatchTime.now().uptimeNanoseconds
            }
            if received >= NodeDownloadProbe.sampleBytes, let bodyStarted {
                let elapsed = max(1_000_000, DispatchTime.now().uptimeNanoseconds - bodyStarted)
                finish(Double(NodeDownloadProbe.sampleBytes) * 8_000 / Double(elapsed))
            }
        }

        private func validHeader(_ header: Data) -> Bool {
            let lines = String(decoding: header, as: UTF8.self).components(separatedBy: "\r\n")
            guard let status = lines.first?.split(separator: " "), status.count >= 2,
                  (status[0] == "HTTP/1.0" || status[0] == "HTTP/1.1"), status[1] == "200" else { return false }
            return lines.dropFirst().contains { line in
                let parts = line.split(separator: ":", maxSplits: 1)
                return parts.count == 2 && parts[0].lowercased() == "content-length" &&
                    Int(String(parts[1]).trimmingCharacters(in: .whitespaces)) == NodeDownloadProbe.sampleBytes
            }
        }

        private func finish(_ mbps: Double?) {
            guard !finished else { return }
            finished = true
            connection.stateUpdateHandler = nil
            connection.cancel()
            completion?.resume(returning: mbps)
            completion = nil
        }
    }
}
