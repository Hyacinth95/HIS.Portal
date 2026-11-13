# S5 R6 S01 共同准入修复与故障验收证据

- 基线：`master` / `8be0d30f5e2330f016c29a3e3efc626ca041997c`（未 commit / push）
- R6 原始结果：`C:\HIS.Portal-S5-R6-Lab`（TRX、E2E、publish、smoke、gates）；构建缓存复用 `E:\HIS.Portal-S5-R4-Lab\artifacts`（R6 `artifacts` 为 junction）
- R1–R5 原始目录保留，未覆盖
- 边界：仅签名中性插件、显式 `--nonproduction-lab`；未进入 S6/生产 PKI/ACL/断电/ABI/Candidate B/业务迁移。

## A. S01 共同准入（已实现并实测）

### 实现
- 新增 `PublicationCheckResult` / `PluginRuntime.CheckPublicationAsync`：S5 下每次检查都通过 `AuthorityReader`（Host S5 composition 绑定 `security.Authority.ReadAsync`）读取当前 shared Store ownership，并要求：
  - 同一 `PublishedRouteRecord` 为 Ready，ALC、local generation、version、package 精确匹配调用方实例；
  - token txn/gen/rev/snapshot hash/version/package/manifest hash 与权威 snapshot 逐项一致；
  - snapshot 未 disabled、非 AwaitingSession、RoutePublication=Published、ServiceReady=true；
  - `SessionBinding` 仍是当前会话（page-hold/能力原始绑定）。
- `AcquirePageHoldAsync`、`RevalidatePageHoldAsync`（权威 I/O 前后各一次）、`RuntimeCapabilityPort.InvokeAsync`（策略审计 await 前后各一次）使用同一 witness。
- S5 的 `IsPublishedTokenCurrent` 已禁止 raw `Registry.TryGet` fallback；fallback 仅在 `RequireP5PublicationToken=false` 的 S3/S4 兼容组合保留。
- Host S5 composition 已接 `runtime.AuthorityReader = security.Authority.ReadAsync`；S5 测试 harness 同接。
- `RouteGate`/`RouteCommitBoundary` 继续消费同一 `PublishedRouteRecord`；P5 仍为锁内一次指针替换。

### 实际测试
- `S01_authority_release_denies_page_capability_and_route_until_exact_reacquire`（真实 HostSecurityComposition/Runtime/Registry/CapabilityProxy）：
  - 正常 Ready + authority 时 page hold 成功；
  - `ReleaseStoreOwnership()` 后 page hold 抛 `AUTHORITY_UNPROVEN`、真实 capability 返回 `AUTHORITY_UNPROVEN`、RouteGate 拒绝；
  - `ReacquireStoreOwnership()` 且权威未变后 page hold 恢复；
  - 释放期间另一写入改变 A 的 revision 后重获：page hold 与 capability 均拒绝（`PUBLICATION_IDENTITY_MISMATCH` 或 provider 的 no-longer-authoritative）。
- 真实 Debug/Release E2E 13/13 通过，普通 Host 真导航最终边界仍工作。
- 未实证：审计 await 中途 authority/session 改变的专门屏障；原 session epoch 变化后的旧 hold；受策略允许的真实 fixture capability 的“先允许后失效”路径。现有测试用真实 proxy，但 capability 在 S01 负例中先被 authority 拒绝。

## B. 实际故障证据

### B1 进程 kill/restart
- 已实际运行并保留（R6 E2E）：
  - `kill-after-t10` → 真实进程 kill → `recover-after-t10` 重建实例/gate 并导航 v2；
  - `kill-after-p4` → 真实进程 kill → `recover-after-p4` 重建实例/gate 并导航 v2。
- 代码新增 `after-p1`、`before-p5`、`after-p5` 三个 test-only 切点（`S5_TEST_HOOKS` + `HIS_PORTAL_S5_FAULT_HOOK=1` 双门），普通 Release 不编译。
- **未实际运行**：P1 后/P2 前 kill、P5 前/后 kill、P3+T10b 双失败 kill/restart。未把新增切点计为通过。

