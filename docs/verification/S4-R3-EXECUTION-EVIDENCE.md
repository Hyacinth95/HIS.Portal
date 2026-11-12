# S4 R3 执行证据

> 状态：**最终（2026-11-12）**。本轮所有“新跑”均基于最终源码（最后一次源码改动后重新构建），未把修复前或 R2 结果冒充为本轮结果；R1/R2 的源码、证据、日志、截图未覆盖。
> 基线：S3/FG-2 `23fb512c6f69e7bf8a59c3e56d1d18502d28ea59`；范围仅 R3-01/02/03 与相应会话/策略失效验证，不含 S5、生产 SSO/PKI/ACL/离线/断电。
> R3 新实验目录：`F:\HIS.Portal-S4-R3-Lab`（构建、TEMP、TMP、NuGet、发布、日志均在此；C: 空间不足时未使用 C 盘临时目录）。

## 1. 三项阻断：实际调用链与源码行

### R3-01 State 写协调强制

- 删除公开开关：`StateStoreOptions` 不再有 `RequireCoordination`；`StateStore.cs:47` `AcquireWriterCoordination()` 无条件取得 `StoreCoordinationMode.ExclusiveWriter`。
- 三个权威写入口都在完整 S2 事务（`GlobalCommitGate`/`store.lock`）之前取协调：
  - `StateStore.BootstrapPlugin` `StateStore.cs:68`
  - `StateStore.Commit` `StateStore.cs:211`
  - `StateStore.TombstonePlugin` `StateStore.cs:397`
- 释放与最终提交串行：`HostSecurityComposition.DisposeAsync` `HostSecurityComposition.cs:181` → `RouteCommitBoundary.InvalidateForDispose` `RouteCommitBoundary.cs:181` 在提交边界同一 `_sync` 内执行 `_authority.Invalidate()` 并**在同一临界区释放共享协调句柄**（`InvalidateForDispose(Action releaseOwnership)`），之后不再有任何可提交窗口。
- 最终提交拒绝失效/错根：`RouteCommitBoundary.TryCommit` `RouteCommitBoundary.cs:95`，`_authority.Proven` 检查在 `:102`；`AuthorityStateReader` 的 `Proven` 同时要求规范根、共享模式、句柄仍持有（`AuthorityStateReader.cs` `StoreAuthorityLease`），错根返回 `AUTHORITY_ROOT_MISMATCH`、释放/失效返回 `AUTHORITY_UNPROVEN`。
- 测试：`tests/HIS.Portal.Tests.State/S4_R2_CoordinationTests.cs`（2 个，跨进程真实 `TestDriver commit` Busy）；`S4_R3_ClosureTests.R3_State_HasNoCoordinationOptOut_AndDisposedAuthorityDeniesLaterCommits`；`P2_063_StoreAuthority_ExcludesWritersRejectsOtherRootsAndUnprovenStores`。

### R3-02 真实标签激活与统一线性化

- API：`HostShellWindow.ActivatePageAsync` `HostShellWindow.axaml.cs:440` → `HostNavigationService.ActivateAsync` `HostNavigationService.cs:298` → 准入租约/`RouteGate.CheckAsync`/`RouteCommitBoundary.TryCommit` `:333` → `HostTabManager.ActivateAfterOpenAsync`；拒绝时 `DeactivateAsync`（`:315/:329/:337/:346`）。
- 鼠标/选中：`HostShellWindow.OnTabSelectionChanged` `:758` → `ActivatePageAsync`；键盘：`ActivateByIndexAsync` `:1022` → `ActivatePageAsync`；关闭回退：`HostTabManager.TryCloseAsync` `HostTabManager.cs:704` 记录 fallback，`_gate.Release()` 后 `:716` `ActivateFallbackOutsideGateAsync` → `FallbackActivator`（`:174`）→ 外壳 `:151` 注入的 `HostNavigationService.ActivateAsync(TabSelection)`。不在持 tab gate 时重入导航，不在同步提交内 await/执行插件代码。
- 平台页保持 S0：`ActivatePageAsync` 对 `host/*` 走 `_tabs.ActivateAsync`，`SelectTab`/`CycleTabsForTest` 仅驱动同一真实处理链。
- 统一内存事务：`RuntimeSessionManager.LinearizationRoot` `RuntimeSessionManager.cs:26` 就是会话状态锁；`RouteCommitBoundary` 使用它（`HostSecurityComposition.cs:149` 与默认值），`PluginLeaseService` 的关闭闸门也使用同一对象（`HostSecurityComposition.cs:143`，`PluginLeaseService.cs:258/709`）。会话迁移、关闭闸门、最终提交因此按同一内存事务排序，双方获胜顺序可区分。
- 权限决定绑定“实际已验证策略版本”：`PluginSecurityService` 的 `Evaluation.PolicyRevision` 由 `LoadPolicyAsync`/`decisionRevision` 固定（`:159`），`SecurityDecision`/candidate 使用它；提交边界比较当前 `PolicyRevision`，变化即 `POLICY_CHANGED`。`InvalidatePolicyForTest` 仅保留为测试模拟并发重载，不作为 Host 生产路径。
- 测试：`S4_R3_ClosureTests.R3_Activation_DeniedGate_DeactivatesThePage_AndAllowActivatesIt`、`R3_CloseFallback_GoesThroughTheHostActivatorOutsideTheTabGate`、`P2_060_063_UiTests.S4_R3_UI_AllActivationEntries_ReauthorizeAndLeaveNoProtectedView`（真实窗口 API/鼠标选中/键盘循环/关闭回退四入口；权限撤回后无受限插件视图活跃；重开闸门合法激活）。

