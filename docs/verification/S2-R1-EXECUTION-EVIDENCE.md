# S2 R1｜权威读取、提交恢复和默认测试修复证据

日期：2026-11-10
基线 HEAD：`13631aa37182ab5c1646d263ddfdf0ee111bf8eb`
输入：`docs/verification/S1-S2-CHATGPT-REVIEW-R1.md`、`docs/verification/S1-S2-CODEX-REVIEW-R1.md`、实施设计 §5.2/§6.1/§6.4/§7/§8 与当前源码。
范围：仅 `src/HIS.Portal.State/**`、`tests/HIS.Portal.Tests.State/**`、`tests/HIS.Portal.TestDriver/**`、新增 `tests/HIS.Portal.State.TestBuild/**` 与本文件。未修改 Host/App/SDK.Packaging 公共契约、设计/ADR、正式策略、S3/S5 或 `HIS.Portal.slnx`（该文件在本轮开始前已由集成者修改）。

## 1. 结论

| 问题 | 状态 | 关键结果 |
| --- | --- | --- |
| R1-02 公开读取绕过 fence/索引/墓碑 | **PASS** | 公开 `ReadActiveSnapshot` 现在走完整权威校验；原始 active 读取改为 internal `ReadRawActiveForDiagnostics`；领先 fence/缺槽/坏槽/非相邻/墓碑/journal 坏行均不返回旧快照 |
| R1-07 journal 判定与提交前置 | **PASS** | 提交在写 `.next`/fence/active 前校验 journal；完整坏行零权威写入；首条/尾部半行忽略且追加先截断；追加失败抛 `StateJournalAppendException`，明确权威已提交及已知快照 |
| R1-08 同卷/reparse 校验 | **PASS** | 真实 Windows reparse/junction 检查 + 卷序列号比较，覆盖 root、祖先、全局与插件权威子路径；普通 NTFS、同卷 junction、祖先 junction、权威子路径 junction、跨卷 junction 均实测，目标哨兵不变 |
| Codex 默认测试入口 | **PASS** | 新增隔离 `tests/HIS.Portal.State.TestBuild`（真实 State 源码 + `STATE_TEST_HOOKS`）；普通 solution/项目 restore/build/test 不带全局 `-p:StateTestHooks=true`，Debug/Release 都跑六切点与 P2-041 观测测试；生产 State DLL 不含观察器 |
| Codex CAS 期望必须 specified | **PASS** | `ExpectedCommittedVersion/PackageHash/StartPhase/RoutePublication` 均必须显式 specified；`Any` 被拒绝；显式 null 与省略可区分，冲突零落盘 |
| Codex 统一 bootstrap 证明 | **PASS** | 已登记插件 bootstrap 复用 `ReadAuthoritativeCore`；已有 `.bak`/journal claim/intent-only/`.next` 不会被 Commit 或公开读取当空首装；孤立合理 `.next` 按设计忽略 |
| 首条 journal 撕裂 | **PASS** | 只有首条无换行、无完整记录时视为空日志；下次追加截断半行后写完整记录，不会拼接成坏行 |

最终隔离测试：**96/96 PASS**；完整 solution Debug/Release 均 **365/365 PASS**（S1 182、S2 96、Unit 64、Host 23），退出码 0。

## 2. 源码变更与入口

