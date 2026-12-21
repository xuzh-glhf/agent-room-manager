// RoomManagerApp.swift — SwiftUI front-end for the Agent Room manager.
import SwiftUI
import AppKit
import Combine

// MARK: - view models

struct RoomInfo: Identifiable {
    let id: String            // room home path
    let name: String          // "main" for the default room, otherwise the dir name
    let path: String
    let isDefault: Bool
    let configuredPort: Int
    let chatSrc: String?
    let runtime: RoomRuntime

    var running: Bool { runtime.running }
}

struct Banner: Identifiable {
    let id = UUID()
    let text: String
    let isError: Bool
}

final class RoomStore: ObservableObject {
    struct Entry {
        let name: String
        let path: String
        let isDefault: Bool
    }

    @Published var rooms: [RoomInfo] = []
    @Published var busy: Set<String> = []
    @Published var banner: Banner?

    private var refreshInFlight = false
    private var refreshAgain = false
    private var bannerSeq = 0

    // MARK: discovery

    func discover() -> [Entry] {
        var out: [Entry] = []
        let fm = FileManager.default
        let def = RoomOps.normalized(RoomPaths.defaultHome)
        out.append(Entry(name: "main", path: def, isDefault: true))
        let root = RoomOps.normalized(RoomPaths.roomsRoot)
        if let items = try? fm.contentsOfDirectory(atPath: root) {
            for item in items.sorted() where !item.hasPrefix(".") {
                let p = (root as NSString).appendingPathComponent(item)
                var isDir: ObjCBool = false
                if fm.fileExists(atPath: p, isDirectory: &isDir), isDir.boolValue, p != def {
                    out.append(Entry(name: item, path: p, isDefault: false))
                }
            }
        }
        // Rooms created with a custom data directory live outside roomsRoot.
        for e in RoomOps.readRegistry() {
            let p = RoomOps.normalized(e.path)
            var isDir: ObjCBool = false
            guard fm.fileExists(atPath: p, isDirectory: &isDir), isDir.boolValue, p != def else { continue }
            if out.contains(where: { $0.path == p }) { continue }
            out.append(Entry(name: e.name, path: p, isDefault: false))
        }
        return out
    }

    // MARK: refresh

    func refresh() {
        if refreshInFlight {
            refreshAgain = true
            return
        }
        refreshInFlight = true
        refreshAgain = false
        let entries = discover()
        DispatchQueue.global(qos: .userInitiated).async {
            var result: [RoomInfo] = []
            for e in entries {
                let meta = RoomOps.readMeta(home: e.path)
                let rt = RoomOps.probe(home: e.path)
                let port = meta?.port ?? RoomOps.readPortFile(home: e.path) ?? (e.isDefault ? 8749 : 8750)
                // Backfill rooms created before docs existed: README.md + ./room launcher.
                if !e.isDefault { try? RoomOps.writeRoomDocs(name: e.name, home: e.path, port: port) }
                result.append(RoomInfo(id: e.path, name: e.name, path: e.path, isDefault: e.isDefault,
                                       configuredPort: port, chatSrc: meta?.chat_src, runtime: rt))
            }
            DispatchQueue.main.async {
                self.rooms = result
                self.refreshInFlight = false
                if self.refreshAgain { self.refresh() }
            }
        }
    }

    func suggestedPort() -> Int {
        var reserved = Set<Int>()
        for r in rooms {
            reserved.insert(r.configuredPort)
            if let w = r.runtime.webPort, w > 0 { reserved.insert(w) }
        }
        return RoomOps.suggestedPort(reserved: reserved)
    }

    // MARK: banner

    func showBanner(_ text: String, error: Bool) {
        bannerSeq += 1
        let seq = bannerSeq
        banner = Banner(text: text, isError: error)
        let delay: Double = error ? 12 : 6
        DispatchQueue.main.asyncAfter(deadline: .now() + delay) { [weak self] in
            guard let self, self.bannerSeq == seq else { return }
            self.banner = nil
        }
    }

