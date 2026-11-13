# HIS.Portal S5 非生产实施执行证据（R1）

**日期：2026-11-12（Asia/Shanghai）。范围：P2-070～P2-073。** 基线 `master` = `8be0d30f5e2330f016c29a3e3efc626ca041997c`（S4 已独立复审）。本工作树**未 commit、未 push、未发布**，保留 S0 未跟踪证据与 `experiments/**` 临时物。

> 送审工作树源文件指纹见 [S5-SOURCE-MANIFEST.sha256](S5-SOURCE-MANIFEST.sha256)（33 个源/测试/脚本文件，SHA-256 `F8442C188C7DEE259DA80B0D8EF78CBDF3E1D72E4DA81C16F4A076558A1AF9F4`，清单不自包含）。本报告区分“本轮实测”与“沿用 S4 归档基线”。未把归档基线、旧 TRX 或未运行记录当作 S5 新实测。S5 的 Trial/回滚 ABI 仍受 **D-CONF-06/12** 规格确认约束：本轮按设计采用 D 的 T12a/就绪序列完成编码与测试，**不冻结 FG-5**，也不宣称 C 规格原文已满足。

## 1. 结论摘要

| 项 | 本轮结果 |
| --- | --- |
| 代码实施 | P2-070 暂存/Trial A；P2-071 T10/T10a/T10b/T12；P2-072 恢复/隔离/重试；P2-073 真实端口/组合根/Host 入口已完成 |
| Debug 回归 | **545/545**（S4 525 基线 + 20 个 S5 新用例） |
| Release 回归 | **545/545**（一次既有 S3_R2 计时抖动后重跑通过；最终 Release 干净重跑） |
| 真实 Windows E2E | **15 次真实 Host 进程（13 个结果 JSON + 2 次真实 kill/restart）+ 2 张截图**，全部结果 `ok=true` |
| G1–G5 / DG-1 | **PASS** |
| 负门禁 | G2/G3/G4/G5/DG-1 **5/5 预期拒绝**；G4/G5 构建强制 **2/2 预期拒绝** |
| Windows smoke | **83/83 required**（JSON 共 100 检查，`failedRequired=0`） |
| 生产边界 | 仅签名中性插件 + 显式 `--nonproduction-lab`；未接触生产 PKI/ACL/断电/格式/ABI 冻结/业务迁移 |

**未实证/明确限制：** Release E2E 未单独重跑（E2E 使用 Debug Host；Release 已构建、发布并通过 Release 回归）；真实断电、生产 PKI/撤销服务、ACL、多用户/RDP、真实业务插件迁移未验证；RT-041b（原合法 `RolledBack` 的 preTrial marker）、RT-042（旧版失信改走 T12）、UP-120/121/123/124 的逐项负例未全部单测覆盖（见 §7 映射）。

## 2. 实施内容

### 2.1 P2-070 更新暂存与 Trial A

- `src/HIS.Portal.Updater/Updates/UpdateFileStore.cs`：有界 `.partial` 下载/本地复制 → 长度与 SHA-256 → 原子改名为 `.nupkg` → S1 `PackageVerifier`（签名/链/SPIN pin/撤销/时间/宿主兼容）→ 不可变 `packages/<id>/<version>.nupkg` → `PackageImporter` 安全解包 → 仅从已验证文件读取字节并生成 `VerifiedLoadMaterial`。
- `src/HIS.Portal.Runtime/Loading/TrialPluginLoader.cs`、`PluginTrialHost.cs`：Trial A 独立可收集 ALC、`IPluginTrial` 强校验、受限 `ITrialPluginContext`（仅 `PluginId`/`Version`）、初始化/健康/释放有界。Trial 不注册实例、不进入路由、不暴露 Session/Navigation/Capability/Storage，也不创建页面。
- `PluginUpdater` 在 `Prepared` 的同一 CAS 捕获 `preTrialService`（首次安装明确 `null`），`RunningTrial` 保留 marker；T10 后释放 Trial 并以**新的独立 ALC** 冷启动正式实例。Trial 释放的 ALC 回收可能滞后，仅作为诊断；正式实例始终使用新 ALC，不复用 Trial 上下文。
- Busy/Refused/drain 失败：不进入 T10，CAS 恢复旧版合法事务状态并重开（非独立失效的）旧 gate；不加强关页面、不丢草稿。

### 2.2 P2-071 T10/T10a/T10b/T12

