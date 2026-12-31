# ExusiAI Desktop · r11/r77 三项 P1 整改与验证报告（r80）

## 一、结论与范围

- 基线分支：`feat/ui-review-v2`；HEAD：`d10dc4ed074684d8c60633e0489e36f6b2d61bc3`；保留 r77/r11 既有未提交工作区。
- 本轮仅处理审核的三项 P1：P1-1 冲突重载/确认事务；P1-2 宿主预算超时后迟到成功 Lease 撤销；P1-3 约束 r77 新增符号链接测试夹具文件所有权。未扩张 P2，未修改普通退出/关机策略、内嵌 ClassIsland、单托盘、宿主主题或 `AutomaticRestartEnabled=false`。
- **结论：三项 P1 的代码整改与当前环境可执行的针对性证据已关闭，可交付用户复审；不代表全部 P2、真实 OS 行为或完整生产验收完成，不建议绕过复审直接合并。**
- 本轮无真实 `git add`、提交、推送、PR、CI、换分支、重置或子智能体；真实暂存区仍为 0。七个 `.plan-mode` 文件、旧归档与用户本地原件未纳入新补丁或改写。

## 二、最终验证（r80 实测，不沿用 571）

最终证据目录：`artifacts/r10-tmp/r80-p1-final/`。

| 检验 | 结果 | 证据 |
|---|---|---|
| 依赖还原 | exit 0；所有项目最新，还原输出 0 警告 | restore.log, exit-codes.txt |
| Desktop Release（正常完整构建） | exit 0；0 错误；MSBuild 汇总 911 个既有警告 | desktop-release.log |
| Shared net8.0 | exit 0；0 错误；0 警告 | shared-net8.log |
| Shared net472 | exit 0；0 错误；0 警告 | shared-net472.log |
| ExusiAI.Core.Tests | 38 通过 / 0 失败 / 0 跳过 | core-tests.log |
| ExusiAI.Theme.Tests | 5 通过 / 0 失败 / 0 跳过 | theme-tests.log |
| ExusiAI.Extension.Runtime.Tests | 156 通过 / 0 失败 / 0 跳过 | runtime-tests.log |
| ExusiAI.Plugin.HomeworkBoard.Tests | 243 通过 / 0 失败 / 0 跳过 | homework-tests.log |
| ExusiAI.ClassIsland.Tests | 106 通过 / 0 失败 / 0 跳过 | classisland-tests.log |
| ExusiAI.Desktop.Avalonia.Tests | 52 通过 / 0 失败 / 0 跳过 | desktop-tests.log |
| **六套合计（逐份日志求和）** | **600 通过 / 0 失败 / 0 跳过** | 同上六份最终日志 |

