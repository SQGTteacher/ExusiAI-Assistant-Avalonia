# UI 审查 v2 · r10 整改验收账本

更新：2026-12-27（UTC+8）；分支 `feat/ui-review-v2`，基线 HEAD `d10dc4ed074684d8c60633e0489e36f6b2d61bc3`。本轮只在 r9 未提交工作区增量修改，**未提交、未暂存、未 push、未建 PR、未合并**。r9 账本 `docs/ui-review-v2-acceptance.md` 保留为历史，本文件为 r10 汇总。

## 结论先行

**不能宣布已全部关闭或可合并。** A1/A2/B1/B2/B3/B4/B5 的存储/会话核心已修并有 Release 自动化回归；A3、B6 的代码已补但仍有真机/页生命周期未测；**A4 仅部分实现并编译通过，缺少本轮要求的故障注入和真机停机验收，`StopRuntime` 的同步 2 秒等待仍在；B7 仅存储层已修，界面只读比较/另存草稿/确认恢复未完成。** 没有做真实 Windows 注销、掉电、跨进程、物理慢盘、权限弹窗、文件选择器或完整桌面截图验收；不得用单元测试代替。`AutomaticRestartEnabled=false` 与 CI 分支过滤未改，也未压任何依赖警告。

## A1–A4、B1–B7 矩阵

状态约定：“已修、自动化通过”只指下列自动化用例，不等于真机全链路通过；“仅静态”是代码/编译检查；“未测”不作已验证承诺。

### A1 已提交后清理失败不得回滚或冷启动复活 — 已修、自动化通过
- 文件/方法：`third_party/ClassIsland/ClassIsland.Shared/Helpers/ConfigGenerationStore.cs` 的 `Commit`/`Recover`/`TryCleanup`/`EnsurePreviousTransactionResolved`/`PreserveConflict`；`ClassIsland/App.axaml.cs` 新提交结果消费。可逆准备、替换、持久化 Committed、提交后清理拆开；结果含 `Committed/CleanupPending/JournalActive`。Prepared 才回滚；Committed 清理失败只报已提交待清理并保留日志；恢复失败先持久化方向，第三版本保留现场停止自动覆盖。
- 失败用例：r9 的日志删除失败进入通用 catch 回滚；持续清理失败后下一次 Commit 覆盖同名日志；恢复已提交代失败再退回旧代时清理失败；外部第三版本。
- 回归/结果：`ConfigGenerationStoreTests` 的 `Commit_JournalDeleteFailsOnce_ReportsCommittedCleanupPending_RecoverTwiceThenNextCommitSucceeds`、`Commit_JournalDeleteKeepsFailing_ReportsCommitted_RefusesNextCommitUntilCleanupWorks`、`Commit_RollbackSucceededButCleanupFails_StillReportsRolledBack_ColdRecoverNeverResurrectsNew`、`Recover_CommittedRollForwardFailsAndCleanupFails_PersistsRollbackDirectionBeforeReturningOldGeneration`、Prepared/Committed 各一例第三版本现场测试，以及既有双失败再提交组全部通过（ClassIsland.Tests 共 75、0 失败）。未做真实掉电/文件系统权限失效。

### A2 单写者修订顺序、设置同队列、迟到结果 — 已修、自动化通过
- 文件/方法：`plugins/ExusiAI.Plugin.HomeworkBoard/HomeworkBoardSession.cs` 的 `SaveSnapshot` 序号、`ApplySaveOutcomeLocked`、`PumpSaveQueueAsync`、`EnqueueSaveJobLocked`、`GoToDayCoreAsync`、`EnqueueLastDateSettingsLocked`、`CreateSnapshotLocked`、`Load/ResetSave`、`PrepareForStopAsync`。锁内分配快照/入队；LastDate 设置走同队列；正常写 FIFO，暂停在取得写许可前测试钩子的旧快照不占写泵，新快照可先写，旧序号只被取代且其迟到结果不能推进签名或抹新脏标记。
- 失败用例：旧 A 快照已捕获但停在写权限前，新 B 先写完后 A 恢复覆盖；切日设置绕过 writeTurn；旧结果先清/更新签名；停机/重试/加载与过渡态互斥。
- 回归/结果：`PausedOldSnapshotBeforeWritePermission_LetsNewerSaveCommit_AndNeverOverwritesIt`（确定性 `TaskCompletionSource`/钩子）、`RapidDateRequests_AreSerialized_AndFinalDateIsLastIntent_WithoutStaleOverwrite`、`OldSavedOutcome_CannotClearNewerPendingOrOverwriteWithStaleState`、`SwitchDay_SettingsCandidateFailure_KeepsSavedDayAndRetryOnlyPersistsDatePreference` 等 HomeworkBoard 200 通过、0 失败。测试的 LastDate 是已加载当前日 A（正文 A 未被设置候选 B 替换）；无真实物理跨进程并发。

