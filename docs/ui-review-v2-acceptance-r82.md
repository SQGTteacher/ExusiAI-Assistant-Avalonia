# ExusiAI Avalonia r81 复审整改 r82 验收报告

范围严格限于独立复审 r81 指出的两个安全缺口与 Desktop 启动空引用：归档交接重试、测试工作区所有权、Desktop 启动状态证据。未扩展新的边界检查，未重做豁免真机项目，未提交、推送、建 PR、改分支或触发远程 CI。

## 结论

- 两个安全缺口已在生产/测试基础设施内收紧，反例与回归均在自有临时根、虚构数据上执行。
- Desktop 的 `Instance!.GetType()` 空值抑制已移除，改为在取实例前断言唯一包、状态、实例与完整失败证据；新增可控启动失败负例通过。r81 原首次失败的根因未复现、未归因，不把它称作“瞬时故障”或声称已定位运行时缺陷。
- 最终集中验证：Desktop Release 重建 0 错误；Shared 双目标、六个测试 Release 构建均 0 警告 0 错误；统一 runner 六套 **626 通过 / 0 失败 / 0 跳过**，摘要全部 cleanupVerified=true，运行根残留 0。

## 一、归档交接重试（P1-A）

代码：`plugins/ExusiAI.Plugin.HomeworkBoard/Storage/HomeworkStore.cs`。

1. 同一授权重试不再以“原 .bak 位置缺失”作为成功充分条件。共享核验函数用于初次移出后和已移出中断重试：授权记录绑定冲突编号、主档指纹、备份长度/SHA-256 指纹、归档业务日期和归档路径；重试先查同一授权，再验证预期归档根/日期子目录/路径归属与文件名为该日期生成的归档名，验证归档根与日目录是普通真实目录，并读取归档文件的原字节计算长度与 SHA-256。
2. 归档文件缺失、长度或内容指纹不符、同长度篡改、被占用/不可读、变目录或 junction，均不发布原样保全路径，不解除写保护；草稿、冲突对照、授权记录留在内存。损坏的历史备份仍按原始字节核验，不通过反序列化来证明。
3. 归档核验成功且准备解除保护前，再次只读探测真实主档路径和自动恢复 `.bak` 路径。任一出现第三版或新备份：移除旧授权、调用现有冲突记录重新建立文件/缺失基线，保留原归档、新版本、草稿与写保护，要求重新比较；下一次明确确认只处理新版本，另生成归档，不覆盖已核验的原归档。
4. `LastArchivedBackupPath` 仅在归档核验通过后记录；会话属性仍只在整次交接成功后发布。核验/重试失败会清掉本次 Store 成功路径，避免继续展示旧成功。
5. 兼容入口 `TryReloadDayAfterConflict(date, out value, out error)` 现在委托 `acceptExternalDeletion:false`；新增显式布尔重载，缺失主档只有显式接受删除且候选仍绑定当前冲突编号/指纹时才可归档，普通重载直接返回需确认。已补直接调用测试。

新增/扩展测试：`tests/ExusiAI.Plugin.HomeworkBoard.Tests/HomeworkConfirmedDeletionRecoveryTests.cs` 7 项新反例/恢复用例，另有原 8 项。覆盖移动后归档丢失、同长度不同字节、被占用、变目录、变 junction 到自有诱饵（诱饵原字节不变）、归档后主档重新出现、归档后自动恢复备份重建；并验证精确原件恢复后只保留一份归档且可安全重试。修复前红日志 7 项新用例均失败，修复后该类 15/15。

## 二、测试工作区所有权（P1-B）

代码：`tests/ExusiAI.TestSupport/OwnedTestWorkspace.cs`、`scripts/run-tests.mjs`。未修改第三方 `AtomicFileWriter`。

### 认领

- `Adopt` 先读父进程独立传入的 `EXUSIAI_R81_RUN_ROOT`、固定位置 `<runRoot>/ntfs-pool.json` 与 `EXUSIAI_R81_RUN_DATE`，要求完整路径、普通真实运行根与受控 `fixtures` 父目录，禁止重解析点。
- 清单要求 formatVersion=1、自报运行根等于独立环境根、业务日期严格为有效 yyyy-MM-dd，并核对角色格式、槽位恰为 `fixtures/<role>-<UUID>`、nonce 为 UUID、日期一致；任一根、nonce 或随机目录重复即拒绝。
- 写认领前只读读取槽位真实标记，逐项核对 formatVersion、owner、role、root、nonce、oldDate；标记缺失/异常/普通文件替代均拒绝。已释放且不存在的槽位仅跳过，不用作认领；耗尽或找不到角色失败。
- 认领用 `FileMode.CreateNew` 独占创建并落盘，凭据记录本次 owner/root/nonce/token；已存在不覆盖。`Create` 自建工作区同样写普通标记与唯一认领凭据。

### 释放与父进程

- 释放任何子项前重新确认：根仍为普通真实目录、直接父级/受控运行根与 fixtures 仍为普通真实目录、标记各字段等于本实例、认领文件是本次 token 的普通文件。失败即抛出并保留现场，不摘链接、不删子项。
- 正常释放仍先逐一摘除目录重解析点、移除文件符号链接并确认消失，再删纯普通自有树。
- Node 父进程为每个 runRoot 写独立 nonce 的独占运行标记；即使子进程拒绝或退出非零，父进程也先 lstat 确认 runRoot 非链接且标记 nonce/root 匹配，再走原有不跟随子链接的清理。标记不匹配、根被替换、清理后仍存在根目录都令退出码为 1，摘要 `cleanupVerified=false` 并保留异常。日期 override 先严格校验日历合法性；角色仅按解析后的测试项目完整路径识别。

