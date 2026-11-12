# S4 R2 执行证据

> 状态：**最终**（2026-11-12）。所有结果均为本轮新跑，未复用 R1 数字；R1 证据/日志/截图保持原样。
> 基线：S3/FG-2 验收 `23fb512c6f69e7bf8a59c3e56d1d18502d28ea59`；范围仍为 P2-060～P2-063，不含 S5/生产 SSO/PKI/ACL/离线策略/断电。
> R1 证据（`docs/verification/S4-EXECUTION-EVIDENCE.md`、`S4-SOURCE-MANIFEST.sha256`、R1 日志/截图）**未改动**。本文件与 R2 指纹为新增。

## 1. 实验与隔离

| 项目 | 路径 |
| --- | --- |
| R2 工作根 | `F:\HIS.Portal-S4-R2-Lab` |
| 构建产物 | `F:\HIS.Portal-S4-R2-Lab\artifacts` |
| 中性夹具 | `F:\HIS.Portal-S4-R2-Lab\fixtures-artifacts` |
| TEMP/TMP | `F:\HIS.Portal-S4-R2-Lab\temp` |
| 用例 | `F:\HIS.Portal-S4-R2-Lab\cases\*`（由 `HIS_PORTAL_S3_LAB` 指定） |
| 结果/TRX | `F:\HIS.Portal-S4-R2-Lab\results\*` |

R1 的 `F:\HIS.Portal-S4-Lab` 目录保持原样，不覆盖。所有命令均使用仓外 `ArtifactsPath`，避免污染仓内 `artifacts/ci-r1`。

## 2. R2 已落地改动（与 R1-01～09 对应）

### 2.1 State 层权威所有权（R1-01 / R2-1）

- 新增 `src/HIS.Portal.State/StoreCoordination.cs`：`store.coordination.lock`，`SharedReader`（`FileAccess.Read` + `FileShare.Read`）与 `ExclusiveWriter`（`ReadWrite` + `FileShare.None`），带超时/`StateBusyException`。
- `StateStoreOptions.RequireCoordination = true`、`CoordinationTimeout = 5s`。
- `StateStore.BootstrapPlugin/Commit/Tombstone` 在进入事务（`GlobalCommitGate`/`store.lock`）之前取得写协调；不可用即 Busy，不做事务。
- `StateStore.AcquireSharedOwnership(TimeSpan)` 为宿主只读所有权。
- `AuthorityStateReader.StoreAuthorityLease` 改为持有共享协调句柄；`Proven` 同时要求规范根一致、共享模式、句柄仍持有；`ReadAsync` 未证明时返回 `AUTHORITY_UNPROVEN`；`Invalidate`/`IsCandidateCurrent` 与所有权失效联动。
- `HostSecurityComposition.DisposeAsync` 先 `Authority.Invalidate()`，再释放共享所有权。
- 新增 State 测试 `tests/HIS.Portal.Tests.State/S4_R2_CoordinationTests.cs`：
  - `S4_R2_SharedOwnership_BlocksTheWriterTransaction_AndReleaseRestoresIt`（宿主共享期间跨进程 `TestDriver commit` 退出码 3 `STATE_BUSY`；释放后真实提交成功）。
  - `S4_R2_WriterTransaction_BlocksSharedOwnership`。
- Runtime 测试 `S4_R2_ClosureTests.R2_StateLayer_SharedHostOwnership_BlocksARealWriterTransaction`：宿主持有共享所有权时真实 `StateStore.BootstrapPlugin` 抛 `StateBusyException`，释放后成功。
- `P2_063_StoreAuthority_...` 更新为新契约：共享读可并存；写者被拒绝；不同根组合 `AUTHORITY_ROOT_MISMATCH`；释放后 `AUTHORITY_UNPROVEN`。

已知边界：非协作写者仍需要 S8 ACL；本层只保证本进程/本 SDK 的所有权威写路径先取同一协调句柄。

### 2.2 已有标签/入口与跨插件（R1-02 / R2-2）