- 最终六个测试命令均为 `dotnet test <project> -c Release --no-restore --nologo -v minimal`，每个项目单独退出 0。六份最终日志均无测试失败或跳过；合计 600 为上述实际通过数求和，较 r77 的 571 净增 29（新增专项 11+10+8=29 项，移除两处不安全旧夹具各 1 项）。
- 依赖还原命令：`dotnet restore ExusiAI.sln --nologo -v minimal`。它报告全部项目已是最新，故本轮不是从空 NuGet 缓存冷还原。
- 构建命令：Desktop 为 `dotnet build src/ExusiAI.Desktop.Avalonia/ExusiAI.Desktop.Avalonia.csproj -c Release --no-restore --nologo -v minimal -p:BuildNumber=r80-final`；Shared 为同项目 `-c Release --no-restore -f net8.0` 与 `-f net472` 分别构建。
- **警告归因（未压制）**：Desktop Release 的 911 个警告来自既有第三方上游/生成代码的分析器与编译器诊断，主要族为 CS1591 文档、可空性/未使用成员/过时 API、PInvoke003/004 的 CsWin32 输入诊断、MVVMTK0034，以及第三方 ClassIsland.Core 打包的 **依赖警告 NU5104**（稳定包引用 AvaloniaUI.DiagnosticsSupport 预发布版本）。日志含实时与摘要重复显示；未出现 NU1903。P1 本轮修改的宿主 App.axaml.cs、HomeworkStore.cs、HomeworkBoardSession.cs、HomeworkEditorPage.cs、TestPlugin.cs、新增支持文件与测试文件均无编译警告诊断；Shared 双目标与最终六份测试日志无警告输出。未改 NoWarn/TreatWarningsAsErrors/分析器配置，未新增抑制。
- **已有静态门禁**：仓库未配置独立 lint/format CI 步骤；已有静态检查为 Directory.Build.props 的 `AnalysisLevel=latest`、`GenerateDocumentationFile=true`、SDK/Roslyn 分析器与警告即错误设置（第三方项目有自己的 Global.props 设置，故仍显示既有第三方警告），由上述 Release 编译实际执行；Desktop 的既有 `AutomaticRestartSafetyPolicyTests` 静态策略测试在 52 项通过中再次通过：`AutomaticRestartEnabled` 仍为 false 且提示手动恢复。另检查最终差异只纳入指定源码/测试/说明，真实暂存 0（见交付补丁校验）。
- **环境/工具真实失败记录**：最终验证后台作业曾被读取工具自身的等待超时中止一次；当时还原、Desktop/Shared 构建、Core/Theme 已完整退出 0，Runtime 日志不完整。随后未采用该不完整日志，而是在最终同一 Release 产物上逐一重跑 Runtime、Homework、ClassIsland、Desktop 四个套件，最终覆盖保存全部六套完整日志并全部退出 0。这是执行工具中断，不是编译或测试断言失败，不计作代码失败或通过样本之外的豁免。
- 最终主要二进制 SHA-256 见 `final-dll-sha256.txt` 及交付摘要。最终产物只做编译、反射/真实 ExtensionRuntime 测试与测试套件执行；**本轮没有用最终 Release 可执行文件做真实桌面交互、普通启退或冲突日人工点击烟测**。历史累计真实应用成功运行仍为 51，不计入本轮新证据。

## 三、P1-1 冲突处理只影响授权日期正文并保持设置/保护一致

### 生产文件与方法

1. `plugins/ExusiAI.Plugin.HomeworkBoard/Storage/HomeworkStore.cs`
   - `ConflictInfo` 增加可选 `Revision`/`Fingerprint`；`ConflictBaseline` 存修订；每次 `RecordConflict` 对照更新递增 `conflictRevision`。
   - `ReadConflictReloadCandidate(date, expectedRevision, expectedFingerprint)`：锁内核对授权冲突编号、原始指纹，只读 `Probe/ValidateDay`，明确 Valid/Missing/不可读；变化时只更新只读对照与保全现场，不 Remember、不清 `writeBlocked/conflicts`。支持测试屏障的读写前/后钩子不改变生产语义。
   - `TryCommitConflictReload(...candidate...)`：交接前再次 Probe，必须仍同时匹配授权编号、指纹、候选字节；成功才清该路径写保护/冲突并 Remember 或按明确缺失清 persisted；再次变化更新对照并保留保护。缺项不会伪装成普通空白成功。
   - `TryConfirmConflictRecoveryCore` 绑定授权 Revision/Fingerprint，在存储锁内重读磁盘、序列化/验证草稿、核对同一现场后才清除写保护并写入回读；异常/写失败恢复保护。旧公开 `TryConfirmConflictRecovery` / `TryReloadDayAfterConflict` 保留为兼容包装。
2. `plugins/ExusiAI.Plugin.HomeworkBoard/HomeworkBoardSession.cs`
   - `ConfirmConflictRecoveryAsync`：gate 内锁定日期、`dayEpoch`、`changeRevision`、正文/设置脏修订与正文签名并取得独占过渡；写盘后同一交接核对所有权，成功才推进正文代次/持久签名。设置仍脏时不借用其他日期 SaveAsync，而是在同一过渡等待仅设置保存结果；正文回读已提交而设置仍失败时返回 false（整体未 Saved），保留设置、失败信息与重试能力，不在确认失败/停机/Dispose 时提前清状态。
   - `ReloadAfterConflictAsync(acceptExternalDeletion=false)`：锁外只读候选，回到锁内再次核对未 Dispose/未冻结/仍拥有过渡/日期代次与两修订未变，才调用两阶段交接。成功只替换授权日正文、推进 `dayEpoch`/持久签名，不调用启动 Load、不重读或重置 Settings；外部删除首次明确拒绝并要求单独确认，确认后清空该日草稿且不重建磁盘文件。设置仍脏则重排仅设置防抖保存，保留设置对象、脏修订与失败信息。
