import Darwin
import Foundation
import Security
import Yams

struct Subscription: Codable, Equatable {
    static let maximumBytes = 4 * 1024 * 1024
    var names: [String]
    var used: UInt64?
    var total: UInt64?
    var expires: Date?
    var updated: Date

    var remaining: UInt64? {
        guard let total, let used else { return nil }
        return total > used ? total - used : 0
    }

    static func inspect(_ data: Data, usage: String? = nil) throws -> Subscription {
        guard !data.isEmpty, data.count <= maximumBytes,
              let yaml = String(data: data, encoding: .utf8),
              let loaded = try? Yams.load(yaml: yaml),
              let document = loaded as? [String: Any],
              let entries = document["proxies"] as? [[String: Any]] else { throw BiuError.invalidSubscription }
        let reserved: Set<String> = ["Biu", "DIRECT", "REJECT", "REJECT-DROP", "COMPATIBLE", "PASS", "GLOBAL"]
        var seen = Set<String>()
        var names = [String]()
        for entry in entries {
            guard let name = entry["name"] as? String, !name.isEmpty, name.utf8.count <= 256,
                  entry["type"] is String, !reserved.contains(name), seen.insert(name).inserted,
                  name.rangeOfCharacter(from: .controlCharacters) == nil else { continue }
            if name.range(of: #"^(剩余流量\s*[:：]|距离下次重置剩余\s*[:：]|套餐到期\s*[:：]|官网\s*[:：]?\s*[a-zA-Z0-9-]+\.)"#,
                          options: .regularExpression) == nil { names.append(name) }
        }
        guard !names.isEmpty else { throw BiuError.invalidSubscription }
        var fields = [String: UInt64]()
        for item in (usage ?? "").split(separator: ";") {
            let parts = item.split(separator: "=", maxSplits: 1)
            guard parts.count == 2, let value = UInt64(parts[1].trimmingCharacters(in: .whitespaces)) else { continue }
            fields[parts[0].trimmingCharacters(in: .whitespaces).lowercased()] = value
        }
        let sum = (fields["upload"] ?? 0).addingReportingOverflow(fields["download"] ?? 0)
        let used = !sum.overflow && (fields["upload"] != nil || fields["download"] != nil) ? sum.partialValue : nil
        let expires = fields["expire"].flatMap { $0 > 0 && $0 < 253402300800 ? Date(timeIntervalSince1970: Double($0)) : nil }
        return Subscription(names: names, used: used, total: fields["total"], expires: expires, updated: Date())
    }
}

final class HTTPSOnly: NSObject, URLSessionTaskDelegate {
    static func accepts(_ url: URL) -> Bool {
        url.scheme?.lowercased() == "https" && url.host?.isEmpty == false && url.user == nil && url.password == nil
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
        completionHandler(request.url.map(Self.accepts) == true && task.countOfBytesReceived < 262144 ? request : nil)
    }

    static func fetch(_ url: URL, maxBytes: Int, agent: String) async throws -> (Data, HTTPURLResponse) {
        guard accepts(url) else { throw BiuError.invalidSubscription }
        var request = URLRequest(url: url, timeoutInterval: 20)
        request.setValue(agent, forHTTPHeaderField: "User-Agent")
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForResource = 45
        let session = URLSession(configuration: config, delegate: HTTPSOnly(), delegateQueue: nil)
        defer { session.invalidateAndCancel() }
        let (stream, response) = try await session.bytes(for: request)
        guard let http = response as? HTTPURLResponse, http.statusCode == 200,
              response.expectedContentLength <= Int64(maxBytes) else { throw BiuError.invalidSubscription }
        var data = Data()
        for try await byte in stream {
            guard data.count < maxBytes else { throw BiuError.invalidSubscription }
            data.append(byte)
        }
        return (data, http)
    }
}

enum NodeScope: String, CaseIterable, Identifiable {
    case all, japan, us
    var id: Self { self }
    var label: String {
        switch self {
        case .all: "全部"
        case .japan: "只看日本"
        case .us: "只看美国"
        }
    }

