# r82 独立复审 P2 收尾验收记录

本记录只收尾 r82 独立复审留下的唯一 P2：子工作区拒绝释放后，父进程仍会清理自有运行根内槽位现场。沿用复审允许的“父拥有运行根”策略：父清理前把脱敏拒绝证据留在运行根之外，父仍可清槽位；不把父清理成功表述为子所有权核验成功。旧 r82 目录、ZIP、补丁与报告均原样保留，本记录只补充父/子边界的准确含义。未重开两个已关闭 P1，未扩大豁免项，未修改任何历史交付、生产业务存储或真实实例/数据。

## 一、三种边界与故障归因

| 主体与情况 | 结果 | 现场/证据 |
|---|---|---|
| 子对象 `OwnedTestWorkspace.Release` 核验失败 | 抛出原 `InvalidOperationException` 并停止本对象清理；不把拒绝改写成成功，不继续删子项 | 槽位在子操作返回时保留；仅在运行根外既有证据目录尝试写一条脱敏拒绝元数据。父进程之后仍可清槽 |
| 父进程核验自己的 runroot 类型、标记、nonce、root 成功 | 按原策略清理自有槽位和运行根；`cleanupVerified=true` 仅表示父清理后根已消失 | 子拒绝已先收集到根外目录；有拒绝记录/收集错误强制父退出 1，正常清理不会吞掉子拒绝 |
| 父进程 runroot 标记或根类型核验失败 | 不清理，设置 `cleanupError`、`cleanupVerified=false`，父退出 1 | runroot 保留；父摘要保存在运行根外，含脱敏清理错误 |
| 普通测试失败（子退出非零，但无拒绝记录与诊断收集错误） | 父退出 1，仍可正常清理自有运行根 | `ownershipRefusals=[]`；不归因为所有权失败 |

旧 r82 报告“核验失败保留现场”只描述子对象当次操作，不能推导出父进程保证保留槽位。本轮不改旧文；以此处边界为准。

## 二、最小实现

1. `tests/ExusiAI.TestSupport/OwnedTestWorkspace.cs`：父 runner 传入 `EXUSIAI_R81_RUN_ID` 与 `EXUSIAI_R81_OWNERSHIP_DIAGNOSTICS`。子对象 `Release` 的核验异常先尝试 `RecordOwnershipRefusal` 再原样抛出。诊断目录必须是完整路径，且位于独立 runroot 与槽位根之外。只创建自己的新文件（`FileMode.CreateNew`）写白名单元数据：schema、runId、processId、UTC 时间、slotId、slotNonce、owner、reasonCode、reason。原因合并异常链（最多 8 层），替换槽位/父根/夹具路径为占位符，压平换行并截断至 1200 字符；不读取、不复制、不序列化槽位内业务文件。证据写入失败被隔离，不覆盖原始所有权拒绝异常。
2. `scripts/run-tests.mjs`：每个子进程获得独立 runId 与运行根外证据目录。子退出后父先只读收集 `ownership-refusal-*.json`：普通非链接文件、上限 32768 字节、runId 精确匹配、只提取白名单字段并再次压平/脱敏；无目录不是错误，坏证据单独记为诊断收集错误。之后才执行既有父根核验与自有树清理，不因普通失败或子拒绝跳过父核验。摘要保留旧字段，并增加 `childProcessExitCode`（真实子进程退出码）、`ownershipRefusals`、`diagnosticCollectionError`、`diagnosticsDirectory`、`diagnosticsRetained`；拒绝/收集错误不因清理成功而放行。`diagnosticsRetained=true` 表示根外已留存拒绝证据、诊断收集错误或父清理故障摘要。
3. runner 的新增环境接缝 `EXUSIAI_R82_RUNNER_SELFTEST_CHILD` 仅用于本轮隔离模拟：设置绝对临时脚本时由 Node 启动临时子进程，正常环境未设置时仍启动 `dotnet test`。最终六套实际测试均未设置该变量，均产生正常 dotnet 日志与摘要。
4. `tests/ExusiAI.ClassIsland.Tests/OwnedTestWorkspaceOwnershipTests.cs`：新增 1 项专项验证拒绝证据只含指定脱敏元数据、位于槽位及 runroot 之外、槽位哨兵仍保留且哨兵业务文本不出现于 JSON。原有 4 项故意触发拒绝的反例临时隔离诊断环境并在 `finally` 恢复，防止测试自己的故意反例污染真实 runner 证据；新写入专项使用测试自有外部目录并在 `finally` 清理。

## 三、四场景模拟取证

