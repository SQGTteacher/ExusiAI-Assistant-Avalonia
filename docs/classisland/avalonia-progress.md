# ExusiAI × ClassIsland（Avalonia）移植 — 进度、目标与要求

> 交接文档 · 分支 `feat/avalonia-native` · 当前阶段：Phase 2 已实现，剩仓库拆分与真机验收
> 相关文档：`docs/classisland/avalonia-migration.md`（架构细节与迁移坑）、
> `docs/classisland/upstream-patches.md`（上游改动清单）、`docs/classisland/port-report.md`

---

## 1. 项目目标

把 ClassIsland 以**真实插件**形式并入 ExusiAI：信息岛、课表、设置全部在 ExusiAI 进程内运行，**不启动 ClassIsland 原版 exe**。
宿主已从 WPF 迁移到 **Avalonia**（11.x + FluentAvalonia）。ClassIsland 源码位于 `third_party/ClassIsland`，不联网拉取仓库代码。

---

## 2. 硬性要求（用户原话整理）

1. **"尽可能少地写代码，认真分析总结两侧的项目结构，确认哪些代码由于重复不需要自己编写"**
2. **"所有 ui 风格复制粘贴 classisland 本体，不允许重写信息岛的 ui 板块代码"**
3. **"宿主源码不出现 ClassIslandConfig / ClassIslandEngine / ClassIslandIsland 等而不是插件，插件内需要的话必须正常使用源码和原生 api 保证迁移可行性"**
4. **"改动不着急提交到目前指向的仓库，我准备开一个新仓库单独做 avalonia 的版本"**（新仓库命名 ≈ 现有名 + `_Avalonia`）
5. **"现在的插件中暂时删除 arkpets 和文件查看器……点名器你可以评估一下"**（ArkPets / FileViewer 已归档，RollCall 已迁移到 Avalonia）
6. **"在启动 exusiai 时启动插件的时候如果出现启动错误需要自动检查日志……弹出报错窗口提供复制日志入口……并留存插件启动日志"**
7. **"现在的主界面 ui 排布啥的自己改一改，有点难看而且全屏后显示效果也不适配"**
8. **"现在的小托盘图标也有问题"** → 托盘图标需检查修正。
9. **"我想让 classisland 实现如图将设置项嵌入进去"** → ClassIsland 设置必须能嵌入主窗口显示。
10. **"现在禁用插件操作仍然无效，尝试优化逻辑"** → 插件启用/禁用必须真正驱动运行时。
11. **"记得添加插件卸载按钮，卸载后直接删除插件即可"**
12. 数据/备份目录的"打开目录"按钮必须可用。
13. 关闭主窗口后进程必须退出，不能残留后台进程。
14. 回复使用简体中文；发现问题直接修，不要停下来等指示。
15. **"ui风格回退，现在人类不可读"** → 放弃浅色主题切换，固定深色；插件状态页这类重复入口直接删除。

---

## 3. 架构与关键决策

### 3.1 宿主继承 ClassIsland
- `src/ExusiAI.Desktop.Avalonia/App.axaml.cs`：`public partial class App : global::ClassIsland.App, IAppHost`。
- `ClassIsland.App` 是 public 且未 sealed，宿主直接继承并复用其全部资源、样式、服务。
- `Initialize()` 中设置 `EmbeddedOptions = new EmbeddedHostOptions(dataDirectory, AppContext.BaseDirectory) { StartHidden = true }`。
- `EmbeddedOptions.ShouldCloseForEmbeddedSession = static window => window is not MainWindow;`：
  挂起会话时只关闭会话窗口，宿主主窗口保留（否则 `OnExplicitShutdown` 会把整个进程带走）。
- 保留 `KeepXamlLoadInInitialize()` 以阻止构造函数注入 XAML 加载。

### 3.2 程序入口
- `Program.cs`：单实例 mutex → `ActivatePlatforms()` → `ClassIsland.Program.AppEntry(...)` → `StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown)`。

