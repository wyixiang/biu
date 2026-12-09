import Foundation
import SwiftUI
#if os(iOS)
import BiuCore
#endif

@MainActor
final class BiuModel: ObservableObject {
    enum LinkState { case disconnected, connecting, connected, disconnecting }
    @Published private(set) var state: LinkState = .disconnected
    @Published private(set) var profile: Subscription?
    @Published private(set) var metadata: [String: NodeSample] = [:]
    @Published private(set) var traffic: Traffic?
    @Published private(set) var activeNode: String?
    @Published private(set) var records: [RouteAudit.Entry] = []
    @Published private(set) var working = false
    @Published private(set) var testing = false
    @Published private(set) var message = ""
    @Published var mode: RoutingMode = .ikerRule
    @Published var filter: NodeScope = .all
    @Published private(set) var selection = SessionDescriptor.automatic
    private(set) var root: URL?
    private(set) var descriptor: SessionDescriptor?
    private let driver = PlatformTunnel()
    private var audit: RouteAudit?
    private var monitors: [Task<Void, Never>] = []
    private let defaults = UserDefaults.standard
    private var loaded = false

    var online: Bool { SubscriptionKeychain.address() != nil }
    private var profileFile: URL? { root?.appendingPathComponent("subscription.yaml") }
    private var profileInfo: URL? { root?.appendingPathComponent("subscription.json") }

    func load() async {
        guard !loaded else { return }
        loaded = true
        do {
            let root = try SessionDescriptor.root()
            self.root = root
            audit = RouteAudit(root: root)
            mode = defaults.string(forKey: "routing").flatMap(RoutingMode.init(rawValue:)) ?? .ikerRule
            filter = defaults.string(forKey: "nodeFilter").flatMap(NodeScope.init(rawValue:)) ?? .all
            selection = defaults.string(forKey: "selection") ?? ""
            if let info = profileInfo, let data = try? Data(contentsOf: info) {
                profile = try? JSONDecoder().decode(Subscription.self, from: data)
            }
            if profile == nil, let file = profileFile, let data = try? Data(contentsOf: file) {
                profile = try? Subscription.inspect(data)
            }
            if let descriptor = try await driver.restore(root: root) {
                self.descriptor = descriptor
                state = .connected
                monitor(descriptor)
            }
        } catch { fail(error) }
    }

    func setFilter(_ scope: NodeScope) {
        filter = scope
        defaults.set(scope.rawValue, forKey: "nodeFilter")
    }

    func setMode(_ value: RoutingMode) {
        mode = value
        defaults.set(value.rawValue, forKey: "routing")
        if state == .connected { message = "分流策略将在下次连接时应用。" }
    }

    func importText(_ text: String) async {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let url = URL(string: trimmed), HTTPSOnly.accepts(url) else { fail(BiuError.invalidSubscription); return }
        await perform {
            let (data, http) = try await HTTPSOnly.fetch(url, maxBytes: Subscription.maximumBytes, agent: "Clash.Meta/1.19.34")
            try save(data, usage: http.value(forHTTPHeaderField: "Subscription-Userinfo"), address: trimmed)
        }
    }

    func refreshSubscription() async {
        if let address = SubscriptionKeychain.address() { await importText(address) }
    }

    func importFile(_ url: URL) async {
        await perform {
            let access = url.startAccessingSecurityScopedResource()
            defer { if access { url.stopAccessingSecurityScopedResource() } }
            guard let size = try url.resourceValues(forKeys: [.fileSizeKey]).fileSize,
                  size <= Subscription.maximumBytes else { throw BiuError.invalidSubscription }
            try save(Data(contentsOf: url), usage: nil, address: nil)
        }
    }

    private func save(_ data: Data, usage: String?, address: String?) throws {
        let inspected = try Subscription.inspect(data, usage: usage)
        guard let file = profileFile, let info = profileInfo else { throw BiuError.groupUnavailable }
        try PrivateFile.write(data, to: file)
        try PrivateFile.write(JSONEncoder().encode(inspected), to: info)
        try SubscriptionKeychain.save(address)
        profile = inspected
        if !inspected.names.contains(selection) { selection = ""; defaults.removeObject(forKey: "selection") }
        defaults.removeObject(forKey: "preferred")
        metadata = [:]
        message = state == .connected ? "订阅已更新，下次连接使用新节点。" : "已导入 \(inspected.names.count) 个节点。"
    }

