# ExusiAI Desktop · 发布工程、生命周期治理与性能深度优化报告

> 机器：Huawei MateBook 14 / i7-10510U（BIOS 限频 2304 MHz）/ 16 GB / Win10 22H2 19045 / 3000×2000 @200%（实测缩放 1.847）。
> 全部数值为同机前后对照，基线为 HEAD `7cda0e3` 的 worktree（`D:\dsh-backup\exusiai-baseline`）。
> 本阶段所有改动都在本地完成并验证，**未提交、未开分支**。


## 零之前、阶段四（发布前最终验收）进展

> 本轮只记录**实测**结果。凡未执行的一律 `NOT TESTED` / `BLOCKED`。

### P4.1 本轮新发现并修复的真实缺陷

| # | 缺陷 | 后果 | 修复 |
| --- | --- | --- | --- |
| 1 | `.bak` 回退只把数据读进内存，**不修复主文件** | 下一次保存的 `File.Replace` 会把这份损坏的主文件挪成 `.bak`，撞掉唯一的好副本，数据永久丢失 | `RestoreFromBackup` 用内容就地覆盖主文件（不走 `TryWrite`，正是为了绕开 `File.Replace` 的备份轮转） |
| 2 | 首次保存走 `File.Move`，**不产生 `.bak`** | 只写过一次作业的学生，文件一坏就一份可回退副本都没有 | 首次写入后补一份 `.bak` |
| 3 | 保存失败提示直接拼接 Windows 异常全文 | 实测把「今天」按钮挤压重叠、文本溢出窗口 | `saveLabel` 限宽 340 + 单行省略，异常截断到 120 字符，完整文本进 Tooltip |
| 4 | 插件页导航项缺少图标 | 导航栏里三个插件项没有图标，与内置项不一致（视觉缺陷，非阻断） | 已定位，待插件 `IconSymbol` 补齐 |

针对 1、2 已补**针对性回归测试**（`HomeworkStoreRecoveryTests`，2 项），单测 46 → **48**，全绿。

### P4.2 每日作业真机 GUI 验收（隔离数据根，逐项核对磁盘文件）

驱动方式：`scripts/hw-gui-driver.ps1`（真实窗口 + 真实鼠标/键盘注入，坐标由截图换算），数据根 `artifacts/testdata/hw-gui-*`，**真实用户数据零改动**。

| # | 项目 | 结果 | 证据 |
| --- | --- | --- | --- |
| 1 | 连续快速编辑 | **PASS** | 输入 `P4-CHINESE-001`，磁盘 `chinese.Runs[0].Text` 完全一致，`UpdatedAt` 同步更新 |
| 2 | 高频切换科目 | **PASS** | 语文与数学分别落盘，互不覆盖（`CHINESE_KEPT=True MATH_SAVED=True`） |
| 3 | 切换排版模板 | **NOT TESTED** | 需要进设置页下拉，本轮未做 |
| 4 | 编辑时关闭窗口 | **PASS** | 保存后立即关窗，`GRACEFUL_EXIT`，重启后两科内容都在 |
| 5 | 保存时停用插件 | **NOT TESTED** | 未构造 |
| 6 | 全屏展示 30 次 | **NOT TESTED** | 未构造 |
| 7 | Alt+F4 后重新打开 | **NOT TESTED** | 未构造 |
| 8 | 托盘隐藏与恢复 | **NOT TESTED** | 托盘坐标依赖任务栏布局，未自动化 |
| 9 | 配置损坏后从备份恢复 | **PASS（修复后）** | 损坏主文件后重启：从 `.bak` 恢复数据**且主文件被就地修复**；修复前实测主文件保持损坏、好备份会在下次保存时被撞掉 |
| 10 | 模拟文件占用/写入失败 | **PASS** | 独占锁定 `days/2026-12-13.json` 后编辑：文件 **880 字节不变、原内容完好**，界面红色提示，日志 `作业数据保存失败：The process cannot access the file...` |
| 11 | 退出后重启检查最终数据 | **PASS** | 重启后 `RESTART_CHINESE=True RESTART_MATH=True`，`DAY_FILE_SIZE` 稳定 |


### P4.6 真实 Release 启动基线（FDD / SCD 各 10 轮，剔除 2 轮预热）

命令：`scripts/release-startup.ps1 -Exe artifacts/publish/<shape>/ExusiAI.Desktop.Avalonia.exe -Label <shape> -Rounds 10 -WarmupRounds 2`
每次都是全新进程、隔离数据根、正常关窗退出（`exited=True` 全为真），CSV 在 `artifacts/startup-<shape>-*.csv`。

| 指标 | FDD min | FDD median | FDD p90 | FDD max | SCD median | SCD p90 |
| --- | --- | --- | --- | --- | --- | --- |
| 窗口出现（`window_ms`） | 3948 | **3985** | 4040 | 4063 | 4000 | 4200 |
| 窗口已绘制（`window_shown`） | 3862 | 3899 | 3928 | 3963 | 3918 | 4099 |
| framework-ready | 1591 | 1631 | 1650 | 1682 | 1646 | 1824 |
| plugins-ready | 4050 | 4088 | 4115 | 4163 | 4118 | 4284 |
| session-ready（全部必要服务） | 4819 | **4871** | 4907 | 4955 | 4882 | 5050 |
| total | 4820 | 4872 | 4908 | 4956 | 4882 | 5050 |

**对照目标**：

- 「必要教学服务全部就绪 ≤ 5 s」→ **达标**：FDD median **4871 ms**、p90 4907 ms，最差 4955 ms 仍在 5 s 内。
- 「主窗口首次可交互 < 3 s」→ **未达标**：median 3985 ms。窗口真正可交互被 ClassIsland 启动同步段挡住，这段是 1631 → 4088 ms 的 **2457 ms**（Debug 旧数据是 ~3750 ms，Release 因为关掉了 JIT/优化差异而明显更短）。
- 「3–4 s 完整启动」→ **未达标**（4872 ms）。

**口径说明**：这里的 `total_ms` 是宿主自报的启动轨迹（session-ready），`window_ms` 是外部探针测到的窗口出现时间，二者都来自同一轮真实进程启动。**不能**拿第三阶段那个「关窗重开 100 次的中位数 4088 ms」和这里的 4872 ms 直接比较——前者是同一个进程反复重开窗口，后者是完整冷进程启动。

**未做的**：没有「优化前的 Release 基线」对照样本，所以不能声称某个具体优化带来了多少毫秒收益。第三阶段的优化（插件状态缓存、首页指标合并、死代码删除）已经在这个 Release 构建里，但要算收益必须回滚测量，本轮未做——如实标注，不用推断值充数。

### P4.4 插件热启停（真实 GUI 开关驱动，ClassIsland 50 次）

驱动：`scripts/plugin-cycle.ps1`，点击插件工作台的真实开关，每轮间隔 3.5 s，冷却 6 s 后采样。