### 3.3 数据目录
- 插件数据：`%LocalAppData%\ExusiAI\plugin-data\exusiai.classisland\data`
- 备份：`...\data\Backups`
- 旧路径 `%LocalAppData%\ExusiAI\classisland\host\data` 首次启动时迁移后保留；原版 `%AppData%\ClassIsland\Data` 不动。
- 宿主日志：`%LocalAppData%\ExusiAI\logs`（`exusiai-*.log`、`plugin-*.log`）；目录不可写时退化到 `%TEMP%\ExusiAI\logs`。
- 设置文件同样双目录：用户数据目录优先，失败退化到 `%TEMP%\ExusiAI`，读取取最新一份。

### 3.4 插件体系
- `ExtensionRuntime` + `PackageDiscoveryService`；共享程序集默认包含 `ExusiAI.Extension.Abstractions`、
  `ExusiAI.Extension.Avalonia`、`ExusiAI.Extension.SDK`（WPF 已移除）。
- `PackagePlatformInspector` 按 AssemblyRef 分类包：`Agnostic` / `Avalonia` / `Wpf`；WPF 包在 Avalonia 宿主下记 `[Warning]` 不加载。
- Avalonia 插件契约 `IAvaloniaExtension`：`GetPages()` 返回页面（`Func<Control>`），`GetTrayCommands()` 返回托盘命令；
  宿主在插件 `Running` 后才读取贡献。
- 会话控制 `IClassIslandSessionControl`（`AvaloniaExtensionHost.Session`）：`RequestRunning()` / `RequestSuspended()`；
  宿主用 `ClassIslandSessionHost` 把"应运行"意图与 ClassIsland 会话生命周期对齐（启动失败自动重试一次）。
- 插件失败恢复 `PluginRecovery`：记录 `plugin-<id>-<时间戳>.log`；非关键缺失时禁用再启用重载一次；
  仍失败则弹「插件启动失败」窗口，提供复制诊断与打开日志目录。

### 3.5 ClassIsland 设置嵌入
- `src/ExusiAI.Desktop.Avalonia/ClassIslandSettingsPage.cs`：等 ClassIsland DI 就绪后取出 `SettingsWindowNew` 的
  `NavigationView` 整块挂进主窗口导航项「ClassIsland 设置」。
- 只搬第 1 行设置本体，跳过窗口标题栏；`SettingsWindowNew` 是单例，内容被搬走后别处再 `Open()` 会看到空窗口。
- 上游为此加了 `public Task NavigateTo(SettingsPageInfo?, Uri?) => CoreNavigate(...)`，并把 `SettingsContainerWidth` 调小到 720。

### 3.6 主窗口（当前外观）
- `controls:MyWindow`，`Background="Transparent"`，`EnableMicaWindow="False"`，`RequestedThemeVariant="Dark"`；
  根 Grid `#F21B1B23`；内容底板 `#FA24242E` 圆角 10、Margin 8。
- 左右分栏：`NavigationView`（240 宽）只做导航列，内容放右侧 `Border`，避免 `NavigationView.Content` 的无限宽度约束。
- 卡片在代码里用固定配色（背景 `#26262D`、边框 `#3A3A44`），不依赖主题资源字典。
- `Closing` 保存几何后 `desktop.Shutdown()`。

### 3.7 托盘
- ExusiAI 自己持有托盘图标（`avares://ExusiAI.Desktop.Avalonia/Assets/tray.png`），点击显示主窗口。
- ClassIsland 的托盘在嵌入模式下隐藏，避免第二个空白图标。

### 3.8 主题（明确不做浅色）
- 外壳固定深色。ClassIsland 的 `ThemeService` 会在会话启动时按它自己的设置覆盖 `Application.RequestedThemeVariant`
  并把 `FluentAvaloniaTheme.PreferSystemTheme` 切回跟随系统，外壳自建浅色主题会出现"浅色底板 + 深色控件文字"的
  混合状态，实测不可读。相关教训已写进 `avalonia-migration.md`。

