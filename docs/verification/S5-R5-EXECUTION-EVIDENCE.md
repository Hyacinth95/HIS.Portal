# S5 R5 三阻断闭环与故障验收证据

- 基线：`master` / `8be0d30f5e2330f016c29a3e3efc626ca041997c`（未 commit / push）
- 工作树：`F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal`
- R5 原始结果：`F:\HIS.Portal-S5-R5-Lab`（TRX、E2E、publish、smoke）；构建缓存复用 `E:\HIS.Portal-S5-R4-Lab\artifacts`（`F:\HIS.Portal-S5-R5-Lab\artifacts` 为 junction）
- R4 原始归档保留：`E:\HIS.Portal-S5-R4-Lab`；R1～R3 原始目录保留
- 边界：仅签名中性插件、显式 `--nonproduction-lab`；D-CONF-06/12、FG-5、S6、生产 PKI/ACL/断电、Candidate B、业务迁移均独立未验证。

## 1. 三个阻断

### B01 唯一 P5 发布对象
- `PluginInstanceRegistry` 的 `PublishedRouteRecord` 现同时承载 Ready 记录与 authoritative material；`RegisterStarting` 仅发布 Starting token，不暴露 Ready。
- `RouteGate` 只读 `TryGetPublished`，同 token 校验 instance txn/gen/snapshotHash 与 material txn/hash。
- `PluginRuntime.AcquirePageHoldAsync` / `RevalidatePageHoldAsync` 在 S5 组合（`RequireP5PublicationToken=true`）下要求同一 Ready token 与精确 ALC/local generation/version/package；P3/P5 前的 Starting token 被拒绝。
- `RuntimeCapabilityPort.InvokeAsync` 在策略审计前和 mandatory audit await 后都重新校验同一 Ready token 与精确实例；P3/P5 前返回 `CAPABILITY_NOT_PUBLISHED`。
- `RouteCommitBoundary.PublishInMemory` 在 S4 线性化锁内重验当前 Starting/Ready token、真实权威、精确实例、session/auth/policy，然后由 `PublishPrepared` 一次替换 record/material/token。
- Host P5 不再有 post-P5 可失败的 `UpdatePublishedMaterial`：材料在 P5 前准备，但 token 仍为 Starting，故不可见；P5 只做一次 registry 指针替换，之后仅清本次 close owner。
- 兼容：S3/S4-only 组合 `RequireP5PublicationToken=false`，保留既有 Ready registry 行为，不弱化 S4 权限/审计/租约。

**实际测试**
- `Historical_published_starting_token_denies_page_and_capability_before_P5`（真实 Host/Runtime/Registry）：历史 Published 冷启动、未 P5 时 page hold 抛拒绝、capability 返回 `CAPABILITY_NOT_PUBLISHED`、RouteGate `INSTANCE_STARTING`。
- 真实 Debug/Release E2E 13/13（含历史 Published `session-resume` 与普通 P4→P5 更新）。
- 未实证：在 P4 后/P5 前**暂停**并对 page-hold/capability/RouteGate/最终挂载逐入口断言；P1/P5 kill；P3+T10b 双失败。

### B02 Trial 审计真正有界
- `HostUpdateHost.AuditAsync` 用 `WaitAsync(TimeSpan.FromSeconds(5))` 强制等待上限；不再只设 `CancelAfter`。超时/异常/非 Written 全部 false；迟到任务只观察异常，不产生许可。
- 健康审计失败时先释放 Trial，并把 `TrialReleaseResult.Pending` 映射为 `TrialStartResult.CleanupPending`；Updater 见 Pending 立即失败、不恢复旧版、不进入 T10。
**实际测试**
- `Audit_sink_that_never_completes_times_out_and_releases_operation_lease`：sink 忽略 token 且 Task 永不完成，Apply 在限时内返回 `AuditRequired`；随后同插件新 operation lease 可立即获取。
- `Required_trial_audit_failure_blocks_T10_and_recovers_old_version`。
- `Health_audit_failure_after_trial_start_blocks_T10`。
- 未实证：健康审计失败 + 真实 `ReleaseTrial` Pending 的 ALC 组合（需可控强引用/迟到释放夹具）。

### B03 所有权交接 finally
- `PluginUpdater.CommitAsync` 改为 `try/finally`：成功 Release 后无论 CAS 异常、precheck 非 State 异常、取消或竞争，finally 都用非取消 token 调 `ReacquireAsync`，并释放 Host `_authorityHandoff`。
- Bootstrap 同模式加 `finally`。
- durable 已提交但重获失败仍抛 `StateOwnershipLostException`（携带 gen/rev/txn），不继续 P1/P5、不盲重试/回滚；非 State 异常保持原异常上抛，不伪装成已提交。
**实际测试**
- `Unexpected_precheck_exception_still_reacquires_and_releases_handoff`：T10 test-only precheck 抛 `InvalidOperationException`，之后同插件及另一插件均可获取操作租约。
- 未实证：真实子进程“写后抓权威锁”的重获失败/释放后恢复、durable 不重复提交。

