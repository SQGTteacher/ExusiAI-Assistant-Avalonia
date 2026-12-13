# ExusiAI -> Avalonia 迁移映射表（历史快照）

> 归档说明：本表生成于 WPF → Avalonia 迁移**开始之前**，用于盘点当时 `src/` 与 `plugins/` 的 125 个文件。
> 迁移已完成，表中列为 `P3/P4`、`mapping.csv`、`plugins.csv` 的行都只是历史记录；
> 当前工程结构与进度见 `docs/classisland/avalonia-progress.md` 与 `docs/classisland/upstream-patches.md`。

生成时间: 2026-10-25 16:25:35
扫描范围: src/ 与 plugins/（排除 bin/obj）
文件总数: 125
有 UI/平台依赖: 37

## 区域统计

| 区域 | 文件 | High | Medium | Low |
|---|---|---|---|---|
| App | 33 | 2 | 2 | 29 |
| Other | 43 | 3 | 0 | 40 |
| Plugin.ArkPets | 12 | 0 | 0 | 12 |
| Plugin.ClassIsland | 8 | 0 | 0 | 8 |
| Plugin.Other | 8 | 0 | 0 | 8 |
| PluginSdk | 21 | 0 | 0 | 21 |

## 插件清单

| Id | 名称 | 版本 | 入口 | 有 XAML | cs 文件 |
|---|---|---|---|---|---|
| exusiai.ark-pets | ArkPets 桌宠 | 0.2.1 | ExusiAI.Plugin.ArkPets.dll / plugin | False | 11 |
| exusiai.classisland | ClassIsland | 1.1.0 | ExusiAI.Plugin.ClassIsland.dll / plugin | False | 7 |
| exusiai.file-viewer | 文件查看器 | 0.2.1 | ExusiAI.Plugin.FileViewer.dll / plugin | False | 2 |
| exusiai.roll-call | 课堂点名器 | 0.2.1 | ExusiAI.Plugin.RollCall.dll / plugin | False | 4 |

## 高风险文件

| 文件 | 区域 | 依赖 | 替代方案 | 阶段 |
|---|---|---|---|---|
| src\ExusiAI.Desktop\ExusiAI.Desktop.csproj | App | WinForms.Host | NativeControlHost 或独立进程 | P3/P4 |
| src\ExusiAI.Desktop\MainWindow.xaml.cs | App | WPF.Media;WPF.Interop;WinForms.Host;DWM;TrayIcon;Dispatcher | Dispatcher.UIThread | P3/P4 |
| src\ExusiAI.FileViewer.Desktop\FileViewerPage.cs | Other | WPF.Controls;WPF.Media;Print;Clipboard;Dispatcher | Dispatcher.UIThread | P3/P4 |
| src\ExusiAI.FileViewer.Desktop\VideoPreviewControl.cs | Other | WPF.Controls;Media;Dispatcher | Dispatcher.UIThread | P3/P4 |
| src\ExusiAI.FileViewer.Desktop\ViewerPackageProbe.cs | Other | Media | LibVLCSharp 或第三方播放器 | P3/P4 |

## 阶段
- P0: Avalonia 壳骨架与服务层复用
- P1/P2: 设计 token、控件库、窗口壳、设置页
- P3: 插件宿主与插件页迁移
- P4: 桌面集成（DPI/圆角/模糊/托盘/剪贴板/媒体/打印）与打包

完整清单: mapping.csv；插件清单: plugins.csv。

## Phase 2 完成记录（Avalonia 壳）

