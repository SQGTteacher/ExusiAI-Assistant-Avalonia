# ClassIsland 上游改动记录

ExusiAI 以**源码复用**方式在宿主进程内运行 ClassIsland（`third_party/ClassIsland`），而不是打包或启动 `ClassIsland.exe`。
为了让原版在嵌入模式下可用，对上游做了最小改动；本文件是唯一的改动清单，升级上游时必须逐条重新核对。

原则：

- 只加不删，默认行为保持上游原样（新增 API 默认 `null` 时等价于原逻辑）；
- 改动必须能被注释解释清楚“为什么嵌入宿主需要它”；
- 不修改上游的许可证、程序集名、命名空间或公开类型语义。

## 改动清单

| 文件 | 类型 | 原因 |
|---|---|---|
| `ClassIsland/EmbeddedHostOptions.cs` | 新增 API | 嵌入宿主需要区分“会话窗口”和“宿主自己的窗口” |
| `ClassIsland/App.axaml.cs` | 行为修正 | 挂起会话时不关宿主窗口；嵌入 Stop 防护、Restart 参数转发、`-r` 恢复与恢复窗关闭语义 |
| `ClassIsland/Services/WeatherService.cs` | 通知补充 | `LastWeatherInfo` / `IsWeatherRefreshed` 发出属性变化通知，设置页在停留期间可实时刷新状态 |
| `ClassIsland/ViewModels/SettingsPages/WeatherSettingsViewModel.cs` | 行为修正 | 可视期订阅、后台通知切 UI 线程、离开退订；只重算展示状态 |
| `ClassIsland/Views/SettingPages/WeatherSettingsPage.axaml.cs` | 行为修正 | `Loaded` / `Unloaded` 单次接入和释放 VM 的可视期订阅 |
| `ClassIsland/Views/RecoveryWindow.axaml.cs` | 行为修正 | 嵌入模式关闭恢复窗后继续启动正常会话，不再落入被嵌入模式忽略的上游 Stop |
| `ClassIsland/AssemblyInfo.cs` | 测试可见性 | 仅向 `ExusiAI.ClassIsland.Tests` 暴露可注入 UI 调度器的测试构造 |
| `ClassIsland/Helpers/ShellFolderHelper.cs` | 行为修正 | 提权/受限宿主里打开目录失败 |
| `platforms/ClassIsland.Platforms.Windows/Services/DesktopService.cs` | 行为修正 | 开机启动项应指向 ExusiAI，而不是 ClassIsland |
| `ClassIsland/Views/SettingPages/GeneralSettingsPage.axaml` | 文案 | 设置项名称改为“随 ExusiAI 启动” |
| `ClassIsland/Views/SettingsWindowNew.axaml.cs` | 新增方法 | 宿主直接切换设置页；嵌入时导航交宿主、对话框挂宿主窗口、转发重启命令 |
| `ClassIsland/Views/SettingsWindowNew.axaml` | 命名 | 给“需要重启 / 更多”操作区 `TitleBarActions` 名字，宿主随导航一起搬家 |
| `ClassIsland/Views/SettingPages/RefreshingSettingsPage.axaml.cs` | 行为修正 | 嵌入时“退出”按钮只提示，不再调用会结束宿主的 Stop |
| `ClassIsland.Core/ThemeBase.axaml` | 尺寸 | 设置容器宽度收窄到 720，适配嵌入窗口 |

### 1. `EmbeddedHostOptions.ShouldCloseForEmbeddedSession`

```csharp
public Func<Avalonia.Controls.Window, bool>? ShouldCloseForEmbeddedSession { get; set; }
```

`StopSessionAsync` 默认关闭会话期间打开的所有窗口。嵌入宿主的主窗口也在 `DesktopLifetime.Windows` 里，
如果一并关闭，`OnExplicitShutdown` 会让整个宿主进程退出（实测表现：禁用 ClassIsland 插件后宿主直接消失）。
新增回调让宿主声明哪些窗口不属于会话：

```csharp
EmbeddedOptions.ShouldCloseForEmbeddedSession = static window => window is not MainWindow;
```

为 `null` 时完全保持上游行为（关闭全部窗口）。

### 2. `App.axaml.cs` 的挂起窗口过滤