    func includes(_ name: String) -> Bool {
        guard self != .all else { return true }
        let normalized = name.precomposedStringWithCompatibilityMapping
        let japan = normalized.range(of: #"🇯🇵|日本|东京|東京|大阪|名古屋|福岡|福冈|札幌|横浜|横滨|(?<![a-z])(?:jp\d*|japan|tokyo|osaka|nagoya|fukuoka|sapporo|yokohama)(?![a-z])"#, options: [.regularExpression, .caseInsensitive]) != nil
        let us = normalized.range(of: #"🇺🇸|美国|美國|美西|美东|美東|洛杉矶|洛杉磯|纽约|紐約|旧金山|舊金山|西雅图|西雅圖|芝加哥|达拉斯|達拉斯|迈阿密|邁阿密|拉斯维加斯|拉斯維加斯|亚特兰大|亞特蘭大|(?<![a-z])(?:usa?\d*|united[\s_-]+states|los[\s_-]*angeles|new[\s_-]*york|san[\s_-]*francisco|san[\s_-]*jose|seattle|chicago|dallas|miami|las[\s_-]*vegas|atlanta|lax|nyc|sfo|sjc)(?![a-z])"#, options: [.regularExpression, .caseInsensitive]) != nil
        return self == .japan ? japan && !us : us && !japan
    }
}

enum RuleSet {
    static let source = URL(string: "https://raw.githubusercontent.com/wyixiang/ikerRule/main/rules/ikerRule.yaml")!
    static let maximumBytes = 256 * 1024
    static let lan = ["DOMAIN,localhost,DIRECT", "DOMAIN-SUFFIX,local,DIRECT", "DOMAIN-SUFFIX,lan,DIRECT",
                      "IP-CIDR,127.0.0.0/8,DIRECT,no-resolve", "IP-CIDR,10.0.0.0/8,DIRECT,no-resolve",
                      "IP-CIDR,172.16.0.0/12,DIRECT,no-resolve", "IP-CIDR,192.168.0.0/16,DIRECT,no-resolve",
                      "IP-CIDR6,::1/128,DIRECT,no-resolve", "IP-CIDR6,fc00::/7,DIRECT,no-resolve"]
    static let useGeo: Set<RoutingMode> = [.rules, .ikerRule]

    static func parse(_ data: Data) throws -> [String] {
        guard data.count <= maximumBytes, let source = String(data: data, encoding: .utf8),
              let document = try? Yams.load(yaml: source) as? [String: Any],
              document.count == 1, let rules = document["rules"] as? [String],
              rules.count <= 2048, rules.suffix(2).elementsEqual(["MATCH,PROXY", "MATCH,REJECT"]) else {
            throw BiuError.invalidRules
        }
        let kinds: Set<String> = ["DOMAIN", "DOMAIN-SUFFIX", "DOMAIN-KEYWORD", "DOMAIN-REGEX", "GEOSITE", "GEOIP", "IP-CIDR", "IP-CIDR6"]
        guard lan.allSatisfy(rules.contains) else { throw BiuError.invalidRules }
        for rule in rules.dropLast(2) {
            let parts = rule.split(separator: ",", omittingEmptySubsequences: false)
            guard (3...4).contains(parts.count), kinds.contains(String(parts[0])),
                  !parts[1].isEmpty, ["PROXY","DIRECT","REJECT"].contains(parts[2]),
                  parts.count == 3 || parts[3] == "no-resolve",
                  rule.utf8.count <= 1024, rule.rangeOfCharacter(from: .controlCharacters) == nil else {
                throw BiuError.invalidRules
            }
        }
        return rules
    }

    static func rules(for mode: RoutingMode, shared: Data) throws -> [String] {
        let group = SessionDescriptor.selector
        switch mode {
        case .ikerRule:
            return try parse(shared).map { rule in
                var pieces = rule.split(separator: ",", omittingEmptySubsequences: false).map(String.init)
                let index = pieces.count == 2 ? 1 : 2
                if pieces[index] == "PROXY" { pieces[index] = group }
                return pieces.joined(separator: ",")
            }
        case .rules: return lan + ["GEOSITE,cn,DIRECT", "GEOIP,CN,DIRECT", "MATCH,\(group)"]
        case .global: return ["MATCH,\(group)"]
        case .direct: return ["MATCH,DIRECT"]
        }
    }
}

enum BiuConfiguration {
    static func make(session: SessionDescriptor, rules: [String], tunnel: Bool) throws -> Data {
        let notice = #"^(剩余流量\s*[:：]|距离下次重置剩余\s*[:：]|套餐到期\s*[:：]|官网\s*[:：]?\s*[a-zA-Z0-9-]+\.)"#
        var config: [String: Any] = [
            "allow-lan": false, "bind-address": "127.0.0.1", "mode": "rule", "profile": ["store-selected": false],
            "external-controller": "127.0.0.1:\(session.controller)", "secret": session.secret,
            "geodata-mode": true, "log-level": "info", "find-process-mode": "off", "ipv6": true,
            "proxy-providers": [SessionDescriptor.subscriptionProvider: ["type": "file", "path": "nodes.yaml", "exclude-filter": notice]],
            "rules": rules
        ]
        var groups: [[String: Any]] = [["name": SessionDescriptor.selector, "type": "select", "proxies": ["REJECT"],
                                        "use": [SessionDescriptor.subscriptionProvider]]]
        if let proxy = session.proxy { config["mixed-port"] = proxy }
        if let ports = session.downloadPorts {
            groups += ports.indices.map {
                ["name": session.downloadGroup($0), "type": "select", "proxies": ["REJECT"],
                 "use": [SessionDescriptor.subscriptionProvider]]
            }
            config["tunnels"] = ports.enumerated().map { slot, port -> [String: Any] in
                ["network": ["tcp"], "address": "127.0.0.1:\(port)",
                 "target": "\(NodeDownloadProbe.host):443", "proxy": session.downloadGroup(slot)]
            }
        }
        config["proxy-groups"] = groups
        if tunnel {
            config["tun"] = ["enable": true, "device": "utun0", "stack": "gvisor",
                             "mtu": SessionDescriptor.mtu, "auto-route": false, "auto-detect-interface": false,
                             "inet4-address": ["\(SessionDescriptor.tunnelAddress)/30"],
                             "inet6-address": ["\(SessionDescriptor.tunnelAddress6)/126"],
                             "dns-hijack": ["any:53", "tcp://any:53"]]
            config["dns"] = ["enable": true, "ipv6": true, "enhanced-mode": "fake-ip",
                             "default-nameserver": ["223.5.5.5"], "nameserver": ["https://1.1.1.1/dns-query", "https://223.5.5.5/dns-query"],
                             "proxy-server-nameserver": ["https://223.5.5.5/dns-query"],
                             "fake-ip-filter": ["localhost", "+.local", "+.lan", "+.home.arpa"]]
        }
        return try JSONSerialization.data(withJSONObject: config, options: [.sortedKeys, .withoutEscapingSlashes])
    }

    static func freePort(excluding: Set<UInt16> = []) throws -> UInt16 {
        for _ in 0..<8 {
            let fd = socket(AF_INET, SOCK_STREAM, 0)
            guard fd >= 0 else { throw BiuError.launchFailed }
            defer { close(fd) }
            var address = sockaddr_in()
            address.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
            address.sin_family = sa_family_t(AF_INET)
            address.sin_addr.s_addr = inet_addr("127.0.0.1")
            var length = socklen_t(MemoryLayout<sockaddr_in>.size)
            let bound = withUnsafePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(fd, $0, length) } }
            guard bound == 0 else { continue }
            let found = withUnsafeMutablePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(fd, $0, &length) } }
            let port = UInt16(bigEndian: address.sin_port)
            if found == 0, port != 0, !excluding.contains(port) { return port }
        }
        throw BiuError.launchFailed
    }

    static func prepare(root: URL, profile: URL, shared: Data, mode: RoutingMode, selection: String, preferred: String?) throws -> SessionDescriptor {
        let controller = try freePort()
        #if os(macOS)
        let proxy: UInt16? = try freePort(excluding: [controller])
        #else
        let proxy: UInt16? = nil
        #endif
        var reserved: Set<UInt16> = [controller]
        if let proxy { reserved.insert(proxy) }
        let downloadPorts = try (0..<NodeDownloadProbe.workers).map { _ in
            let port = try freePort(excluding: reserved)
            reserved.insert(port)
            return port
        }
        let session = SessionDescriptor(id: UUID(), controller: controller, proxy: proxy, downloadPorts: downloadPorts,
                                        secret: UUID().uuidString + UUID().uuidString, routing: mode,
                                        selection: selection, preferred: preferred)
        let directory = session.directory(in: root)
        let fm = FileManager.default
        try fm.createDirectory(at: directory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        do {
            try fm.copyItem(at: profile, to: directory.appendingPathComponent("nodes.yaml"))
            if RuleSet.useGeo.contains(mode) {
                for name in ["GeoIP", "GeoSite"] {
                    guard let geo = Bundle.main.url(forResource: name, withExtension: "dat") else { throw BiuError.missingGeoData }
                    try fm.copyItem(at: geo, to: directory.appendingPathComponent(name + ".dat"))
                }
            }
            let config = try make(session: session, rules: RuleSet.rules(for: mode, shared: shared), tunnel: proxy == nil)
            try PrivateFile.write(config, to: directory.appendingPathComponent("runtime.json"))
            try PrivateFile.write(JSONEncoder().encode(session), to: directory.appendingPathComponent(SessionDescriptor.entryFilename))
            return session
        } catch {
            try? fm.removeItem(at: directory)
            throw error
        }
    }
}