### 3.9 打开目录
- 上游 `ShellFolderHelper.OpenDirectory`：优先 `SHParseDisplayName` + `SHOpenFolderAndSelectItems`，
  失败退回 `Process.Start(UseShellExecute=true)`，仍失败抛带完整路径的 `IOException`。

---

## 4. 已完成进度（模块 × 状态 × 验证）

| 模块 | 状态 | 验证方式 |
|---|---|---|
| ClassIsland 会话在进程内启动 | 完成 | 日志 `ClassIsland session ready`，启动约 4 秒；信息岛渲染 |
| 原生信息岛显示 | 完成 | 全屏截图；无独立进程 |
| 设置嵌入主窗口 | 完成 | 截图：ClassIsland 设置导航 + 「基本」页完整渲染 |
| 插件启用/禁用真正驱动会话 | 完成 | 关闭插件 → 岛窗口消失、宿主存活；开启 → 会话恢复、3 个窗口回归 |
| 挂起不再带走宿主进程 | 完成 | `ShouldCloseForEmbeddedSession`；禁用后进程响应 |
| 插件失败分类（WPF → 跳过） | 完成 | 日志 `[Warning]`、无 `[Error]` |
| 插件失败自动重载 + 弹窗 | 完成 | 代码就绪；无失败场景实测 |
| 数据目录迁移到 plugin-data | 完成 | 目录存在、`Settings.json` 可写 |
| Avalonia 插件契约 | 完成 | `IAvaloniaExtension` + 3 个共享程序集 |
| RollCall 迁移 Avalonia | 完成 | 插件包可加载；页面/CSV/XLSX 导入逻辑保留 |
| ClassIsland 插件去掉重复状态页 | 完成 | 导航只剩「ClassIsland 设置」；托盘命令保留 |
| UI 回退为固定深色 | 完成 | 截图：深色可读，无白字白底 |
| 主界面布局/底板 | 完成 | 多轮整窗截图确认 |
| 关闭主窗口 → 进程退出 | 完成 | `CloseMainWindow` 后进程退出 |
| 单元测试 | 完成 | Core 9 / Theme 5 / Extension.Runtime 18，全绿 |
| CI 改为按项目构建 | 完成 | 本地跑通插件包校验 + 宿主产物检查 |

---

## 5. Phase 2 迁移内容（已提交）

Phase 2 已按 7 个提交落地（见下方历史），工作区干净。要点：

- 新增：`src/ExusiAI.Extension.Avalonia/`、`src/ExusiAI.Desktop.Avalonia/ClassIslandSessionHost.cs`、
  `ClassIslandSettingsPage.cs`、`AvaloniaExtensionCoordinator.cs`、`plugins/ExusiAI.Plugin.RollCall/RollCallPage.cs`。
- 删除：WPF 表现层（移至 `legacy/`）、`ClassIslandPage.cs`（宿主与插件的重复状态页）、`RollCallPage.cs`（迁到插件）、
  `FileViewerPage.cs`、`PluginPages.cs`、`Themes/Tokens.axaml`（主题回退后不再使用）。
- 测试：删除 `WpfTrayRegistryTests`，新增 `PackagePlatformInspectorTests`、`ExtensionRuntimeOptionsTests`、`ExtensionRuntimeTests`。

### 已提交的历史改动（分支内）

```
5a790c0 feat(avalonia): recover failing plugins and classify WPF-only ones
2e8a75b fix(classisland): surface embedded session failures and keep host consistent
0ebb490 fix(classisland): move plugin data under plugin-data and fix folder opening
384b29e feat(avalonia): host ClassIsland natively via AppBase inheritance
58fade3 chore: baseline before classisland plugin migration
```

---

## 6. 上游 ClassIsland 改动

完整清单见 **`docs/classisland/upstream-patches.md`**（7 个文件）。升级上游时按该文档逐条核对。

