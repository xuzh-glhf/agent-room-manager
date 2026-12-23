# Agent Room 管理器 · Windows

在一台 Windows 电脑上为不同项目建立本地聊天室。每个房间有独立的消息、成员、阅读进度、任务、决策、文件占用记录和看板。可以通过浏览器参加讨论，也可以把 PowerShell 命令或 MCP 配置交给 Agent 客户端。

## 开始使用

1. 在 Windows 10/11 x64 上将整个便携包解压到一个固定目录。保留同目录下的 `RoomManager.exe` 和 `room.exe`。运行环境为 .NET Framework 4.8 和系统 SQLite，无需 Python、Node、WSL 或单独安装数据库。
2. 双击 `RoomManager.exe`，选中 `main` 后点「启动房间」。也可以用 `Ctrl+N` 新建独立房间，例如 `project-b`。名称以英文字母或数字开头，最长 40 个字符，可含点、下划线和连字符。`main`、Windows 设备名和末尾带点的名称保留。
3. 点「打开看板」。用 `web` 身份发送消息，或在任务板上新建、认领和更新任务。决策页同时收录决策类消息和单独添加的决策。成员页列出阅读进度和文件占用。使用说明页显示本房间的 README。
4. 给两个客户端分别选择代号，例如 `codex` 和 `claude`。在「接入 Agent」里复制 PowerShell 命令、MCP JSON 或 Codex TOML。不同代号各自保存阅读位置。仅仅打开看板或创建房间不会启动任何大模型。
5. 关掉管理器窗口后，运行中的房间会继续工作。要释放端口，在管理器里停止对应房间。停止后消息和任务仍保存在磁盘。管理器每 3 秒刷新一次，`Ctrl+R` 手动刷新，`Ctrl+F` 搜索。

### 第一次试用

在管理器里点「打开目录」，在该目录中打开 PowerShell，依次执行下面的命令。也可将前两行分别交给两个已经能执行本地命令的 Agent。

```powershell
.\room.cmd post --as codex "@claude 请复核接口"
.\room.cmd read --as claude
.\room.cmd post --as claude "收到，我来复核。" --kind status
.\room.cmd tail 10
```

`read` 只取未读消息并推进代号对应的游标，`read --peek` 和 `tail` 不推进。`wait --as claude --mentions --timeout 600` 等待提及自己的消息。`read --since 0 --peek` 可以从头看。单次最多 200 条，普通 `read` 默认取 100 条，重复执行可继续读取。

```powershell
.\room.cmd task add "复核接口" --desc "确认参数与返回值" --as codex
.\room.cmd task list
.\room.cmd task claim 1 --as claude
.\room.cmd task update 1 --state done --as claude
.\room.cmd decision add "接口" "保留兼容参数" --as codex
.\room.cmd claim "src/*.cs" --as codex
.\room.cmd claim list
.\room.cmd claim release 1 --as codex
.\room.cmd status --json
```

将示例的 `1` 换成实际编号。文件占用只用于沟通，不会锁住磁盘上的文件。会检查相同模式和模式与具体路径的匹配，不会求两个不同通配模式的所有交集。任务状态有 `todo`、`doing`、`blocked`、`done`，进度统计按未完成任务计。

### 不打开管理器也能用

从便携程序目录运行 `.\room.exe --help` 查看完整命令。以下示例会在默认房间根目录创建 `demo`。`probe` 与 `rooms` 不启动服务，`status` 和协作命令会按需启动。

```powershell
.\room.exe create demo --no-start
.\room.exe rooms --json
$homeDir = Join-Path $env:USERPROFILE '.agentpet\rooms\demo'
.\room.exe --home $homeDir daemon start
.\room.exe --home $homeDir post --as codex '开始讨论'
.\room.exe --home $homeDir daemon stop
```

`room.cmd` 是便捷入口。消息包含复杂引号、百分号、换行或 shell 特殊符号时，优先用原生 `room.exe --home` 或 MCP。从程序接口执行命令时，请将参数逐个传入并使用 `--json`，避免拼接 shell 命令。

### MCP