用临时自建模拟子进程实际驱动仓库父 runner，项目角色分配及父根清理均为真实代码；模拟子进程只操作本轮自建临时槽位、虚构哨兵与虚构拒绝记录，不调用真实项目数据或实例。结果在收尾交付的 `selftest/results.json`、`selftest/summaries/` 与 `selftest/logs/`。

| 场景 | 子退出 | 父退出 | cleanupVerified | runroot 残留 | 根外诊断 |
|---|---:|---:|---|---|---|
| 健康退出 | 0 | 0 | true | 否 | 无 |
| 普通失败，不改所有权标记 | 1 | 1 | true | 否 | 无；`ownershipRefusals=[]` |
| 槽位 marker 被改，子按协议写拒绝记录 | 1 | 1 | true（仅父根清理） | 否（父清掉自有槽位） | 槽位根外保留 1 份拒绝 JSON；父摘要收录 1 条拒绝 |
| 顶层 runroot marker 被改 | 1 | 1 | false | 是，虚构哨兵保留 | 根外父摘要保留清理错误与 `cleanupVerified=false` |

槽位 marker 场景保留的拒绝记录来自对外部证据目录持久化文件的回读，父摘要记录 `slotId=atomic-linked-1522825d-5825-4d9a-9576-42e8cd3951db`、`owner=r81-parent-runner`、`reasonCode=release-ownership-verification-failed`，原因是脱敏占位文本；不含槽位哨兵内容。普通失败的退出 1 没有被标成所有权拒绝。顶层失败场景保留的残留树位于本轮明确自有的临时测试基目录下，是预期反例现场，不清理、不混入真实运行根残留统计。

## 四、Desktop 负例环境作用域审计

`tests/ExusiAI.Desktop.Avalonia.Tests/RuntimePreparationHostIntegrationTests.cs` 的受控启动失败负例设置插件失败环境变量，并在 `finally` 恢复前捕获失败证据（在停止准备之前）。整个 Desktop 测试项目只有该类引用 `ExusiAI.Extension.TestPlugin`；xUnit 同一测试类内用例串行执行，故同进程没有另一用例同时使用该共享插件。`ExusiAI.Extension.Runtime.Tests` 对夹具的引用属于另一测试项目、另一子进程，不共享该进程环境。本轮不需改 Desktop 代码或夹具。原有 NRE 根因仍未复现与归因，不扩大复现轮次。

## 五、收尾验证与限制

- `node --check scripts/run-tests.mjs`：exit 0。
- 所有权专项经统一 runner 实际执行：**5/5 通过**，父退出 0，真实子退出 0，`ownershipRefusals=[]`，`cleanupVerified=true`。过程中确认故意反例不会在正式证据目录留下拒绝文件。
- 一次最终六套本地验证（Release，`--no-build`，正常 dotnet 子进程）：

| 套件 | 通过 | 失败 | 跳过 |
|---|---:|---:|---:|
| Core | 38 | 0 | 0 |
| Theme | 5 | 0 | 0 |
| Extension.Runtime | 156 | 0 | 0 |
| HomeworkBoard | 267 | 0 | 0 |
| ClassIsland | 108 | 0 | 0 |
| Desktop.Avalonia | 53 | 0 | 0 |
| 合计 | **627** | **0** | **0** |

六套父退出均 0，真实子进程退出均 0，`cleanupVerified=true`、`ownershipRefusals=[]`、`diagnosticCollectionError=null`、`cleanupError=null`、`diagnosticsRetained=false`；最终自有运行根基目录残留 0。ClassIsland 比 r82 的 107 增加本轮 1 项；其余五套不变。
- 构建说明：受影响 HomeworkBoard 测试 Release 重建 exit 0、0 警告/0 错误。ClassIsland 测试 Release 重建 exit 0、0 错误；标准 `dotnet restore ExusiAI.sln` exit 0 后触发现有第三方依赖树全量重编，日志为 893 条既有警告，逐条来源统计均落在 `third_party/ClassIsland` 与 .NET SDK NuGet 打包 targets（NU5104），无一条指向本轮源文件；未压制警告、未改依赖，不沿用历史增量构建的 0 警告口径。在还原后二进制上补跑受影响 ClassIsland 全套 **108/108**、父退出 0、证据干净、残留 0。未重跑 Desktop Release Rebuild、Shared 构建或与本次无关的历史多轮复现。
- 未执行真实桌面普通启退/删确认重开：本环境没有额外交付的隔离桌面配置确认，不把关机、重启、强杀或真实实例操作当作验证；该验证边界如实保留。
- 未提交、未推送、未建 PR、未合并、未改分支或真实暂存区；等待用户明确授权后才可能进行仓库集成操作。
