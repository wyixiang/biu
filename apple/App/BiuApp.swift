import Foundation
import SwiftUI
import UniformTypeIdentifiers

#if os(macOS)
import AppKit

@MainActor
final class QuitRelay: NSObject, NSApplicationDelegate {
    weak var model: BiuModel?
    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        model?.terminate() == false ? .terminateCancel : .terminateNow
    }
}
#endif

@main
@MainActor
struct BiuApp: App {
    @StateObject private var model = BiuModel()
    #if os(macOS)
    @NSApplicationDelegateAdaptor(QuitRelay.self) private var relay
    @Environment(\.openWindow) private var openWindow
    #endif

    var body: some Scene {
        #if os(macOS)
        mainWindow.defaultSize(width: 760, height: 620)
        MenuBarExtra("biu", systemImage: "network") {
            Text(model.activeNode ?? (model.state == .connected ? model.mode.label : "未连接"))
            Button("打开 biu") { openWindow(id: "main"); NSApplication.shared.activate(ignoringOtherApps: true) }
            Button(model.state == .connected ? "断开连接" : "连接") { Task { await model.toggle() } }
                .disabled(model.profile == nil || model.state == .connecting || model.state == .disconnecting)
            Divider()
            Button("退出 biu") { NSApplication.shared.terminate(nil) }
        }
        #else
        mainWindow
        #endif
    }

    private var mainWindow: some Scene {
        WindowGroup("biu", id: "main") {
            BiuRoot(model: model)
                .task {
                    #if os(macOS)
                    relay.model = model
                    #endif
                    await model.load()
                }
        }
    }
}

enum Panel: Hashable {
    case nodes, configuration, tools
}

struct BiuRoot: View {
    @ObservedObject var model: BiuModel
    @State private var desktopPath = [Panel]()
    @State private var iphoneTab = 0

    var body: some View {
        #if os(macOS)
        NavigationStack(path: $desktopPath) {
            Dashboard(model: model, open: { desktopPath.append($0) })
                .navigationDestination(for: Panel.self, destination: panel)
                .navigationTitle("biu")
        }
        .frame(minWidth: 655, minHeight: 470)
        #else
        TabView(selection: $iphoneTab) {
            NavigationStack {
                Dashboard(model: model, open: { iphoneTab = $0 == .nodes ? 1 : $0 == .configuration ? 2 : 3 })
                    .navigationTitle("biu")
            }.tabItem { Label("连接", systemImage: "power") }.tag(0)
            NavigationStack { panel(.nodes) }.tabItem { Label("节点", systemImage: "point.3.connected.trianglepath.dotted") }.tag(1)
            NavigationStack { panel(.configuration) }.tabItem { Label("配置", systemImage: "slider.horizontal.3") }.tag(2)
            NavigationStack { panel(.tools) }.tabItem { Label("工具", systemImage: "wrench.and.screwdriver") }.tag(3)
        }
        #endif
    }

    @ViewBuilder private func panel(_ panel: Panel) -> some View {
        switch panel {
        case .nodes: NodePanel(model: model).navigationTitle("选择节点")
        case .configuration: ProfilePanel(model: model).navigationTitle("配置")
        case .tools: ToolsPanel(model: model).navigationTitle("工具")
        }
    }
}

private struct Dashboard: View {
    @ObservedObject var model: BiuModel
    var open: (Panel) -> Void
    private let mint = Color(red: 0.77, green: 0.93, blue: 0.80)
    private let teal = Color(red: 0.08, green: 0.24, blue: 0.26)

    var body: some View {
        ScrollView {
            VStack(spacing: 12) {
                hero
                #if os(macOS)
                HStack(alignment: .top, spacing: 12) { routing; quota }
                #else
                rates
                routing
                quota
                #endif
                if !model.message.isEmpty {
                    Text(model.message).font(.footnote).foregroundStyle(.secondary).frame(maxWidth: .infinity, alignment: .leading)
                }
            }.padding(16).frame(maxWidth: 900)
                .frame(maxWidth: .infinity)
        }
    }