    // MARK: actions

    private func runOp(_ room: RoomInfo, _ work: @escaping () throws -> String) {
        let path = room.path
        if busy.contains(path) { return }
        busy.insert(path)
        DispatchQueue.global(qos: .userInitiated).async {
            let outcome: Result<String, Error>
            do { outcome = .success(try work()) } catch { outcome = .failure(error) }
            DispatchQueue.main.async {
                _ = self.busy.remove(path)
                switch outcome {
                case .success(let msg): self.showBanner(msg, error: false)
                case .failure(let error): self.showBanner(error.localizedDescription, error: true)
                }
                self.refresh()
            }
        }
    }

    func start(_ room: RoomInfo) {
        runOp(room) {
            let rt = try RoomOps.start(home: room.path, port: room.configuredPort, chatSrc: room.chatSrc)
            let pid = rt.pid.map(String.init) ?? "?"
            if let w = rt.webPort, w > 0 {
                return "已启动「\(room.name)」pid=\(pid) · http://127.0.0.1:\(w)/"
            }
            return "已启动「\(room.name)」pid=\(pid)（看板未启用：没有空闲端口）"
        }
    }

    func stop(_ room: RoomInfo) {
        runOp(room) {
            try RoomOps.stop(home: room.path, port: room.configuredPort, chatSrc: room.chatSrc)
            return "已停止「\(room.name)」"
        }
    }

    func delete(_ room: RoomInfo) {
        runOp(room) {
            let trashed = try RoomOps.deleteRoom(home: room.path, port: room.configuredPort, chatSrc: room.chatSrc)
            return "已把「\(room.name)」移到废纸篓" + (trashed.isEmpty ? "" : "：\(trashed)")
        }
    }

    func openBoard(_ room: RoomInfo) {
        guard let p = room.runtime.webPort, p > 0, let url = URL(string: "http://127.0.0.1:\(p)/") else {
            showBanner("「\(room.name)」没有可用的看板端口", error: true)
            return
        }
        NSWorkspace.shared.open(url)
    }

    func openDir(_ room: RoomInfo) {
        NSWorkspace.shared.open(URL(fileURLWithPath: room.path))
    }
}

// MARK: - helpers

func abbreviateHome(_ p: String) -> String {
    let h = NSHomeDirectory()
    if p == h { return "~" }
    if p.hasPrefix(h + "/") { return "~" + String(p.dropFirst(h.count)) }
    return p
}

// MARK: - root view

struct ContentView: View {
    @EnvironmentObject var store: RoomStore
    @State private var showNew = false
    @State private var pendingDelete: RoomInfo?
    private let timer = Timer.publish(every: 3, on: .main, in: .common).autoconnect()

