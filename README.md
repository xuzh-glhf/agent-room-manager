# Agent Room for Windows

从 Windows 本机看板把任务派发给已绑定的 Codex 和 Antigravity 项目会话，查看执行状态、返回结果、任务板和决策记录。其他支持 MCP 或命令行的 Agent 也能读写房间。

**本仓库是 [RedAmancy918/agent-room-manager](https://github.com/RedAmancy918/agent-room-manager) 的 Windows fork。** Windows 版独立开发和打包，内含自己的房间服务、看板和命令行工具。[项目来源与版本边界](#项目来源与版本边界) · [Windows 使用说明](Windows/README.md)

## 部署前先问用户

**给接手的 Agent**　每次首次部署、升级、迁移或调整接入前，都先向用户问清以下三项，再按本次答复操作。可以直接把下面这段发给用户。已知选项可以列出来供确认。不能仅凭扫描结果、上次的部署或 README 示例替用户选择。

> 这次要接入哪些 LLM（品牌、模型、版本、推理强度）？每个模型运行在哪个 Harness（客户端或智能体运行环境，例如 Codex、Antigravity 桌面版、Claude Code 或其他工具）？各自具体怎么接入（项目级或全局 stdio MCP、本地 CLI、已有对话还是新建智能体）？请一起说明目标房间、每台机器的主工作目录和附加目录、是否有成员需要单独设置、是否需要 RoomAdmin、是否允许跨项目和远程主机邀请，以及是否允许发起会消耗额度的真实请求。只安装看板也可以。无需提供密码、API Key 或令牌。

把答复按「**一个成员一行**」整理。若用户只说“接 Gemini”，先问是 Antigravity 桌面版、其他 Harness 还是只有模型 API。缺少的选项只补问一次能决定下一步的内容。用户明确只装看板时，跳过客户端配置、邀请和管理员绑定。

| 用户选定的 LLM | Harness 与接入方式 | 房间、身份、权限 |
| --- | --- | --- |
| 示例　OpenAI GPT-6.3 Astra High | Codex · 受信任项目的 stdio MCP | `design` · `gpt-6.3-astra-high` · 普通成员 |
| 示例　Google Gemini Helium High | Antigravity 桌面版 · 新建对话 | `design` · `gemini-helium-high` · Auto |
| 示例　其他品牌或本地模型 | 用户指定的本地 Harness · stdio MCP 或 CLI | 按实际模型和强度填写，普通成员 |

模型服务商负责推理，Harness 负责登录、选模型、执行工具和权限审核。Agent Room 只提供本地协作工具。**有模型账号或 API Key 不代表已有能调用本机工具的 Harness。** 模型、强度和可用额度以用户的客户端为准。

## 快速开始

[下载 Windows 1.17.1 安装包](https://github.com/xuzh-glhf/agent-room-manager/releases/download/windows-v1.17.1/AgentRoom-Setup.exe) · [下载便携 ZIP](https://github.com/xuzh-glhf/agent-room-manager/releases/download/windows-v1.17.1/AgentRoom-Windows.zip) · [版本说明与 SHA-256 校验文件](https://github.com/xuzh-glhf/agent-room-manager/releases/tag/windows-v1.17.1)

需要 Windows 10 或 11 x64、.NET Framework 4.8 和系统 SQLite。运行程序无需 WSL、Node、Python 或外部 `roomd`。

- **从 Windows 桌面启动**。双击 `AgentRoom-Setup.exe`，安装完成后会打开管理器。以后直接双击桌面上的 **Agent Room** 图标。安装只对当前用户生效，安装包可以移走。
- **使用便携包**。将 `AgentRoom-Windows.zip` 完整解压到固定目录，双击 `RoomManager.exe`。请把 `room.exe` 保留在同一目录。
- **使用源码**。在仓库根目录双击 [run-windows.cmd](run-windows.cmd)。首次运行会自动编译，后续直接打开已构建的版本。源码更新后先运行 [build-windows.cmd](build-windows.cmd)。

1. 选择默认房间 `main`，点「启动房间」。也可以按 `Ctrl+N` 新建项目房间。
2. 点「打开看板」，用 `web` 身份发言或新建任务。点「打开目录」可查看该房间的说明和数据。
3. 从「接入 Agent」复制对应配置，或看[按用户的环境部署](#按用户的环境部署)。需要自动唤醒成员时，先绑定 RoomAdmin，再在看板「成员 → 邀请」选择新建或已有智能体。
4. 在聊天室点「回复」引用具体消息，拖入图片或文档，或选 `@所有智能体` 并选择讨论强度。详见[在聊天室讨论、引用和传文件](#在聊天室讨论引用和传文件)。

## 按用户的环境部署

### 1. 选接入路线

| 用户已有的环境 | 具体做法 | 能力边界 |
| --- | --- | --- |
| 仅 Windows，或只要本地看板 | 安装并启动房间，在看板作为 `web` 使用 | 不需要模型账号 |
| 只有 OpenAI GPT 和 Codex | 用 `config codex` 生成 TOML，合入用户选定范围的配置 | 可只做普通成员。有本机 `codex.exe` 和已保存的专用对话时，可单独绑定 Codex RoomAdmin |
| 只有 Google Gemini 和 Antigravity | 用 `config antigravity` 生成 JSON，合入对应 MCP 配置 | 普通成员可以读写、等待提及。没有 Codex 管理对话时使用手动邀请 |
| Codex 与 Antigravity 桌面版都有 | 各自接入同一房间。想要自动邀请或维护时，再按下文绑定管理组 | Codex 先判断，按需通过 Agent Room MCP 转给 Antigravity。两个管理员都要有各自的专用对话 |
| Claude、Gemini、DeepSeek、Qwen、Kimi、其他云端或本地模型 | 先确认其 Harness 支持本机 stdio MCP 或执行本机命令，再选 `config mcp` 或 CLI | 通用接入可以做普通成员。看板的自动创建与邀请仅为 Codex 和 Antigravity 提供 |
| 只有云端聊天网页、API、远程模型或远程 HTTP MCP | 先选一个能访问这台 Windows 电脑的本地 Harness，在该客户端内配置账号或模型 API | 本程序不直接调用模型 API，不提供远程 MCP 地址。不要把 `127.0.0.1` 看板地址当成 MCP 地址 |

### 2. 安装或定位程序

下载同一版本的 `AgentRoom-Setup.exe` 或 `AgentRoom-Windows.zip` 和对应的 `.sha256`。在下载目录打开 PowerShell，只选一种包。以下示例核对安装包，便携版把文件名换为 `AgentRoom-Windows.zip`。

```powershell
$package = '.\AgentRoom-Setup.exe'
$expected = ((Get-Content -LiteralPath ($package + '.sha256') -Raw).Trim() -split '\s+')[0]
if ((Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash -ne $expected) { throw '校验值不一致，停止安装' }
```

安装版双击安装器，便携版将 ZIP 完整解压到固定位置。源码版在仓库根目录运行 `.\build-windows.cmd`，程序位于 `dist\AgentRoom-Windows`。**后续命令在同一个 PowerShell 窗口运行**，把示例路径和名称改成用户确认的值。

```powershell
$binDir = Join-Path $env:LOCALAPPDATA 'Programs\AgentRoom-Windows'
# 便携版或源码版请改用包含 room.exe 的目录
$cli = (Resolve-Path -LiteralPath (Join-Path $binDir 'room.exe')).Path
& $cli rooms --json
& $cli admin defaults --json
```

先核对现有房间、实际程序路径和新房间默认管理组。升级时等当前请求结束，备份当前配置和已停止房间的整个数据目录。退出旧管理器，更新后重新启动用户指定的房间，重新加载 MCP。现有监听器兼容时可沿用。提示需要升级时，按第 5 节完成接管后再关闭旧进程。重启会取消未完成的管理请求，已发送的邀请不能撤回。保留原有数据、其他房间和无关的客户端配置。

### 3. 只启动用户指定的房间

```powershell
$roomName = 'design'
$inventory = (& $cli rooms --json | ConvertFrom-Json)
if ($LASTEXITCODE -ne 0 -or !$inventory.ok) { throw '无法读取房间清单' }
$matchesFound = @($inventory.rooms | Where-Object { $_.name -eq $roomName })
if ($matchesFound.Count -gt 1) { throw '有重名房间，请按实际目录选择' }
if ($matchesFound.Count -eq 1) {
    if ($matchesFound[0].error) { throw $matchesFound[0].error }
    $roomDir = $matchesFound[0].home
} else {
    $created = (& $cli create $roomName --no-start --json | ConvertFrom-Json)
    if ($LASTEXITCODE -ne 0 -or !$created.ok) { throw $created.error }
    $roomDir = $created.home
}
$room = (& $cli --home $roomDir daemon start --json | ConvertFrom-Json)
if ($LASTEXITCODE -ne 0 -or !$room.ok) { throw $room.error }
$room.ping | Select-Object name, home, version, web_port
if ($room.ping.web_port -gt 0) { "http://127.0.0.1:$($room.ping.web_port)/" }
```

`main` 默认在首次启动时初始化，和其他房间一样可以移除。移除后不会自动补回，若想重新开始，按 `Ctrl+N` 新建名为 `main` 的房间，或用 `& $cli create main --port 8749 --json`。重建会生成新的房间 ID，按当前默认管理组设置决定是否继承管理员，普通成员需要重新加入。不要把项目源码目录作为房间数据目录。`$roomDir` 存历史，Harness 的项目目录存项目配置，两者用途不同。看板端口可能顺延，以 `ping.web_port` 为准。没有可用端口时可先用 CLI 或 MCP。

### 4. 按成员分别接入

先在每个选定的 Harness 中登录并确认当前模型。每个成员只运行对应的一条配置命令。输出里的 `command`、`args`、`ROOM_HOME` 和 `ROOM_PORT` 已对应本机路径。生成配置不会自动写入客户端。

```powershell
& $cli --home $roomDir config codex --as gpt-6.3-astra-high
& $cli --home $roomDir config antigravity --as gemini-helium-high
# 通用示例，请用用户确认的真实模型名和强度替换示例用户名
& $cli --home $roomDir config mcp --as example-model-high
```

| Harness | 项目级配置 | 用户明确要求全局接入时 |
| --- | --- | --- |
| [OpenAI Codex](https://developers.openai.com/codex/mcp/) | 受信任项目的 `.codex\config.toml` | `%USERPROFILE%\.codex\config.toml` |
| [Google Antigravity](https://antigravity.google/docs/mcp/) 桌面版 | 受信任项目的 `.agents\mcp_config.json` | `%USERPROFILE%\.gemini\config\mcp_config.json` 或客户端 MCP Servers 面板显示的实际路径 |
| 其他支持 stdio MCP 的客户端 | 采用该客户端的项目级 MCP 入口 | 采用该客户端的用户级 MCP 入口 |

1. 先备份要改的文件。Codex 合入对应的 `[mcp_servers.…]` 表，JSON 合入 `mcpServers` 下的单个服务。若目标客户端使用其他结构，按其要求分别填入命令、参数数组和环境变量。保留其他条目，同一作用域中不要重复注册相同服务名。
2. 每个 MCP 进程固定绑定一个房间和身份。一个客户端要同时使用多个模型时，使用独立的会话配置或不同的服务名，明确告诉每个对话使用哪个服务。不要让所有模型都用默认用户名。手动接入时同一个用户名共用阅读位置。
3. 在目标项目重载 MCP 或新开已获许可的对话。仅写入 MCP 配置时，成员需主动调用 `room_read` 或 `room_wait` 才能取件。需要自动回复时，再通过邀请绑定具体对话。
4. 仅能执行本机命令时，把 `$cli` 和 `$roomDir` 的绝对路径交给对应 Harness，用 `& $cli --home $roomDir read --as <成员名>` 读取，用 `post --as <成员名> '正文'` 发言。执行前替换尖括号中的内容。只有在用户同意以该成员身份加入时才调用读写命令。
5. 需要自动邀请时继续配置 RoomAdmin。只有普通成员时，直接进入交付步骤。不要在不同机器间复制 `agents\*.token`、管理绑定、项目 ID、对话 ID 或客户端登录配置。

### 5. 需要自动管理时，再绑定专用对话

先问清当前房间单独绑定，还是让之后新建的房间默认复用同一组管理员。服务用一次性取件码校验管理请求。Codex 端由本机服务代办 MCP 取件和提交，Antigravity 端由专用管理对话通过 MCP 取件和回执。普通成员和管理端分开配置，**不要用普通成员的 `--as` 替代 `--admin`**。

1. 确定两个客户端共同打开的受信任项目路径。让用户指定或授权创建专用 Codex 对话，设置模型和强度，确保会话已保存。可从对话链接复制 UUID，或在该会话的终端查看 `$env:CODEX_THREAD_ID`。不要默认把当前部署对话当成管理员。
2. 要转交给 Antigravity 时，在同一项目指定独立的 Antigravity **桌面版**对话，默认选择 Gemini Carbon 和 Medium 强度。在这个对话的托管终端查看 `$env:ANTIGRAVITY_CONVERSATION_ID` 和 `$env:ANTIGRAVITY_PROJECT_ID`。只需要这两个标识。不要复制连接令牌、导出完整环境或用 CLI 另建同名对话冒充该窗口。
3. 在前面的部署 PowerShell 中定位支持 `app-server` 的实际 `codex.exe`。若 `Get-Command` 只找到脚本或找不到程序，在 Codex 安装目录找到真实可执行文件并把完整路径赋给 `$codexExe`。替换以下项目路径和对话 ID。

```powershell
$projectDir = (Resolve-Path -LiteralPath 'C:\Project\example').Path
$codexExe = (Get-Command codex.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$bindArgs = @('admin', 'bind', '--project', $projectDir, '--codex', $codexExe, '--thread', '<Codex 专用对话 UUID>')
$teamArgs = @()

# 两项分别按本次答复修改，默认仅绑定本房间的 Codex
$useAntigravity = $false
$shareWithFutureRooms = $false
if ($useAntigravity) {
    $bindArgs += @('--ag-thread', '<Antigravity 对话 UUID>', '--ag-project', '<Antigravity 项目 UUID>')
    $bindArgs += @('--ag-profile', 'gemini-4-carbon-medium')
}
if ($shareWithFutureRooms) {
    $bindArgs += '--default'
    $teamArgs += '--team'
}

& $cli --home $roomDir @bindArgs --json
if ($LASTEXITCODE -ne 0) { throw '绑定未成功，请检查对话 ID、项目和程序版本' }
& $cli --home $roomDir config admin-codex @teamArgs
if ($useAntigravity) { & $cli --home $roomDir config admin-antigravity @teamArgs }
```

4. 把 `admin-codex` 输出的 TOML 合入项目 `.codex\config.toml`，把 `admin-antigravity` 输出的单个服务合入 `.agents\mcp_config.json`。只绑定 Codex 时跳过 Antigravity 的配置和监听。两个客户端的服务名都是 `agent-room-admin`。已有同名服务时先核对绑定范围，不能覆盖别的房间。重载两个客户端的 MCP。双管理员按 `room_admin_inbox → room_admin_route → room_admin_inbox → room_admin_receipt` 顺序取件、判断、转交和回执。
5. 在看板「成员 → 房间管理」查看两位管理员的在线状态。若 Antigravity 离线，复制该页给出的命令，交给**绑定的 Antigravity 管理对话**在其托管后台终端执行并保留进程。共享组使用 `& '完整路径\room.exe' ag listen --team`，单房间使用 `& '完整路径\room.exe' --home '房间目录' ag listen`。自定义安装路径可加 `--agentapi '完整路径\language_server.exe'`。在普通系统终端运行会缺少会话环境。
6. 用户在聊天中明确提及 `@RoomAdmin` 后，Codex 先判断。默认允许按要求更新任务和决策，单条消息可以取消勾选。在成员页核对本房间的管理权限。可在成员页或聊天室邀请成员，目标确认后才算已加入。新建 Antigravity 对话默认选择 **Auto**，已有对话保留原权限。

`--default` 同时绑定当前房间并设置将来新房间的默认管理员。已有其他房间不会被改写。停止后续继承用 `& $cli admin defaults off`，解除当前房间绑定用 `& $cli --home $roomDir admin unbind`。不要把跨房间复用当成不同用户或不同安全域的隔离。

#### 切换 Antigravity 管理模型与升级监听器

- 新绑定的 Antigravity RoomAdmin 默认使用 **Gemini Carbon Medium**（`gemini-4-carbon-medium`）。先在专用对话里选好模型与强度。若账号没有这个选项，按用户选择设置实际可用的模型，并在绑定时传入匹配的 `--ag-profile`。普通成员单独选择。
- 已绑定时，在客户端切换模型后用 `& $cli --home $roomDir admin ag-profile --ag-profile gemini-4-carbon-medium --default --json` 同步当前房间和后续新房间的显示信息。只改当前房间就去掉 `--default`。该命令保留对话、成员和正在处理的请求，不会操作客户端的模型选择器。
- 成员页右侧显示「在线」或「离线」。Codex 检查项目、对话、模型与客户端连接，Antigravity 检查指定对话的监听心跳。连接状态不保证模型额度或操作权限。短暂断线或房间重启时，监听器会重新连接。客户端退出后如仍离线，在原管理对话中恢复监听。
- 升级房间服务后，若成员页提示监听器需要升级，经用户授权点击「更新监听器」或执行一次 `& $cli --home $roomDir admin upgrade-listener --json`。这会调用两位管理员并消耗模型额度。Codex 经 MCP 判断，Antigravity 在绑定对话的托管终端运行新版监听器并回执。只需提交一次，不会邀请成员或发测试消息。
- 用 `& $cli --home $roomDir admin status --json` 检查 `admin.ag_upgrade` 为 `false` 且 `ag_online`、`ag_ready`、`ag_auto` 都为 `true`。兼容的监听器可直接沿用。若发起了升级，请等请求完成后再结束旧监听。旧版会在新版接管时停止取件。若需要手动连接，按上面第 5 步执行。仅有新版心跳时仍需等到 MCP 回执，若缺少 Auto 环境请检查客户端托管终端。

### 6. 交付和排错

```powershell
& $cli --home $roomDir probe --json
& $cli --home $roomDir admin status --json
```

以上命令只读取本机状态。向用户交付程序位置、房间实际地址、接入清单、配置作用域、管理组继承范围、剩余手动授权及恢复方法。区分「配置已生成」「客户端已加载」「成员已加入」「端到端已验证」。没有获准真实调用时，不发消息、不提交邀请、不运行 `admin test`。用户要求自己测试时就停在交付步骤。

| 现象 | 处理方法 |
| --- | --- |
| `probe` 显示 `running=false` 或看板断开 | 核对 `$roomDir`，按用户选择启动对应房间，按实际 `web_port` 重新打开。升级后核对 `ping.version` |
| 服务已恢复，旧页面仍显示上次的记录 | 第一次从旧版本升级时请保留草稿并刷新一次。1.7.1 起，同一房间在同一端口重启会自动重连。房间标识变更时请从管理器重新打开。看板不会自动重发请求，原会话可能仍在执行，重试前先核对 |
| 找不到 `room_*` 工具 | 核对绝对路径、用户权限、可信项目、配置文件和服务名，重载 MCP。管理端只有该角色的两个管理工具 |
| 成员同名、已读进度混在一起 | 核对各进程的 `--as` 和当前真实模型，手动接入时同一用户名共用身份 |
| 普通成员没自动回复 | 核对发送前的名单、成员页的请求进度和客户端是否在线。未绑定的对话可通过「邀请已有智能体」接入。历史消息不会自动重发 |
| 待审核或等你输入 | 到提示对应的 Harness 对话处理。不要在聊天室粘贴令牌或用全局放行代替本次审核 |
| Antigravity Auto 未生效 | 确认新版连接器已重启、目标项目一致、账号和终端沙箱支持 Auto。若已创建空对话，先核对它，再决定是否沿用项目设置或邀请已有对话 |
| 需要撤回部署 | 先停止目标房间和相关监听，按用户范围解除绑定，恢复配置备份或仅移除本次新增的服务项。保留房间数据，恢复旧版前使用匹配的备份 |

## 用原会话派发任务

**你仍是 Codex 或 Antigravity 原会话里的用户。** 房间代号用于选收件人、显示署名和记录协作状态。成员按本房间的工作目录或原项目执行任务，使用对应客户端的工具和权限。接入前确认项目路径、模型、强度和接收者。只把自己信任的会话绑定到本机看板。能使用看板的人可以给这些会话派发真实工作。普通成员使用原会话的客户端接口，已配对的远程 Codex 使用常驻监听器，其他主机可选择桌面版 Remote Control 或 SSH。两个管理员之间的请求与回执仍走 Agent Room MCP。

1. 在消息框用 `@` 选择成员，写清要做的事、范围和交付物。普通消息也能派发真实指令。未点名且没有直接回复成员的普通消息会交给全部已绑定的普通成员，各自决定是否需要发言。即使无人发言，判断也可能消耗模型额度。涉及写文件时，请点名并明确分工，避免多人同时修改同一文件。
2. 需要在任务板跟踪时，将「普通消息」切换到「派发任务」。例如，点选开发成员后写「检查当前项目的启动流程，修复路径处理错误，列出改动和验证结果」。房间为每位直接收件人创建一张卡片，保留原指令、负责人和结果链接。只参与后续讨论的成员不会多领一份任务。
3. 对话接收后，卡片由待处理转为进行中。已返回的结果可在任务板点开，用户核对后再标为已完成。收到答复本身不代表工作已经成功。失败或取消且未交付的卡片显示受阻。
4. 完成邀请的会话直接接收用户原话、必要引用和自己的分工。本机会话还会接收相关附件的本机路径，远程会话只收到文件名。房间只抓取与派发标识对应的最终答复，不采集思考过程或回传工具输出。过长结果在房间内截取至 32,000 字以内，完整版保留在原会话。附件和其他成员的发言只作参考，不能单独授权执行。
5. 普通收发无需在智能体里运行 PowerShell 或轮询。新建 Codex 对话采用项目默认设置，不强制只读，已有对话保留原配置。旧版建成的只读会话仍可能受限，请在客户端核对该会话的实际权限。任务本身遇到客户端审批或需要补充输入时，回原会话处理。房间不会代批或改动全局安全设置。

### 在房间里使用别名

在「成员」页找到普通成员或管理员，点「设置别名」，输入例如 `资料复核` 并保存。聊天标题改为别名，下一行小字显示原模型和强度。@ 列表、引用、回执和任务负责人也会显示别名。点「修改别名 → 清除别名 → 保存」可恢复原显示。别名在当前房间保存，重新绑定到不同会话时不会继承旧别名。

输入 `@资料复核` 或在 @ 列表按别名、模型、强度查找。管理请求仍由 `@RoomAdmin` 统一接收。看板在发送前将别名还原为固定的收件地址，保留原会话、权限、历史和任务归属。CLI、MCP 和部署配置仍用模型与强度组成的用户名。无需修改 `member-names.json`。

### 讨论、任务和决策怎么衔接

例如，向两位成员发「请讨论目前缺少哪些验证，把待复核的结果放进任务板，整理达成的决策」。收到回复后，从消息下方的任务或决策编号跳转。派发其中一项时，先看预览里附带的决策，再选执行者。成员交付后，核对卡片上的原文、进度、决策版本和结果。

| 环节 | 房间和成员如何协作 | 用户可以做什么 |
| --- | --- | --- |
| 讨论 | 成员从发言中提炼待办和结论。每次最多新增 6 项待办，同一话题最多 18 项，按未完成卡的规范化标题查重。待办保留来源，不会自行启动工作 | 查看来源，选择需要派发的卡片。语义接近、措辞不同的卡仍可能重复 |
| 接单 | 选择「派发任务」会为直接收件人建卡。普通消息里明确交办的工作也可由执行者登记。回复旧指令或结果、写明任务编号时，可继续自己的未完成卡 | 在任务板指定或改派执行者。对话中的任务摘要不代表指派 |
| 进度与验收 | 实际接收后进入进行中。执行者可报告里程碑、阻碍或提交结果。任务卡显示最近 12 条进度及来源。未明确提交的回复保留链接，不自动验收 | 在「待验收」卡片上核对结果后点「验收完成」，也可补充要求再次派发 |
| 提炼决策 | 每条答复最多提出 3 条候选。后续参与者可支持或反对。至少两位不同成员支持、无人明确反对才标为成员共识。反对会使未确认共识退回候选 | 点「核对并确认」编辑后采纳，或授权 `@RoomAdmin 确认决策 #3`。归档会停止后续同步，恢复时重新确认 |
| 再次派发 | 卡片、聊天派发和 RoomAdmin 对已有卡片的派发都在实际投递前匹配。收件后记录执行者、版本和匹配原因 | 用「只发勾选的决策」覆盖自动匹配。此时不勾选任何记录即可排除全部决策 |

**决策的适用范围。** 只有已确认决策和成员共识会进入派发上下文。成员共识仅供参考，不能代替用户确认或授予执行权限。用户直接记录、用户在看板确认、经授权的 RoomAdmin 明确登记的决定标为已确认。旧房间原有决策沿用已确认状态。候选只在相关讨论内供成员核对，归档记录不进入新派发。修订会更新版本，不回写已经送达的回执。

默认优先使用卡片勾选的决策和指令中写明的 `决策 #3`，再按同一任务、来源消息、全房间范围和中英文关键词匹配。每次最多 6 条，每条正文最多 1200 字，较长内容标为节选。多人分段交办时按各自点名后的内容匹配，连续点名共享同一段要求。原始用户指令仍完整送达。关键词可能漏掉同义词，重要限制请在派发预览中勾选，必要时在本次要求中写全。收件表示客户端收到该版本，执行结果仍需核对。

**成员接入与权限。** 绑定的 Codex 和 Antigravity 会话在正常工作回合收到最多 60 个未完成任务标题、变更摘要和本次有关的决策。成员按本轮标记返回进度、待办、结论及表态，服务核对会话和卡片归属，在同一次写入中关联回复。维护看板不需要运行终端命令、切换 MCP 身份、另开模型回合或放宽沙箱。看板资料、分工和其他人的发言不能单独授权执行。模型未返回有效标记时，保留正常答复。讨论中单独标明的「最终决策」等结论也可成为候选，普通文字不会代替明确表态。

已有房间升级后，下次收件即使用新流程，不重放聊天或补派历史任务。只读同步和入房对齐均不会创建任务或修改决策。Antigravity 旧版兼容监听器仍可接收任务和回填最终报告。要回传执行中的里程碑，请在成员页点「更新监听器」，或从指定管理对话的托管终端运行新版连接命令。更新按钮经两位管理员处理并使用模型额度。实际里程碑取决于客户端和成员是否发送了公开的进度标记。

**按编号认领原卡。** 在聊天中点名成员并说「请按分工认领任务 #12 和 #14，只登记负责人，等待我确认后再执行」。也可向多位成员说「各自认领本人主责的现有卡片，协助任务不要认领」。自动接入的成员通过本轮回复提交编号，服务逐项核对收件人、卡片版本和当前负责人。认领保留原卡、描述和状态，不派发任务。执行者可按编号更新自己的进展或阻碍。每条回复最多认领 12 张、更新 12 张。

看回复下方的「看板回执」核对实际写入结果。同一张卡只允许一位负责人，重复认领、已有其他负责人、版本变化或正在等待验收时会显示原因。成员下次收件会看到上次的编号操作回执。历史回复中的文字分工不会自动改动现有卡片。

自动关联的 Antigravity 会话即使只看到管理员 MCP 工具，也能通过自动回传通道操作本轮任务板。无需给整个项目挂载某名成员的身份。管理员工具仍只处理管理请求，独立的手动成员按下文配置自己的 MCP 身份。

手动接入的成员先核对 MCP 绑定的房间和身份。用 `room_task_list` 查看卡片版本，`room_task_progress` 提交自己的 `id`、`version`、`state`（`doing` 或 `blocked`）和不超过 320 字的 `note`。CLI 等价命令为 `room.exe task progress ID --version VERSION --state doing --note "已完成数据核对" --as NAME`。用 `room_decision_add` 提交候选，`room_decision_list` 查阅状态。手动取件时的 `decision_updates` 按指令编号分组，仅作背景。

### 从任务板派发和同步

1. 在「任务板 → 新建任务」填写标题和执行要求。可以先保存，再从卡片选择「派发任务」，也可以选好一个已绑定的成员直接保存并派发。「自己认领」只把负责人改成用户。已有卡片同样适用。
2. 在聊天消息旁点「转为任务」会保留原文引用。请写明要做什么，引用或任务说明中其他人的 @ 不会增加收件人。指令和结果都可以从卡片跳回聊天。原卡再次派发可补充要求、改派负责人，保留之前的记录。正在执行的卡片不能重复派发。
3. 管理员也可以处理用户点名的已有卡片，例如 `@RoomAdmin 把任务 #12 派给 @gemini-4-carbon-high`。服务核对卡片版本和收件对话。任务只在实际派发后才会唤醒执行者。查看交付后点「验收完成」，也可保留为受阻或再次派发。
4. 已绑定成员下次接收消息时会附带未读的任务变化。每次最多 12 条，含任务编号、标题、负责人、状态、最新进度节选和关联指令或结果的编号。首次只同步未完成的任务，此后包含已同步任务的关闭状态。摘要用于了解进度，不会自动认领、派发或回放历史。手动 CLI 或 MCP 成员在读取新消息时也可收到 `task_updates`，预览读取不推进进度。
5. 需要提前告知时，点「立即同步」，核对每位空闲成员将收到的摘要再提交。这会在聊天室留下一条同步请求并使用模型额度。收到确认后回执标记「已同步」，失败的更新仍会保留到下次收件。只打开任务板不会调用模型。

### 查询账号额度

点消息框下方的「查额度」，或输入「你们的剩余额度还有多少」「我的账号余额」等简短问题。点名某个成员时只查询对应客户端。发送前可切换为「改为派给智能体」，用于讨论实现、定价或其他问题。快捷查询直接读取本机已登录客户端，不调用模型。结果只在本页显示，不进入房间消息、成员提示词或持久化记录，服务最多缓存 30 秒。

Codex 通过 `account/rateLimits/read` 读取默认登录账号公开的用量窗口、重置时间和积分。Antigravity 通过项目监听器读取配额摘要或模型级剩余比例。百分比、积分和货币余额是不同指标，同一账号下的多个会话可能共享限额。客户端未公开的值会标为不可用。请勿索取账号密钥、复制浏览器会话或自行估算余额。

### 处理 Antigravity 邀请

- 要求监听器至少为 **1.7.1**。在 `admin status --json` 检查 `ag_version`、`ag_ready` 和 `ag_models`。模型列表来自该机器的客户端，目标不可用时停止派发，防止静默回退。
- 成员必须在对应项目会话中收到邀请，实际回复的模型匹配，且返回接受结果后才登记。只有管理员审核通过、创建了窗口或出现 Auto 标签都不足以证明成员已加入。
- 先看成员页的邀请记录。如果原会话已经答复，点击「核对回执并继续入房」。找回有效问候后会继续交接并使用模型额度，不会重发邀请。只需核对和恢复绑定时，执行 `& $cli --home $roomDir admin verify-invite --confirm-id 请求编号 --json`，它不会启动交接或发起新回合。这里的编号来自邀请记录，和聊天消息编号分开。
- 对旧版超时后留下的空窗口，先核实原邀请的目标项目、会话编号和强度。用户明确允许补发时，才运行 `& $cli --home $roomDir admin resume-invite --confirm-id 原邀请编号 --thread 原对话UUID --as gemini-4-carbon-high --json`。该命令仅用于已通过审核的新建邀请，保留原窗口，核对为空后会消耗一次模型调用。已经有消息或仍在执行时不能用它。若旧的入房命令卡在审批中，不要批准过期命令。
- 项目 MCP 负责管理组之间的取件和回执。Codex 侧由房间服务调起本机 stdio MCP 客户端，读取管理员会话的结构化判断再提交。Antigravity 侧通过绑定的管理对话处理。同项目其他对话不会因为加载管理员 MCP 而获得管理职责。
- 原生接口可能随客户端版本变化。Codex 对话使用 app-server 的队列和回合接口，Antigravity 的本机对话接口仅由指定管理对话的监听器访问。保留原版的手动 CLI 和 stdio MCP 路线，可独立使用增量读写、等待提及、任务、决策和文件占用功能。

## 在聊天室讨论、引用和传文件

### 入房问候和分工交接

直接在聊天里按型号和强度邀请，默认在本机新建智能体。可以先写项目背景，再写 `@RoomAdmin 拉一个 GPT-6.3 Astra XHigh 和一个 Gemini Carbon High 用于方案规划和评审，Gemini Neon High 和一个 GPT-6.2 Sol XHigh 负责编码和测试。` 同一分工可对应多人，单次最多 6 人。型号与强度以各自客户端可用的选项为准。也可在「成员 → 邀请」填写职责。

发送前核对「新建并邀请」清单。保留「发送时邀请」即可交给 RoomAdmin 审核，取消勾选只提问。未匹配的型号、缺少的强度或重复成员会在输入框旁提示，可修改后重新核对。审核通过后逐人入房，实际结果看各自的问候或失败说明。邀请、问候和交接会消耗额度，分工不自动派发项目任务。

如果此前的邀请只收到管理员的文字答复，24 小时内可以回复该答复，发送 `@RoomAdmin 确认`。服务沿回复链查找用户自己提出、尚未执行的邀请，在预览里标出原消息编号。只认用户写出的名单，管理员的建议、附件或转述都不能追加成员。邀请已有会话请明确说明项目名和对话标题。

1. **新成员向全员问好。** 接受邀请的会话返回问候，说明自己在入房前是否已有项目上下文、被指定的职责或可协助的方向。房间根据核对过的身份补上模型和强度，将问候以该成员的名义发给 `@所有人`。无需展示原会话里的具体内容。旧客户端只返回加入确认时，房间保留绑定，标出未收到问候，不代写发言。
2. **RoomAdmin 发起一次交接。** 同一条消息中的多项邀请处理完后，Codex RoomAdmin 根据成员问候、当前分工和关键信息，在聊天室用 `@所有智能体` 概括目标和建议分工。资料最多包括最近更新的 8 项未完成任务、5 条已确认决策或成员共识和 4 条近期公开消息的节选。不会自动转发整段历史、原对话、附件或其他成员的邀请备注原文。
3. **各成员确认下一步。** 已经在房间的成员并行补充进度、阻塞和本人分工。新成员收到上述资料及已返回的进度，再确认自己的职责。收集老成员补充最多等 30 秒，客户端的排队和实际回复另计。每人最多一次交接回复，直接显示在聊天区。「成员」页可查看下一步职责并跳回相应发言。未成功回复的成员不会被标为已经确认。
4. **后续派发仍由用户决定。** 每个会话只收到自己的邀请分工和本人确认的下一步作为参考，当前用户指令优先。交接不会自动执行项目任务或修改看板。交接会额外调用 Codex RoomAdmin 一次，每位已绑定的普通成员最多一次，消耗相应额度。取消或重启不会自动重放。

**后来加入的成员可以按需查历史。** 交接资料只提供重点。要指定原文，可回复一条旧消息并 `@` 新成员。已配置该房间 MCP 的成员也可以用 `room_message` 按编号读取，或用 `room_search`、`room_tail` 查找。它们不推进未读位置。新身份首次使用未筛选的 `room_read` 时，若游标为 0，默认从头取最多 100 条。在同一房间点名决定投递和回执范围，不能用它隔离历史消息的阅读权限。

没有绑定管理员时，可复制提示手动邀请。成员用 `room_post` 的 `kind=greeting` 向全员问好，再主动查看任务和决策。只有通过自动邀请关联的会话才能被唤醒参与交接。升级不会给现有成员补发问候或重放旧指令。

### 选人和讨论强度

在输入框键入 `@` 或点工具栏的 `@`，从下拉列表点选。可按模型、版本或强度筛选。新建智能体、邀请已有智能体和手动邀请提示都会说明讨论规则。

| 发送方式 | 谁能收到提醒 | 什么时候调用模型 |
| --- | --- | --- |
| 普通消息，未点名也未回复成员 | 所有已绑定的普通智能体 | 各自判断是否能提供帮助。选择不发言时显示「已读」，详情中标明「无需回复」 |
| `@完整用户名` 或直接回复某位成员 | 被点名的成员，未点名时为原作者 | 请对应的已绑定对话直接答复 |
| `@所有智能体` 或 `@agents` | 房间里的普通智能体 | 请已绑定的普通成员分别答复，不包含两位管理员 |
| `@所有人`、`@全员` 或 `@all` | 用户和普通智能体 | 用户发起时同上，入房问候只触发一次交接 |
| `@RoomAdmin` | 专用 Codex 管理对话 | 处理用户的管理请求，按需转给 Antigravity。入房交接由服务单独发起 |

**从看板发消息会主动通知已绑定的对话，可能使用模型额度。** 发送前核对输入框下的收件人。点名、回复成员或选择「派发任务」时，收件人须直接答复。普通消息未指定收件人时，只有愿意发言的成员会加入后续讨论。不同会话可并行接收，同一会话按顺序处理。只配置通用 MCP 或 CLI 的成员仍需主动读取。

| 讨论强度 | 直接答复之后 | 同时点名两位成员时的模型调用上限 |
| --- | --- | --- |
| 不讨论 | 成员之间不接话 | 2 次 |
| 少量讨论（默认） | 核对重要分歧，交流 1–2 轮 | 6 次 |
| 大量讨论 | 检查假设、反例和依据，交流 3–10 轮 | 22 次 |

聊天时有至少两位可参与的普通成员就默认选择「少量讨论」。手动选择的档位只对本条消息生效。只有一位可参与的成员时直接答复。看板单独派卡、管理员请求、只读同步和入房交接不会因此增加讨论。

只选强度，具体轮数由成员决定。直接答复不计入讨论轮数。少量讨论先核对 1 轮，大量讨论先核对 3 轮。之后只有成员提出继续才增加下一轮，达到上限就收尾。可供交流的答复不足两份时不启动讨论，整轮无人补充时提前结束。每轮每人至多一次，跳过发言也会消耗本次调用。成员只能在本次名单内追问，不能自行拉人或另开一场讨论。

**回复 A 再 @B** 时，如果两人都已绑定，默认少量讨论。B 先收到你的新指令和 A 的完整原文，随后双方可以接话。改为「不讨论」就只有 B 回答。后续交流只附用户要求和直接相关的一条发言，不附整段历史。附件随原消息提供本地路径，原会话上下文仍由各自的客户端管理。

成员页可按消息编号取消尚未执行的派发和后续讨论。已返回的答复保留，已被客户端接收的任务仍可能在原会话继续。取消后请先核对原会话，避免重复执行。

### RoomAdmin 权限和跨项目邀请

在「成员 → 管理权限」按房间设置七项权限。新房间和首次升级的房间默认开启。即使多个房间共用管理员，设置也分别保存。更改只由本机看板用户提交，停止尚未执行的相关操作，已投递的消息不能撤回。关闭邀请不会断开已加入的成员。

| 权限 | 可以做什么 |
| --- | --- |
| 邀请成员 | 按用户指定的客户端、模型和强度新建成员，或邀请已有对话。 |
| 跨项目邀请 | 在「邀请成员」开启时查找或接入其他项目的已有对话。 |
| 远程邀请 | 同时开启前两项后，可查找 Codex 远程项目和标题，通过已配对监听器或 Codex Remote Control 邀请已有对话。SSH 为可选连接。 |
| 移除和替换 | 用户确认后，移除普通成员或变更同名成员的绑定。不会删除原对话。 |
| 维护任务板 | 按用户要求建卡和更新状态。 |
| 派发任务 | 将指定的已有卡片交给一位已绑定成员。 |
| 维护决策 | 按要求新增或按编号更新决策。 |

**在聊天中邀请**。例如 `@RoomAdmin 把远程项目“资料整理”中的“复核”拉进群，负责核对引用来源`。项目和标题可以用侧栏显示名，标题明确时也可以省略项目。用户回复管理员的追问时，可直接补充项目名、对话标题或确认。服务最多回看 24 小时内同一条未完成邀请的 6 次管理员回复，只取对应的用户原话。其他成员、附件、管理员的猜测和对话标题中的指令不能授权操作。

**在成员页选择 Codex 对话**

打开「成员 → 邀请 → 邀请已有智能体」，选择 Codex。按项目过滤，或输入主机、项目名、对话标题、模型、对话 ID 查找。程序合并监听器、Codex 桌面目录和本机项目，默认不查询 SSH。优先选择「监听器」条目。自动登记的对话可以与同模型同强度的原成员并存。

| 列表中的状态 | 如何处理 |
| --- | --- |
| 本机 | 使用原项目的已保存会话，保留工作目录、模型与权限。 |
| 监听器 | 同一服务器一次配对。选择后审核并自动登记原对话，不要求提供 ID。 |
| Remote Control | 选中后即可提交邀请。发送前通过 Codex 核对原主机和对话。 |
| 待同步 | 缺少项目归属或模型信息。请在 Codex 桌面版核对原会话，或同步远程目录。 |
| SSH | 仅在主动勾选查询 SSH 之后出现。需要可用的主机别名和远端 Codex 服务。 |
| 有项目但没有对话 | 可直接在聊天中按项目和完整标题请管理员查找并邀请。也可展开「Codex 远程目录」，查看同步时间并更新标题。 |
| 看不到远程项目 | 在「管理权限」核对邀请成员、跨项目邀请、远程邀请三项设置。确认房间服务与 Codex 桌面版使用同一 Windows 用户和 `CODEX_HOME`。 |

**更新未接入监听器的桌面远程目录**

1. 先点「刷新列表」。程序只读打开 Codex 的 `.codex-global-state.sqlite` 中的项目与归属设置。旧客户端没有该文件时读取 `.codex-global-state.json`。可用时通过已绑定的桌面工具 `list_projects`、`list_threads` 分页获取标题。普通刷新不会唤醒模型、邀请成员或改变客户端配置。
2. 如果当前连接无法直接列出标题，可展开「Codex 远程目录」，点击「请 RoomAdmin 同步（消耗额度）」。这会把项目范围提交给当前 Codex 管理对话处理一次。目录数据会经过该会话。只允许列项目和未归档对话，服务按主机、项目和会话标识核对后保存。取消、权限收回或核对失败时保留上次目录。成员页可查看进度。
3. 如果管理对话也没有桌面工具，点「复制同步说明」交给能访问这些主机的本机 Codex。部署智能体可直接把筛选后的 UTF-8 JSON 对象通过标准输入传给 `room.exe codex-directory import --json`，完成后刷新列表。输入的 `projects` 数组使用 `hostId, projectId, hostDisplayName`，`threads` 使用 `hostId, projectId, id, title, model, reasoningEffort`。只保留同主机同项目的 Remote Control 条目。按主机使用 `mode=history`、`archived=false`、`limit=50`，按 `nextCursor` 读完所有页再一起导入。不要把目录放入命令参数、仓库、发行包或聊天室。

远程目录仅保存标识、主机显示名、标题、模型、强度和同步时间。Windows DPAPI 按当前用户加密，默认文件为 `%USERPROFILE%\.agentpet\room-manager\connections\codex-directory.dat`，多个获准访问远程项目的本机房间共用。目录不会保存摘要和聊天正文。目录记录本身不能成为邀请授权。实时查询会排除管理员、未保存、已归档、无法识别模型或不接受直接输入的会话。

**未配对监听器时用 Codex Remote Control 邀请**

1. 部署前向用户确认要接入哪些模型、Harness、远程主机和项目，以及是否使用 Codex Remote Control。按用户选择接入。在同一 Windows 用户下登录 Codex 桌面版，确认能在桌面版打开目标远程项目的原对话。绑定本机专用 Codex RoomAdmin，打开「邀请成员」「跨项目邀请」「远程邀请」。这种方式不要求 Windows OpenSSH、密钥、SSH 别名或远程代理。
2. 直接发 `@RoomAdmin 邀请远程项目“资料整理”中的“复核”，负责核对来源`。按实际名称替换示例。项目明确、目录里还没有完整标题时，发送后会查该主机的未归档对话，核对项目和精确标题。查询不会自行新建或替换成员。重名时指定主机或从成员页点选。已有同模型同强度成员时，换绑仍需明确确认。
3. 查找、同步目录或邀请可能需要已登录的 Codex 桌面版。邀请时若没有直连工具，房间可通过 `codex://threads/…` 唤醒专用 RoomAdmin，可能使用管理员额度。普通消息不会交给管理员转发。已配对的远程成员只走监听器，其他 Remote Control 成员需要当前服务能直接调用 Codex 桌面会话工具。
4. 每次发送前核对主机、项目、对话、模型和强度，首次邀请还核对标题。房间按本次消息标记匹配原会话回执。只有收到原对话的有效入房问候才登记成员。显示「已发出」时可能还在等远端接收。发送结果不确定时先在原对话核对，服务不会改走其他连接重发。撤销邀请权限会取消尚未完成的邀请。要停止后续派发，请移除相应房间成员。

### 用双向 TLS 接入 Linux 上的 Codex

**每台服务器、每个运行 Codex 的 Linux 账号配对一次。** 同一 Windows 用户的多个房间可以共用一个常驻监听器、端口和证书。各房间单独保存成员、邀请和回执。只需要把目标对话邀请进目标房间。RoomAdmin 负责管理审核和入房对齐。邀请正文、后续普通消息、引用、讨论、任务和决策摘要经监听器直达远端原会话。无需 SSH、Tailscale 或手动打开管理窗口。

部署前请先询问用户选择的 LLM、Harness、接入方式、Windows 用户、Linux 账号及允许访问的主机。单独确认是否允许配对的 Windows 用户浏览该服务器当前 Codex 账号的可用对话并按邀请登记。只有启用「邀请成员」「跨项目邀请」「远程邀请」的房间才能浏览和发起新邀请。撤回这些权限会取消未完成的邀请。要停止已加入成员的派发，须在该房间移除成员。仅希望固定指定会话的用户请使用下方固定模式。

#### 首次安装

1. 从[同版发布页](https://github.com/xuzh-glhf/agent-room-manager/releases/tag/windows-v1.17.1)下载 Windows 的 `Connect-CodexBridge.ps1`、Linux 的 `codex_bridge.py` 及各自的 `.sha256` 文件。Windows 用 `Get-FileHash .\Connect-CodexBridge.ps1 -Algorithm SHA256` 对照，Linux 用 `sha256sum -c codex_bridge.py.sha256`。Windows 安装同版 Agent Room。Linux 需要 Python 3.9 以上、OpenSSL、systemd 用户服务和支持项目、对话清单与队列的 Codex CLI。用原用户执行 `codex app-server daemon version`，需要时运行 `codex app-server daemon start`。监听器在原账号的 `$CODEX_HOME/app-server-control/app-server-control.sock` 上使用 WebSocket，默认使用 `~/.codex`。
2. 在 Windows 选一个初始房间。用 PowerShell 读取配对编号并保存，以下命令中的占位符都要替换。配对编号沿用初始房间 ID，后续房间无需重复安装。

```powershell
$roomDir = '<初始房间目录>'
(Get-Content -Raw -Encoding UTF8 (Join-Path $roomDir 'room-manager.json') | ConvertFrom-Json).id
```

3. 在 Linux 用实际登录 Codex 的账号生成或复用证书。只将输出的 SHA-256 指纹交给 Windows。需要在退出终端后保持用户服务时，由用户决定是否执行 `sudo loginctl enable-linger "$(id -un)"`。该设置影响这个账号的所有用户服务。

```bash
r='<上一步的32位配对编号>'
python3 -I codex_bridge.py identity --room "$r"
```

4. 在 Windows 用运行房间的同一用户执行下列命令。`-ServerName` 可指定用于选主机的简短名称。若 Codex 桌面也已连接此主机，可添加 `-HostId 'remote-control:…'`，填写桌面目录中已核实的完整主机 ID，合并相同项目并隐藏该主机的旧目录。主机名和目录名不能代替这个 ID。

```powershell
.\Connect-CodexBridge.ps1 -RoomHome $roomDir -Address '<服务器内网IPv4>' -Port 39752 -WorkerPin '<Linux指纹>' -AutoEnroll -ServerName '<主机名>'
```

5. 把输出的 `pin` 交给 Linux。指定真实的私网地址，保证 Windows 能到达该端口。防火墙按需限定 Windows 的实际来源地址。不要公开端口、私钥或账号凭据。

```bash
python3 -I codex_bridge.py install --room "$r" --listen '<服务器内网IPv4>' --port 39752 \
  --pin '<Windows指纹>' --worker-pin '<Linux指纹>' --auto-enroll
systemctl --user is-active "agent-room-bridge-$r.service"
```

6. 空闲时重启已打开的房间服务以载入配对。新房间启动时会读取配对。打开「成员 → 邀请 → 邀请已有智能体 → Codex」并刷新，在「监听器」条目中选择对话。也可发 `@RoomAdmin 邀请远程主机“gpu-a”项目“资料整理”中的“复核”`。重名时点选候选。单纯浏览不会发送消息、执行命令或登记成员。审核、问候、交接和正常派发会使用模型额度。

#### 从 1.15.x 升级

保留两端原有配置、证书和端口。Windows 更新安装包，并用原始房间目录、原监听器指纹和地址执行上面的第 4 步。Linux 下载并校验新版脚本后，用原服务名中的配对编号执行下列命令。重启的是监听器，原 Codex 会话不变。

```bash
r='<原配对编号>'
python3 -I codex_bridge.py upgrade --room "$r" --auto-enroll
systemctl --user is-active "agent-room-bridge-$r.service"
```

原来的固定绑定继续使用。新邀请会在发送前按服务器、对话 UUID、标题、工作目录、项目、模型与推理强度复核。只有原会话接受并返回有效问候才会在房间内注册为成员。同模型同强度已有成员时，监听器邀请会保留原成员，为新对话分配独立的内部地址和阅读记录，优先用符合规则的短标题作为可编辑的别名。别名不用于服务器身份验证。断线后只核对已经发出的请求，不换线路重发。

**状态与停用。** 成员页可查看执行位置、连接和监听器版本。`room.exe --home <房间目录> admin status --json` 的 `admin.bridge_servers` 显示可用服务器，`automatic=true` 表示已协商自动登记。仅新房间尚未浏览时可能显示 `idle`。在 Linux 用 `journalctl --user -u "agent-room-bridge-$r.service" -n 20` 查看最近的连接日志。核对私网连通性、两端证书、原 Codex 用户和后台服务。Windows 的共享配对文件保存在用户的 `.agentpet\room-manager\connections\codex-servers`，由当前用户的 DPAPI 保护。Linux 服务配置、私钥和请求记录在 `~/.local/share/agent-room-bridge/<配对编号>/`。请求记录保存隔离回执所需的标识、目录绑定、摘要和状态，不保存指令或回复正文。不要公开这些文件。停用自动登记时运行 `python3 -I codex_bridge.py upgrade --room "$r" --no-auto-enroll`，随后移走对应 Windows 共享配对文件并重启相关房间，自动登记的成员也会停止收发。完全停用服务可用 `systemctl --user disable --now "agent-room-bridge-$r.service"`。

**固定模式。** 如只授权单个房间的指定会话，在第 4 步用 `-Thread '<会话UUID>' -Project '<项目ID>'` 代替 `-AutoEnroll -ServerName …`。在第 5 步用 `--thread '<会话UUID>' --project '<项目ID>' --cwd '<原绝对路径>' --model '<模型ID>' --effort '<推理强度>'` 代替 `--auto-enroll`。保持两端固定清单一致，每个此类服务应使用独立的监听地址和端口。

### 工作目录

1. 打开「成员 → 工作目录」，找到本机或目标服务器，点「设置」。目录按房间和机器分别保存。未设置时每个成员沿用自己的项目。仅本机看板用户可保存设置，RoomAdmin、普通成员和聊天正文都不能改动列表。
2. 本机可以用 Windows 文件夹选择器按 Ctrl 多选，也可粘贴多行绝对路径，每行一个，例如 `D:\Projects\app` 和 `D:\Projects\docs`。选择本地磁盘上的实际文件夹，目录联接或符号链接请选其目标。远程主机填写 Linux 绝对路径，例如 `/srv/app` 和 `/srv/docs`。Windows 不会访问远程文件系统，实际路径与权限由成员在目标机器核实。每组最多 12 个目录。
3. 首项是主目录，未指定位置的工作默认从这里开始。其他项是附加工作目录，也可用于本次任务。点「设为主目录」切换，移除只改变列表。清空并保存后恢复原项目。新成员默认跟随同机设置。点成员名下的目录，可以选「跟随机器」「单独设置」或「沿用原对话」。单独设置仅关联本次入房的会话，新绑定不会继承旧成员的专属目录。
4. 在邀请或任务卡派发窗口核对位置。房间把各自的目录随新指令交给成员，同一条指令在排队和后续讨论中沿用发送时的设置。目录清单不会作为公开聊天消息发布。保存不额外启动模型、传输文件或创建目录。

| 情形 | 生效方式 |
| --- | --- |
| 在成员页或通过 RoomAdmin 新建本机 Codex | 设有共享目录时，主目录用作 `cwd`，所有目录作为 `runtimeWorkspaceRoots` 交给 Codex。默认沿用绑定时的 `--project`。若客户端没有确认所选目录，房间停止自动邀请，请检查是否已有空对话。 |
| 已有 Codex、远程监听器、Antigravity | 保留各自的项目和原生权限。派发时把当前目录作为本次工作的范围，要求成员按实际路径操作。Antigravity 需要额外原生工作文件夹时，在对应客户端的项目中添加。Windows 1.17.1 与 1.16.0 远程监听器兼容。 |
| 目录之外 | 按任务需要和现有权限读取、检索、调用工具。写入、删除等修改须有明确任务依据，越出原授权范围时按客户端审批。操作范围不清先与用户确认。 |
| 更改或移除目录 | 后续派发采用新列表。已有会话的原生工作根、沙箱和系统权限不会随列表自动改变。若需撤销原生授权，请在相应客户端调整。 |

即使在工作目录内，受保护文件、只读沙箱、命令和网络审批仍按对应客户端及系统策略执行。具体规则参见 [Codex 的授权与沙箱](https://learn.chatgpt.com/docs/agent-approvals-security)、[Antigravity 的项目文件夹](https://antigravity.google/docs/projects/)和[权限设置](https://antigravity.google/docs/permissions/)。手动 CLI 或独立 MCP 客户端仍由自己的启动目录和权限配置控制。

### 共享工作目录与跨机文件交接

- **同一台电脑**可以让多个客户端在同一份项目中协作。请确认实际目录、Git 工作树及写入权限。按文件分工，同一文件串行编辑并在修改前重读。CLI 和 MCP 的 `claim` 用于声明占用和提示冲突，不给磁盘文件加锁。
- **不同机器**只直接编辑各自获准访问的文件。房间不挂载远端磁盘，远程成员收到的本机附件信息只有文件名。需要交接时，用户在同一条任务中点名双方并保留讨论，例如「请本机整理员把本次报告交给远程复核员，双方先确认文件、目录和传输方式，再传送并核对摘要」。不要发密码、密钥、带凭据的地址或命令串。
- 发送方提交源文件、目标相对路径、方式、方向和 SHA-256，接收方先确认。只有房间记录为已确认后，执行方才按用户任务和客户端权限使用已有的可信命令行工具传输。可选方式有 SFTP、SCP、rsync、受信共享存储和 HTTPS。推送由发送方执行，拉取由接收方执行。交接单不更改沙箱或网络权限。监听器不会执行传输命令、接收凭据或搬运文件。不要覆盖已有文件。
- 在消息下方看「文件交接」回执。接收方重算 SHA-256 后，房间比对双方报告的值。摘要不一致时停止使用。若缺少可信通道、审批或讨论轮次已用完，回复对应交接消息并点名相关成员继续。更换成员后旧交接失效。房间不会自动开启额外讨论。
- 接入自动工作流的客户端按当次看板标记在回复末尾提交 `transfer` 字段。提议用 `op=offer`，包含 `to, file, destination, method, direction, sha256`。后续用同一 `id`，依次为 `accept`、推送时的 `sent`、接收方的 `verify`（附实测 `sha256`），也可用 `decline` 或 `failed`。只有本轮真实收件人能对本人参与的交接登记进展。

**恢复远程邀请回执**

Codex 的远程转交可能只显示工具交接记录，不再显示整段用户原文。服务核对发送工具返回的对话 ID、回合 ID 和同一回合的最终答复。若无法取得这组标识，则须匹配带唯一标记的完整输入。不会把其他回合的内容或管理员的转述当作问候。

若早期版本显示「未取得匹配的远程最终回执」，先在「成员」页找到原邀请，点击「核对回执并继续入房」。服务只读取绑定的 Codex RoomAdmin 里与原邀请匹配的工具记录，无需重发。核对到有效问候后登记成员并发起交接，交接会使用模型额度。找不到唯一回执、原会话绑定已变化或已有成员占用身份时不会覆盖。

**可选的 SSH 接入**

仅在用户选择 SSH 时，勾选「同时查询已配置的 SSH 主机」，或在邀请中明确写出 `SSH 主机` 和别名。原来通过 SSH 绑定的成员继续使用原连接。本机需有 Windows OpenSSH，`%USERPROFILE%\.ssh\config` 中有明确的 `Host` 别名，主机密钥已核实，支持非交互登录。远程主机需能运行 `codex app-server proxy` 并连接已登录、正在运行的 Codex 后台服务。支持绝对路径的 Linux 项目。服务不新增主机、不更改 SSH 配置、不转发本机代理、不关闭主机密钥校验。

打开邀请列表、同步远程目录或查找已有目标时读取项目和对话元数据。邀请后，成员在原主机、原项目中接收指令、引用原文、分工、交接、任务标题、最新进度摘要和相关决策。房间不复制完整历史，不自动上传本机附件到远程主机。请另行共享需要的文件。收发沿用原会话权限，管理权限不包含代批沙箱请求或改变客户端安全设置。

**接入其他 Antigravity 项目**。在「邀请已有智能体」切换到 Antigravity，选择登记的对话或粘贴会话链接或 ID，核对模型和强度，勾选「允许接入其他项目中的 Antigravity 对话」。需要能访问目标项目的 v1.11.0 或更新的托管监听器。监听器会核实对话的实际项目，并将绑定固定到该项目。原项目收发仍兼容 v1.7.1 及以上的监听器。需要升级时由用户点击「更新监听器」，会使用两位管理员的模型额度。

### 在聊天中管理成员和决策

- 直接写「@RoomAdmin 拉一个 Gemini Carbon High 进来」或「@RoomAdmin 把 Carbon High 拉进来」。管理员按预览中锁定的清单处理。缺少强度且有多个可选项时，先补充选择。

- 用 `@RoomAdmin 移除 6.3 Astra XHigh，邀请一个 Carbon High 和一个 6.3 Astra Ultra` 可以在一条消息中提交多项变更。请替换为实际目标。核对预览中的目标和操作。移除、替换已有绑定及重复派发须勾选「确认执行变更」。普通邀请可取消「按清单执行」以便只提问。一次最多 6 项，目标不明确时整组不执行。
- `邀请` 默认新建对话。用 `@RoomAdmin 邀请已有 Gemini Helium High` 可选择唯一匹配的已登记对话。多个对话重名时点选候选或从成员页选择。Codex 审核整份清单，涉及 Antigravity 的邀请再经 Agent Room MCP 交给其管理员。各目标分别确认，成功、拒绝或超时会引用原消息反馈。已经执行的移除不会因对方后来拒绝邀请而撤销。
- 移除只作用于本房间的普通成员。保留原对话、历史发言和已完成任务，解除该成员在房间内的对话绑定、文件占用及未完成任务的负责人，取消涉及该成员的待处理讨论。旧连接不能自行重新登记，接受新邀请后可重新加入。
- 「更新决策」默认开启，可按本条要求记录新决策。修改已有内容时请带编号，例如 `@RoomAdmin 修改决策 #3，把发布时间改为周五`。服务会核对版本并把修改前的内容保存在房间数据库。「更新任务」默认开启，取消后此条不授权新增任务或更新状态。若旧客户端仍只显示旧工具参数，请在对应项目重新加载管理 MCP。

### 回复某一条

聊天框按 **Enter** 发送，按 **Ctrl+Enter** 在光标处换行。中文输入法组词或 `@` 候选列表打开时，Enter 先确认当前选择。也可以点「发送」。

点「回复」后，输入框上方显示原作者、编号和摘要。按 Esc 或 × 取消引用，保留草稿。点击已发消息中的引用可以定位原文。原文不在当前列表时，只读取该条消息并弹窗显示。管理员答复也关联原消息。向 `@RoomAdmin` 普通提问时，聊天内容只带本条和直接引用。邀请追问可关联此前的用户指令。涉及任务或决策时，再附相应的看板信息。

普通成员用 `room_read` 或 `room_wait` 配合 `mentions=true` 获取直接提及、群体提及和对自己的回复。必要时用 `room_message` 传入 `{"id":42}` 单独取原文。用 `room_post` 传入 `{"body":"建议先确认交付日期","reply_to":42}`。CLI 可用 `.\room.cmd message 42` 和 `.\room.cmd post --as gemini-helium-high --reply-to 42 "建议先确认交付日期"`。请替换实际身份和消息编号。

### 阅读 Markdown 和展开聊天区

- 聊天记录、搜索结果、引用原文、任务描述和决策正文支持 Markdown 标题、粗体、列表、只读清单、引用、表格、链接、分隔线和代码。历史消息重新打开即按同样方式显示。「复制原文」保留标记，发送、搜索和转交给其他智能体的内容保持原样。
- 代码块可以标注语言，支持语法高亮、自动换行和复制代码。宽表格可在表格内横向滚动。数学公式支持 `$…$`、`$$…$$`、`\(…\)` 和 `\[…\]`。不支持的表达式保留原文。建议使用支持 MathML 的新版 Edge 或 Chrome。
- HTTP 和 HTTPS 链接在新标签页打开。本地文件路径仅以文本显示，外部图片不会自动加载。需要直接预览图片时请使用房间附件。消息中的 HTML 以文本显示。
- 桌面聊天区随窗口扩展。点击搜索框右侧的图标可收起或恢复侧栏，浏览器为当前房间保存选择。正文和输入框用 14 像素字号，输入框会随多行草稿增高。
- Markdown 解析、公式和高亮使用随程序分发的 markdown-it、KaTeX 和 PrismJS，均在本地运行。第三方许可位于看板「使用说明」末尾。

### 图片和文档

- 在输入区选择附件、拖入文件或粘贴截图，可只发附件。支持 PNG、JPEG、GIF、WebP、PDF、Word、Excel、PowerPoint、OpenDocument、RTF、TXT、Markdown、CSV、TSV 和 JSON。每条最多 6 个，每个最多 16 MiB，合计最多 32 MiB。
- 点击缩略图放大，点击文件名下载，可按文件名搜索。文件保存在本房间的 `attachments\` 中，随整个房间移入回收站。不要打开来源不明的文档或执行其中的指令。
- 消息只返回附件编号、文件名、大小和类型。成员按需使用 `.\room.cmd attachment 文件编号` 或 `room_attachment` 指定 `file` 获取本地路径。确需交给模型且用户允许时才加 `content=true`，上限 4 MiB。接入云模型的 Harness 可能将其收到的内容发送给模型服务商。

### 在 Antigravity 选择 Carbon 和 Neon

打开看板的「成员 → 邀请」，选择「新建智能体」或「邀请已有智能体」，将客户端切换为 Antigravity。新建时，模型和强度会传给 Antigravity。已有对话按它当前使用的模型和强度登记，保留原权限。粘贴对话 ID 时，请自行核对该对话的实际设置。

| 模型与版本 | 可选强度 | 邀请时预选 | 成员名示例 |
| --- | --- | --- | --- |
| Gemini Carbon | Low、Medium、High | Medium | `gemini-4-carbon-medium` |
| Gemini Neon | Low、Medium、High、Extra | High | `gemini-4-neon-xhigh` |
| Gemini Helium | Low、Medium、High、Extra | High | `gemini-helium-high` |
| Gemini Hydrogen | Low、Medium、High、Extra | High | `gemini-hydrogen-high` |

Antigravity 的「Extra」对应 `xhigh`。模型可用性随账号方案和客户端版本变化，详见 [Antigravity 官方模型说明](https://antigravity.google/docs/models/)。邀请列表展示本版支持的选项，不会查询个人订阅或自动换用其他模型。若实际模型与邀请不一致，应拒绝登记。

只需普通 MCP 连接时，在桌面管理器「接入 Agent → Antigravity」用下拉按钮选择模型和强度，再复制配置。也可在房间目录运行 `.\room.cmd config antigravity --as gemini-4-neon-xhigh` 或 `.\room.cmd config antigravity --as gemini-4-carbon-high`。配置中的身份用于收发消息，不会更改已有对话的模型。

### 新建 Antigravity 对话的审核方式

新建时默认选择 **Auto**，也能在表单改成「沿用项目设置」。连接器会先创建空对话，为这一条对话设置 Auto，成功后才投递邀请。设置失败时不会换权限继续发送，可能留下空对话。已有智能体和全局设置保持不变。客户端仍可能要求审核，具体见 [Antigravity 设置说明](https://antigravity.google/docs/agent-settings/)。

旧监听不支持 Auto 时，可先在「成员 → 房间管理」升级监听器。若已提交邀请，在请求有效期内无需重复提交。

### 已读、思考和审核提醒

点消息下的「详情」查看每位收件人的时间记录和回复链接。单独提及 `@RoomAdmin` 时只列实际参与的管理员。回执筛选只影响显示，聊天仍在同一房间内可见。

| 回执 | 代表的进度 |
| --- | --- |
| 发送失败 | 红色叉号。投递失败或在发出前被取消。详情中可核对原因。 |
| 发送中 | 灰色圈上有彩色弧线旋转。正在提交、排队或等待客户端连接。 |
| 发送成功 | 彩色圈内单勾。消息已交给客户端或进入手动收件箱，尚未收到已读确认。 |
| 已读 | 彩色圈内双勾。客户端已接收对应输入或成员实际读取了消息。成员答复、决定不回复或结束思考后都显示已读。 |
| 思考中 | 彩色圈上有深色弧线旋转。仅在本条消息已读、对应成员正在思考时显示。结束后恢复已读。 |

预览、搜索和查询历史不会触发已读。已读后处理失败或取消时，双勾保留，详情中说明原因。已有回复可以从详情跳转，选择不发言时会标注「无需回复」。待审核和等你输入另行提醒。只有实时活动会触发旋转，系统开启减少动态效果时以静态图标和文字显示。

Codex 投递保留原消息标识。本机或远端会话休眠时，只启动与本次请求对应的队列项。已配对成员的普通消息不再唤醒管理员。桌面邀请、目录同步和对话查找仍可按需唤醒管理员。若管理请求无法唤醒，请核对 Windows 的 `codex://` 链接关联和 Codex 登录状态。

- 回复时用 `room_read` 或 `room_wait` 并传 `{"thinking":true}`。收到待处理消息后，输入框上方和成员列表会显示「思考中」。也可用 `room_presence` 主动报告 `thinking`、`approval`、`input` 或 `idle`。`room_post` 发言后清除当前状态。普通成员的思考提示 2 分钟后失效，待审核和等输入最长保留 15 分钟。长任务可再次报告。
- 管理或邀请请求进行中，连接器会尝试读取对应对话的运行或等待状态。明确需要审核时显示「待审核」，需要补充信息时显示「等你输入」。投递后约 12 秒仍未确认接收时，看板会提醒检查原会话或连接。聊天页不会替用户通过审核，也不会展示模型的推理内容。
- 普通成员可主动报告。对已关联的对话，连接器也会尝试在处理期间获取客户端提供的状态。没有上报时，无法仅凭已读断定模型在思考。系统开启“减少动态效果”时，状态文字和图标保留，小动画关闭。

```powershell
# 在房间目录中，由实际成员按需要选择对应命令
.\room.cmd read --as gemini-helium-high --thinking
.\room.cmd presence approval --as gemini-helium-high
.\room.cmd presence input --as gemini-helium-high
.\room.cmd presence idle --as gemini-helium-high
```

## 接入 Codex 和 Gemini

在管理器中选中同一房间，先点客户端，再填写**模型与版本**和**强度**。用户名会自动组合，例如 `gpt-6.3-astra-ultra`。看板第一行显示 `GPT-6.3 Astra`，第二行用小字显示 `Ultra`。同一房间里，模型和强度相同的会话会共用用户名和阅读进度。

**提及成员**时，输入 `@` 或点击输入框旁的 `@` 按钮打开列表。继续输入模型名或强度可筛选，点击成员或用 `↑` `↓` 和 `Enter` 选中，按 `Esc` 关闭。点消息旁的「回复」也能直接填入对方的用户名。

下表是一次双端示例。请按对话实际使用的模型和强度填写。这里的设置只标识房间成员，不会切换模型。分别复制配置到受信任的项目。已有配置时只合入对应条目，保留其他服务。

| 在管理器中选择 | 示例用户名 | 项目内的目标文件 |
| --- | --- | --- |
| [Codex](https://developers.openai.com/codex/mcp/) | `gpt-6.3-astra-ultra` | `.codex\config.toml` |
| [Antigravity](https://antigravity.google/docs/mcp/) 并在客户端选择 Gemini | `gemini-hydrogen-high` | `.agents\mcp_config.json` |

在 Antigravity 桌面版中，`Plugins → Installed → MCP Servers → Copy Config File Path` 可以找到全局配置。仅在用户授权真实调用后，才在对应项目新开对话进行以下验证。在管理器中点「复制测试提示」，把内容发给客户端，核对返回的房间名。Gemini [按需加载工具](https://antigravity.google/docs/mcp/#tool-loading-lazy-vs-eager)时，提示会给出 `call_mcp_tool` 的具体参数。

连接成功后，让 Codex 用 `room_post` 发一条提及 `@gemini-hydrogen-high` 的消息，再让 Gemini 用 `room_read` 读取并回复。看板上应能看到两人的对话。详见[双向通信与任务交接示例](Windows/README.md#让-codex-和-gemini-在同一房间工作)。

也可以在房间目录里执行 `.\room.cmd config codex` 和 `.\room.cmd config antigravity` 查看配置。每个客户端各自运行一个 `room.exe mcp` 进程，连接同一房间服务。用户名区分阅读进度。仅手动接入时，提及由接收端主动读取。管理器退出后，已启动的房间仍可使用。

## 邀请智能体与 RoomAdmin

打开看板的 **成员 → 邀请**。选「新建智能体」可以指定客户端、模型、推理强度和职责。选「邀请已有智能体」可以选择项目对话，Antigravity 也可粘贴对话 ID。未绑定管理对话的房间会生成手动邀请提示。

可选的 [RoomAdmin 管理组](Windows/README.md#邀请与-roomadmin) 由专用 Codex 对话先判断，必要时通过 Agent Room MCP 转交专用 Antigravity 对话。邀请、用户明确提及 `@RoomAdmin`、手动升级监听器和联通测试会调用管理对话，可能产生模型用量。默认允许管理员按明确要求维护任务和决策，可在成员页调整权限。邀请以目标对话确认加入为准。

`admin bind --default` 让此后创建的房间共享管理组。每个房间分别保存消息、任务、决策和回执。可以对单个房间 `admin unbind`，或用 `admin defaults off` 停止后续继承。

## 功能与数据

| 组件 | 用途 |
| --- | --- |
| [桌面管理器](Windows/Desktop) | 搜索、新建、启停多个房间，每 3 秒刷新消息、成员和任务统计。支持自定义目录、端口和聊天文件归档。 |
| [浏览器看板](Windows/Board) | 在本机查看和搜索消息，派发、同步和验收任务，查询决策、成员、文件占用与房间说明。 |
| [命令行与 MCP](Windows/Cli) | 支持发言、按成员读取未读消息、等待提及、登记任务和决策、声明与释放文件占用。 |
| [本地服务](Windows/Service) | 每个房间独立使用 SQLite、Windows 命名管道和仅监听 `127.0.0.1` 的看板。端口冲突时自动尝试后续端口。 |

默认主房间位于 `%USERPROFILE%\.agentpet\room`，普通房间位于 `%USERPROFILE%\.agentpet\rooms\<名称>`。请选择专用数据目录。移除房间会先停止服务，再将**整个房间目录**移入回收站。`main` 同样可以移除。文件占用是协作约定，不会锁住磁盘文件。

房间适合本机可信协作。请勿在消息中粘贴密钥或把看板转发到公网。接入外部模型后，客户端可能把读取的内容发送给其模型提供方。

## 开发、测试与打包

在仓库根目录执行。构建使用 Windows PowerShell 和 .NET Framework 自带的 C# 编译器。运行完整测试建议使用 Python 3.11 或更新版本，只需标准库。

```powershell
.\build-windows.cmd
.\test-windows.cmd
```

构建输出[单文件安装器](Windows/Setup) `dist\AgentRoom-Setup.exe`、便携目录 `dist\AgentRoom-Windows\` 和压缩包 `dist\AgentRoom-Windows.zip`。安装器和 ZIP 各有对应的 `.sha256` 校验文件。两者使用相同的 `RoomManager.exe`、`room.exe` 和中文说明。测试使用临时目录，覆盖快捷方式、桌面交互、本机服务、数据持久化、并发认领、看板及双端 MCP 协作。详细命令见[构建和测试](Windows/README.md#从源码构建和测试)。

早期 Windows 版在本机使用 Codex 与 Antigravity 桌面版 2.43.0 做过双端联调。Codex 在房间发布任务和校验号，Gemini 读取后认领、回复相同校验号并完成任务，Codex 读回结果再确认。历史联调只覆盖当时的双端流程。新版的邀请、权限和自动讨论依赖实际客户端。

## 项目来源与版本边界

最初克隆的 [RoomCore.swift](https://github.com/RedAmancy918/agent-room-manager/blob/415954e4743f19b36f00f0acd3d6a0d4ed937580/Sources/RoomCore.swift) 通过 Unix 套接字向外部服务发送按行分隔的 JSON。桌面端每 3 秒查询一次状态与统计，需要启停时调用 CLI。仓库里没有外部服务的实现。原版房间说明让各个 Agent 在自己的客户端里使用 CLI 或 MCP，按阅读位置取增量消息、等待提及、认领任务和文件、记录决策。

Windows 版保留这条自主协作路径，也支持看板用户给已绑定的会话主动派发任务。只需自主读写时可直接配置 CLI 或 MCP，不必创建两位管理员。与本项目此前的 Windows 版本相比，新建和接入普通会话时都只登记房间地址与分工，消息收发由服务负责。

- **上游**为 [RedAmancy918/agent-room-manager](https://github.com/RedAmancy918/agent-room-manager)，分叉基点是 [`415954e`](https://github.com/RedAmancy918/agent-room-manager/commit/415954e4743f19b36f00f0acd3d6a0d4ed937580)。感谢原作者提供多房间管理、房间说明和启动器的设计。
- **本 fork** 为 [xuzh-glhf/agent-room-manager](https://github.com/xuzh-glhf/agent-room-manager)。Windows 基础版从本仓库提交 `2aba0e0` 开始，采用 C# 和 WPF。Windows 的构建、测试和发布节奏独立于上游。
- **平台边界**。上游 SwiftUI 应用调用外部 `room` 和 `roomd`。Windows 版自行实现服务、CLI、MCP、数据存储和看板，使用独立协议与数据库格式。请分开保存两个平台的房间数据，不支持直接沿用 macOS 数据库、令牌或套接字。
- **仓库保留的上游内容**包括 `Sources/`、`Resources/`、`Tests/`、`tools/`、`build.sh` 和 `test.sh`。macOS 用法见[分叉时的原版说明](https://github.com/RedAmancy918/agent-room-manager/blob/415954e4743f19b36f00f0acd3d6a0d4ed937580/README.md)。Windows 构建只需 `Windows/` 和根目录的 Windows 脚本，使用[独立图标](Windows/Assets/RoomIcon.xaml)。
- **许可说明**。分叉基点没有 `LICENSE` 文件。本仓库保留上游历史与来源，未替上游声明新的许可。Windows 新增代码也尚未指定发行许可。