```csharp
foreach (var window in DesktopLifetime?.Windows.ToArray() ?? [])
{
    if (EmbeddedOptions?.ShouldCloseForEmbeddedSession?.Invoke(window) == false)
        continue;
    ...
}
```

配套第 1 条：只有回调判定属于会话的窗口才被关闭。

### 3. `ShellFolderHelper.OpenDirectory`

原实现直接 `Process.Start(explorer.exe)`：在提权进程里会返回 `0xc0000142`，在受限宿主里 ShellExecute 也可能被拒。
改为优先 `SHParseDisplayName` + `SHOpenFolderAndSelectItems`（交给已在运行的资源管理器），
失败再退回 `UseShellExecute`；两者都失败时抛出带完整路径的 `IOException`，让用户至少能手动打开。

### 4. `DesktopService` 开机启动项

原实现把启动项写成 `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\ClassIsland.lnk`，
在 ExusiAI 里会单独拉起一个 ClassIsland 进程。改为：

- 启动项文件：`ExusiAI.lnk`（`AppBase.ExecutingEntrance` 即宿主 exe，参数 `--autostartup`）；
- 启用时删除旧的 `ClassIsland.lnk`，避免重复启动。

宿主设置页的“开机自启动”与 ClassIsland 设置页的“随 ExusiAI 启动”读写同一个 `ExusiAI.lnk`，状态天然一致。

### 5. `GeneralSettingsPage.axaml`

设置项标题由“开机自启”改为“随 ExusiAI 启动”，说明改为“开机时自动启动 ExusiAI（信息岛随主程序一起启动）”，
与第 4 条的实际行为一致。

### 6. `SettingsWindowNew.NavigateTo`

```csharp
public Task NavigateTo(SettingsPageInfo? info, Uri? uri = null) => CoreNavigate(info, uri);
```

宿主需要把 ClassIsland 的设置嵌入自己的页面容器，原公开 API 只有 `Open()`（会弹独立窗口）。

### 7. `ThemeBase.axaml` 的 `SettingsContainerWidth`

`960` → `720`：嵌入窗口宽度通常小于 ClassIsland 独立窗口，960 的容器会横向溢出。

### 8. `SettingsWindowNew` 的嵌入导航 / 对话框 owner / 重启命令

设置内容搬到宿主页面后，原 `SettingsWindowNew` 只是 `Content` 为占位 `TextBlock` 的窗口。
以下 API 都只在宿主设置相应属性时生效，为 `null` 时行为与上游一致：

- `EmbeddedNavigationHandler`（`Func<string?, Uri?, Task>?`）：设置后 `Open()`、`Open(string, Uri?)` 以及经 `OpenUri(Uri)`
  的调用都交给宿主设置页处理，不再 `Show()` 占位窗口；宿主切回设置页后再直接调用 `NavigateTo`。
- `EmbeddedHostTopLevel`：设置后 `ShowRestartDialog`、诊断导出/快捷方式选择器、`CommonTaskDialogs`、
  `DataTransferWindow`、`JoinManagementDialog` 的 owner 改成宿主主窗口（`DialogWindow` 仍用原来的 `Window` 重载）。
- `RequestRestart()`：宿主转发 `SettingsPageBase.RequestRestartCommand` 时复用同一条确认/重启流程。
- `SettingsWindowNew.axaml` 给按钮栈 `x:Name="TitleBarActions"`。宿主把原本被跳过的标题栏里的
  “需要重启”按钮和“更多”菜单（实验性功能、数据迁移、诊断、重启到恢复模式等）搬到嵌入页顶部，离开时放回原位。

### 9. `App.axaml.cs` 的嵌入生命周期补丁

- `Stop()`：`EmbeddedOptions != null` 时只记录 warning 并返回。上游页面（如 `RefreshingSettingsPage`）直接
  调用 `Stop()` 不会再关掉整个 ExusiAI 宿主；独立运行行为不变。
- `EmbeddedRestartArguments` 属性：嵌入的 `Restart(...)` 在触发 `EmbeddedRestartRequested` 前保存原始参数，
  宿主据此拼装继任进程参数；不会把之前进程消费过的 `-m`/`-r` 带到之后的普通重启。