    var body: some View {
        VStack(spacing: 0) {
            header
            Divider()
            if store.rooms.isEmpty {
                VStack(spacing: 10) {
                    ProgressView()
                    Text("正在扫描房间…").foregroundStyle(.secondary)
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                ScrollView {
                    LazyVStack(spacing: 10) {
                        ForEach(store.rooms) { room in
                            RoomRow(room: room,
                                    busy: store.busy.contains(room.path),
                                    onStart: { store.start(room) },
                                    onStop: { store.stop(room) },
                                    onOpenBoard: { store.openBoard(room) },
                                    onOpenDir: { store.openDir(room) },
                                    onDelete: { pendingDelete = room })
                        }
                    }
                    .padding(14)
                }
            }
            if let b = store.banner {
                bannerBar(b)
            }
            footer
        }
        .frame(minWidth: 840, minHeight: 520)
        .sheet(isPresented: $showNew) { NewRoomSheet(store: store) }
        .alert("删除房间「\(pendingDelete?.name ?? "")」？",
               isPresented: Binding(get: { pendingDelete != nil },
                                    set: { if !$0 { pendingDelete = nil } })) {
            Button("移到废纸篓", role: .destructive) {
                if let r = pendingDelete { store.delete(r) }
                pendingDelete = nil
            }
            Button("取消", role: .cancel) { pendingDelete = nil }
        } message: {
            if let r = pendingDelete {
                Text(r.running
                     ? "房间正在运行，会先停止，再把数据目录移到废纸篓：\n\(r.path)"
                     : "数据目录会被移到废纸篓：\n\(r.path)")
            }
        }
        .task { store.refresh() }
        .onReceive(timer) { _ in store.refresh() }
    }

    private var header: some View {
        HStack(spacing: 12) {
            Image(systemName: "bubble.left.and.bubble.right.fill")
                .font(.system(size: 26))
                .foregroundStyle(Color.accentColor)
            VStack(alignment: .leading, spacing: 2) {
                Text("Agent Room 管理器").font(.title2.bold())
                Text("启动、查看和删除本机的 Agent Room 聊天室").font(.caption).foregroundStyle(.secondary)
            }
            Spacer()
            Button { store.refresh() } label: { Label("刷新", systemImage: "arrow.clockwise") }
                .keyboardShortcut("r", modifiers: .command)
            Button { showNew = true } label: { Label("新建房间", systemImage: "plus") }
                .keyboardShortcut("n", modifiers: .command)
                .buttonStyle(.borderedProminent)
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 12)
    }

    private func bannerBar(_ b: Banner) -> some View {
        HStack(spacing: 8) {
            Image(systemName: b.isError ? "exclamationmark.triangle.fill" : "checkmark.circle.fill")
                .foregroundStyle(b.isError ? Color.orange : Color.green)
            Text(b.text).font(.callout).textSelection(.enabled)
            Spacer()
            Button { store.banner = nil } label: { Image(systemName: "xmark") }
                .buttonStyle(.borderless)
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 8)
        .background(b.isError ? Color.orange.opacity(0.12) : Color.green.opacity(0.12))
    }

    private var footer: some View {
        HStack(spacing: 12) {
            Text("房间目录：\(abbreviateHome(RoomPaths.roomsRoot))")
            Text("主房间：\(abbreviateHome(RoomPaths.defaultHome))")
            Spacer()
            Text("每 3 秒自动刷新").foregroundStyle(.tertiary)
        }
        .font(.caption)
        .foregroundStyle(.secondary)
        .padding(.horizontal, 14)
        .padding(.vertical, 6)
        .background(Color(nsColor: .windowBackgroundColor))
        .overlay(Divider(), alignment: .top)
    }
}

// MARK: - room row

struct RoomRow: View {
    let room: RoomInfo
    let busy: Bool
    let onStart: () -> Void
    let onStop: () -> Void
    let onOpenBoard: () -> Void
    let onOpenDir: () -> Void
    let onDelete: () -> Void

    var body: some View {
        HStack(alignment: .top, spacing: 12) {
            Circle()
                .fill(room.running ? Color.green : Color.secondary.opacity(0.35))
                .frame(width: 10, height: 10)
                .padding(.top, 6)
            VStack(alignment: .leading, spacing: 5) {
                HStack(spacing: 8) {
                    Text(room.name).font(.headline)
                    if room.isDefault { Pill(text: "主房间", color: .blue) }
                    Pill(text: room.running ? "运行中" : "已停止", color: room.running ? .green : .gray)
                    if busy {
                        ProgressView().controlSize(.small)
                        Text("处理中…").font(.caption).foregroundStyle(.secondary)
                    }
                }
                Text(abbreviateHome(room.path))
                    .font(.system(size: 11, design: .monospaced))
                    .foregroundStyle(.secondary)
                    .textSelection(.enabled)
                detail
            }
            Spacer(minLength: 8)
            VStack(alignment: .trailing, spacing: 6) {
                HStack(spacing: 6) {
                    if room.running {
                        RowButton(title: "停止", icon: "stop.fill", disabled: busy, action: onStop)
                    } else {
                        RowButton(title: "启动", icon: "play.fill", prominent: true, disabled: busy, action: onStart)
                    }
                    RowButton(title: "看板", icon: "safari",
                              disabled: busy || !room.running || (room.runtime.webPort ?? 0) <= 0,
                              action: onOpenBoard)
                }
                HStack(spacing: 6) {
                    RowButton(title: "目录", icon: "folder", disabled: busy, action: onOpenDir)
                    if room.isDefault {
                        Label("受保护", systemImage: "lock.fill")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                            .padding(.horizontal, 4)
                            .help("主房间是默认房间，不通过管理器删除")
                    } else {
                        RowButton(title: "删除", icon: "trash", destructive: true, disabled: busy, action: onDelete)
                    }
                }
            }
        }
        .padding(12)
        .background(RoundedRectangle(cornerRadius: 10).fill(Color(nsColor: .controlBackgroundColor)))
        .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(Color.secondary.opacity(0.18)))
    }

