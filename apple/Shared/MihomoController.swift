import Foundation

struct Traffic: Codable, Sendable {
    let up: UInt64
    let down: UInt64
}

struct NodeSample: Identifiable, Sendable {
    let name: String
    var latency: Int?
    var status: Status
    var id: String { name }

    enum Status: Sendable { case queued, testing, done, failed }
}

struct MihomoController: Sendable {
    let descriptor: SessionDescriptor

    private struct Selector: Decodable { let all: [String]; let now: String }
    private struct Latency: Decodable { let delay: Int }
    private struct ProxyDetails: Decodable {
        struct Test: Decodable { let alive: Bool }
        let extra: [String: Test]?
    }

    private func makeRequest(_ segments: [String], method: String = "GET",
                             query: [URLQueryItem] = [], body: Data? = nil) -> URLRequest {
        var parts = URLComponents()
        parts.scheme = "http"
        parts.host = "127.0.0.1"
        parts.port = Int(descriptor.controller)
        var pathCharacters = CharacterSet.urlPathAllowed
        pathCharacters.remove(charactersIn: "/%;?")
        parts.percentEncodedPath = "/" + segments.map {
            $0.addingPercentEncoding(withAllowedCharacters: pathCharacters) ?? ""
        }.joined(separator: "/")
        if !query.isEmpty { parts.queryItems = query }
        var request = URLRequest(url: parts.url!, timeoutInterval: 7)
        request.httpMethod = method
        request.setValue("Bearer " + descriptor.secret, forHTTPHeaderField: "Authorization")
        request.httpBody = body
        if body != nil { request.setValue("application/json", forHTTPHeaderField: "Content-Type") }
        return request
    }

    private func connection() -> URLSession {
        let config = URLSessionConfiguration.ephemeral
        config.connectionProxyDictionary = ["HTTPEnable": 0, "HTTPSEnable": 0, "SOCKSEnable": 0]
        return URLSession(configuration: config, delegate: LocalOnly(), delegateQueue: nil)
    }

    private final class LocalOnly: NSObject, URLSessionTaskDelegate {
        func urlSession(_ session: URLSession, task: URLSessionTask,
                        willPerformHTTPRedirection response: HTTPURLResponse, newRequest request: URLRequest,
                        completionHandler: @escaping (URLRequest?) -> Void) { completionHandler(nil) }
    }

    private func call(_ path: [String], method: String = "GET",
                      query: [URLQueryItem] = [], body: Data? = nil) async throws -> Data {
        let client = connection()
        defer { client.invalidateAndCancel() }
        let (data, response) = try await client.data(for: makeRequest(path, method: method, query: query, body: body))
        guard let http = response as? HTTPURLResponse, (200..<300).contains(http.statusCode) else {
            throw BiuError.controllerUnavailable
        }
        return data
    }

    private func selector() async throws -> Selector {
        try await JSONDecoder().decode(Selector.self, from: call(["proxies", SessionDescriptor.selector]))
    }

    func nodes() async throws -> [String] {
        try await selector().all.filter { $0 != "REJECT" && $0 != "COMPATIBLE" }
    }

    func waitForNodes() async throws -> [String] {
        for _ in 0..<42 {
            try Task.checkCancellation()
            if let names = try? await nodes(), !names.isEmpty { return names }
            try await Task.sleep(for: .milliseconds(150))
        }
        throw BiuError.controllerUnavailable
    }

    func selected() async throws -> String? {
        guard descriptor.routing != .direct else { return nil }
        let name = try await selector().now
        return name == "REJECT" || name == "COMPATIBLE" ? nil : name
    }

    func select(_ node: String) async throws {
        let bytes = try JSONEncoder().encode(["name": node])
        _ = try await call(["proxies", SessionDescriptor.selector], method: "PUT", body: bytes)
    }

    func delay(_ node: String) async -> Int? {
        do {
            let provider = ["providers", "proxies", SessionDescriptor.subscriptionProvider, node]
            let query = [URLQueryItem(name: "url", value: SessionDescriptor.probeURL),
                         URLQueryItem(name: "timeout", value: "3500"), URLQueryItem(name: "expected", value: "204")]
            let probe = try await JSONDecoder().decode(Latency.self, from: call(provider + ["healthcheck"], query: query))
            let record = try await JSONDecoder().decode(ProxyDetails.self, from: call(provider))
            return probe.delay > 0 && record.extra?[SessionDescriptor.probeURL]?.alive == true ? probe.delay : nil
        } catch { return nil }
    }

    private func sample(_ name: String) async -> NodeSample {
        let ms = await delay(name)
        return NodeSample(name: name, latency: ms, status: ms == nil ? .failed : .done)
    }

    @MainActor func scan(_ nodes: [String], progress: (NodeSample) -> Void = { _ in }) async -> [NodeSample] {
        await withTaskGroup(of: NodeSample.self, returning: [NodeSample].self) { group in
            var candidates = nodes.makeIterator()
            for _ in 0..<4 {
                guard let name = candidates.next() else { break }
                progress(NodeSample(name: name, status: .testing))
                group.addTask { await sample(name) }
            }
            var results = [NodeSample]()
            for await result in group {
                results.append(result)
                progress(result)
                if !Task.isCancelled, let name = candidates.next() {
                    progress(NodeSample(name: name, status: .testing))
                    group.addTask { await sample(name) }
                }
            }
            return results
        }
    }

    static func preferred(_ samples: [NodeSample], current: String?) -> String? {
        let reachable = samples.compactMap { sample -> (String, Int)? in sample.latency.map { (sample.name, $0) } }
        guard let fastest = reachable.min(by: { $0.1 == $1.1 ? $0.0 < $1.0 : $0.1 < $1.1 }) else { return nil }
        if let current, let result = reachable.first(where: { $0.0 == current }), result.1 - fastest.1 <= 50 {
            return current
        }
        return fastest.0
    }

    @MainActor func chooseInitial() async throws {
        let names = try await waitForNodes()
        guard descriptor.routing != .direct else { return }
        if !descriptor.selection.isEmpty {
            guard names.contains(descriptor.selection) else { throw BiuError.noReachableNode }
            try await select(descriptor.selection)
        } else if let preferred = descriptor.preferred, names.contains(preferred) {
            try await select(preferred)
        } else {
            let samples = await scan(names)
            try Task.checkCancellation()
            guard let best = Self.preferred(samples, current: nil) else { throw BiuError.noReachableNode }
            try await select(best)
        }
    }

    @MainActor func stream(_ endpoint: String, receive: (String) throws -> Void) async throws {
        let client = connection()
        defer { client.invalidateAndCancel() }
        let (bytes, response) = try await client.bytes(for: makeRequest([endpoint]))
        guard let http = response as? HTTPURLResponse, http.statusCode == 200 else { throw BiuError.controllerUnavailable }
        var line = Data()
        for try await byte in bytes {
            if byte == 10 {
                if let value = String(data: line, encoding: .utf8) { try receive(value) }
                line.removeAll(keepingCapacity: true)
            } else {
                guard line.count < 16 * 1024 else { throw BiuError.controllerUnavailable }
                line.append(byte)
            }
        }
    }
}
