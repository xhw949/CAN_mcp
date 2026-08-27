# CAN MCP

只读 stdio MCP server，通过 PEAK 官方 `PCANBasic.dll` 被动监听真实 CAN 总线。把 CAN 抓包能力暴露给 MCP client（Claude Desktop、Claude Code 等），让 AI 能在调试时直接读取总线报文、按时间窗口抓包、设置过滤，而无需切回 PcanView 等上位机。

当前版本：**0.2.0**。

## 安全边界

- 没有 CAN 发送工具。
- `can_open` 默认 `listen_only=true`，PCAN 控制器不发送报文，也不参与总线 ACK。
- 只改变本 MCP client 的 PCAN 通道、接收队列和过滤配置，不影响总线其它节点。

## 工具

- `can_info`：枚举 `PCAN_USBBUS1..16`，返回哪些通道 available。
- `can_open`：打开通道。默认自动选择第一个 available 通道、500k、Listen-Only。
- `can_read`：读取单帧。
- `can_monitor`：按时间窗口抓包，返回 `id_summary`（按 ID 聚合的计数），原始帧受 `max_frames` 限制。
- `can_set_filter`：累加接收过滤范围（11/29 位 ID）。
- `can_clear_filter`：清除旧过滤范围。
- `can_close`：释放通道。

`can_monitor` 示例参数：

```json
{}
{"duration_ms":1000,"max_frames":100,"include_frames":true}
{"duration_ms":3000,"max_frames":0,"include_frames":false}
```

第一条用于 `can_open`（自动通道/500k/Listen-Only）；后两条用于 `can_monitor`。`include_frames=false` 时只返回聚合摘要，不返回原始帧。

## 构建

依赖 .NET Framework 4.x 的 64 位 C# 编译器（`csc.exe`，Windows 自带）。

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

产出：

- `bin\CanMcp.exe`（稳定配置名，MCP 配置指向它即可，后续覆盖升级无需改配置）；
- `bin\CanMcp-0.2.0.exe`（版本化副本）；
- `bin\PCANBasic.dll`（官方 x64 4.0.0.0，由 `src\PCANBasic.cs` 配套，需从 PEAK-Drivers 获取，**不在本仓库分发**）。

> 注意：`src\Program.cs` / `src\PCANBasic.cs` 若在本机被 Claude Code 的 Write/Edit 落盘，会带 `%TSD-Header-###%` 加密头，`csc.exe` 读到的是密文会编译失败。用 bash 明文重写该文件后再构建即可。

## 在 MCP client 中配置

Claude Desktop（`%APPDATA%\Claude\claude_desktop_config.json`）：

```json
{
  "mcpServers": {
    "can": {
      "command": "D:\path\to\can-mcp\bin\CanMcp.exe"
    }
  }
}
```

Claude Code（`.mcp.json` 或全局配置）：

```json
{
  "mcpServers": {
    "can": {
      "command": "D:\path\to\can-mcp\bin\CanMcp.exe"
    }
  }
}
```

或指向仓库自带的 `run.ps1`（缺 exe 时会自动构建再启动）。

运行前需把官方 `PCANBasic.dll` 放到 `bin\` 目录下（与 `CanMcp.exe` 同级）。

## 前提

- Windows x64；
- 已安装 PEAK-Drivers（提供 `PCANBasic.dll`）；
- 已插入 PCAN-USB 硬件；
- PcanView 或其他上位机未独占要监听的通道。

## 自测

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\test-protocol.ps1
```

## 许可

源码按 MIT 许可发布。`PCANBasic.dll` 属 PEAK-System Technik，请从官方 PEAK-Drivers 获取，不分发。
