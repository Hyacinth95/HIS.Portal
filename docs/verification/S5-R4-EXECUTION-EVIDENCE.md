# S5 R4 最小闭环执行证据

- 基线：`master` / `8be0d30f5e2330f016c29a3e3efc626ca041997c`（未 commit / push）
- 工作树：`F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal`
- R4 原始证据：`E:\HIS.Portal-S5-R4-Lab`（E 盘；F 盘仅保留工作树与少量旧证据）
- R1～R3 原始证据保留：`F:\HIS.Portal-S5-R1-Lab`、`F:\HIS.Portal-S5-R2-Lab`、`F:\HIS.Portal-S5-R3-Lab`
- 边界：仅签名中性插件、显式 `--nonproduction-lab`；未进入 S6；未使用生产 PKI/撤销/ACL、真实断电、格式/ABI 冻结、Candidate B、业务迁移。D-CONF-06/12、FG-5 仍独立待定。

## 1. C01～C07 处置与失败先行验证

| 项 | 实际代码位置/处置 | 本轮实际失败断言/测试 | 状态 |
|---|---|---|---|
| C01 实际租约句柄 | `HostUpdateHost` 的 `_operationLeases` 存真实 `PluginOperationLease`；同 plugin/operationId 重复 Begin 返回 `DUPLICATE_OPERATION`，不再返回别人的 Ok；`StopGate`/`StopFormal` 取 `LeaseFor` 实际句柄并传给 `StopUnderHeldOperationAsync/StopExactUnderHeldOperationAsync`；`PluginLeaseService.EnterStopUnderHeldOperationAsync` 校验 `PluginOperationLease` 引用、plugin/operation、未 Dispose 且仍是 owner；Recovery 的 Begin 用 `BeginRecoveryOperationAsync` 捕获取消/异常并释放 per-plugin gate；Apply/Recover/Resume 用 `AsyncLocal` 操作上下文，停止/发布/abort 不再硬编码 `update-<txn>`；`HostUpdateHost.OwnershipPort` 用 Host 级 `_authorityHandoff` 串行 Release→CAS→Reacquire | `Duplicate_operation_id_cannot_borrow_the_first_live_handle`；`Busy_shared_operation_lease_blocks_update_without_touching_state`；`Other_plugin_operation_lease_does_not_block_this_update`；既有真实 Host 更新/E2E | 已实现并验证同进程双入口/异插件；**跨进程租约争用未测** |
| C02 held-stop 清理 | `EnterStopUnderHeldOperationAsync` 所有 drain/占用/后台工作/取消/异常分支 `finally` 撤回本 operationId 的关闭原因并复位 `WorkCancellationRequested`；Host 在 stop 拒绝时保留 close owner 给 Abort 处理，Abort 只移除本次 token 并将存活旧实例的 material/Registry 重新绑定到恢复后的历史快照；Pending 不重开、不宣 Published | 真实 E2E `busy-dirty` 已改为 `navigateAfter=true`，实际通过 RouteGate 导航为 **Activated**；`Pending_old_unload...` 断言无 Trial/无 Abort | 已修复并验证实际脏页拒绝后旧 v1 可导航；真实持有 ALC Pending 未注入 |
| C03 登录抢 CAS | Awaiting CAS 成功后 `IPluginUpdateHost.OnAwaitingSessionPersistedAsync` 通知 Host；若当前已有交互会话立即调度 `ResumeAllAwaitingAsync`，未交互则等 login 事件；`ResumeAwaitingAsync` 从持久 `AwaitingSession` 自发现；登录恢复 Task 由 `RecoverAsync/ResumeAwaitingAsync` 等待，per-plugin gate + 操作租约去重 | Debug/Release E2E `session-wait` + `session-resume` 全通过；普通 Release CLI 登录后完成更新 | 已实现持久后主动触发；**“登录恰在 IsInteractive=false 与 CAS 之间”未做确定性注入** |
| C04 Trial 审计/清理 | `AuditAsync` 5 秒有界等待，Written=false/超时/异常均失败关闭；健康审计失败释放 Trial，并把 `CleanupPending` 与拒绝分开返回；Updater 见 `CleanupPending` 立即失败、不恢复旧版、不 T10、保持关闭 | `Required_trial_audit_failure_blocks_T10_and_recovers_old_version`；`Health_audit_failure_after_trial_start_blocks_T10` | 已实现健康审计拒绝；**健康审计+真实 Release Pending 组合未构造** |
| C05 P5 唯一 token | `PluginInstanceRegistry` 新增 `PublishedRouteRecord(Instance, Material)`；`RegisterStarting` 即发布 Starting token；`PrepareReady` 在边界外构建完整 Ready 记录；`PublishPrepared(prepared, material)` 在同一个 registry 锁内替换 record/material/token；`RouteGate` 只读 `TryGetPublished` 并同时校验 instance txn/gen/rev/snapshotHash 与 material txn/hash；Host P5 不在边界前更新 runtime material，成功后更新，失败标记 faulted；RecoverReady 先真实 P3 `PrepareAsync` | 真实 Host 安装/更新/恢复；Debug/Release E2E 13 场景；`P2_063` Starting/Ready 门禁 | 已实现单 token 替换与 RouteGate 消费；**P4 后/P5 前的 RouteGate/page-hold/能力多入口拒绝缺少专门测试；P1/P5 kill、P3+T10b 双失败未测** |
| C06 AlreadyRunning 实际身份 | `PluginInstanceRecord` 增加 `TransactionId/SnapshotHash/ManifestHash`；Runtime Register 从真实 material 写入；Host AlreadyRunning 比较 registry 实际 txn/gen/revision/snapshotHash/manifest/package/ALC/process，而不只是当前权威 state | 既有真实 Host 恢复/更新路径 | 已实现；**同包同版不同 txn 的 A/B 迟到启动/失败/取消专用用例未写** |
| C07 历史事务恢复 | 旧实例已停的 `AbortPrepared` 与 `RecoverPrepared` 的恢复事务 ID 改为 `preTrialService.SourceTransactionId`，状态取合法源状态；PublishSequence 以 `start.TransactionId` 识别逻辑链；Awaiting/outcome 使用恢复后的 txn；operation 上下文与逻辑 txn 分离；State 已保持 marker 写入强绑定且不可篡改 | `Prepared_abort_awaiting_session_preserves_old_generation_and_pointer` 现断言 outcome/state txn 等于源 txn；marker 伪造写入拒绝测试 | 已修复旧已停分支；**T12 后原 RolledBack 真实导航、重复恢复、RT-041/042/044 未逐条命名** |
| 共享 handoff | Host 级 `_authorityHandoff` 串行同一 StoreRoot 的 Release/CAS/Reacquire，避免两插件交叉；短时重获失败仍由 `StateOwnershipLostException` 失败关闭并保留 durable 结果 | 既有并发/所有权测试；真实 Host 双插件未构造 | 已实现串行；**真实跨进程争用/重获失败未测** |