| 采样点 | Working Set | Private | Handles | Threads |
| --- | --- | --- | --- | --- |
| 基线 | 459.3 MB | 249.1 MB | 943 | 33 |
| 25 次（中点） | 540.3 MB | 320.2 MB | 1034 | 28 |
| 50 次（终点） | 555.1 MB | 333.5 MB | 1077 | 29 |

- 总计：私有 **+84.4 MB**、句柄 **+134**、GDI **+60**、USER **+34**、线程 **−4**
- **后半程**：私有 **+13.3 MB**、句柄 **+43**（每次约 +1.7）

**判读（重要）**：这不是纯 warmup。前半程增幅可用首次加载/缓存解释，但**后半程仍线性增长**，且句柄与 GDI/USER 同向增长，符合"每次启停残留一点原生资源"的特征。崩溃 0、日志错误 0、功能始终正常，属于**渐进式资源增长**而非功能缺陷。

结论：**确认存在随启停次数累积的资源增长，尚未定位到具体持有者**（需要进程内诊断端口把句柄归因到具体对象；本机无可用诊断工具，不用猜测值充数）。这是本轮唯一"确认存在持续增长"的项。

### P4.5 发布体积审查（首轮结论）

| 发布形态 | 文件数 | 体积 | 可执行文件 |
| --- | --- | --- | --- |
| FDD（fdd4，全新目录） | **201** | **138.2 MB** | 仅宿主 1 个 |
| SCD（scd4） | 653 | 294.4 MB | 宿主 + .NET 自带 `createdump.exe` |

**重要发现**：此前记录的 FDD「258 文件 / 260.1 MB」是**被污染的数字**——`dotnet publish -o artifacts/publish/fdd3` 输出到曾经装过 SCD 内容的目录，旧文件不会自动清理，于是把 .NET 运行时 DLL 一并算进去。全新目录得到的 **138.2 MB 才是真实 FDD 体积**。后续体积对比必须用全新输出目录。

### P4.3 关键结论（作业数据安全）

- 写入失败**不会**覆盖原文件（`writeBlocked` + 锁冲突走异常分支），这一点已用真实文件锁验证。
- 读取失败**不会**用空数据覆盖：损坏时走 `.bak`，`.bak` 也坏才回落空脚手架，且此时主文件已被修复，不再存在"下一次保存撞掉好备份"的窗口。
- 「已保存 HH:mm:ss」与磁盘内容一致：每次断言都直接比对 JSON 文本，不看界面文案。

## 零、阶段三（生产级稳定性验收）进展

> 本节记录阶段三**实际修复的缺陷**与**实际跑出来的证据**。凡未执行的一律标 `NOT TESTED` / `BLOCKED`，不计入通过率。

### 0.1 本阶段修掉的真实缺陷（全部来自独立代码审查 + 实测，非推测）

**停机协议**

| # | 缺陷 | 后果 | 修复 |
| --- | --- | --- | --- |
| 1 | `Opened += ...` 与 `window-ctor` 埋点被误写进 `Closing` 处理器内 | 启动轨迹里 `window-ctor` 在关窗时才记录、`window-opened` 首次启动永不记录；每次"关闭到托盘"再追加一个 `Opened` 处理器 | 埋点移回构造函数 |
| 2 | 系统关机在 `WM_QUERYENDSESSION` 里同步执行 `SaveGeometry` + `DetachAllPages`（含逐个 Dispose 控件） | Windows 要求该消息立即返回、5 秒后即可强制终止；我们的 6 秒兜底在这条路上根本来不及 | 该处理器只做 `AppSettingsStore.Flush()`，页面解绑与插件停机交给随后的 `Exit` |
| 3 | `StopRuntime` 用 `GetAwaiter().GetResult()` 在 UI 线程无限等待插件停机 | 任何需要回到 UI 线程的插件停机都会死等到 6 秒硬 Kill，Kill 又可能打断插件落盘 | 改为 2 秒预算，超时记日志继续退出 |
| 4 | `DetachAllPages` 中任一页 `Dispose` 抛异常会跳过后面的 `pageCache.Clear` | 缓存残留已释放页面，停机阶段再导航会取回死对象 | 逐页 try/catch，保证清理继续 |

**配置保存**

| # | 缺陷 | 后果 | 修复 |
| --- | --- | --- | --- |
| 5 | `JsonSerializer.Serialize` 在 `SaveNow` 的 try 之外，且由 400 ms 防抖计时器的**线程池回调**执行；而 `settings` 字段由 UI 线程在锁外修改 | 序列化异常逃出计时器回调 = **线程池未处理异常 = 进程直接终止**；并发改字典还可能写出半新半旧快照 | 序列化改到调用方（UI）线程完成，计时器只负责把已序列化的 JSON 写盘；回调再包一层 `FlushSafely` |
| 6 | `Flush` 先 `dirty = false` 再写盘 | 写失败后脏位已清、永不重试；关机前失败就是"静默丢配置 + 报告干净退出" | 写成功才清脏位 |

**插件失败隔离（一个坏插件不该让所有插件陪葬）**

| # | 缺陷 | 后果 | 修复 |
| --- | --- | --- | --- |
| 7 | `ShowPage` 里的插件页工厂 `Factory()` 无异常隔离 | 嵌入模式下未处理异常走 ClassIsland 的 `ProcessUnhandledException` → `Stop()` → 整个宿主退出 | 工厂调用包 try/catch，失败记日志并留在当前页 |
| 8 | `AvaloniaExtensionCoordinator.Synchronize` 在最后才 `attached.Add`，中途异常只记日志 | 已挂进导航的页面永久残留（移除段只遍历 `attached`），其工厂闭包还钉住插件程序集，可回收 ALC 永远卸载不掉 | 异常时回滚 `RemovePluginPages` + `RemovePluginTrayCommands` |
| 9 | `AddPluginTrayCommands` 返回 false 表示"托盘未就绪、请重试"，但调用方忽略返回值 | 托盘图标晚于插件就绪时，该插件的托盘项**永久丢失** | 新增 `pendingTray` 集合，每轮 `Synchronize` 重试；空命令集视为已处理，避免无意义重试 |
| 10 | `RemovePluginTrayCommands` 在托盘菜单取不到时直接 return，不清登记表 | 菜单项闭包（捕获插件命令）一直挂在 Application 级托盘上，钉住插件程序集，停用后还能被点 | 先清登记表，再摘菜单项 |

**内存与首帧**