- `PluginUpdater`：

  | 转换 | CAS 写入 | 代际/修订 |
  | --- | --- | --- |
  | Prepared | 指针不变；`candidateVersion`；同一 CAS 捕获 `preTrialService` | gen 不变；rev+1 |
  | RunningTrial | 保留 marker，事务状态 RunningTrial | gen 不变；rev+1 |
  | T10 | 候选 Active、旧版 Retained、`previousGood=旧`、`serviceReady=false`、`startPhase=Starting`、`routePublication=None`、清 `preTrialService` | **gen+1**；rev+1 |
  | T10a P1 | `routePublication=Publishing`，`serviceReady=false` | gen 不变；rev+1 |
  | T10a P2 | `serviceReady=true`、`startPhase=Started`，仍 `Publishing` | gen 不变；rev+1 |
  | P3/P4 | `Prepared` → `Published`（锁外准备，不可见） | gen 不变；rev+1/次 |
  | P5 | 仅内存实例 gate swap（`MarkReady` + 打开 gate），无 I/O/插件回调 | 无写 |
  | T10b | `RollbackPending`、`routePublication=Failed`、`serviceReady=false` | gen 不变；rev+1 |
  | T12 | 指针恢复旧版、失败版 `Quarantined`、`transaction=RolledBack`、`Starting/false/None` | **gen+1**；rev+1 |
  | T12a | 复用 P1–P5；重算 `previousGood`，不读取 `preTrialService` | gen 不变 |

- 所有 CAS 带完整期望 `generation/revision/txnId/committedVersion/packageHash/startPhase/routePublication`；`null` 为显式期望而非通配。CAS 冲突只停止/释放自己的实例，不覆盖并发获胜者。
- `AwaitingSession`：T10 后无会话时持久化 `startPhase=AwaitingSession`，保留 false/None（历史 Published 保留 true/Published），不 T10b、不占租约；登录后只允许一个恢复者，新建实例并完成 T10a/T12a。
- T10b 写盘失败/T12 失败：gate 保持关闭，重启按 `Publishing/Prepared/Failed` 失败关闭；无合格旧版时安全清空指针并禁用。
- 更新失败回到旧版：T10b → T12 指针新代际 → 锁外旧版启动 → T12a P1–P5；旧版包/哈希/撤销/依赖/宿主兼容在指针前复验。

### 2.3 P2-072 恢复、隔离、重试

- `src/HIS.Portal.Updater/Updates/RecoveryRunner.cs`：R1 `StateStore.Recover` 快照计划（短 `GlobalCommitGate`+`store.lock`）→ R2 锁外正式启动 → R3 CAS；每个插件独立、异常不阻止 Host/其他插件。
- 覆盖：`Prepared/RunningTrial` 有匹配 marker 的原指针恢复（同代际、清 marker、真实旧版启动与导航）；marker 缺失/错配 fail closed/禁用；旧版失信走 T12/禁用；首次安装未提交安全清空/禁用；`RollbackPending` 续作 T12；`Publishing/Prepared/Failed` 无论 `serviceReady` 均失败关闭；历史 `Published+true` 重启保留发布语义；重复恢复不产生新提交；过期计划 CAS 失败不替赢家写入。
- 隔离：失败版本记录 `Quarantined`，写 `quarantine/g-*.json` 证据；T16 只保留管理员在 Trial 前取消的语义，不用用户关闭/退出冒充。
- 有限重试：T12/恢复按次尝试；耗尽/无旧版 → `RecoveryFailed`/禁用，Host 与其他插件继续。

### 2.4 P2-073 真实端口与组合根

