import Foundation

enum BiuError: LocalizedError {
    case groupUnavailable, missingProfile, invalidSubscription, invalidRules, missingGeoData
    case launchFailed, controllerUnavailable, noReachableNode, authorizationFailed, unsupportedConfiguration

    var errorDescription: String? {
        switch self {
        case .groupUnavailable: "无法读取 biu 的共享目录，请检查 App Group 签名。"
        case .missingProfile: "请先导入 ClashMeta 订阅。"
        case .invalidSubscription: "订阅无效或没有可用的 ClashMeta 节点。"
        case .invalidRules: "ikerRule 配置格式错误。"
        case .missingGeoData: "安装包缺少 GeoIP 或 GeoSite 数据。"
        case .launchFailed: "Mihomo 未能启动。"
        case .controllerUnavailable: "无法连接本机 Mihomo 控制接口。"
        case .noReachableNode: "没有测到可用节点，可以改选已知节点试试。"
        case .authorizationFailed: "无法保存系统网络设置。"
        case .unsupportedConfiguration: "当前版本无法使用这份配置。"
        }
    }
}

enum RoutingMode: String, Codable, CaseIterable, Identifiable, Sendable {
    case ikerRule, rules, global, direct
    var id: Self { self }
    var label: String {
        switch self {
        case .ikerRule: "ikerRule"
        case .rules: "规则"
        case .global: "全局"
        case .direct: "直连"
        }
    }
}

struct SessionDescriptor: Codable, Equatable, Sendable {
    static let entryFilename = "session.json"
    static let group = "group.net.personaltunnel.biu"
    static let provider = "net.personaltunnel.biu.packet-tunnel"
    static let selector = "Biu"
    static let subscriptionProvider = "subscription"
    static let automatic = ""
    static let probeURL = "https://www.gstatic.com/generate_204"
    static let mtu = 1500
    static let tunnelAddress = "172.19.0.1"
    static let tunnelDNS = "172.19.0.2"
    static let tunnelAddress6 = "fdfe:dcba:9876::1"

    let id: UUID
    let controller: UInt16
    let proxy: UInt16?
    let downloadPorts: [UInt16]?
    let secret: String
    let routing: RoutingMode
    let selection: String
    let preferred: String?

    func downloadGroup(_ slot: Int) -> String {
        "biu-download-\(id.uuidString)-\(slot)"
    }

    func directory(in root: URL) -> URL {
        root.appendingPathComponent(id.uuidString, isDirectory: true)
    }

    static func root() throws -> URL {
        #if os(iOS)
        guard let container = FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: group) else {
            throw BiuError.groupUnavailable
        }
        #else
        guard let container = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first else {
            throw BiuError.groupUnavailable
        }
        #endif
        let root = container.appendingPathComponent("biu", isDirectory: true)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true,
                                                attributes: [.posixPermissions: 0o700])
        return root
    }
}