## 2. 回归与 E2E（唯一计数，不复用 R3 数字）

| 项目 | Debug | Release | 原始 TRX |
|---|---|---|---|
| Runtime 非 HostTab | 181/181 | 181/181（整包 180/181，`S3_R2_LateStartSuccess` 隔离重跑通过） | `E:\HIS.Portal-S5-R4-Lab\trx\debug-runtime.trx`、`release-runtime2.trx`、`release-flake.trx` |
| HostTab（含 S4 UI） | 13/13 | 13/13 | `debug-hosttab.trx`、`release-hosttab.trx` |
| State | 98/98 | 98/98 | `debug-state.trx`、`release-state.trx` |
| Packaging | 182/182 | 182/182 | `debug-packaging.trx`、`release-packaging.trx` |
| Unit | 64/64 | 64/64 | `debug-unit.trx`、`release-unit.trx` |
| S0 | 23/23 | 23/23 | `debug-s0.trx`、`release-s0.trx` |
| **合计** | **561/561** | **561/561**（含 1 次已知时序失败隔离重跑） | 不重复计数 |
| S5 专项 | **35/35** | 由全量覆盖 | `debug-s5.trx` |

- 真实 Windows x64 E2E：Debug **13/13**、Release **13/13**，全部 `ok=true`；Debug `e2e\debug-run\summary.json`，Release `e2e\release-run\summary.json`。
- `busy-dirty` 本轮是实际失败断言驱动的修复：改为 `navigateAfter=true` 后最初失败为 `GENERATION_MISMATCH`（旧实例 token 未随 Abort 恢复而 rebase），修复后实际导航 **Activated**。
- E2E kill 切点仍只有 after-T10、after-P4；未新增 P1/P5。