### R3-03 实际自动停用

- `PluginRuntime` 自动停用 worker：`PluginRuntime.cs:1583` 起；S4 组合下 `AutoStopRequiresCoordinator` 为真，未配置 gate 时记录 `auto-stop-uncoordinated` 并保持实例服务（失败关闭），不再直调 `StopAndUnloadSlotAsync`。
- 组合接线：`HostSecurityComposition.AttachRuntime` `HostSecurityComposition.cs:93-96` 设置 `RequireCoordinatedStop/AutoStopRequiresCoordinator/GateClosedProbe/AutoStopGate`；`AutoStopViaCoordinatorAsync` `:104` 调 `PluginStopCoordinator.StopHeldInstanceAsync`。
- 避免 `slot.Transition` 递归：`PluginStopCoordinator.StopHeldInstanceAsync` `PluginStopCoordinator.cs:45` → `StopCoreAsync` `:51` → `PluginRuntime.StopAndUnloadHeldAsync` `PluginRuntime.cs:881`（不再等待 transition），整个操作租约持到停止/清理完成。S3 非 S4 路径 `AutoStopRequiresCoordinator=false` 保持原语义。
- 测试：`S4_R3_ClosureTests.R3_AutoStop_RequiresCoordinator_AndStopsOnlyAfterWorkIsReleased`（持 work 时最后一页释放后仍 Started/未卸载；释放 work 后由共享门停止）、`R3_AutoStop_WithoutCoordinator_FailsClosed`。
- 能力异步审计后旧实例/关闸不可继续：`RuntimeCapabilityPort` 由 `PluginRuntime.cs:419` 带 `GateClosedProbe` 创建；`CapabilityProxy.InvokeAsync` 在强制审计 await 后再次检查 disposed/`IsCurrentInstance`/关闭闸门（`CapabilityProxy.cs:90-94`，`GATE_CLOSED`）。测试 `R3_CapabilityPort_RechecksGateAfterTheAuditAwait`。

## 2. 最终结果

构建：Debug/Release 全解决方案 exit 0；Release win-x64 发布 exit 0，`publish\host` **64 文件**。以下所有“新跑”均在最终源码的最后一次构建之后执行。

| 层 | 配置 | 结果 | 退出码 | TRX / 证据 |
| --- | --- | --- | --- | --- |
| Runtime 非 UI（S3+S4） | Debug | **154/154** | 0 | `results\runtime-debug-final3\runtime-debug-final3.trx` |
| Runtime UI（S4） | Debug | **4/4** | 0 | `results\ui-final3\ui-final3.trx` |
| Runtime 非 UI | Release | **154/154** | 0 | `results\runtime-release-final3\runtime-release-final3.trx` |
| Runtime UI | Release | **4/4** | 0 | `results\ui-release-final3\ui-release-final3.trx` |
| S4 R3 闭环 | Debug | **6/6** | 0 | `results\r3-closure-final2\r3-closure-final2.trx` |
| S2 State（含 R2 协调） | Debug / Release | **98/98、98/98** | 0 / 0 | `results\state-debug`、`results\state-release` |
| S2 六切点 | Debug / Release | **9/9、9/9** | 0 / 0 | `results\cutpoints-debug`、`cutpoints-release` |
| S3 R1–R4 | Debug | **32/32（复跑）** | 0 | `results\s3-debug2\s3-debug2.trx` |
| S3 R1–R4 | Release | **32/32** | 0 | `results\s3-release\s3-release.trx` |
| S0 baseline | Debug / Release | **23/23、23/23** | 0 / 0 | `results\s0-Debug-final`、`s0-Release-final` |
| Unit | Debug / Release | **64/64、64/64（Codex 补跑 R3）** | 0 / 0 | `results\codex-unit-r3-debug\codex-unit-r3-debug.trx`、`results\codex-unit-r3-release\codex-unit-r3-release.trx` |
| Packaging（49 向量） | Debug / Release | **182/182、182/182（复用 R2）** | 0 / 0 | R2 同名 TRX |
| 83 必需 smoke | Release 发布版 | **100 checks / 83 required / 83 passed / 0 failed**，15 截图 | 0 | `F:\HIS.Portal-S4-R3-Lab\smoke-final\self-test.json` |
| 正门禁 | — | G1–G5、DG-1 全部 PASS | 0 | `F:\HIS.Portal-S4-R3-Lab\gates\*.json` |
| 负门禁 | — | **19/19 拒绝**（主 5 + G1 6 + metadata 6 + build 2） | 0 | `gate-negative\20261112-110950-*`（主 5）、`g1-assets-20261112-110950-4ee7f2da`（6 日志）、`metadata-negative-20261112-110956-00bd6b33`、`build-enforcement-20261112-111004-5330146f` |

