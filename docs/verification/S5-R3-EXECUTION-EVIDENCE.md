# S5 R3 聚焦修复执行证据

- 基线：`master` / `8be0d30f5e2330f016c29a3e3efc626ca041997c`（未 commit / push）
- 工作树：`F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal`
- 原始证据：`F:\HIS.Portal-S5-R3-Lab`；R1/R2 原始目录保留
- 边界：仅签名中性插件、显式 `--nonproduction-lab`；未进入 S6；未使用生产 PKI/撤销/ACL、真实断电、格式/ABI 冻结、Candidate B、业务迁移。D-CONF-06/12 仍待规格确认。

## 1. F01～F10 实际处置

| 项 | 代码处置 | 本轮实际验证 | 状态 |
|---|---|---|---|
| F01 共享操作租约 | `IPluginStopGate.BeginOperationAsync/EndOperationAsync`；Host 持有真实 `PluginLeaseService.AcquireOperationAsync`；Apply、RecoveryRunner.Recover/Resume 从入口持有到 finally；首装同样持有；Awaiting 持久化后 finally 释放；StopGate 用 `StopUnderHeldOperationAsync`/`StopExactUnderHeldOperationAsync`，不重复获取；新增 `EnterStopUnderHeldOperationAsync`，保留 Drained/占用/后台工作检查 | 真实 Host：`Busy_shared_operation_lease_blocks_update_without_touching_state`、`Other_plugin_operation_lease_does_not_block_this_update`、`Real_host_stops_old_instance_and_updates_v1_to_v2`；Debug/Release E2E 的更新/恢复 | 已实现并验证同/异插件；未做跨进程租约竞争 |
| F02 T12 原子依赖 | `VerifyFallbackAsync` 返回 `DependencyEvidence`；T12 CAS 使用 `CommitWithPrecheck`，锁外构建证据、锁内同时校验目标 txn/gen/rev/hash 与全部已提交依赖身份/包/manifest；无证据 fail closed；precheck 拒绝后清空/禁用，不覆盖赢家；T10 precheck 失败改走 `AbortPrepared` 恢复旧版 | `T12_fallback_awaiting...`；既有并发赢家测试；`S5` 33/33 | 代码已实现；**缺“读图后/切换前依赖漂移”专门失败先行用例**，T12 原子拒绝仍由代码审查确认 |
| F03 T12/恢复 Awaiting | `ExecuteT12Async`、`RecoverPreparedAsync`、旧实例已停的 `AbortPreparedAsync` 均在 `!Started` 前处理 `AwaitingSession`：保留旧指针/历史状态，完整 owned snapshot CAS 只改 startPhase，不误禁用、不再次 T12 | `T12_fallback_awaiting_session_keeps_old_pointer_without_disabling`、`Prepared_abort_awaiting_session_preserves_old_generation_and_pointer` | 已实现并验证 |
| F04 正常登录事件 | `ResumeAwaitingAsync` 以持久 `AwaitingSession` 自发现；`ResumeAllAwaitingAsync` 登录时扫描；Host 记录登录恢复 Task，`RecoverAsync/ResumeAwaitingAsync` 等待它，避免先登录后登记丢事件与重复 T12；普通 Apply 的 Awaiting 由 finally 释放租约 | Debug/Release E2E `session-wait` + `session-resume` 全通过；普通 Release CLI 登录后应用更新 | 已实现；会话过期/权限撤销未专门注入 |
| F05/F06 P5 | `PluginInstanceRegistry.PrepareReady` 在边界外构建完整 Ready 记录；`PublishPrepared` 在 S4 `PublishInMemory` 内只做一次记录替换（幂等 Ready 返回 Ok）；Host 先读真实权威快照、校验实例/session/auth/policy，材料刷新在边界外；OpenGate/close owner 在 P5 成功后处理；RecoverReady 先执行真实 P3 `PrepareAsync`，失败持续拒绝、不发布 | 真实 Host 更新/恢复；Debug/Release E2E 全部 13 场景 | 已实现预构建与单次注册表替换；**仍未把 RouteGate 的可见发布指针完全改为该记录本身**，属于剩余结构风险；P1/P5 kill、P3+T10b 双失败未测 |
| F07 审计 | `AuditAsync` 返回真实 `AuditWriteResult.Written`；异常/非 Written 均 false；Trial start 审计失败拒绝初始化，health 审计失败立即释放 Trial 并拒绝；不再吞错 | `Required_trial_audit_failure_blocks_T10_and_recovers_old_version`（真实 Host + failing sink） | 已实现并验证 |
| F08 AlreadyRunning | Host 仅在真实绑定 + 当前权威快照 txn/gen/rev/hash/版本/包/manifest/service/route/phase/registry 进程与 ALC 全部一致时返回 `AlreadyRunning`；否则 `STALE_INSTANCE`，不再复制请求参数 | 既有真实 Host 幂等路径；E2E 多次启动恢复 | 代码已实现；**缺 A/B 同包不同 txn 的专门用例** |
| F09 历史 marker | StateStore 在真实 Prepared CAS 锁内强制 `preTrialService` 源字段逐项等于当时旧权威（gen/version/package/manifest/txn/state/service/route/snapshotHash）；后续不可篡改，仅允许 Committed/RolledBack 后清除 | `Prepared_marker_without_historical_source_identity_fails_closed` 改为断言伪造 marker 在写入时被 `RECOVERY_CONFLICT` 拒绝；既有 matching marker 恢复通过 | 已实现强绑定；RT-041a/b、RT-042、RT-044 未逐条命名归档 |
| F10 StopGate 三态 | `StopGateDisposition` 区分 Stopped/OldInstanceReady/UnloadPending/Refused；Host pending 返回 `StopUnloadPending`；Updater 对 Pending 不 Trial/T10、不 Abort 恢复历史 Published，保持 Prepared 与关闭 gate | `Pending_old_unload_is_not_treated_as_restorable_published_state` | 已实现；真实 ALC 持有 + 迟到回调未注入 |
| P2-073 普通入口 | `--apply-package/--apply-version/--neutral-session`；`HostS5Composition.QueueUpdate` 在真实登录事件调用同一 `PluginUpdater`，无 scenario/fault hook；Release 构建不含 `S5_TEST_HOOKS` | 普通 Release `win-x64` Host，真实本地签名 v2 包：**gen 2 / committed 2.0.0 / previousGood 1.0.0 / disabled=false**，证据 `ordinary\store-final`、`ordinary\diag-final` | 已完成一次现场演练；结果 JSON 未单独导出，状态文件为证 |

