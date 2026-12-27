# 开发与验证

主程序是 .NET 8 WPF 桌面应用。请从仓库根目录运行命令，不需要另一个仓库、云端构建或发布权限。

## Windows

准备 Windows、.NET 8 SDK、Git for Windows 和 Python 3.11+。先确认 `git --version`、`dotnet --version`、`python --version` 可用。构建时需要下载 NuGet 依赖。

```powershell
python -B scripts/local.py test wpf
python -B scripts/local.py build wpf
```

`test` 运行解决方案测试和格式检查。`build` 也会先执行这些检查，再生成 x64 和 ARM64 的自包含单文件 EXE，内置 .NET 桌面运行时，关闭调试符号并启用压缩，验证 PE 架构，写入 `dist/` 和对应的 SHA-256 文件。脚本不安装程序，不创建 Release，不上传任何文件。只跑解决方案测试也可直接执行：

```powershell
dotnet test ClaudeUsageWidget.sln -c Release -p:Platform=x64
```

**启动前**先从右键菜单退出已运行的组件。`dotnet run --project ClaudeUsageWidget` 会使用当前用户的设置和平台登录信息，可能发起真实请求、刷新凭据或写入历史。`make run` 调用 [dev-run.cmd](../dev-run.cmd)，可能强制关闭已运行的组件，不用于日常构建。

## 代码入口

| 内容 | 位置 |
| --- | --- |
| 启动、账户发现、刷新 | [Program.cs](../ClaudeUsageWidget/Program.cs)、[CredentialStore.cs](../ClaudeUsageWidget/CredentialStore.cs)、[MainWindow.xaml.cs](../ClaudeUsageWidget/MainWindow.xaml.cs) |
| Claude、Codex、Antigravity | [ClaudeApiClient.cs](../ClaudeUsageWidget/ClaudeApiClient.cs)、[本地会话读取](../ClaudeUsageWidget/CodexSessionUsageReader.cs)、[官方 CLI 适配](../ClaudeUsageWidget/AntigravityCliClient.cs) |
| 设置、额度历史 | [设置窗口](../ClaudeUsageWidget/SettingsWindow.xaml)、[历史存储](../ClaudeUsageWidget/UsageHistoryStore.cs) |
| Git 监控 | [状态解析](../ClaudeUsageWidget/GitStatus.cs)、[文件监听](../ClaudeUsageWidget/GitFolderWatch.cs)、[手动核对远端](../ClaudeUsageWidget/GitRemoteCheck.cs)、[详情面板](../ClaudeUsageWidget/GitDetails.xaml) |
| 更新 | [检查更新](../ClaudeUsageWidget/Updater.cs)、[发布源与校验](../ClaudeUsageWidget/UpdateSecurity.cs) |

## 回归与界面检查

[Ui.cs](../ClaudeUsageWidget/Ui.cs) 只处理显示语言。不要改变全局区域设置、Git 命令输出、文件路径或额度数据的键。静态界面文案使用 `local:Tr`，动态状态在显示时翻译。`LanguageTests` 在隔离的 STA 测试中切换中英文，验证缓存卡片、Git 筛选和候选仓库选择，使用模拟数据输出两种语言的预览。

用模拟账号和临时 Git 仓库检查空状态、多账户、刷新失败、切换隐身、工作区有改动但提交一致、工作区干净但远端领先等场景。将 `WIDGET_SETTINGS_PREVIEW` 设为已存在的临时目录后，相关测试可输出模拟数据的界面图。不要用个人桌面截图替代测试素材。

```powershell
dotnet test tests/ClaudeUsageWidget.Tests/ClaudeUsageWidget.Tests.csproj -c Release --filter 'FullyQualifiedName~Git|FullyQualifiedName~RefreshEfficiencyTests'
```

性能对照可单独运行 [LocalPerformanceProbe](../tests/benchmarks/LocalPerformanceProbe.cs)。使用同一台电脑、相同 Release 设置和模拟数据。局部耗时不等于整个应用的资源变化。

```powershell
dotnet test tests/ClaudeUsageWidget.Tests/ClaudeUsageWidget.Tests.csproj -c Release -p:WidgetPerfProbe=true --filter FullyQualifiedName~LocalPerformanceProbe --logger 'console;verbosity=detailed'
```

## Linux 与 KDE

[Core](../src/ClaudeUsageWidget.Core/)、[Linux 守护进程](../src/ClaudeUsageWidget.LinuxDaemon/) 和 [Plasma 界面](../plasmoid/) 保留了跨平台代码。部分旧服务文件仍由 Core 引用。Windows 的验证不能代替 Linux 桌面验收，两端功能不完全相同。

```sh
dotnet test tests/ClaudeUsageWidget.Core.Tests/ClaudeUsageWidget.Core.Tests.csproj -c Release
dotnet build src/ClaudeUsageWidget.LinuxDaemon/ClaudeUsageWidget.LinuxDaemon.csproj -c Release
```

## 反馈与维护

问题报告请注明系统、架构、复现步骤和预期结果。不要提交登录文件、真实响应、日志、账户名、历史或密钥。更新机制只接受项目指定发布源的架构文件及其校验文件。仅有源码提交不代表已发布安装包。请保留 [MIT 许可证](../LICENSE) 和原作者署名。