### A3 切日期间真实编辑冻结、已接受输入入缓冲 — 已修并有 headless 回归；部分真机项未测
- 文件/方法：`HomeworkEditorPage.cs` 的 `ApplyInteractionState`、`FlushEditorInputsBeforeNavigation`、`OnEntryTextChanged`/`RevertUnacceptedText`、`NavigateToAsync`、`OnSaveStatusChanged/OnStopPreparationChanged/Refresh finally`；`HomeworkBoardWindow.cs` 的 PageUp/PageDown 改异步 `NavigateDateAsync`；`HomeworkBoardSession` 的 `MoveDaysAsync`/`GoToDayCoreAsync` 在导航队列内算相对日期并防重入。真实 TextBox 接受切日后立即只读，格式面板与导航禁用；缓冲可见未派发输入；失败恢复文本、选区、焦点、可编辑；旧控件迟到事件按代次拒绝。
- 失败用例：慢盘 A→B 时 UI 仍能键入/粘贴/加粗，新字被忽略或写到错日；失败后仍只读或文本丢；连击越过目标日；PageUp/PageDown 绕过导航。
- 回归/结果：`HomeworkEditorNavigationTests` 两项：`RealEditor_ClickNextDay_OnSlowSave_FreezesImmediately_FlushesAcceptedInput_AndRejectsLateInput`（真实 Avalonia headless 编辑页/TextBox，慢写后成功）与 `RealEditor_ClickNextDay_WhenSaveFails_RestoresTextSelectionEditableState_ThenRetrySucceeds`（故障恢复/重试成功）；HomeworkBoard 200 通过。**未验证**物理中文输入法组合期、全屏窗口真实按键、切日中关闭/重载与实际慢盘心跳；这几项没有实机证据。

### A4 ClassIsland 停机预存、失败保留服务、系统注销取消 — 部分实现，仅静态/编译，未关闭
- 已改文件/方法：`src/ExusiAI.Desktop.Avalonia/ClassIslandSessionHost.cs` 新增 `PrepareForStopAsync`/`PrepareCoreAsync`/`CancelStopPreparation`/`PrepareForSystemShutdown`，`SuspendCoreAsync` 复位准备态；`IClassIslandSessionControl.cs` 默认契约；`ClassIslandPlugin.cs` 实现 `IExtensionStopPreparation`；上游 `ClassIsland/App.axaml.cs` 的 `StopSessionAsync`/`SuspendEmbeddedAsync`/`SaveEmbeddedStateForRestart`/`ClearEmbeddedHostShutdownRequest`，普通退出/禁用/卸载经 runtime 准备；非关键审计、订阅者、计时器隔离；保存失败在切 Stopping/释放服务前返回；已确认冻结不二次提交；取消释放冻结；`MainWindow.axaml.cs` 的 `ClearSystemShutdownRequestedIfStillRunning` 与宿主 `App.axaml.cs` 注销 5 秒取消清理。
- r9 失败用例：审计/AppStopping/计时器先抛跳过保存；保存失败仍拆服务；挂起失败不可重试；普通退出绕过预存；取消注销后标志常驻导致后续普通退出跳过准备。
- **未完成/未测**：没有为审计抛错、单个订阅者抛错、四项配置逐项失败、慢盘超时、挂起失败后重新操作、系统注销取消后普通退出新增执行级/真机测试；本轮仅编译、既有测试通过和静态核对。`MainWindow.StopRuntime`/`App` 退出链的同步 `StopAsync(...).Wait(...)` 等待仍未重构，所以复审点名的“别在 UI 线程 Wait 后让看门狗结束写”没有闭环。`Task<T>`/UI Dispatcher 改动也可能有运行时死锁或重复释放风险，未动态证明。**A4 仍是合并阻断项，不能标记已修完。**