### B2 T12 依赖漂移
- 未新增确定性“锁外 evidence 已读、提交前跨插件合法写”的 T12 调用链屏障。现有 `DependencyRevalidator.CheckSnapshots`/State precheck 测试不能替代。R6 未实证。

### B3 durable T10 后跨进程 Reacquire 失败
- B03 的 finally 已保留；R6 未新增“合法写入完成/重获前另一进程短时持有权威锁”的双进程证据。未实证。

### B4 同版同包不同 txn B Ready / A 迟到
- 未新增真实正式启动 + 精确停止接口的 A/B 专用测试。未实证。

### B5 登录抢在 IsInteractive=false 与 Awaiting CAS 之间
- R5 的通知顺序未改；R6 未新增“通知在持操作 lease 时 Busy/丢事件”的确定性测试，也未实现 finally 后重触发。未实证；R5 的 session-resume E2E 不能替代该竞态。

### B6 健康审计+真实 Trial Pending、真实 AutoStop 交错、RolledBack 导航/重复恢复
- 未新增。R5 的审计有界、no-wait 原语测试保留，但不能替代真实 ALC/worker 交错。未实证。

## C. 最终正常回归

| 项目 | Debug | Release | 原始 TRX |
|---|---|---|---|
| Runtime 非 HostTab | **186/186** | **186/186** | `C:\HIS.Portal-S5-R6-Lab\trx\r6-debug-runtime.trx` / `r6-release-runtime.trx` |
| HostTab | 13/13 | 13/13 | `debug-hosttab.trx` / `release-hosttab.trx` |
| State | 98/98 | 98/98 | `debug-state.trx` / `release-state.trx` |
| Packaging | 182/182 | 182/182 | `debug-packaging.trx` / `release-packaging.trx` |
| Unit | 64/64 | 64/64 | `debug-unit.trx` / `release-unit.trx` |
| S0 | 23/23 | 23/23 | `debug-s0.trx` / `release-s0.trx` |
| **合计** | **566/566** | **566/566** | |

注：Runtime TRX 已复制到 C 盘 R6 目录；HostTab 与 Runtime 串行执行，避免 R5 早期并行 UI 污染。

- 真实 Windows E2E：Debug **13/13**、Release **13/13**，`C:\HIS.Portal-S5-R6-Lab\e2e\{debug-run,release-run}`，全部 `ok=true`。
- 早期 R5 的 167/185、0/13 失败记录保留，不作为 R6 结论。

## D. 门禁/smoke/普通入口

| 检查 | 结果 |
|---|---|
| G1–G5、DG-1 | PASS（`C:\HIS.Portal-S5-R6-Lab\publish\host`） |
| 19 负例 | 5+6+6+2 全部 rejected（`gate-negative\20261113-053609-32320878`、`g1-assets\20261113-053616-d5f17cee`、`metadata-negative\20261113-053618-953ce442`、`build-enforcement\20261113-053628-3dbc7e9f`） |
| 实例隔离 | PASS（`instance-isolation-20261113-053342-9a92fcd3`） |
| Windows smoke | **83/83 required，0 failed（100 checks）**，干净目录 `C:\HIS.Portal-S5-R6-Lab\smoke2\self-test.json`；首次在含旧 `host.json` 的 `smoke` 目录测得 1 项 `second-instance-does-not-bootstrap-primary` 失败，已保留并改用干净目录重跑 |
| 普通 Release CLI | gen2/2.0.0/previousGood 1.0.0/disabled=false（`ordinary\store-final`） |

G9/G14/G16：R6 只改 Runtime/Updater/Host 构建输入，未重跑 S4 设计对照；R5 的 G9/G14/G16 结果不能自动等同 R6，若需 R6 对照需另跑。

## E. 未完成/未实证
- B1 的 P1/P5 kill、P3+T10b 双失败未运行。
- B2–B6 全部未新增确定性运行证据。
- A 的审计中 authority/session 变化、原 session epoch 旧 hold、策略先允许后失效未单独构造。
- 生产 PKI/ACL/断电/FG-3/FG-5/S6/Candidate B/业务迁移未验证。

## F. 源码清单

`docs/verification/S5-R6-SOURCE-MANIFEST.sha256`（全变更源码/项目/测试/脚本，不含清单自身），生成后 `manifest-bad=0`。