- 壳：FluentAvalonia + Dark + 自定义 Accent，`ExtendClientArea` 无边框窗口，标题栏按钮（最小化/最大化/关闭）与拖动、双击最大化。
- 导航：主分组（首页/插件工作台/控件库/软件设置）+ 下方“插件”分组（ClassIsland / ArkPets 桌宠 / 课堂点名 / 文件查看器）。
- 设置：ExusiAI 侧设置持久化到 `%LOCALAPPDATA%\ExusiAI\settings.json`（不可写时回退 `%TEMP%\ExusiAI`），含背板、置顶、窗口尺寸。
- ClassIsland 页：原版 9 组设置映射；可直接读写的项（`IsMainWindowVisible`、`IsCriticalSafeMode`、`IsSplashEnabled`、`Scale`、`Opacity`、`RadiusX`、`Theme`、`PrimaryColor`、通知/天气相关等）已写入 `%LOCALAPPDATA%\ExusiAI\classisland\Settings.json`，其余项暂存 ExusiAI 设置。
- ArkPets 页：读取 `%LOCALAPPDATA%\ExusiAI\arkpets\settings.json` 的 `ModelRoot` 并扫描模型目录，支持选择模型根目录。
- 托盘：TrayIcon（显示主窗口 / 退出），单实例 Mutex。
- 日志：每次启动独立日志，保留最近 10 次；设置页可打开日志目录并列出最近 5 个日志文件。
### ClassIsland 配置键映射（已接真实 Settings.json）

| 页面项 | ClassIsland 键 |
| --- | --- |
| 启动时显示信息岛 | `IsMainWindowVisible` |
| 教学安全模式 | `IsCriticalSafeMode` |
| 显示启动加载界面 | `IsSplashEnabled` |
| 学期开始时间 | `SingleWeekStartTime` |
| 点击托盘图标行为 | `TaskBarIconClickBehavior` |
| 禁用动画等待 | `IsWaitForTransientDisabled` |
| 降低主界面进度条精度 | `ReduceProgressAccuracy` |
| 界面缩放 | `Scale` |
| 背景颜色 | `BackgroundColor` |
| 启用自定义背景颜色 | `IsCustomBackgroundColorEnabled` |
| 背景不透明度 | `Opacity` |
| 圆角半径 | `RadiusX` |
| 行间隔 | `MainWindowLineVerticalMargin` |
| 分体主界面 | `IsIslandSeperated` |
| 应用主题 | `Theme` |
| 主题色来源 | `ColorSource` |
| 强调色 | `PrimaryColor` |
| 隐藏窗口 | `HideMode` |
| 上课时隐藏 / 最大化隐藏 / 全屏隐藏 | `HideOnClass` / `HideOnMaxWindow` / `HideOnFullscreen` |
| 启用提醒 / 语音 / 特效 / 音效 / 置顶 | `IsNotificationEnabled` / `IsSpeechEnabled` / `IsNotificationEffectEnabled` / `IsNotificationSoundEnabled` / `IsNotificationTopmostEnabled` |
| 上课提醒提前量 | `ClassPrepareNotifySeconds` |
| 天气位置 / 自动刷新 / 不使用 TLS | `WeatherLocationSource` / `AutoRefreshWeatherLocation` / `NoTLSWeatherRequests` |
| 主题启用（EnabledThemes.json） | 主题包开关写入 `Config/EnabledThemes.json` |
### 交互与验证记录

- 快捷键：`Ctrl+1..8` 切换左侧导航（首页 / 插件工作台 / 控件库 / 软件设置 / 运行日志 / ClassIsland / ArkPets / 课堂点名）。
- 已验证写入真实配置：`IsMainWindowVisible`、`IsCriticalSafeMode`、`IsSplashEnabled`、`IsWaitForTransientDisabled`、`ReduceProgressAccuracy`、`IsCustomBackgroundColorEnabled`、`AutoRefreshWeatherLocation`、`IsWindowCaptureBlockingEnabled`、`IsAutomationEnabled`、`WindowDockingLocation`、`Theme` 等；每次验证后均从备份恢复原值。
- 主题启用写入 `Config/EnabledThemes.json` 已验证（写入后恢复）。
- 关闭到托盘、窗口尺寸持久化、单实例、托盘菜单均已验证。
## Phase 2 收尾（按反馈修复）

