# ExusiAI r81 复审整改验收报告

基准与范围：工作区 `D:\ExusiAI-Assistant-Desktop-main`，分支 `feat/ui-review-v2`，HEAD `d10dc4ed074684d8c60633e0489e36f6b2d61bc3`。依据 `ExusiAI-r80-Review.md` 只整改三项阻断及同轮两个较低风险；不提交、不暂存真实索引、不推送、不触发远程CI、不派子智能体。r80 交付目录与冻结记录未修改。本轮全部夹具、哨兵、备份、归档、日志均为本轮虚构数据，位于随机自有根或临时索引；未使用真实作业或用户设置做故障试验。

## 一、阻断一：明确接受外部删除后旧备份不得复活正文

生产调整在 `plugins/ExusiAI.Plugin.HomeworkBoard/Storage/HomeworkStore.cs`、`HomeworkBoardSession.cs`、`Views/HomeworkEditorPage.cs`：

- 缺失冲突候选现在同时只读捕获 `.bak` 的显式身份（missing / file+SHA256+长度 / unsafe）；候选阶段不移动、不清除。确认交接时在解除 `writeBlocked`、`conflicts`、持久化记录**之前**核对授权身份，再以唯一文件名无覆盖 `File.Move` 移到 `<store根>/recovery-archive/yyyy-MM-dd/*.json.bak`。该目录在 `days` 之外，自动恢复、普通读取与 Prune 不扫描；不解析或重写备份，因此损坏备份与原样未来版本字节均被保全。
- 备份缺失时直接清除；损坏但身份为普通文件时仍原样归档；身份变化（读取后、移动前再次核对）、目录/重解析点/不可读、归档根或日目录被普通文件占用/为链接、创建或移动失败均拒绝，绝不清冲突、不丢内存草稿、不解除写保护。意外缺失主档且有效备份仍在时仍走 `ReadOrRecover→FromBackup/Repaired` 自动恢复，正控保留。
- 归档已原子移出但交接钩子抛错时，保留清空前的冲突与草稿；内存记录“同一授权编号+主/备指纹+目标归档路径”。同一授权再次确认只核对备份路径已不存在并完成交接，不二次移动、不覆盖；新授权或归档后重建新版本会得到新备份，再次确认才另行归档，上一份归档永不覆盖。进程重启后旧归档是普通备份目录内容，不进入自动恢复范围。
- 会话只在成功交接后公开 `LastArchivedBackupPath`；界面在缺失状态说明确认作用域（仅该日正文草稿，保留设置）、先核对并归档到恢复范围外及失败保护，成功后显示真实归档路径。归档中断与身份变化用进程内确定性钩子模拟，不等同断电或真实强杀。

修前真实失败（`test-runs-r81/block1-red.log`）：旧实现 6 项中 2 项正控/无备份通过，4 项失败——损坏备份在旧实现被直接返回 true 清冲突、归档阻塞未拒绝、读取后备份变化未拒绝、全生命周期旧 `.bak` 仍在自动恢复路径并会复活。修后 `block1-green3.log`：`HomeworkConfirmedDeletionRecoveryTests` 8/8 通过，新增归档移出后中断的同授权幂等重试、移动前备份变化再次授权用例。

## 二、阻断二：破坏性测试只作用于本轮自建且可销毁的所有权根

- 删除依赖私有环境与外部只读目录的旧 `ReadOnlySymlinkFixture.cs`、`PrepareP1_3SymlinkFixture.js` 及旧破坏性调用方式。新增 `tests/ExusiAI.TestSupport/OwnedTestWorkspace.cs`、`create-owned-link.cjs`、`NtfsFactAttribute.cs`。每个正例一个随机根和所有权 nonce，文件符号链接、junction、受害者、模拟外部目录、有效备份都在同一自有根中；不使用复制普通文件冒充链接。破坏性 API 从不接收真实外部/用户目录。
- `scripts/run-tests.mjs` 父进程为每用例预建一次性带真实文件符号链接的工作区；子测试通过清单+每槽原子认领文件获得，逃逸本轮运行根或重复认领均拒绝。junction 由测试在自身随机根创建。创建中途失败、测试中断和正常退出全部走 `Release`：先枚举并摘除文件/目录重解析点，逐项确认已消失，拒绝递归含重解析点的树；然后才删除纯自有普通树并核对根不存在。模拟外部是同一自有根内的普通目录，绝无真实只读参考目标。
- 作业专项 8 项（`HomeworkSymlinkOwnershipTests`）：真实文件符号链接主档+有效备份整对拒绝、自有 junction 作为 `days` 指向自有模拟外部且内有未列入清单的有效过期主档/有效 `.bak`/普通 JSON 时一项不删且前后路径、哈希、链接目标一致、正常释放、创建部分失败释放、断链拒绝且释放可删链接、占用目标期间跳过且释放后字节不变、双 Store 同根可读（明确不是目录跨实例互斥）、普通文件冒充根无效不触碰哨兵。ClassIsland 专项 5 项（`ConfigGenerationStoreSymlinkOwnershipTests`）：真实文件符号链接拒绝删除且自有链接/目标不变、普通自有文件正控、断链拒绝且不重建目标、链接被普通文件替换后旧哈希不匹配拒绝并保留两者、锁定目标拒绝且释放后可读。另有会话级旧备份归档等 8 项与风险二 1 项、风险一 2 项已纳入最终 Homework 260 项。
- 生产补强：`Prune` 发现 `days` 本身为目录重解析点时直接返回 0，摘要 `prune: skipped (days-reparse-root)`，不枚举不删除。受控反例（仅临时使新守卫失效，随后从源恢复并重建）`block2-junction-red.log`：旧遍历实际删除 2 个有效过期主档，断言期望 0 实际 2；最终 Release `ntfs-homework.log` 8/8 与 `ntfs-classisland.log` 5/5 均通过，运行根残留 0。