    @ViewBuilder private var detail: some View {
        if room.running {
            let rt = room.runtime
            Text(runningSummary(rt))
                .font(.caption)
                .foregroundStyle(.secondary)
            if let w = rt.webPort, w > 0, let url = URL(string: "http://127.0.0.1:\(w)/") {
                Link(destination: url) {
                    Text("http://127.0.0.1:\(w)/").font(.caption)
                }
            } else {
                Text("看板未启用（没有空闲端口）").font(.caption).foregroundStyle(.orange)
            }
        } else {
            let portText = "端口 \(room.configuredPort)（下次启动使用）"
            let chatText = room.chatSrc.map { " · 聊天源 \(abbreviateHome($0))" } ?? ""
            Text(portText + chatText)
                .font(.caption)
                .foregroundStyle(.secondary)
        }
    }

    private func runningSummary(_ rt: RoomRuntime) -> String {
        var parts: [String] = []
        if let w = rt.webPort { parts.append("端口 \(w)") }
        if let pid = rt.pid { parts.append("pid \(pid)") }
        if let v = rt.version { parts.append("v\(v)") }
        if let m = rt.messages { parts.append("消息 \(m)") }
        if let a = rt.agents { parts.append("成员 \(a)") }
        if let t = rt.tasks {
            let active = rt.activeTasks ?? 0
            parts.append(active > 0 ? "任务 \(t)（进行中 \(active)）" : "任务 \(t)")
        }
        return parts.joined(separator: " · ")
    }
}

struct Pill: View {
    let text: String
    let color: Color
    var body: some View {
        Text(text)
            .font(.caption2.weight(.medium))
            .padding(.horizontal, 7)
            .padding(.vertical, 2)
            .background(Capsule().fill(color.opacity(0.15)))
            .foregroundStyle(color)
    }
}

struct RowButton: View {
    let title: String
    let icon: String
    var prominent = false
    var destructive = false
    var disabled = false
    let action: () -> Void

    var body: some View {
        if prominent {
            base.buttonStyle(.borderedProminent)
        } else {
            base.buttonStyle(.bordered)
        }
    }

    private var base: some View {
        Button(action: action) { Label(title, systemImage: icon) }
            .controlSize(.small)
            .disabled(disabled)
            .tint(destructive ? Color.red : nil)
    }
}

// MARK: - new room sheet

struct NewRoomSheet: View {
    @ObservedObject var store: RoomStore
    @Environment(\.dismiss) private var dismiss

    @State private var name = ""
    @State private var portText = ""
    @State private var chatSrc = ""
    @State private var autoStart = true
    @State private var useCustomDir = false
    @State private var customDir = ""
    @State private var errorText: String?
    @State private var working = false

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            VStack(alignment: .leading, spacing: 3) {
                Text("新建房间").font(.title2.bold())
                Text("每个房间有独立的数据目录、端口和成员 token，互不影响。").font(.caption).foregroundStyle(.secondary)
            }

            row("房间名称") {
                HStack(spacing: 8) {
                    TextField("例如 project-b", text: $name)
                        .textFieldStyle(.roundedBorder)
                        .frame(width: 260)
                        .disabled(working)
                    Text("字母、数字、点、下划线、连字符，1–40 个字符").font(.caption).foregroundStyle(.secondary)
                }
            }