    func ruleText() throws -> Data {
        guard let root, let fallback = Bundle.main.url(forResource: "ikerRule", withExtension: "yaml") else {
            throw BiuError.invalidRules
        }
        let saved = root.appendingPathComponent("ikerRule.yaml")
        if let data = try? Data(contentsOf: saved), (try? RuleSet.parse(data)) != nil { return data }
        return try Data(contentsOf: fallback)
    }

    func syncRules() async {
        await perform {
            guard let root else { throw BiuError.groupUnavailable }
            let (data, _) = try await HTTPSOnly.fetch(RuleSet.source, maxBytes: RuleSet.maximumBytes, agent: "biu-apple")
            let rules = try RuleSet.parse(data)
            try PrivateFile.write(data, to: root.appendingPathComponent("ikerRule.yaml"))
            message = "已保存 \(rules.count) 条规则，下次连接时应用。"
        }
    }

    func toggle() async {
        guard !working, !testing, let root, let profileFile else { return }
        if state == .connected {
            state = .disconnecting
            do {
                try await driver.stop()
                resetLink(root: root)
            } catch { state = .connected; fail(error) }
            return
        }
        guard state == .disconnected, profile != nil else { fail(BiuError.missingProfile); return }
        state = .connecting
        message = "正在启动并检查节点…"
        do {
            let created = try BiuConfiguration.prepare(root: root, profile: profileFile, shared: ruleText(), mode: mode,
                selection: selection, preferred: defaults.string(forKey: "preferred"))
            descriptor = created
            try await driver.start(created, root: root)
            state = .connected
            message = ""
            monitor(created)
            if selection.isEmpty && created.preferred != nil && created.routing != .direct { await measure(includeDownloads: false) }
        } catch {
            try? await driver.stop()
            resetLink(root: root)
            fail(error)
        }
    }

    private func resetLink(root: URL) {
        for task in monitors { task.cancel() }
        monitors.removeAll()
        if let descriptor { try? FileManager.default.removeItem(at: descriptor.directory(in: root)) }
        descriptor = nil
        state = .disconnected
        activeNode = nil
        traffic = nil
    }

    func choose(_ name: String) async {
        guard !working, !testing, state == .connected || state == .disconnected else { return }
        await perform {
            if !name.isEmpty, let descriptor, state == .connected, descriptor.routing != .direct {
                let controller = MihomoController(descriptor: descriptor)
                try await controller.select(name)
                activeNode = name
            }
            selection = name
            defaults.set(name, forKey: "selection")
        }
        if selection.isEmpty && state == .connected { await measure(includeDownloads: false) }
    }

    func measure(includeDownloads: Bool = true) async {
        guard !testing, !working, state == .connected || state == .disconnected,
              let root, let file = profileFile, let profile else { return }
        testing = true
        defer { testing = false }
        queueSamples(profile.names, keepDownloads: !includeDownloads)
        do {
            if let descriptor, state == .connected {
                try await scan(MihomoController(descriptor: descriptor), canSwitch: descriptor.routing != .direct,
                               includeDownloads: includeDownloads)
            } else {
                let probe = try BiuConfiguration.prepare(root: root, profile: file, shared: ruleText(), mode: .global,
                                                         selection: "", preferred: nil)
                let folder = probe.directory(in: root)
                defer { try? FileManager.default.removeItem(at: folder) }
                #if os(iOS)
                guard BiuCoreStart(folder.path, folder.appendingPathComponent("runtime.json").path, -1) == 0 else {
                    throw BiuError.launchFailed
                }
                defer { BiuCoreStop() }
                #else
                let engine = try PlatformTunnel.launch(probe, root: root)
                defer { if engine.isRunning { engine.terminate() } }
                #endif
                try await scan(MihomoController(descriptor: probe), canSwitch: false, includeDownloads: includeDownloads)
            }
        } catch {
            metadata = [:]
            fail(error)
        }
    }