### B1 只读且无修改允许 NoChanges 退出，脏草稿仍阻断 — 已修、会话级自动化通过
- 文件/方法：`HomeworkBoardSession.cs` 的 `PrepareForStopAsync`：只读/损坏/未知 schema/不可读但无本地草稿、无待发布任务 ⇒ `NoChanges`，不写字节、不标 Saved；有草稿保存失败 ⇒ Failed，保留内存/可重试；`Load/ResetSave` 过渡态保护。
- 失败用例：损坏、未来版本、目录不可读且无本地改动被误报 Failed 阻止退出/禁用；另一侧故障时仍有未保存草稿却被放行/伪造已保存。
- 回归/结果：`StartupReadOnly_CorruptUnknownSchemaOrDirectory_AllowsNoChangesExitWithoutWritingBytes`、`DirtyDraftWhoseSaveFails_StillBlocksExit_RetainsMemoryAndSucceedsAfterFaultClears`、`FreshSession_NoChanges_IsDurable_AndCommittedPrepareBlocksEdits` 等通过（HW 共 200）。仅在 Session/Extension 准备层验证，**未**真机跑完整普通退出/插件禁用/重开托盘链路，也未动真实损坏档案。

### B2 准备超时后旧任务不得覆盖新所有权 — 已修、自动化通过（点名/运行时）
- 文件/方法：`plugins/ExusiAI.Plugin.RollCall/RollCallCoordinator.cs` 的 `PrepareForStopAsync`/`PrepareCoreAsync`/`TryCommitPrepared`/`CancelStopPreparation`/`Dispose` 用单调 `preparationSequence`、`activePreparationId`、`inFlightPreparation`、`preparationLock` 串行；只允许当前编号成功提交或冻结，取消/过期只作废对应编号。`src/ExusiAI.Extension.Runtime/ExtensionRuntime.cs` 的 `PrepareSlotsForStopAsync` 对每槽登记 `pendingStopPreparations`、等待上一挂起任务、只取消本轮登记参与者；迟到结果不重新冻结/不接受旧代。作业板写许可序号见 A2。
- 失败用例：点名 A 真进入 SaveHandler 后调用方 WaitAsync 超时，后台写继续；取消后旧 A 成功/失败都不得改 B 的冻结/prepared/Revision；此前测试只取消在写之前。
- 回归/结果：`RollCallCoordinatorTests.RealInFlightWriteTimedOutThenRecoveredEditingAndNextPreparationOwnsLateResult(bool firstSucceeds)` 两参数化用例（A 成功/失败）及既有 `StopTimeoutDoesNotAbandonInFlightWriteOrLetOlderRevisionOverwriteNewer`、`StopPreparationFreezesWaitsForInFlightSaveAndNeverWritesTwice`、`StopPreparationRetriesDirtySnapshotAndCancelRestoresEditing`、插件 NoChanges 等通过（Runtime.Tests 116）。该超时测试是调用方放弃等待而 SaveHandler 继续，再 `CancelStopPreparation` 发 B、释放 A 验证旧结果归属；没有真实操作系统写盘超时或跨进程。

### B3 冻结等候在途写者；取消不当成功；第三版本保留 — 已修、自动化通过
- 文件/方法：`third_party/ClassIsland/ClassIsland.Shared/Helpers/ConfigureFileHelper.cs` 的 `AcquireWriteLease`/`FreezeWrites`/`WriteLease`/`IsWriteFrozen` 把许可、在途计数、整代冻结放同一协调区；冻结排空已登记写者，期间普通保存抛类型化 `ConfigWriteFrozenException`（新增 XML 文档消除 r10 自己的 CS1591）；`AtomicFileWriter` 与 `ConfigGenerationStore.TrackedFiles` 配合追踪；提交/恢复前只读核对旧代/新代/第三版本，第三版本另存现场停止自动覆盖（测试见 A1）。
- 失败用例：写者已通过冻结检查但在序列化/落盘中，整代提交后旧普通写覆盖新代；冻结静默丢保存；恢复盲覆盖外部第三版本。
- 回归/结果：`ConfigureFileHelperAtomicTests` 的 `FrozenPathRejectsWriteWithTypedExceptionWhileUnrelatedPathStillWrites`、`GenerationCommit_WaitsForWriterAlreadyInFlight_ThenPublishesWholeNewGeneration`、`SaveConfig_DoesNotLetCorruptPrimaryOverwriteLastReadableBackup` 等及 `ConfigGenerationStoreTests` 第三版本 Prepared/Committed 现场两项通过（ClassIsland.Tests 75）。仅受支持入口/经测试协调范围，未覆盖真实磁盘满、断点/进程被杀或所有外部写者。