| 问题 | 源码路径 | 行为 |
| --- | --- | --- |
| R1-02 | `src/HIS.Portal.State/StateStore.cs:316` | `ReadActiveSnapshot` 调用 `ReadAuthoritativeState`，统一执行 index/tombstone/meta/namespace/双 fence/active/journal 校验；初始化空返回 null，其他 fail closed |
| R1-02 | `src/HIS.Portal.State/StateStore.cs:323` | `ReadRawActiveForDiagnostics` 为 internal，明确仅测试/诊断，不用于准入 |
| R1-07 | `src/HIS.Portal.State/StateStore.cs:219` | 在 `.next`、fence、active 写入前显式 `JournalLog.ReadAll` 预检 |
| R1-07 | `src/HIS.Portal.State/StateStore.cs:539` | `ReadAuthoritativeCore` 对有效 active 读取 journal；完整坏行 fail closed；bootstrap 现场有 journal claim 也 fail closed |
| R1-07 | `src/HIS.Portal.State/JournalLog.cs:11,119` | 只忽略尾部半行（含首条撕裂）；完整坏行/空中间行/目录/不可读 fail closed；追加前截断半行 |
| R1-07 | `src/HIS.Portal.State/StateErrors.cs:67` | `StateJournalAppendException.AuthorityCommitted=true`、`CommittedSnapshot`、`KnownState=ACTIVE_AND_FENCE_COMMITTED_JOURNAL_INCOMPLETE` |
| R1-08 | `src/HIS.Portal.State/StatePathSecurity.cs:25,67` | 逐级 `GetFileAttributesW` 拒绝 reparse point；`GetFileInformationByHandle.dwVolumeSerialNumber` 比较真实卷 |
| R1-08 | `src/HIS.Portal.State/StateStoreLayout.cs:102,127` | `ValidatePathSecurity` 覆盖 root/祖先/全局/插件权威路径；`ValidateSameVolume` 不再比较字符串盘符 |
| CAS | `src/HIS.Portal.State/StateStore.cs:551,601` | 四个期望值必须 `Specified`，否则 `CAS_EXPECTED_VALUE_UNSPECIFIED`；显式 null 是明确期望 |
| Bootstrap | `src/HIS.Portal.State/StateStore.cs:26` | 已登记插件先走 `ReadAuthoritativeCore`；索引/命名空间/墓碑统一判定 |
| 默认测试入口 | `tests/HIS.Portal.State.TestBuild/HIS.Portal.State.TestBuild.csproj` | 链接真实 `src/HIS.Portal.State/**/*.cs`，仅此测试构建定义 `STATE_TEST_HOOKS`，AssemblyName=`HIS.Portal.State.TestBuild` |
| 默认测试入口 | `tests/HIS.Portal.Tests.State/HIS.Portal.Tests.State.csproj`、`tests/HIS.Portal.TestDriver/HIS.Portal.TestDriver.csproj` | 无条件定义测试符号并引用 TestBuild；不再依赖全局属性；不是生产 State |
| 驱动定位 | `tests/HIS.Portal.Tests.State/TestInfrastructure.cs` | 只接受当前 `debug`/`release` 配置目录的 driver，不再回退到另一配置；新测试断言路径包含当前配置 |

## 3. R1-02：权威读取一致性

实现：

- `ReadActiveSnapshot` 不再是 lock-free active-only 读取；它和 `ReadAuthoritativeState`、`Recover`、`Commit` 共享同一套 `ReadAuthoritativeCore` 证明条件。
- `ReadRawActiveForDiagnostics` 为 internal，测试用它证明“旧 active 文件仍在”，但任何公开入口都不能拿它做准入。
- 公开读取在以下现场全部 fail closed：墓碑、缺 fence 槽、坏 fence 槽、非相邻 fence、fence 领先、active 损坏、active/fence 不匹配、journal 完整坏行、初始化中断、索引/命名空间矛盾。

回归（全部 PASS）：

- `P2_040_Index_Tombstone_PreventsBootstrap_AndKeepsNamespace`：tombstone 后 `ReadActiveSnapshot` 抛 `PLUGIN_TOMBSTONED`；raw 诊断仍能读旧 active（仅测试）。
- `P2_043_FenceLeading_FailsClosed_AndDoesNotFallBackToOldActive`：公开读取抛 `FENCE_LEADING`；raw 诊断仍为 gen1。
- `P2_043_MissingFenceSlot_FailsClosed_AndIsNotRepaired`：公开读取抛 `FENCE_SLOT_MISSING:B`。
- `P2_043_CorruptFenceSlot_FailsClosed_AndIsNotRewritten`：公开读取抛 `FENCE_SLOT_INVALID:A`。
- `P2_043_NonAdjacentFences_FailClosed`：公开读取抛 `FENCE_NOT_ADJACENT`。
- `P2_044_Crash_AfterNextWritten...`、`AfterFenceWritten...`、`BeforeReplace...`、`AfterReplace...`、`AfterJournal...`、`AfterLockAcquired...`：六个真实切点均增加公开读取断言；一致时返回与权威读取相同的快照，领先/替换前则 fail closed，绝不返回旧代作为准入结果。
- `P2_R1_07_CompleteCorruptJournal...`：journal 坏行时公开读取同样 fail closed。

## 4. R1-07：journal 前置校验与确定性失败

实现顺序：

