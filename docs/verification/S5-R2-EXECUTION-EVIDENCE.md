# S5 R2 修复与验收执行证据

- 基线：`master` / `8be0d30f5e2330f016c29a3e3efc626ca041997c`（未 commit / push）
- 工作树：`F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal`
- 原始证据根：`F:\HIS.Portal-S5-R2-Lab`（保留 `F:\HIS.Portal-S5-R1-Lab`）
- 边界：仅签名中性插件、显式 `--nonproduction-lab`；未进入 S6；未使用生产 PKI/撤销/ACL、真实断电、格式/ABI 冻结、candidate B 或业务迁移。D-CONF-06/12 仍按 R1 记录，FG-5 仍待规格复审。

## 1. 逐项处置（R1-B01～B12）

| 编号 | 本轮代码处置 | 实际测试/证据 | 状态 |
|---|---|---|---|
| B01 事务/实例所有权 | `AbortPreparedAsync`、`SetAwaitingSessionAsync` 先校验调用方 txn id、generation、committed 版本/包；`PublishSequenceAsync` 校验 txn/generation/实例；`ExecuteT12Async` 新增 expected snapshot（gen/rev/txn/hash/state）精确校验；`StopFormalAsync` 只按 `alcId/version/localGeneration/packageHash` 完整绑定停止，拒绝按 plugin id 停止；Host close owner 改为 `(operationId, closeOwner)`，不同操作返回 conflict，Abort 只移除自己的 token | `P2_071.Concurrent_winner_during_trial_is_never_overwritten`、`Concurrent_winner_after_T10_is_not_rolled_back_by_T12`、`S5_R3` 三项真实 Host | 已改；未覆盖“B 已 Ready、A 迟到失败/取消”的专门真实屏障用例 |
| B02 Prepared 中止分支 | 旧实例仍存活：恢复历史 txn 并保留旧实例；旧实例已停：同 generation、`serviceReady=false`、`route=None`、`startPhase=Starting`、清 marker，再经旧包复验、冷启动、P1–P5；Trial/复验失败也走该分支；marker 校验 `SourceTransactionId/SourceSnapshotHash` 非空且不等于当前 Prepared hash；缺失/非法 marker fail closed | `Unhealthy_trial_aborts_prepared_and_keeps_old_version`（现断言 v1 重新发布）、`Pending_trial_release_blocks_formal_start_and_recovers_old_version`、`Prepared_marker_without_historical_source_identity_fails_closed`、`Prepared_marker_missing...` | 已改；`SourceSnapshotHash` 只证明“非当前”，State 未保留历史快照哈希供更强比对 |
| B03 依赖图与 T10/T12 原子性 | 新增 `StateStore.CommitWithPrecheck`：在同一 coordination/gate/store.lock 内读取全部 initialized 快照，执行纯内存证据比对后再 CAS；`DependencyRevalidator.BuildEvidenceAsync` 对缺失/非法已提交 manifest fail closed，不忽略；T10 使用该入口同时校验目标 txn/gen/rev/hash 和依赖身份/包/manifest 哈希 | `State` 98/98；T10 路径由 S5/E2E 覆盖 | **部分**：T12 仍用 expected chain + 重验，但未把 T12 的依赖证据放入同一 precheck；无“读图后/切换前依赖变化”专门失败先行测试 |
| B04 stop/drain | Host 只有在 `GateCloseStatus.Drained` 时继续；`ReopenedForOldVersion`/`KeptClosedByInvalidation`/timeout/cancel 全部失败关闭；`stop.Pending` 返回 Busy，禁止进入 Trial/T10；Trial release pending/timeout/error 现在返回失败并 T10b 恢复，不再进入 A5；`PluginTrialHost` 在观察弱引用前清空强引用，未回收则 Pending | `Trial_A_uses_restricted_context...`、`Pending_trial_release...`；E2E `busy-dirty` | 已改停止/回收判定；未做真实“ALC 永久挂起 + 迟到结果”注入 |
| B06 S4 操作租约 | 未在本轮把更新/恢复入口改为同一 `PluginOperationLease` 从入口持有到结束；Host StopGate 仍由 S4 `StopCoordinator` 获取租约，`StopFormalAsync` 精确停止使用独立租约 | 现有 S4 租约测试通过 | **未完成**；存在与 StopCoordinator 同操作租约的剩余风险 |
| B05/B10 会话 | `SetAwaitingSession` 保留旧指针/发布语义，只改 startPhase；正常路径在同进程返回 Awaiting；恢复路径按当前 txn 校验；P1/P4 前调用真实 `CheckServiceAsync` + 当前交互会话，P5 校验 session epoch/authorization/policy revision | E2E `session-wait`/`session-resume`；`S5_R3` | 部分：未新增“同进程 Awaiting 后仅靠正常 login 事件恢复”测试；T12a 未持锁等待会话已按 R1 语义 |
| B07/B08 路径/来源/内存字节 | 暂存前校验 canonical plugin id、canonical version、禁止分隔符/`..`；先 `ValidatePathSecurity` 再创建 staging；新增 `UpdateSourcePolicy`：本地文件必须显式非生产允许，网络只允许显式 HTTPS origin，明文/未配置 HTTPS fail closed（重定向仍禁用）；`VerifiedPackage.ReadVerifiedFileBytes` 从同一份签名校验内存包读取执行字节，Trial 与 formal provider 均改用该字节，磁盘仅做清单/哈希核对 | 新增 `Local_package_requires...`、`Plaintext_and_unconfigured_https...`（2 例）、`Noncanonical_or_traversing_versions...`（3 例）；E2E 本地包 | 已改；未连接真实 HTTPS 服务器做重定向/证书测试 |
| B09 P5 | `RouteCommitBoundary.PublishInMemory` 在 S4 同一 `_sync` 内校验真实 `VerifiedRouteState`、实例完整绑定、session binding/auth、policy revision，然后执行内存 swap；Host Publish 先读取真实权威快照，与 view 的 gen/rev/txn/hash/版本/包/manifest/phase 全量比对，不再合成快照；P5 消费者要求 Ready + Published + 本地许可 | `S5_R3` 两例真实 Host；E2E 13 场景 | 部分：P4 后重启的 Recovery 仍直接冷启动/P5，未显式再执行 P3 `PrepareAsync`；无 P3 失败+T10b 失败组合专门测试 |
| B11 写后重获 | `CommitAsync` 区分“durable 已提交”与“权威重获失败”：重获失败抛 `StateOwnershipLostException`（携带实际 gen/rev/txn/hash），调用方不再继续激活/发布/T10，不尝试覆盖赢家 | `S5_R3.Shared_ownership...`；无专门“提交后重获失败”注入 | 已改异常/停止路径；未做跨进程真实重获失败用例 |
| B12 故障钩子/审计 | `FaultHook` 仅在 `S5_TEST_HOOKS` 编译符号 **且** `HIS_PORTAL_S5_FAULT_HOOK=1` 时可触发；普通 Release 构建不含符号；E2E 脚本显式两者开启。Trial 审计失败改为拒绝（不再吞错） | Release E2E 使用 `-p:S5TestHooks=true` + env；普通 Release 回归无符号 | 已改钩子；未新增普通非生产 CLI 更新入口（更新仍由 scenario runner 驱动） |

