#if os(macOS)
import Foundation
import Security
import SystemConfiguration

struct MacProxySettings {
    private struct Backup: Codable {
        let serviceID: String
        let previous: Data
        let installed: Data
    }

    private let file: URL
    private static let changedKeys: [String] = [
        kSCPropNetProxiesHTTPEnable, kSCPropNetProxiesHTTPProxy, kSCPropNetProxiesHTTPPort,
        kSCPropNetProxiesHTTPSEnable, kSCPropNetProxiesHTTPSProxy, kSCPropNetProxiesHTTPSPort,
        kSCPropNetProxiesProxyAutoConfigEnable, kSCPropNetProxiesProxyAutoDiscoveryEnable
    ].map { $0 as String }

    init(root: URL) { file = root.appendingPathComponent("proxy-recovery.plist") }

    func apply(port: UInt16) throws {
        guard !FileManager.default.fileExists(atPath: file.path), let id = primaryService() else {
            throw BiuError.authorizationFailed
        }
        try withPreferences { preferences in
            let proxy = try Self.proxy(preferences, id: id)
            let old = (SCNetworkProtocolGetConfiguration(proxy) as? [String: Any]) ?? [:]
            var next = old
            let changes: [Any] = [1, "127.0.0.1", Int(port), 1, "127.0.0.1", Int(port), 0, 0]
            for (key, value) in zip(Self.changedKeys, changes) { next[key] = value }
            let before = try PropertyListSerialization.data(fromPropertyList: old, format: .binary, options: 0)
            let applied = try PropertyListSerialization.data(fromPropertyList: next, format: .binary, options: 0)
            let backup = Backup(serviceID: id, previous: before, installed: applied)
            try PrivateFile.write(PropertyListEncoder().encode(backup), to: file)
            guard SCNetworkProtocolSetConfiguration(proxy, next as CFDictionary),
                  SCPreferencesCommitChanges(preferences), SCPreferencesApplyChanges(preferences) else {
                _ = SCNetworkProtocolSetConfiguration(proxy, old as CFDictionary)
                if SCPreferencesCommitChanges(preferences), SCPreferencesApplyChanges(preferences) {
                    try? FileManager.default.removeItem(at: file)
                }
                throw BiuError.authorizationFailed
            }
        }
    }

    func restore() throws {
        guard FileManager.default.fileExists(atPath: file.path) else { return }
        let backup = try PropertyListDecoder().decode(Backup.self, from: Data(contentsOf: file))
        guard let old = try PropertyListSerialization.propertyList(from: backup.previous, format: nil) as? [String: Any],
              let installed = try PropertyListSerialization.propertyList(from: backup.installed, format: nil) as? [String: Any] else {
            throw BiuError.authorizationFailed
        }
        try withPreferences { preferences in
            guard let service = SCNetworkServiceCopy(preferences, backup.serviceID as CFString),
                  let proxy = SCNetworkServiceCopyProtocol(service, kSCNetworkProtocolTypeProxies) else { return }
            var current = (SCNetworkProtocolGetConfiguration(proxy) as? [String: Any]) ?? [:]
            var changed = false
            for key in Self.changedKeys {
                if let owned = installed[key] as? NSObject, owned.isEqual(current[key]) {
                    current[key] = old[key]
                    changed = true
                }
            }
            if changed && (!SCNetworkProtocolSetConfiguration(proxy, current as CFDictionary) ||
                           !SCPreferencesCommitChanges(preferences) || !SCPreferencesApplyChanges(preferences)) {
                throw BiuError.authorizationFailed
            }
        }
        try FileManager.default.removeItem(at: file)
    }

    private func primaryService() -> String? {
        for family in ["IPv4", "IPv6"] {
            let key = "State:/Network/Global/\(family)" as CFString
            if let values = SCDynamicStoreCopyValue(nil, key) as? [String: Any],
               let service = values[kSCDynamicStorePropNetPrimaryService as String] as? String { return service }
        }
        return nil
    }

    private static func proxy(_ preferences: SCPreferences, id: String) throws -> SCNetworkProtocol {
        guard let service = SCNetworkServiceCopy(preferences, id as CFString),
              let proxy = SCNetworkServiceCopyProtocol(service, kSCNetworkProtocolTypeProxies) else {
            throw BiuError.authorizationFailed
        }
        return proxy
    }

    private func withPreferences(_ action: (SCPreferences) throws -> Void) throws {
        var authorization: AuthorizationRef?
        guard AuthorizationCreate(nil, nil, [], &authorization) == errAuthorizationSuccess, let authorization else {
            throw BiuError.authorizationFailed
        }
        defer { AuthorizationFree(authorization, []) }
        guard let preferences = SCPreferencesCreateWithAuthorization(nil, "biu" as CFString, nil, authorization),
              SCPreferencesLock(preferences, true) else { throw BiuError.authorizationFailed }
        defer { SCPreferencesUnlock(preferences) }
        try action(preferences)
    }
}
#endif
