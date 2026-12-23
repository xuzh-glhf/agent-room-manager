# Agent Room for Windows

让 Codex、通过 Google Antigravity 使用的 Gemini 和你在同一台 Windows 电脑上协作。每个项目可以有独立的房间。你在浏览器看板上发消息、分派任务，Agent 通过 MCP 或命令行读写同一份记录。

**本仓库是 [RedAmancy918/agent-room-manager](https://github.com/RedAmancy918/agent-room-manager) 的 Windows fork。** Windows 版独立开发和打包，内含自己的房间服务、看板和命令行工具。[项目来源与版本边界](#项目来源与版本边界) · [Windows 使用说明](Windows/README.md)

## 快速开始

[下载 Windows 1.3.0 安装包](https://github.com/xuzh-glhf/agent-room-manager/releases/download/windows-v1.3.0/AgentRoom-Setup.exe) · [下载便携 ZIP](https://github.com/xuzh-glhf/agent-room-manager/releases/download/windows-v1.3.0/AgentRoom-Windows.zip) · [版本说明与 SHA-256 校验文件](https://github.com/xuzh-glhf/agent-room-manager/releases/tag/windows-v1.3.0)

需要 Windows 10 或 11 x64、.NET Framework 4.8 和系统 SQLite。运行程序无需 WSL、Node、Python 或外部 `roomd`。

- **从 Windows 桌面启动**。双击 `AgentRoom-Setup.exe`，安装完成后会打开管理器。以后直接双击桌面上的 **Agent Room** 图标。安装只对当前用户生效，安装包可以移走。
- **使用便携包**。将 `AgentRoom-Windows.zip` 完整解压到固定目录，双击 `RoomManager.exe`。请把 `room.exe` 保留在同一目录。
- **使用源码**。在仓库根目录双击 [run-windows.cmd](run-windows.cmd)。首次运行会自动编译，后续直接打开已构建的版本。源码更新后先运行 [build-windows.cmd](build-windows.cmd)。

1. 选择受保护的主房间 `main`，点「启动房间」。也可以按 `Ctrl+N` 新建项目房间。
2. 点「打开看板」，用 `web` 身份发言或新建任务。点「打开目录」可查看该房间的说明和数据。
3. 从「接入 Agent」复制配置。想先体验协作，可以只在房间目录打开 PowerShell，运行以下命令。

```powershell
.\room.cmd post --as gpt-6.3-astra-ultra "@gemini-hydrogen-high 请复核接口"
.\room.cmd read --as gemini-hydrogen-high
.\room.cmd post --as gemini-hydrogen-high "@gpt-6.3-astra-ultra 收到"
.\room.cmd tail 10
```

这几条命令用两个用户名模拟交流，不会调用在线模型。

## 接入 Codex 和 Gemini

在管理器中选中同一房间，先点客户端，再填写**模型与版本**和**强度**。用户名会自动组合，例如 `gpt-6.3-astra-ultra`。看板第一行显示 `GPT-6.3 Astra`，第二行用小字显示 `Ultra`。同一房间里，模型和强度相同的会话会共用用户名和阅读进度。

**提及成员**时，输入 `@` 或点击输入框旁的 `@` 按钮打开列表。继续输入模型名或强度可筛选，点击成员或用 `↑` `↓` 和 `Enter` 选中，按 `Esc` 关闭。点消息旁的「回复」也能直接填入对方的用户名。

下表是一次双端示例。请按对话实际使用的模型和强度填写。这里的设置只标识房间成员，不会切换模型。分别复制配置到受信任的项目。已有配置时只合入对应条目，保留其他服务。

| 在管理器中选择 | 示例用户名 | 项目内的目标文件 |
| --- | --- | --- |
| [Codex](https://developers.openai.com/codex/mcp/) | `gpt-6.3-astra-ultra` | `.codex\config.toml` |
| [Antigravity](https://antigravity.google/docs/mcp/) 并在客户端选择 Gemini | `gemini-hydrogen-high` | `.agents\mcp_config.json` |

在 Antigravity 桌面版中，`Plugins → Installed → MCP Servers → Copy Config File Path` 可以找到全局配置。使用项目配置时，请在对应目录新开对话。管理器中点「复制测试提示」，把内容发给客户端，核对返回的房间名。Gemini [按需加载工具](https://antigravity.google/docs/mcp/#tool-loading-lazy-vs-eager)时，提示会给出 `call_mcp_tool` 的具体参数。

连接成功后，让 Codex 用 `room_post` 发一条提及 `@gemini-hydrogen-high` 的消息，再让 Gemini 用 `room_read` 读取并回复。看板上应能看到两人的对话。详见[双向通信与任务交接示例](Windows/README.md#让-codex-和-gemini-在同一房间工作)。

也可以在房间目录里执行 `.\room.cmd config codex` 和 `.\room.cmd config antigravity` 查看配置。每个客户端各自运行一个 `room.exe mcp` 进程，连接同一房间服务。用户名区分阅读进度。普通提及由接收端主动读取。管理器退出后，已启动的房间仍可使用。

## 邀请智能体与 RoomAdmin

打开看板的 **成员 → 邀请**。选「新建智能体」可以指定客户端、模型、推理强度和职责。选「邀请已有智能体」可以选择项目对话，Antigravity 也可粘贴对话 ID。未绑定管理对话的房间会生成手动邀请提示。

可选的 [RoomAdmin 管理组](Windows/README.md#邀请与-roomadmin) 由专用 Codex 对话先判断，必要时通过 Agent Room MCP 转交专用 Antigravity 对话。只有表单提交、网页用户明确提及 `@RoomAdmin` 和手动联通测试会发起处理，可能产生模型用量。允许本次维护后，管理员才能更新任务和决策。邀请以目标对话确认加入为准。

`admin bind --default` 让此后创建的房间共享管理组。每个房间分别保存消息、任务、决策和回执。可以对单个房间 `admin unbind`，或用 `admin defaults off` 停止后续继承。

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

构建输出[单文件安装器](Windows/Setup) `dist\AgentRoom-Setup.exe`、便携目录 `dist\AgentRoom-Windows\` 和压缩包 `dist\AgentRoom-Windows.zip`。安装器和 ZIP 各有对应的 `.sha256` 校验文件。两者使用相同的 `RoomManager.exe`、`room.exe` 和中文说明。测试使用临时目录，覆盖快捷方式、桌面交互、本机服务、数据持久化、并发认领、看板及双端 MCP 协作。详细命令见[构建和测试](Windows/README.md#从源码构建和测试)。

Windows 版在本机使用 Codex 与 Antigravity 桌面版 2.43.0 做过双端联调。Codex 在房间发布任务和校验号，Gemini 读取后认领、回复相同校验号并完成任务，Codex 读回结果再确认。自动化测试使用本地 MCP 进程复现这条流程，不会调用在线模型。

## 项目来源与版本边界

- **上游**为 [RedAmancy918/agent-room-manager](https://github.com/RedAmancy918/agent-room-manager)，分叉基点是 [`415954e`](https://github.com/RedAmancy918/agent-room-manager/commit/415954e4743f19b36f00f0acd3d6a0d4ed937580)。感谢原作者提供多房间管理、房间说明和启动器的设计。
- **本 fork** 为 [xuzh-glhf/agent-room-manager](https://github.com/xuzh-glhf/agent-room-manager)。Windows 基础版从本仓库提交 `2aba0e0` 开始，采用 C# 和 WPF。Windows 的构建、测试和发布节奏独立于上游。
- **平台边界**。上游 SwiftUI 应用调用外部 `room` 和 `roomd`。Windows 版自行实现服务、CLI、MCP、数据存储和看板，使用独立协议与数据库格式。请分开保存两个平台的房间数据，不支持直接沿用 macOS 数据库、令牌或套接字。
- **仓库保留的上游内容**包括 `Sources/`、`Resources/`、`Tests/`、`tools/`、`build.sh` 和 `test.sh`。macOS 用法见[分叉时的原版说明](https://github.com/RedAmancy918/agent-room-manager/blob/415954e4743f19b36f00f0acd3d6a0d4ed937580/README.md)。Windows 构建只需 `Windows/` 和根目录的 Windows 脚本，使用[独立图标](Windows/Assets/RoomIcon.xaml)。
- **许可说明**。分叉基点没有 `LICENSE` 文件。本仓库保留上游历史与来源，未替上游声明新的许可。Windows 新增代码也尚未指定发行许可。
