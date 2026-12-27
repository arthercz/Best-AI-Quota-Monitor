# Best AI Quota Monitor

[简体中文](README.md) · **English** · [Windows downloads](https://github.com/arthercz/Best-AI-Quota-Monitor/releases/latest)

See how much of each AI usage limit you’ve used and when it resets, without leaving your editor. The Windows widget supports Claude, Codex, Kimi Code, Grok Build and Antigravity. You can also track uncommitted files across local Git repositories.

![Taskbar with usage rings and reset timers for several AI services](docs/taskbar-example.png)

**The rings show usage, not remaining quota.** A ring showing `75` means you’ve used 75%. `剩 2 小时` means two hours until reset. Five-hour and weekly limits reset independently. The screenshot is an example; the available windows depend on your account.

> The current app interface is in Chinese. The setup steps below include the labels you’ll see. This is a community-maintained Windows desktop app, not an official provider client or a Win + W widget.

## Download and run

| Windows device | Single-file app | Checksum |
| --- | --- | --- |
| Intel or AMD 64-bit (most PCs) | [Download x64](https://github.com/arthercz/Best-AI-Quota-Monitor/releases/latest/download/ClaudeUsageWidget-win-x64.exe) | [SHA-256](https://github.com/arthercz/Best-AI-Quota-Monitor/releases/latest/download/ClaudeUsageWidget-win-x64.exe.sha256) |
| Windows on Arm | [Download ARM64](https://github.com/arthercz/Best-AI-Quota-Monitor/releases/latest/download/ClaudeUsageWidget-win-arm64.exe) | [SHA-256](https://github.com/arthercz/Best-AI-Quota-Monitor/releases/latest/download/ClaudeUsageWidget-win-arm64.exe.sha256) |

The release includes the .NET 8 desktop runtime. You don’t need to install a development environment, Python or a separate runtime. The EXEs are not code-signed. Download them from the [project releases](https://github.com/arthercz/Best-AI-Quota-Monitor/releases) and compare the hash with the matching `.sha256` file. For example, run this in PowerShell from your download directory:

```powershell
Get-FileHash .\ClaudeUsageWidget-win-x64.exe -Algorithm SHA256
```

Don’t run a file if the values differ. A checksum can detect corruption; it is not a publisher signature.

**Before starting:** The widget reads local client credentials or invokes official CLI tools. Checking Claude usage sends a real Messages API request and may consume quota. See [Privacy and network activity](#privacy-and-network-activity).

## First run

1. Sign in through the official apps or CLI tools you use. Save the EXE in a permanent location, then double-click it.
2. Right-click the widget and choose **打开设置** (Settings) → **平台显示** (Providers). Enable only the services you want to see.
3. Choose **任务栏模式** (Taskbar) or **悬浮窗模式** (Floating window). Hover for details. Double-click an account to request a refresh. Repeated clicks won’t bypass provider rate limits.
4. Use **额度窗口** (Quota windows) to hide individual limits or adjust chart ranges, and **通知与启动** (Notifications and startup) for reminders and startup options. Hiding a single window does not stop sampling for that provider.

<details>
<summary>Settings preview and label guide</summary>

![Chinese provider settings screen with width fields and visibility switches](docs/settings-platforms.png)

`5h` = five hours · `周` = week · `剩` = time left until reset · `重置时间未提供` = reset time unavailable · `退出` = exit.

[Quota window settings](docs/settings-windows.png) · [Git settings](docs/settings-git.png)

</details>

## How usage is measured

| Service | Source and behavior |
| --- | --- |
| Claude | Uses your Claude Code sign-in to read utilization and reset headers from a small, real request to `api.anthropic.com/v1/messages`. Successful readings are normally reused for five minutes. |
| Codex | Prefers a recent local session snapshot. Missing, expired or stale snapshots can trigger an online check. Polling stops when the provider is hidden. |
| Kimi Code | Reads the CLI sign-in for five-hour and weekly windows. Use `kimi login` if necessary. |
| Grok Build | Reads the Windows login for weekly or monthly usage. Run `grok login`. WSL is not supported for Grok. |
| Antigravity | Prefers the active official CLI profile via `agy usage --json`. Try `agy usage` in a terminal to check availability. |

`G5h` and `G周` are Gemini limits. `C5h` and `C周` refer to the shared Claude/GPT pool. The official CLI reports **remaining** allowance, so 95% remaining becomes 5% used. A full allowance with no valid reset time is displayed as 0% used, not a guessed reset date.

The scheduler runs every minute, but not every check makes a network request. If you switch provider accounts, restart the widget to rediscover them.

## Optional Git panel

Install [Git for Windows](https://gitforwindows.org/), open **Git 待提交** (Pending Git changes) → **添加仓库** (Add repositories), and choose trusted local folders. For a parent folder, select the discovered repositories and click **添加选中仓库** (Add selected repositories).

![Demo repositories: one is 22 commits behind, another has one pending file, and the third is clean and synced](docs/git-remote.png)

**The purple badge counts files, not commits.** In the example, `demo-web` has no pending files but is 22 commits behind. `demo-api` has the same committed revision as GitHub but still has one uncommitted file.

- By default, `↑` (ahead) and `↓` (behind) compare local tracking refs only. **远端未核对** means the remote has not been checked.
- Select **核对远端** (Check remote) for a timestamped GitHub check via an authenticated [GitHub CLI](https://cli.github.com/). This does not fetch, pull, merge, commit or push. The button is unavailable in incognito mode.
- Click a repository to search files or filter staged, unstaged, untracked and conflicted changes. Line totals compare tracked text files against `HEAD` and exclude binary and untracked files.

## Privacy and network activity

- The widget is **not offline-only**. Provider calls may refresh login state. Claude, Kimi and Grok can write refreshed credentials back to their source files. Don’t post those files, databases, registry exports or raw logs in issues.
- In official Antigravity CLI mode, the widget does not directly read login files or start a model conversation. The CLI response doesn’t identify the account, so history is grouped by local CLI profile. The legacy desktop/IDE integration is used when the CLI lacks `usage` at startup or `ANTIGRAVITY_STATE_DB` is set explicitly.
- Settings live in `HKCU\Software\ClaudeUsageWidget`. History is stored under `%ProgramData%\ClaudeUsageWidget\history\` (previously `%APPDATA%\ClaudeUsageWidget\history\`). Filenames may identify accounts. Each account retains up to 4,320 samples, one per ten-minute bucket.
- Diagnostic logs are written beside the EXE. Incognito mode only changes what’s displayed. Share cropped screenshots and redacted error summaries, not your desktop or raw diagnostics.
- GitHub CLI is optional for normal quota display. It is used for GitHub checks and built-in updates. You can also update manually: exit the app, back up the previous EXE, verify the new download and replace only the executable.

## Build from source

Install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), [Python 3.11+](https://www.python.org/downloads/windows/) and Git for Windows. Then run:

```powershell
git clone https://github.com/arthercz/Best-AI-Quota-Monitor.git
cd Best-AI-Quota-Monitor
python -B scripts/local.py build wpf
```

The script runs tests, checks formatting and writes both self-contained EXEs and their checksums to `dist/`. It does not install, publish or require GitHub Actions. `make run` can force-close running widget processes; use the build command above if you only want the binaries.

## License and credits

Based on [Claude Usage Widget by Štěpán Zrník](https://github.com/Zrnik/claude-usage-windows-taskbar-widget), with the original [MIT license](LICENSE) and copyright notice preserved. Provider names and logos belong to their respective owners.