- `src/HIS.Portal.SDK.Packaging/Updates/UpdatePorts.cs`：`IStoreOwnershipPort`、`IPluginStopGate`、`IPluginTrialHost`、`IFormalPluginStartHost`、`IRoutePublicationHost`、`IUpdatePolicyGate`、`IUpdateSessionState`、`IPluginUpdateHost`，以及 `FormalStartExpectation`/`PublishedServiceView`。Updater 仅引用 SDK/SDK.Packaging/State/Packaging，**无 Runtime/Host/Avalonia/业务引用**。
- `HostUpdateHost.cs`：真实适配 S4 的 authority lease、RouteGate/RouteCommitBoundary、PluginLeaseService/PluginStopCoordinator、RuntimeSessionManager、PluginInstanceRegistry、Audit；真实 Runtime ALC 加载与真实 S1 验证。
- Store 所有权交接：`HostSecurityComposition.ReleaseStoreOwnership()` 在 commit boundary 同一线性化锁内失效候选并释放 `SharedReader`；Updater 用 State 的 `ExclusiveWriter` 完成 CAS；随后 `ReacquireStoreOwnership()` 重获共享所有权并由 `AuthorityStateReader.Rebind` 失效旧候选、重读快照；Reacquire 仅标记不匹配的 Ready 实例为 Faulted（不残留独立关闭原因），Prepared/RunningTrial 目标跳过，避免误禁用/挂死。
- 正式启动：`CommittedPackageMaterialProvider` 新增**隔离的、内部绑定** `IFormalLoadMaterialProvider` 路径；普通 `ResolveAsync` 仍要求 Committed + `serviceReady=true` + `Started` + Published。正式启动路径逐字段绑定 plugin/version/gen/rev/txn/hash/manifest，并重新执行签名/信任/撤销/宿主兼容/文件哈希；Runtime 的内部 `LoadAndStartVerifiedAsync` 只由 Host 组合根调用，不向普通入口放宽。
- `HostS5Composition.cs`：仅在 `--nonproduction-lab` + `--store-root` + `--trust-dir` + `--policy-file` 下创建；显式策略文件由非生产验证器接受（受开关约束并记录），S1 安装策略也由同一策略文件的安装规则提供，**无放行默认值**。
- Host 入口：`--enable-plugin-updates`、`--auto-start-plugins`、`--s5-scenario`；启动/登录恢复、正式启停、准入/标签、共享租约、State 所有权均接真实组合根。

## 3. 回归结果（本轮实测）

**环境：** Windows x64；SDK `10.0.403`；Runtime `10.0.14`；`ArtifactsPath=F:\HIS.Portal-S5-R1-Lab\artifacts`；S3/S5 lab 均在 `F:\HIS.Portal-S5-R1-Lab`。S4 UI 套件与 S3 UI 套件分开调用（同进程串行启动两个真实 Avalonia 会话会使后启动的 `s3-ui` collection 清理失败；这是既有测试会话隔离问题，不是 S5 失败）。

| 套件 | Debug | Release | 本轮 TRX |
| --- | ---: | ---: | --- |
| Runtime 非 UI（含 19 个 S5 行为用例 + E2E 夹具导出） | 161/161 | 161/161 | `trx\debug\runtime-non-ui.trx`；`trx\release\runtime-non-ui.trx` |
| Runtime S3 真实 UI（HostTab） | 13/13 | 13/13 | `runtime-hosttab-ui.trx` |
| Runtime S4 真实 UI | 4/4 | 4/4 | `runtime-s4-ui.trx` |
| State | 98/98 | 98/98 | `state.trx` |
| Packaging | 182/182 | 182/182 | `packaging.trx` |
| Unit | 64/64 | 64/64 | `unit.trx` |
| S0 Tests | 23/23 | 23/23 | `s0-tests.trx` |
| **合计** | **545/545** | **545/545** | `trx\<config>\summary.json` |

- S4 基线 525（343 项 R3 实测 + 其余归档）仍保留；S5 新增 **20** 个测试（19 个 P2-070～072/真实 Host 集成 + 1 个 E2E 夹具导出），因此 525+20=545。
- Release 首次运行时既有 `S3_R2_LateStartSuccess_IsControlledStoppedBeforeUnload` 出现一次时序失败（`trx\release\runtime-non-ui.console.log` 中的首次输出）；单独重跑、整套 non-UI 重跑与最终完整 Release 回归均通过。最终 `trx\release\summary.json` 是重跑后的干净结果；同名 TRX 已被最终重跑覆盖，首次失败仅在本报告 §8 与本轮控制台历史中保留。**没有把失败隐藏为未发生。**
- 回归命令：`pwsh -File tests/acceptance/run-s5-regression.ps1 -LabRoot F:\HIS.Portal-S5-R1-Lab -Configuration Debug|Release`。

## 4. 真实 Windows E2E

**入口：** 真实 `HIS.Portal.Host.exe`（Debug，真实 Avalonia 窗口、真实 S4 gate/lease/boundary、真实 Runtime ALC、真实 S1 信任验证）+ `--nonproduction-lab --trust-dir … --policy-file … --enable-plugin-updates --s5-scenario …`。脚本：`tests/acceptance/run-s5-e2e.ps1`；场景由 `HostS5ScenarioRunner` 在窗口 `Opened` 后执行。