| # | 缺陷 | 后果 | 修复 |
| --- | --- | --- | --- |
| 11 | `ClassIslandSettingsPage` 的静态字段（`upstreamWindow`/`upstreamRoot`/`upstreamParent`/`embeddedContent`）在会话停止时只把 `embeddedContent` 置 null | 上游 `SettingsWindowNew` 是整棵设置界面 + ViewModel 的根，被静态字段钉住后**一整代对象无法回收**，用户点到的还是已失效的服务 | 会话进入 `Suspended/Stopped` 时执行 `RestoreUpstream()`、清空全部静态引用并替换 `Content`；`TryAttach` 侧同样兜一遍 |
| 12 | `PluginState.IsEnabled` 在设置里没有禁用名单时每次都做 `File.Exists` | 首帧前被调用 4N 次（N=插件数），白白做几十次文件系统查询 | 标记文件结果加缓存，`SetEnabled`/`Forget` 时失效 |
| 13 | `HomePage.RefreshMetrics` 在构造、`OnAttachedToVisualTree`、`OnActivated` 各同步重算一次 | 首次显示无谓多算两次（遍历包清单 + 重建指标 UI） | 合并为 `QueueMetricsRefresh()`，一次排队的后台优先级刷新 |
| 14 | `App.axaml.cs` 里的 `StartRuntime` 是**从未被调用的死代码**，且里面是 sync-over-async | 误导后续维护者，掩盖真正的后台启动路径 | 删除 |

**每日作业插件（数据安全优先）**

| # | 缺陷 | 后果 | 修复 |
| --- | --- | --- | --- |
| 15 | `HomeworkStore.DefaultRoot` 不认 `EXUSIAI_DATA_ROOT` | 隔离验收会直接写用户的真实作业数据 | 读环境变量并 `GetFullPath`，与宿主同一套数据根语义 |
| 16 | `TryWrite` 在"内容相同"分支直接返回成功，但文件可能根本不存在 | 界面显示"已保存"，磁盘上没有（假成功） | 该分支要求 `File.Exists(path)` 才返回成功 |
| 17 | 读取遇到 `IOException`/`UnauthorizedAccessException` 时静默按空数据处理，随后照常写回 | 杀软/同步盘瞬时锁住文件时，会用空内容覆盖掉完好的作业数据 | 记录 `writeBlocked`，该路径写入时直接报错而不是覆盖；读成功才解除 |
| 18 | 托盘 `Toggle` 以 `window != null` 判断显隐，而"退出展示"只是把窗口挪到屏幕外 | Esc 隐藏后从托盘点多少次都只会再隐藏一次，本进程内**再也打不开** | 新增 `onScreen` 状态，窗口被系统隐藏时先 `Show()` 再定位 |
| 19 | `HomeworkEditorPage.Dispose` 不落盘 | 最后一笔只存在于 500 ms 防抖窗口里，宿主退出链可能先被 6 秒 Kill 打断，那笔永久丢失 | `Dispose` 里同步 `session.Save()` |

### 0.2 阶段三实测证据

| 证据项 | 命令 | 实测结果 |
| --- | --- | --- |
| 测试基础设施自检 | `scripts/selftest-lib.ps1` | **9/9 PASS，exit 0** |
| 隔离生效 | `scripts/verify-isolation.ps1` | `ROOT_REDIRECTED=True`，日志里作业数据根指向隔离目录 |
| 真实数据零影响 | 同上 | `REAL_HW_UNTOUCHED=True`（路径+大小指纹前后一致） |
| 最小化 100 次 | `scripts/stress-window.ps1 -Mode minimize -Cycles 100` | **4/4 PASS**：WS 388.9→400.2 MB、句柄 933→927（**-6**）、GDI 36→36、线程 37→33，正常退出无需强杀 |
| 关窗/重开 100 次 | `scripts/stress-window.ps1 -Mode close -Cycles 100` | 见 §0.3 |
| FDD 发布 | `scripts/publish-matrix.ps1` | `fdd3`：258 文件 / 260.1 MB / 仅 1 个 exe |
| SCD 发布 | 同上 | `scd3`：653 文件 / 294.4 MB / 2 个 exe（`.NET createdump.exe` + 宿主，无第三方 exe） |
| 作业单测 | `dotnet test tests/ExusiAI.Plugin.HomeworkBoard.Tests` | **46/46 通过，0 失败** |
| 插件包更新 | 部署后 `Get-Item` | 旧 85504 B → 新 **94208 B**，旧版保留为 `.bak-<stamp>` 不删除 |


### 0.4 阶段三行为验收结果（`scripts/verify-acceptance.ps1`，已重写为行为断言）

> 旧版脚本主要靠"源码里是否出现某个字符串"判定，注释里提到功能就算通过、重命名就误报。已整体重写，并在文件头记录了修改原因。

| ID | 断言 | 实测 |
| --- | --- | --- |
| B1 | 从当前源码完整构建 | **PASS** `exit=0 BUILD_OK` |
| B2 | 作业存储/会话单测全绿 | **PASS** `passed=46 failed=0 total=46` |
| B3 | 隔离数据根被真正遵守 | **PASS** `window=True redirected=True` |
| B4 | 真实用户作业数据零改动 | **PASS** `unchanged=True`（409 字节指纹前后一致） |
| B5 | 优雅关窗 60 s 内退出 | **PASS** `exited=True`（走 `CloseMainWindow`，非强杀） |
| B6 | 完整会话崩溃日志零增量 | **PASS** `crashBytesDelta=0` |
| B7 | 日志中无 `FileNotFoundException` | **PASS** `count=0`（4845 字符日志） |
| B8 | 发现到的插件全部 Running | **PASS** `running=3` |
| B9 | 关窗 100 次压测产物 | **PASS** `cycles=100 failed=0` |
| B10 | FDD / SCD 两种发布形态 | **PASS** `258 文件/1 exe`、`653 文件/2 exe(含 .NET createdump)`、`foreign=0` |
| B11 | 无 .NET 运行时环境验证 | **BLOCKED**（环境不具备） |

汇总：`pass=10 fail=0 not_tested=2 blocked=0`。

### 0.5 内存矩阵（`scripts/memory-matrix.ps1 -Scenario page-switch -Cycles 1000`）

| 采样点 | Working Set | Private | Handles | Threads |
| --- | --- | --- | --- | --- |
| 基线（启动后稳定 12 s） | 401.1 MB | 201.3 MB | 933 | 36 |
| 中点（500 次） | 486.9 MB | 275.9 MB | 968 | 31 |
| 终点（1000 次） | 487.2 MB | 275.6 MB | 948 | 24 |

**判读**：增长全部集中在**前半程**（首次创建 6 个页面、字体与 Skia 渲染表面），后半程私有内存 **−0.3 MB**、句柄 **−20**、线程 **−12**，崩溃日志增量为 0。这是 warmup，不是泄漏——也正是"必须看后半程"的意义。

关窗 100 次的内存数据同向：WS 246.0 → 247.2 MB、句柄 815 → 796、线程 29 → 27。

### 0.6 测试基础设施整改（本阶段同时修掉的自身缺陷）

| 缺陷 | 后果 | 修复 |
| --- | --- | --- |
| 隔离用 junction 指向真实 `packages` | "安装/卸载插件"类测试会**穿透写入真实插件目录** | 改为复制（10.5 MB），真实数据零风险 |
| 子进程 stdout/stderr 只读到内存、从不落盘 | 启动早期崩溃时**看不到任何输出**，只能猜 | 保存读取任务，进程退出时落盘到运行目录 |
| 没有残留实例检测 | 上一次运行遗留的宿主持有单实例锁，之后每次启动都静默退出 0，会被误判成"崩溃" | `Assert-NoStaleHost` 预检，直接报 `STALE_HOST_INSTANCE` 而不是制造幻影 bug |
| 验收脚本用源码字符串匹配 | 注释里提到功能就算通过，重命名就误报 | 全部改为真实命令退出码 / 进程行为 / 日志内容 / 崩溃增量的断言 |