## 3. 门禁与 smoke（全部使用 R4 自己的 Release win-x64 publish）

| 检查 | 结果 | 证据 |
|---|---|---|
| G1–G5、DG-1 | PASS；G2/G3/G5 目录为 `E:\HIS.Portal-S5-R4-Lab\publish\host` | `E:\HIS.Portal-S5-R4-Lab\gates\*.json` |
| 19 负例 | 5（主）+ 6（G1 assets）+ 6（metadata）+ 2（构建强制），全 rejected | `gate-negative\...0b45b6f8`、`g1-assets\...a05daf3b`、`metadata-negative\...6dc45628`、`build-enforcement\...c70ae63b` |
| 实例隔离 | PASS（6 拒绝 + 2 mixed-case） | `instance-isolation-20261113-023408-a52cec89` |
| Windows smoke | **83/83 required，0 failed（100 checks）** | `E:\HIS.Portal-S5-R4-Lab\smoke\self-test.json` |
| 普通 Release 非生产入口 | 真实本地签名 v2：gen 2 / 2.0.0 / previousGood 1.0.0 / disabled=false | `E:\HIS.Portal-S5-R4-Lab\ordinary\store-final` |

## 4. 未关闭 / 缺证（不得据此宣称 R4 全部关闭）

1. C01 跨进程租约争用/重获失败未测；同 transactionId 双 Apply 只验证了租约层重复拒绝，没有真实并发双 Apply 全链路。
2. C02 真实 Runtime 持有 ALC、不可逆 Pending/迟到回调未注入；仅 fake Pending + 真实脏页拒绝。
3. C03 “登录在 `IsInteractive=false` 与 Awaiting CAS 之间”未确定性构造；依赖持久后主动触发 + E2E session-resume。
4. C04 健康审计失败 + Trial Release 真实 Pending 的组合未构造；只验证了审计失败拒绝与健康审计阻断 T10。
5. C05 P4 后/P5 前 RouteGate/page-hold/能力多入口拒绝没有专门失败先行用例；P1/P5 kill、P3+T10b 双失败、UP-105 就绪写失败未测。
6. C06 同包同版不同 txn/gen 的 A/B 迟到启动/失败/取消专用用例未写；只有既有真实 Host 更新/恢复。
7. C07 T12 后原 RolledBack 真实导航、重复恢复、RT-041a/b、RT-042、RT-044、旧包失信改选未逐条归档。
8. 共享 handoff 只做了 Host 级串行；无真实跨进程争用/重获失败。
9. 生产 PKI/撤销、ACL、真实断电、D10、FG-3、FG-5、S6、Candidate B、业务迁移均未验证。
10. Release 全量不是单次 561 连跑通过：一次已知 `S3_R2_LateStartSuccess` 时序失败，隔离重跑通过；不掩盖。

## 5. 源码清单

`docs/verification/S5-R4-SOURCE-MANIFEST.sha256`（工作树源码/项目/测试/脚本输入，不含清单自身），生成后校验 `manifest-bad=0`。
