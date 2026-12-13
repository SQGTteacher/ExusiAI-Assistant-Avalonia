# ClassIsland → ExusiAI 插件移植报告（现状评估）

> 分析时间：2026-10-31　分析对象：当时的工作区（分支 `feat/theme-bridge`，HEAD `beab6b6`）
> 结论口径：只依据工作区现有代码与文档，未改动任何实现文件。本报告为新增文档。

## 0. 一句话结论

**"移植为完整插件"这个目标目前没有实现体：仓库里同时存在三套互不兼容的半成品，其中符合你要求（原生、不嵌入原版）的那套写在了宿主程序里而不是插件里，而挂着插件名的那套恰恰是被你否定过的"托管原版"方案。**

| 判断项 | 现状 | 证据 |
| --- | --- | --- |
| 是否套 `.exe` | 否（进程内加载，未启动外部进程） | `ClassIslandHost.Run()` 用 `AssemblyLoadContext` 加载 `ClassIsland.Desktop.dll` |
| 是否是"移植" | **否**，是"把原版应用搬进进程 + 遥控" | 插件 7 个 .cs 共约 900 行，原版 1119 个 .cs 约 12 万行 |
| 是否以插件形态活动 | 形式上**是**（生命周期/托盘/导航页），功能上**否**（功能全在原版程序集里） | `ClassIslandPlugin` 只暴露 6 个按钮 + 2 个开关 |
| 是否是完整插件 | **否** | 未实现项见第 3 节，含插件生态、语音、特效、主题包等硬缺口 |

## 1. 三套实现的家谱（为什么现在会乱）

Git 历史与工作区状态还原出一条清晰的"三次转向"：

| 阶段 | 方案 | 代码位置 | 状态 |
| --- | --- | --- | --- |
| 一（`bf85254` 及更早） | 打包 `ClassIsland.exe` 直接拉进程 | `RuntimeSeed/` | 已回滚删除 |
| 二（`8a7dbbb` 起，延续到 `beab6b6`） | **进程内托管原版 Avalonia 应用**，WPF 宿主里开第二个 Avalonia 实例 | `plugins/ExusiAI.Plugin.ClassIsland`（v1.1.0，已安装） | 在用，但方向已被否定 |
| 三（2026-10-25 16:25 之后） | **原生重写**：自研课表引擎 + 原生信息岛 + 原生设置，不嵌入、不独立窗口 | `src/ExusiAI.Desktop.Avalonia/ClassIsland/`（9 个文件 3419 行） | **未提交、未插件化** |

关键证据：`docs/avalonia-migration/mapping.md` 的"Phase 3"一节明确写着——

> 用户明确要求：ClassIsland 作为插件集成，设置项全部在 ExusiAI 内完成；**不用窗口嵌入、不用独立窗口**。
> 进程内加载 ClassIsland 不可行：两者都是 Avalonia 应用，Avalonia 的 Application/平台初始化是进程级单例，二次初始化会冲突。

而 `plugins/ExusiAI.Plugin.ClassIsland/README.md` 与 `package.json`（v1.1.0）仍在描述"窗口嵌入 + 原版内部运行"。**两份文档直接相互否定**，这是当前最危险的问题：任何人（包括 AI）按 README 继续做，都会加固一个已被否决的架构。

`git status` 显示第三阶段全部产物是未跟踪状态：

```
?? src/ExusiAI.Desktop.Avalonia/      ← 含 ClassIsland 原生实现 3419 行
?? src/ExusiAI.UI.Abstractions/       ← 为 Avalonia 插件层铺路的 Phase 0 骨架
?? docs/avalonia-migration/
?? docs/classisland/island-implementation.md
 M plugins/ExusiAI.Plugin.ClassIsland/ClassIslandHost.cs
```

## 2. 当前插件（v1.1.0）到底是什么

它**不是** ClassIsland 的移植，而是一个"原版应用的遥控器 + 运行时容器"：

- `ClassIslandHost.cs`（407 行）：在 STA 线程上跑一个 `AssemblyLoadContext`，反射调用被改造过的 `ClassIsland.Desktop.Program.RunEmbedded`，把**整套原版 Avalonia 应用**启动在 WPF 进程里（`NativeClassIsland` 目录里带着近 200 个文件的原版运行时，含 Linux/macOS/Android/iOS 原生库）。
- 对上游源码有 **11 个文件、32 处**嵌入钩子改动（`docs/classisland/source-audit.md` 有清单），例如 `Program.RunEmbedded/SetEmbeddedVisible/OpenEmbeddedPage/SuspendEmbedded`、`App.EmbeddedStarted`、`EmbeddedHostOptions`。
- 插件对外只提供：一个导航页（`ClassIslandPage`，6 个按钮 + 2 个开关 + 数据导入/备份恢复）、6 条托盘命令、主题跟随。
- 构建期现场编译上游：`PackageNativeClassIsland` 目标执行 `dotnet build ClassIsland.Desktop.csproj` 再整目录拷贝（`ExusiAI.Plugin.ClassIsland.csproj`）。