新增测试：`tests/ExusiAI.ClassIsland.Tests/OwnedTestWorkspaceOwnershipTests.cs` 4 项，使用统一 runner 真正执行：缺标记、错 owner/role/root/nonce、清单格式/根/日期/槽位错误、重复 nonce 均在认领前拒绝，运行根树逐项哈希快照不变且无 `.exusi-claim`；槽位根为真实 junction 时拒绝且不跟随写目标。释放反例覆盖换根、标记篡改、认领篡改、根被 junction 替换，哨兵保持；Create/Adopt 正例均正常认领释放。另完整 ClassIsland 107 项、HomeworkBoard 267 项在 runner 下均绿，原 13 项 NTFS 专项及新增 4 项所有权专项均实际执行。

## 三、Desktop 启动空引用

代码仅测试夹具与测试：`tests/ExusiAI.Desktop.Avalonia.Tests/RuntimePreparationHostIntegrationTests.cs`、`tests/ExusiAI.Extension.TestPlugin/TestPlugin.cs`。未修改 Desktop 运行时生产逻辑。

- 原先两处在启动后直接取 `Instance` 的位置统一改为显式启动断言：先核对 Entry 数量唯一；失败证据包含 EntryCount、DiscoveryFailures、每包 PackageId/State/Instance/FailureCode/FailureMessage 与捕获日志。日志只记录发现/加载/启动事件、异常类型与消息，替换自有临时根为占位符，限制条数与单条长度，不记录作业/配置内容。
- 新增可控启动失败负例：夹具插件的 `StartAsync` 仅在测试设置专用环境变量时抛出受控异常。测试断言报告 Failed、Instance=null、plugin-start-failed 与原始原因，并确认捕获日志有启动失败事件；发生在停止准备之前，不进入 canceled/timeout/fault 的准备后语义。
- 有界复现：整改目标测试类一次 5/5（首项 + 三参数 + 负例）；随后 canceled 单参数 10 次独立进程执行 10/10；三参数同组 5 轮，每轮 3/3。最终 Desktop 全套 53/53。未复现原 NRE，因此根因仍未归因；现在若启动再失败，会报告失败阶段和原因而不是空引用。未自动重试到绿，未跳过 canceled，未放宽必须 Running。
- r81 的原始首次失败日志原样保留在旧 r81 交付中，本包保留其副本用于对照。

## 四、最终集中验证

所有最终日志在 `test-runs-r82/`，摘要明细在 `summary.json`。

- `dotnet restore ExusiAI.sln --nologo -v minimal`：exit 0。
- Desktop Release Rebuild（BuildNumber=r82-final）：exit 0，1032 警告 / 0 错误，与 r81 全量 Rebuild 同口径；未压制或修改分析器。
- Shared Release net8.0 / net472：各 exit 0，0 警告 / 0 错误。
- 六个测试项目 Release 构建：各 exit 0，0 警告 / 0 错误。
- 统一 runner 最终六套 Release 测试：

| 套件 | 通过 | 失败 | 跳过 |
|---|---:|---:|---:|
| Core | 38 | 0 | 0 |
| Theme | 5 | 0 | 0 |
| Extension.Runtime | 156 | 0 | 0 |
| HomeworkBoard | 267 | 0 | 0 |
| ClassIsland | 107 | 0 | 0 |
| Desktop.Avalonia | 53 | 0 | 0 |
| 合计 | **626** | **0** | **0** |

相对 r81 的 614 净增 12（归档 7、所有权 4、Desktop 负例 1）；r81 的历史 614 不计作 r82 结果。最终六份摘要均 exitCode=0、preparationError=null、cleanupError=null、cleanupVerified=true；runroot-base 清空。全量首跑曾暴露新认领逻辑把已安全释放槽位当异常的处理错误，已改为跳过缺位槽位并重建复跑 Homework/ClassIsland 两套；最终表为修正后的结果。指向系统不可写临时目录的一次直接测试尝试只得到权限失败，未当作红或绿；有效红绿证据均使用工作区内自有临时根。

## 五、边界

- 归档最终复核仍在 Store 实例的 operationGate 内；不宣称跨进程文件系统事务或完全原子，不覆盖恶意并发在最后探测与清标志之间的理论窗口。
- 工作区所有权仅约束本测试实例和本轮父进程；根核验失败保留现场后不猜测性递归删除，不声称测试目录互斥。Node 父进程清理仍以已核验 runRoot 为所有权边界。
- Desktop 未取得首次失败时的状态日志，不能区分加载、启动、夹具或并行原因，也未因这次整改宣称该未知原因被消除。未用最终 exe 做人工真实桌面验收；OS 关机/重启/强杀与 VM/物理项豁免保持，不因本轮重开探查。
- 累计补丁、ZIP、文件校验与最终哈希由同目录 `HANDOFF.md`、`summary.json`、`patch-meta.json` 与校验清单记录。报告正文不写包含自身的补丁哈希，避免循环依赖；以清单为准。