    private var status: String {
        switch model.state {
        case .connected: "已连接"
        case .connecting: "正在连接"
        case .disconnected: "未连接"
        case .disconnecting: "正在断开"
        }
    }

    private var hero: some View {
        HStack(alignment: .center, spacing: 20) {
            VStack(alignment: .leading, spacing: 8) {
                Label(status, systemImage: "circle.fill").font(.subheadline).foregroundStyle(mint)
                Text(model.activeNode ?? (model.descriptor?.routing == .direct ? "直连"
                    : model.profile == nil ? "添加订阅以开始" : model.state == .connected ? "正在读取节点" : "准备连接"))
                    .font(.title2.weight(.semibold)).lineLimit(2)
                if let routing = model.descriptor?.routing {
                    Text(routing.label).font(.subheadline).foregroundStyle(.white.opacity(0.82))
                }
                Button(model.profile == nil ? "添加订阅" : model.state == .connected ? "断开连接" : "连接") {
                    if model.profile == nil { open(.configuration) }
                    else { Task { await model.toggle() } }
                }
                .buttonStyle(.borderedProminent)
                .tint(mint).foregroundStyle(teal)
                .disabled(model.working || model.testing || model.state == .connecting || model.state == .disconnecting)
                .padding(.top, 5)
            }.frame(maxWidth: .infinity, alignment: .leading)
            #if os(macOS)
            rates.frame(maxWidth: 275)
            #endif
        }
        .padding(18).frame(maxWidth: .infinity, alignment: .leading)
        .foregroundStyle(.white).background(teal, in: RoundedRectangle(cornerRadius: 18))
    }

    private var rates: some View {
        HStack {
            rate("实时下载", model.traffic?.down)
            rate("实时上传", model.traffic?.up)
        }.padding(12)
        #if os(macOS)
        .background(.white.opacity(0.09), in: RoundedRectangle(cornerRadius: 12))
        #else
        .biuCard()
        #endif
    }

    private func rate(_ heading: String, _ value: UInt64?) -> some View {
        VStack(alignment: .leading, spacing: 3) {
            Text(heading).font(.caption).opacity(0.78)
            Text(value.map { ByteCountFormatter.string(fromByteCount: Int64(clamping: $0), countStyle: .decimal) + "/s" } ?? "—")
                .font(.headline.monospacedDigit()).lineLimit(1)
        }.frame(maxWidth: .infinity, alignment: .leading)
    }

    private var routing: some View {
        VStack(alignment: .leading, spacing: 9) {
            Text("分流与节点").font(.headline)
            Picker("分流策略", selection: Binding(get: { model.mode }, set: model.setMode)) {
                ForEach(RoutingMode.allCases) { Text($0.label).tag($0) }
            }.pickerStyle(.segmented)
                .disabled(model.working || model.state == .connecting || model.state == .disconnecting)
            Button { open(.nodes) } label: {
                HStack {
                    Text(model.selection.isEmpty ? "选择节点 · 自动选择" : model.selection).lineLimit(1)
                    Spacer()
                    Image(systemName: "chevron.right").font(.caption)
                }
            }
        }.biuCard()
    }

    private var quota: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("订阅余量").font(.headline)
            Text(model.profile?.remaining.map(bytes) ?? (model.profile == nil ? "尚无订阅" : "暂无余量数据"))
                .font(.title3.weight(.semibold)).monospacedDigit()
            if let profile = model.profile, let total = profile.total, total > 0, let remaining = profile.remaining {
                ProgressView(value: Double(remaining), total: Double(total))
            }
            if let expires = model.profile?.expires { Text("套餐到期 \(expires.formatted(date: .abbreviated, time: .omitted))").font(.caption) }
            HStack {
                Button("管理订阅") { open(.configuration) }
                #if os(macOS)
                Button("规则与日志") { open(.tools) }
                #endif
            }
        }.biuCard()
    }
}