**性质判定**：这属于"把原版程序当库用"，不是移植。你要求的"完整插件"（插件自身具备能力、可开关、可卸载、不背原版运行时）它一条都不满足。

## 3. 原生实现（第三阶段）已做到什么

`src/ExusiAI.Desktop.Avalonia/ClassIsland/` 3419 行，质量不低，方向正确：

| 文件 | 行数 | 职责 | 完成度 |
| --- | --- | --- | --- |
| `CiEngine.cs` | 379 | 课表选择（周次/多周轮换/时间点）、剩余时间、进度、上课/下课/课间/课前准备/放学通知、自动化调度 | 可用 |
| `CiModel.cs` | 516 | 原版 profile JSON 包装（TimeLayouts/ClassPlans/Subjects/TimeRule），未知字段保留 | 可用 |
| `CiStore.cs` | 233 | 直接读写原版 `Settings.json`/`Profiles`/`Config/Automations` | 可用 |
| `ClassIslandIsland.cs` | 955 | 信息岛窗口：停靠、透明、行/组件渲染、主题 | 可用（仅 Avalonia） |
| `ClassIslandEditors.cs` | 653 | 课表编辑、组件编辑、自动化编辑（原生控件） | 可用 |
| `CiTheme.cs` | 375 | 主题色/边框/阴影映射 | 部分 |
| `CiNotification.cs` / `CiWeather.cs` / `CiJson.cs` | 105/105/98 | 文本通知、天气、JSON 工具 | 简化版 |

已覆盖**原版全部 11 个内置组件**（Clock/CountDown/Date/Group/Rolling/Schedule/Separator/Slide/Stack/Text/Weather）——注意 `docs/classisland/island-implementation.md` 里"原版 40+ 内置组件"的说法是错的，实际只有 11 个，原生实现 11/11 全覆盖。这是第三阶段最扎实的部分。

**但它不是插件**：

1. 它是 `ExusiAI.Desktop.Avalonia` 宿主的内部代码，随宿主编译，不能开关、不能卸载、不能分发；
2. 依赖宿主内 `ClassIslandConfig.cs`（668 行）读配置，耦合在宿主命名空间里；
3. 全部基于 Avalonia（`Avalonia.Threading.DispatcherTimer`、Avalonia 控件），而主程序是 **WPF**；
4. 零测试覆盖（`tests/` 下没有任何文件引用 `CiEngine/CiStore/CiModel`）。

## 4. 未实现清单（按严重度）

### P0 —— 方向性 / 硬阻塞

1. **原生实现没有插件化**：3419 行在宿主里，插件目录里是另一套老方案。要"以插件活动"，这批代码必须搬进插件项目并反转依赖（`ClassIslandConfig` 要提取到插件或抽象层）。
2. **UI 框架错配，且 Avalonia 外壳没有插件加载器**：主程序 WPF（`ExusiAI.Desktop.csproj` `UseWPF=true`），插件贡献层是 WPF（`IWpfNavigationExtension` 返回 `FrameworkElement`、`IWpfTrayExtension`、`IWpfHostThemeExtension`），而原生实现是 Avalonia 控件，**两套 UI 栈不能共享控件对象**。更关键的是：`ExusiAI.Desktop.Avalonia` 外壳只读取插件清单 id（`App.axaml.cs:35-60`），页面全部硬编码在 `PluginPages.cs`，**根本不执行插件代码**。也就是说，即便把原生实现做成插件，当前也没有可用的 Avalonia 插件加载器。
3. **内嵌方案的生命周期无法闭合**：README 自承"process-scoped Avalonia context is intentionally not collectible"；`docs/classisland/lifecycle-verification.md` 记录了实测故障（SystemEvents 窗口类冲突、第二轮 EGL_BAD_ALLOC、窗口全透明）。即"插件可停用"在原版托管方案里做不到干净。
4. **文档与代码互相矛盾**（见第 1 节），且 `README.md`（仓库根）仍在宣传嵌入方案。

### P1 —— 功能缺口（相对原版）

| 原版能力 | 原生实现状态 |
| --- | --- |
| 语音播报（SpeechService / EdgeTtsSharp） | **无** |
| 通知渠道与特效、音效、置顶提醒（NotificationProviders） | **无**（仅 105 行文本通知） |
| 自动化触发器 | **4 / 12**（缺 AppStartup、AppStopping、Cron、CurrentTimeStateChanged、RulesetChanged、Signal、TrayMenu、Uri） |
| 自动化动作 | **5 / 7 有效**（SleepAction、WeatherNotificationAction 为空分支） |
| 主题包 `.cix` 加载（XamlThemeService） | **无**（只能跟随 Fluent 主题色） |
| 插件生态 `.cipx`（PluginService / PluginMarketService） | **完全无**——原版第三方插件提供的组件、提醒提供方全部失效 |
| 隐藏规则（上课/最大化/全屏隐藏）、多显示器与 DPI、授时校准、单实例与 IPC、集控、自动更新 | **均无** |
| 设置项覆盖 | `mapping.md` 声称映射 110 项，实际写入的是 `Settings.json` 键的子集，其余停留"本地键/说明文字" |

