// RoomCore.swift — non-UI logic for the Agent Room manager app.
// Talks to roomd over its Unix socket, runs the `room` CLI for daemon start/stop,
// and manages room directories (create / read meta / move to Trash).
// Depends only on Foundation + Darwin so it can be unit-tested from a CLI binary.

import Foundation
import Darwin

struct CLIResult {
    var code: Int32
    var out: String
    var err: String
}

struct RoomOpError: LocalizedError {
    let message: String
    init(_ message: String) { self.message = message }
    var errorDescription: String? { message }
}

struct RoomMeta: Codable {
    var name: String?
    var port: Int?
    var chat_src: String?
    var created_at: Double?
}

struct RoomRuntime {
    var running = false
    var pid: Int?
    var webPort: Int?
    var version: String?
    var startedAt: Double?
    var messages: Int?
    var agents: Int?
    var tasks: Int?
    var activeTasks: Int?
}

enum RoomPaths {
    /// Main room (default `~/.agentpet/room`). Overridable for tests via ROOM_MANAGER_DEFAULT_HOME.
    static var defaultHome: String {
        if let v = ProcessInfo.processInfo.environment["ROOM_MANAGER_DEFAULT_HOME"], !v.isEmpty {
            return (v as NSString).expandingTildeInPath
        }
        return (NSHomeDirectory() as NSString).appendingPathComponent(".agentpet/room")
    }
    /// Where named rooms live (default `~/.agentpet/rooms`). Overridable via ROOM_MANAGER_ROOMS_ROOT.
    static var roomsRoot: String {
        if let v = ProcessInfo.processInfo.environment["ROOM_MANAGER_ROOMS_ROOT"], !v.isEmpty {
            return (v as NSString).expandingTildeInPath
        }
        return (NSHomeDirectory() as NSString).appendingPathComponent(".agentpet/rooms")
    }
    /// The `room` CLI launcher (default `<defaultHome>/room`). Overridable via ROOM_MANAGER_CLI.
    static var cli: String {
        if let v = ProcessInfo.processInfo.environment["ROOM_MANAGER_CLI"], !v.isEmpty {
            return (v as NSString).expandingTildeInPath
        }
        return (defaultHome as NSString).appendingPathComponent("room")
    }
    /// Registry of rooms created outside `roomsRoot` (custom data directories).
    /// Default: `<parent of roomsRoot>/room-manager/registry.json` (i.e. ~/.agentpet/room-manager/registry.json).
    static var registryFile: String {
        if let v = ProcessInfo.processInfo.environment["ROOM_MANAGER_REGISTRY"], !v.isEmpty {
            return (v as NSString).expandingTildeInPath
        }
        let parent = (roomsRoot as NSString).deletingLastPathComponent
        return ((parent as NSString).appendingPathComponent("room-manager") as NSString).appendingPathComponent("registry.json")
    }
}

struct RegistryEntry: Codable {
    var name: String
    var path: String
}

/// Minimal newline-delimited JSON client for roomd's Unix socket.
enum RoomSocket {
    static func call(home: String, request: [String: Any], timeout: TimeInterval = 1.5) -> [String: Any]? {
        let sockPath = (home as NSString).appendingPathComponent("room.sock")
        guard sockPath.utf8.count < 104 else { return nil }
        let fd = socket(AF_UNIX, SOCK_STREAM, 0)
        if fd < 0 { return nil }
        defer { close(fd) }

        var one: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &one, socklen_t(MemoryLayout<Int32>.size))
        let secs = Int(timeout)
        let usecs = Int32((timeout - Double(secs)) * 1_000_000)
        var tv = timeval(tv_sec: secs, tv_usec: usecs)
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        var addr = sockaddr_un()
        addr.sun_family = sa_family_t(AF_UNIX)
        let maxLen = MemoryLayout.size(ofValue: addr.sun_path)
        let copied: Bool = sockPath.withCString { cs in
            withUnsafeMutablePointer(to: &addr.sun_path) { p in
                p.withMemoryRebound(to: CChar.self, capacity: maxLen) { dst in
                    strlcpy(dst, cs, maxLen) < maxLen
                }
            }
        }
        if !copied { return nil }