## 三、阻断三：标准干净环境可重复的仓库测试入口

- 普通测试与真实NTFS专项分开。专项使用 `[NtfsFact]`：非Windows准确标未执行；Windows直接 `dotnet test` 未提供父进程预建夹具时也显式“已跳过/未执行”，不静默 return、不计通过、不吞错。最终正规入口下 Windows 专项真实执行，全部 13 项通过。`direct-clean-ntfs-skip.log` 显示清空私有变量直接运行作业专项 8 项全部准确列为跳过，退出态不冒充执行证据。
- `scripts/run-tests.mjs` 是本地与现有 `.github/workflows/ci.yml` 共用的唯一测试入口；仅把 CI 的 Test 循环从直接 dotnet 改为调用同一入口，未新增工作流、未改触发条件、未改构建/包校验步骤。每次运行父 Node 在可写临时基目录新建带随机后缀的一次性运行根，自动准备每槽真实链接并写本轮清单，只向子 `dotnet test` 传 `TEMP/TMP/EXUSIAI_R81_NTFS_POOL`（并清除旧 P1-3 变量），不要求开发机路径、fl_bash、预置私有变量或跨运行固定路径；捕获并转发 stdout/stderr、记录字节数/尾部与摘要JSON。测试输出目录固定为仓库的 `scripts/run-tests.mjs`，源助手 `create-owned-link.cjs` 由 csproj 随输出部署。
- 业务日由父进程一次取本地当天−400，写清单并作为测试的 `OldDate`，准备、测试与清理不再次各自取“今天”，避免跨午夜不一致；验收用仅验收环境 `EXUSIAI_R81_RUN_DATE_OVERRIDE=2025-11-26` 成功运行 5/5，日志 `protocol-date-override.log`。正常模式从不要求该变量。
- 实际协议记录（当前 Windows、.NET 8、Node v22.16.0；普通权限子进程创建文件符号链接受令牌限制，由父 Node 使用允许未提权标志真实创建）：首次/再次运行新随机根，并行两入口各用不同根并均通过（`protocol-parallel-hw.log`、`protocol-parallel-ci.log`）；取消探针走与Ctrl+C相同终止自有子进程树/finally路径（日志 `protocol-cancel.log`，摘要 `cancelledBySignal=SELF_CANCEL_PROBE`、退出1、`cleanupError=false`、`cleanupVerified=true`），随后无取消重跑5/5且新根不同；最终六套及专项每个摘要均为 `preparationError=false, cleanupError=false, cleanupVerified=true`，`runroot-base` 无 `exusi-r81-run-*` 残留。仅使用当前会话与自建临时根，不以操作系统关机/重启作为试验。

## 四、同轮两个较低风险

1. **UI 心跳与慢盘（风险一）**：新增 `HomeworkConflictResponsivenessTests` 两项。由可控 `BeforeWriteForTests` 阻塞确认写盘、`AfterReloadConflictReadForTests` 阻塞重载只读核对，期间后台任务未完成，已安装 `Avalonia.Threading.DispatcherTimer(20ms)` 在两段慢盘各等待140ms，断言实际累计心跳≥2（两测通过）；释放后确认写入完整本地草稿、重载采用已核对外部版且保护解除，未提前解除。证据 `risk1-heartbeat-green.log` 2/2；初次心跳探针发现读取需与 Store 同步的会话属性会等待后台写归属，因此慢盘期间只验证 Avalonia 调度器心跳，未声称所有会话属性/按钮可无等待访问。本轮未拆 Store 的 operationGate，保留明确边界；没有以“Task.Run 在后台”单独替代实测。
2. **合法稀疏同日文件的规范化一致性（风险二）**：`HomeworkStore.NormalizeLoadedDay` 统一纯内存规范化（空白班名沿用设置、按既有顺序补齐启用科目，不触碰磁盘/原始指纹/已有富文本）。常规 `ReadDay` 与冲突重载成功交接处共用。新测试构造合法但白班名且只有语文富文本的同日文件：常规加载展示为设置班名+6科；旧冲突重载返回白班名在 `risk2-normalization-red.log` 失败（Expected 保留设置中的默认班名 / Actual 三个空格），修后 `risk2-normalization-green.log` 通过：冲突重载、重启、继续编辑数学并保存都一致，重载前后磁盘字节不变、粗体/颜色/高亮/倍率原样保留。

