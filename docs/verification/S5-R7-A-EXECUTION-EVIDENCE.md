# S5 R7-A 最终权威边界与 P0 故障组证据

- 基线：`8be0d30f5e2330f016c29a3e3efc626ca041997c`（未 commit / push）
- R7-A 原始结果：`C:\HIS.Portal-S5-R7-Lab`（`trx\`、`e2e\results\`、`e2e\logs\`）
- 构建缓存：`E:\HIS.Portal-S5-R4-Lab\artifacts`（R7 `artifacts` 为 junction）
- 本轮按委托**未重跑**普通全量、smoke、旧门禁或旧 13 场景；仅跑 S01 定向测试与 `-FaultOnly` 故障矩阵。

## 1. R6-S01-01 权威边界窄修复

### 实现
- `AuthorityStateReader.ReadAsync` 的候选登记改为与 `ReleaseOwnership`/`Rebind`/`Invalidate` 共用 `_sync`：
  - I/O 前记录 lease 身份与 invalidation stamp；
  - I/O 后、登记前执行 `TestAfterReadBeforeRegister`（test-only 屏障）；
  - 在 `_sync` 内再校验 `Proven`（当前 lease 仍持有、根/模式未变）与同一 stamp；
  - 过期候选不进入 `_latest`，返回 `AUTHORITY_INVALIDATED`，不会重新 `Proven`。
- 登记临界区无 I/O、无 await、无插件调用。
- S5 `CheckPublicationAsync` 保留 `VerifiedRouteState`、`PublishedRouteRecord`、原始 `SessionBinding`，逐项核对 token 与权威 snapshot 的 txn/gen/rev/snapshot hash/pkg/manifest/version/ALC/local generation、disabled、AwaitingSession、Published、ServiceReady。
- `RouteCommitBoundary` 新增 S5 `RequirePublishedToken`：候选与跨插件来源都从 `TryGetPublished` 取同一 Ready 记录，S5 不再读 raw `Registry.TryGet`。
- Host S5 composition 与 S5 测试 harness 均设置 `AuthorityReader` 与 `Boundary.RequirePublishedToken=true`；S3/S4 组合不设置。

### 实测
- `S01_read_completed_before_registration_cannot_survive_ownership_release`：读取完成后在登记前释放 ownership，`ReadAsync` 返回 `AUTHORITY_INVALIDATED`、`Proven=false`，候选未登记。
- `S01_authority_release_denies_page_capability_and_route_until_exact_reacquire`：释放后 page hold、真实 capability、RouteGate 均拒绝；重获且内容未变时 page hold 恢复；释放期间 revision 改变后重获，page hold/capability 拒绝。
- 定向 S5 Host 测试 **13/13**：`C:\HIS.Portal-S5-R7-Lab\trx\s01b.trx`。

### 未实证
- 未保留“修复前先红”的 S01 TRX（屏障测试在修复后加入），因此不能声称有红→绿原始记录。
- 未在审计 await 中途改变 session/authority、未用原 session epoch 旧 hold、未做策略先允许后失效；标准导航实际挂载的 authority release 也只由 RouteGate 拒绝覆盖，未做 UI 挂载级屏障。

## 2. P0 故障矩阵（真实 Windows 子进程，`-FaultOnly`）

命令：
`tests/acceptance/run-s5-e2e.ps1 -LabRoot C:\HIS.Portal-S5-R7-Lab -Configuration Release -FaultOnly`

所有 kill 使用 `S5_TEST_HOOKS` + `HIS_PORTAL_S5_FAULT_HOOK=1` 双门构建；marker/PID/结果 JSON 均在 `e2e\results`。

| 用例 | kill 后导航 | kill 后 snapshot | 重启后 |
|---|---|---|---|
| after-p1 | `Busy / INSTANCE_NOT_RUNNING` | gen2 rev11 txn `s5-…6ed900` fence12/A，Committed/Publishing，ServiceReady=false | recover：gen2 rev12 fence13/B，RollbackPending/Failed，**disabled=true**，仍拒绝；未发布候选 |
| before-p5 | `Busy / INSTANCE_NOT_RUNNING` | gen2 rev14 txn `…58b28b` fence15/B，Committed/Published，但进程内无实例 | recover：gen2 rev14，Published，`Opened`（重建 P3/P5 后可用） |
| after-p5 | `Busy / INSTANCE_NOT_RUNNING` | 同上 Published | recover：gen2 rev14，Published，`Opened` |
| UP-120（P3 启动失败 + T10b CAS 失败 + kill） | `Busy / INSTANCE_NOT_RUNNING` | gen2 rev10 txn `…3f0b32` fence11/B，Committed/None，ready=false，active=2.0.0，previousGood=1.0.0 | recover：gen3 rev16 fence17/B，RolledBack/Published，active=**1.0.0**，`Opened`；候选未公开，旧版安全恢复 |
| B3 durable T10 后跨进程抢锁 | update 失败 `UpdateFailed`，无导航 | 锁释放后：gen2 rev10 txn `…2e2777`，Committed/None，ready=false，active=2.0.0 | 新进程 recover：gen2 rev14 同 txn，Published，`Opened`；**generation 未增加**，无重复 T10 |

- P1 后恢复没有自动完成候选，而是进入 disabled/RollbackPending；符合“安全失败/禁用”分支，但**未恢复合格旧版**（该分支本身仍拒绝）。
- B3 的 update 结果 JSON 因进程在持锁期间读状态失败而无 `state`；`r7-b3-post` 在锁释放后记录了 durable T10 状态。锁持有者 PID 记录在 `r7-b3-locked.marker`，durable marker 在 `r7-b3-durable.marker`；两进程证据均归档。
- UP-120 使用真实签名 v1/v2 和真实子进程，不是逻辑模拟。

## 3. 未完成/阻碍
- B3 的“重获失败后独立重启”已做；但主进程未在同一进程内保留 `StateOwnershipLostException` 的 outcome 对象（结果 JSON 仅 `UpdateFailed`，durable 状态由重启进程读取）。未直接断言“停在 T10/false/None”的进程内字段，只由 post 状态证明。
- 未做 audit await 中途 authority/session 变化、实际 UI 挂载级拒绝、原 session epoch 旧 hold。
- 未重跑 T12 漂移、同包迟到、登录 CAS、真实 ALC/auto-stop/原 RolledBack（按委托下一轮）。
- S6/生产 PKI/ACL/真实断电/FG-5 独立未验证。

## 4. 原始路径
- S01：`C:\HIS.Portal-S5-R7-Lab\trx\s01b.trx`、`s01.trx`（早期两次）
- 故障：`C:\HIS.Portal-S5-R7-Lab\e2e\results\r7-*.json`、`*.killed.txt`、`*.marker`
- 日志：`C:\HIS.Portal-S5-R7-Lab\e2e\logs\`
- 构建：`C:\HIS.Portal-S5-R7-Lab\artifacts`（junction 到 E3）

## 5. 源码清单
`docs/verification/S5-R7-A-SOURCE-MANIFEST.sha256`（全变更源码/项目/测试/脚本，相对路径，不自包含）。