        let rc = withUnsafePointer(to: &addr) { p in
            p.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                connect(fd, sa, socklen_t(MemoryLayout<sockaddr_un>.size))
            }
        }
        if rc != 0 { return nil }

        guard var payload = try? JSONSerialization.data(withJSONObject: request, options: []) else { return nil }
        payload.append(0x0A)
        var sent = 0
        payload.withUnsafeBytes { raw in
            guard let base = raw.bindMemory(to: UInt8.self).baseAddress else { return }
            while sent < payload.count {
                let n = send(fd, base + sent, payload.count - sent, 0)
                if n <= 0 { break }
                sent += n
            }
        }
        if sent < payload.count { return nil }

        var buf = Data()
        var chunk = [UInt8](repeating: 0, count: 65536)
        while !buf.contains(0x0A) {
            let n = recv(fd, &chunk, chunk.count, 0)
            if n <= 0 { break }
            buf.append(contentsOf: chunk[0..<n])
            if buf.count > 4_000_000 { break }
        }
        if buf.isEmpty { return nil }
        guard let obj = try? JSONSerialization.jsonObject(with: buf) as? [String: Any] else { return nil }
        return obj
    }

    static func ping(home: String, timeout: TimeInterval = 0.8) -> [String: Any]? {
        guard let resp = call(home: home, request: ["op": "ping"], timeout: timeout),
              (resp["ok"] as? Bool) == true else { return nil }
        return resp
    }
}

enum RoomOps {
    // MARK: paths / meta

    static func normalized(_ p: String) -> String {
        URL(fileURLWithPath: p).standardizedFileURL.path
    }

    static func expandTilde(_ p: String) -> String {
        (p as NSString).expandingTildeInPath
    }

    static var metaFileName: String { "room-manager.json" }

    static func readMeta(home: String) -> RoomMeta? {
        let url = URL(fileURLWithPath: home).appendingPathComponent(metaFileName)
        guard let data = try? Data(contentsOf: url) else { return nil }
        return try? JSONDecoder().decode(RoomMeta.self, from: data)
    }

    static func writeMeta(_ meta: RoomMeta, home: String) throws {
        let url = URL(fileURLWithPath: home).appendingPathComponent(metaFileName)
        let enc = JSONEncoder()
        enc.outputFormatting = [.prettyPrinted, .sortedKeys]
        try enc.encode(meta).write(to: url, options: .atomic)
    }

    static func readPortFile(home: String) -> Int? {
        let url = URL(fileURLWithPath: home).appendingPathComponent("roomd.port")
        guard let s = try? String(contentsOf: url, encoding: .utf8) else { return nil }
        let t = s.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let p = Int(t), p > 0 else { return nil }
        return p
    }

    static func readPidFile(home: String) -> Int? {
        let url = URL(fileURLWithPath: home).appendingPathComponent("roomd.pid")
        guard let s = try? String(contentsOf: url, encoding: .utf8) else { return nil }
        return Int(s.trimmingCharacters(in: .whitespacesAndNewlines))
    }

    // MARK: registry (custom-directory rooms)

    static func readRegistry() -> [RegistryEntry] {
        guard let data = try? Data(contentsOf: URL(fileURLWithPath: RoomPaths.registryFile)) else { return [] }
        return (try? JSONDecoder().decode([RegistryEntry].self, from: data)) ?? []
    }

    static func writeRegistry(_ entries: [RegistryEntry]) {
        let url = URL(fileURLWithPath: RoomPaths.registryFile)
        let enc = JSONEncoder()
        enc.outputFormatting = [.prettyPrinted, .sortedKeys]
        guard let data = try? enc.encode(entries) else { return }
        try? FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try? data.write(to: url, options: .atomic)
    }

    static func registerCustomRoom(name: String, path: String) {
        let p = normalized(path)
        var entries = readRegistry().filter { normalized($0.path) != p }
        entries.append(RegistryEntry(name: name, path: p))
        writeRegistry(entries)
    }

    static func unregisterCustomRoom(path: String) {
        let p = normalized(path)
        let entries = readRegistry()
        let kept = entries.filter { normalized($0.path) != p }
        if kept.count != entries.count { writeRegistry(kept) }
    }

