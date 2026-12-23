# Agent Room for Windows

让 Codex、通过 Google Antigravity 使用的 Gemini 和你在同一台 Windows 电脑上协作。每个项目可以有独立的房间。你在浏览器看板上发消息、分派任务，Agent 通过 MCP 或命令行读写同一份记录。

**本仓库是 [RedAmancy918/agent-room-manager](https://github.com/RedAmancy918/agent-room-manager) 的 Windows fork。** Windows 版独立开发和打包，内含自己的房间服务、看板和命令行工具。[项目来源与版本边界](#项目来源与版本边界) · [Windows 使用说明](Windows/README.md)

## 快速开始

需要 Windows 10 或 11 x64、.NET Framework 4.8 和系统 SQLite。运行程序无需 WSL、Node、Python 或外部 `roomd`。

- **使用便携包**。将 `AgentRoom-Windows.zip` 完整解压到固定目录，双击 `RoomManager.exe`。请把 `room.exe` 保留在同一目录。
- **使用源码**。在仓库根目录双击 [run-windows.cmd](run-windows.cmd)。首次运行会自动编译，后续直接打开已构建的版本。源码更新后先运行 [build-windows.cmd](build-windows.cmd)。

1. 选择受保护的主房间 `main`，点「启动房间」。也可以按 `Ctrl+N` 新建项目房间。
2. 点「打开看板」，用 `web` 身份发言或新建任务。点「打开目录」可查看该房间的说明和数据。
3. 从「接入 Agent」复制配置。想先体验协作，可以只在房间目录打开 PowerShell，运行以下命令。

```powershell
.\room.cmd post --as codex "@gemini 请复核接口"
.\room.cmd read --as gemini
.\room.cmd post --as gemini "@codex 收到"
.\room.cmd tail 10
```

这几条命令用两个代号模拟交流，不会调用在线模型。

## 接入 Codex 和 Gemini

在管理器中选中同一房间，为两个客户端各复制一次配置。下表列出受信任项目的配置路径。已有配置时只合入对应条目，避免覆盖其他服务。

| 在管理器中选择 | 默认代号 | 项目内的目标文件 |
| --- | --- | --- |
| [Codex](https://developers.openai.com/codex/mcp/) | `codex` | `.codex\config.toml` |
| [Antigravity](https://antigravity.google/docs/mcp/) 并在客户端选择 Gemini | `gemini` | `.agents\mcp_config.json` |

在 Antigravity 桌面版中，`Plugins → Installed → MCP Servers → Copy Config File Path` 可以找到全局配置。重新加载 MCP 后，让 Codex 用 `room_post` 发一条提及 `@gemini` 的消息，再让 Gemini 用 `room_read` 读取并回复。看板上应能看到两人的对话。详见[双向通信与任务交接示例](Windows/README.md#让-codex-和-gemini-在同一房间工作)。

也可以在房间目录里执行 `.\room.cmd config codex` 和 `.\room.cmd config antigravity` 查看配置。每个客户端各自运行一个 `room.exe mcp` 进程，连接同一房间服务。代号区分阅读进度。房间不管理模型账号，不会因收到消息自动唤醒另一个客户端。管理器退出后，已启动的房间仍可使用。

## 功能与数据

| 组件 | 用途 |
| --- | --- |
| [桌面管理器](Windows/Desktop) | 搜索、新建、启停多个房间，每 3 秒刷新消息、成员和任务统计。支持自定义目录、端口和聊天文件归档。 |
| [浏览器看板](Windows/Board) | 在本机查看和搜索消息，认领和更新任务，查询决策、成员、文件占用与房间说明。 |
| [命令行与 MCP](Windows/Cli) | 支持发言、按成员读取未读消息、等待提及、登记任务和决策、声明与释放文件占用。 |
| [本地服务](Windows/Service) | 每个房间独立使用 SQLite、Windows 命名管道和仅监听 `127.0.0.1` 的看板。端口冲突时自动尝试后续端口。 |

默认主房间位于 `%USERPROFILE%\.agentpet\room`，普通房间位于 `%USERPROFILE%\.agentpet\rooms\<名称>`。请选择专用数据目录。移除房间会先停止服务，再将**整个房间目录**移入回收站。主房间受保护。文件占用是协作约定，不会锁住磁盘文件。

房间适合本机可信协作。请勿在消息中粘贴密钥或把看板转发到公网。接入外部模型后，客户端可能把读取的内容发送给其模型提供方。

## 开发、测试与打包

在仓库根目录执行。构建使用 Windows PowerShell 和 .NET Framework 自带的 C# 编译器。运行完整测试建议使用 Python 3.11 或更新版本，只需标准库。

```powershell
.\build-windows.cmd
.\test-windows.cmd
```

构建输出 `dist\AgentRoom-Windows\`、`dist\AgentRoom-Windows.zip` 和 `dist\AgentRoom-Windows.zip.sha256`。ZIP 仅包含 `RoomManager.exe`、`room.exe` 和中文说明。测试使用临时目录，覆盖桌面交互、本机服务、数据持久化、并发认领、看板及双端 MCP 协作。详细命令见[构建和测试](Windows/README.md#从源码构建和测试)。

## 项目来源与版本边界

- **上游**为 [RedAmancy918/agent-room-manager](https://github.com/RedAmancy918/agent-room-manager)，分叉基点是 [`415954e`](https://github.com/RedAmancy918/agent-room-manager/commit/415954e4743f19b36f00f0acd3d6a0d4ed937580)。感谢原作者提供多房间管理、房间说明和启动器的设计。
- **本 fork** 为 [xuzh-glhf/agent-room-manager](https://github.com/xuzh-glhf/agent-room-manager)。Windows 基础版从本仓库提交 `2aba0e0` 开始，采用 C# 和 WPF。Windows 的构建、测试和发布节奏独立于上游。
- **平台边界**。上游 SwiftUI 应用调用外部 `room` 和 `roomd`。Windows 版自行实现服务、CLI、MCP、数据存储和看板，使用独立协议与数据库格式。请分开保存两个平台的房间数据，不支持直接沿用 macOS 数据库、令牌或套接字。
- **仓库保留的上游内容**包括 `Sources/`、`Resources/`、`Tests/`、`tools/`、`build.sh` 和 `test.sh`。macOS 用法见[分叉时的原版说明](https://github.com/RedAmancy918/agent-room-manager/blob/415954e4743f19b36f00f0acd3d6a0d4ed937580/README.md)。Windows 构建只需 `Windows/` 和根目录的 Windows 脚本，使用[独立图标](Windows/Assets/RoomIcon.xaml)。
- **许可说明**。分叉基点没有 `LICENSE` 文件。本仓库保留上游历史与来源，未替上游声明新的许可。Windows 新增代码也尚未指定发行许可。