- 窗口停靠位置改为原版样式：深色“屏幕”矩形 + 四角窗口预览（紫色标题栏 + 白色窗体），点击选择并高亮，写入 `WindowDockingLocation`。
- 插件页新增插件市场：解析 `Config/PluginsIndex/Default/index.json`，展示名称/版本/作者/星级/下载量与描述。
- 自动化页读取 `Config/Automations` 规则列表；“启用自动化”写入 `IsAutomationEnabled`。
- ArkPets 修复：模型根目录保存到 ExusiAI 设置（`ArkPetsModelRoot`），不再写 ArkPets 的 settings.json（避免 Access denied）；目录不存在时提示重新选择。
- 首页填充：三张统计卡片（插件数 / ClassIsland 连接 / 日志数）+ 快捷操作 + 插件列表 + 最近日志。
- 运行日志页改为卡片布局：文件名 + 修改时间 + 大小 + 打开按钮，顶部“打开日志文件夹”。
- 日志面板开关去掉 On/Off 文本，ScrollViewer 增加 16px 右内边距，滚动条不再与控件重叠。
## Phase 2 UI 排查（全按键）

排查方式：UIA 遍历每个页面的 Button / ToggleSwitch / ComboBox / Slider，逐个核对是否有事件处理与真实写入；对可写键做“改动→读回 Settings.json→恢复”的闭环测试。

### 修复的假交互

| 位置 | 原实现 | 现在 |
| --- | --- | --- |
| 窗口 · 刷新显示器列表 | 开关（只写本地键） | 按钮 + 结果提示 |
| 窗口 · 指针移入淡化 / 反向淡化 | 开关（本地键） | 真实键 `IsMouseInFadingEnabled` / `IsMouseInFadingReversed` |
| 窗口 · 启用鼠标点击 | 开关（本地键） | 真实键 `IsMouseClickingEnabled` |
| 主题 · 刷新市场 / 重载主题 / 打包主题 | 开关（本地键） | 按钮 + 结果提示（重载/打包标注第三阶段） |
| 通知 · 提醒提供方 / 提醒渠道 | 下拉（本地键） | 说明文字（由 ClassIsland 运行时管理） |
| 天气 · 天气图标包 | 下拉（本地键） | 真实键 `WeatherIconId` |
| 天气 · 排除的气象预警 | 下拉（本地键） | 说明文字（列表型键） |
| 通用 · 开机自启 / URL 协议 | 开关（无实现） | 说明文字（当前环境无注册表/启动文件夹写权限） |

### 功能补全

- 滑块统一显示当前数值（右侧 60px 右对齐），拖动实时更新。
- 所有“打开文件夹/打开文件”按钮改用 `ShellHelper`：三级尝试（ShellExecute → explorer → cmd start），失败时把路径复制到剪贴板并显示状态文本。
- ArkPets「启动桌宠」真正启动 `D:\ArkPets\ArkPets.exe`，状态栏显示启动结果。
- 设置页去掉“占位”文案，补控件可访问名称（窗口背板/窗口置顶/托盘）。
- 设置页最近日志改为两处日志目录合并、按修改时间倒序取 5 条。
- 标题栏按钮补 AutomationProperties.Name（最小化/最大化/关闭）。

### 写入闭环测试

- 教学安全模式（ToggleSwitch）→ `IsCriticalSafeMode` 变化并恢复 ✅
- 应用主题（ComboBox → 黑暗）→ `Theme=2` ✅
- 上课提醒提前量（Slider → 120）→ `ClassPrepareNotifySeconds=120` ✅
- 开机自启 / URL 协议：应用进程写注册表与启动文件夹均被系统拒绝（`UnauthorizedAccessException`），改为说明文字。
## Phase 3 实现（Avalonia 原生插件页面）

### 课堂点名（RollCallPage）

- 名单导入：文件（CSV / TXT，第一列为姓名，支持表头）或剪贴板文本；解析兼容逗号/制表符/分号。
- 抽取：`RandomNumberGenerator.GetInt32`（操作系统 CSPRNG，不可预测），本轮内不重复。
- 操作：抽取下一位 / 标记缺席 / 撤销 / 重置本轮；进度 x / y。
- 持久化：`%LOCALAPPDATA%\ExusiAI\rollcall\state.json`（失败回退 `%TEMP%\ExusiAI\rollcall`），字段与旧插件一致（Students / Events / Current）。
- 验证：剪贴板导入 5 人 → 连抽 2 次 → 进度 2/5、state.json 写入 events=2。