- `SaveEmbeddedStateForRestart()`：重启专用的非破坏性预提交保存。它保持生命周期、服务、计时器、窗口
  全部运行，不触发 `AppStopping`，按严格挂起的同一顺序和同样四项状态调用 Settings、Automation、Profile、
  Components 的保存；每项单独捕获并汇总抛 `AggregateException`，调用方可据此取消候选择并保持完整旧宿主。
  已挂起或尚未到在线阶段的会话与严格挂起一样无需保存，直接返回；原先会停止服务后才抛异常的
  `SuspendEmbeddedAsyncForRestartAsync()` 已删除，`SuspendEmbeddedAsync()` 仍是普通挂起入口。
- `IsEmbeddedSessionSuspended`：只读暴露普通挂起状态。
- `ApplicationCommand.Recovery` 分支不再要求 `EmbeddedOptions is null`：宿主带 `-r` 重启后可弹出 `RecoveryWindow`
  （存储页的“恢复备份”依赖它进入恢复模式）。显示后立即把 `Recovery` 置回 `false`，保证同一进程只消费一次。
- 嵌入模式关闭恢复窗改为 `ResumeEmbeddedAfterRecoveryAsync()`：该窗口的 `Closed` 调它继续正常 `StartSessionAsync`，
  不再调用在嵌入模式下是 no-op 的 `Stop()` 而停在半初始化状态；恢复标志已消费，不会再次弹恢复窗。
  `MarkEmbeddedHostShuttingDown()` 由宿主在开始最终停机前调用，此后恢复窗随宿主关闭时不再重启会话。

 > 宿主侧配套：`ClassIslandSettingsPage` 实现 `IPageActivated` 并在 `RestoreUpstream` 清空静态缓存，
 > 使禁用插件后恢复、LRU 淘汰后重进都能重新挂载；原 Window 的 3 个 `CommandBinding` 在宿主根 Grid 补齐。
 > 宿主重启采用无窗口的 candidate-armed 协议，不再先跑完整候选：旧实例先预存宿主设置并冻结主窗口（此时
 > 仍完整可用），拉起带唯一 `-m` 与内部握手环境变量的候选。候选在 `Program.Main` 中、任何 AppSettings、
 > ClassIsland、插件、统计或窗口初始化**之前**发 armed 并阻塞 `WaitAny(Mutex, cancel)`；armed 是“准备且
 > 正在等锁”的候选回执，不是 UI ready。候选不做 25ms 轮询；旧实例最多等 30 秒并观察提前退出，返回 Armed
 > 前复核仍存活。提前退出或超时只发 cancel（候选自行在初始化前退出），给 2 秒宽限仍未退才 Kill，随后
 > 恢复窗口/错误；旧实例不摘页、不停会话、不释放 Mutex。armed 后旧实例调用
 > `SaveEmbeddedStateForRestart()` 严格保存 ClassIsland 四项状态；任一异常就取消候选并保留 Running、服务与
 > 页面完整，旧宿主仍零破坏。
 > 仅 armed、严格保存成功、且提交前再次复核候选仍存活才发 commit，这是不可回滚点。随后旧实例不调用会
 > 停服务并可能吞异常的 Suspend/strict Suspend，而走 `RequestExitAfterRestartCommit()`（跳过已完成的重复保存）
 > → `BeginShutdown` 的 `TryPrepareForShutdown` 摘页并置 Stopping → 6 秒兜底与 `desktop.Shutdown` →
 > `desktop.Exit` 再摘页、`sessionHost.BeginShutdown`、`StopRuntime`。刻意不在 `desktop.Exit` 回调里提前
 > Release Mutex：回调返回时旧进程/服务收尾可能还没结束，提前释放会让候选在旧进程仍活时开始初始化。
 > 旧进程一直持有到真正终止，由 OS 将 Mutex 标为 abandoned；候选的 `WaitAny` 捕获
 > `AbandonedMutexException` 并获得临时所有权，只有 commit 已置位才返回 Acquired 继续正常 App 启动，
 > 未见 commit 则立即归还原主并退出（在任何 App 初始化之前）。cancel 先到同理自行退出。旧进程在提交前死亡
 > 会遗弃 Mutex，候选因未见 commit 同样退出；提交后终止时遗弃 Mutex，候选才可接续。原先提前显式释放的
 > `ReleaseSingleInstanceMutexForRestart` 已删除。30 秒只约束等待 armed；提交后候选一直阻塞等锁，不设第二次超时。
 > 普通退出路径的 `TryPrepareForShutdown` 只在“保存失败且状态仍 Running、页面仍完整”时返回 false 供重试；
 > 一旦保存成功切到 Stopping/开始摘页，即使个别摘页或 Dispose 报错，也把详情写入 error 并返回 true，调用方
 > 必须继续退出，不能把半停机窗口留在前台。
 > 提交后的真实残余：commit 只证明候选已 armed 且旧状态保存成功，并不证明候选的完整 App/插件初始化一定
 > 成功；此时候选拿到锁后启动失败无法回滚旧实例。旧进程若在退出清理中超过既有 6 秒看门狗被 Kill，候选凭
 > commit 接受被遗弃的 Mutex 接续，旧清理可能未完整收尾。
 > `--data-root <路径>` 在 `AppPaths` 之前解析为进程级 `EXUSIAI_DATA_ROOT` 并随重启保留；归一化根的
 > SHA-256 派生隔离互斥名，无该环境根时仍用原互斥名。