3. `plugins/ExusiAI.Plugin.HomeworkBoard/Views/HomeworkEditorPage.cs`
   - 确认点击分支区分“正文已回读落盘但设置仍失败”与“确认未提交”：前者不再误报旧冲突或整体成功，关闭已解除的对照并明确提示设置未保存；后者保留草稿并重新展示新基线。重载首次 missing 改为明确第二次“确认接受删除并清空草稿”，再次点击才传 true；对照修订改变时重建只读对照，成功提示区分删除与普通重载并说明保留设置。

### 修前反例与修后行为

修前红：`artifacts/r10-tmp/r80-p1-red/homework-red.log`，8 个新 P1-1 测试全部失败，加 1 个 P1-3 共享哨兵反例，共 9 失败 0 通过。实际反例包括：关闭记忆且设置修改后 reload 丢失设置/偏移到其他日期；外部/磁盘记忆 LastDate 被启动 Load 跟随；设置写失败信息被清/设置修订误判已保存；missing 被当普通重载成功；读后磁盘第三版仍返回 true；等待读盘期间 Dispose 后冲突标记丢失；停机准备期间 reload 仍成功；等待期 Rename/AddCustom 越权成功。

修后行为与证据：

| 专项证据 | 断言要点 |
|---|---|
| `HomeworkConflictReloadTransactionTests` 最终 11/11（homework-green-clarified2.log） | 关闭 Remember 且改设置后，日期仍为目标日、正文/粗体/颜色/高亮/字号来自授权外部版、Settings 对象和值保留、外部字节哈希原样，之后编辑仍写回原日期；磁盘 LastDate 改今天也不会带走会话。 |
| 设置失败与保留队列 | 重载后等待设置防抖队列实际 Failed，`SaveStatus.Error`/`LastError` 保留 fixture 写失败文案、设置修订仍脏、内存设置未丢；移除故障后显式 SaveAsync 成功且新实例读到新设置。 |
| 外部删除 | 初始 missing 默认 false 保留草稿/保护/不重建；`acceptExternalDeletion:true` 才空正文、不生成文件、Idle。读后删除即使首次传 true，也因基线与候选失效而拒绝、更新 missing 对照、保留草稿并继续阻止普通重试。 |
| 读后第三版/停机/销毁/编辑 | AfterRead 屏障期间写第三版 JSON：交接拒绝、DiskText 等于第三版、外部原文不动、草稿保留、Retry 不得覆盖。BeforeRead 屏障期间 Dispose 或 PrepareForStopAsync：失败/非 durable、冲突仍在、外部哈希/JSON 不变、草稿仍在。等待期间重命名/新增科目被拒，原设置和外部正文在成功后保留。 |
| 确认补充回归 | 读后删除已有新证据；Confirm 遇设置写失败时正文已独立回读落盘、冲突解除但整体返回 false、设置仍脏且错误保留，清故障后重试 Saved；并发重复确认等待独占过渡后返回 false，首次只提交一次、最终无冲突/Saved。 |

真实迭代失败未隐去：homework-green1 为 7/8，仅旧断言把设置错误硬要求出现在 LastError 而不符合既有冲突/settings 错误分层；改为验证真实 SaveStatus.Error 与重试后转绿。补强测试首轮 homework-green-clarified 为 10/11，是新断言用未转义中文字面量检查默认会转义中文的原始 JSON；改为新 HomeworkStore 从磁盘独立重读验证后 11/11，不降低持久化断言。

### 残余边界

Avalonia 无头测试驱动会话公共入口并检查真实内存草稿/磁盘 JSON，不替代物理输入法/鼠标焦点与真实主窗口整链；UI 部分成功文案分支经编译且由会话可观察状态支撑，未新增真实窗口人工点击证据。冲突处理针对单进程内协作 API；不把存储锁外推为跨进程 CAS。未修改 P2 的导航/主题/卡片策略。

## 四、P1-2 宿主超时后仍拥有并撤销迟到准备结果

### 生产文件与方法

