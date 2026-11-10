# S2 权威快照、并发提交和故障恢复｜执行证据

日期：2026-11-10
基线 HEAD：`13631aa37182ab5c1646d263ddfdf0ee111bf8eb`
范围：S2 `P2-040..P2-044`，仅 `src/HIS.Portal.State/**`、`tests/HIS.Portal.Tests.State/**`、`tests/HIS.Portal.TestDriver/**` 与本文件。
结论：工程实现与隔离测试 **PASS（84/84，restore/build/test 退出码 0）**；**不是**格式冻结、生产验收或 RG-4 发布批准。

## 1. 结论与状态

| ID | 交付 | 状态 | 证据摘要 |
| --- | --- | --- | --- |
| P2-040 | 同卷 NTFS 布局、canonical JSON、快照哈希、每插件索引/命名空间/墓碑 | **PASS** | 24 用例：布局、固定键序/无空白、SHA-256、显式 null、安全 PluginId、大小写冲突、索引篡改、meta、幂等 bootstrap、A/B 独立 |
| P2-041 | 完整提交协议与 CAS（temp→flush→fence→replace+backup→journal） | **PASS** | 15 用例：真实步骤顺序、`.next`/双 fence、`.bak` 等于旧 active、serviceReady/routePublication 同快照、全部 CAS 字段与 null 严格语义、代际/修订不变量、journal 哈希链 |
| P2-042 | 跨进程单写锁、GlobalCommitGate、generation/revision、旧事务冲突 | **PASS** | 6 用例：持有 `store.lock` 的第二进程 `STATE_BUSY`、双进程并发首装仅一胜者、gate Busy、旧 txn/迟到 serviceReady 回调 `StateConflict`、gen 只随指针、rev 每次权威写入 |
| P2-043 | 启动/恢复矩阵：双 fence、active 匹配、坏槽/缺槽/领先 fence/旧 `.bak`/仅 journal intent | **PASS** | 30 用例：全部规定负例 fail closed，不降代、不补槽、不 gen1 重建；A 不阻塞 B；恢复只读且重复幂等；回滚 `RollbackPending→T12→T12a` 状态原语链 |
| P2-044 | 真 Windows NTFS 子进程 crash harness，5+ 有握手提交点 | **PASS** | 9 用例；6 个真实提交点（`after-lock-acquired`、`after-next-written`、`after-fence-written`、`before-replace`、`after-replace`、`after-journal-appended`）；真实 `Process.Kill`、重启读证、重复恢复幂等 |
| FG-3 格式冻结 | State 格式冻结 | **BLOCKED** | `D-CONF-01` 未确认；本轮只证明工程行为，不宣称格式冻结 |
| RG-4 / FG-7 生产发布 | 生产政策/PKI/真实断电/ACL | **BLOCKED** | 未执行，也不属于 S2 工程前置 |

补充边界：

- S2 交付状态原语，**没有**实现 S3 Runtime、S5 Trial/Updater/路由运行时或 `readiness.json` 旁路。
- `serviceReady` 与 `routePublication` 只存在于权威快照同一事务中；恢复计划不写权威文档、不提交事务，只取 `store.lock` 做一致性读取（锁文件可能被创建）；`recovery.claim.json`、R2 锁外启动、R3 CAS 编排归 S5。
- 未改动 `HIS.Portal.slnx`、`src/HIS.Portal.SDK.Packaging/**`、公共 Gates/配置、Host/S0 壳或其他会话文件；未执行 `git add/commit/push/stash/reset`、清理或切分支。

## 2. 实现入口