## 五、最终构建与测试账本

- 最终还原：`dotnet restore ExusiAI.sln --nologo -v minimal` 退出0，输出“所有项目均是最新的，无法还原”；不是空 NuGet 缓存冷还原。
- 最终编译：Desktop Release 以 `-p:BuildNumber=r81-final` 全量 `-t:Rebuild` 退出0，**1032 个警告、0 个错误**（日志 `test-runs-r81/desktop-rebuild.log`）。普通增量编译最初退出0但只发射0警告，不作为警告比较口径。r80 历史正常增量日志为911警告，与 r81 全量 Rebuild 非同口径，不能直接把差值当新增告警。逐条归因：r81 Rebuild 新增可见诊断仅来自既有第三方 `Edge_tts_sharp`（CA2200/CS8981等）与 `System.Device.Location`（CS8615/CS8622/CS8765等）因 Rebuild 真正重编；所有本轮改动文件在 Desktop Rebuild 日志中无警告诊断，未改 NoWarn/TreatWarningsAsErrors/分析器；历史911为真实记录，未伪称两口径完全一致。
- Shared `third_party/ClassIsland/ClassIsland.Shared/ClassIsland.Shared.csproj` 的 Release net8.0、net472 分别构建退出0，均 0 警告 / 0 错误；六套测试项目 Release 构建各退出0、0 警告 / 0 错误（日志在同一交付目录）。
- 最终六套 Release 命令均为 `node scripts/run-tests.mjs <project> --configuration Release --no-build --logger "console;verbosity=normal"`，清空私有变量、从最终 Release 产物运行。账本如下（单独NTFS专项不重复加总）：

| 套件 | 通过 | 失败 | 跳过 | 最终日志 |
|---|---:|---:|---:|---|
| ExusiAI.Core.Tests | 38 | 0 | 0 | core-tests.log |
| ExusiAI.Theme.Tests | 5 | 0 | 0 | theme-tests.log |
| ExusiAI.Extension.Runtime.Tests | 156 | 0 | 0 | runtime-tests.log |
| ExusiAI.Plugin.HomeworkBoard.Tests | 260 | 0 | 0 | homework-tests.log |
| ExusiAI.ClassIsland.Tests | 103 | 0 | 0 | classisland-tests.log |
| ExusiAI.Desktop.Avalonia.Tests | 52 | 0 | 0 | desktop-tests-rerun.log（最终有效） |
| **六套合计（逐份最终日志求和）** | **614** | **0** | **0** | 相对r80的600净增14 |

- 真实失败/重跑透明记录：第一次六套顺序运行 Core/Theme/Runtime/Homework/ClassIsland 均退出0，Desktop 为51通过/1失败，**原日志 `desktop-tests.log` 保留未覆盖**。失败是 `RuntimePreparationHostIntegrationTests.RealRuntimePreparationEarlyFailure_IsNotMisreportedAsHostBudgetTimeout(kind:"canceled")` 在启动发现后 `runtime.Entries` 为空导致 NRE；同轮其余 timeout/fault 变体通过。未改该测试或生产宿主代码，仅原命令复跑 Desktop 通过52/52，最终有效日志为 `desktop-tests-rerun.log`（退出0、清理校验true）。这是既有集成测试的瞬时失败，不能把第一次失败计为通过；最终全绿来自重跑实测。
- 单独 NTFS 专项（同样最终 Release --no-build、统一入口）：Homework 8/8、ClassIsland 5/5，共13/13，0跳过；只作为真实链接、归档及清理证据，**不再加到614**。历史调试阶段全套含专项曾16/16、ClassIsland5/5；最终以Release两份日志为准。
- OS关机/重启、依赖虚拟机或物理设备的实机项继续豁免，未计通过；未用最终可执行文件做真实桌面启退/人工点击烟测，UI文字与心跳仅在自动化/headless验证；归档中断为进程内钩子，不等同断电；跨进程目录互斥和真实并发攻击不宣称已提供。

## 六、交付完整性

最终累计补丁从真实 `.git/index` 的隔离副本导出，只导出 HEAD 到最终工作树；真实索引 SHA-256 前后应为 `154ac3608b385c5bf848ee0409f7c912d3f6f2ce7dbfec9c22bacf903b3499e4`，真实暂存0。补丁正反向检查、补丁内条目与临时索引条目、ZIP条目与各文件 SHA-256、相对r80变更清单与校验和见同目录 `HANDOFF.md`、`summary.json`、`patch-meta.json`、`r81-changes-vs-r80.txt`、`checksums.sha256`、`ZIP-MANIFEST.txt`。排除个人计划、临时夹具、运行根、构建输出与普通日志；仅交付源码差异、正式报告、精选可复现证据日志和校验元数据。