## 2. 测试与真实 E2E 计数

| 配置 | 结果 | 原始 TRX |
|---|---|---|
| Debug 全量 | **553/553**（Runtime 186 = 173 非 HostTab + 13 HostTab；State 98；Packaging 182；Unit 64；S0 23） | `trx\r2-runtime-nonui.trx`、`r2-hosttab.trx`、`r2-s4ui2.trx`、`r2-state.trx`、`r2-packaging.trx`、`r2-unit.trx`、`r2-s0.trx` |
| Release 全量 | **553/553**（Runtime 173 + HostTab 13；State 98；Packaging 182；Unit 64；S0 23）。`S3_R2_LateStartSuccess...` 在整包中失败 1 次，隔离重跑通过，随后 HostTab 通过；非全量一次通过 | `trx\r2-release-*.trx`、`r2-release-flake.trx` |
| S5 专项 | **27/27**（R1 19 + 本轮新增 8 个用例/案例） | `trx\r2-s5-final.trx` |
| 真实 Host Windows x64 E2E | Debug **13/13**、Release **13/13**（首装、更新、session wait/resume、busy dirty、formal fail、first-install fail、after-T10/P4 kill+recover） | Debug：`e2e\debug-run\summary.json`；Release：`e2e\release-run\summary.json`；结果 JSON、截图、日志在同目录 |