| 入口 | 位置 |
| --- | --- |
| Store/初始化/提交/CAS/恢复 | `src/HIS.Portal.State/StateStore.cs`：`BootstrapPlugin`（21）、`Commit`（143）、`ReadAuthoritativeState`（257）、`ReadActiveSnapshot`（272）、`TombstonePlugin`、`Recover`（337） |
| 恢复判定与 fail closed 分支 | `src/HIS.Portal.State/RecoveryEngine.cs`：`Plan`（9）、`Decide`（289） |
| 布局、safePluginId、同卷检查 | `src/HIS.Portal.State/StateStoreLayout.cs`：`ValidateSameVolume`（124）、`ValidatePluginId`（257） |
| canonical JSON / 哈希 / 严格解析 | `src/HIS.Portal.State/CanonicalJson.cs` |
| 快照不变量 | `src/HIS.Portal.State/StateSnapshotValidator.cs` |
| journal 追加/半行/哈希链 | `src/HIS.Portal.State/JournalLog.cs` |
| 索引、meta、fence 文档 | `src/HIS.Portal.State/StoreDocuments.cs`、`StoreReader.cs` |
| 跨进程锁与进程内 gate | `src/HIS.Portal.State/Concurrency.cs` |
| durable flush / replace | `src/HIS.Portal.State/DurableFile.cs` |
| crash 子进程与握手 | `tests/HIS.Portal.TestDriver/Program.cs`（仅测试工程；`STATE_TEST_HOOKS` 编译符号） |

生产边界：`StateTestHooks` 默认关闭。最终生产构建（`S2-prod-final`）退出码 0，程序集字节中不含 `ICommitStepObserver`；测试观察点只存在于测试构建。

公共接口：未提出变更。State 仅使用现有 SDK 的 `HIS.Portal.SDK.Routing.PluginId`；未改动 `PackageIdentity`，未把 `PackageIdentity.IsComplete` 当作安全证明，也不依赖其新增语义。State 自己执行 canonical `safePluginId` 校验。

## 3. 关键用例矩阵

### P2-040（24 项）

- 布局：`plugins.index.json`、`store.meta.json`、`store.lock`、`plugins/<id>/` 的 `active.json`/`.bak`/`.next`、双 fence、journal、snapshots/versions/quarantine/data 路径；初始化后无 active。
- canonical JSON：固定 schema 键序、无缩进/空白、UTF-8、UTC `O` 时间、版本表按 ordinal 排序、排除 `snapshotHash` 后 SHA-256；读取重算，未知/重复字段拒绝。
- 显式 null 保留；篡改 `updatedAt` 导致 hash mismatch。
- `safePluginId` 正例（`sample.alpha`、`a.b`、`abc-def` 等）与 9 类反例（大写、无分隔、前后点、双点、数字开头、路径分隔、长度）。
- 大小写冲突目录 fail closed；索引 tombstone 阻止 bootstrap 且保留命名空间；索引 hash 篡改 fail closed 且不重建。
- `store.meta.json` 创建/哈希校验/篡改 fail closed；bootstrap 幂等且不改写已初始化命名空间；A tombstone 不阻塞 B。

### P2-041（15 项）

- 首次安装 `generation 0→1`、`revision 1`；写后 `.next` 不存在、active 可读、最高 fence 与 active 的 `generation/revision/txnId/packageHash/snapshotHash` 完整一致。
- 观测到的真实顺序严格为：`after-lock-acquired → after-next-written → after-fence-written → before-replace → after-replace → after-journal-appended`。
- 第二次权威写入生成 `active.json.bak`，字节等于上一份 active。
- serviceReady/routePublication 在同一快照一次 CAS 写入；无 `readiness.json`。
- CAS 反例（逐项）：旧 gen、旧 rev、旧 txn、对已有版本期望 `null`（null 不是通配符）、错误 packageHash、错误 startPhase、错误 routePublication；全部 `StateConflict` 且 store 指纹不变。
- 指针变化但 generation 未 `+1` → `GENERATION_INVARIANT_VIOLATED`。
- 多轮提交后双 fence 始终相邻，active 完整匹配最高槽；journal 事件/hash/prevHash 链正确。

### P2-042（6 项）

- 真实子进程在 `after-lock-acquired` 握手并持有 `store.lock`；第二子进程写入得到退出码 3/`STATE_BUSY`，不等待后提交。
- 双进程并发首装：两边都先读取 gen0 再以 barrier 同时提交；一个退出 0，另一个 2/3；最终只有 gen1、一个 active、journal 一条。
- 进程内 `GlobalCommitGate`：持有者未释放时第二取 gate Busy；释放后可取。
- 旧事务（gen0/rev0/bootstrap）在 gen1 后提交 → `CAS_GENERATION_MISMATCH`，不覆盖。
- 迟到 serviceReady 回调（旧 rev）→ `CAS_REVISION_MISMATCH`，不覆盖赢家。
- `generation` 仅在指针变化时 +1；`revision` 在每次权威写入 +1。