1. `ReadAuthoritativeCore` 在任何公开读取/恢复/提交前验证完整 journal；尾部半行忽略。
2. `Commit` 在 `active.json.next`、fence、active 写入前显式再次 `JournalLog.ReadAll`；完整坏行直接 `JOURNAL_CORRUPT`，不做任何权威写入。
3. 只有半行文件（包括首条撕裂）视为空日志；`JournalLog.Append` 在追加前把半行截断，再写完整记录。
4. 替换 active/fence 后的追加失败不再抛普通 `IOException`：包装为 `StateJournalAppendException`，携带已提交快照、fence 槽/序号、journal 路径和 `AuthorityCommitted=true`。调用方可以区分“未提交失败”和“权威已提交但 journal 未完成”。
5. 恢复仍只把 active 快照视为权威；journal 只做一致性/解释，不授予提交。

回归（全部 PASS）：

- `P2_R1_07_CompleteCorruptJournal_AbortsCommitBeforeAnyAuthorityWrite`：注入完整坏行后提交抛 `JOURNAL_CORRUPT`；store 文件指纹（含 active/fence/journal）完全不变；`ReadAuthoritativeState`、`ReadActiveSnapshot`、`Recover` 同样 fail closed。
- `P2_R1_07_FirstJournalRecordTorn_IsIgnoredAndNextAppendStartsCleanly`：只写 `{"seq":`（无换行）后首次提交成功；两次提交后 journal 恰好两条完整记录，未出现半行拼接。
- `P2_R1_07_JournalAppendFailure_ReportsAuthorityCommittedKnownState`：在 `before-journal-append` 通过真实文件只读属性使 `JournalLog.Append` 真实失败；抛 `StateJournalAppendException`，`AuthorityCommitted=true`、`CommittedSnapshot` 为 gen1/rev2、active/fence 已推进；恢复只读属性后公开读取为 rev2、`serviceReady=true`，`Recover` 为 `Ready`。
- `P2_043_JournalHalfLine_IsIgnored`：有效记录后追加半行不影响恢复。
- `P2_043_JournalIntentOnly_FailsClosed`、`P2_044_FirstInstallCrashAfterFence...`：journal claim 不被当作授权，也不允许首次安装被“补成”gen1。

## 5. R1-08：真实 reparse/volume 约束

实现：

- `StatePathSecurity.ValidateNoReparsePoints` 从卷根逐段检查到目标，使用 `GetFileAttributesW`（不跟随 reparse）拒绝任何 `FILE_ATTRIBUTE_REPARSE_POINT`；不存在组件在第一个缺失点停止，因此仍检查其所有已存在祖先。
- `GetVolumeSerial` 打开最近存在路径的句柄，比较 `dwVolumeSerialNumber`，不再使用 `Path.GetPathRoot` 字符串。
- `StateStore` 构造函数、`BootstrapPlugin`（EnsureRoot 前后、创建全局目录后、创建插件目录后）、`Commit`、`ReadAuthoritativeState`、`ReadActiveSnapshot`、`ReadRawActiveForDiagnostics`、`ReadPluginIndexForDiagnostics`、`TombstonePlugin`、`Recover` 均在创建/读取/加锁/写元数据前调用路径校验。
- 校验覆盖 root、所有已存在祖先、`plugins.index.json`、`store.meta.json`、`store.lock`、`plugins/`、downloads/packages/staging/audit 以及插件 `active/.next/.bak/双 fence/journal/recovery.claim/snapshots/versions/quarantine/data`。
- 该实现比“只拒绝跨卷”更严格：同卷 junction 也拒绝。

回归（全部 PASS，真实 `mklink /J`）：

- `P2_R1_08_NormalNtfsPath_PassesAllGuards`：普通 F: NTFS 全入口不误报。
- `P2_R1_08_RootJunction_SameVolume_RejectedBeforeAnyReadOrWrite`：同卷 root junction，构造即 `STORE_REPARSE_POINT`，目标目录只保留哨兵。
- `P2_R1_08_AncestorJunction_RejectedBeforeCreatingStore`：root 的祖先为 junction，构造拒绝，未创建 `store` 子目录。
- `P2_R1_08_AuthoritativeSubpathJunction_BlocksReadCommitBootstrapAndRecovery`：把已初始化插件的 `data` 换成同卷 junction；`ReadAuthoritativeState`/`ReadActiveSnapshot`/raw 诊断/`BootstrapPlugin`/`TombstonePlugin`/`Commit`/`Recover` 全部 `STORE_REPARSE_POINT`，目标哨兵不变。
- `P2_R1_08_VolumeSerial_DistinguishesRealVolumes_NotLexicalDrivePrefixes`：F: 与另一固定 NTFS 卷序列号不同；同卷不存在路径取最近祖先仍相同。
- `P2_R1_08_RootJunction_OnAnotherVolume_RejectedAndTargetUntouched`：F: 上 root junction 指向另一固定 NTFS 卷；构造拒绝，跨卷目标仅保留哨兵，未创建 `plugins`。