struct NodePanel: View {
    @ObservedObject var model: BiuModel
    @State private var query = ""
    @State private var latencyOrder = false

    private var names: [String] {
        let filtered = (model.profile?.names ?? []).filter { name in
            model.filter.includes(name) && (query.isEmpty || name.localizedCaseInsensitiveContains(query))
        }
        guard latencyOrder else { return filtered }
        return filtered.sorted {
            let a = model.metadata[$0]?.latency ?? Int.max
            let b = model.metadata[$1]?.latency ?? Int.max
            return a == b ? $0.localizedStandardCompare($1) == .orderedAscending : a < b
        }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 9) {
            HStack {
                Button(model.testing ? "正在测速…" : "测试节点") { Task { await model.measure() } }
                    .buttonStyle(.borderedProminent)
                    .disabled(model.profile == nil || model.testing || model.working || model.state == .connecting || model.state == .disconnecting)
                Button(latencyOrder ? "恢复默认排序" : "按延迟排序") { latencyOrder.toggle() }
            }
            Picker("查看地区", selection: Binding(get: { model.filter }, set: model.setFilter)) {
                ForEach(NodeScope.allCases) { Text($0.label).tag($0) }
            }.pickerStyle(.segmented)
            TextField("搜索节点名称", text: $query).textFieldStyle(.roundedBorder)
            if !model.message.isEmpty { Text(model.message).font(.caption).foregroundStyle(.secondary) }
            List {
                if model.filter == .all && query.isEmpty && model.profile != nil { row("", label: "自动选择") }
                if names.isEmpty { Text(model.profile == nil ? "添加订阅后即可查看节点。" : "没有匹配的节点。").foregroundStyle(.secondary) }
                ForEach(names, id: \.self) { row($0, label: $0) }
            }.listStyle(.plain)
        }.padding(16)
    }

    private func row(_ name: String, label: String) -> some View {
        Button { Task { await model.choose(name) } } label: {
            HStack {
                Text(label).lineLimit(1)
                Spacer()
                if !name.isEmpty && model.activeNode == name {
                    Text("当前使用").font(.caption).foregroundStyle(Color.accentColor)
                } else if model.selection == name {
                    Text("已选择").font(.caption).foregroundStyle(.secondary)
                }
                if !name.isEmpty {
                    VStack(alignment: .trailing, spacing: 3) {
                        Text(latency(name))
                        Text(download(name))
                    }.font(.caption.monospacedDigit()).foregroundStyle(.secondary)
                }
            }.padding(.vertical, 5).contentShape(Rectangle())
        }.buttonStyle(.plain).disabled(model.testing || model.working || model.state == .connecting || model.state == .disconnecting)
    }

    private func latency(_ name: String) -> String {
        guard let sample = model.metadata[name] else { return "未测" }
        if let delay = sample.latency { return "\(delay) ms" }
        switch sample.status {
        case .queued: return "排队中"
        case .testing: return "正在测"
        default: return "失败"
        }
    }

    private func download(_ name: String) -> String {
        guard let sample = model.metadata[name], let status = sample.downloadStatus else { return "下载未测" }
        switch status {
        case .done: return sample.downloadMbps.map { "↓ \($0.formatted(.number.precision(.fractionLength(2)))) Mbps" } ?? "下载失败"
        case .queued: return "下载排队中"
        case .testing: return "正在测下载"
        case .failed: return "下载失败"
        case .skipped: return "下载未入围"
        }
    }
}