enum PrivateFile {
    static func write(_ data: Data, to url: URL) throws {
        try data.write(to: url, options: .atomic)
        try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
    }
}

enum SubscriptionKeychain {
    static let key: [String: Any] = [kSecClass as String: kSecClassGenericPassword,
        kSecAttrService as String: "net.personaltunnel.biu", kSecAttrAccount as String: "subscription"]

    static func address() -> String? {
        var query = key
        query[kSecReturnData as String] = true
        query[kSecMatchLimit as String] = kSecMatchLimitOne
        var item: CFTypeRef?
        guard SecItemCopyMatching(query as CFDictionary, &item) == errSecSuccess, let data = item as? Data else { return nil }
        return String(data: data, encoding: .utf8)
    }

    static func save(_ value: String?) throws {
        guard let value else {
            let result = SecItemDelete(key as CFDictionary)
            if result != errSecSuccess && result != errSecItemNotFound { throw BiuError.authorizationFailed }
            return
        }
        let data = Data(value.utf8)
        let result = SecItemUpdate(key as CFDictionary, [kSecValueData as String: data] as CFDictionary)
        if result == errSecSuccess { return }
        guard result == errSecItemNotFound else { throw BiuError.authorizationFailed }
        var entry = key
        entry[kSecValueData as String] = data
        #if os(iOS)
        entry[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        #endif
        guard SecItemAdd(entry as CFDictionary, nil) == errSecSuccess else { throw BiuError.authorizationFailed }
    }
}