| 场景 | 结果 | 关键断言 |
| --- | --- | --- |
| `first-install` | ok | 首次 T10 gen1；T10a/P1–P5；真实页面 `Opened`；截图 |
| `update-v2` | ok | v1→v2，gen2；旧版 Retained/previousGood；真实页面 `Opened`；截图 |
| `session-wait` | ok | 无登录 T10 后 `AwaitingSession`；serviceReady=false/route=None；不 T10b |
| `session-resume` | ok | 登录后同事务恢复，gen 不变，Published/Started，真实 `Opened` |
| `busy-dirty` | ok | 脏页使停止门 Busy；更新失败；旧 v1 Committed/Published/Started 与页面保留 |
| `formal-fail` | ok | v2 正式启动失败 → T10b → T12 gen3 回 v1；T12a 发布；真实 `Opened` |
| `first-install-fail` | ok | 无旧版；gen2、committed=null、disabled=true、route=Failed；无路由 |
| `kill-after-t10` / `recover-after-t10` | ok | 真实进程在 T10 后 kill；重启 R1/R2/R3 完成 T10a，gen2 v2，真实 `Opened` |
| `kill-after-p4` / `recover-after-p4` | ok | 在 P4 后、P5 swap 前 kill；重启不继承 gate，冷启动 + 重新 P5，gen2 v2，真实 `Opened` |

- 原始路径：`F:\HIS.Portal-S5-R1-Lab\e2e\summary.json`、`e2e\results\*.json`、`e2e\logs\*`、`e2e\*.png`、`e2e\results\*.killed.txt`。
- `busy-dirty` 通过真实 HostTabManager 的页面/脏页占用触发停止门拒绝；不是 mock 通路。
- kill/restart 使用真实 `Stop-Process -Force` 与下一次真实 Host 进程；不是进程内异常冒充。
- E2E 使用显式非生产中性 PKI、签名中性包、非生产策略文件；未接生产信任库。

## 5. 门禁与 smoke

| 检查 | 结果 | 原始证据 |
| --- | --- | --- |
| G1 项目依赖 | PASS（assets=19，无重复/业务引用） | `gates\G1.json`、`gates\G1.log` |
| G2 程序集 | PASS（47 managed） | `gates\G2.json` |
| G3 业务类型 | PASS | `gates\G3.json` |
| G4 业务字符串 | PASS（121 files） | `gates\G4.json` |
| G5 发布包 | PASS（64 files，无 fixture/tests/业务 DLL） | `gates\G5.json` |
| DG-1 设计任务图 | PASS（43 tasks） | `gates\DG-1.json` |
| 负门禁 | G2/G3/G4/G5/DG-1 5/5 拒绝（`ForbiddenBusinessType`/`ForbiddenBusinessString`/`ForbiddenPublish`/`DuplicateTaskId`） | `F:\HIS.Portal-S5-R1-Lab\gate-negative\20261112-205139-acb9b4d1` |
| 构建强制 | G4 源码字符串、G5 发布隔离均预期失败 | `F:\HIS.Portal-S5-R1-Lab\build-enforcement-20261112-205145-e77695cd` |
| Windows smoke | 100 checks / **83 required, 0 failed required** | `F:\HIS.Portal-S5-R1-Lab\smoke2\self-test.json` |

G9/G14 S5 可验证不变量：
- Trial 上下文只有 `PluginId`/`Version`，无 Session/Navigation/Capability/Storage；Host 审计含 `TRIAL_ISOLATED_NO_FORMAL_PERMISSIONS`/`TRIAL_HEALTHY`（真实 Host 集成测试）。
- 无 `readiness.json` 旁路；`serviceReady`/`routePublication` 在快照事务内。
- 真实 SharedReader → ExclusiveWriter → SharedReader 交接：共享所有权期间独立 Writer 提交被 Busy 拒绝；释放后同一 CAS 成功；重获后旧候选 `IsCandidateCurrent=false`。
- T10/T12 代际+1、revision 每次写+1；所有 CAS 带完整期望值；旧回调/并发获胜者不被覆盖。
- `RolledBack + serviceReady=true + Published` 的路由/实例门由真实 Host 集成与 E2E 覆盖（D-CONF-12 编码路径，不冻结 ABI）。

## 6. 代码规模