1. `src/ExusiAI.Desktop.Avalonia/App.axaml.cs`
   - `AwaitRuntimePreparationWithObservationAsync` 仅创建一个 `CancellationTokenSource` 预算，以同一令牌等待底层 `Task<ExtensionStopPreparationResult>`；`budgetTransferred` 跟踪所有权，普通返回或同步失败由本方法释放，交给迟到观察者后不再提前释放。
   - 宿主 OCE 分支仅在预算已取消且底层任务未故障时归类 TimedOut；**不检查 pending.IsCompleted**，即使成功恰在截止同刻交付，也启动 `ObserveLateRuntimePreparationAsync` 消费结果并返回 TimedOut。插件主动取消、自身 TimeoutException 与真实故障走独立异常分支为 Failed，不伪装宿主超时；若底层尚未结束，也转交观察者。
   - `ObserveLateRuntimePreparationAsync` 保留 `Task<ExtensionStopPreparationResult>`，等待真实最终结果；仅当结果自己带非空 Lease 时调用一次 `CancelAsync`，不调用无编号全局取消。撤销异常记录 `Failed to revoke late plugin stop-preparation lease after host timeout.` 并观察全部迟到异常、不重试；finally 在实际任务结束后只释放一次预算 CTS。`AwaitRuntimePreparationForStopAsync` 仍结构化返回结果，不依赖调用者持有 LateObservation。
2. `tests/ExusiAI.Extension.TestPlugin/TestPlugin.cs`
   - 仅测试插件增加 static 屏障 `PrepareGate`、`PreparedOutcome`、`PrepareFailureMessage`、`ThrowTimeoutOnPrepare`；默认值不改变既有测试。可让真实运行时加载的插件在取消/预算后仍等待屏障并最终返回 Persisted/NoChanges 或抛故障，用于真实 Integration 串联。
3. `tests/ExusiAI.Desktop.Avalonia.Tests/RuntimeStopBudgetExecutionTests.cs`、新增 `RuntimePreparationHostIntegrationTests.cs`、测试项目引用真实 TestPlugin
   - 计数 Lease 捕获 `CancelAsync` 调用/失败次数，记录 logger； Integration 动态加载真实 TestPlugin 与真实 ExtensionRuntime，直接走宿主真实预算函数，不是只测自造 Task。

### 修前红、修后绿与断言

- 修前 `artifacts/r10-tmp/r80-p1-red/desktop-red.log`（误编译已修正并重跑覆盖）：6 总计，5 失败、1 通过。迟到 Persisted 与 NoChanges 的计数 Lease CancelCalls 实际 0、期望 1；迟到撤销失败未被观察且计数不符；同刻取消竞态旧实现返回 Failed 而非 TimedOut；生产包装函数超时后未撤销迟到 Lease。唯一通过的是正常持久化 Lease 不得提前撤销的正控，不能替代反例。原始运行时 20 项既有预算测试在修 App 后 desktop-green1 20/20。
- 修后最终专项 `RuntimeStopBudgetExecutionTests|RuntimePreparationHostIntegrationTests`：desktop-green3 **24/24**（20 预算执行 + 4 Integration 案例；理论案例按实际测试用例计数）。最终 Release Desktop 全套 52/52 再次通过。

| 证据 | 行为 |
|---|---|
| RuntimeStopBudgetExecutionTests | 迟到 Persisted/NoChanges Theory 各自 CancelCalls==1；迟到撤销抛 IOException 时观察任务成功完成、CancelCalls/CancelFailures==1、logger 含 revoke 与 fixture 错误；正常 durable 结果不撤销；预算同刻取消回调交付 Persisted Lease 仍撤销恰一次；生产 wrapper 超时后轮询 Lease CancelCalls==1。 |
| 真实 ExtensionRuntime Integration 主测试 | 动态加载 TestPlugin 被 PrepareGate 阻塞，宿主 80ms 预算真实 TimedOut 且无可用 Lease；放行旧迟到成功并等待后 CancelCalls 仍为 1，不随延迟重复撤销；清理屏障后第二轮独立获得真实成功 Lease，PrepareCalls==2/Cancel==1；新 Lease CancelAsync 两次只增加旧/新计数至 2，运行态仍 Running、StopCalls==0，新轮不串旧撤销。 |
| 插件提前失败 Theory(canceled/timeout/fault) | 三类真实插件失败均非 durable、非宿主 TimedOut、无 Lease、运行态保持 Running；清理动态类型静态故障状态后真实 Dispose 正常停止，不把失败清理误记为成功。 |

