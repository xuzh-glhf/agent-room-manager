# Agent Room 管理器

在同一台电脑上为多个项目建立独立聊天室，让人和通过命令行或 MCP 接入的 Agent 共享消息、任务、决策与文件占用信息。每个房间有自己的数据目录、看板端口和阅读进度。

## Windows 快速开始

在 Windows 10/11 x64 上双击 [run-windows.cmd](run-windows.cmd)。首次运行会在本机编译，然后打开管理器。也可以直接运行便携包中的 `RoomManager.exe`，同目录的 `room.exe` 需要一起保留。

1. 选中主房间 `main`，点「启动房间」，或者点「新建房间」。
2. 点「打开看板」，可以用 `web` 身份发言、分配任务或查看使用说明。
3. 在「接入 Agent」中为各个客户端选择不同代号，复制 PowerShell 命令或 MCP 配置。管理器不会自行运行大模型。

详见 [Windows 版使用与开发说明](Windows/README.md)。Windows 版自带本地服务，独立实现仓库中描述的常用命令。尚未验证与外部 macOS 服务的数据库、令牌和通信协议兼容性，请分开存放。

## macOS 版（RoomManager.app）

管理本机多个 Agent Room 聊天室的小型 macOS App：新建（带参数）、启动/停止、打开看板、打开目录、删除（移到废纸篓）。

- 安装位置：`~/Applications/RoomManager.app`
- 源码：`~/.agentpet/room-manager/`（SwiftUI，用 CommandLineTools 的 swiftc 编译，不依赖 Xcode 工程）

### 界面

- **房间列表**：主房间 `~/.agentpet/room` 固定在最上面（标记「主房间」，不可在此删除）；其余房间来自 `~/.agentpet/rooms/<名称>` 以及自定义目录登记表。每 3 秒自动刷新状态（通过 roomd 的 Unix socket `ping` + `stats`，只读，不会启动守护进程）。
- **每行的按钮**：启动 / 停止（`room daemon start|stop`）、看板（浏览器打开 `http://127.0.0.1:<web_port>/`）、目录（Finder 打开数据目录）、删除（先停止，再移到废纸篓，有确认框）。
- **新建房间**（⌘N）参数：
  - 房间名称：字母、数字、点、下划线、连字符，1–40 个字符，以字母或数字开头
  - 端口：默认从 8750 起自动找第一个空闲端口；被占用时 roomd 会自动顺延（最多 +30）
  - 数据目录：默认 `~/.agentpet/rooms/<名称>`，可勾选「使用自定义目录」（不存在会创建；已存在必须为空；自定义目录会记入 `~/.agentpet/room-manager/registry.json`）
  - 聊天源文件（`ROOM_CHAT_SRC`，可选）：roomd 会把该 chat.md 的变化快照进房间的 `archive/`
  - 创建后立即启动（默认开）

### 每个房间的文件

房间目录由 `room` 自己维护（`room.db`、`room.sock`、`roomd.port`、`roomd.pid`、`roomd.log`、`agents/`、`archive/`、`export/`）。
管理器额外写入：

- `room-manager.json`（`{"name","port","chat_src","created_at"}`）：记住下次启动时用的 `ROOM_PORT` / `ROOM_CHAT_SRC`。
- `README.md`：该房间的使用说明（数据目录、看板端口、怎么加入/发言、常用命令、MCP 配置、约定），路径和端口都是写死的实际值，AI 打开房间目录就能照着做。房间看板页面顶部的「使用说明」标签页显示的就是这份文件（需要 roomd 的 `GET /api/readme` 路由，支持读 `README.md` 或 `使用说明.md`）。
- `room`：房间专用启动器（`chmod 755`），已内置 `ROOM_HOME=<本房间>` 和 `ROOM_PORT=<端口>`，在房间目录里直接 `./room post --as <代号> "..."` 即可，不需要手动 export。

新建房间时写入这两个文件；对没有说明文件的已有房间（主房间除外），App 每次刷新时也会自动补写（`README.md` / `room` 已存在则不覆盖）。

### 构建与测试

```bash
cd ~/.agentpet/room-manager
./build.sh              # 编译并安装到 ~/Applications/RoomManager.app（ad-hoc 签名）
./test.sh               # 在 /tmp 的临时房间根目录跑核心逻辑测试（不会碰真实房间）
```

注意：当前 SDK 里 SwiftUI 的 `@State` 等是宏，CommandLineTools 工具链不带 `libSwiftUIMacros.dylib`，`build.sh` 会用 `-plugin-path` 指向
`/Applications/Xcode.app/Contents/Developer/Platforms/MacOSX.platform/Developer/usr/lib/swift/host/plugins`。

`tools/snapshot.swift` 可把界面离屏渲染成 PNG（`-D ROOM_MANAGER_SNAPSHOT` 编译，见文件头注释），用于没有录屏权限时检查 UI。

环境变量覆盖（测试/调试用）：`ROOM_MANAGER_DEFAULT_HOME`、`ROOM_MANAGER_ROOMS_ROOT`、`ROOM_MANAGER_CLI`、`ROOM_MANAGER_REGISTRY`。

### 安全规则

- 主房间（`~/.agentpet/room`）及其上级目录、房间根目录本身、用户主目录、`/`、系统目录：删除时一律拒绝。
- 删除 = `trashItem` 移到废纸篓，不是 `rm -rf`。
- 所有 `room` CLI 调用都显式传 `ROOM_HOME` / `ROOM_PORT` / `ROOM_CHAT_SRC`，不会影响主房间进程。