| 范围 | 文件 | 行数 |
| --- | --- | ---: |
| P2-070 暂存/Trial | `UpdateFileStore.cs` 383；`TrialPluginLoader.cs` 179；`PluginTrialHost.cs` 280；`UpdatePorts.cs` 317 | 1,159 |
| P2-071 事务 | `PluginUpdater.cs` 1,360；`CommittedPackageMaterialProvider.cs` 622（含 S5 formal start） | 1,982 |
| P2-072 恢复 | `RecoveryRunner.cs` 256；`PluginUpdater` 恢复入口（约 330）；`StateStore.cs` 801（新增 index/quarantine） | 1,387 |
| P2-073 端口/组合根 | `HostUpdateHost.cs` 472；`HostS5Composition.cs` 293；`HostS5ScenarioRunner.cs` 312；Host 选项/壳接线约 120 | 1,197 |
| 测试/脚本 | `P2_070_072_UpdateTests.cs` 585；`S5_R3_HostIntegrationTests.cs` 215；`S5FakeHost.cs` 240；`S5TestSupport.cs` 92；`S5_E2E_FixtureExportTests.cs` 24；两个 acceptance 脚本 457 | 1,568 |

（行为代码约 5,725 行；含测试与脚本约 7,330 行。行数为 `Get-Content().Count`，含空行/注释，不等同有效逻辑行。）

## 7. 验收 ID 逐项映射（不盲报）

| ID | 本轮证据 | 状态 |
| --- | --- | --- |
| RT-005a–h | S4 既有导航准入测试保留通过；S5 `busy-dirty` E2E 证明真实页面占用阻止停止/T10；未新增 a–h 全时序单测 | 部分（S4 归档 + S5 组合验证） |
| RT-040 | `P2_072.First_install_prepared_without_marker_is_cleared_and_disabled` | 实测 |
| RT-041a | `Prepared_with_matching_marker_restores_old_without_generation_change`（含真实页面启动/发布；导航由 Host 集成/E2E 覆盖） | 实测（编码路径） |
| RT-041b | 未单独构造“原合法 RolledBack 的 marker” | **未实测** |
| RT-042 | 旧版失信改走 T12 有代码分支；未单独测试 | **未实测** |
| RT-043 | 预 T10 恢复后 P1–P5 在 RT-041a/`session-resume` 覆盖 | 实测 |
| RT-044 | `Prepared_marker_missing_with_committed_version_fails_closed` | 实测 |
| SEC-040 | `Trial_A_uses_restricted_context…`；真实 Host 审计 `TRIAL_ISOLATED…` | 实测 |
| UP-100 | `first-install`；`First_install_commits_T10…` | 实测 |
| UP-101 | `kill-after-t10`/`recover-after-t10`（T10 后终止） | 实测 |
| UP-102 | 未在“正式启动后、true 前”单点 kill | **未实测** |
| UP-103 | `kill-after-p4`/`recover-after-p4` 重启无当前实例后冷启动 | 实测（P4/Published 分支） |
| UP-104 | `Formal_start_failure_rolls_back_to_previous_good`、`formal-fail` | 实测 |
| UP-105 | 就绪持久化失败未单独注入 | **未实测** |
| UP-107 | `RollbackPending_continues_T12…`；E2E T10b → T12 | 实测 |
| UP-108 | `First_install_failure_with_no_previous_good_disables_the_plugin` | 实测 |
| UP-109 | `Concurrent_winner_during_trial_is_never_overwritten`；真实 ownership 测试 | 实测 |
| UP-110 | `session-wait` | 实测 |
| UP-111 | `session-resume` + 真实导航 | 实测 |
| UP-112 | `RecoveryRunner` per-plugin gate；未单独并发登录双事件测试 | 部分 |
| UP-113/116 | 重启/权限变化仅由 RecoveryRunner 设计覆盖；未单独测试 | **未实测** |
| UP-114 | `RecoverReadyAsync` 保留 Published + AwaitingSession；未单独 E2E | 部分 |
| UP-115 | S4 会话失效测试保留通过；S5 未新增注销竞态 | 部分 |
| UP-117 | `session-resume`（T12/预 T10 等登录路径共享） | 部分 |
| UP-120 | 未注入“P3 失败且 T10b CAS 也失败” | **未实测** |
| UP-121 | 未在 P1 后、P2 前 kill | **未实测** |
| UP-122 | `kill-after-p4`/`recover-after-p4` | 实测 |
| UP-123 | 未在 P5 后 kill | **未实测** |
| UP-124 | 未单独注入 P3 失败 + T10b 成功 | **未实测** |
| ST-056/057 | 并发获胜者/过期 CAS 由 S5 并发测试与 State 既有 CAS 测试覆盖；未逐条命名 | 部分 |
| ST-060/061 | `RecoveryRunner` R1/R2/R3 + 真实 Host 恢复（session/kill）无死锁 | 实测（组合路径） |
| S2 六切点 | State 98/98 保留；未新跑崩溃 harness 的六切点过滤 | 沿用 S4 基线 |