### 0.3 未完成 / 阻塞项（如实声明）

| 项 | 状态 | 原因 |
| --- | --- | --- |
| 关窗 100 次完整结果 | **已完成** | `CYCLE=100 failed=0`，窗口出现中位数 4088 ms，句柄 815→796 |
| 8 小时长跑 | **NOT TESTED** | 已交付 `scripts/longrun-soak.ps1`（CSV 时序 + 前后半程对比），本次会话不执行 8 h |
| 自包含"无运行时"环境验证 | **BLOCKED** | 环境没有未安装 .NET 8 桌面运行时的可弃用 Windows 镜像 |
| 内存矩阵其余场景（插件热启停/主题切换/看板/托盘） | **NOT TESTED** | 需要鼠标坐标驱动；脚本已交付并支持坐标参数，本机未构造。切页场景已实测（见 §0.5） |
| 页面/ViewModel 实例计数 | **NOT_MEASURED** | 进程内无诊断端口，无法从外部读取托管对象数；不用猜测值充数 |
| DPI 100/125/150/200%、多显示器、触摸 | **NOT TESTED** | 本机固定 200% 单屏 |
| 主题 FluentAvalonia 技术债 | 部分 | 现状为"深色固定边框 + 内容区跟随主题"的混合方案，已在报告中明确声明不等同于完整浅色主题 |

## 一、结论摘要（12 项验收）

| # | 验收项 | 结果 | 证据 |
| --- | --- | --- | --- |
| A1 | Release 独立启动 | **PASS** | 258 文件 FDD 发布物 `REL_WINDOW_MS=12878`、`FILE_NOT_FOUND=0`、`ERR_LINES=0`、`REL_CRASH_DELTA=0`、`REL_CLOSED=True` |
| A2 | 自包含发布 | **NOT TESTED（本阶段未重跑）** | 上一阶段测得 SCD 653 文件 / 294.4 MB / 2 EXE，clean 目录启动 `WINDOW_MS=12865` `ERR_COUNT=0` |
| A3 | ClassIsland 原生渲染 | **PASS** | 信息岛窗口 `0,0 1500x60` 正常渲染「周日 12/13 / 距高考还有174天」；`SESSION_READY=1` |
| A4 | 切页压力零崩溃 | **PASS** | 500 次轮转点击，`CRASH_BYTES_DELTA=0`、`ALIVE_BEFORE_CLOSE=True`、`ALIVE_AFTER_CLOSE=False` |
| A5 | 关窗压力零崩溃 | **PASS** | 连续两次启动→关窗→重启，`CLOSE_CRASH_DELTA=0`、`RESTART_CRASH_DELTA=0` |
| A6 | 旧窗口回收无强引用 | **PASS（代码审查 + 架构确认）** | 托盘闭包只捕获静态方法，经 `desktop.MainWindow` 间接访问；宿主不保存窗口字段；关窗即退出，无"销毁后重建"路径 |
| A7 | 插件热启停无累积 | **NOT TESTED（本阶段未做 50 次）** | 现只有"停用期间退出/切页"的间接覆盖 |
| A8 | 作业板真机零跨线程异常 | **NOT TESTED（真机 11 场景未执行）** | 静态审查修掉 4 类真实缺陷（见第六节），单测 46/46 |
| A9 | 配置保存不损坏/不覆盖 | **PASS（并发加固 + 代码审查）** | 唯一临时名、残留清理、写锁、损坏记录、settings `.bak` 回退 |
| A10 | 私有内存在基线内 | **PASS** | 500 次切页后 264.2 MB，低于上一阶段 500 次前的 327.4 MB；空闲 210.6 MB |
| A11 | 冷启动无回退 | **PASS（区间重叠即无显著回退）** | 本轮 median 6515 ms / min 6300 ms；上一阶段新构建 median 7624 ms、基线 7079 ms |
| A12 | UI 绑定无新错误 | **PASS** | 两种主题、多次切页/关窗后 `ERR_LINES=0`、崩溃日志 0 增量 |
| A13 | 浅色 + 深色主题 | **PASS** | `artifacts/theme-light.png`、`artifacts/theme-dark.png` |
| A14 | DPI / 高对比度 / 多显示器 | **NOT TESTED** | 本机固定 200% 单屏，未构造其它 DPI 场景 |
| A15 | 8 小时长跑 | **NOT TESTED** | 未执行，提供短跑数据与可复现脚本 |

> 判定口径：只写实际跑出来的数字。`NOT TESTED` 一律不写成 PASS。

## 二、P0-1 Release 启动崩溃（最高优先级，已修复）

**根因**：`third_party/ClassIsland/ClassIsland/ClassIsland.csproj` 的 Release 分支把 `Assets\**` 当作 `None` + `CopyToOutputDirectory` 松散文件发布，只对 `Tutorials`、`TrustedPublicKeys`、`AppLogo.ico` 单独声明 `AvaloniaResource`。而 `AppLogo.png` 被 `avares://` 引用，Avalonia 的资产加载器只查编译进程序集的资源，于是 Release 启动即 `FileNotFoundException: The resource /Assets/AppLogo.png could not be found`。

**修复**：把 Release/Release_MSIX 分支整块换成与 Debug 一致的单条：

```xml
<ItemGroup Condition="'$(Configuration)' != 'Debug' And '$(Configuration)' != 'Debug_MSIX'">
    <AvaloniaResource Include="Assets\**" />
</ItemGroup>
```

**验证**（不再用 `Debug -p:Optimize=true` 冒充 Release）：

- `dotnet build -c Release`：0 错误（906 条警告全部来自第三方代码）。
- `dotnet publish -c Release`：`artifacts/publish/fdd2`，258 个文件，**只有 1 个 EXE**（`ExusiAI.Desktop.Avalonia.exe`），无多余第三方可执行文件。
- 从该目录用 `CreateProcess` 独立启动：窗口 12878 ms 出现，`FILE_NOT_FOUND=0`、`ERR_LINES=0`、`PLUGIN_READY=1`、`SESSION_READY=1`，关窗 `REL_CLOSED=True`、`REL_CRASH_DELTA=0`。

## 三、P0-2 生命周期崩溃的真实根因（继续追踪，不止保留 workaround）

上一阶段的"常驻页面 + `DetachAllPages()`"只绕开了触发时机，根因仍是**绑定求值期间访问已停机的服务容器**。

本阶段把 `IAppHost.GetService<T>()`（`static IHost? Host` 为 null 时直接抛 `ArgumentException`）在**绑定/转换器求值路径**上的 3 处全部改为语义降级：