## 2. 回归与 E2E 计数

| 项目 | Debug | Release | 原始 TRX |
|---|---|---|---|
| Runtime 非 HostTab | 179/179 | 179/179 | `debug-runtime.trx` / `release-runtime.trx` |
| HostTab（S3 UI） | 13/13 | 13/13 | `debug-hosttab.trx` / `release-hosttab.trx` |
| State | 98/98 | 98/98 | `debug-state.trx` / `release-state.trx` |
| Packaging | 182/182 | 182/182 | `debug-packaging.trx` / `release-packaging.trx` |
| Unit | 64/64 | 64/64 | `debug-unit.trx` / `release-unit.trx` |
| S0 | 23/23 | 23/23 | `debug-s0.trx` / `release-s0.trx` |
| **合计（不重复计数）** | **559/559** | **559/559** | R2 的 4 个 S4 UI 已包含在 179 内 |
| S5 专项 | **33/33** | 由全量覆盖 | `s5-r3-final.trx` |

- Debug/Release E2E：各 **13/13**，`ok=true`。Debug：`e2e\debug-run\summary.json`；Release：`e2e\release-run\summary.json`。
- 本轮 Release 全量一次通过，无 R2 的 `S3_R2_LateStartSuccess` 失败重跑。
- E2E 仍为 after-T10 / after-P4 两个 kill 切点；P1/P5/P3 切点未新增。

## 3. 门禁、隔离与 smoke

| 检查 | 结果 | 证据 |
|---|---|---|
| G1–G5、DG-1 | PASS（使用 **R3 Release win-x64 publish**） | `gates\*.json`；publish=`publish\host` |
| 负门禁合计 19 | 5（G2/G3/G4/G5/DG-1）+ 6 G1 assets + 6 metadata + 2 构建强制，全部 rejected | `gate-negative\20261113-011349-7040f6a3`、`g1-assets-20261113-011401-fe53946b`、`metadata-negative-20261113-011410-58bbe0f0`、`build-enforcement-20261113-011422-6d15f900` |
| 实例隔离 | PASS（6 拒绝 + 2 mixed-case） | `instance-isolation-20261113-011458-590abb13` |
| Windows smoke | **83/83 required，0 failed（100 checks）** | `smoke\self-test.json` |
| 发布隔离 | G5 正常 publish PASS；预置 `HIS.Portal.App.dll` 时 publish 失败并报 `ForbiddenPublish` | 同上 |

## 4. 未关闭 / 未实证

1. **F02**：缺“双重依赖漂移/T12 原子拒绝/旧版失信改选”专门失败先行测试；T12 证据 precheck 仅由代码路径与全量回归覆盖。
2. **F05/F06**：P5 已是边界内一次 `PublishPrepared` 注册表替换，但 RouteGate 仍经注册表消费；未把公开发布记录本身做成唯一指针。P1/P5 前后 kill、P3 失败且 T10b 失败、就绪写失败未测。
3. **F01**：只验证同进程租约互斥/异插件隔离；跨进程操作租约竞争、跨进程重获失败未测。
4. **F08**：A/B 同包不同 txn、B Ready 后 A 迟到启动/失败/取消未专门写用例。
5. **F09**：RT-041a/b、RT-042、RT-044 未逐条命名，只覆盖 matching marker、伪造 marker 拒绝、缺失 marker fail closed。
6. **F10**：真实 Runtime 持有 ALC/不可逆停用/迟到回调未注入；仅 fake Pending 用例。
7. **F04**：会话过期/权限撤销后不进入 T10 未专门注入。
8. 生产 PKI/撤销、ACL、真实断电、D10、FG-3、FG-5、S6、Candidate B、业务迁移均未验证，不得据此作生产结论。
9. 普通 Release 入口现场演练后进程被显式终止（窗口应用），未做优雅退出审计归档；状态与产物已保留。

## 5. 源码清单

`docs/verification/S5-R3-SOURCE-MANIFEST.sha256`（完整工作树源码/项目/测试/脚本输入，不含清单自身）。生成后已校验 `manifest-bad=0`。
