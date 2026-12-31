# ExusiAI Assistant Desktop

![ExusiAI Assistant Desktop：课堂桌面新体验](docs/assets/exusiai-hero.png)

**面向中小学课堂大屏的插件化 Windows 教学桌面平台。**

ExusiAI 本体专注桌面壳、扩展运行时、设置与日志；课堂点名、每日作业等教学能力以独立扩展交付，优先保证课堂可靠性、响应速度和可维护性。

> 当前版本：`0.3.0-preview.1` · Windows 10/11 · .NET 8 / C# 12 / Avalonia 11 · GPL-3.0-only  
> 当前仍处于 Preview 阶段，不建议用于生产课堂环境。

## 当前能力

- .NET 8 / C# 12 / Avalonia 11 + FluentAvalonia 桌面壳，支持深色 / 浅色 / 跟随系统三种外观主题；
- 统一 `package.json`，可表达 Plugin、Theme、Widget、Provider 等包类型；
- 清单严格解析、兼容性检查、重复 ID 检测和包路径逃逸防护；
- 可回收 `AssemblyLoadContext`、插件初始化/启动/停止生命周期和故障隔离；
- Avalonia 插件契约：页面贡献（`IAvaloniaExtension`）、托盘命令与 ClassIsland 会话控制；
- 本地版本化设置、文件日志与受限环境下的目录回退（用户数据目录不可写时退化到系统临时目录）；
- 独立插件工作台，插件页面不再挤占主菜单；
- 插件可在运行时启用、禁用和重试，偏好会跨启动保留；停用即停止托管后台服务并移除界面贡献；
- 内置 ClassIsland 源码集成：在 ExusiAI 同一进程运行原版 Avalonia 界面与课表、组件、临时换课逻辑，不打包或启动 `ClassIsland.exe`；停用时完整停止并释放托管服务和窗口，重新启用时在保留的进程级 Avalonia 平台上重建会话；
- 课堂点名：从 `exusiai.roll-call` 插件提供，支持 CSV/TXT/XLSX 名单导入与不重复随机点名；
- 每日作业看板：从 `exusiai.homework-board` 插件提供，九门内置科目可改名并支持自定义科目（最多启用六门）、三种排版模板、富文本、无边框全屏展示、历史留档与 PNG 导出，全部交互按触屏设计；数据按天存于本地 JSON，读取损坏时自动从 `.bak` 副本修复主文件；
- Windows GitHub Actions 构建、单元测试与真实宿主行为验收。

## 构建与运行

需要 Windows 10/11 与 .NET 8 SDK（开发机建议同时安装 .NET 9 SDK，ClassIsland 源码在其自身目录内要求 9.0.100 及以上）：

```powershell
dotnet build src/ExusiAI.Desktop.Avalonia/ExusiAI.Desktop.Avalonia.csproj -c Release
dotnet build plugins/ExusiAI.Plugin.ClassIsland/ExusiAI.Plugin.ClassIsland.csproj -c Release
dotnet build plugins/ExusiAI.Plugin.RollCall/ExusiAI.Plugin.RollCall.csproj -c Release
dotnet build plugins/ExusiAI.Plugin.HomeworkBoard/ExusiAI.Plugin.HomeworkBoard.csproj -c Release
dotnet test tests/ExusiAI.Core.Tests/ExusiAI.Core.Tests.csproj -c Release
dotnet test tests/ExusiAI.Theme.Tests/ExusiAI.Theme.Tests.csproj -c Release
dotnet test tests/ExusiAI.Extension.Runtime.Tests/ExusiAI.Extension.Runtime.Tests.csproj -c Release
dotnet test tests/ExusiAI.Plugin.HomeworkBoard.Tests/ExusiAI.Plugin.HomeworkBoard.Tests.csproj -c Release
dotnet run --project src/ExusiAI.Desktop.Avalonia
```

不要用 `dotnet build ExusiAI.sln -c Release`：上游 `third_party/ClassIsland` 的项目不在本解决方案里，solution 级 Release 构建会把它们当作“solution 之外的引用”退回 Debug 配置，而 Debug 常量下 `#if DEBUG` 会编译 `JetBrains.Profiler.Api`，Release 配置又没有该包引用，于是出现 CS0246。逐项目构建没有这个问题（CI 也按项目构建）。