            row("端口") {
                HStack(spacing: 8) {
                    TextField("8750", text: $portText)
                        .textFieldStyle(.roundedBorder)
                        .frame(width: 80)
                        .disabled(working)
                    Button("自动") { portText = String(store.suggestedPort()) }
                        .controlSize(.small)
                        .disabled(working)
                    Text("看板监听 127.0.0.1 的该端口；被占用时 roomd 会自动顺延（最多 +30）")
                        .font(.caption).foregroundStyle(.secondary)
                }
            }

            row("数据目录") {
                VStack(alignment: .leading, spacing: 6) {
                    Text(abbreviateHome(previewHome))
                        .font(.system(size: 11, design: .monospaced))
                        .foregroundStyle(.secondary)
                        .textSelection(.enabled)
                    Toggle("使用自定义目录（默认放在 \(abbreviateHome(RoomPaths.roomsRoot))/<名称>）", isOn: $useCustomDir)
                        .disabled(working)
                    if useCustomDir {
                        HStack(spacing: 8) {
                            TextField("/path/to/room-data（不存在会自动创建；已存在则必须为空）", text: $customDir)
                                .textFieldStyle(.roundedBorder)
                                .disabled(working)
                            Button("选择…") { pickDirectory() }
                                .controlSize(.small)
                                .disabled(working)
                        }
                    }
                }
            }

            row("聊天源文件（ROOM_CHAT_SRC，可选）") {
                VStack(alignment: .leading, spacing: 4) {
                    HStack(spacing: 8) {
                        TextField("留空则不使用", text: $chatSrc)
                            .textFieldStyle(.roundedBorder)
                            .disabled(working)
                        Button("选择…") { pickChatSrc() }
                            .controlSize(.small)
                            .disabled(working)
                        if !chatSrc.isEmpty {
                            Button("清除") { chatSrc = "" }
                                .controlSize(.small)
                                .disabled(working)
                        }
                    }
                    Text("roomd 会把该 chat.md 的变化快照进房间的 archive/（旧版 chat.md 归档用）。")
                        .font(.caption).foregroundStyle(.secondary)
                }
            }

            Toggle("创建后立即启动", isOn: $autoStart)
                .disabled(working)

            if let e = visibleError {
                Label(e, systemImage: "exclamationmark.triangle.fill")
                    .font(.callout)
                    .foregroundStyle(.orange)
                    .fixedSize(horizontal: false, vertical: true)
            }
            if let e = errorText {
                Label(e, systemImage: "xmark.octagon.fill")
                    .font(.callout)
                    .foregroundStyle(.red)
                    .fixedSize(horizontal: false, vertical: true)
                    .textSelection(.enabled)
            }