### P2-043（30 项）

| 现场 | 期望/实测 |
| --- | --- |
| Committed + `serviceReady=true` + `Published` | `Ready` |
| `serviceReady=false` | `RecoveryRequired` / `T10A_READY_CAS_REQUIRED`，不可用 |
| `Published` 但 `serviceReady=false` | 不是 `Ready`（T10a 计划） |
| `AwaitingSession` | 保持等待，保留历史 `Published`，不 T10b |
| `routePublication=Publishing/Prepared/Failed` | 无论 readiness，`FailClosed` / `ROUTE_PUBLICATION_FAILED` |
| 缺一个 fence 槽 | `FailClosed` / `FENCE_SLOT_MISSING:B`，不补槽 |
| fence JSON 损坏 / recordHash 篡改 | `FailClosed` / `FENCE_SLOT_INVALID:A`，不改写 |
| 两槽序号不相邻 | `FailClosed` / `FENCE_NOT_ADJACENT` |
| fence 领先 active | `FailClosed` / `FENCE_LEADING`；active 仍为旧代，不回退 `.bak` |
| active 缺失、仅 `.bak` | `FailClosed` / `BAK_ONLY_NOT_RECOVERY_POINT` |
| bootstrap 双槽 + 仅 journal intent | `FailClosed` / `JOURNAL_INTENT_ONLY`；intent 不授予提交 |
| active 损坏 + 有效 `.bak` | `FailClosed` / `ACTIVE_INVALID`，不使用 `.bak` |
| active 与最高槽同代但 rev 不同 | `FailClosed` / `ACTIVE_FENCE_MISMATCH` |
| active 领先 fence | `FailClosed` / `ACTIVE_AHEAD_OF_FENCE` |
| 索引登记但命名空间被删光 | `FailClosed` / `INITIALIZED_NAMESPACE_MISSING`；再 bootstrap 仍 fail closed |
| 索引缺失但命名空间/元数据有证据 | `FailClosed` / `INDEX_MISSING_STORE_EVIDENCE`；不新建索引 |
| A 已初始化后 B 首装 | B 正常 A0/B1；A 的目录字节不变；B 可独立提交 |
| bootstrap 仅一槽后中断 | fail closed；再 bootstrap 抛同一 fail closed；不补写 |
| journal 末尾半行 | 忽略半行，按 active 恢复 |
| journal 中间损坏 / 空行 | `FailClosed` / `JOURNAL_CORRUPT` |
| `store.meta.json` 缺失/损坏 | `FailClosed` / `STORE_META_MISSING` 或 `STORE_META_CORRUPT` |
| root 是文件 | `STORE_ROOT_NOT_DIRECTORY` |
| `serviceReady=true` 但 `Published` 以外 | `FailClosed` / `SERVICE_READY_WITHOUT_PUBLICATION` |
| tombstone | `Tombstoned`，阻止自动重装 |
| 重复恢复 | 两次结果一致、store 字节指纹不变 |
| `RollbackPending` | `T12_CONTINUE_ROLLBACK`；T12 提交新代际、T12a 就绪时 generation 不变 |

另：布局用例与专门的就绪用例断言 `readiness.json` 不存在；Store 实现中没有任何 readiness 文件写入；`active.json` 同时包含 `serviceReady` 与 `routePublication`。

### P2-044（9 项，6 个真实提交点）

| 提交点 | 真实操作 | 重启后判定 |
| --- | --- | --- |
| `after-lock-acquired` | 子进程持锁后被 `Process.Kill` | 无写入；锁由 OS 释放；恢复 `Ready`；随后可提交 gen2 |
| `after-next-written` | `.next` 已 flush，fence 未写 | 旧 active/fence 为权威；`.next` 被忽略；恢复 `Ready` gen1 |
| `after-fence-written` | fence 已 flush，active 未替换 | `FailClosed` / `FENCE_LEADING`；不采用旧 active/`.bak` |
| `before-replace` | 替换调用前 kill | 同上 fail closed |
| `after-replace` | active 已替换，journal 未写 | 采用新 gen2/1.1.0、`serviceReady=false` → `RecoveryRequired`；T10a CAS 后 `Ready`，gen 仍 2、rev 3 |
| `after-journal-appended` | journal 已 flush 后 kill | 同上；journal 末条 `committed` 指 gen2；重复恢复幂等 |
| 首装 `after-fence-written` | 无 active 的首次安装 fence 后 kill | `FailClosed` / `ACTIVE_MISSING`；不重建 gen1；再 bootstrap 仍 fail closed |
| 新进程读证 | `after-replace` 后两次独立 `recover` 子进程 | 两次 `RecoveryRequired`/`T10A_READY_CAS_REQUIRED`、gen2；store 指纹不变 |