---

## 7. 已知问题与限制

1. **构建锁**：`ExusiAI.Desktop.Avalonia.exe` 被运行中进程占用时会 `MSB3027/MSB3021`，构建前必须先关闭程序。
2. **solution 级 Release 构建不可用**：`third_party/ClassIsland` 不在 `ExusiAI.sln` 里，MSBuild 会把这类引用退回 Debug 配置，
   Debug 常量下编译的 `#if DEBUG` 需要 Release 没有的包，出现 CS0246。用逐项目构建（README / CI 都按项目）。
3. **DSH 沙箱限制**：`ShellExecute` / `SHOpenFolderAndSelectItems` 在沙箱 job 里被拒；"打开目录"类按钮无法在沙箱内验证。
4. **卸载按钮**：代码编译通过，实际删除/刷新行为需在真机点一次确认。
5. **托盘图标**：已改为 avares URI，需在真机托盘区确认。
6. **安装的插件包是旧副本**：改插件源码后要把构建产物复制到 `%LOCALAPPDATA%\ExusiAI\packages\<id>\`，否则运行的是旧 DLL。

---

## 8. 待办计划

### P0 — 收尾
- [ ] 真机验证：卸载按钮、托盘图标、打开数据/备份目录、关闭窗口 ≤6s 退出。
- [ ] 把新构建的插件 DLL 同步到 `%LOCALAPPDATA%\ExusiAI\packages`。

### P1 — 仓库与发布
- [x] 版本号升到 `0.3.0-preview.1`（`Directory.Build.props`、`ManifestValidator.CurrentHostVersion`、插件 `package.json`）。
- [x] `.gitignore` 忽略 `legacy/`（归档含 732MB 分卷数据，不入库）。
- [x] 按逻辑拆分为 7 个 conventional commits（不推送）。
- [ ] 新建 `ExusiAI-Assistant-Desktop_Avalonia` 仓库并迁移。

---

## 9. 环境与操作手册

- **SDK**：.NET 9.0.318（根目录无 `global.json`；`third_party/ClassIsland/global.json` 要求 9.0.100 只影响上游目录内构建）。
- **构建**：
  ```powershell
  dotnet build src\ExusiAI.Desktop.Avalonia\ExusiAI.Desktop.Avalonia.csproj -c Debug
  dotnet build plugins\ExusiAI.Plugin.ClassIsland\ExusiAI.Plugin.ClassIsland.csproj -c Debug
  dotnet build plugins\ExusiAI.Plugin.RollCall\ExusiAI.Plugin.RollCall.csproj -c Debug
  ```
- **测试**：三个测试项目逐个 `dotnet test tests\<name>\<name>.csproj`。
- **启动**：`cmd /c start "" "src\ExusiAI.Desktop.Avalonia\bin\Debug\net8.0-windows10.0.19041.0\ExusiAI.Desktop.Avalonia.exe"`。
- **日志**：`%LocalAppData%\ExusiAI\logs\exusiai-*.log`，关注 `[Error]` / `[Warning]` / `ClassIsland session`。
- **截图**：`powershell -NoProfile -ExecutionPolicy Bypass -File artifacts\uia\screenshot.ps1 -Out <png>`；
  UIA 操作见 `artifacts/uia/uia.ps1`（`windows|nav|dump|click|toggle`）。
- **注意**：构建前确认 `Get-Process -Name ExusiAI.Desktop.Avalonia` 为空。

---

## 10. 新会话起步建议

1. `git status` 确认工作区；分支 `feat/avalonia-native`。
2. 验收纪律：**必须整窗截图**（标题栏与卡片右边界在图内），裁剪图不能作为布局判断依据。
3. 改默认页：`MainWindow.axaml.cs` 的 `ShowPage("home")`。
4. 构建前先关掉运行中的 ExusiAI，否则 exe 被锁。
5. 插件改完记得同步到已安装包目录，否则运行的是旧 DLL。