本次跨卷测试找到并真实使用了第二块固定 NTFS 卷；测试内 `Assert.True(otherDrive is not null)` 防止“无卷时静默跳过”。

## 6. 默认测试入口与生产隔离

- `tests/HIS.Portal.State.TestBuild` 通过 `ProjectReference` 被测试项目和 TestDriver 引用；未登记 `HIS.Portal.slnx`，不修改公共文件。
- 测试项目与 TestDriver 无条件定义 `STATE_TEST_HOOKS`；测试构建链接真实 State 源文件，AssemblyName 独立为 `HIS.Portal.State.TestBuild`。
- 生产 `HIS.Portal.State` 仍只在 `StateTestHooks=true` 时包含观察器；本轮普通 solution build 未传该属性。
- 实测程序集字节：
  - `S2-R1-solution-debug\artifacts\bin\HIS.Portal.State\debug\HIS.Portal.State.dll`：`ICommitStepObserver=False`
  - `S2-R1-solution-release\artifacts\bin\HIS.Portal.State\release\HIS.Portal.State.dll`：`ICommitStepObserver=False`
  - `...\HIS.Portal.State.TestBuild\debug\HIS.Portal.State.TestBuild.dll`：`True`
- 驱动定位只使用当前配置：Debug 测试解析 `...\HIS.Portal.TestDriver\debug\...`，Release 解析 `...\release\...`；`P2_R1_DefaultTestEntry_ResolvesDriverForCurrentConfiguration` 在两种配置均 PASS，杜绝旧 Debug fallback。
- `P2_R1_DefaultTestEntry_HasSixCrashLabelsAndJournalPreflightLabel` 固定六个 crash 标签和 `before-journal-append`。
- `run-s2-tests.ps1` 已移除 `-p:StateTestHooks=true`，并按 `-Configuration` 选择 driver 目录。

## 7. 运行结果与原始输出

### 7.1 直接测试工程（无全局 hook 属性）

| 配置 | 运行目录 | 结果 | 原始输出 |
| --- | --- | --- | --- |
| Debug | `F:\HIS.Portal-S1-S2-Lab\S2-R1\S2-20261110-233510-5c4c72` | restore/build/test 均 0；96/96 PASS | `...\run-summary.json`、`...\logs\dotnet-test.log`、`...\results\s2-S2-20261110-233510-5c4c72.trx` |
| Release | `F:\HIS.Portal-S1-S2-Lab\S2-R1\S2-20261110-233544-68778f` | restore/build/test 均 0；96/96 PASS | `...\run-summary.json`、`...\logs\dotnet-test.log`、`...\results\s2-S2-20261110-233544-68778f.trx` |

按 ID：P2-040=24、P2-041=19、P2-042=6、P2-043=30、P2-044=9、R1-08=6、R1-default=2，共 **96**。

Debug store 现场：81 个 store 目录、9 个 `handshake.json`、0 个 `readiness.json`。六切点握手示例（真实 PID）：

```json
{"point":"after-next-written","pid":188336,"generation":2,"revision":2,"txnId":"txn-2","fenceSlot":"","fenceSequence":0,"snapshotHash":"sha256:4967..."}
{"point":"after-fence-written","pid":187600,"generation":2,"revision":2,"txnId":"txn-2","fenceSlot":"B","fenceSequence":3,"snapshotHash":"sha256:f5d0..."}
{"point":"before-replace","pid":192052,"generation":2,"revision":2,"txnId":"txn-2","fenceSlot":"B","fenceSequence":3,"snapshotHash":"sha256:dd56..."}
{"point":"after-replace","pid":195768,"generation":2,"revision":2,"txnId":"txn-2","fenceSlot":"B","fenceSequence":3,"snapshotHash":"sha256:9145..."}
{"point":"after-journal-appended","pid":207480,"generation":2,"revision":2,"txnId":"txn-2","fenceSlot":"B","fenceSequence":3,"snapshotHash":"sha256:67d7..."}
```