最终运行保存的握手文件（`stores\p2-044-handshake-*\handshake.json`）含真实 PID 与提交点；例如：

```json
{"point":"after-next-written","pid":186604,"generation":2,"revision":2,"txnId":"txn-2","fenceSlot":"","fenceSequence":0,"snapshotHash":"sha256:32ec..."}
{"point":"after-fence-written","pid":205056,"generation":2,"revision":2,"txnId":"txn-2","fenceSlot":"B","fenceSequence":3,"snapshotHash":"sha256:5678..."}
{"point":"before-replace","pid":184392,"generation":2,"revision":2,"txnId":"txn-2","fenceSlot":"B","fenceSequence":3,"snapshotHash":"sha256:7425..."}
{"point":"after-replace","pid":200980,"generation":2,"revision":2,"txnId":"txn-2","fenceSlot":"B","fenceSequence":3,"snapshotHash":"sha256:ccec..."}
{"point":"after-journal-appended","pid":203632,"generation":2,"revision":2,"txnId":"txn-2","fenceSlot":"B","fenceSequence":3,"snapshotHash":"sha256:af44..."}
```

PIDs 是当次运行证据，不用于后续判定。

## 4. 并发、安全恢复与负例自查

- **单写者**：`GlobalCommitGate`（进程内）→ `store.lock`（`FileShare.None`，跨进程）→ CAS 写；持锁期间不调用插件/UI/会话。第二写者默认不等待，直接 `STATE_BUSY`。
- **CAS 完整性**：每次事务写入都比较 `generation/revision/txnId/committedVersion/packageHash/startPhase/routePublication`；`ExpectedValue.Any` 是唯一通配，显式 null 表示“必须为空”。失败方只停止/释放自身，不做补偿性回滚。
- **代际不变量**：只有版本指针变化才允许 `generation+1`；其他权威写入只 `revision+1`。双 fence 每次只推进一个槽到 `sequence+1`，两槽始终相邻。
- **恢复 fail closed**：双槽任一缺失/损坏/不相邻、active 与最高槽不完整匹配、fence 领先、active 损坏、仅旧 `.bak`、仅 journal intent、索引/命名空间矛盾、已登记但删光、bootstrap 中断、route publication 失败、readiness 与发布不一致——全部不采用旧代、不补槽、不重建、不静默初始化。
- **按插件 bootstrap**：索引无条目 + 命名空间无证据 + 无 tombstone 才写 A0/B1；A/下载缓存不阻塞 B；tombstone 禁止自动重装。
- **无旁路**：`serviceReady`/`routePublication` 只在快照事务中；测试目录中不存在 `readiness.json`。
- **进程崩溃 ≠ 断电**：全部使用真实子进程 `Process.Kill`、文件 `Flush(true)`；未做掉电、磁盘缓存丢失、卷拔出、非 NTFS 或网络文件系统。
- **测试注入边界**：crash 由测试子进程在真实协议步骤握手后由父进程终止；State 生产构建无观察点/注入分支。

## 5. 隔离路径与原始输出