### 窄修复
- 自动停用在持 `slot.Transition` 时使用 `TryBeginStopAsync(..., waitForLease:false)`：`P2_062_AutoStop_DoesNotWaitForAnUpdateLeaseWhileTransitionHeld` 断言 update 持租约时 auto-stop 立即 Busy，实例保持 Started。
- `RecoverPreparedAsync` 的恢复事务 ID 改为 `SourceTransactionId`，Awaiting/成功/T12 与 CAS/Journal/实例/P5 使用同一逻辑链；`Prepared_abort_awaiting...` 断言 outcome/state txn 为源 txn。

## 2. 最终回归与 E2E（最终同源）

| 项目 | Debug | Release | 原始 TRX（F 盘） |
|---|---|---|---|
| Runtime 非 HostTab | **185/185** | **185/185** | `debug-runtime-final.trx` / `release-runtime-final.trx` |
| HostTab | **13/13** | **13/13** | `debug-hosttab-final.trx` / `release-hosttab-final.trx` |
| State | 98/98 | 98/98 | `debug-state.trx` / `release-state.trx` |
| Packaging | 182/182 | 182/182 | `debug-packaging2.trx` / `release-packaging.trx` |
| Unit | 64/64 | 64/64 | `debug-unit.trx` / `release-unit.trx` |
| S0 | 23/23 | 23/23 | `debug-s0.trx` / `release-s0.trx` |
| **合计** | **565/565** | **565/565** | 唯一计数，不复用 R4 |

- R5 早期 `release-runtime.trx` 167/185、`release-hosttab.trx` 0/13 为**并行 UI/夹具污染**的失败记录，已保留在 `E:\HIS.Portal-S5-R5-Lab\trx`，不作为最终通过；最终串行结果如上。
- 早期 Debug 也有 18/19 失败记录（同一原因）；最终 `debug-runtime-final` 185/185、`debug-hosttab-final` 13/13。
- 真实 Windows x64 E2E：Debug **13/13**、Release **13/13**，全部 `ok=true`；`F:\HIS.Portal-S5-R5-Lab\e2e\debug-run`、`release-run`。
- `busy-dirty` 仍为真实 `navigateAfter=true`，通过为 `Activated`。
- E2E kill 切点仍只有 after-T10、after-P4；未新增 P1/P5 进程 kill。

## 3. 门禁、smoke、普通入口

| 检查 | 结果 | 证据 |
|---|---|---|
| G1–G5、DG-1 | PASS（R5 publish=`F:\HIS.Portal-S5-R5-Lab\publish\host`） | `F:\HIS.Portal-S5-R5-Lab\gates\*.json` |
| 19 负例 | 5 主 + 6 G1 assets + 6 metadata + 2 构建强制，全部 rejected | `gate-negative\20261113-044406-defbf238`、`g1-assets\20261113-044430-14a3f802`、`metadata-negative\20261113-044442-9479d27e`、`build-enforcement\20261113-044524-c6ded037` |
| 实例隔离 | PASS（6 拒绝 + 2 mixed-case） | `instance-isolation-20261113-044310-54e37ab2` |
| Windows smoke | **83/83 required，0 failed（100 checks）** | `F:\HIS.Portal-S5-R5-Lab\smoke\self-test.json` |
| 普通 Release 非生产 CLI | 真实本地签名 v2：gen 2 / 2.0.0 / previousGood 1.0.0 / disabled=false | `F:\HIS.Portal-S5-R5-Lab\ordinary\store-final` |

## 4. 未闭环 / 未实证（必须如实复审）

1. B01 未做 P4 后/P5 前的确定性暂停多入口断言，也未做 P1/P5 进程 kill、P3+T10b 双失败、UP-105 就绪写失败。
2. B02 未构造“健康审计失败 + 真实 Trial Release Pending（ALC 未回收）”组合；现有 Pending 仅为逻辑传递路径。
3. B03 未做真实子进程写后抢权威锁/重获失败恢复；未验证 durable 事务在跨进程下不重复提交。
4. 自动停用只验证了 lease 非等待原语，未在真实自动停用 worker + 更新交错下做完整屏障。
5. RecoverPrepared 的 SourceTransactionId 只在 Awaiting/成功路径断言；原 RolledBack 真实导航、重复恢复、旧包失信改选/禁用、不可逆 ALC Pending 未补。
6. T12 依赖漂移阻止切换、同包不同事务 B Ready 时 A 迟到不认领/不停止、登录恰在 IsInteractive=false 与 Awaiting CAS 之间，仍未做确定性注入。
7. 生产 PKI/ACL/断电/FG-3/FG-5/S6/Candidate B/业务迁移未验证。

## 5. 源码清单

`docs/verification/S5-R5-SOURCE-MANIFEST.sha256`（工作树源码/项目/测试/脚本输入，不含清单自身），生成后校验 `manifest-bad=0`。