失败先行说明：新增的本地源策略、路径穿越、marker 非法、Trial pending 用例在修复前分别以 `CandidateMissing`/`Candidate`/“仍发布 v1 或不失败”方式失败，修复后通过；本轮未保留每次红测的独立 TRX（仅在开发过程观察），不把开发期失败冒充归档证据。

## 3. 门禁、隔离与 smoke

| 检查 | 结果 | 证据 |
|---|---|---|
| G1–G5、DG-1 | PASS（G1 assets=19；G2/G3 47 managed；G4 121 files；G5 64 files） | `gates\*.json` |
| G2/G3/G5 的 publish 目录 | 因 R2 磁盘不足，使用 **R1 publish**（`F:\HIS.Portal-S5-R1-Lab\publish\host`）验证；R2 源码门禁 G1/G4/DG-1 为本轮 | 已如实记录，非 R2 新建 publish |
| 负门禁 | 5/5 rejected（G2/G3/G4/G5/DG-1） | `gate-negative\20261112-235820-185d7f54` |
| 构建强制 | G4 build、G5 publish 均 rejected（`ForbiddenBusinessString`/`ForbiddenPublish`） | `build-enforcement-20261113-000010-7b0549b9` |
| 实例隔离 | PASS（6 个 junction/path 拒绝 + 2 个 mixed-case 正常） | `instance-isolation-20261113-000245-c3b39c0b` |
| Windows smoke | **83/83 required，0 failed，共 100 checks** | `smoke2\self-test.json` |

## 4. 仍未关闭 / 未实测

1. **B06 操作租约**：更新/恢复入口未从入口持有 S4 同一 `PluginOperationLease`；与 `StopCoordinator` 的租约边界仍未合并，属于已知缺口。
2. **B03 T12**：T10 已有原子依赖 precheck；T12 只做 expected chain 与重验，未把依赖图证据放进同一提交 precheck，也缺“读图后切换前依赖变化”的真实测试。
3. **B09 P4 后重启**：Recovery 冷启动后直接 P5，未强制再执行 P3 `PrepareAsync`；缺 P3 失败且 T10b CAS 失败、T10b 成功回滚、P4/P5 前后 kill 的组合用例。
4. **B01 真实屏障**：缺“B Ready、A 迟到失败/取消”的真实 Host 屏障测试；缺 B Prepared、T10b 后竞争的真实跨进程用例。
5. **B11 跨进程**：缺真实跨进程共享读→独占写→共享读重获失败用例。
6. **B05 同进程会话**：Awaiting 后仅靠正常 login 事件恢复未新增自动化；现有 E2E 使用显式 resume。
7. **B12 普通更新入口**：普通非生产 CLI 更新入口未新增，更新仍由 scenario/fault 场景驱动。
8. 生产 PKI/撤销、ACL、真实断电、D10、FG-3、FG-5、candidate B、业务迁移均未验证；不得据此宣称生产可接受。
9. Release 全量不是单次 553 连跑通过：一次已知时序 flake 隔离重跑通过；其余 Release 分组通过。

## 5. 源码清单

`docs/verification/S5-R2-SOURCE-MANIFEST.sha256`（39 个本轮源码/测试/脚本输入，不含清单自身）。

清单 SHA-256：`99B3AE9C76343C101C2EEB986ECAC478386C8F768990062793FD2AF50E247ECC`。
