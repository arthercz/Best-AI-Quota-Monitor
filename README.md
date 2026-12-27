# 最好用AI额度观察 · Best AI Quota Monitor

**简体中文** · [English](README.en.md) · [下载 Windows 版 / Download for Windows](https://github.com/arthercz/Best-AI-Quota-Monitor/releases/latest)

A Windows taskbar widget for AI usage, reset timers and local Git changes. Switch between English and Simplified Chinese without restarting. [English setup and privacy guide →](README.en.md)

在 Windows 任务栏看 **AI 额度用了多少、还有多久重置**。支持 Claude、Codex、Kimi Code、Grok Build 和 Antigravity。写代码时，还可以顺手看多个 Git 仓库有多少文件没提交。

[快速开始](#快速开始) · [平台与数据来源](#平台与数据来源) · [Git 面板](#git-面板) · [隐私与网络请求](#隐私与网络请求) · [使用指南](docs/使用指南.md) · [开发文档](docs/DEVELOPMENT.md)

![任务栏示例：各平台的额度圆环、重置倒计时和具体时间](docs/taskbar-example.png)

**圆环里的数字是已用百分比。** 例如 `75` 表示已用 75%，旁边的「剩 2 小时」是距离重置的时间。5 小时和每周额度独立计算，短周期重置不会清空周用量。上图为裁剪后的示例，实际周期以服务端返回为准。

## 快速开始

这是一个 Windows 桌面程序（WPF），不是 `Win + W` 小组件。可以拖动、收起或放在任务栏上。只需登录你打算使用的平台。

> **启动前请注意：** 组件会读取本机已登录客户端的凭据或调用官方 CLI。Claude 通过真实的消息请求获取额度信息，可能消耗用量。请先阅读[隐私与网络请求](#隐私与网络请求)。

### 下载后直接运行

| 电脑类型 | 下载 | 校验文件 |
| --- | --- | --- |
| Intel / AMD 64 位 Windows（大多数电脑） | [下载 x64](https://github.com/arthercz/Best-AI-Quota-Monitor/releases/latest/download/ClaudeUsageWidget-win-x64.exe) | [SHA-256](https://github.com/arthercz/Best-AI-Quota-Monitor/releases/latest/download/ClaudeUsageWidget-win-x64.exe.sha256) |
| Windows on Arm | [下载 ARM64](https://github.com/arthercz/Best-AI-Quota-Monitor/releases/latest/download/ClaudeUsageWidget-win-arm64.exe) | [SHA-256](https://github.com/arthercz/Best-AI-Quota-Monitor/releases/latest/download/ClaudeUsageWidget-win-arm64.exe.sha256) |

正式版是包含 .NET 8 桌面运行时的单文件 EXE，不需要另装开发工具或 .NET。从 v0.2.14 起，初次启动时中文 Windows 默认显示简体中文，其他系统显示英文。右键组件或在设置页底部点 **English / 简体中文** 即时切换，选择会自动保存。把 EXE 放到固定目录后运行，不要从临时目录设置开机自启。程序未做代码签名，请从本项目的 [Releases](https://github.com/arthercz/Best-AI-Quota-Monitor/releases) 下载，并核对同名 `.sha256` 文件。以 x64 为例：

```powershell
Get-FileHash .\ClaudeUsageWidget-win-x64.exe -Algorithm SHA256
```

如果校验值不同，请勿运行。校验可发现下载损坏，不能代替发布者签名。

### 从源码构建（可选）

在 Windows 安装 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)、[Python 3.11+](https://www.python.org/downloads/windows/) 和 [Git for Windows](https://gitforwindows.org/)。Git 也用于本地集成测试。

```powershell
git clone https://github.com/arthercz/Best-AI-Quota-Monitor.git
cd Best-AI-Quota-Monitor
```

在仓库根目录执行：

```powershell
python -B scripts/local.py build wpf
```

脚本运行测试、检查格式，并在 `dist` 生成 x64 和 ARM64 两个单文件程序及其 `.sha256` 校验文件。构建不会替换正在运行的组件，也不需要 GitHub Actions。

### 第一次使用

1. 在常用的官方客户端或命令行工具中登录。启动组件，右键选择 **打开设置 → 平台显示**，只启用需要的平台。
2. 在 **额度窗口** 里选择显示哪些周期，在 **通知与启动** 里设置提醒。隐藏单个周期只改变显示，不停止该平台的采样。
3. 右键切换 **任务栏模式** 或 **悬浮窗模式**。悬停查看用量与重置时间，双击账户面板可请求刷新。遇到限流时请等候，不要连续双击。

<details>
<summary>展开查看平台设置示例</summary>

![中文设置界面：选择平台、调整卡片宽度](docs/settings-platforms.png)

[额度窗口设置](docs/settings-windows.png) · [Git 仓库设置](docs/settings-git.png) · [英文界面](docs/settings-platforms-en.png)

</details>

## 平台与数据来源

| 平台 | 如何获取额度 | 看不到数据时先检查 |
| --- | --- | --- |
| Claude | 从 Claude Code 的登录信息发起最小消息请求，读取响应头中的额度和重置时间 | 使用中的 Windows 或 WSL 账号是否已登录 |
| Codex | 优先读取近期本地会话中的额度快照；缺失、过期或超过 5 分钟时可能联网查询 | 当前账号与最近会话是否一致；平台隐藏时停止轮询 |
| Kimi Code | 读取 CLI 登录信息，显示 5 小时和周额度 | 在终端执行 `kimi login` |
| Grok Build | 读取 Windows 登录信息，按服务返回显示周或月用量 | 执行 `grok login`，不从 WSL 读取 |
| Antigravity | 优先调用官方 `agy usage --json`，显示 Gemini 和 Claude/GPT 两组额度 | 先运行 `agy usage`，确认当前 CLI 账号和命令支持情况 |

Antigravity 的 `G5h / G周` 对应 Gemini，`C5h / C周` 对应 Claude/GPT 共享额度。官方命令给出的是**剩余**比例，组件换算成**已用**比例。剩余 100% 但没有有效重置时间时，组件显示已用 0%，不猜测重置日期。

## Git 面板

安装 [Git for Windows](https://gitforwindows.org/)，在 **设置 → Git 待提交 → 添加仓库** 选择可信的本地目录。如果选的是父目录，勾选候选仓库后，还要点击 **添加选中仓库**。

![模拟 Git 面板：一个仓库落后 22 个提交，另一个仓库有 1 个文件未提交，第三个仓库已同步](docs/git-remote.png)

上图使用模拟数据。**紫色徽标统计文件，不统计提交。** `demo-web` 没有待提交文件，但比 GitHub 落后 22 个提交；`demo-api` 的提交与远端一致，却还有 1 个本地文件没提交。

- **默认只读本地状态。** `↑` 表示本地领先，`↓` 表示落后。默认依据本机保存的上游记录，记录相同不代表远端没有新提交。
- **需要确认时点击「核对远端」。** 通过已登录的 [GitHub CLI](https://cli.github.com/) 查询 GitHub，显示本次核对时间。不执行 `fetch`、拉取、合并、提交或推送。隐身模式下不可用。
- **点开仓库看明细。** 支持按文件名或目录搜索，筛选已暂存、未暂存、未跟踪和冲突文件。文本增删行数相对 `HEAD` 计算，不含未跟踪文件和二进制内容。

[查看仓库扫描、暂停、置顶、提醒和状态说明](docs/使用指南.md#git-待提交)

## 隐私与网络请求

- **这不是离线工具。** Claude 会向 `api.anthropic.com/v1/messages` 发送真实请求；其他平台也可能向各自的服务查询用量。Claude、Kimi 和 Grok 刷新登录状态时可能写回原凭据文件。
- **Antigravity 的两种模式不同。** 官方 CLI 模式下，组件不直接读取登录文件，也不发起模型对话。命令没有提供账户标识，历史按本机 CLI 来源记录。启动时 CLI 不支持 `usage` 或显式设置了 `ANTIGRAVITY_STATE_DB` 时，才使用旧版桌面端 / IDE 接口。详见[使用指南](docs/使用指南.md#更新与隐私)。
- **设置和历史保存在本机。** 设置位于 `HKCU\Software\ClaudeUsageWidget`，历史位于 `%ProgramData%\ClaudeUsageWidget\history\`，旧版路径为 `%APPDATA%\ClaudeUsageWidget\history\`。历史文件名可能含账户标识。每个账户最多保留 4,320 条记录，每 10 分钟保留一次最新读数。
- **诊断日志**保存在程序旁边的同名 `.log` 文件。启动诊断记录账户数量，不记录账户标签或完整异常。旧版本的日志仍可能包含个人信息。
- **隐身模式只控制界面显示。** 反馈问题时请提供版本号、复现步骤、脱敏后的错误摘要和裁剪截图。不要上传登录文件、密钥、数据库、注册表导出、完整日志或桌面截图。

## 常见问题

**为什么一分钟过去了，额度还没变？** 主定时器每分钟检查一次，不代表每个平台每分钟都会联网。Claude 正常情况下复用 5 分钟内的成功结果，Codex 优先使用近期快照。切换账号后可重启组件重新识别。

**没有安装 GitHub CLI，还能看额度吗？** 可以。GitHub 远端核对和内置更新检查需要 `gh`，日常额度显示不依赖它。更新器只接受指定仓库、版本和架构的安装包，并核对 SHA-256。没有可用发布时，请从源码构建。

**想参与开发？** 参阅[构建与测试](docs/DEVELOPMENT.md)。如果本机已有组件在运行，请注意 `make run` 可能强制关闭现有进程；只想编译请使用上面的构建命令。

<details>
<summary>English quick reference · Account discovery and refresh behavior</summary>

This Windows app offers a draggable floating window that you can collapse or switch to taskbar mode. Percentages show usage, not remaining allowance. Sign in with the provider’s own client first.

For Claude and Codex, WSL credentials take priority over matching Windows credentials from the same source. Claude uses `~/.claude/.credentials.json`. Codex checks `~/.codex/auth.json` and Hermes `~/.hermes/auth.json`.

**Kimi Code:** 5-hour and weekly usage. Run `kimi login`. Search order:

1. **KIMI_CODE_HOME** — `credentials/kimi-code.json` under the configured directory.
2. **Windows** — `~/.kimi-code/credentials/kimi-code.json`.
3. **WSL** — `~/.kimi-code/credentials/kimi-code.json` inside WSL.

Credentials are generated by the provider CLI. Restart the widget after switching accounts.

**Grok Build:** Run `grok login`. WSL is not supported for Grok.

1. **GROK_AUTH_PATH** — the configured `auth.json` path.
2. **Windows** — `~/.grok/auth.json` by default.

## How it works

Visible accounts refresh concurrently, with up to six requests in progress. Claude uses a real Messages API request that may consume quota. Codex prefers recent local usage snapshots. Antigravity uses the active official CLI profile when supported. Never include credentials or unredacted logs in an issue.

</details>

## 许可与致谢

本项目基于 [Štěpán Zrník 的 Claude Usage Widget](https://github.com/Zrnik/claude-usage-windows-taskbar-widget) 修改，保留原作者的 [MIT 许可证](LICENSE) 和版权声明。项目由社区维护，并非上述 AI 服务的官方产品。各平台名称和标识归其各自权利人所有。