> 显式隔离根下宿主设置与日志的临时 fallback 也改为该根内 `fallback/`，不再读写默认实例共享的 `%TEMP%\ExusiAI`。

### 10. W4.2 设置页 UI 修补（S05–S25）

只改页面展示、文案、可访问名称和从属项禁用逻辑；不改设置模型、授权流程、天气/提醒算法。
未做的部分：S15 组件页重做与 S23 主题切换/恢复重做留待后续；S23 本批只统一首次须知布局并补充嵌入主题说明。
（后续：S15 的组件实例统计与 S23 的主题启用原子事务见第 12、13 节；第 10 节仍只记录原 UI 修补。）

- `Views/SettingPages/GeneralSettingsPage.axaml`：把启动相关项（随 ExusiAI 启动、URL 协议、启动界面）归入「启动」，
  后续归入「行为」「安全」「界面」，只移动 XAML 节点，不改变选项和默认值。
- `Views/SettingPages/ClockSettingsPage.axaml`：读数和精确时间说明区分本地系统时钟、时间服务器及时间偏移；
  时间读数用等宽字体，偏移说明写出正负方向和单位；不使用服务器时间时隐藏「立即同步」及同步状态。
- `Views/SettingPages/StorageSettingsPage.axaml`：页首及手动备份、恢复说明明确只管理 ClassIsland 的
  Config、Profiles 和 Settings.json，不含 ExusiAI／插件数据。
- `Views/SettingPages/PrivacySettingsPage.axaml`、`.axaml.cs`：开关补自动化名称；`Loaded`/`Unloaded`
  用 `_isSubscribed` 守卫，重复触发不会重复订阅。政策全文、默认值和统计行为不变。
- `Views/SettingPages/RefreshingSettingsPage.axaml`：定期翻新关闭时禁用范围项与下方通知选项；迎新模式关闭时
  禁用通知标题、通知内容、重置和测试按钮，并显示保留原值的说明；没有清空或改写任何绑定值。
- `Views/SettingPages/AppearanceSettingsPage.axaml`、`.axaml.cs`：基本外观增加「恢复默认」（只恢复 6 个基本项：
  缩放 1.0、背景颜色、不透明度 0.5、圆角 8.0、行间隔 5.0、关闭分体）；滑块旁用等宽读数显示值和单位；
  行间隔补 px；完整字体名换行显示；字体预览紧贴字体与字号设置。
- `Views/SettingPages/WindowSettingsPage.axaml`、`.axaml.cs`：锚点区改为可换行的两列布局；六个锚点补
  ToolTip 与自动化名称，读回当前选中的锚点；向右/向下偏移补 px 与显示器回退说明。定时刷新从构造函数
  移到 `OnLoaded` 创建/启动，`OnUnloaded` 停止，避免离屏计时与重复订阅。