- `HostNavigationService.OpenAsync`：**先取准入租约**，再查已存在标签；已存在标签重开/选中也必须重新过 `RouteGate` 并进入 `RouteCommitBoundary`，不再直接 `ActivateAsync`。
- 跨插件 broker 把可信来源实例传入 `RouteGateRequest`；候选记录 `IsCrossPlugin/SourceInstance/PolicyRevision`；提交边界在最终使用时复核来源实例（插件/版本/ALC/代）与策略修订，失败返回 `SOURCE_INSTANCE_STALE`/`POLICY_CHANGED`。
- 关闭失败路径：临时页/视图/hold 由 `finally` 统一回收；竞争失败（`TAB_ALREADY_OPEN`）清理临时页后激活真正胜者；激活异常/取消在返回前撤回已提交页面。
- CorrelationId 改为宿主 `Guid`，不再拼接 entry/PageKey。

### 2.3 同步提交边界（R1-03 / R2-3）

- `HostTabManager` 结构状态新增 `_sync` 短锁；`RegisterOpen` 只取短锁并返回真实 `Opened/Activated/Busy`，不再等待 `_gate`（异步关闭流程的信号量）。新增测试证明关闭提示挂起时 `RegisterOpen` 不被阻塞。
- `RouteCommitBoundary.TryCommit` 改为 `Func<RouteRegistrationResult>`，提交结果包含 `Registered/AlreadyOpen/Busy`；调用方按结果清理或激活。
- 激活异常/取消后 `committed=false`，`finally` 走 `RollbackOpenAsync` 移除页面、视图、hold；新增 `RollbackOpen_...` 测试。
- 普通打开/关闭/退出/封存仍在 UI 线程；后台停止读占用快照而非 Host 集合。

### 2.4 审计与权限（R1-04 / R2-4）

- `PluginSecurityService`：审计主体改为**决策时快照**（session id/epoch/principal），不再在完成时读 `Current`。
- 强制审计写入后再次校验：会话绑定仍有效（否则 `STALE_BINDING`）、策略修订未变（否则 `POLICY_CHANGED`）。
- `AuditHash.OpaqueResource` 对任何资源标识都哈希（`resource:sha256:...`）；`SafeCorrelation` 只接受 16–64 位十六进制，否则哈希；`SafeField` 处理审批人等结构化字段。
- 新增测试：敏感 correlation 不泄漏、资源始终哈希、审计期间切换身份被拒且记录旧主体、审计期间策略变更被拒。

### 2.5 会话（R1-05 / R2-5）

- `SessionPrincipal.IdentityFingerprint`（subject/org/department/job titles）；`PluginPageHold.OwnerIdentityFingerprint`；`PluginHostPageAdapter.MatchesIdentity`。
- `OnSessionReauthenticated` 只对同一完整稳定身份重绑/解封；不同身份保持封存（新增 job title 变化测试）。
- Shell 会话事件按 epoch 防陈旧：过期/冻结事件不得覆盖新会话；恢复前逐页 `ReauthorizeAsync`（重新过门+提交边界），未授权页保持封存。
- `UpdateClock` 每 15 秒主动 `Evaluate()`，空闲过期无需等待导航；注入时钟测试。
- 退出协调器纳入封存草稿；封存/过期草稿的显式放弃必须先写强制审计，失败保留草稿并取消退出（新增测试）。
- 新增 `HostSessionSwitchService`：真实活动切换先收集 Save/Discard/Cancel，取消/保存失败不改变身份，全部干净后才 `Seal()` + `Begin(next)`；新增三态测试。

### 2.6 停止/租约（R1-06/07/08/09 / R2-6）

- `PluginLeaseService` 重写：占用按**实例代**分桶；`RegisterInstance` 不清旧代计数、不伪造 drain；迟到释放只减旧代；`BeginNavigation` 绑定代。
- 重复 `workId` 抛 `LeaseConflictException`；资源释放必须提供真实确认委托，失败/异常保留租约与诊断。
- `TryBeginStopAsync` 全路径 `finally` 归还操作租约与本操作关闭原因；取消/异常不产生永久 `Stopping`。
- 关闭原因按 owner 记录；仅唯一 owner 且 `stillValid()` 时可重开。
- `PluginStopCoordinator` 失败/取消/未真正停止时对同一实例 `TryRestoreReady`；`PluginRuntime.RequireCoordinatedStop` 在 S4 组合下拒绝直接 S3 停止入口。
- 占用探针读取 `HostTabManager.GetOccupancy` 快照（UI 线程维护），后台不枚举 Host 集合。

