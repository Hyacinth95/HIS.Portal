# S5 R7-C 共同锁最终事务与测试注入隔离证据

- 基线：`8be0d30f5e2330f016c29a3e3efc626ca041997c`（未 commit / push）
- 本轮只跑 S01 定向测试、normal-Release 注入隔离场景、`-FaultOnly`；未跑全量/门禁/旧 13 场景。
- 原始结果：`C:\HIS.Portal-S5-R7C-Lab`（`trx\`、`e2e\results\`、`isolation2\`）
- R7-B 原始目录 `C:\HIS.Portal-S5-R7-Lab` 未动。

## 1. 最终同步事务

### 实现
- `RouteCommitBoundary.SyncRoot` 暴露 S4 LinearizationRoot（`RouteCommitBoundary.cs:78`）。
- 新增 Host/测试共用接线 `S5FinalAdmissionWiring.Wire`（`src/HIS.Portal.Host/Updates/S5FinalAdmissionWiring.cs`）：Host S5 composition 与 `S5_R3_HostIntegrationTests.CreateHost` 都调用它，避免测不同组合。
- `PluginRuntime`：
  - `CheckPublicationAsync`（`:205`）返回原始 `VerifiedRouteState`，同时校验 `Instance`/`Material` 全身份；
  - `S5FinalizationRoot`（`:270`）、`IsFinalPublicationCurrent`（`:280`）同步终点；
  - `AcquirePageHoldAsync` 在 `root -> slot.Gate` 内检查并执行 `PageReferences++`（`:952–965`）；
  - `RevalidatePageHoldAsync` 在 `root -> slot.Gate` 内完成最终复验（`:1071–1081`）。
- `RuntimeCapabilityPort` 在 `root` 内完成最终允许/拒绝构造（`CapabilityProxy.cs:119–136`），审计材料来自 `before.Published.Material`；审计后只接受原 witness/token/stamp，不重采样。
- 锁序统一为 S4 root → slot.Gate；内部 Registry/Authority/Lease 短锁沿原协议，无 I/O/await/插件回调。
- Route commit 的 `FinalAdmissionCheck` 保留在 `_sync` 内（`RouteCommitBoundary.cs:159`）。

### 实测
`C:\HIS.Portal-S5-R7C-Lab\trx\s01-final.trx`：**16/16 通过**。
- `S01_page_final_transaction_is_serialized_with_release_and_counts_inside_the_commit`（`:475`）：准入事务先赢时，Release 在 200ms 后仍未完成，证明 release 等到 root 临界区结束；计数发生在临界区内。释放后旧 hold `Revalidate=false`。
- `S01_audit_await_authority_reacquire_rejects_the_original_capability_call`（`:510`）：真实策略允许的 `notifications.publish` 进入审计后暂停；Release+Reacquire 后原调用返回 `AUTHORITY_INVALIDATED_AFTER_AUDIT`。
- `S01_authority_release_denies_page_capability_and_route_until_exact_reacquire`：正常 published/策略允许时 capability 成功；释放后 page/capability/RouteGate 拒绝；重获不变恢复、revision 改变拒绝。
- `S01_page_hold_from_old_session_epoch_cannot_revalidate`（`:454`）：epoch 变化后旧 hold 复验 false。

**未实证**：`PublishedRouteRecord.Material` 篡改注入没有单独实际测试；UI 实际挂载未做。未保留“修复前红”TRX。

## 2. 测试注入隔离

- `HostUpdateHost.TestFailPrepare` 只在 `S5_TEST_HOOKS` 且 `HIS_PORTAL_S5_FAULT_HOOK=1` 时生效（`HostUpdateHost.cs:556`）。
- `PluginUpdater.TestT10bPrecheck`/`TestAfterDurableCommit` 的实际调用在 `#if S5_TEST_HOOKS` + 环境双门内（`PluginUpdater.cs:712`、`:1125`）。
- Scenario runner 的 `failPrepare/failT10b/durableMarker` 赋值整体在 `#if S5_TEST_HOOKS` 内（`HostS5ScenarioRunner.cs:115`）。
- 给 Host csproj 增加 `S5_TEST_HOOKS` 条件定义；只有 `-p:S5TestHooks=true` 构建才有该符号。

### 普通 Release 验证
- 普通 Release Host（无 `S5_TEST_HOOKS`）用 `failPrepare=true / failT10b=true / durableMarker=...` 场景，且设置 `HIS_PORTAL_S5_FAULT_HOOK=1`：
  - `normal-release ok=True update=True state=Committed/Published active=2.0.0 durableMarker=False`；
  - 证明未触发 P3/T10b/持锁 barrier。
- 有双门的测试 Release 仍通过真正 UP-120/B3（见下）。

## 3. 真正 UP-120（R7C 新结果）

- `TestFailPrepare` 使 P1/P2 已成功后 `PublicationPort.PrepareAsync` 真实 P3 `RoutePrepareFailed`；`TestT10bPrecheck` 使 T10b CAS 失败；`after-t10b-failed` marker 后真实 kill。
- `r7-up120-postkill`：gen2 rev12 txn `…b7c67f` fence13/B，**Committed / Publishing / ServiceReady=true**，active=2.0.0，previousGood=1.0.0，导航 `Busy/INSTANCE_NOT_RUNNING`。
- `r7-up120-recover`：gen2 rev13 fence14/A，RollbackPending/Failed/ready=false，**disabled=true**，候选未发布；未自动续写 readiness，未借 formal-start fallback。
- marker `C:\HIS.Portal-S5-R7C-Lab\e2e\results\after-t10b-failed.marker`。

## 4. 保留 R7-B 的 P1/P5/B3 结果（R7C 同源重跑）
- after-p1：postkill gen2 rev11 Publishing/ready=false；recover RollbackPending/Failed/disabled=true。
- before-p5/after-p5：postkill 无实例；recover 重建后 `Opened`。
- B3：durable T10 后跨进程持锁，update `UpdateFailed`；锁后 gen2 rev10 Committed/None/ready=false；新进程 recover gen2 rev14 同 txn Published/Opened，generation 仍 2（无重复 T10）。
- 全部在 `C:\HIS.Portal-S5-R7C-Lab\e2e\results`；R7-B 原目录未覆盖。

## 5. 未完成
- material 篡改实际注入、UI 挂载级断言未做。
- T12 漂移、同包迟到、登录 CAS、真实 ALC/auto-stop/原 RolledBack 未做。
- S6/生产 PKI/ACL/真实断电/FG-5 独立未验证。

## 6. 清单
`docs/verification/S5-R7-C-SOURCE-MANIFEST.sha256`（全相对路径变更输入，不自包含）。