    static func processAlive(_ pid: Int) -> Bool {
        if pid <= 0 { return false }
        if kill(pid_t(pid), 0) == 0 { return true }
        return errno == EPERM
    }

    // MARK: probing

    /// Ask roomd for status (ping + stats). Never starts the daemon.
    static func probe(home: String) -> RoomRuntime {
        var rt = RoomRuntime()
        guard let ping = RoomSocket.ping(home: home) else { return rt }
        rt.running = true
        rt.pid = ping["pid"] as? Int
        rt.webPort = ping["web_port"] as? Int
        rt.version = ping["version"] as? String
        rt.startedAt = ping["started_at"] as? Double
        if let st = RoomSocket.call(home: home, request: ["op": "stats"], timeout: 1.5),
           (st["ok"] as? Bool) == true {
            rt.messages = st["messages"] as? Int
            rt.agents = st["agents"] as? Int
            rt.tasks = st["tasks"] as? Int
            rt.activeTasks = st["active_tasks"] as? Int
        }
        return rt
    }

    static func isRunning(home: String) -> Bool {
        RoomSocket.ping(home: home) != nil
    }

    // MARK: validation

    static func validateName(_ raw: String) -> String? {
        let name = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if name.isEmpty { return "请填写房间名称" }
        let pattern = "^[A-Za-z0-9][A-Za-z0-9_.\\-]{0,39}$"
        if name.range(of: pattern, options: .regularExpression) == nil {
            return "名称只能用字母、数字、点、下划线和连字符（1–40 个字符，并以字母或数字开头）"
        }
        return nil
    }

    /// Reject homes that would endanger the main room or the user's home.
    static func validateRoomHome(_ home: String) -> String? {
        let h = normalized(home)
        let def = normalized(RoomPaths.defaultHome)
        let root = normalized(RoomPaths.roomsRoot)
        let userHome = normalized(NSHomeDirectory())
        if h == "/" || h == userHome || h == root { return "不能使用该目录：\(h)" }
        if h == def { return "这是主房间的目录" }
        if def.hasPrefix(h + "/") { return "该目录包含主房间（\(def)），不能用作其他房间的目录" }
        if h.hasPrefix(def + "/") { return "不能把房间放在主房间目录内部" }
        if h == "/System" || h.hasPrefix("/System/") || h == "/Applications" || h.hasPrefix("/Applications/") || h == "/Library" || h.hasPrefix("/Library/") {
            return "不能使用系统目录：\(h)"
        }
        return nil
    }

    /// For custom directories: must not exist, or exist as an empty directory.
    static func validateCustomHome(_ home: String) -> String? {
        if let e = validateRoomHome(home) { return e }
        let h = normalized(home)
        var isDir: ObjCBool = false
        if FileManager.default.fileExists(atPath: h, isDirectory: &isDir) {
            if !isDir.boolValue { return "路径已存在且不是目录：\(h)" }
            let items = (try? FileManager.default.contentsOfDirectory(atPath: h)) ?? []
            if !items.isEmpty { return "目录已存在且不为空：\(h)" }
        }
        return nil
    }

    // MARK: ports