最终源码的完整 Runtime 154/154 两配置已包含全部 S3 用例。上表 S3 显式过滤 TRX 来自同源较早一次，边界释放改动只涉及 S4 组合。Unit 项目实际引用了 R3 修改过的 Host、Runtime 和 State，原先采用 R2 结果的依据有误。Codex 使用 R3 最终构建产物，以 `dotnet test -c Debug/Release --no-build --no-restore` 分别补跑并保留独立 TRX。Packaging 的项目引用包括 SDK、SDK.Packaging、UI.Avalonia、Packaging 和 PackageTool，这些输入在 R3 没有改动，沿用 R2 两配置的 TRX。

### 2.1 一次真实失败（保留、已修复、未计为通过）

- 首轮 Debug Runtime 154 中出现 11 个 S3 UI 失败，根因是 `HostTabManager` 在关闭活动页后只把 `_active` 置空、未 `RaiseActiveChanged`，外壳 `PageHost` 未清空旧控件 → 插件 ALC 无法回收，报 `UnloadPending`，后续“not running”。修复：`HostTabManager.cs:696` 置空后立即 `RaiseActiveChanged()`；重跑 S3 类 13/13、Debug Runtime 154/154。
- 一次 Debug S3 R1–R4 过滤运行 30/32（`S3_R3_TransitionWaiter` 取消、`S3_R2_LateStart` 超时），均为负载下时序抖动；立即复跑 **32/32**，Release 32/32，完整 Debug Runtime 154/154；未把 30/32 记为通过。

## 3. 真实 Avalonia 与产物

- 真实窗口（最终源码，Debug）：`cases-final-r3-ui\evidence\p2-060-session-mask.png` 61252 B `4464d72d…eb4395d`；`p2-060-sealed-other-identity.png` 109988 B `10bf4b77…aa55a48`。
- 截图显示 S0 顶部导航/菜单组织/状态栏/标签/PageHost 结构保持；会话冻结遮罩覆盖受保护内容；R3 UI 测试同时验证权限撤回后四入口均不留下活跃插件视图。
- 发布：`F:\HIS.Portal-S4-R3-Lab\publish\host`（最终源码重新发布），64 文件，G5 PASS；smoke 15 张截图在 `F:\HIS.Portal-S4-R3-Lab\smoke-final`。
- 审计样例沿用 R2 `F:\HIS.Portal-S4-R2-Lab\evidence-s4-r2\audit-sample.jsonl`（本轮未改审计格式）。

## 4. 源码指纹

- `docs/verification/S4-R3-SOURCE-MANIFEST.sha256`：**59 文件**（27 modified + 32 new；R3 新增 `tests/HIS.Portal.Tests.Runtime/S4_R3_ClosureTests.cs`，其余为 R2 已列文件的本轮修订）。
- 清单自身 SHA256：`f949e5710d6dfe956f9bada23c5753001c2a5afae6ed2beb9bf8c82ea29b8613`。
- R2 清单/证据（58 文件，`2e21624c…`）与 R1 证据保持未改动。

## 5. 明确未接线范围（不单独阻断，按复审结论）

- 插件菜单/搜索目录：S4 生产组合没有插件目录来源；实际入口仍统一为 `HostShellWindow.NavigateAsync`，本轮不伪造菜单、不新增生产开关。真实 UI 已从 `NavigateAsync(Menu)` 打开并验证。
- 身份切换按钮：`HostSessionSwitchService` 为真实服务（Save/Discard/Cancel 三态测试），S0 顶部导航未新增切换按钮，留 S5。
- 非协作写者绕过 SDK 的写入仍需 S8 ACL；S5/生产 SSO、站点签名/PKI、离线/断电、T10/T10a/T10b/T12 未触碰。

## 6. 复审入口

- 源码：本工作树，基线 `23fb512`；未提交、未推送、无 staged。
- 优先文件：`src/HIS.Portal.State/StateStore.cs`、`StoreCoordination.cs`、`src/HIS.Portal.Runtime/Routing/RouteCommitBoundary.cs`、`AuthorityStateReader.cs`、`src/HIS.Portal.Runtime/Leases/PluginLeaseService.cs`、`PluginStopCoordinator.cs`、`src/HIS.Portal.Runtime/Lifecycle/PluginRuntime.cs`、`src/HIS.Portal.Runtime/Security/PluginSecurityService.cs`、`CapabilityProxy.cs`、`src/HIS.Portal.Host/Routing/HostNavigationService.cs`、`Navigation/HostTabManager.cs`、`Shell/HostShellWindow.axaml.cs`、`Security/HostSecurityComposition.cs`。
- 新测试：`tests/HIS.Portal.Tests.Runtime/S4_R3_ClosureTests.cs`、`P2_060_063_UiTests.cs`（R3 UI 用例）、`tests/HIS.Portal.Tests.State/S4_R2_CoordinationTests.cs`。