### B4 三目录冲突先只读判定、原样隔离、未解决包不加载 — 已修，存储自动化通过；宿主加载仅静态
- 文件/方法：`src/ExusiAI.Extension.Runtime/PluginPackageStore.cs` 的 `RecoverInstall`/`RecoverUninstall`/`VerifyCandidate`/`CommitInstall`：完整只读校验事务路径归属、PackageId、备份/暂存候选及版本后才改动；三目录并存或归属不明直接 Fail，保留全部目录与 journal，`UnresolvedPackageIds/UnresolvedRoots` 报隔离；新安装 workspace 清理失败也 `CleanupPending=true` 保留 journal。`src/ExusiAI.Desktop.Avalonia/App.axaml.cs` 发现后按未解决包根/ID 过滤，仅阻断异常包，其它发现结果继续。
- 失败用例：r9 三目录并存在删 backup 后才报错且日志/提示不符；新安装清理失败漏报；宿主仍自动加载报告 unresolved 的包。
- 回归/结果：`PluginPackageStoreTests` 的 `RecoveryOfThreeWayInstallConflictPreservesEveryCopyAcrossRepeatedRuns`（连续两次 Recover，逐文件/日志哈希）、`RecoveryRejectsInstallJournalWhoseCandidateVersionDoesNotMatchAndKeepsBackup`、`NewInstallWhoseWorkspaceCleanupFailsReportsPendingAndKeepsJournalForRecovery` 等通过（Runtime.Tests 116）。**宿主启动发现/其它包正常加载没有端到端自动化或实机加载验证**，仅静态核对过滤；未动真实插件目录。

### B5 清理保护当前档/只读/冲突/唯一备份并记摘要 — 已修，存储级自动化通过；启动入口仅静态
- 文件/方法：`HomeworkStore.cs` 的 `Prune(int keepDays=180, DateOnly? protectedDate=null)`：跳过当前加载日、受保护/写阻断路径、坏档/高版本/不可读、主档占用；仅主档 TryDelete 成功才尝试删 `.bak`；`LastPruneSummary` 只计数不记正文。`HomeworkBoardPlugin.StartAsync` 先 Load，只有当前读取/设置有效且可写、无 Corrupt/Repair 记录时才清理，否则记录跳过。
- 失败用例：上次加载日期 181 天前被删；只读保护/当前档；主档锁定只删备份；未来 schema/坏档被误清理；启动故障后破坏性清理。
- 回归/结果：`PruneAlwaysProtectsCurrentLoadedDateEvenWhenOlderThanRetention`、`PruneKeepsUniqueBackupWhenMainCannotBeDeleted`、`PruneSkipsFutureSchemaAndCorruptOldDaysWithoutTouchingEitherCopy` 与原 `PruneRemovesOldDays` 等通过（HW 200）。**启动 Load→条件 Prune 的插件入口未新建执行级测试**，仅静态；未对真实旧档做清理。

### B6 授权隐藏/策略变更/迟到响应 — 网关自动化通过；页面生命周期仅静态，未关闭全部验收
- 文件/方法：`third_party/ClassIsland/ClassIsland/Services/SettingsAccessGate.cs` 的 `Invalidate`/`EnsureAuthorizedAsync` 存 `_inflightFingerprint/_inflightGeneration`，策略/上下文/失效换代时旧单飞不再占槽、旧结果不授予新策略。`src/ExusiAI.Desktop.Avalonia/ClassIslandSettingsPage.cs` 实现 `IPageDeactivated`：`OnDeactivated` 设 `pageActive=false`、退订、`RestoreUpstream` 撤下可编辑内容、令上游设置窗口授权失效；`OnActivated` 恢复、`OpenSettingsFromEmbeddedAsync` 对非活动页直接返回，迟到导航/验证不执行。
- 失败用例：授权弹窗未回时 Invalidate/策略指纹变，旧结果仍占槽或授新上下文；设置页仅隐藏（未 Detached）保留编辑/授权或迟到弹窗。
- 回归/结果：`SettingsAccessGateTests` 的 `InvalidateDuringPendingPromptReleasesSlotForNewAuthorizationAndOldResultStaysStale`、`ContextChangeDuringPendingPromptStartsFreshFlightForNewPolicy`、`ContextChangeDuringPendingPromptCannotGrantOldCaller` 及取消/异常/指纹既有项全部通过（该组 10 项、ClassIsland.Tests 共 75）。**真实页面切走→缓存返回→重新启用→再次授权、上游设置窗口重新挂载/可编辑性未做控件或真机测试**；需复核 `OnActivated` 重订阅/TryAttach 与上游 `InvalidateSettingsAuthorization` 实际 UI 表现，不能仅据网关单测宣布 B6 全部关闭。

