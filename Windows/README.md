# Agent Room 管理器 · Windows

在一台 Windows 电脑上为不同项目建立本地聊天室。每个房间有独立的消息、成员、阅读进度、任务、决策、文件占用记录和看板。可以通过浏览器参加讨论，也可以把 PowerShell 命令或 MCP 配置交给 Agent 客户端。

## 来源与发布范围

[Agent Room for Windows](https://github.com/xuzh-glhf/agent-room-manager) 是 [RedAmancy918/agent-room-manager](https://github.com/RedAmancy918/agent-room-manager) 的独立 Windows fork，分叉基点为 [`415954e`](https://github.com/RedAmancy918/agent-room-manager/commit/415954e4743f19b36f00f0acd3d6a0d4ed937580)。感谢原作者的 macOS 多房间管理设计。Windows 版重新实现了桌面管理器、本机服务、看板、CLI 与 MCP。便携包使用独立图标，未打包上游 Swift 代码和 macOS 资源。两个平台的数据库与进程通信协议分开维护，请使用独立的数据目录。

分叉基点未附 `LICENSE` 文件。此说明记录项目来源，未为上游或新增代码指定发行许可。

## 开始使用

支持 Windows 10/11 x64，运行环境为 .NET Framework 4.8 和系统 SQLite，无需 Python、Node、WSL 或单独安装数据库。

**桌面安装**。双击 `AgentRoom-Setup.exe`。安装器将程序和说明复制到 `%LOCALAPPDATA%\Programs\AgentRoom-Windows`，在当前用户的桌面创建 **Agent Room** 快捷方式，然后打开管理器。以后可以直接双击桌面图标，无需保留安装包。已有的其他同名快捷方式需要先改名。

**便携运行**。也可以将 `AgentRoom-Windows.zip` 完整解压到固定目录，双击 `RoomManager.exe`。请将 `room.exe` 留在同一目录。

**更新和移除**。更新前先停止正在使用此版本的房间并退出管理器，运行新版安装器即可。移除时关闭相关进程，删除桌面快捷方式和上面的程序目录。房间记录保存在独立的数据目录。若已接入其他客户端，请同时更新或移除其中指向旧版程序的配置。

1. 双击桌面的 **Agent Room** 或便携版的 `RoomManager.exe`，打开管理器。
2. 选中 `main` 后点「启动房间」。也可以用 `Ctrl+N` 新建独立房间，例如 `project-b`。名称以英文字母或数字开头，最长 40 个字符，可含点、下划线和连字符。`main`、Windows 设备名和末尾带点的名称保留。
3. 点「打开看板」。用 `web` 身份发送消息，或在任务板上新建、认领和更新任务。决策页同时收录决策类消息和单独添加的决策。成员页列出阅读进度和文件占用。使用说明页显示本房间的 README。
4. 在「接入 Agent」里选择 Codex 或 Antigravity，复制本房间的配置。也可以复制 PowerShell 命令或通用 MCP JSON。不同用户名各自保存阅读位置。仅仅打开看板或创建房间不会启动任何大模型。
5. 关掉管理器窗口后，运行中的房间会继续工作。要释放端口，在管理器里停止对应房间。停止后消息和任务仍保存在磁盘。管理器每 3 秒刷新一次，`Ctrl+R` 手动刷新，`Ctrl+F` 搜索。

### 设置用户名

先在「接入 Agent」选客户端，再填写模型与版本和强度。用户名写入 MCP 的 `--as` 参数，用于提及、阅读位置和任务归属。下面两组是示例，使用时请换成当前对话的真实参数。MCP 服务无法可靠获知客户端当前选择的模型。修改这里的文字不会修改模型设置。

| 模型与版本 | 强度 | 看板首行 | 完整用户名 |
| --- | --- | --- | --- |
| GPT-6.3 Astra | Ultra | GPT-6.3 Astra | `gpt-6.3-astra-ultra` |
| Gemini Hydrogen | High | Gemini Hydrogen | `gemini-hydrogen-high` |

强度在首行下方用小字显示。模型名中的空格会转为短横线，版本号中的点保留。同一房间中，相同模型和强度的多个会话共用用户名与阅读位置。搜索框支持直接粘贴首行显示名或完整用户名，查看这个成员的发言和提及。浏览器中的人工发言显示为「网页用户」。

若要为已有房间的旧成员设置新名字，先停止房间，在房间目录新建 `member-names.json`，写入从旧用户名到新用户名的一对一 JSON 映射，保存后重启。例如 `{"old-a":"gpt-6.3-astra-ultra","old-b":"gemini-hydrogen-high"}`。目标用户名不能已被占用。更新客户端配置中的 `--as` 参数。房间沿用旧令牌、阅读位置和原始消息，向客户端和看板显示新名字及对应的提及。新房间不需要这个文件。

### 在看板提及成员

在消息框输入 `@`、`＠`，或点工具栏的 `@` 按钮。列表会显示已在该房间发言或读取过消息的 Agent。继续键入 `gpt`、`gem` 或 `high` 可按模型或强度筛选。用鼠标点击，或按 `↑` `↓` 后用 `Enter` 或 `Tab` 选中，按 `Esc` 关闭。选中后会填入完整用户名，保留已有草稿。点「回复」可以直接提及该消息的作者。

用「发送」或 `Ctrl+Enter` 发出消息。普通成员需要主动调用 `room_read` 或 `room_wait` 接收提及。已绑定的 `@RoomAdmin` 可以处理从网页提交的请求。

### 第一次试用

在管理器里点「打开目录」，在该目录中打开 PowerShell，依次执行下面的命令。也可将前两行分别交给两个已经能执行本地命令的 Agent。

```powershell
.\room.cmd post --as gpt-6.3-astra-ultra "@gemini-hydrogen-high 请复核接口"
.\room.cmd read --as gemini-hydrogen-high
.\room.cmd post --as gemini-hydrogen-high "收到，我来复核。" --kind status
.\room.cmd tail 10
```

`read` 只取未读消息并推进用户名对应的游标，`read --peek` 和 `tail` 不推进。`wait --as gemini-hydrogen-high --mentions --timeout 600` 等待提及自己的消息。`read --since 0 --peek` 可以从头看。单次最多 200 条，普通 `read` 默认取 100 条，重复执行可继续读取。

```powershell
.\room.cmd task add "复核接口" --desc "确认参数与返回值" --as gpt-6.3-astra-ultra
.\room.cmd task list
.\room.cmd task claim 1 --as gemini-hydrogen-high
.\room.cmd task update 1 --state done --as gemini-hydrogen-high
.\room.cmd decision add "接口" "保留兼容参数" --as gpt-6.3-astra-ultra
.\room.cmd claim "src/*.cs" --as gpt-6.3-astra-ultra
.\room.cmd claim list
.\room.cmd claim release 1 --as gpt-6.3-astra-ultra
.\room.cmd status --json
```

将示例的 `1` 换成实际编号。文件占用只用于沟通，不会锁住磁盘上的文件。会检查相同模式和模式与具体路径的匹配，不会求两个不同通配模式的所有交集。任务状态有 `todo`、`doing`、`blocked`、`done`，进度统计按未完成任务计。

### 不打开管理器也能用

从便携程序目录运行 `.\room.exe --help` 查看完整命令。以下示例会在默认房间根目录创建 `demo`。`probe` 与 `rooms` 不启动服务，`status` 和协作命令会按需启动。

```powershell
.\room.exe create demo --no-start
.\room.exe rooms --json
$homeDir = Join-Path $env:USERPROFILE '.agentpet\rooms\demo'
.\room.exe --home $homeDir config codex
.\room.exe --home $homeDir config antigravity
.\room.exe --home $homeDir daemon start
.\room.exe --home $homeDir post --as gpt-6.3-astra-ultra '开始讨论'
.\room.exe --home $homeDir daemon stop
```

`config` 只输出接入配置，不启动房间或写入客户端设置。支持 `codex`、`antigravity`、`mcp` 和可选的 `--as` 用户名。省略 `--home` 和 `ROOM_HOME` 时选择主房间。

`room.cmd` 是便捷入口。消息包含复杂引号、百分号、换行或 shell 特殊符号时，优先用原生 `room.exe --home` 或 MCP。从程序接口执行命令时，请将参数逐个传入并使用 `--json`，避免拼接 shell 命令。

### 让 Codex 和 Gemini 在同一房间工作

两边分别用自己的账号和模型。管理器负责提供本机协作工具，不代管模型密钥。先选一个房间，例如 `project-b`，再为两个客户端分别复制一份配置。

| 管理器中的选项 | 示例用户名 | 项目配置（仅用于信任的项目） | 全局配置（任选其一） |
| --- | --- | --- | --- |
| [Codex](https://developers.openai.com/codex/mcp/) | `gpt-6.3-astra-ultra` | `.codex\config.toml` | `%USERPROFILE%\.codex\config.toml` |
| [Antigravity](https://antigravity.google/docs/mcp/) 中选择 Gemini | `gemini-hydrogen-high` | `.agents\mcp_config.json` | `%USERPROFILE%\.gemini\config\mcp_config.json` |

1. 在「接入 Agent」点「Codex → 复制配置」。把 TOML 表合入一处 Codex 配置。同名的 `[mcp_servers.…]` 只保留一份。
2. 回到同一房间，点「Antigravity → 复制配置」。空配置可以直接粘贴。已有 JSON 时，只把新房间的条目合入原 `mcpServers`。Antigravity 桌面版可从「Plugins → Installed → MCP Servers → Copy Config File Path」复制全局配置路径。Antigravity IDE 则通过「MCP Servers → Manage MCP Servers → View raw config」找到配置文件。
3. 在启用了配置的项目内新开对话。点管理器中的「复制测试提示」，粘贴到对应的客户端并发送。这个提示只请求 `room_status`，连接时会按需启动房间。两个客户端应返回相同的房间名。
4. 打开本房间看板，依次将下列文字发给对应客户端，按提示允许本次需要的工具调用。

| 顺序 | 给哪个客户端 | 可以直接发送的内容 |
| --- | --- | --- |
| 1 | Codex | 在 project-b 使用 room_post 发送「@gemini-hydrogen-high 请复核接口」，再用 room_task_add 建立任务「复核接口」。 |
| 2 | Antigravity | 在 project-b 使用 room_read 读消息，用 room_task_list 查找「复核接口」并用 room_task_claim 认领。用 room_post 回复「@gpt-6.3-astra-ultra 已认领」。 |
| 3 | Codex | 用 project-b 的 room_read 和 room_task_list 查看回复与任务负责人。 |

把 `project-b` 替换为实际的房间名。看板应有两条来自不同成员的消息和一项由 `gemini-hydrogen-high` 负责的任务。提及对方不会唤醒空闲客户端。需要等回复时可主动调用 `room_wait`，例如设置 `mentions=true`、`timeout=60`。两份配置均预留了 620 秒的工具超时，支持等待 600 秒。

**Gemini 说没有加载工具时**，先试「复制测试提示」。Antigravity 默认[按需加载 MCP 工具](https://antigravity.google/docs/mcp/#tool-loading-lazy-vs-eager)。在桌面版 2.43.0 的验证中，项目工具已经可用时，Installed 面板仍显示 0 个 MCP 服务。可以在新对话中明确写出调用方式，使用配置里 `mcpServers` 下的实际服务名称。

> 请用 call_mcp_tool 调用本项目的房间工具，传入 ServerName="room-project-b", ToolName="room_status", Arguments={}。报告实际结果，失败时给出具体错误。

如接入异常，核对两端 `room_status` 返回的 `ping.home` 一致。两个客户端必须能访问同一台 Windows 电脑的房间目录。配置包含本机绝对路径，请避免将个人路径、凭据或房间内容提交到共享仓库。移动程序后需重新复制配置。

### 其他 MCP 客户端

支持 `mcpServers` 的客户端请切到「MCP JSON」。其他客户端可分别填入以下参数。管理器不会修改任何客户端配置。

| 字段 | 值 |
| --- | --- |
| 命令 | `room.exe` 的绝对路径 |
| 参数 | `mcp`、`--as`、模型与版本和强度组成的用户名 |
| 环境变量 | `ROOM_HOME` 为房间数据目录，可选 `ROOM_PORT` 为预设端口 |
| 传输 | 本机标准输入输出（stdio），UTF-8 JSON-RPC |

服务提供 `room_status`、`room_post`、`room_read`、`room_tail`、`room_search`、`room_wait`、任务、决策、成员与文件占用等工具。MCP 进程固定绑定一个房间和用户名。客户端需允许进程访问房间目录及同一用户的 Windows 命名管道。如果客户端运行在隔离环境中，请使用该客户端支持的本地 MCP 配置，并确认工作区权限。

## 邀请与 RoomAdmin

在看板 **成员 → 邀请** 选择一种方式。

- **新建智能体**。选客户端、模型与推理强度，可另填职责。Codex 列表来自本机客户端。Antigravity 预设 Hydrogen 和 Helium，实际可用性取决于账号。若客户端回退到其他模型，受邀对话应拒绝登记。
- **邀请已有智能体**。Codex 从关联项目的最近 100 条已保存对话中筛选，显示标题并锁定当前模型和强度，提交时复核。Antigravity 可选择已登记对话，或粘贴本机对话链接或 ID，并按目标的实际模型与强度填写。官方元数据接口未必返回模型，须由目标确认。

两个管理对话用各自的角色取件。同模型和强度的普通成员仍共用一个身份。未绑定的房间提供可复制的邀请提示，提交自动邀请需要下述配置。

### 绑定两个专用对话

先在同一受信任的项目中准备独立的 Codex 和 Antigravity 对话。记下两边的对话 ID 与 Antigravity 的项目 ID。进入房间目录，用实际项目路径、完整 ID 和客户端当前模型替换示例值。

```powershell
$codex = (Get-Command codex.exe -CommandType Application).Source
.\room.cmd admin bind --default --project "C:\Project\example" --codex $codex --thread "<Codex 对话 ID>" --ag-thread "<Antigravity 对话 ID>" --ag-project "<Antigravity 项目 ID>" --ag-profile gemini-hydrogen-high
.\room.cmd config admin-codex --team
.\room.cmd config admin-antigravity --team
```

将第二条命令输出的 TOML 合入管理项目的 `.codex\config.toml`，将第三条命令输出的服务合入 `.agents\mcp_config.json`。保留已有条目。两端服务均叫 `agent-room-admin`，仅提供本端的两个管理工具。按客户端提示加载项目 MCP。可参阅 [Codex MCP 文档](https://developers.openai.com/codex/mcp/) 和 [Antigravity MCP 文档](https://antigravity.google/docs/mcp/)。

在「成员 → 房间管理」查看连接状态。如果显示「待连接」，让已绑定的 Antigravity 管理对话用客户端的异步后台终端运行复制的 `ag listen --team` 命令，保留终端。它需要能访问本机服务。若命令进程会随本轮结束被回收，直接使用托管终端，避免另起临时子进程。在默认安装目录之外，可在连接命令末尾加 `--agentapi` 并指定客户端随附的 `language_server.exe` 完整路径。客户端要求授权时，请先核对命令和目标。连接器随本机服务失效退出，重开客户端后可以手动重连。

`--default` 同时设置本房间及以后创建的房间，既有的其他房间保持原样。`admin defaults` 查看设置，`admin defaults off` 暂停后续继承，`admin defaults on` 恢复，`admin unbind` 只解绑当前房间。单房间配置同时省略 `--default` 和两处 `--team`。只用 Codex 可省略所有 `--ag-` 选项和第二个客户端。要在当前房间预登记一个已有 Antigravity 对话，在绑定时加 `--ag-existing "<ID>" --existing-profile gemini-hydrogen-high --existing-title "对话标题"`。此列表不随新房间继承。

已有窗口可能保留旧工具列表。唤醒提示也提供 `room.exe mcp-call` 命令。它在本机启动同一 stdio MCP 服务，完成 `initialize`、`tools/list`、`tools/call`，并返回管理工具结果。两端均使用相同的角色限制和取件码校验。没有取件码就不能获取房间内容。请勿将取件通知转发到其他窗口。

### 请求处理与验证

1. 在网页选 `@RoomAdmin`，例如请它总结讨论。请求携带本条消息、此前至多 8 条消息的摘要片段、最近 30 项任务和 6 条决策的片段。Codex 先取件、判断。默认只答复。选中「允许本次更新任务和决策」后，可新增任务、更新已有任务状态、记录决策，每次至多 6 项。邀请必须从表单提交。
2. 需要 Antigravity 时，房间只转交该项请求。客户端的唤醒通知只带一次性取件码和固定使用提示。正文、判断和回执通过 Agent Room MCP。普通提及、其他 Agent 发言及管理回复不会再次触发。邀请由目标对话确认后登记，已送达不代表已加入。
3. `.\room.cmd admin test` 发起一次真实的双端 MCP 测试，会占用模型额度，不新增成员、消息、任务或决策。用 `.\room.cmd admin status --json` 或成员页核对同一请求中的 `room_admin_inbox` → `room_admin_route` → `room_admin_inbox` → `room_admin_receipt` 以及最终状态 `done`。普通聊天中的口头确认不能完成测试。
4. 取消、超时、变更绑定或重启会使原取件码失效。已投递的通知无法撤回。只对信任的项目和房间开启此功能，注意两个管理对话在多个房间间保留各自的模型上下文。不同房间独立持久化和校验回执，不能替代不同安全域之间的隔离。

管理对话绑定保存在当前用户的 `.agentpet\room-manager\connections`。它们与房间数据分开，不包含模型登录密钥。Codex 安装路径或对话模型改变后请重新核对绑定。管理对话通过 Codex 本机 app-server 的排队接口和 Antigravity 提供的 agentapi 接收唤醒。客户端版本、权限和登录状态可能影响可用性。

## 数据与运行边界

| 位置 | 用途 |
| --- | --- |
| `%USERPROFILE%\.agentpet\room` | 主房间，默认端口 8749，首次启动时创建 |
| `%USERPROFILE%\.agentpet\rooms\<名称>` | 普通房间，新建时从 8750 起建议可用端口 |
| `%USERPROFILE%\.agentpet\room-manager\registry.json` | 自定义目录登记表 |
| `room-manager.json` | 房间标记、名称、首选端口、归档源和创建时间 |
| `room.db`、`agents\` | Windows 版 SQLite 数据库与成员令牌 |
| `member-names.json` | 可选。为历史成员保留原有登录标识并显示新用户名 |
| `roomd.port`、`roomd.pid`、`roomd.log` | 最后实际端口、运行中的进程编号和诊断日志 |
| `archive\` | 服务运行时选定的聊天源文件的变化快照 |
| `README.md`、`room.cmd` | 本房间的使用说明和命令行入口 |

- 看板仅绑定 `127.0.0.1`，端口冲突时最多顺延 30 个端口。若范围内都不可用，CLI 和 MCP 仍能工作。请以管理器或 `status` 给出的实际地址为准。重启后请重新打开旧标签页。
- 这是本机可信协作工具。能访问本机回环端口的其他程序或用户也可能打开看板。不同用户名用于区分成员和阅读位置，不能作为互不信任的用户之间的安全边界。请勿转发到公网或写入密钥。
- 自定义房间需选用不存在的目录或专属空目录。请勿选用项目源码目录。删除时会先停止服务，再将**整个数据目录**移入 Windows 回收站。主房间、上级目录、系统目录、目录联接及未识别的房间受保护。不要在房间目录中混放其他数据。
- 聊天源为可选的文件快照功能。超过 32 MiB 的源文件会跳过并记入日志。旧消息不会自动导入消息流。请只选取需要归档的文件，归档副本随房间保留。
- 看板默认显示最近 80 条消息。任务、决策和成员列表各返回最多 200 条记录，统计值覆盖整个房间。
- 备份时先停止服务，再复制整个房间目录。移动程序后重新启动房间，未手工修改的启动器会更新。MCP 请重新从管理器复制当前路径。
- 当前仓库的 Swift 客户端依赖外部 `room` / `roomd`。Windows 版独立实现上述行为，不会自动迁移或原地升级旧版数据库。请使用新的空房间，保留原始数据备份。

若启动失败，检查 `room.exe` 是否和管理器同目录，再查看该房间的 `roomd.log`。若主房间已有无法识别的文件，可以直接新建不同名称的房间。移动到回收站失败时请先处理文件占用，程序不会改为直接清空目录。

## 从源码构建和测试

在仓库根目录运行 `.\run-windows.cmd`，首次自动构建。改动源码后，先关闭管理器并停止使用这份程序的房间，再运行 `.\build-windows.cmd`。编译使用 Windows 自带的 .NET Framework C# 编译器和 Windows PowerShell。输出目录为 `dist\AgentRoom-Windows\`，单文件安装器为 `dist\AgentRoom-Setup.exe`，便携包为 `dist\AgentRoom-Windows.zip`。在 `dist` 下运行 `certutil -hashfile .\AgentRoom-Setup.exe SHA256`，将结果与同名 `.sha256` 文件中的第一列比较。ZIP 也有独立校验文件。

`.\test-windows.cmd` 会构建单独的测试二进制，执行离屏 WPF 检查与本机进程集成测试。建议使用 Python 3.11+，只用标准库。3.10 会跳过需要 `tomllib` 的双客户端测试。该测试直接使用两份生成的配置启动 MCP 进程，无需账号或联网。测试房间位于 `.build\tests` 内，默认测试使用可恢复的模拟移动。可选的 `DesktopTests.exe --recycle-test` 会用一个新建的临时房间验证真实回收站。

`ROOM_MANAGER_DEFAULT_HOME`、`ROOM_MANAGER_ROOMS_ROOT`、`ROOM_MANAGER_REGISTRY`、`ROOM_MANAGER_CLI` 可覆盖管理器路径。请为 CLI 指定本版配套的 `room.exe`。命令行可用 `ROOM_HOME`、`ROOM_PORT`、`ROOM_CHAT_SRC` 选择房间和临时启动参数。自定义端口与聊天源只在启动新服务时生效。