### 文件查看器（FileViewerPage）

- 按钮选择文件，或直接输入路径回车打开。
- 文本（≤2 MB，等宽字体、只读、可滚动）、图片（PNG/JPG/GIF/BMP/WebP）、其他类型显示文件信息。
- 验证：打开 README.md → 预览 3646 字符 + “6,405 字节 · 时间”。

### 其他

- 插件市场：增加“从本地安装插件包…”，解压 zip → 校验 package.json → 复制到 `packages\<id>` → 提示重启生效。
- ClassIsland 页底部增加“启动 ClassIsland 主程序”，定位 runtime 下 `ClassIsland.Desktop.exe` 并启动。
- 通知：自绘右下角通知窗口（6 秒自动关闭），设置页“通知”分组可发送测试通知；启动时也会提示。
- 自动化页仍为只读（`Config/Automations/*.json` 当前为空数组），规则编辑依赖原版 schema，留待后续。
## Phase 3 · ClassIsland 设置项与服务项集成

用户明确要求：ClassIsland 作为插件集成，设置项全部在 ExusiAI 内完成；不用窗口嵌入、不用独立窗口。

### 结论

- 设置界面由 ExusiAI 原生 Avalonia 控件实现，按 ClassIsland 原版设置页分组，直接读写同一份 `host\data\Settings.json`（改完即保存）。
- ClassIsland 引擎作为后台进程运行，只负责信息岛、课堂提醒、自动化与插件；它不显示任何 ExusiAI 之外的设置窗口。
- 进程内加载 ClassIsland 不可行：ExusiAI 与 ClassIsland 都是 Avalonia 应用，Avalonia 的 Application/平台初始化是进程级单例，二次初始化会冲突；后台引擎是保住原版功能同时不拖垮主进程的唯一方式。

### 设置分组（13 组，约 110 项）

| 分组 | 覆盖内容 |
| --- | --- |
| 通用 | 信息岛显示、学期开始时间、托盘行为、上课/换课/下课提醒、隐藏方式与规则、安全模式、启动界面、动画与性能 |
| 外观 | 缩放、背景色、透明度、圆角、行距、分体主界面、主题、主题色来源与强调色、字体颜色、字体/字重/字号、壁纸取色 |
| 窗口 | 停靠位置与偏移、目标显示器、窗口层级与置顶重检、指针淡化、原始屏幕尺寸、录制/防截图、鼠标交互、原始输入 |
| 时钟 | 精确时间、授时服务器、时间偏移、自动校准 |
| 通知 | 提醒总开关、语音提供方与音量、强调特效、音效与音量、音效文件、置顶提醒 |
| 天气 | 城市搜索、位置来源、图标包、自动刷新、TLS 开关、经纬度、天气预览 |
| 自动化 | 总开关、规则列表 |
| 插件 | 已安装列表、自动更新、更新通知、镜像、插件市场与本地安装 |
| 更新 | 更新模式、更新通道、最近检查时间、立即检查入口 |
| 存储 | 自动备份开关/间隔/上限、立即备份、打开备份目录 |
| 隐私 | 匿名统计、问题上报 |
| 主题 | 已启用主题、主题包列表、刷新/重载/打包入口 |
| 关于 | 版本、项目主页、帮助文档、社区、问题反馈、第三方库、回声洞 |

### 新增服务项

- `ClassIslandConfig.BackupNow()`：把 Settings.json 与 Config/Profiles/Global/Plugins 复制到 `host\data\Backups\yyyyMMdd-HHmmss`，单文件失败不中断。
- `ClassIslandConfig.BackupDirectory`：备份目录，配合「打开备份文件夹」。
- 桌面/日志等既有服务保持不变。

### 验证

- `dotnet build` 0 警告 0 错误。
- UIA 实测：ClassIsland 页渲染 13 组中的 12 组在可视区（「关于」滚动可见），通用页显示课表/提醒/隐藏/安全等分组与控件。
- 之前已验证写入生效：教学安全模式 → `IsCriticalSafeMode`、应用主题 → `Theme`、上课提醒提前量 → `ClassPrepareNotifySeconds`。