插件包（`package.json`、README、SDK 依赖）会复制到宿主输出目录；宿主的插件发现与加载逻辑会把它们和外部插件一样同步到本地插件目录。

创建可分发的 Windows x64 目录：

```powershell
dotnet publish src/ExusiAI.Desktop.Avalonia/ExusiAI.Desktop.Avalonia.csproj `
  --configuration Release `
  --runtime win-x64 `
  --self-contained true `
  -p:PublishSingleFile=false `
  --output artifacts/ExusiAI-win-x64
```

## 质量保证

仓库不只依赖单测，还提供会启动真实宿主的**行为验收**：

| 脚本 | 作用 |
| --- | --- |
| `scripts/verify-acceptance.ps1` | 逐项目构建、跑单测、用隔离数据根启动真实宿主，校验插件全部 Running、真实用户数据未改动、崩溃日志零增长 |
| `scripts/release-startup.ps1` | 对 Release 产物做多轮启动测量，输出 median/P90/min/max 与逐轮 CSV |
| `scripts/plugin-cycle.ps1` | 通过真实界面开关反复启停单个插件，采样私有内存、句柄、线程与 GDI/USER |
| `scripts/memory-matrix.ps1` | 主题切换、看板、托盘、插件管理的循环压力与资源采样 |
| `scripts/longrun-soak.ps1` | 长时间运行，周期性触发课堂动作而非空转 |
| `scripts/stress-window.ps1` | 关窗重开循环，记录窗口耗时与失败次数 |

所有脚本都使用**隔离数据根**（`artifacts/testdata/...`）启动宿主，不会写入或替换真实用户目录。
实测数据与已知问题记录在 [`.plan-mode/REPORT.md`](.plan-mode/REPORT.md)。

### 已知问题

- 插件反复启用/禁用会累积原生资源：ClassIsland 连续启停 50 次后，后半程私有内存仍增长约 13 MB、句柄约 43 个。功能不受影响，但尚未定位到持有者。
- 主窗口首次可交互约 4.0 s，超过 3 s 目标；瓶颈是 ClassIsland 会话同步启动段（约 2.5 s）。

## 代码边界

| 项目 | 职责 |
|---|---|
| `ExusiAI.Extension.Abstractions` | 稳定、无 UI 依赖的包模型与生命周期协议 |
| `ExusiAI.Extension.Runtime` | 不可信清单的发现/验证、加载上下文和生命周期 |
| `ExusiAI.Extension.SDK` | 面向扩展作者的可选辅助 API |
| `ExusiAI.Extension.Avalonia` | 仅供 Avalonia 插件使用的页面 / 托盘 / 会话控制契约 |
| `ExusiAI.Theme` | 与 UI 框架无关的主题选择和设计令牌 |
| `ExusiAI.Infrastructure` | 本地路径、设置、日志和 Windows 适配器 |
| `ExusiAI.Desktop.Avalonia` | Avalonia 表现层和唯一组合根；内嵌 ClassIsland 会话 |

WPF 时代的 `ExusiAI.Desktop`、`ExusiAI.Extension.Wpf`、`ExusiAI.FileViewer.*`、`ExusiAI.Marketplace` 与 ArkPets / 文件查看器插件已从当前 Avalonia 分支移除，不在本仓库中，也不再参与构建。

设计与安全说明见 [`docs/architecture`](docs/architecture)，包规范见 [`docs/package-spec/package-manifest.md`](docs/package-spec/package-manifest.md)。ClassIsland 集成与上游改动记录见 [`docs/classisland/upstream-patches.md`](docs/classisland/upstream-patches.md)。

## 明确不包含

当前 Preview 不包含真实在线市场、云同步、AI/OCR、账号、遥测、自动更新或安装器。

## 开源许可证

本项目整体以 [GNU General Public License v3.0 only](LICENSE)（SPDX: `GPL-3.0-only`）发布。ClassIsland 原生运行时及集成保留其原作者、贡献者及许可证声明；详情见插件内的 `THIRD_PARTY_NOTICES.md`。参与开发前请阅读 [贡献指南](CONTRIBUTING.md)。