    private func queueSamples(_ names: [String], keepDownloads: Bool) {
        metadata = Dictionary(uniqueKeysWithValues: names.map { name in
            var sample = NodeSample(name: name, status: .queued)
            if keepDownloads {
                sample.downloadMbps = metadata[name]?.downloadMbps
                sample.downloadStatus = metadata[name]?.downloadStatus
            }
            return (name, sample)
        })
    }

    private func scan(_ controller: MihomoController, canSwitch: Bool, includeDownloads: Bool) async throws {
        let names = try await controller.waitForNodes()
        let active = canSwitch && includeDownloads ? (try? await controller.selected()) ?? activeNode : nil
        queueSamples(names, keepDownloads: !includeDownloads)
        message = "正在测试节点延迟…"
        let results = await controller.scan(names) { sample in
            var updated = sample
            updated.downloadMbps = self.metadata[sample.name]?.downloadMbps
            updated.downloadStatus = self.metadata[sample.name]?.downloadStatus
            self.metadata[sample.name] = updated
        }
        try Task.checkCancellation()
        var summary = "延迟 \(results.filter { $0.latency != nil }.count) / \(names.count) 成功"
        if includeDownloads {
            message = "正在测试下载 · 延迟前 30% 和当前节点"
            if let report = await controller.scanDownloads(results, active: active, progress: { self.metadata[$0.name] = $0 }) {
                summary += " · 下载 \(report.succeeded) / \(report.total) 成功"
            } else {
                summary += " · 重连后可测下载"
            }
        }
        try Task.checkCancellation()
        if let node = MihomoController.preferred(results, current: selection.isEmpty ? activeNode : nil) {
            defaults.set(node, forKey: "preferred")
            if selection.isEmpty && canSwitch { try await controller.select(node); activeNode = node }
        }
        message = summary
    }

    private func monitor(_ descriptor: SessionDescriptor) {
        for task in monitors { task.cancel() }
        let controller = MihomoController(descriptor: descriptor)
        monitors = [
            Task { [weak self] in
                while let self, !Task.isCancelled {
                    if self.state == .connected && !self.driver.running, let root = self.root {
                        do {
                            try await self.driver.stop()
                            self.resetLink(root: root)
                            self.message = "连接已断开。"
                        } catch { self.message = "内核已退出，系统网络设置仍待恢复。请再点一次断开连接。" }
                        return
                    }
                    self.activeNode = (try? await controller.selected()) ?? nil
                    if let audit = self.audit { self.records = await audit.snapshot() }
                    try? await Task.sleep(for: .seconds(2))
                }
            },
            Task { [weak self] in
                while !Task.isCancelled {
                    do {
                        try await controller.stream("traffic") { line in
                            if let self, self.descriptor == descriptor {
                                self.traffic = try? JSONDecoder().decode(Traffic.self, from: Data(line.utf8))
                            }
                        }
                    } catch { if let self { self.traffic = nil } }
                    try? await Task.sleep(for: .seconds(2))
                }
            },
            Task { [weak self] in
                guard let audit = self?.audit, descriptor.routing == .ikerRule else { return }
                while !Task.isCancelled {
                    try? await controller.stream("logs") { line in
                        Task { await audit.capture(line, mode: descriptor.routing) }
                    }
                    try? await Task.sleep(for: .seconds(2))
                }
            }
        ]
    }

    func exportAudit() async throws -> (data: Data, filename: String) {
        guard let audit else { throw BiuError.groupUnavailable }
        return try await audit.export()
    }

    #if os(macOS)
    func terminate() -> Bool {
        do { try driver.stopImmediately(); return true }
        catch { fail(error); return false }
    }
    #endif

    private func perform(_ action: () async throws -> Void) async {
        guard !working, !testing, state != .connecting, state != .disconnecting else { return }
        working = true
        defer { working = false }
        do { try await action() }
        catch { fail(error) }
    }

    func fail(_ error: Error) {
        // System and HTTP errors may include filesystem paths or a tokenized subscription URL.
        message = (error as? BiuError)?.errorDescription ?? "操作失败，请检查网络、签名或文件权限。"
    }
}