迭代失败：desktop-green2 为 24 总计 21 通过 3 失败，均因提前失败 Theory 在断言已通过后，await using 的清理阶段仍让带残留静态故障的 TestPlugin 再进 Prepare 并抛 StopBlocked/故障；最终在断言后用 finally 清测试静态状态再走真实清理，desktop-green3 24/24。没有以删 Teardown 断言或改成跳过处理。

### 残余边界

该缺口是预算边界可构造竞争，不是已在真机复现的事故。撤销是运行时协作式 Lease CancelAsync：若插件忽略取消，宿主只能记录撤销失败/保留运行时诊断，不承诺强制解冻或杀进程；不重试同一 Lease 以免重复副作用。未改普通退出策略、P2 超时后的生命周期释放；未做实际 OS 挂起/关机或真实第三方插件恶意阻塞测试。

## 五、P1-3 约束符号链接测试所有权，外部只读夹具不受写删

### 变更范围与生产边界

- 生产 Windows 条件删除代码沿用 r77 已加固的末级重解析点句柄检查：`third_party/ClassIsland/ClassIsland.Shared/Helpers/AtomicFileWriter.cs` 的 `DeleteIfUnchanged`/`DeleteIfUnchangedOnWindows`，以及 `plugins/ExusiAI.Plugin.HomeworkBoard/Storage/HomeworkStore.cs` 的 `Prune`/`TryDeleteIfUnchangedOnWindows`。它们用 `FILE_FLAG_OPEN_REPARSE_POINT` 检查/删除末级项；本轮 P1-3 **不再改生产删除算法**，只把 r77 新增测试改成不拥有外部路径，并以真实 NTFS 链接回归消费该保证。
- 删除 HomeworkPruneBoundaryTests.cs 中环境变量 `R77_HOMEWORK_SYMLINK_LINK/TARGET` 创建、写 victim、移动/删除链接的旧方法及临时红方法；保留普通健康/坏备份/锁等安全测试。
- 删除 ConfigGenerationStoreTests.cs 中 `R77_ATOMIC_SYMLINK_FIXTURE` 创建 helper、会 `Directory.Delete(root,true)` 的旧 atomic 测试、临时误配红测试和权限探针，避免环境变量提供任意路径被当作可写对象。
- 新增 `tests/ExusiAI.TestSupport/ReadOnlySymlinkFixture.cs`：仅接受 `EXUSIAI_P1_3_FIXTURE_ROOT` 指向预建真实 NTFS 只读夹具；验证非重解析根基、固定 purpose/formatVersion/fixtureId 清单、相对路径不逃逸、普通文件非 reparse 且 SHA-256 匹配、真实符号链接必须为文件 reparse 且 `LinkTarget` 精确匹配清单目标；验证日期与记录字节；失败全部安全返回 false/error 不抛写删；一个实例只可 Claim 一次防复用。只有只读快照/校验/一次性租约，没有写、移动、删除外部夹具的入口。
- 新增 `tests/ExusiAI.TestSupport/PrepareP1_3SymlinkFixture.js`：唯一职责是父进程新建随机 `mkdtemp` 自有临时根并准备 valid/invalid-target/invalid-replaced 三组真实符号链接、普通候选与固定 UTF-8 哨兵/清单；不接受外部路径，不拥有用户数据。两个测试项目通过 Compile Link 共享只读校验源码。
- 新增 `tests/ExusiAI.Plugin.HomeworkBoard.Tests/HomeworkSymlinkOwnershipTests.cs`：唯一可写对象是该测试新创建的随机自有根与其内自有标记/junction；只读透过 junction 观察外部夹具；Dispose 先非递归摘除 junction，确认消失后才递归删仅含自有标记的根，绝不沿链接递归外部目标。中断用 `OperationCanceledException` 触发 finally 相同清理。
- 新增 `tests/ExusiAI.ClassIsland.Tests/ConfigGenerationStoreSymlinkOwnershipTests.cs`：真实 NTFS 正例只读调用生产条件删除，其他自有普通文件正控；缺项/错误根/普通文件路径/目标不符/链接已被普通文件替换/Lease 复用/清单被只读共享锁占用不可读都安全拒绝且外部快照不变；锁释放后可再次只读打开。

### 修前反例与环境事实