            HStack {
                Spacer()
                Button("取消") { dismiss() }
                    .keyboardShortcut(.cancelAction)
                    .disabled(working)
                Button {
                    create()
                } label: {
                    if working {
                        HStack(spacing: 6) {
                            ProgressView().controlSize(.small)
                            Text("创建中…")
                        }
                    } else {
                        Text("创建")
                    }
                }
                .keyboardShortcut(.defaultAction)
                .buttonStyle(.borderedProminent)
                .disabled(working || validationError != nil)
            }
            .padding(.top, 2)
        }
        .padding(20)
        .frame(width: 620)
        .onAppear {
            if portText.isEmpty { portText = String(store.suggestedPort()) }
        }
    }

    @ViewBuilder private func row<C: View>(_ label: String, @ViewBuilder _ content: () -> C) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(label).font(.caption.weight(.semibold)).foregroundStyle(.secondary)
            content()
        }
    }

    // MARK: computed

    private var trimmedName: String {
        name.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private var trimmedPort: Int? {
        Int(portText.trimmingCharacters(in: .whitespacesAndNewlines))
    }

    private var resolvedHome: String {
        if useCustomDir {
            let t = customDir.trimmingCharacters(in: .whitespacesAndNewlines)
            return t.isEmpty ? "" : RoomOps.normalized(RoomOps.expandTilde(t))
        }
        let n = trimmedName
        return RoomOps.normalized((RoomPaths.roomsRoot as NSString).appendingPathComponent(n.isEmpty ? "<名称>" : n))
    }

    private var previewHome: String {
        if useCustomDir {
            let t = customDir.trimmingCharacters(in: .whitespacesAndNewlines)
            return t.isEmpty ? "（尚未选择目录）" : resolvedHome
        }
        if trimmedName.isEmpty { return (RoomPaths.roomsRoot as NSString).appendingPathComponent("<名称>") }
        return resolvedHome
    }

    private var validationError: String? {
        if let e = RoomOps.validateName(trimmedName) { return e }
        guard let port = trimmedPort, (1024...65535).contains(port) else { return "端口需为 1024–65535 的整数" }
        if useCustomDir {
            if customDir.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { return "请填写或选择自定义目录" }
            if let e = RoomOps.validateCustomHome(resolvedHome) { return e }
        } else if FileManager.default.fileExists(atPath: resolvedHome) {
            return "目录已存在：\(abbreviateHome(resolvedHome))，请换个名称"
        }
        let cs = chatSrc.trimmingCharacters(in: .whitespacesAndNewlines)
        if !cs.isEmpty {
            var isDir: ObjCBool = false
            let p = RoomOps.expandTilde(cs)
            if !FileManager.default.fileExists(atPath: p, isDirectory: &isDir) || isDir.boolValue {
                return "聊天源文件不存在：\(p)"
            }
        }
        return nil
    }

    /// Only show validation hints once the user has typed something.
    private var visibleError: String? {
        if trimmedName.isEmpty && !useCustomDir { return nil }
        if working { return nil }
        return validationError
    }

    // MARK: actions

    private func pickChatSrc() {
        let panel = NSOpenPanel()
        panel.canChooseFiles = true
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = false
        panel.message = "选择 chat.md（ROOM_CHAT_SRC）"
        if panel.runModal() == .OK, let url = panel.url { chatSrc = url.path }
    }

    private func pickDirectory() {
        let panel = NSOpenPanel()
        panel.canChooseFiles = false
        panel.canChooseDirectories = true
        panel.canCreateDirectories = true
        panel.allowsMultipleSelection = false
        panel.prompt = "选择"
        panel.message = "选择房间的数据目录（不存在会自动创建；已存在则必须为空）"
        if panel.runModal() == .OK, let url = panel.url { customDir = url.path }
    }

    private func create() {
        guard validationError == nil, let port = trimmedPort else { return }
        let home = resolvedHome
        let chat = chatSrc.trimmingCharacters(in: .whitespacesAndNewlines)
        let chatPath = chat.isEmpty ? nil : RoomOps.expandTilde(chat)
        let roomName = trimmedName
        let custom = useCustomDir
        let auto = autoStart
        working = true
        errorText = nil
        DispatchQueue.global(qos: .userInitiated).async {
            do {
                let msg = try RoomOps.createRoom(name: roomName, home: home, port: port, chatSrc: chatPath,
                                                 autoStart: auto, customDir: custom)
                DispatchQueue.main.async {
                    working = false
                    store.showBanner(msg, error: false)
                    store.refresh()
                    dismiss()
                }
            } catch {
                DispatchQueue.main.async {
                    working = false
                    errorText = error.localizedDescription
                }
            }
        }
    }
}

// MARK: - app

#if !ROOM_MANAGER_SNAPSHOT
@main
struct RoomManagerApp: App {
    @StateObject private var store = RoomStore()

    var body: some Scene {
        Window("Agent Room 管理器", id: "main") {
            ContentView()
                .environmentObject(store)
        }
        .defaultSize(width: 880, height: 580)
        .windowResizability(.contentMinSize)
    }
}
#endif
