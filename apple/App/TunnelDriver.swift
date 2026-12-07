import Foundation

@MainActor
protocol TunnelDriver: AnyObject {
    func restore(root: URL) async throws -> SessionDescriptor?
    func start(_ descriptor: SessionDescriptor, root: URL) async throws
    func stop() async throws
    var running: Bool { get }
}

#if os(iOS)
import NetworkExtension

@MainActor
final class PlatformTunnel: TunnelDriver {
    private var manager: NETunnelProviderManager?
    var running: Bool { manager?.connection.status == .connected || manager?.connection.status == .reasserting }

    private func configuredManager() async throws -> NETunnelProviderManager {
        if let manager { return manager }
        let installed: [NETunnelProviderManager] = try await withCheckedThrowingContinuation { continuation in
            NETunnelProviderManager.loadAllFromPreferences { managers, error in
                if let error {
                    continuation.resume(throwing: error)
                } else {
                    continuation.resume(returning: managers ?? [])
                }
            }
        }
        let entry = installed.first { candidate in
            (candidate.protocolConfiguration as? NETunnelProviderProtocol)?.providerBundleIdentifier == SessionDescriptor.provider
        } ?? NETunnelProviderManager()
        manager = entry
        return entry
    }

    func restore(root: URL) async throws -> SessionDescriptor? {
        let manager = try await configuredManager()
        guard running, let configuration = manager.protocolConfiguration as? NETunnelProviderProtocol,
              let value = configuration.providerConfiguration?["session"] as? String,
              let id = UUID(uuidString: value) else { return nil }
        let folder = root.appendingPathComponent(id.uuidString, isDirectory: true)
        return try JSONDecoder().decode(SessionDescriptor.self, from: Data(contentsOf: folder.appendingPathComponent(SessionDescriptor.entryFilename)))
    }

    func start(_ descriptor: SessionDescriptor, root: URL) async throws {
        let manager = try await configuredManager()
        let settings = NETunnelProviderProtocol()
        settings.providerBundleIdentifier = SessionDescriptor.provider
        settings.serverAddress = "biu"
        settings.providerConfiguration = ["session": descriptor.id.uuidString]
        manager.protocolConfiguration = settings
        manager.localizedDescription = "biu"
        manager.isEnabled = true
        try await manager.saveToPreferences()
        try await manager.loadFromPreferences()
        do {
            try manager.connection.startVPNTunnel()
            for count in 0..<160 {
                if running { return }
                if count > 12 && (manager.connection.status == .invalid || manager.connection.status == .disconnected) {
                    throw BiuError.launchFailed
                }
                try await Task.sleep(for: .milliseconds(500))
            }
            throw BiuError.launchFailed
        } catch {
            manager.connection.stopVPNTunnel()
            throw error
        }
    }

    func stop() async throws {
        guard let manager else { return }
        manager.connection.stopVPNTunnel()
        for _ in 0..<24 {
            if manager.connection.status == .disconnected || manager.connection.status == .invalid { return }
            try await Task.sleep(for: .milliseconds(250))
        }
        throw BiuError.controllerUnavailable
    }
}
#else
@MainActor
final class PlatformTunnel: TunnelDriver {
    private var engine: Process?
    private var settings: MacProxySettings?
    var running: Bool { engine?.isRunning == true }

    func restore(root: URL) async throws -> SessionDescriptor? {
        let settings = MacProxySettings(root: root)
        try settings.restore()
        self.settings = settings
        return nil
    }

    static func launch(_ descriptor: SessionDescriptor, root: URL) throws -> Process {
        let folder = descriptor.directory(in: root)
        let executable = Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers/mihomo")
        guard FileManager.default.isExecutableFile(atPath: executable.path) else { throw BiuError.launchFailed }
        let process = Process()
        process.executableURL = executable
        process.arguments = ["-d", folder.path, "-f", folder.appendingPathComponent("runtime.json").path]
        process.standardInput = FileHandle.nullDevice
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        try process.run()
        return process
    }

    func start(_ descriptor: SessionDescriptor, root: URL) async throws {
        guard let port = descriptor.proxy else { throw BiuError.launchFailed }
        let settings = MacProxySettings(root: root)
        try settings.restore()
        let process = try Self.launch(descriptor, root: root)
        self.settings = settings
        engine = process
        do {
            try await MihomoController(descriptor: descriptor).chooseInitial()
            guard process.isRunning else { throw BiuError.launchFailed }
            try settings.apply(port: port)
        } catch {
            if process.isRunning { process.terminate() }
            engine = nil
            throw error
        }
    }

    func stop() async throws { try stopImmediately() }

    func stopImmediately() throws {
        try settings?.restore()
        if let engine, engine.isRunning { engine.terminate() }
        engine = nil
    }
}
#endif