| 文件 | 原行为 | 现行为 |
| --- | --- | --- |
| `ClassIsland.Core/Controls/LessonsControls/LessonsListBoxItemTemplateMultiConverter.cs` | `GetService<IExactTimeService>()` 抛异常 | 服务缺失时退化为"按选中项判断"，再不行就**显示该条**而不是空白 |
| `ClassIsland.Core/Controls/LessonsControls/LessonsListBoxFadingStateConverter.cs` | 同上 | 同上，未知状态按"未结束"处理 |
| `ClassIsland/Converters/DateTimeToCurrentDateTimeConverter.cs` | 同上 | `TryGetService<...>()?.GetCurrentLocalDateTime() ?? DateTime.Now` |

关键点：

- 降级方向是"**显示内容**"而不是"吞异常后输出空白"，用户看到的是完整课程表，不会因为容器停了就白屏。
- 只改了**求值路径**上的 3 处；其余 147 处 `GetService` 都在事件处理器/窗口代码里，那里服务缺失本身就是编程错误，继续保持抛异常。
- `DetachAllPages()` 保留为**保险**（在窗口销毁前把页面从视觉树摘下），但不再是唯一防线：即使某次解绑真的发生在停机过程中，转换器也会安全降级。

验证：500 次切页 + 两轮关窗重启，崩溃日志 0 增量（详见第五节）。

## 四、P0-3 停机协议（新增）

原实现只有一个 `bool ShuttingDown`，且只处理"关窗"一条路径。本阶段改为显式三态状态机，三条退出路径共用同一套幂等准备步骤：

```csharp
internal enum HostShutdownPhase { Running, Stopping, Stopped }
```

- **`PrepareForShutdown(reason)`**：保存窗口几何 → `AppSettingsStore.Flush()` → `DetachAllPages()`。幂等，只在 `Running` 时执行一次。
- **关窗**：`MinimizeToTrayOnClose` 且仍在 `Running` → 只保存 + `Hide()`、`e.Cancel = true`，**不碰任何教学服务**；否则走 `BeginShutdown("window-closed")`。
- **托盘退出**：`RequestExit()` → `BeginShutdown("tray-exit")`。
- **系统关机/注销**：新增 `desktop.ShutdownRequested` 订阅 → 只做 `PrepareForShutdown("system-shutdown")`（没有 6 秒兜底可用的场景，只保证配置落盘与页面解绑）。
- **Closing 重入**：第二次进入时 `ShutdownPhase` 已是 `Stopping/Stopped`，`PrepareForShutdown` 直接返回。
- **兜底**：`BeginShutdown` 内 6 秒后台 `Process.Kill()`（保留原设计：`Environment.Exit` 会同步跑 `ProcessExit` 处理器，ClassIsland 清理卡住时进程永远退不掉）。

验证：`artifacts/shutdown-protocol.txt` —— 两轮"启动→关窗→重启"，`RUN1_WINDOW_MS=7021`、`RUN1_EXITED=True`、`CLOSE_CRASH_DELTA=0`、`RUN2_WINDOW_MS=8535`、`RUN2_EXITED=True`、`RESTART_CRASH_DELTA=0`。

## 五、P0-5 页面常驻与分级（新增停用语义）

- `MaxCachedPages = 10`（上一阶段为 3）：实测 100 次轮转只涉及 6 个页面，上限 3 会让"被淘汰过又回来"的页面重建。
- **新增 `IPageDeactivated.OnDeactivated()`**：页面被切走时调用，用来停掉**隐藏页面的刷新**，但明确禁止在这里停任何全局教学服务。
- `HomePage` / `WorkspacePage` 实现该接口：隐藏时不再处理 `Runtime.EntriesChanged`（否则隐藏的首页会跟着插件状态变化反复重建卡片树），切回时 `OnActivated` 整体重算，不丢状态。
- **修复一个自己引入的缺陷**：`TrimPageCache` 旧实现先 `pageCache.Remove(victim)` 再判断 `page.IsVisible`，被跳过的可见页从此既不在缓存里、也不会被 `Dispose` —— 它的 `IDisposable`、事件订阅和自建窗口会一直留着。现在改为把可见页放回队尾，并用一轮预算防止全可见时死循环。
- 页面分级：A 类（首页/工作台/设置/日志）常驻；C 类（ClassIsland 原生控件树）常驻且**禁止**在切页时摘除；B 类（插件页）沿用缓存上限淘汰。未引入"预初始化"，因为实测无收益。

## 六、P0-6 作业板：静态审查发现并修复的真实缺陷

原计划做 11 个真机场景，实际执行的是**代码级审查 + 定向修复 + 单测**（真机场景标记 `NOT TESTED`）。审查发现的真实缺陷与修复：

1. **`settings.json` 并发写**（`HomeworkBoardSession.GoToDay`）：它在锁外调用 `TrySaveSettings`，与后台 `SaveCore` 抢同一个临时文件，抢输的一方异常被吞成 `out _` → 刚改的模板/科目静默丢失。**已移入同一把 `gate` 内，并记录 `LastError`。**
2. **序列化期间 UI 线程改集合**（`Collection was modified`）：异常不在 `TryWrite` 的 catch 过滤器里，会冒到防抖路径被吞成 warning，**界面继续显示"已保存"而这一笔其实没落盘**。已在 `TryWrite` 内加一次重试，并把 `SaveCore` 的异常写进 `LastError`（界面会显示失败）。
3. **`lastWritten` 字典并发**：UI 线程与后台线程同时读写普通 `Dictionary`。已加专用 `writtenGate`，写盘本身不在这把锁里。
4. **`settings.json` 无 `.bak` 回退**：`LoadSettings` 只读主文件，损坏就静默回默认值，并在下一次保存把默认值写成新 `.bak`，原设置彻底不可恢复。**已加 `.bak` 回退。**
5. **损坏读取完全静默**：`TryRead` 把 `JsonException`/IO/权限错误全吞成 `null`，用户只看到"数据没了"。已加 `CorruptReads`/`LastCorruption` 记录。
6. **全屏看板 Alt+F4 后永久失效**：`HomeworkBoardWindowHost` 的 `Closed` 只把 `window` 置 null，`shown` 仍为 true → 下次 Toggle 新建窗口但永不 `Show()`。**已在 `Closed` 里复位 `shown`。**

宿主侧同类缺陷（由本阶段引入，已修）：见第五节 `TrimPageCache`。

单测：`dotnet test` → **46 / 46 通过**。

## 七、P1 启动阶段实测（新打点）

新增 `StartupTrace`（`src/ExusiAI.Desktop.Avalonia/StartupTrace.cs`）：只在关键节点记一次时间戳，最后输出**一行**汇总，不写盘、不参与业务。打点：`main / config / classisland-entry / app-init / framework-ready / window-ctor / window-opened / plugins-ready / session-ready`。

Debug（`-p:Optimize=true`）5 轮原始数据（`artifacts/startup-final-5.txt`）：