### 2.7 验证修正

- R1 指纹实际为 **23 modified / 27 new**（R1 文档中的 22/27 为误记）。
- 历史负例总数核实为 **19**（5 主负例 + 6 G1 + 6 metadata + 2 build），R1 文档的 18 是 grep 截断漏计。

## 3. 最终结果（2026-11-12，全部本轮新跑）

环境：Windows 11 10.0.22621 x64；.NET SDK 10.0.403；PowerShell 7；F: 约 25 GiB 可用；所有构建/测试/发布/TEMP/日志均在 `F:\HIS.Portal-S4-R2-Lab`，未清理仓内 `artifacts/`。

| 层 | 配置 | 命令 | 退出码 | 结果 / 证据 |
| --- | --- | --- | --- | --- |
| Runtime 非 UI（S3+S4） | Debug | `dotnet test tests/HIS.Portal.Tests.Runtime -c Debug --filter "FullyQualifiedName!~P2_060_063_UiTests"` | 0 | **148/148** `results\debug-runtime-nonui\runtime-nonui-debug.trx` |
| Runtime UI（S4） | Debug | 同上，`--filter "~P2_060_063_UiTests"` | 0 | **3/3** `results\debug-runtime-ui\runtime-ui-debug.trx` |
| Runtime 非 UI | Release | 同上 | 0 | **148/148** `results\release-runtime-nonui\runtime-nonui-release.trx` |
| Runtime UI | Release | 同上 | 0 | **3/3** `results\release-runtime-ui\runtime-ui-release.trx` |
| S0 baseline | Debug / Release | `tests/HIS.Portal.Tests` | 0 / 0 | **23/23、23/23** `results\debug-HIS.Portal.Tests`、`release-HIS.Portal.Tests` |
| Unit | Debug / Release | `tests/HIS.Portal.Tests.Unit` | 0 / 0 | **64/64、64/64** |
| S1 Packaging（49 向量） | Debug / Release | `tests/HIS.Portal.Tests.Packaging` | 0 / 0 | **182/182、182/182** |
| S2 State（含 R2 协调） | Debug / Release | `tests/HIS.Portal.Tests.State` | 0 / 0 | **98/98、98/98** |
| S2 六个切点 | Debug / Release | `--filter "FullyQualifiedName~P2_044_CrashHarnessTests"` | 0 / 0 | **9/9、9/9**（含 6 切点）`results\s2-cutpoints-*` |
| S3 R1–R4 | Debug / Release | `--filter "~S3R1RegressionTests|~S3R2RegressionTests|~S3R3RegressionTests|~S3R4RegressionTests"` | 0 / 0 | **32/32、32/32** `results\s3-regression-*` |
| 合计 | 每配置 | 上表非 UI 5 层 + Runtime UI | 0 | **518/518、518/518** |
| 发布 | Release win-x64 | `dotnet publish src/HIS.Portal.Host -c Release -r win-x64 -p:ArtifactsPath=...` | 0 | **64 个文件** `publish\host`；G1–G5 PASS |
| 83 必需 Windows smoke | 发布版真实窗口 | `HIS.Portal.Host.exe --no-plugins --store-root ... --diagnostics-dir ... --self-test ...` | 0 | **100 checks / 83 required / 83 passed / 0 failed**；15 截图；`smoke\debug\self-test.json` |
| 正门禁 | — | `tools\gates\run-gates.ps1 -Root ... -LabRoot ... -Publish ...` | 0 | G1、G2、G3、G4、G5、DG-1 全部 PASS `gates\*.json` |
| 负门禁（实际执行） | — | 4 个脚本 | 0 | **19/19 拒绝**：主 5（G2/G3/G4/G5/DG-1）+ G1 6 + metadata 6 + build 2 |

负例数量说明：`test-g1-assets.ps1` 实际含 **6** 个 `Invoke-G1`（`forbidden-project-reference`、`duplicate-assets`、`stale-project-path`、`transitive-forbidden-package`、`gate-edge-non-host`、`gate-edge-bad-metadata`），本轮日志目录 `g1-assets-20261112-082256-98dde288` 下 6 个日志均被拒绝。因此 R1 文档的 18 是命令输出被 `Select-Object -Last 8` 截断导致漏计；历史 19 得到解释并实际达成。

