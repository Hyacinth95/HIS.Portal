# S5 R7-B 最终使用边界与真正 UP-120 证据

- 基线：`8be0d30f5e2330f016c29a3e3efc626ca041997c`（未 commit / push）
- 只对定向场景裁定；未重跑旧 13 场景或普通全量。
- 原始结果：`C:\HIS.Portal-S5-R7-Lab\trx\s01f.trx`、`C:\HIS.Portal-S5-R7-Lab\e2e\results\r7-*`
- 构建缓存：`E:\HIS.Portal-S5-R4-Lab\artifacts`；R7 `artifacts` 为 junction。

## 1. 最终使用边界

### 实现
- `PublicationCheckResult` 现在携带原始 `VerifiedRouteState`（含 invalidation stamp），不再只带 snapshot。
- `CheckPublicationAsync` 完整核对 `PublishedRouteRecord.Instance` 与 `PublishedRouteRecord.Material` 两边的 txn/gen/rev/snapshotHash/manifest/package/version/ALC/local generation，并要求与权威 snapshot 逐项一致。
- `PluginRuntime.IsFinalPublicationCurrent` 为同步终点（无 I/O/await/插件回调）：
  - `AuthorityProvenProbe` 当前 Proven；
  - `CandidateCurrentProbe(原始 VerifiedRouteState)` 通过；
  - `registry.TryGetPublished` 与原始 `PublishedRouteRecord` **reference 相同**；
  - 原始 `SessionBinding` 仍当前；
  - 共享 gate 未关闭。
- `AcquirePageHoldAsync` 在 `slot.Gate` 内、计数前调用该同步终点；`RevalidatePageHoldAsync` 在最终 `slot.Gate` 内、返回前调用同一终点。
- `RuntimeCapabilityPort` 审计使用 `before.Published.Material`，不再使用 load-time `_material`；审计后只对原始 `PublicationCheckResult` 调 `IsFinalPublicationCurrent`，不重新采样新权威，不允许新版本洗掉原请求失效。
- `RouteCommitBoundary` 增加同步 `FinalAdmissionCheck`，Host S5 composition 注入：Proven、原始 candidate `IsCandidateCurrent`、同一 Ready token reference、Instance/Material 完整身份、原 session、gate。该检查在 `_sync` 内、注册前执行，无 await/I/O/插件调用。
- S3/S4 不设置上述 S5 检查，保留原路径。

### 实测
- `S01_authority_release_denies_page_capability_and_route_until_exact_reacquire`：
  - 真实 published + 策略允许时，`notifications.publish` capability **成功**（使用声明该能力的真实签名 fixture package）；
  - 释放 ownership 后 page hold、同一 capability、RouteGate 拒绝；
  - 重获且内容未变 page hold 恢复；
  - 重获但 revision 改变后 page hold/capability 继续拒绝。
- `S01_audit_await_authority_reacquire_rejects_the_original_capability_call`：
  - 真实 capability 进入 mandatory audit 后暂停；
  - 期间 Release + Reacquire ownership（资源仍可读）；
  - 审计完成后原调用返回 `AUTHORITY_INVALIDATED_AFTER_AUDIT`，未被新读洗白。
- `S01_page_hold_from_old_session_epoch_cannot_revalidate`：
  - 页面持有后 session Expire + Reauthentication，旧 hold `RevalidatePageHoldAsync` 返回 false。
- 定向 Host 测试 **15/15**：`C:\HIS.Portal-S5-R7-Lab\trx\s01f.trx`。
- 同一真实 capability 正常允许 + 审计竞态的代码路径分别由上述测试覆盖。

### 未实证
- 没有直接构造 `PublishedRouteRecord.Material` 被篡改的测试；完整 material 校验已写入，但未单独留红/绿 TRX。
- 标准 UI 实际挂载边界只由 `RouteCommitBoundary.FinalAdmissionCheck` 代码路径覆盖，未在真实窗口挂载中断言。

## 2. 真正 UP-120

- 不再使用 `HIS_PORTAL_FIXTURE_FAIL_START_VERSION` 的 formal-start fallback。
- 新增 test-only `HostUpdateHost.TestFailPrepare`：在 P1/P2 已成功后、`PublicationPort.PrepareAsync` 实际返回 P3 `RoutePrepareFailed`；同时 `PluginUpdater.TestT10bPrecheck` 使 T10b CAS 失败。
- 真实签名 v1/v2、独立 Store、真实 Host 子进程；`after-t10b-failed` marker 后 kill。

实测（`r7-up120-*`）：
- **before kill/postkill**：gen2 rev12 txn `s5-…b7c67f` fence13/B，`Committed / Publishing / ServiceReady=true`，active=2.0.0，previousGood=1.0.0，**不是 None/false**；
- marker 证明到达 `after-t10b-failed`（P3 已实际执行并失败 + T10b 已失败）；
- 新进程不自动续写 readiness，postkill navigation `Busy / INSTANCE_NOT_RUNNING`；
- recover：gen2 rev13 fence14/A，`RollbackPending / Failed / ready=false`，**disabled=true**，候选不可用；没有借 formal-fail fallback 发布 v2，也没有自动恢复 v1（按明确失败关闭禁用分支）。
- 旧 R7-A 的 formal-start 失败记录原始 JSON 已被本次同名 `r7-up120-*` 重跑覆盖；R7-A 的数值仅保留在 `S5-R7-A-EXECUTION-EVIDENCE.md`。R7-A 的 P1/P5/B3 结果也在 `C:\HIS.Portal-S5-R7-Lab\e2e\results` 被本次重跑覆盖，当前文件是 R7-B 同源结果。

## 3. 保留的 R7-A P1/P5/跨进程结果

- after-p1：postkill `Committed/Publishing ready=false`，recover `RollbackPending/Failed disabled=true`。
- before-p5/after-p5：postkill 无进程内实例，recover 重建 P3/P5 后 `Opened`。
- B3：durable T10 后持锁，update `UpdateFailed`；锁释放后 gen2 rev10 `Committed/None ready=false`；新进程 recover gen2 rev14 同 txn `Published/Opened`，**generation 未增加**（无重复 T10）。
- 所有 marker/PID/JSON 在 `C:\HIS.Portal-S5-R7-Lab\e2e\results`。

## 4. 未完成/阻碍
- 未做 material 篡改注入的真实 Host 测试。
- 未做真实 UI 挂载中断言。
- T12 漂移、同包迟到、登录 CAS、真实 ALC/auto-stop/原 RolledBack 未做（按委托后续）。
- S6/生产 PKI/ACL/真实断电/FG-5 独立未验证。

## 5. 清单
`docs/verification/S5-R7-B-SOURCE-MANIFEST.sha256`（全相对路径变更输入，不自包含）。