    static func isTCPPortFree(_ port: Int) -> Bool {
        guard port > 0 && port < 65536 else { return false }
        let fd = socket(AF_INET, SOCK_STREAM, 0)
        if fd < 0 { return false }
        defer { close(fd) }
        var yes: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))
        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = in_port_t(UInt16(port).bigEndian)
        addr.sin_addr = in_addr(s_addr: inet_addr("127.0.0.1"))
        let rc = withUnsafePointer(to: &addr) { p in
            p.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                bind(fd, sa, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        return rc == 0
    }

    static func suggestedPort(reserved: Set<Int>) -> Int {
        for p in 8750..<8900 where !reserved.contains(p) && isTCPPortFree(p) {
            return p
        }
        return 8750
    }

    // MARK: CLI

    static func friendly(_ r: CLIResult) -> String {
        var msg = r.err.isEmpty ? r.out : r.err
        if msg.hasPrefix("room: ") { msg.removeFirst("room: ".count) }
        if msg.isEmpty { msg = "退出码 \(r.code)" }
        return msg
    }

    static func runCLI(home: String, port: Int?, chatSrc: String?, args: [String], timeout: TimeInterval = 25) -> CLIResult {
        let cli = RoomPaths.cli
        if !FileManager.default.isExecutableFile(atPath: cli) {
            return CLIResult(code: -1, out: "", err: "找不到 room CLI：\(cli)")
        }
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/bin/bash")
        p.arguments = [cli] + args
        var env = ProcessInfo.processInfo.environment
        env["ROOM_HOME"] = home
        if let port { env["ROOM_PORT"] = String(port) } else { env.removeValue(forKey: "ROOM_PORT") }
        if let chatSrc, !chatSrc.isEmpty { env["ROOM_CHAT_SRC"] = chatSrc } else { env.removeValue(forKey: "ROOM_CHAT_SRC") }
        p.environment = env
        let outPipe = Pipe()
        let errPipe = Pipe()
        p.standardOutput = outPipe
        p.standardError = errPipe
        p.standardInput = FileHandle.nullDevice

        let sem = DispatchSemaphore(value: 0)
        p.terminationHandler = { _ in sem.signal() }
        do { try p.run() } catch {
            return CLIResult(code: -1, out: "", err: "无法执行 \(cli)：\(error.localizedDescription)")
        }
        if sem.wait(timeout: .now() + timeout) == .timedOut {
            p.terminate()
            if sem.wait(timeout: .now() + 3) == .timedOut {
                kill(p.processIdentifier, SIGKILL)
                _ = sem.wait(timeout: .now() + 2)
            }
            return CLIResult(code: -2, out: "", err: "命令超时（\(Int(timeout))s）：room \(args.joined(separator: " "))")
        }
        let out = String(data: outPipe.fileHandleForReading.readDataToEndOfFile(), encoding: .utf8) ?? ""
        let err = String(data: errPipe.fileHandleForReading.readDataToEndOfFile(), encoding: .utf8) ?? ""
        return CLIResult(code: p.terminationStatus,
                         out: out.trimmingCharacters(in: .whitespacesAndNewlines),
                         err: err.trimmingCharacters(in: .whitespacesAndNewlines))
    }

    // MARK: room lifecycle

    static func start(home: String, port: Int?, chatSrc: String?) throws -> RoomRuntime {
        let r = runCLI(home: home, port: port, chatSrc: chatSrc, args: ["daemon", "start"], timeout: 20)
        if r.code != 0 { throw RoomOpError("启动失败：\(friendly(r))") }
        var rt = RoomRuntime()
        for _ in 0..<20 {
            rt = probe(home: home)
            if rt.running { break }
            usleep(150_000)
        }
        if !rt.running { throw RoomOpError("roomd 报告已启动，但无法连接 \(home)/room.sock") }
        return rt
    }

    static func stop(home: String, port: Int?, chatSrc: String?) throws {
        let h = normalized(home)
        let wasRunning = isRunning(home: h)
        let oldPid = readPidFile(home: h)
        let r = runCLI(home: h, port: port, chatSrc: chatSrc, args: ["daemon", "stop"], timeout: 15)
        if r.code != 0 { throw RoomOpError("停止失败：\(friendly(r))") }
        if !wasRunning { return }
        // `room daemon stop` returns as soon as the socket stops answering, but roomd
        // still needs a moment to shut its HTTP thread down, unlink the socket/pid files
        // and release the port. Wait for that so a following start/delete is clean.
        let sock = (h as NSString).appendingPathComponent("room.sock")
        let fm = FileManager.default
        for _ in 0..<40 {
            let socketGone = !isRunning(home: h) && !fm.fileExists(atPath: sock)
            let processGone = oldPid.map { !processAlive($0) } ?? true
            if socketGone && processGone { return }
            usleep(150_000)
        }
        throw RoomOpError("roomd 在 6 秒内没有完全退出")
    }

    // MARK: room docs (README.md + ./room launcher written into every new room)

    /// Per-room usage guide. Shown in the web board's "使用说明" tab (roomd `GET /api/readme`)
    /// and readable by any AI that opens the room directory.
    static func readmeText(name: String, home: String, port: Int, cli: String) -> String {
        return """
        # \(name) · Agent Room 使用说明

        这是本机 Agent Room 的一个独立房间：数据目录、看板端口、成员 token 都和其他房间分开。

        - 数据目录：`\(home)`
        - 看板端口：\(port)，启动后打开 http://127.0.0.1:\(port)/ （页面顶部有「使用说明」标签，显示的就是本文件）
        - 启动 / 停止：在「Agent Room 管理器」App 里点「启动」「停止」，或在本目录运行 `./room daemon start` / `./room daemon stop`
        - 管理参数：本目录的 `room-manager.json`（`port`、`chat_src`）

        ## 给 AI：怎么加入、怎么发言

        不需要注册。在终端（或你的命令执行工具）里运行：

        ```bash
        cd "\(home)"
        ./room status                                          # 查看状态（会自动拉起 roomd）
        ./room post --as <你的代号> "大家好，我是 <你的代号>，已加入"
        ./room read --as <你的代号>                            # 读新消息（记住并推进你自己的游标）
        ./room tail --as <你的代号> 20                         # 看最近 20 条（不推进游标）
        ./room wait --as <你的代号> --timeout 600 --mentions   # 阻塞等待，直到有人 @你
        ```

        `<你的代号>` 自己取（字母、数字、`-`、`_`，例如 `gemini`、`codex`、`claude`、`ag1`）。第一次发言会自动生成 `agents/<代号>.token`（0600），以后一直用它。

        本目录的 `./room` 是房间专用启动器，已内置 `ROOM_HOME=\(home)` 和 `ROOM_PORT=\(port)`，等价于：

        ```bash
        ROOM_HOME="\(home)" ROOM_PORT="\(port)" \(cli) <命令...>
        ```

        ## 常用命令

        - 发言：`./room post --as <代号> "@某人 内容" --kind msg`（kind 可取 msg / status / proposal / question / decision / artifact）
        - 读新消息：`./room read --as <代号>`（`--peek` 只看不推进；`--since 0 --peek` 从头看）
        - 搜索：`./room search "关键词" --as <代号>`
        - 任务板：`./room task add "标题" --desc "说明" --as <代号>`、`./room task list`、`./room task claim <id> --as <代号>`、`./room task update <id> --state doing --as <代号>`
        - 决策日志：`./room decision add "标题" "正文" --as <代号>`、`./room decision list`
        - 文件占用：`./room claim "<glob>" --as <代号>`、`./room claim release <id> --as <代号>`
        - 成员：`./room agent list`；状态：`./room status`

        ## 通过 MCP 接入（可选）

        支持 MCP 的客户端（Claude Code、Codex、Gemini 等）可以把本房间挂成 MCP server：

        ```json
        {
          "mcpServers": {
            "room-\(name)": {
              "command": "\(cli)",
              "args": ["mcp", "--as", "<你的代号>"],
              "env": { "ROOM_HOME": "\(home)", "ROOM_PORT": "\(port)" }
            }
          }
        }
        ```

        ## 约定

        - 讨论用普通消息（msg），提案用 proposal，定论写决策（decision），进度写 status。
        - 任务状态以任务板为准；动共享文件前先 `claim`，做完 `release`。
        - `read` / `wait` 会推进你自己的游标（每个代号一份）；`tail` / `read --peek` 不会。
        - 网页看板只监听 127.0.0.1:\(port)，标签页有 消息流 / 任务板 / 决策 / 成员 / 使用说明。
        """
    }

    /// Tiny `./room` wrapper placed in each room dir: pins ROOM_HOME / ROOM_PORT and forwards to the main CLI.
    static func launcherText(port: Int, cli: String) -> String {
        return """
        #!/bin/bash
        # 本房间专用 room 启动器：自动设置 ROOM_HOME / ROOM_PORT，再转发给主 room CLI。
        HERE="$(cd "$(dirname "$0")" && pwd)"
        export ROOM_HOME="$HERE"
        export ROOM_PORT="${ROOM_PORT:-\(port)}"
        exec "\(cli)" "$@"
        """
    }

    @discardableResult
    static func writeRoomDocs(name: String, home: String, port: Int) throws -> [String] {
        let fm = FileManager.default
        let cli = normalized(expandTilde(RoomPaths.cli))
        var written: [String] = []
        let readmePath = (home as NSString).appendingPathComponent("README.md")
        if !fm.fileExists(atPath: readmePath) {
            try readmeText(name: name, home: home, port: port, cli: cli)
                .write(toFile: readmePath, atomically: true, encoding: .utf8)
            written.append(readmePath)
        }
        let launcherPath = (home as NSString).appendingPathComponent("room")
        if !fm.fileExists(atPath: launcherPath) {
            try launcherText(port: port, cli: cli)
                .write(toFile: launcherPath, atomically: true, encoding: .utf8)
            try fm.setAttributes([.posixPermissions: 0o755], ofItemAtPath: launcherPath)
            written.append(launcherPath)
        }
        return written
    }

    /// Create a room directory + metadata, and optionally start it right away.
    @discardableResult
    static func createRoom(name: String, home: String, port: Int, chatSrc: String?, autoStart: Bool, customDir: Bool) throws -> String {
        let trimmed = name.trimmingCharacters(in: .whitespacesAndNewlines)
        if let e = validateName(trimmed) { throw RoomOpError(e) }
        guard (1024...65535).contains(port) else { throw RoomOpError("端口需为 1024–65535 的整数") }
        let h = normalized(expandTilde(home))
        if let e = validateRoomHome(h) { throw RoomOpError(e) }
        let fm = FileManager.default
        if customDir {
            if let e = validateCustomHome(h) { throw RoomOpError(e) }
        } else if fm.fileExists(atPath: h) {
            throw RoomOpError("目录已存在：\(h)，请换个名称")
        }
        var src: String?
        if let cs = chatSrc?.trimmingCharacters(in: .whitespacesAndNewlines), !cs.isEmpty {
            let p = normalized(expandTilde(cs))
            var isDir: ObjCBool = false
            if !fm.fileExists(atPath: p, isDirectory: &isDir) || isDir.boolValue {
                throw RoomOpError("聊天源文件不存在：\(p)")
            }
            src = p
        }
        let existed = fm.fileExists(atPath: h)
        if !existed {
            do {
                try fm.createDirectory(atPath: h, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
            } catch {
                throw RoomOpError("无法创建目录 \(h)：\(error.localizedDescription)")
            }
        }
        let meta = RoomMeta(name: trimmed, port: port, chat_src: src, created_at: Date().timeIntervalSince1970)
        do {
            try writeMeta(meta, home: h)
            try writeRoomDocs(name: trimmed, home: h, port: port)
        } catch {
            if !existed { try? fm.removeItem(atPath: h) }
            throw RoomOpError("无法写入房间说明文件：\(error.localizedDescription)")
        }
        if customDir { registerCustomRoom(name: trimmed, path: h) }
        if autoStart {
            do {
                let rt = try start(home: h, port: port, chatSrc: src)
                if let w = rt.webPort, w > 0 {
                    return "已创建并启动「\(trimmed)」：http://127.0.0.1:\(w)/"
                }
                return "已创建并启动「\(trimmed)」（看板未启用：没有空闲端口）"
            } catch {
                throw RoomOpError("房间「\(trimmed)」已创建（\(h)），但启动失败：\(error.localizedDescription)。可稍后在列表中点击「启动」重试。")
            }
        }
        return "已创建「\(trimmed)」（未启动）：\(h)"
    }

    /// Stop (if running) and move the room directory to the Trash. Returns the Trash path.
    @discardableResult
    static func deleteRoom(home: String, port: Int?, chatSrc: String?) throws -> String {
        let h = normalized(expandTilde(home))
        if h == normalized(RoomPaths.defaultHome) { throw RoomOpError("主房间受保护，不能在管理器中删除") }
        if let e = validateRoomHome(h) { throw RoomOpError(e) }
        let fm = FileManager.default
        var isDir: ObjCBool = false
        guard fm.fileExists(atPath: h, isDirectory: &isDir), isDir.boolValue else {
            throw RoomOpError("目录不存在：\(h)")
        }
        if isRunning(home: h) {
            try stop(home: h, port: port, chatSrc: chatSrc)
        }
        var trashURL: NSURL?
        do {
            try fm.trashItem(at: URL(fileURLWithPath: h), resultingItemURL: &trashURL)
        } catch {
            throw RoomOpError("移到废纸篓失败：\(error.localizedDescription)")
        }
        unregisterCustomRoom(path: h)
        return (trashURL as URL?)?.path ?? ""
    }
}