### B7 发布前重核目标、冲突另存、待校验不自冲突 — 存储已修、自动化通过；界面恢复未完成
- 文件/方法：`HomeworkStore.cs` 的 `TryWritePrepared`/`TryCapturePublishTarget`/`TargetStillMatches`/`PreserveConflictCopy`/`BlockWrites`：同根 `RootGate` 互斥；落临时后发布前再核身份，外部变化保存冲突副本并阻断写，不替换磁盘；替换/新文件发布后立即把新哈希记入 persisted，回读临时 IOException 报“已发布待校验”但不标记外部冲突，下次保存核对自己刚写内容。`LastConflictPath` 给冲突副本路径。
- 失败用例：检查通过后外部改目标仍被覆盖；发布后回读失败下一保存误报外部冲突/无限重试；明确冲突却静默成功。
- 回归/结果：`ExternalChangeBetweenCheckAndPublishPreservesConflictAndNeverOverwritesSilently`、`ReadBackFailureAfterPublishReturnsPendingNotConflictAndNextSaveDoesNotMisidentifyOwnBytes` 通过（HW 200）；仅模拟异常/检查点，不声称普通检查消除所有竞争，也没做真实跨进程编辑。**复审要求的界面“允许只读比较、另存草稿、确认恢复”入口本轮没有实现/没有 UI 执行测试**；B7 不能算全部完成。

## C. 本轮实测与未完成验收

### 自动化测试（Release，本轮重跑；最终源码仅随后补 XML 注释，无语义改动）
六次 `dotnet test <项目> -c Release --logger console;verbosity=minimal`，统一 `TEMP/TMP=artifacts/r10-tmp`，原始脱敏日志见最新归档 `logs/r10-test-*.log`。

| 套件 | 通过 | 失败 | 跳过 |
|---|---:|---:|---:|
| ExusiAI.Core.Tests | 38 | 0 | 0 |
| ExusiAI.Theme.Tests | 5 | 0 | 0 |
| ExusiAI.Extension.Runtime.Tests | 116 | 0 | 0 |
| ExusiAI.Plugin.HomeworkBoard.Tests | 200 | 0 | 0 |
| ExusiAI.ClassIsland.Tests | 75 | 0 | 0 |
| ExusiAI.Desktop.Avalonia.Tests | 18 | 0 | 0 |
| **合计** | **452** | **0** | **0** |

### 四 Release 构建与警告差异
- `ExusiAI.Desktop.Avalonia`：exit 0，0 错误、1031 警告；与 r9 最终 Host 1031 同数；归一化后新增/消除诊断均为 0（仅输出路径变化的生成文件 CS0436 归为路径噪声）。
- `ExusiAI.Plugin.ClassIsland`：exit 0，0 错误、957 警告；r9 最终 955，净 +2 且归一化新增仅 `NU1903 YamlDotNet 16.3.0 / GHSA-r5w3-c3gf-w53h`。本轮修掉自己新增的 2 个 CS1591（异常 XML 文档）后没有净新增自有源码警告。
- `ExusiAI.Plugin.RollCall`、`ExusiAI.Plugin.HomeworkBoard`：均 exit 0，0 警告 0 错误。
- `git diff --check`：退出 0、无输出（最终补丁生成前对完整任务索引再核）。未压警告、未抑制 NuGetAudit，也没有把“未新增源码警告”说成“警告清零”。Host 仍有大量上游 CS1591/可空/PInvoke 警告，且最终还原后 Host 构建同样出现 4 条明细/2 条汇总 NU 警告。