### P1.5 —— 插件基础设施缺口（做原生插件时会立刻撞上）

| 能力 | 现状 | 影响 |
| --- | --- | --- |
| 设置页注入 | 无，宿主路由写死（`PageFactory.cs`） | 插件的设置只能塞进自己的导航页 |
| 通知（Toast/音效） | 无宿主 API，须插件自建浮层 | 上课提醒要自己画窗口、自己播声音 |
| 调度器/后台服务 | 无，插件自起 `DispatcherTimer`/线程 | 每个插件重复造轮子，生命周期难统一 |
| 权限声明 | 只做正则格式校验，**零强制**（`security-model.md` 自承"consent metadata, not a sandbox"） | `local-storage`/`process-launch` 只是标注 |
| 数据隔离 | 只给 `PackageDirectory`，无用户数据目录 | 插件各自硬编码 `%LocalAppData%` |
| 自启动/无界面语义 | 清单无字段，默认全部自动启动 | 无法表达"后台常驻但不上屏" |
| 卸载 | collectible ALC，但实现 `ISuspendablePlugin` 时禁用期间 ALC 被钉住 | 内嵌方案停用后内存/原生资源不释放 |

这 7 条是"完整插件"必须补齐的底座，目前一条都没有官方解法。

### P2 —— 工程质量

5. 原生实现零单元测试；插件测试（`tests/ExusiAI.ClassIsland.Tests`）只覆盖数据导入、包安装、可挂起运行时、SystemEvents 共享，**不覆盖任何课表/信息岛逻辑**。
6. 数据双份：插件用 `%LocalAppData%\ExusiAI\ClassIsland`，原版用 `%AppData%\ClassIsland\Data`，靠手工"导入"；原生实现则直接读写原版格式（三套路径策略并存）。
7. 包体与构建：插件包含近 200 个原版运行时文件（含多平台原生库），每次构建现场编译 12 万行上游源码。
8. 上游补丁维护成本：11 个文件被改，升级 ClassIsland 需手工重放。
9. 环境：`third_party/ClassIsland/global.json` 要求 SDK 9（本机 9.0.318 已满足，`island-implementation.md` 里"只有 8.0.400"的说法已过期）；`vendors/EdgeTtsSharp` 子模块必须存在，否则上游构建失败。

## 5. 三条路线与建议

| 路线 | 做法 | 代价 | 是否符合"完整插件" |
| --- | --- | --- | --- |
| A 维持内嵌（现状 v1.1.0） | 继续修修补补 | 低 | ❌ 永远不是移植，资源泄漏无解 |
| B **WPF 原生插件**（推荐） | 把 `CiEngine/CiStore/CiModel/CiNotification/CiWeather`（约 1300 行纯逻辑）搬进插件，`ClassIslandIsland`+`Editors`+`CiTheme`（约 2000 行）改写为 WPF | 中高，约 2-3 周 | ✅ 契合当前主程序 |
| C 整体迁 Avalonia | 让 `ExusiAI.Desktop.Avalonia` 成为主程序，新建 Avalonia 插件贡献层 | 高，数月 | ✅ 最干净，但现有 WPF 插件（ArkPets/文件查看器/点名）都要迁 |

**建议**：以 B 为主线——先做"引擎插件化"（把 `CiEngine` 等无 UI 代码提到插件项目，宿主仅提供数据目录），信息岛 UI 用 WPF 重画（`Border`/`Canvas`/`TextBlock` 的绘制逻辑可 1:1 平移，只有阴影、裁剪、字形度量需要换 API）。C 作为终局，等 `ExusiAI.UI.Abstractions` 真正落地（目前 `AvaloniaBackend` 只有 Phase 0 骨架，`CreateView` 直接抛 `NotSupportedException`）。

## 6. 建议的下一步（按顺序）

1. 先定一件事：**本次移植以哪个宿主为准**（WPF 主程序 / 将来的 Avalonia 主程序）。这决定 B 还是 C，之后所有工作才有意义。
2. 若选 B：新建插件骨架 → 先把 `CiEngine+CiStore+CiModel+CiJson` 搬过去并补 10 个单元测试（课表选择、周次、通知去重）→ 再做 WPF 信息岛。
3. 同步清理：撤销 `NativeClassIsland` 全量打包与 `third_party` 嵌入钩子（或明确标注"仅作参考，不再维护"），避免两套方案继续发散。
4. 统一数据目录策略（建议直接读原版 `%AppData%\ClassIsland\Data`，不再复制一份）。
