# S5 R8-B5 真实登录抢 Awaiting CAS 证据

- 基线：`8be0d30f5e2330f016c29a3e3efc626ca041997c`（未 commit / push）
- 仅运行 B5 定向测试与必要的 S5 Host/B6 回归；未跑全量/门禁/旧 13 场景。
- 原始 TRX：`E:\HIS.Portal-S5-R8-Lab\trx\b5m.trx`（首次通过）、`b5-final.trx`（19/19 过滤）。
- 构建缓存：`E:\HIS.Portal-S5-R4-Lab\artifacts`。

## 实现

- `PluginUpdater` 增加 internal `TestBeforeAwaitingSessionCas`（`:98`），位置在 Awaiting 前置条件已通过、Awaiting CAS 之前（`:972`）。仅测试设置，普通构建不触发。
- `HostS5Composition`：
  - `OnAwaitingSessionPersisted`（`:306`）只置 `_awaitingRecoveryPending`，不在 Apply 持 operation lease 时抢跑恢复；避免与同一 Apply 继续启动竞争。
  - `ApplyAsync` 完整 `finally` 后触发 `OperationCompleted`，`OnUpdateCompleted`（`:324`）在会话可用时可靠调度一次恢复。
  - `ScheduleLoginRecovery`/`RunLoginRecoveryAsync`（`:354`）改为 single-flight + `_loginRecoveryRequested` 合并信号，重复 Changed 不并发运行两次恢复。
- `PluginUpdater` 在 Awaiting CAS 后重新检查会话：若登录已赢，**同一 Apply** 读取 CAS 后的当前快照并继续 formal start，不返回 Awaiting、不依赖第二次恢复（`:401–411`）。
- `S5FinalAdmissionWiring` 同时 `AttachInstanceRegistry`，使 Host composition 与测试 harness 共用真实 registry（此前测试组合未接 registry，导致 P5 空 registry）。这是测试组合最小修复，不改变生产启动路径（HostBootstrapper 已接）。

## 实际测试

`B5_login_between_no_session_and_awaiting_cas_is_recovered_by_real_composition`
（`S5_R3_HostIntegrationTests.cs:652`；`b5m.trx` 1/1）

真实层：
- 真实 `HostS5Composition.TryCreate`、真实 `HostUpdateHost`/`PluginRuntime`/`PluginInstanceRegistry`/`AuthorityStateReader`/`RuntimeSessionManager`、真实签名 v1/v2。
- 真实 `PluginUpdater.ApplyAsync` 在 Awaiting CAS 前被屏障暂停；
- `composition.BeginNeutralSession()` 发出正常 Changed；
- `WaitForLoginRecoveryForTestAsync()` 等待本轮事件扫描结束，断言 State 仍未 `AwaitingSession`；
- 放开屏障，Apply/CAS 继续；测试全程不调用 `RecoverAsync`/`ResumeAwaitingAsync`；
- 有限期限等待真实 Host 正常调度完成，断言最终 `StartPhase=Started`、`RoutePublication=Published`、`ServiceReady=true`、generation=2、同一 txn `s8-b5-login-race`；
- `Registry.TryGetPublished` 存在，真实 `RouteGate` final admission `Allowed=true`；
- 重复 `BeginNeutralSession` 后 generation/txn 不变，无二次 T10/二次实例；
- 旧 epoch hold 拒绝由既有 `S01_page_hold_from_old_session_epoch_cannot_revalidate` 保留。

失败先行：
- 早期 `b5.trx`、`b5b.trx`、`b5c.trx`、`b5d.trx`、`b5e.trx`、`b5f.trx`、`b5g.trx`、`b5h.trx`、`b5i.trx`、`b5j.trx`、`b5k.trx`、`b5l.trx` 记录了真实失败：
  - 初次为生成代际 3/RolledBack；
  - 后续定位为 Awaiting 竞态下并发/重复恢复与 Host 测试组合未接 registry，P5 `no registered instance`；
  - 修复后 `b5m.trx` 通过。
- 这些失败是实际运行记录，不是仅源码覆盖。

## 最终过滤
`b5-final.trx`：**19/19**（S5 Host 18 + B6 AutoStop 1）。

## 未覆盖
- 未做 UI 实际挂载点击（使用真实 RouteGate final admission）。
- 未做“首次 resume 被 Busy 后重试”的独立强制 Busy 场景；本实现改为同一 Apply 继续 + OperationCompleted 合并信号，测试证明最终单次 P5，不依赖 Busy 重试。
- 会话失效旧身份 hold 使用既有 S01 回归，未在本测试重复。

## 源码位置
- `src/HIS.Portal.Updater/Updates/PluginUpdater.cs:98,401–411,972`
- `src/HIS.Portal.Host/Updates/HostS5Composition.cs:204–205,306–378`
- `src/HIS.Portal.Host/Updates/S5FinalAdmissionWiring.cs`
- `tests/HIS.Portal.Tests.Runtime/S5_R3_HostIntegrationTests.cs:652`

## 清单
`docs/verification/S5-R8-B5-SOURCE-MANIFEST.sha256`（当前工作树变更输入，相对路径，不自包含）。