### 7.2 完整 solution（无 `-p:StateTestHooks=true`）

| 配置 | 运行根 | S1 | S2 | Unit | Host | 总计 | 退出码 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Debug | `F:\HIS.Portal-S1-S2-Lab\S2-R1-solution-debug` | 182 | **96** | 64 | 23 | **365/365** | **0** |
| Release | `F:\HIS.Portal-S1-S2-Lab\S2-R1-solution-release` | 182 | **96** | 64 | 23 | **365/365** | **0** |

原始：`...\test-final6.log`、`...\build*.log`、`...\trx-final6\`。solution 的 Debug/Release 构建产物中 S2 六切点与 P2-041 观测测试均真实执行并通过，不以过滤或删除断言替代。

### 7.3 离线/还原特殊条件

- `tests/HIS.Portal.Tests.State/run-s2-tests.ps1` 使用仓库 `NuGet.offline.config` + 运行目录独立 `packages`，不依赖 `NuGet.Packaging`。
- 完整 solution 的 `HIS.Portal.Packaging`/S1 测试需要 `NuGet.Packaging`，该包不在 `F:\nuget\.nuget\packages` 只读回退归档中。本轮在 `S2-R1-solution-debug|release\NuGet.config` 使用仓库既有官方源 `https://api.nuget.org/v3/index.json`，并保留只读归档为 fallback，还原到运行目录 `packages`；未修改只读归档。集成者统一验收若仍需离线，必须预置该包或使用等价只读回退。
- 所有构建使用 `-p:ArtifactsPath=<run>\artifacts`；所有测试使用独立 `HIS_PORTAL_S2_TEST_ROOT`。未写入 repo `artifacts` 或其他会话目录。

## 8. 剩余限制

1. **不是断电验收**：crash 仍为真实 `Process.Kill` + `Flush(true)`；没有掉电、卷拔出、缓存丢失。`P2-101`/RG-4 仍 BLOCKED。
2. **不是格式冻结**：`D-CONF-01` 未确认，FG-3 仍 BLOCKED；state snapshot/journal/fence 字段未冻结。
3. **R1-02 语义**：公开读取会取 `store.lock` 做一致性读取，不再是 lock-free；S3 以后仍需在当前进程实例、租约、权限、serviceReady/routePublication 上做最终准入。状态层提供权威读取与 fail closed，不提供路由编排。
4. **R1-08 残留**：校验是路径级检查，检查与实际 `CreateFile`/`File.Replace` 之间仍有 TOCTOU 窗口；本轮测试是静态 junction，不是并发替换竞态。文件 symlink/hardlink/挂载点竞态、ACL 和生产部署未验收；实现拒绝所有 reparse point，部署时需保证 store 根本身不在任何重解析链下。
5. **journal 追加失败**：异常携带已知提交快照，但 journal 可能缺记录或留下未完成尾行；恢复仍以 active/fence 为权威。R2/R3 编排、`recovery.claim.json`、自动补记仍归 S5。
6. **tombstone 管理面**：自动重装被拒绝；管理员清除墓碑 + 审计 + 完整复验不在 S2。
7. **未实现**：S3 Runtime/ALC、S4 会话权限、S5 Trial/Updater/route gate、S6 撤销/离线、S7 E2E。
8. **公共工作树**：`HIS.Portal.slnx` 在本轮开始前已由集成者修改；本会话未编辑。其他 S1 会话文件未清理、未回退。

## 9. 复跑

```powershell
# 单一测试工程，Debug/Release，均不需要 -p:StateTestHooks=true
pwsh -NoProfile -ExecutionPolicy Bypass -File `
  "F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal\tests\HIS.Portal.Tests.State\run-s2-tests.ps1" `
  -LabRoot "F:\HIS.Portal-S1-S2-Lab\S2-R1" -Configuration Debug
pwsh -NoProfile -ExecutionPolicy Bypass -File `
  "F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal\tests\HIS.Portal.Tests.State\run-s2-tests.ps1" `
  -LabRoot "F:\HIS.Portal-S1-S2-Lab\S2-R1" -Configuration Release

# 完整 solution（需要上述官方源/预置 NuGet.Packaging）
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
& $dotnet test "F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal\HIS.Portal.slnx" `
  -c Debug --no-build --no-restore --nologo -m:1 `
  -p:Platform=x64 -p:ArtifactsPath="<run>\artifacts"
```