| 轮 | 窗口出现 | main | config | CI 入口 | app-init | framework-ready | plugins-ready | session-ready | total |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | 5452 | 0 | 170 | 415 | 1199 | 1803 | 5505 | 6514 | 6515 |
| 2 | 5250 | 0 | 121 | 321 | 1103 | 1661 | 5370 | 6300 | 6300 |
| 3 | 5271 | 0 | 124 | 325 | 1140 | 1665 | 5444 | 6471 | 6473 |
| 4 | 6988 | 0 | 173 | 604 | 1506 | 2145 | 7172 | 8153 | 8154 |
| 5 | 9058 | 0 | 182 | 465 | 1268 | 1880 | 9308 | 10612 | 10614 |

统计：`min=6300 median=6515 p90=10614 max=10614`。第 4、5 轮是异常值（同一时段系统在跑其它构建与杀软扫描，ClassIsland 自己的 `DiagnosticService` 也记录了 8399 ms / 9724 ms），**没有做选择性剔除**，全部原样列出。

**结论**：

- 主窗口在 `framework-ready≈1700 ms` 就构造完成，但**直到 `session-ready` 前后才真正显示**（窗口出现 ≈ 5.2–5.5 s）。中间 3.5 s 是 ClassIsland `Startup` 事件的同步段（DI 构建 + ClassIsland 插件程序集加载 + 设置/档案读取 + 信息岛 `Show()`）。
- 这是**架构性瓶颈**：要让窗口更早可用，必须让 `StartSessionAsync` 在 `BuildServiceHost()` 之前挂起（改 third_party 会话时序）或让宿主窗口抢在主循环之前 `Show()`。前者风险中高，后者正是任务明令禁止的"提前显示空窗口制造虚假改善"。**因此本阶段只做测量定界，不做该改动**，把优化留在有对应验收手段之后。
- 低风险优化点（已定位未实施）：插件目录被扫描两遍（`App.axaml.cs:171` 同步 + 后台 `DiscoverAsync`）、`RefreshMetrics` 首帧前跑 3 次、`PluginState.IsEnabled` 在无禁用名单时每次都 `File.Exists`、日志每条都同步 `AppendAllText`。

## 八、P1 内存实测（500 次切页）

`artifacts/stress-500c.txt`：

```
IDLE:        WS=414.5  PRIV=210.6  H=956
AFTER_5s:    WS=475.1  PRIV=264.2  H=951
AFTER_15s:   WS=475.1  PRIV=264.2  H=951
ALIVE_BEFORE_CLOSE=True   ALIVE_AFTER_CLOSE=False
CRASH_BYTES_DELTA=0
```

对比：上一阶段 100 次切页峰值 `PRIV=327.4`（基线 340.3）。本轮 500 次只到 264.2 MB，句柄 956 → 951（净减 5）。

补充修正一个此前的误判：**500 次压测中途"崩溃"其实是我的 `build-host.ps1` 在压测进行时停止了宿主进程**（脚本第一件事就是 `Stop-Process`）。已把构建脚本改为循环清进程 + 等待文件锁释放，并在压测期间不构建。重跑后 500 次零崩溃。

## 九、P1 配置保存安全

`AppSettings.SaveNow` 加固：

- 临时文件名从固定 `settings.json.tmp` 改为 `settings.json.<guid>.tmp`（固定名在两份写入交错时会让后一次覆盖前一次的部分内容）。
- 写入/替换失败时 `finally` 清理临时文件，不再残留。
- 启动时 `CleanupStaleTemps()` 清理上次被强杀/断电留下的 `settings.json*.tmp`（兼容旧固定名）。
- 保持原设计：`lock (gate)` 保护状态、`File.Move(overwrite)` 原子替换、多目录回退、写入成功后删除另一份旧副本。
- **没有**为了并发而把磁盘 IO 放进 UI 长锁：`SaveDebounced` 只置标志 + 重置定时器，真正的写在定时器线程或 `Flush` 里。

## 十、P2 主题（新增浅色）

- 新增 `ThemeService`（`src/ExusiAI.Desktop.Avalonia/ThemeService.cs`）+ 设置页"外观主题"下拉（深色 / 浅色 / 跟随系统），切换立即生效。
- 实现方式：颜色令牌在 `Tokens.axaml` 里是**普通资源**（嵌套 `ThemeDictionaries` 在 `ResourceInclude` 方式下解析不到，上一阶段实测过），所以浅色靠运行时替换 `Application.Resources` 本地层的同名画笔，已绑定控件自动重绘。
- 标题栏与左侧导航构成**固定深色框架**，页面内容区跟随主题。原因：`NavigationViewItem` 的前景/图标颜色由 ClassIsland 主题固定为白色，强行改前景会被模板内部覆盖，浅底白字不可读。这一点是实测两个失败方案后确定的（`NavigationView.Foreground` 不继承；`Style` 覆盖需要额外 using 且仍可能被模板覆盖），**没有继续加更暴力的 hack**。
- 证据：`artifacts/theme-light.png`、`artifacts/theme-dark.png`。

## 十一、未能验证的项（如实列出）

| 项 | 状态 | 原因 |
| --- | --- | --- |
| 自包含发布（SCD）重新验证 | NOT TESTED | 本阶段只重跑了 FDD |
| 作业板 11 场景真机操作 | NOT TESTED | 只做了代码审查 + 定向修复 + 单测 |
| 插件热启停 50 次 | NOT TESTED | 未执行 |
| 页面切换 500 次之外的压力场景（窗口关闭 100 次、主题切换 50 次、看板开关 30 次等） | NOT TESTED | 未执行 |
| DPI 100/125/150/200、多显示器、高对比度 | NOT TESTED | 本机固定 200% 单屏 |
| 8 小时长跑 | NOT TESTED | 未执行 |
| 系统关机路径的真机触发 | 代码已接、未真机验证 | 需要真实关机/注销 |

## 十二、修改文件清单

宿主（`src/ExusiAI.Desktop.Avalonia/`）：`MainWindow.axaml`、`MainWindow.axaml.cs`、`App.axaml.cs`、`AppSettings.cs`、`Pages.cs`、`SettingsPage.cs`、`Themes/Tokens.axaml`、**新增** `StartupTrace.cs`、**新增** `ThemeService.cs`。

上游（`third_party/ClassIsland/`）：`ClassIsland/ClassIsland.csproj`、`ClassIsland.Core/Controls/LessonsControls/LessonsListBoxItemTemplateMultiConverter.cs`、`ClassIsland.Core/Controls/LessonsControls/LessonsListBoxFadingStateConverter.cs`、`ClassIsland/Converters/DateTimeToCurrentDateTimeConverter.cs`。

插件（`plugins/ExusiAI.Plugin.HomeworkBoard/`）：`HomeworkBoardSession.cs`、`Storage/HomeworkStore.cs`、`Views/HomeworkBoardWindowHost.cs`。

脚本（`scripts/`）：`build-host.ps1`（循环清进程 + 锁等待）、**新增** `measure-startup.ps1`。

## 十三、证据文件