struct ProfilePanel: View {
    @ObservedObject var model: BiuModel
    @State private var address = ""
    @State private var picker = false

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 12) {
                if let profile = model.profile {
                    VStack(alignment: .leading, spacing: 6) {
                        Text(model.online ? "在线订阅" : "本地 YAML").font(.headline)
                        Text("\(profile.names.count) 个节点 · \(profile.updated.formatted())").font(.caption)
                        if let remaining = profile.remaining { Text("剩余 \(bytes(remaining))") }
                        if let expires = profile.expires { Text("套餐到期 \(expires.formatted(date: .abbreviated, time: .omitted))") }
                        if model.online { Button("更新订阅") { Task { await model.refreshSubscription() } } }
                    }.biuCard()
                }
                VStack(alignment: .leading, spacing: 8) {
                    Text("HTTPS 订阅").font(.headline)
                    TextField("粘贴 ClashMeta 订阅链接", text: $address).textFieldStyle(.roundedBorder)
                    HStack {
                        Button("导入订阅") {
                            let value = address
                            address = ""
                            Task { await model.importText(value) }
                        }.buttonStyle(.borderedProminent).disabled(address.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                        Button("导入 YAML") { picker = true }
                    }
                }.biuCard()
                if !model.message.isEmpty { Text(model.message).font(.caption).foregroundStyle(.secondary) }
            }.padding(16)
            .disabled(model.working || model.testing || model.state == .connecting || model.state == .disconnecting)
        }
        .fileImporter(isPresented: $picker, allowedContentTypes: [UTType(filenameExtension: "yaml") ?? .plainText, .plainText]) { result in
            if case .success(let file) = result { Task { await model.importFile(file) } }
        }
    }
}

private struct AuditDocument: FileDocument {
    static var readableContentTypes: [UTType] { [.json] }
    var bytes = Data()
    init(_ bytes: Data = Data()) { self.bytes = bytes }
    init(configuration: ReadConfiguration) throws { bytes = configuration.file.regularFileContents ?? Data() }
    func fileWrapper(configuration: WriteConfiguration) throws -> FileWrapper { FileWrapper(regularFileWithContents: bytes) }
}

struct ToolsPanel: View {
    @ObservedObject var model: BiuModel
    @State private var rules: String?
    @State private var exporting = false
    @State private var document = AuditDocument()
    @State private var exportName = ""

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 12) {
                VStack(alignment: .leading, spacing: 8) {
                    Text("ikerRule").font(.headline)
                    HStack {
                        Button("查看规则原文") {
                            do { rules = try String(decoding: model.ruleText(), as: UTF8.self) }
                            catch { model.fail(error) }
                        }
                        Button("从 GitHub 收取") { Task { await model.syncRules() } }.disabled(model.working)
                    }
                }.biuCard()
                VStack(alignment: .leading, spacing: 8) {
                    Text("路由日志").font(.headline)
                    Button("导出最近 7 天摘要") {
                        Task {
                            do {
                                let exported = try await model.exportAudit()
                                document = AuditDocument(exported.data)
                                exportName = exported.filename
                                exporting = true
                            }
                            catch { model.fail(error) }
                        }
                    }
                    if model.records.isEmpty { Text("暂无可查看的规则命中记录。").font(.caption).foregroundStyle(.secondary) }
                    ForEach(Array(model.records.prefix(25).enumerated()), id: \.offset) { item in
                        Text("\(item.element.target) · \(item.element.rule) · \(item.element.route)").font(.caption)
                    }
                }.biuCard()
                if !model.message.isEmpty { Text(model.message).font(.caption).foregroundStyle(.secondary) }
            }.padding(16)
        }
        .sheet(isPresented: Binding(get: { rules != nil }, set: { if !$0 { rules = nil } })) {
            NavigationStack {
                ScrollView { Text(rules ?? "").font(.system(.footnote, design: .monospaced)).textSelection(.enabled).padding() }
                    .navigationTitle("ikerRule")
                    .toolbar { Button("关闭") { rules = nil } }
            }.frame(minWidth: 325, minHeight: 340)
        }
        .fileExporter(isPresented: $exporting, document: document, contentType: .json, defaultFilename: exportName) { _ in }
    }
}

private func bytes(_ count: UInt64) -> String { String(format: "%.1f GiB", Double(count) / 1_073_741_824) }

private extension View {
    func biuCard() -> some View {
        padding(14).frame(maxWidth: .infinity, alignment: .leading)
            .background(.thinMaterial, in: RoundedRectangle(cornerRadius: 15))
    }
}