- `Views/SettingPages/NotificationSettingsPage.axaml`：未选择提醒提供方时显示主从详情占位。
- `Views/SettingPages/WeatherSettingsPage.axaml`、`.axaml.cs`、`ViewModels/SettingsPages/WeatherSettingsViewModel.cs`：
  区分无数据占位、上次更新时间、最近缓存提示、30 分钟以上缓存可能过期及刷新失败（保留旧缓存）；无数据时
  提供刷新按钮和加载环。页面 `Loaded` 时才订阅 `IWeatherService.PropertyChanged`、天气设置属性变化和
  `Settings` 实例替换，重复显示不叠加；后台通知经 `Dispatcher.UIThread.Post` 重算状态，`Unloaded` 退订并
  用代际号丢弃已排队的旧回调。停留期间按缓存更新时间用 `TimeProvider` 定时器在跨过 30 分钟时重算，
  离页即 Dispose；更新后的成功缓存按 `UpdateTimeUnix` 清掉旧 `_lastRefreshError`，显式刷新成功也清除。
  仅展示层状态变化，不调用或改动 `WeatherService` 的缓存/联网/过期算法；
  `WeatherService` 只补发属性通知，便于 `LastWeatherInfo`/`IsWeatherRefreshed` 变化即时进入同一条展示路径。
- `Views/SettingPages/PluginsSettingsPage.axaml`、`.axaml.cs`、`ViewModels/SettingsPages/PluginsSettingsPageViewModel.cs`：
  标题和说明区分 ClassIsland 插件与宿主插件；页面名改为「ClassIsland 插件」；插件源失败显示可关闭的 Error
  InfoBar 与重试；列表为空或未选择时隐藏/替换详情并给出说明。
- `Views/SettingPages/AutomationSettingsPage.axaml`：方案为空时说明并提供已有的添加自动化入口；未新增引擎状态展示。
- `Views/SettingPages/AutomationSettingsPage.axaml`、`ThemesSettingsPage.axaml`、`PluginsSettingsPage.axaml`：三处首次须知
  正文改为 `MaxWidth=560`、左右留白、文段左对齐并自动换行，外层 `ScrollViewer` 禁止横向滚动、短窗纵向可滚动；
  原风险文案、链接、同意按钮的 Click/Command 和授权流程未改，不会自动同意。
- `Views/SettingPages/AboutSettingsPage.axaml`：浅色横幅底部增加 92px 高的深色遮罩，标题固定为白色，
  保留横幅、版本、链接、致谢、许可；深浅主题标题对比度不再依赖横幅位图。

### 11. N8 嵌入主题单写者

`ClassIsland/Services/ThemeService.cs` 原有 `SetEmbeddedHostTheme(int? themeMode, Color? primary)` 作为宿主覆盖入口；
本次把 `SetTheme(themeMode, primary)` 改为始终先记录 native 偏好，若 `hostThemeMode` 非空则直接返回，绝不在嵌入覆盖期间
重写 `RequestedThemeVariant`、Fluent 强调色等生效值。`hostThemeMode == null` 时与原版完全一致；`SetEmbeddedHostTheme(null, null)`
会清除覆盖并立刻回到最近一次记录的原生主题。未修改 `IThemeService` 接口。

宿主侧（`src/ExusiAI.Desktop.Avalonia/ThemeService.cs`）在 `Apply(HostTheme)` 写完宿主自己的 `RequestedThemeVariant`、
Fluent 强调色和色票后调用 `ApplyToEmbeddedClassIsland()`：用 `IAppHost.TryGetService<IThemeService>()` 取到
`ClassIsland.Services.ThemeService` 后调用 `SetEmbeddedHostTheme(mappedMode, BrandAccentColor)`。映射为
跟随系统 0、浅色 1、深色 2，强调色固定为宿主品牌色 `#7C6CF0`。服务尚未由 DI 创建时直接跳过；异常只记日志，不影响宿主主题。
`src/ExusiAI.Desktop.Avalonia/App.axaml.cs` 的 `EmbeddedStarted`（覆盖首次启动与会话 Resume 后的再次启动）在
`sessionHost.OnSessionReady()` 后再次调用同一个方法，抵消上游 `MainWindow` 在启动时按自身偏好调用的 `SetTheme`。
因此宿主 `ThemeService` 是唯一主动写入生效主题/强调色的入口；ClassIsland 原设置页仍可编辑并保存独立偏好。

`ViewModels/SettingsPages/AppearanceSettingsViewModel.cs` 新增只读 `IsEmbedded`（`Application.Current is ClassIsland.App`
且 `EmbeddedOptions != null`），`Views/SettingPages/AppearanceSettingsPage.axaml` 在「主题」区显示说明：
嵌入时跟随 ExusiAI、在宿主「设置 → 外观」修改会立即同步，本页的修改仅保存为 ClassIsland 独立偏好、嵌入运行时不生效、
独立启动 ClassIsland 时才生效；不隐藏或禁用原选项。独立模式没有提示，仍走上游主题行为。

