import Darwin
import Foundation
import NetworkExtension

// A local datagram pair carries IP packets between the public NetworkExtension
// packet flow and Mihomo's Darwin TUN reader. Each frame has the Darwin AF header.
final class PacketBridge {
    let engineFD: Int32
    private let flowFD: Int32
    private let flow: NEPacketTunnelFlow
    private let queue = DispatchQueue(label: "biu.packet-bridge")
    private var source: DispatchSourceRead?
    private var stopped = false

    init(flow: NEPacketTunnelFlow) throws {
        var pair: [Int32] = [-1, -1]
        let result = pair.withUnsafeMutableBufferPointer { socketpair(AF_UNIX, SOCK_DGRAM, 0, $0.baseAddress) }
        guard result == 0 else { throw BiuError.launchFailed }
        flowFD = pair[0]
        engineFD = pair[1]
        self.flow = flow
        var buffer: Int32 = 256 * 1024
        var noSignal: Int32 = 1
        for fd in pair {
            _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_SNDBUF, &buffer, socklen_t(MemoryLayout<Int32>.size))
            _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_RCVBUF, &buffer, socklen_t(MemoryLayout<Int32>.size))
            _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSignal, socklen_t(MemoryLayout<Int32>.size))
            _ = fcntl(fd, F_SETFD, FD_CLOEXEC)
        }
        _ = fcntl(flowFD, F_SETFL, O_NONBLOCK)
    }

    func start() {
        queue.sync {
            guard source == nil, !stopped else { return }
            let reader = DispatchSource.makeReadSource(fileDescriptor: flowFD, queue: queue)
            reader.setEventHandler { [weak self] in self?.deliverToDevice() }
            source = reader
            reader.resume()
            receiveFromDevice()
        }
    }

    private func receiveFromDevice() {
        guard !stopped else { return }
        flow.readPackets { [weak self] packets, protocols in
            guard let self else { return }
            self.queue.async {
                guard !self.stopped else { return }
                for (packet, kind) in zip(packets, protocols) {
                    let family = kind.int32Value
                    guard family == AF_INET || family == AF_INET6, !packet.isEmpty else { continue }
                    var header = UInt32(family).bigEndian
                    var frame = withUnsafeBytes(of: &header) { Data($0) }
                    frame.append(packet)
                    // A full local queue drops a packet so the extension stays responsive.
                    _ = frame.withUnsafeBytes { Darwin.send(self.flowFD, $0.baseAddress, $0.count, 0) }
                }
                self.receiveFromDevice()
            }
        }
    }

    private func deliverToDevice() {
        let capacity = SessionDescriptor.mtu + 4
        var scratch = Data(count: capacity)
        var packets = [Data]()
        var protocols = [NSNumber]()
        for _ in 0..<64 {
            let count = scratch.withUnsafeMutableBytes { Darwin.recv(flowFD, $0.baseAddress, capacity, 0) }
            guard count > 4 else { break }
            let family = scratch.prefix(4).reduce(UInt32(0)) { ($0 << 8) | UInt32($1) }
            guard family == UInt32(AF_INET) || family == UInt32(AF_INET6) else { continue }
            packets.append(scratch.subdata(in: 4..<count))
            protocols.append(NSNumber(value: family))
        }
        if !packets.isEmpty { _ = flow.writePackets(packets, withProtocols: protocols) }
    }

    func close() {
        queue.sync {
            guard !stopped else { return }
            stopped = true
            if let source {
                let fd = flowFD
                source.setCancelHandler { _ = Darwin.close(fd) }
                source.cancel()
                self.source = nil
            } else { _ = Darwin.close(flowFD) }
            _ = Darwin.close(engineFD)
        }
    }
}