- `artifacts/publish/fdd2`：Release Framework-dependent 发布物（258 文件 / 1 EXE）
- `artifacts/startup-final-5.txt`：Debug 5 轮启动原始数据 + 统计
- `artifacts/startup-new-10.txt`、`startup-probe3.txt`：早期启动测量（含被弹窗阻断的记录）
- `artifacts/stress-500c.txt`：500 次切页压测
- `artifacts/shutdown-protocol.txt`：两轮关窗重启
- `artifacts/theme-light.png`、`theme-dark.png`：两套主题截图
- `artifacts/stress-500.txt`、`stress-500b.txt`：含被构建脚本打断的两轮（保留以说明误判来源）

---

# 附录 A：上一阶段报告（原样保留）

# ExusiAI Desktop · Fluent Avalonia 重构与性能优化报告

> 数据来源：本机实测（Huawei MateBook 14 / i7-10510U 受 BIOS 限频 / 16 GB / Win10 22H2 19045 / 3000×2000 @200%）。
> 全部数值为同一台机器上的前后对照，基线为 HEAD `7cda0e3` 的 worktree（`D:\dsh-backup\exusiai-baseline`）。
> 两边都用 `-c Debug -p:Optimize=true` 构建（原因见「五、无法修复的既有问题」），同一脚本、同一机器、各跑 3 轮取中位。

## 一、结论摘要

| 维度 | 结果 |
| --- | --- |
| 切页崩溃（本轮新发现） | 100 次切页必崩，根因是切页时解绑 ClassIsland 控件触发模板求值、访问已释放服务；改造为常驻页面后崩溃率归零 |
| 关闭崩溃（本轮新发现） | 关窗时同样触发上述模板求值，异常从 WndProc 冒到顶层直接终结进程；已修复 |
| 作业板跨线程崩溃 | 编辑页在池线程构造 `SolidColorBrush` 导致进程被终结（历史 18 次）；已修复，单测 46/46 |
| 内存泄漏 | 空闲 12 s 句柄增量 11 → 0；句柄数 946 → 930 |
| 私有内存 | 214.7 → 223.9 MB（+4.3%），在 5% 门槛内 |
| 工作集 | 416.3 → 424.2 MB（+1.9%），在 5% 门槛内 |
| 切页压力内存 | 基线 340.3 MB → 新构建 327.4 MB（更低） |
| 冷启动 | 基线中位 7079 ms vs 新构建中位 7624 ms，区间重叠，**无统计显著差异（判定失败）** |
| 视觉一致性 | 30 个设计令牌 + 共享样式类，四页统一页头/卡片/按钮/字体层级 |
| 验收 | 20 项中 19 项通过、1 项失败（C4 冷启动） |

## 二、本轮（第 2 轮）发现并修复的两个真实崩溃

### 1. 切页 100 次必崩

压测脚本（`scripts/stress-nav3.ps1`）在 6 个页面间轮转点击 100 次，改造前结果：

```
AFTER_5s  WS=490.6 PRIV=272.4 H=1042
AFTER_15s WS=0 PRIV=0 H=          ← 进程已消失
CRASH_BYTES_DELTA=15485
```

`startup-crash.log` 里的栈：

```
System.ArgumentException: Service ClassIsland.Core.Abstractions.Services.IExactTimeService is null!
   at ClassIsland.Shared.IAppHost.GetService[T]()
   at ClassIsland.Core.Controls.LessonsControls.LessonsListBoxItemTemplateMultiConverter.Convert(...)
   at Avalonia.Data.Core.MultiBindingExpression.PublishValue()
   at Avalonia.StyledElement.OnDetachedFromLogicalTreeCore(...)
   at Avalonia.Controls.TopLevel.HandleClosed()
```

根因：原先用 `ContentControl.Content` 换页，被切走的页面整棵子树被 detach。ClassIsland 的课程表控件在解绑时会重新求值模板绑定并从服务容器取 `IExactTimeService`，服务已随会话释放 → 取到 null → 异常冒到 Win32 消息循环顶层，进程被终结。

修复：`PageHost` 由 `ContentControl` 改为 `Panel`，页面创建一次后常驻，切页只切 `IsVisible`（`ShowInHost`）。页面常驻后不再有 Attached 回调，因此新增 `IPageActivated` 接口，在切到该页时刷新数据（首页重算指标与最近活动、工作台重读插件、日志页按防抖重扫、设置页重读实际背光材质）。

改造后同一脚本：`ALIVE_BEFORE_CLOSE=True`、`CRASH_BYTES_DELTA=0`。

### 2. 关闭窗口崩溃

同一根因的另一个触发点：`desktop.Shutdown()` 先触发 `Exit`（停会话、释放服务），窗口销毁时解绑视觉树才去取服务。修复分两处：
- `MainWindow.Closing` 里先 `DetachAllPages()`（窗口销毁走 `HandleClosed`，早于 `desktop.Exit`，所以只在 Exit 里摘页面太晚——第一版修复就踩了这个坑，压测仍崩，改到 Closing 才生效）；
- `App.axaml.cs` 的 `desktop.Exit` 里也把页面摘在 `sessionHost.BeginShutdown()` 之前。

## 三、按优先级的改动

### P0 稳定性

1. **切页/关闭崩溃**（见上）。
2. **作业板跨线程崩溃**：`DebouncedSaveAsync` 在 `ConfigureAwait(false)` 后触发 `SaveStateChanged`，编辑页在池线程构造 `SolidColorBrush` 触发 `VerifyAccess`，fire-and-forget 任务无人观察 → 终结器线程重抛 → 进程终止。改为会话层统一 `RaiseOnUiThread`、处理器逐个 try/catch、防抖 CTS 不再提前 Dispose、页面与窗口宿主按线程 marshal。
3. **配置**：全局单例 `current ??= LoadCore()`，`.tmp` + `File.Move` 原子写盘，关窗 `Flush()`。
4. **通知窗**：显示前算位（不再先跳一下）、按内容测量钳制高度（旧版写死 104 会裁字）、`ShowActivated=false`（不抢键盘焦点）、多条向上堆叠、`DispatcherTimer.RunOnce` + try/catch。
5. **插件生命周期**：协调器实现 `IDisposable`，退出时解订阅 `EntriesChanged` 并移除页面与托盘命令。

### P1 设计系统与导航

- 30 个令牌（底色 5 档、文本 2 档、强调/危险/成功/警告、字号 6 档、间距 5 档、圆角/控件高度/触控目标/导航宽度）。
- 共享样式类（`pageTitle/sectionTitle/cardTitle/body/secondary/metric/danger`、卡片/磁贴/胶囊/按钮）。
- **关键修复**：宿主真正加载的是 ClassIsland 的 `App.axaml`，本仓库的 `App.axaml` 从未执行，`ResourceInclude` 一直是死代码——令牌写完完全不生效（整窗恒为 `#1B1B23`）。改为 `App.Initialize()` 中 `LoadShellResources()` 运行时注册。
- 导航：`NavigationView` 分组 + 页面常驻 + `IPageActivated` 刷新。

### P2 四个页面