### 12. S15 组件实例统计

- `ClassIsland.Core/Models/Components/ComponentProfileMetrics.cs`（新增）：`CountInstances` 从当前 `ComponentProfile.Lines`
  的 `Children` 递归统计已加载的 `ComponentSettings`；容器自身计 1，不按 `HideOnRule`／可见性过滤，同一实例被多个分支引用
  时分别计数（路径级引用比较只防环）。`CreateSummary` 生成「已用 N 个组件实例 · 组件库 M 类可用」。
- `ClassIsland/ViewModels/SettingsPages/ComponentsSettingsViewModel.cs`：新增 `ComponentUsageSummary` 与
  `RefreshComponentUsageSummary()`；N 来自当前方案统计，M 来自 `ComponentRegistryService.Registered.Count`。
- `ClassIsland/Views/SettingPages/ComponentsSettingsPage.axaml`：在组件方案标题区域以自动换行的标题行展示统计文案，
  保留原说明、配置控件、拖放/容器行为、组件库的 `WrapPanelAutoResizeBehavior` 和独立底栏，不删控件、不缩字体。
- `ClassIsland/Views/SettingPages/ComponentsSettingsPage.axaml.cs`：在 `AttachedToVisualTree` 订阅、
  `DetachedFromVisualTree` 退订 `ComponentsService.CurrentComponents`、`CurrentComponents.Lines`、各行／容器的 `Children`、
  `ComponentSettings.Settings` 以及 `ComponentRegistryService.Registered`。结构变化时先注销旧的集合／属性观察者，再从当前对象图
  重挂并重算，切换方案与离开页面均不会留下订阅；空方案／0 注册照常显示 0。

### 13. S23 主题启用原子事务

- `ClassIsland.Core/Models/XamlTheme/XamlThemeEnableTransaction.cs`、`XamlThemeChangeResult.cs`（新增）：纯事务逻辑。
  先快照 `EnabledThemes` 顺序；启用追加在末尾、关闭只移除目标而保留其余顺序；关闭最后一个主题直接拒绝。
  修改→重载校验→保存作为一个事务；候选异常／主题 `IsError` 时恢复原列表并重新加载原样式、再保存原 `EnabledThemes.json`；
  原样恢复也失败时退回已知内置 `classisland.fluent` 并保存，结果用中文携带候选错误、回滚错误和回退说明。
- `ClassIsland.Core/Abstractions/Services/IXamlThemeService.cs`：additive 新增 `SetThemeEnabledAsync(string, bool)`。
- `ClassIsland/Services/XamlThemeService.cs`：实现只允许在 UI 线程进入、`SemaphoreSlim(1,1)` 非阻塞占位（重入／双击返回忙碌结果）；
  事务期间暂时抑制 `EnabledThemes.CollectionChanged` 的自动写盘，只在候选成功、原样恢复成功或 Fluent 回退成功时显式保存最终列表，
  普通排序／下载的自动保存行为不变。事务立即调用真实 `LoadAllThemes()`，扫描所有已启用主题的 `IsError`／缺失和抛出异常并生成具体错误；
  加载成功会清掉旧的 `IsError`，每次重载前重置 `IsLoaded`；根元素不是 `Styles` 时抛错并进入既有 `IsError` 显示路径。
- `ClassIsland/Views/SettingPages/ThemesSettingsPage.axaml.cs`：`ToggleButtonIsThemeEnabled_OnIsCheckedChanged` 改走原子方法，
  页面用重入守卫防止双击并在结束后按实际 `EnabledThemes` 校正开关、重建合并主题列表；拒绝提示用 Warning，候选失败／回滚／回退都显示
  具体中文错误。原主题下载、市场、排序与主题引擎逻辑保留。

## 升级上游的核对步骤

1. `git diff -- third_party` 确认上述文件仍只有这些改动；
2. 若上游已自行修复同类问题（例如启动项、ShellExecute），删除对应 patch 并更新本文件；
3. 重新验证：禁用 ClassIsland 插件后宿主进程存活、信息岛消失；重新启用后岛恢复；
4. 更新 `docs/classisland/avalonia-progress.md` 中的兼容说明。