### 3.1 R2 定向闭环（新增测试）

| 项 | 测试 | 结果 |
| --- | --- | --- |
| State 共享所有权阻挡真实预留/提交 | `S4_R2_CoordinationTests` 2 个 + `R2_StateLayer_SharedHostOwnership_BlocksARealWriterTransaction` | 通过 |
| 不同根/失去所有权 | `P2_063_StoreAuthority_...`（共享可并存、写者拒绝、`AUTHORITY_ROOT_MISMATCH`、`AUTHORITY_UNPROVEN`） | 通过 |
| 跨插件来源最终复核 | `R2_CommitBoundary_RejectsAStaleCrossPluginSource_AndStillCommitsNormalRoutes` | 通过 |
| 策略在决策后重载 | `R2_CommitBoundary_RejectsAPolicyReloadThatHappenedAfterTheDecision` | 通过 |
| 同步提交不阻塞 | `R2_RegisterOpen_DoesNotBlockWhileAClosePromptHoldsTheAsyncFlow` | 通过 |
| 激活失败/回滚 | `R2_RollbackOpen_WithdrawsTheProvisionalPageAndReleasesItOnce` | 通过 |
| 审计主体/不透明/不泄漏 | `R2_Audit_CorrelationAndResourceAreAlwaysOpaque_AndSubjectIsTheDecisionSnapshot` | 通过 |
| 审计等待期间策略变化 | `R2_Audit_PolicyChangeDuringTheMandatoryWrite_DeniesTheAllow` | 通过 |
| 重复 workId/资源确认 | `R2_Lease_DuplicateWorkIsRejected_AndResourceReleaseNeedsConfirmation` | 通过 |
| 取消停止归还所有权 | `R2_Lease_CancelledStopReturnsOwnershipAndOnlyItsOwnCloseReason` | 通过 |
| 完整身份变化不解封 | `R2_Session_JobTitleChange_DoesNotUnsealOrRebindThePage` | 通过 |
| 注入时钟空闲过期 | `R2_Session_IdleExpiry_IsProactiveWithTheInjectedClock` | 通过 |
| 封存草稿强制审计退出 | `R2_Exit_SealedDraftRequiresMandatoryAudit_AndKeepsTheDraftWhenItFails` | 通过 |
| 活动身份切换 Save/Cancel/Fail | `R2_ActiveIdentitySwitch_HandlesSaveDiscardCancelBeforeSealing` | 通过 |

全部 13 个 R2 闭环测试：`results\closure9\closure9.trx`（13/13）。

### 3.2 真实 Avalonia 与审计样例

- Debug：`cases-debug\evidence\{p2-051-plugin-tab,p2-060-session-mask,p2-060-sealed-other-identity}.png`
  - `p2-051-plugin-tab.png` 57094 B `3bc96445…8cfde9dd`
  - `p2-060-session-mask.png` 61342 B `8f08930a…de9762cd`
  - `p2-060-sealed-other-identity.png` 110082 B `da2a1e7d…a969092`
- Release：同名 3 张（61030–109926 B），SHA256 见 `S4-R2-SOURCE-MANIFEST` 之外的目录清单。
- 真实窗口截图显示：S0 顶部导航/菜单组织/状态栏/标签/PageHost 结构保持不变，会话冻结时遮罩覆盖受保护内容。
- 审计 JSONL 样例：`F:\HIS.Portal-S4-R2-Lab\evidence-s4-r2\audit-sample.jsonl` 530 B，SHA256 `16a340d0…f4891d1`；来自真实 `JsonlAuditSink` 写入，非手工构造。

### 3.3 最后失败（保留、已修复、未作为通过）

