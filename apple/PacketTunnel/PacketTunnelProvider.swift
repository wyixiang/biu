import BiuCore
import Foundation
import NetworkExtension

final class PacketTunnelProvider: NEPacketTunnelProvider {
    private var bridge: PacketBridge?
    private var started = false
    private var launch: Task<Void, Never>?

    override func startTunnel(options: [String: NSObject]?, completionHandler: @escaping (Error?) -> Void) {
        launch = Task { @MainActor in
            do {
                let settings = protocolConfiguration as? NETunnelProviderProtocol
                guard let text = settings?.providerConfiguration?["session"] as? String,
                      let id = UUID(uuidString: text) else { throw BiuError.unsupportedConfiguration }
                let root = try SessionDescriptor.root()
                let folder = root.appendingPathComponent(id.uuidString, isDirectory: true)
                let descriptor = try JSONDecoder().decode(SessionDescriptor.self, from: Data(contentsOf: folder.appendingPathComponent(SessionDescriptor.entryFilename)))
                guard descriptor.id == id, descriptor.proxy == nil else { throw BiuError.unsupportedConfiguration }
                let adapter = try PacketBridge(flow: packetFlow)
                bridge = adapter
                let path = folder.appendingPathComponent("runtime.json").path
                guard BiuCoreStart(folder.path, path, adapter.engineFD) == 0 else { throw BiuError.launchFailed }
                started = true
                try await MihomoController(descriptor: descriptor).chooseInitial()
                try Task.checkCancellation()
                try await setTunnelNetworkSettings(networkSettings())
                try Task.checkCancellation()
                adapter.start()
                completionHandler(nil)
            } catch {
                releaseEngine()
                completionHandler(error)
            }
        }
    }

    private func networkSettings() -> NEPacketTunnelNetworkSettings {
        let settings = NEPacketTunnelNetworkSettings(tunnelRemoteAddress: SessionDescriptor.tunnelDNS)
        let ipv4 = NEIPv4Settings(addresses: [SessionDescriptor.tunnelAddress], subnetMasks: ["255.255.255.252"])
        ipv4.includedRoutes = [.default()]
        ipv4.excludedRoutes = [NEIPv4Route(destinationAddress: "127.0.0.0", subnetMask: "255.0.0.0")]
        settings.ipv4Settings = ipv4
        let ipv6 = NEIPv6Settings(addresses: [SessionDescriptor.tunnelAddress6], networkPrefixLengths: [126])
        ipv6.includedRoutes = [.default()]
        settings.ipv6Settings = ipv6
        let dns = NEDNSSettings(servers: [SessionDescriptor.tunnelDNS])
        dns.matchDomains = [""]
        settings.dnsSettings = dns
        settings.mtu = NSNumber(value: SessionDescriptor.mtu)
        return settings
    }

    override func stopTunnel(with reason: NEProviderStopReason, completionHandler: @escaping () -> Void) {
        Task { @MainActor in
            launch?.cancel()
            await launch?.value
            launch = nil
            releaseEngine()
            completionHandler()
        }
    }

    @MainActor private func releaseEngine() {
        if started {
            BiuCoreStop()
            started = false
        }
        bridge?.close()
        bridge = nil
    }
}