## 8. 失败与重试记录

1. E2E 首轮 `first-install`：S1 `PackageVerifier` 因 Host 未配置安装策略返回 `PolicyDenied`。修复：Host 组合根从显式非生产策略文件的安装规则构造 `PolicyBackedInstallPolicy`，仍无放行默认值。
2. E2E `session-wait`：Updater 只检查启动前会话；Host 正式启动返回 `AwaitingSession` 被误当失败并 T10b。修复：将 `FormalStartResult.AwaitingSession` 作为持久化 `AwaitingSession`，不 T10b。
3. E2E `busy-dirty`：场景在 RecoverFirst 之前导航，导致无运行实例；修复执行顺序后，真实脏页使停止门 Busy，旧版恢复。
4. E2E `formal-fail`：T12 后 `transaction=RolledBack` 被普通 material provider 的 `Committed` 限制拒绝，导致页面打开失败；按 D-CONF-12 允许 `RolledBack`，路由仍需 `serviceReady=true`+`Published`+实例 Ready。
5. T10 后正式启动曾使用提交前本地快照 hash，导致 `StaleSnapshot`；改为使用 CAS 返回的 `Next` 快照及 P4 的 `SnapshotHash`。
6. Release `S3_R2_LateStartSuccess…` 一次时序失败；单独重跑与整套 non-UI 重跑通过，保留说明，不隐藏。
7. 并发赢家保护补强：T10b/T12 读取到的快照若已属于另一事务，Rollback 只停止/释放自己的实例，不再写 T10b/T12；新增 `Concurrent_winner_after_T10_is_not_rolled_back_by_T12`。\n8. 同进程连续启动 S3/S4 两个真实 Avalonia UI session 会使后启动 collection 清理失败；本轮把两类 UI 套件分开调用，与 S4 证据口径一致。

## 9. 复现命令

```powershell
$lab = 'F:\HIS.Portal-S5-R1-Lab'
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'

# 回归（Debug/Release，TRX 原始文件）
pwsh -NoProfile -File tests/acceptance/run-s5-regression.ps1 -LabRoot $lab -Configuration Debug
pwsh -NoProfile -File tests/acceptance/run-s5-regression.ps1 -LabRoot $lab -Configuration Release

# 真实 Windows E2E（构建 + 导出签名中性包 + 场景 + kill/restart）
pwsh -NoProfile -File tests/acceptance/run-s5-e2e.ps1 -LabRoot $lab -Configuration Debug

# 门禁
pwsh -NoProfile -File tools/gates/run-gates.ps1 -Root (Get-Location).Path -LabRoot $lab -Publish "$lab\publish\host"
pwsh -NoProfile -File tools/gates/test-gates-negative.ps1 -Root (Get-Location).Path -LabRoot $lab -Publish "$lab\publish\host"
pwsh -NoProfile -File tools/gates/test-build-enforcement.ps1 -Root (Get-Location).Path -LabRoot $lab

# Windows smoke
& "$lab\artifacts\bin\HIS.Portal.Host\debug\HIS.Portal.Host.exe" --self-test "$lab\smoke2\self-test.json" --store-root "$lab\smoke2\store" --diagnostics-dir "$lab\smoke2\diag"
```

## 10. 证据边界

- 本轮验证的是**进程终止恢复**（真实 kill）与显式故障注入，不是 OS I/O 故障，更不是真实断电；通过不等于断电验收。
- Windows smoke 的 83 项必需检查沿用 S0/S4 壳层检查，S5 新增能力由 19 个 S5 行为测试与 15 次真实 E2E 进程覆盖，两者不互相替代。
- Trial ALC 的 `Unload()` 仍只是发起回收；本轮正式实例始终使用独立新 ALC，未回收的 Trial ALC 只作为诊断，不作为复用/提升。
- 生产 PKI/撤销服务、ACL、站点策略签名、D10 离线策略、格式冻结（FG-3）、Trial ABI 冻结（FG-5）均未在本轮关闭。
