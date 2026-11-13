# S5 R8-B6 最终证据

- 基线 `8be0d30`；未 commit / push；未跑全量/旧 E2E/门禁。
- 最终绿色：`E:\HIS.Portal-S5-R8-Lab\trx\b6-closure.trx`（**6/6**，Debug 带测试符号的 B6 组）。
- 普通 no-symbol Release 隔离：`b6-isolation-release.trx`（**1/1**，Release 无 S5TestHooks）。
- 失败先行全部保留：`b6-trial-real*.trx`、`b6-rolledback-real*.trx`、`b6-tampered*.trx`、`b6-revoked*.trx`、`b6-closure-trial*.trx`。

## 1 Trial Pending / GC / 受控恢复

`B6_health_audit_failure_with_real_held_trial_alc_returns_pending_without_t10`

- 真实 HostUpdateHost/PluginTrialHost/audit sink；真实健康审计失败。
- 测试通过 internal `TestTrialContextObserver` 在 Trial 加载时捕获 ALC，并在测试局部强引用持有；真实 `ReleaseTrialAsync` 返回 Pending。
- 断言无 T10、无正式候选、无 PublishedRouteRecord、active 1.0.0、gen 1。
- 释放强根后 20 次 GC/终结器循环，`WeakReference.IsAlive=false`，证明 ALC 卸载。
- 旧 Host dispose 后新 Host + 真实 `RecoveryRunner`：最终断言二者之一——旧版 v1 可导航（PublishedRouteRecord + RouteGate Allowed），或 disabled 且无 published/ready；不会只断言“不发布 v2”。

## 2 普通 no-symbol Release 隔离

`B6_fault_env_without_observer_does_not_pin_trial_alc`（Release 构建，无 S5TestHooks）

- 设置 `HIS_PORTAL_S5_FAULT_HOOK=1`，正常健康 Trial + v2 Apply。
- 无 observer、无 ALC 强根；Trial 正常释放，Apply 成功，active v2，无 Pending。
- 证明环境变量在普通 Release 不触发任何 Trial ALC 持有；`PluginTrialHost` 只保留 `internal WeakReference` 与 internal observer，不再有强引用属性/赋值。

## 3 RolledBack 正例

`B6_rolled_back_source_recovers_from_real_prepared_marker_and_navigates`

- 真实 v1→v2 正式失败触发 T12 回滚 v1，保存原 txn/gen；旧 Host 退出。
- 用权威 State CAS 写原 `PreTrialService` marker + RunningTrial（candidate v2 hash）。
- 新 Host + 真实 RecoveryRunner：原 txn/`SourceTransactionId` 保持，active v1、Published、ServiceReady；新 ALC 的 PublishedRouteRecord 存在且 RouteGate Allowed。
- **历史更正**：此前文档称已比较 old/new `AlcId`，但实读当时测试只有 `TryGetPublished(out _)` 且 discard `newRuntime`，并未比较。2026-11-13 已补强（见下）。
- 重复恢复 generation/revision/txn 不变。

## 4 旧包篡改负例

`B6_rolled_back_source_with_tampered_old_package_disables_without_publishing`

- 真实回滚后篡改 v1 nupkg；真实 verifier 拒绝旧版。
- `Disabled=true`、active=null、无 PublishedRouteRecord；**精确断言 generation = 原 generation + 1**（禁用 CAS 的明确增量，不是错误回滚）。

## 5 旧包撤销负例

`B6_rolled_back_source_with_revoked_old_package_disables_without_publishing`

- 回滚后用真实 `S3Lab.V1RevokedPackage` 替换旧包；真实 verifier 产生 `RevocationKnown`。
- 断言 recovery detail 明确包含 `RevocationKnown`；`Disabled=true`、active=null、无 published/ready；**精确断言 generation = 原 generation + 1**。

## 真实/fake 边界

- 真实：HostUpdateHost、PluginTrialHost/ALC、AuditSink、T12/T10b、StateStore CAS、RecoveryRunner、RouteGate、签名包、真实 nupkg 篡改与撤销材料。
- 没有 `S5FakeHost.ReleasePending`。
- 正式启动失败由现有 fixture 环境触发真实 runtime 路径。
- 测试观察只读 internal weak/observer，生产无强根，环境变量不能触发。

## 已知边界
- 仅 B6 组与一个 Release 隔离测试；未跑完整回归。
- 撤销/篡改只验证旧版 fallback；不覆盖撤销文档更新流程本身。


## 6. 2026-11-13 断言补强（仅测试）

- 旧 Host 在真实 T12 回滚 Published 后、dispose 前：
  - `oldSecurity.Registry.TryGetPublished` 捕获真实 `PublishedRouteRecord`；
  - 校验 v1、原 txn、generation；
  - 记录 `Instance.Binding` 与 `AlcId`，用 `AssemblyLoadContext.All` 精确名称解析旧 ALC，仅保留 `WeakReference`。
- dispose 旧 Host 并 GC 后，断言旧 ALC 弱引用死亡，证明旧 Host 已释放。
- 新 Host 真实 `RecoveryRunner` 后：
  - 捕获 `newRuntime.TryGetInstanceBinding` 与 `newSecurity.Registry.TryGetPublished`；
  - 断言新 `PublishedRouteRecord` 与旧 record 不是同一实例、`Material` 不是同一实例；
  - 新 ALC 按名称解析且 collectible；旧 ALC 已死；实例/ALC 均为 fresh。
- **身份边界**：`AlcId` 是每个 `PluginRuntime` 的本地序号，跨 Host 可能重置，不能以数字相等/不等证明 ALC 身份。本测试以实际 `PluginInstanceRecord`/`Material` 对象与 ALC 弱引用生命周期作为实证，未改生产身份协议。
- TRX：`E:\HIS.Portal-S5-Final-B6-Assertion-Lab\trx\b6-assert-debug.trx`、`b6-assert-release.trx`（各 1/1）；Host 组 23/23 × Debug/Release：`host-group-debug-final.trx`、`host-group-release-final.trx`。
- 该补强只改测试文件，不改变 580/E2E/publish 旧冻结输入的结论。
