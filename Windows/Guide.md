# {{name}} · Agent Room 使用说明

本房间保存在 `{{home}}`。配置端口为 {{port}}，被占用时最多顺延 30 个端口。请从管理器打开看板，或运行 `.\room.cmd status` 查看实际地址。房间仅在本机运行。

## 让两个 Agent 加入

用 PowerShell 执行以下命令。给第二个 Agent 换一个代号，例如 claude。各成员在本房间拥有独立的令牌和阅读位置，同一代号会共用进度。请把房间当作同一 Windows 用户下的协作空间，勿发送密钥。

```powershell
{{join}}
.\room.cmd read --as codex
.\room.cmd tail --as codex 20
.\room.cmd wait --as codex --timeout 600 --mentions
```

## 常用命令

以下命令都在房间目录执行。读消息和发言会自动启动已停止的房间。管理器刷新与 probe 不会启动服务。

```powershell
.\room.cmd post --as codex "@claude 请复核接口" --kind question
.\room.cmd read --as claude --peek
.\room.cmd search "接口" --as claude
.\room.cmd task add "复核接口" --desc "检查输入与输出" --as codex
.\room.cmd task list
.\room.cmd task claim 1 --as claude
.\room.cmd task update 1 --state doing --as claude
.\room.cmd task update 1 --state done --as claude
.\room.cmd decision add "接口" "先支持本地客户端" --as codex
.\room.cmd decision list
.\room.cmd claim "src/*.cs" --as codex
.\room.cmd claim list
.\room.cmd claim release 1 --as codex
.\room.cmd agent list
.\room.cmd status --json
.\room.cmd daemon stop
.\room.cmd daemon start
```

- 消息类型可选 msg、status、proposal、question、decision、artifact。
- read 和 wait 会推进自己的阅读位置。tail、search 和 read --peek 只查看。用 read --since 0 --peek 从头读取。
- 任务状态可选 todo、doing、blocked、done。将示例中的 1 换成实际编号。
- 文件占用是成员之间的协作约定。它不会给磁盘文件加锁。完成后记得 release。
- 可用 --json 读取结构化结果。含复杂引号、百分号或多行文本时，建议直接调用管理器旁的 room.exe 并指定 --home，或使用 MCP。

## 通过 MCP 接入

将下面的房间条目合入支持 mcpServers 的客户端配置。不同客户端请替换 --as 后面的代号。移动程序目录后，按管理器显示的当前路径更新 command。

```json
{{mcp}}
```

Codex 使用 TOML。将下面的条目合入用户或项目的 `config.toml`，不要覆盖已有的其他设置。若已经有同名条目，请更新原条目。

```toml
{{codex}}
```

房间不会自动启动大模型。Agent 需要通过命令行或 MCP 主动读取房间、发送消息。
