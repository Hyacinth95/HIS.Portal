# S5 R8 B2/B4/B5/B6 定向故障证据

- 基线：`8be0d30f5e2330f016c29a3e3efc626ca041997c`（未 commit / push）
- 只跑定向测试，未跑全量/smoke/门禁；R7-B/7C 原始目录未覆盖。
- 原始 TRX：`E:\HIS.Portal-S5-R8-Lab\trx\`；构建缓存 `E:\HIS.Portal-S5-R4-Lab\artifacts`。

## 完成情况

| 组 | 状态 | 实际结果 |
|---|---|---|
| B2 T12 依赖漂移 | **未完成** | 未新增真实依赖 manifest + 第二插件 + 屏障测试；现有 `Concurrent_winner_after_T10` 是并发 winner，不是依赖漂移，不能替代。 |
| B4 已发布 B / 迟到 A | **完成** | 真实 HostUpdateHost/Formal 端口 + 真实 ALC/registry/State；见下。 |
| B5 登录抢 Awaiting CAS | **R8-B5 已完成** | 见 `S5-R8-B5-EXECUTION-EVIDENCE.md`：真实 Host composition、Awaiting CAS 前屏障、正常 BeginNeutralSession、无显式 Recover/Resume，`b5-final.trx` 19/19。 |
| B6 真实生命周期 | **部分完成** | 已做真实 AutoStop worker + update 租约交错；健康审计真实 Trial ALC Pending、RolledBack 崩溃恢复未做。 |

## B4 实测

测试：`B4_late_A_cannot_claim_or_stop_published_B_and_B_still_navigates`
TRX：`E:\HIS.Portal-S5-R8-Lab\trx\b4.trx`（1/1，绿）

真实链路：
- 真实 `S3Lab` v1 store + `HostUpdateHost`/`PluginRuntime`/`PluginInstanceRegistry`；
- B 以显式 txn `s5-b4-winner-b` 完成真实 v2 Apply/P5；
- A 用同 version/package/gen/rev/snapshot、不同 txn `s5-b4-late-a` 调真实 `Formal.StartFormalAsync`：
  - `Started=false`、`ReasonCode=STALE_INSTANCE`；
- A 持有真实 operation lease 后调 `Formal.StopFormalAsync`，用错误 ALC：
  - `Stopped=false`、`STALE_INSTANCE`；
- B 仍保留：ALC/local generation 不变、`TryGetPublished` 同一 `PublishedRouteRecord` reference、State gen/rev/txn 仍 B、RouteGate `Allowed=true`。

层次：真实 Host 端口、真实 Runtime/ALC/registry、真实 State；无 fake token/授权。

## B6 实测（仅 AutoStop 部分）

测试：`B6_real_autostop_worker_busy_on_update_lease_keeps_instance_and_recovers`
TRX：`E:\HIS.Portal-S5-R8-Lab\trx\b6-autostop3.trx`（1/1，绿）

- 真实 `S4Harness` Runtime `AutoStopOnLastPageRelease=true`，`AutoStopRequiresCoordinator=true`，`AutoStopGate` 指向真实 `PluginStopCoordinator.StopHeldInstanceAsync`；
- update 持有真实 operation lease；释放最后一页触发 auto-stop worker：no-wait Busy，不卸载、不死锁，state 仍 Started；
- 释放 update lease 后再取/放页面，worker 正常停止，runtime state 为 null（槽已移除）。

失败先行：首版测试未配置 `AutoStopRequiresCoordinator`/gate，直接 uncoordinated unload，断言失败（`b6-autostop.trx`、`b6-autostop2.trx`）；该失败是测试夹具未接真实 coordinator，不是产品修复。修正夹具后绿。

**未完成**：健康审计失败 + 真实 Trial ALC 强引用/Pending；真实 RolledBack→Prepared/RunningTrial 崩溃恢复与重复 no-op。

## B2/B5 技术障碍
- B2：现有 S3Lab 包构建器没有依赖 manifest/第二初始化插件夹具；要真实 `ExecuteT12` 依赖 precheck 必须新增签名依赖包和跨插件写者屏障，本轮未实现。未把 helper/旧 winner 测试计为通过。
- B5：测试 harness 没有 HostS5Composition 的 session 事件编排；需在真实 Host composition 中把屏障放到 `IsInteractive=false` 与 Awaiting CAS 之间，并验证通知在 operation finally 后重触发。未实现，未用显式 Resume/Recover 冒充。

## 汇总
- 最终过滤运行：`E:\HIS.Portal-S5-R8-Lab\trx\b4-b6-final.trx`，**18/18 通过**（S5 Host 17 + B6 AutoStop 1）。
- 完成：B4、B6-AutoStop。
- 未完成：B2、B5、B6-TrialPending/RolledBack。
- 未保留 B2/B5 红记录（未运行）；B6 红记录为夹具失败，已保留。
- S6/生产 PKI/ACL/断电/FG-5 独立未验证。

## 清单
`docs/verification/S5-R8-SOURCE-MANIFEST.sha256`（全相对路径变更输入，不自包含）。