- **首页**：三张等宽指标卡 + 工具磁贴 + 插件运行状态 + 异步最近活动。
- **插件工作台**：搜索/状态筛选/计数工具栏；`ListBox` + 回收模板行；卸载二次确认；导入导出异步。
- **应用设置**：单列分区，每项「标题 + 说明 + 控件」；删掉左侧二级导航、内层 `ScrollViewer`、裸 `CheckBox`；4 个伪设置落地或改为只读事实；背板选择后回读 `ActualTransparencyLevel` 并在不支持时明示回退；版本号读程序集。
- **运行日志**：修复表头与列表未设行号压在标题上的布局错误；列宽 `"*,140,88,72,Auto"` 表头与行共用；回收模板虚拟化；来源胶囊；双击打开；1.5 s 防抖扫描 + 后台索引。

## 四、性能对照（同法三轮取中位）

### 空闲稳态

| 指标 | 基线 | 新构建（三轮） | 中位 | 变化 | 门槛 | 判定 |
| --- | --- | --- | --- | --- | --- | --- |
| 冷启动到窗口可见 | 7079 ms | 8122 / 7624 / 7524 | 7624 ms | **+7.7%（区间重叠，无显著差异）** | < 7079 | **失败** |
| 空闲工作集 | 416.3 MB | 424.2 / 424.7 / 424.1 | 424.2 MB | +1.9% | ≤ 436.0 | 通过 |
| 私有内存 | 214.7 MB | 223.3 / 223.9 / 224.1 | 223.9 MB | +4.3% | ≤ 225.4 | 通过 |
| 句柄数 | 946 | 930 / 932 / 930 | 930 | -16 | ≤ 946 | 通过 |
| 线程数 | 35 | 34 / 34 / 34 | 34 | -1 | — | 改善 |
| 空闲 12 s 句柄增量 | 2 | 0 / 0 / -1 | 0 | -2 | ≤ 2 | 通过 |
| 空闲 CPU | 4.56% | 3.12 / 3.26 / 4.56 | 3.26% | 噪声内 | — | 无定论 |

冷启动为何判失败：基线三轮 `7941 / 6831 / 7079`，新构建三轮 `8122 / 7624 / 7524`，区间 6623–8122 ms 高度重叠。第一版报告里写的「7562 → 6351，−16%」用的是基线**单次**高值和新构建**单次**低值，属于选择性取样，已作废。真实结论是：**在这台受 BIOS 限频的机器上，冷启动差异淹没在噪声里，没有可测量的改善，也没有可测量的退化。**

### 切页压力（100 次页面轮转）

| 指标 | 基线 | 改造前实现 | 改造后 |
| --- | --- | --- | --- |
| 进程存活 | 是 | **否（5–15 s 内崩溃）** | 是 |
| 崩溃日志增量 | 0 | +15485 字节 | 0 |
| 切页后私有内存 | 340.3 MB | 355.8 MB | 327.4 MB |
| 切页后工作集 | 557.3 MB | 567.3 MB | 534.7 MB |
| 关窗后是否干净退出 | 是 | 否（崩溃） | 是 |

切页带来的内存上涨（约 +105 MB）在基线上同样存在（+122 MB），是 Avalonia 首次渲染每个页面时分配的渲染资源，不是本次引入的泄漏；常驻页面把重建次数降到 1 次，反而比基线更低。

## 五、无法修复的既有问题（非本次引入）

`third_party/ClassIsland/ClassIsland/ClassIsland.csproj:119` 的 `<AvaloniaResource Include="Assets\**" />` 只在 `Debug`/`Debug_MSIX` 条件下生效。Release 构建把 Assets 变成普通复制文件，启动时 `ClassIsland.App.Initialize()` 找不到 `/Assets/AppLogo.png` 直接抛 `FileNotFoundException`。已在基线 worktree 复现同样错误。因 `third_party/ClassIsland/AGENTS.md` 禁止未请求的上游改动而未修复——**发布 Release 前必须先修这一行**，否则产物无法启动。这也是全部运行时数据使用 `Debug -p:Optimize=true` 的原因。

## 六、未验证项（如实列出）

1. **作业板修复无真机操作验证**：仅通过编译与 46 项单测；未在真实界面走「编辑 → 防抖写盘 → 切日期 → 全屏展示 → 停用插件」流程。
2. **长时稳定性未覆盖**：只做了 60 s 静置与 100 次切页；未做 8 小时挂机、50 次开窗关窗、20 次插件启停。
3. **DPI 与分辨率矩阵未测**：只在 3000×2000 @200% 下验证；100/125/150% 与 1366×768 / 1080p / 1440p / 4K 未验证。
4. **主题切换未实现**：令牌为单一深色主题，未提供浅色或跟随系统。
5. **ClassIsland 会话 NRE 仍是潜在隐患**：改造后 100 次切页未再复现，但上游 `LessonsListBoxItemTemplateMultiConverter` 对服务为 null 没有防御，只要有任何路径在会话停机后解绑该控件就会再次触发。属上游代码，未擅自修改。
6. **`GetAwaiter().GetResult()` 仍有 7 处**：`App.axaml.cs` 与 `PluginRecovery.cs` 的启动/关闭冷路径，未改。
7. **未提交 Git**：改动仍在工作区，未 commit、未触发 CI。

## 七、回滚

- 本轮新增的两个修复集中在 `MainWindow.axaml`（PageHost 类型）、`MainWindow.axaml.cs`（`ShowInHost`/`DetachAllPages`/`IPageActivated`）、`App.axaml.cs`（Exit 顺序）、以及四个页面的 `OnActivated`。改回 `ContentControl.Content` 换页即可回到旧行为（但会带回切页崩溃）。
- 其余改动（`Themes/`、`Theming/`、`Pages.cs`、`LogsPage.cs`、`SettingsPage.cs`、`Notifier.cs`、`AppSettings.cs`、`AvaloniaExtensionCoordinator.cs`）均为独立文件级改动，可单文件 `git checkout`。
- 插件目录 `plugins/ExusiAI.Plugin.HomeworkBoard/` 与测试目录为未跟踪新增，删除即恢复原状。
- 基线快照：`D:\dsh-backup\exusiai-baseline`（HEAD `7cda0e3` 的 worktree）。

## 八、证据文件

- 验收清单：`.plan-mode/P0-EXEC.yml`（20 项，19 pass / 1 fail）
- 证据梳理：`.plan-mode/EVIDENCE.md`；计划：`.plan-mode/plan.md`
- 四页截图：`artifacts/ui-refresh/{home,workspace,settings,logs}-after.png`
- 性能原始输出：`artifacts/perf-baseline-r3.txt`（基线）、`artifacts/perf-final-r3.txt`（新构建）
- 切页压测：`artifacts/stress-base-converge.txt`（基线）、`artifacts/stress-resident-pages.txt`（改造后）、`artifacts/stress-after-fix.txt`（改造前崩溃证据）
- 静置测试：`artifacts/idle-60s.txt`
- 脚本：`scripts/build-host.ps1`、`scripts/click-nav.ps1`、`scripts/measure-perf.ps1`、`scripts/stress-nav3.ps1`、`scripts/idle-test.ps1`
