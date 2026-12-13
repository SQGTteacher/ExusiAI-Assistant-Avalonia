# Avalonia 迁移记录

## 架构

ExusiAI 的 Avalonia 宿主不再是"仿制 ClassIsland"，而是**直接继承 ClassIsland 的应用基类**：

- `App : ClassIsland.App`（`ClassIsland.App` 继承 `ClassIsland.Core.AppBase`，后者继承 Avalonia `Application`）。
- `App.axaml` 根元素为 `ci:AppBase`，直接合并 ClassIsland 的样式与资源（`avares://ClassIsland/...`）。
- `Program` 走 ClassIsland 的嵌入式模式（`EmbeddedHostOptions`），跳过单实例互斥、Sentry、更新器与 x86 检查。
- 平台服务由 `ClassIsland.Platforms.Windows` 注册。
- ClassIsland 会话（DI 容器、配置、插件、信息岛、课表、自动化）由 `App.StartSessionAsync()` 启动，ExusiAI 只负责宿主生命周期。

因此 ExusiAI 里**没有任何 ClassIslandConfig / ClassIslandEngine / ClassIslandIsland 之类的仿制代码**，信息岛与设置界面全部是原版实现。

## 关键坑

1. **XAML 加载时机**
   Avalonia 的 XAML 编译器只要发现类型里没有 `AvaloniaXamlLoader.Load(this)`，就会把加载注入构造函数；
   构造函数运行在 `AppBuilder` 设置 `Application.Current` 之前，`FluentAvaloniaTheme` 初始化系统资源会空引用。
   ClassIsland 的做法是类型内（`Initialize`）显式调用 `AvaloniaXamlLoader.Load(this)`。宿主必须保留一个同类调用，
   让加载发生在 `Initialize`，而不是构造函数。

2. **平台服务的 internal setter**
   `ClassIsland.Platforms.Abstractions.PlatformServices` 的属性是 `internal set`，只对 `ClassIsland`/`ClassIsland.Core`/`ClassIsland.Desktop` 开放。
   宿主程序集需要在 `AssemblyInfo.cs` 里补一条 `InternalsVisibleTo("ExusiAI.Desktop.Avalonia")`。

3. **TFM**
   `ClassIsland.Platforms.Windows` 目标 `net8.0-windows10.0.19041`，宿主必须使用同一 TFM，否则 `NU1201`。

4. **窗口基类与居中**
   主窗口用 `ClassIsland.Core.Controls.MyWindow`（FluentAvalonia `AppWindow`）。
   `AppWindow` 会忽略 `WindowStartupLocation`，手动设置 `Position` 也会被 Show 覆盖，所以默认以最大化启动。

5. **NavigationView 的 pane 不绘制背景**
   侧栏背景要由外层容器提供；内容底板放在 `NavigationView` 的 Content 里，随内容区移动，不要假设固定侧栏宽度。

6. **开发构建水印**
   `MyWindow` 在 Debug 构建会给窗口加 `DevelopmentBuildAdorner`，嵌入宿主时会挡住内容。
   上游已加 `MyWindow.ShowDevelopmentBuildAdorner` 开关，宿主置 false。

7. **主题跟随会让嵌入界面不可读**
   ClassIsland 的 `ThemeService` 在会话启动时按它自己的设置覆盖 `Application.RequestedThemeVariant`，
   并把 `FluentAvaloniaTheme.PreferSystemTheme` 切回跟随系统。外壳如果自己实现"浅色/深色"切换，
   会出现"内容区被换成浅色令牌、Fluent 控件仍是深色文字"的混合状态，实测白字白底、人类不可读。
   当前外壳固定深色（`MainWindow` 上 `RequestedThemeVariant="Dark"`，`EnableMicaWindow="False"`，
   根 Grid `#F21B1B23`、内容底板 `#FA24242E`），不再提供浅色主题。

## 现状与后续

- 已完成：宿主启动、ClassIsland 会话启动/挂起/恢复、信息岛显示、原版设置嵌入主窗口、主界面导航、
  Avalonia 插件契约（`ExusiAI.Extension.Avalonia`）、RollCall 插件迁移、ClassIsland 插件只保留托盘命令、
  插件启用/禁用真正驱动会话、插件启动失败自愈、日志目录回退。
- 待做：新 `_Avalonia` 仓库拆分与首次推送；真机验证卸载按钮、托盘图标、"打开目录"；
  CI 已改为按项目构建（solution 级 Release 构建对上游项目不可用，见 `upstream-patches.md` 与 README）。