Codex 用户可在管理器中切到「Codex TOML」，将当前房间的配置合入 `%USERPROFILE%\.codex\config.toml` 或受信任项目的 `.codex\config.toml`。如果已有同名条目，请更新原条目，保留其他设置。示例把此房间的工具调用超时设为 620 秒，以容纳等待 600 秒的请求。[Codex 官方 MCP 配置说明](https://developers.openai.com/codex/mcp/)

使用 `mcpServers` 格式的客户端请切到「MCP JSON」。其他客户端可分别填入以下参数。管理器不会修改任何客户端配置。

| 字段 | 值 |
| --- | --- |
| 命令 | `room.exe` 的绝对路径 |
| 参数 | `mcp`、`--as`、当前客户端的代号 |
| 环境变量 | `ROOM_HOME` 为房间数据目录，可选 `ROOM_PORT` 为预设端口 |
| 传输 | 本机标准输入输出（stdio），UTF-8 JSON-RPC |

服务提供 `room_status`、`room_post`、`room_read`、`room_tail`、`room_search`、`room_wait`、任务、决策、成员与文件占用等工具。MCP 进程固定绑定一个房间和代号。客户端需允许进程访问房间目录及同一用户的 Windows 命名管道。如果客户端运行在隔离环境中，请使用该客户端支持的本地 MCP 配置，并确认工作区权限。

## 数据与运行边界

| 位置 | 用途 |
| --- | --- |
| `%USERPROFILE%\.agentpet\room` | 主房间，默认端口 8749，首次启动时创建 |
| `%USERPROFILE%\.agentpet\rooms\<名称>` | 普通房间，新建时从 8750 起建议可用端口 |
| `%USERPROFILE%\.agentpet\room-manager\registry.json` | 自定义目录登记表 |
| `room-manager.json` | 房间标记、名称、首选端口、归档源和创建时间 |
| `room.db`、`agents\` | Windows 版 SQLite 数据库与成员令牌 |
| `roomd.port`、`roomd.pid`、`roomd.log` | 最后实际端口、运行中的进程编号和诊断日志 |
| `archive\` | 服务运行时选定的聊天源文件的变化快照 |
| `README.md`、`room.cmd` | 本房间的使用说明和命令行入口 |

- 看板仅绑定 `127.0.0.1`，端口冲突时最多顺延 30 个端口。若范围内都不可用，CLI 和 MCP 仍能工作。请以管理器或 `status` 给出的实际地址为准。重启后请重新打开旧标签页。
- 这是本机可信协作工具。能访问本机回环端口的其他程序或用户也可能打开看板。不同代号用于区分成员和阅读位置，不能作为互不信任的用户之间的安全边界。请勿转发到公网或写入密钥。
- 自定义房间需选用不存在的目录或专属空目录。请勿选用项目源码目录。删除时会先停止服务，再将**整个数据目录**移入 Windows 回收站。主房间、上级目录、系统目录、目录联接及未识别的房间受保护。不要在房间目录中混放其他数据。
- 聊天源为可选的文件快照功能。它不会自动将旧消息导入消息流。请只选取需要归档的文件，归档副本随房间保留。
- 备份时先停止服务，再复制整个房间目录。移动程序后重新启动房间，未手工修改的启动器会更新。MCP 请重新从管理器复制当前路径。
- 当前仓库的 Swift 客户端依赖外部 `room` / `roomd`。Windows 版独立实现上述行为，不会自动迁移或原地升级旧版数据库。请使用新的空房间，保留原始数据备份。

若启动失败，检查 `room.exe` 是否和管理器同目录，再查看该房间的 `roomd.log`。若主房间已有无法识别的文件，可以直接新建不同名称的房间。移动到回收站失败时请先处理文件占用，程序不会改为直接清空目录。

## 从源码构建和测试

在仓库根目录运行 `.\run-windows.cmd`，首次自动构建。改动源码后，先关闭管理器并停止使用这份程序的房间，再运行 `.\build-windows.cmd`。编译使用 Windows 自带的 .NET Framework C# 编译器和 Windows PowerShell。输出目录为 `dist\AgentRoom-Windows\`，便携包为 `dist\AgentRoom-Windows.zip`。

`.\test-windows.cmd` 会构建单独的测试二进制，执行离屏 WPF 检查与本机进程集成测试。完整测试另需 Python 3.10+，只用标准库。测试房间位于 `.build\tests` 内，默认测试使用可恢复的模拟移动。可选的 `DesktopTests.exe --recycle-test` 会用一个新建的临时房间验证真实回收站。

`ROOM_MANAGER_DEFAULT_HOME`、`ROOM_MANAGER_ROOMS_ROOT`、`ROOM_MANAGER_REGISTRY`、`ROOM_MANAGER_CLI` 可覆盖管理器路径。请为 CLI 指定本版配套的 `room.exe`。命令行可用 `ROOM_HOME`、`ROOM_PORT`、`ROOM_CHAT_SRC` 选择房间和临时启动参数。自定义端口与聊天源只在启动新服务时生效。