### 依赖审计（最新可用数据和显式还原）
- `dotnet restore ExusiAI.sln`：exit 0，退出时仍输出 NU1903，没有用 IgnoreFailedSources/NoWarn 压掉。`dotnet list ... package --vulnerable --include-transitive --format json` Host 与 ClassIsland.Core 均 exit 0，审计源 `api.nuget.org`；查询 NuGet/GitHub 公告于 2026-12-27。
- **YamlDotNet**：ClassIsland.Core 直接 `PackageReference 16.3.0`（`third_party/ClassIsland/ClassIsland.Core/ClassIsland.Core.csproj`）；Host 作为传递依赖（ClassIsland→ClassIsland.Core 路径及 ClassIsland.Shared→CsesSharp→YamlDotNet 路径，`dotnet nuget why` 证实；多个引用合流仍 16.3.0）。`GHSA-r5w3-c3gf-w53h` / `CVE-2026-142212`，High，适用 `<18.1.2`（含 16.3.0），首个修复版 `18.1.2`；查询 NuGet 最新稳定版即 18.1.2，无更新稳定版。漏洞是递归节点哈希/自引用 YAML 可导致栈耗尽，攻击面大小取决于是否处理不可信 YAML；本轮未运行该利用，不评价实际可利用性。**未升级**：16→18.1.2 跨两个主版本，本轮没有做 API/行为/上游补丁兼容验证，因此升级兼容性未核实，保留真实高危警告债。
- **Microsoft.Build.Tasks.Git**：ClassIsland.Core 的审计还列出传递构建依赖 `8.0.0`（`Microsoft.SourceLink.GitHub 8.0.0`→`Microsoft.Build.Tasks.Git 8.0.0`，SourceLink PrivateAssets=All；Host 的传递审计未列该行）。`GHSA-23fw-v26w-5fgq` / `CVE-2026-62900`，Medium；公告对 8.0.0 的适用范围 `=8.0.0`、无已发布修复 NuGet 版本，建议更新 .NET SDK（10.0.303/10.0.111 等对应适用档修复；最新工具包 11.0.101，但并非本轮验证的替换）。未升级 SourceLink/SDK，兼容性未核实；不把 Host 未列误写成 ClassIsland.Core 没有。

### Windows 隔离根验收 A1–A4、B1–B5：仅部分自动化，真实隔离 GUI 验收未完成
- 已做：所有 .NET 还原/构建/测试均在 Windows 本机，TEMP/TMP 指向工作区 `artifacts/r10-tmp`；作业/设置/点名/配置测试只用代码生成的虚构数据、异常注入和自有临时目录；没有启动原实例、没有写真实名单/配置/作业，没有使用真实用户路径做故障注入。A1/A2/A3/B1/B3/B4/B5 的上述测试相应覆盖隔离数据提交、冷恢复、旧快照、慢写 UI、只读退出、崩溃包恢复等层。
- **未做**：未以 `EXUSIAI_DATA_ROOT` 启动真实桌面 exe 做虚构数据的保存前/后摘要—退出—重启读回—窗口状态—操作日志方向—截图（因此没有任何本轮桌面截图）；没有真实系统注销/取消注销/托盘退出/插件禁用卸载的桌面观察。原因是本轮未安排安全可交互的真实桌面会话并优先避免接触原实例/真实根；影响是 A4 的运行时停机/取消、真实窗口跨重启闭环、A3 物理输入和 A1 电源故障都只能保留为未测，不能用 headless/单测替代。启动产物与隔离根 GUI 验收脚本未交付，属于 C.2 未完成项。

### 补丁、归档与状态
- 最新归档 `artifacts/ui-review-v2-remediation-r10/20261227-104149/`：`git-diff.patch`、`summary.json`、本账本副本、`warnings-delta.*`、`dependency-audit.md/json`、脱敏 `logs/`、`checksums.sha256`。补丁由独立临时索引基于 HEAD 生成，包含 r9 移交的未提交/未跟踪任务文件加本轮任务文件/测试/账本；不包含 artifacts、`.agents-anywhere`、`.tmp-*` 或 `.plan-mode` 的未跟踪辅助脚本，不改变真实暂存区。哈希/SHA 值以最终归档 `summary.json`/`checksums.sha256` 为准（避免账本自引用，不在补丁正文里写自己的哈希）。
- 未提交、未暂存、未推送、未合并；`AutomaticRestartEnabled=false`、CI 分支过滤、禁止压警告均保持不变。
- **未关闭清单**：A4（无本轮故障注入/真机，同步等待未消除）；B7 UI 恢复入口；B6 页面隐藏/重新进入真机；A3 物理 IME/全屏/关闭重载；B4 宿主启动加载实测；B5 启动入口执行级；所有真机/掉电/跨进程/权限/系统注销与隔离 GUI 截图。
