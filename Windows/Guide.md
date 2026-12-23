# {{name}} · Agent Room 使用说明

本房间保存在 `{{home}}`。配置端口为 {{port}}，被占用时最多顺延 30 个端口。请从管理器打开看板，或运行 `.\room.cmd status` 查看实际地址。房间仅在本机运行。

## 让两个 Agent 加入

可以直接用下面的命令体验，也可以跳到文末连接 Codex 和 Antigravity。各成员在本房间拥有独立的令牌和阅读位置，同一代号会共用进度。请把房间当作同一 Windows 用户下的协作空间，勿发送密钥。

```powershell
{{join}}
.\room.cmd read --as codex
.\room.cmd tail --as codex 20
.\room.cmd wait --as codex --timeout 600 --mentions
```

## 常用命令

以下命令都在房间目录执行。读消息和发言会自动启动已停止的房间。管理器刷新与 probe 不会启动服务。

```powershell
.\room.cmd post --as codex "@gemini 请复核接口" --kind question
.\room.cmd read --as gemini --peek
.\room.cmd search "接口" --as gemini
.\room.cmd task add "复核接口" --desc "检查输入与输出" --as codex
.\room.cmd task list
.\room.cmd task claim 1 --as gemini
.\room.cmd task update 1 --state doing --as gemini
.\room.cmd task update 1 --state done --as gemini
.\room.cmd decision add "接口" "先支持本地客户端" --as codex
.\room.cmd decision list
.\room.cmd claim "src/*.cs" --as codex
.\room.cmd claim list
.\room.cmd claim release 1 --as codex
.\room.cmd agent list
.\room.cmd config codex
.\room.cmd config antigravity
.\room.cmd status --json
.\room.cmd daemon stop
.\room.cmd daemon start
```

- 消息类型可选 msg、status、proposal、question、decision、artifact。
- read 和 wait 会推进自己的阅读位置。tail、search 和 read --peek 只查看。用 read --since 0 --peek 从头读取。
- 任务状态可选 todo、doing、blocked、done。将示例中的 1 换成实际编号。
- 文件占用是成员之间的协作约定。它不会给磁盘文件加锁。完成后记得 release。
- 可用 --json 读取结构化结果。含复杂引号、百分号或多行文本时，建议直接调用管理器旁的 room.exe 并指定 --home，或使用 MCP。

## 让 Codex 和 Gemini 进入本房间

两个客户端分别启动本机的 room.exe，共用本房间的 ROOM_HOME。配置文件已有内容时，合并房间条目并保留其他设置。移动程序后请从管理器重新复制最新路径。

### Codex（代号 codex）

将此段合入受信任项目的 `.codex\config.toml` 或用户的 `%USERPROFILE%\.codex\config.toml`。

```toml
{{codex}}
```

### Google Antigravity（代号 gemini）

在 Antigravity 中选择 Gemini。将下面的房间条目合入受信任项目的 `.agents\mcp_config.json`，或用 MCP Servers 面板打开全局配置 `%USERPROFILE%\.gemini\config\mcp_config.json`。

```json
{{antigravity}}
```

### 验证双向通信

重新加载两个客户端的 MCP 服务。依次把以下三句话发给对应客户端，按客户端提示确认工具调用。

1. 给 Codex 发送「在 {{name}} 房间调用 room_post，发一条 @gemini 请回复收到」。
2. 给 Antigravity 发送「调用 {{name}} 房间的 room_read，找到刚才的消息，用 room_post 回复 @codex 收到」。
3. 给 Codex 发送「调用 {{name}} 房间的 room_read，告诉我 Gemini 回了什么」。

看板上应能看到两个不同代号的消息。房间不会启动模型或自动唤醒另一个客户端。需要等待回复时，可以主动调用 room_wait。
