import Foundation

actor RouteAudit {
    struct Entry: Codable, Hashable {
        let day: String
        let target: String
        let rule: String
        let route: String
        let outcome: String
    }

    private struct Event: Decodable { let payload: String }
    private struct Summary: Codable {
        struct Row: Codable {
            let day, target, rule, route, outcome: String
            let samples: Int
        }
        let version: Int
        let machineId: String
        let rows: [Row]
    }

    private let root: URL
    private var recent: [Entry] = []
    private let utc: Calendar = {
        var calendar = Calendar(identifier: .gregorian)
        calendar.timeZone = TimeZone(secondsFromGMT: 0)!
        return calendar
    }()

    init(root: URL) { self.root = root }

    func snapshot() -> [Entry] { recent }

    static func parse(_ payload: String, day: String) -> Entry? {
        guard payload.utf8.count <= 4096 else { return nil }
        func captures(_ expression: String) -> [String]? {
            guard let pattern = try? NSRegularExpression(pattern: expression),
                  let result = pattern.firstMatch(in: payload, range: NSRange(payload.startIndex..., in: payload)) else { return nil }
            return (1..<result.numberOfRanges).compactMap { index in Range(result.range(at: index), in: payload).map { String(payload[$0]) } }
        }
        let success = captures(#"-->\s+([^\s]+)\s+match\s+([A-Za-z0-9]+)(?:\([^\r\n]*?\))?\s+using\s+([^\s\[]+)"#)
        let failure = captures(#"\] dial (DIRECT|Biu|REJECT) \(match ([A-Za-z0-9]+)/[^)]*\) .+? --> (\S+) error:"#)
        let match: (target: String, kind: String, route: String, outcome: String)
        if let success, success.count == 3 { match = (success[0], success[1], success[2], "connected") }
        else if let failure, failure.count == 3 { match = (failure[2], failure[1], failure[0], "failed") }
        else { return nil }
        let target = match.target.split(separator: ":", maxSplits: 1).first?.lowercased() ?? ""
        let suffixes: Set<String> = ["alt", "arpa", "corp", "example", "home", "internal", "intranet", "invalid",
                                     "lan", "local", "localdomain", "localhost", "onion", "test"]
        let labels = target.split(separator: ".", omittingEmptySubsequences: false)
        // Export public-looking domain names only. IP literals, paths, local names and node names stay out.
        guard target.utf8.count <= 253, labels.count >= 2,
              let suffix = labels.last, suffix.range(of: #"[a-z]"#, options: .regularExpression) != nil,
              !suffixes.contains(String(suffix)),
              labels.allSatisfy({ $0.utf8.count <= 63 && $0.range(of: #"^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$"#, options: .regularExpression) != nil }) else { return nil }
        let rule = match.kind.lowercased()
        let allowed: Set<String> = ["domain", "domainsuffix", "domainkeyword", "domainregex", "geosite", "geoip", "ipcidr", "ipcidr6", "match"]
        guard allowed.contains(rule) else { return nil }
        let route = match.route
        guard ["DIRECT", "REJECT", SessionDescriptor.selector].contains(route) else { return nil }
        return Entry(day: day, target: target, rule: rule,
                     route: route == SessionDescriptor.selector ? "PROXY" : route,
                     outcome: route == "REJECT" ? "failed" : match.outcome)
    }

    func capture(_ line: String, mode: RoutingMode) {
        guard mode == .ikerRule, let event = try? JSONDecoder().decode(Event.self, from: Data(line.utf8)),
              let entry = Self.parse(event.payload, day: day(Date())),
              let encoded = try? JSONEncoder().encode(entry) else { return }
        recent.insert(entry, at: 0)
        if recent.count > 75 { recent.removeLast() }
        let path = root.appendingPathComponent("route-\(entry.day).jsonl")
        do {
            if !FileManager.default.fileExists(atPath: path.path) {
                try PrivateFile.write(Data(), to: path)
                removeOld()
            }
            let handle = try FileHandle(forWritingTo: path)
            defer { try? handle.close() }
            guard try handle.seekToEnd() <= 4 * 1024 * 1024 else { return }
            try handle.write(contentsOf: encoded + Data([10]))
        } catch { }
    }

    func export() throws -> (data: Data, filename: String) {
        var rows = [Entry: Int]()
        for offset in 0..<7 {
            guard let date = utc.date(byAdding: .day, value: -offset, to: Date()) else { continue }
            let path = root.appendingPathComponent("route-\(day(date)).jsonl")
            guard let data = try? Data(contentsOf: path), data.count <= 5 * 1024 * 1024 else { continue }
            for line in data.split(separator: 10) {
                if let entry = try? JSONDecoder().decode(Entry.self, from: Data(line)) {
                    guard rows.count < 40000 || rows[entry] != nil else { throw BiuError.unsupportedConfiguration }
                    rows[entry] = min(1_000_000, rows[entry, default: 0] + 1)
                }
            }
        }
        let idFile = root.appendingPathComponent("route-id")
        let stored = try? String(contentsOf: idFile, encoding: .utf8)
        let id = stored?.range(of: #"^[0-9a-f]{32}$"#, options: .regularExpression) != nil
            ? stored! : UUID().uuidString.lowercased().replacingOccurrences(of: "-", with: "")
        if id != stored { try PrivateFile.write(Data(id.utf8), to: idFile) }
        let entries = rows.map {
            Summary.Row(day: $0.key.day, target: $0.key.target, rule: $0.key.rule, route: $0.key.route,
                        outcome: $0.key.outcome, samples: $0.value)
        }.sorted { ($0.day, $0.target, $0.rule, $0.route, $0.outcome) < ($1.day, $1.target, $1.rule, $1.route, $1.outcome) }
        let data = try JSONEncoder().encode(Summary(version: 1, machineId: id, rows: entries))
        guard data.count <= 16 * 1024 * 1024 else { throw BiuError.unsupportedConfiguration }
        return (data, "route-summary-\(id).json")
    }

    private func day(_ date: Date) -> String {
        let parts = utc.dateComponents([.year, .month, .day], from: date)
        return String(format: "%04d-%02d-%02d", parts.year!, parts.month!, parts.day!)
    }

    private func removeOld() {
        guard let date = utc.date(byAdding: .day, value: -13, to: Date()),
              let paths = try? FileManager.default.contentsOfDirectory(at: root, includingPropertiesForKeys: nil) else { return }
        let cutoff = "route-\(day(date)).jsonl"
        for path in paths where path.lastPathComponent.range(of: #"^route-\d{4}-\d{2}-\d{2}\.jsonl$"#, options: .regularExpression) != nil
            && path.lastPathComponent < cutoff { try? FileManager.default.removeItem(at: path) }
    }
}