1. `R2_Exit_SealedDraftRequiresMandatoryAudit_AndKeepsTheDraftWhenItFails`：首次失败 `Expected True / Actual False`——封存草稿在释放前仍为 dirty，最终一致性检查把已审计放弃页误判为残留脏页。修复：`HostExitCoordinator` 最终 dirty 检查豁免 `abandoned` 集合，已审计放弃页仍走显式释放。
2. `R2_Audit_PolicyChangeDuringTheMandatoryWrite_DeniesTheAllow`：首次失败 `Expected False / Actual True`——测试钩子递增了 `harness.Security` 的修订，而被测实例是另一个 `PluginSecurityService`。修复：钩子改为递增被测实例。
3. `P2_062_LateReleaseOfAnOldGeneration_DoesNotAffectTheNewInstance`：R2 语义下旧代资源在释放前必须继续计入总数，测试期望 0 与实际 1/2 不符。修复：断言改为“按代 + 总数分层”，并在旧代释放后验证旧代清零、新代不受影响。

上述失败均在最终 Debug/Release 全量前修复并通过；未把修复前结果计入最终矩阵。

## 4. 源码指纹

- 新清单：`docs/verification/S4-R2-SOURCE-MANIFEST.sha256`（**58 个文件 = 27 modified + 31 new**）。
- 清单自身 SHA256：`2e21624c8efda0bf03fa4115c8da494f3a573822f00572c7273f3965bb543563`。
- R1 清单 `S4-SOURCE-MANIFEST.sha256`（50 文件，R1 文档误写 22/27，实际 23/27）与 R1 证据/日志/截图均未改动。
- 新范围文件示例：`src/HIS.Portal.State/StoreCoordination.cs`、`src/HIS.Portal.Host/Sessions/HostSessionSwitchService.cs`、`src/HIS.Portal.Runtime/Leases/PluginLeaseService.cs`、`src/HIS.Portal.Runtime/Routing/RouteCommitBoundary.cs`、`tests/HIS.Portal.Tests.Runtime/S4_R2_ClosureTests.cs`、`tests/HIS.Portal.Tests.State/S4_R2_CoordinationTests.cs`。

## 5. 设计边界与未覆盖（交付说明，不夸大为通过）

1. **插件菜单/搜索目录未接线**：S4 生产组合没有插件目录/菜单注册来源，实际入口统一为 `HostShellWindow.NavigateAsync`（Menu/Search/TabSelection/PluginRequest/Restore/DeepLink/LegacyBridge）。S4 UI 测试从真实 `NavigateAsync(Menu)` 进入并验证门禁、遮罩、封存、恢复；未组合 S4 的窗口返回 `S4_NOT_COMPOSED`。未添加生产开关或伪造菜单。
2. **身份切换 UI 未挂按钮**：`HostSessionSwitchService` 是真实活动切换服务并已用可控 Host 流程测试 Save/Discard/Cancel/失败；S0 顶部导航不新增身份切换按钮，留待 S5 身份 UI。
3. **非协作写者**：State 协调只约束本 SDK 的 `StateStore` 写路径；外部进程绕过 SDK 的写入仍需 S8 ACL/文件系统隔离。
4. **S5/生产项**：真实 SSO、站点签名/PKI、ACL、离线策略、断电验证、T10/T10a/T10b/T12 均未触碰。
5. 测试专用 `StoreAuthorityLease.ForOwnershipTest` 通过 `InternalsVisibleTo` 仅对测试程序集开放，不改变生产构造函数行为。

## 6. 复审入口

- 源码：本工作树（未提交、未推送），基线 `23fb512`；R1 历史文件未覆盖。
- 先看：`src/HIS.Portal.State/StoreCoordination.cs`、`StateStore.cs`、`src/HIS.Portal.Runtime/Routing/AuthorityStateReader.cs`、`RouteCommitBoundary.cs`、`RouteGate.cs`、`src/HIS.Portal.Runtime/Leases/PluginLeaseService.cs`、`PluginStopCoordinator.cs`、`src/HIS.Portal.Host/Routing/HostNavigationService.cs`、`Navigation/HostTabManager.cs`、`Navigation/HostExitCoordinator.cs`、`Sessions/HostSessionSwitchService.cs`、`Plugins/PluginHostPageAdapter.cs`、`Shell/HostShellWindow.axaml.cs`。
- 测试入口：`tests/HIS.Portal.Tests.Runtime/S4_R2_ClosureTests.cs`、`tests/HIS.Portal.Tests.State/S4_R2_CoordinationTests.cs`、既有 `P2_060/061/062/063`。
- 最后一次失败记录：见第 3.3 节保留的已修复失败，最终 518/518 全绿。