| 内容 | 路径 |
| --- | --- |
| 最终运行目录 | `F:\HIS.Portal-S1-S2-Lab\S2-20261110-180208-5a566e` |
| 运行摘要（HEAD、SDK、退出码、计数） | `...\run-summary.json` |
| restore / build / test 原始日志 | `...\logs\restore.log`、`build.log`、`dotnet-test.log` |
| TRX | `...\results\s2-S2-20261110-180208-5a566e.trx` |
| build 产物（含 TestDriver） | `...\artifacts\bin\` |
| 独立还原包缓存 | `...\packages\` |
| 测试 store / 握手 / crash 现场 | `...\stores\`（75 个 store 目录，9 个 `handshake.json`） |
| 最终生产构建（无测试钩子） | `F:\HIS.Portal-S1-S2-Lab\S2-prod-final\build.log`（exit 0，`ContainsTestHook=False`） |
| 脚本调用输出 | `F:\HIS.Portal-S1-S2-Lab\S2-final6-invocation.log` |

最终计数：**total 84 / passed 84 / failed 0 / skipped 0**；按 ID：P2-040=24、P2-041=15、P2-042=6、P2-043=30、P2-044=9。restore/build/test 退出码均为 **0**。

依赖：仅使用仓库已有的 `Microsoft.NET.Test.Sdk 18.0.1`、`xunit 2.9.3`、`xunit.runner.visualstudio 3.1.5`；通过 `NuGet.offline.config` 从只读归档 `F:\nuget\.nuget\packages` 还原到本次运行目录的 `packages\`。未新增包、未修改只读归档、未手搓验签或跳过检查。

## 6. 可复跑方式

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass `
  -File "F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal\tests\HIS.Portal.Tests.State\run-s2-tests.ps1" `
  -LabRoot "F:\HIS.Portal-S1-S2-Lab"
```

脚本每次生成唯一 `S2-<时间>-<随机>` 目录，分别设置 `ArtifactsPath`、`RestorePackagesPath`、`HIS_PORTAL_S2_TEST_ROOT`、`HIS_PORTAL_S2_DRIVER`；不会写入 repo `artifacts`、共享 NuGet 归档或其他会话目录。

单 ID 复跑：

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File "<同上脚本>" `
  -LabRoot "F:\HIS.Portal-S1-S2-Lab" -Filter "FullyQualifiedName~P2_044"
```

生产构建（无测试钩子）复跑：

```powershell
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
& $dotnet build `
  "F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal\src\HIS.Portal.State\HIS.Portal.State.csproj" `
  -c Debug -p:Platform=x64 -p:ArtifactsPath="F:\HIS.Portal-S1-S2-Lab\S2-prod-final\artifacts"
```

## 7. 限制与未覆盖项（不得由本证据外推）

1. **不是断电验收**：`Process.Kill`/TerminateProcess + `Flush(true)` 只证明进程终止后可由快照解释；没有掉电、写缓存丢失、卷拔出。`P2-101`/RG-4 仍 **BLOCKED**。
2. **不是格式冻结**：`D-CONF-01` 未确认；`FG-3` 仍 **BLOCKED**。snapshot/journal/fence/index 的字段与版本仍可能按规格勘误调整。
3. **范围**：Windows 10/11 x64、本地 NTFS、单机、合成数据；未验证网络文件系统、FAT/重定向卷、多 Windows 会话/RDP、生产规模并发。
4. **同卷检查**：按路径卷根比较并拒绝跨卷路径；未解析 junction/挂载点目标卷，也未在非 NTFS 卷上实测（实现默认 `RequireNtfs=true` 会拒绝）。
5. **恢复编排**：S2 提供只读 `RecoveryPlan`、fail closed 判定与通用 CAS；`recovery.claim.json`、R2 锁外启动、R3 就绪/路由写入不在本轮，归 S5；`preTrialService` 只做模型/不变量校验与候选隔离计划，未执行候选恢复。
6. **未实现**：S3 Runtime/ALC、S4 会话权限、S5 Trial/Updater/route gate、S6 撤销/离线、S7 E2E；`store.meta` 的信任/撤销高水位更新属 S6。
7. **tombstone 管理面**：State 提供索引 tombstone 与自动重装拒绝；管理员清除墓碑 + 审计 + 完整复验不在 S2。
8. **未注册 slnx**：`tests/HIS.Portal.Tests.State`、`tests/HIS.Portal.TestDriver` 未加入 `HIS.Portal.slnx`；统一编译、G1–G5/DG-1、S0 回归与最终验收由唯一集成者执行。
9. **工作树**：其他并行会话的 `src/HIS.Portal.Packaging/**`、`src/HIS.Portal.SDK/**`、`src/HIS.Portal.UI.Avalonia/**`、`tools/HIS.Portal.PackageTool/**`、`tests/HIS.Portal.Tests.Packaging/**` 改动未被本会话修改或清理。