- `homework-red.log` 中临时误配哨兵测试被旧夹具覆盖外部哨兵而失败；`classisland-red.log` 中 1/1 失败，旧 `AtomicDeleteIfUnchanged_ReparsePointAfterFinalCheck_NeverDeletesLinkTarget` 在 `R77_ATOMIC_SYMLINK_FIXTURE` 误指自有临时哨兵目录时改写/删除哨兵并尝试递归删外部根。这些临时红方法只针对本轮自建临时哨兵，现已从最终源码完整删除，旧日志只作修前反例，不是最终可执行测试。
- VSTest testhost 在当前 Windows 权限下不能自行创建真实符号链接（Node direct/UseShellExecute/cmd/PowerShell 诊断均 EPERM/权限不足），这是环境能力限制；fl_bash 直接 Node 可创建。因此最终不自建权限绕过、不提前 return 假绿，而是由父进程在自有隔离 TEMP 预建只读夹具，最终测试要求环境变量且无有效夹具时直接失败，不动态 Skip。

### 修后绿与断言

- `homework-p13-green3.log`：2/2 通过。真实 NTFS 作业主档为文件 symlink 且经自有 junction 可见时，`HomeworkStore.Prune()` 返回 removed==0、summary 含 removed=0/skippedInvalid=1，链接自身、LinkTarget、外部目标及备份全树只读快照前后完全相同；退出释放 junction 和自有根后外部仍一致。中断路径同样仅移除自有根，外部快照不变且链接仍在。最终全量 Homework 243/243 包含此 2 项。
- `classisland-p13-green1.log`：8/8 通过。真实文件 symlink 传入 `AtomicFileWriter.DeleteIfUnchanged` 抛既有 `AtomicFileTargetChangedException`，exact 异常类型、外部全树快照/目标 SHA-256/LinkTarget 不变；自有普通文件仍可正常条件删除；缺环境/缺清单/错误根与普通文件路径/目标不匹配/已替换普通文件/复用/不可读均失败安全，自有或预建只读哨兵前后快照一致，释放读锁恢复。最终全量 ClassIsland 106/106 包含此 8 项。
- 迭代真实失败：新 Homework 测试首轮编译 CS0619（xunit `Record.Exception` 过时重载歧义，显式 Action 修正）；首次执行断言均过但 Dispose 对仅含自有标记的根使用非递归 Directory.Delete 报目录非空，暴露的是测试 helper 清理错误；改为先摘 junction、确认后递归仅自有根，green3 全绿。ClassIsland 首次 8/8 即绿；这不是把外部写入失败当通过。

### 残余边界

- 证据只支持 Windows 当前 NTFS 上生产条件删除对**末级重解析点**的防护，不扩张为父目录替换、junction 全链、其他文件系统或所有写入操作跨进程原子保证。
- “不可读”以对只读夹具清单持 `FileShare.None` 只读锁验证内容不可读，未改任何外部 ACL；未单独模拟真实 OS ACL 拒绝、磁盘满或掉电。未新增生产日志/错误吞并，P2 文件系统窗口保持原边界。
- 夹具准备依赖父进程 Node 符号链接权限；最终六套验证命令统一设置该会话自有根，ClassIsland/Homework 全量均零跳过，不将环境准备步骤计为产品功能。

## 六、总体残余边界与交付

- OS 关机/重启/强制终止实机测试按既有豁免不运行，不计通过；本轮未新增真实桌面应用普通启退/人工交互/物理设备证据。自动化已关闭三项 P1 的指定反例、真实 NTFS 正例与真实 ExtensionRuntime 串联；最终是否合并由用户复审决定。
- 更广的 P2 导航/主题/恢复/生命周期边界不在本轮范围，不宣称已修或已验收。没有修改旧 r54 冻结 ZIP、r79 handoff 包或历史日志。本轮新建独立 r80 交付目录与 ZIP。
- 统一待提交补丁由隔离临时索引从最终工作区生成，真实暂存区保持 0；七个 `.plan-mode` 路径、artifacts 日志/构建产物/旧归档全部排除。补丁文件数、增删行、字节数、SHA-256、正向可应用与反向可还原检查、ZIP 清单/自校验均记录在本轮 HANDOFF.md、summary.json、patch-meta.json 与 checksums.sha256，以同一份导出补丁计算，不使用旧 r79 统计。
