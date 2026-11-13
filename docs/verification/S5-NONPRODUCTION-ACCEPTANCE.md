# S5 非生产验收结论

状态：**S5 非生产验收通过**（网页独立复审 SOURCE_PASS + B6 DELTA_PASS）。
**不是生产批准，不进入 S6。**

## 复审结论

- `HIS.Portal-S5-R8-FINAL_SOURCE_REVIEW_PASS`（原会话 `6af58d6b-fc84-83ea-8efc-aecd386abaf4`）。
- `HIS.Portal-S5-R8-FINAL-B6_DELTA_REVIEW_PASS`（test-only 补强后）。
- 网页结论不是生产批准；网页未独立重算仓外 raw/manifest，由主协调本地核对。

## 范围

- S5 更新链：T10a/Trial/T10b/T12/P1–P5。
- P2-070～073：Staging/Trial、事务更新、回滚/恢复、并发与所有权相关回归。
- 关键协议：AwaitingSession CAS、operation lease、T12 原子 precheck、PublishedRouteRecord/RouteGate、RecoveryRunner 冷恢复、Store ownership、单实例 ALC。
- 证据：
  - `S5-FINAL-EXECUTION-EVIDENCE.md`
  - `S5-R8-B2-EXECUTION-EVIDENCE.md`、`S5-R8-B5-EXECUTION-EVIDENCE.md`、`S5-R8-B6-EXECUTION-EVIDENCE.md`
  - `S5-R8-FINAL-CHATGPT-REVIEW.md`
  - 清单（新旧并列）：完整验收旧冻结 `S5-R8-B6-SOURCE-MANIFEST.sha256`（F9885F...）、当前 `S5-FINAL-SOURCE-MANIFEST.sha256`（E562D...）、B6 delta 独立归档 `S5-FINAL-B6-ASSERTION-SOURCE-MANIFEST.sha256`（E562D...）

## 检查表

| 项 | 结果 |
| --- | --- |
| Debug 全量 | 580/580，0 failed/skip |
| Release 全量 | 580/580，0 failed/skip |
| normal E2E Debug/Release | 各 13 scenario（含 2 kill/recover），exit 0 |
| fault-only | 16 JSON + 4 kill，UP120 仅安全禁用 |
| G1–G5/DG-1 | 6/6 |
| 19 负例 | 19/19 rejected |
| 实例隔离 | 7/7 |
| smoke | 100 checks / 83 required / 83 pass |
| ordinary no-hooks CLI | v1→v2 Published、导航 Opened |
| B6 test-only 补强 | Debug/Release 各 1/1；Host 集成组各 23/23 |

## 输入/清单

- 完整验收旧冻结输入 `S5-R8-B6-SOURCE-MANIFEST.sha256`：`F9885FBDC6508F73DFB61B53AC80502742BD390DFE36EBED258D75B58B922F62`，48 项。
- 当前新清单 `S5-FINAL-SOURCE-MANIFEST.sha256` 与 B6 test-only 后不可变归档 `S5-FINAL-B6-ASSERTION-SOURCE-MANIFEST.sha256`：`E562D115D8222727E4767FD296C124A4FA14A86A19C1CDB7AD2ACEDBA2C6D7FB`，48 项。当前清单不称“旧”。
- 逐项 diff：仅 `tests/HIS.Portal.Tests.Runtime/S5_R3_HostIntegrationTests.cs`；无生产实现变化。
- 580/E2E/publish/gates 属于旧冻结输入；仅 B6 与 Host 组在 delta 后重跑，网页确认无需重跑全量。

## 非生产边界

- 仅签名中性插件与显式 `--nonproduction-lab`；无生产 PKI/ACL、真实断电、格式/ABI 冻结、业务迁移。
- **S6 未开始/未覆盖。**
- **FG-5 未冻结；D-CONF-06/12 仍冲突未冻结。**
- UP120 的 `Disabled=true/Failed` 是安全禁用，**不是恢复旧版 v1**。
- B2 formal 故障由 `S5FakeHost` 触发；B6 revocation 为 fallback 禁用，不等于动态撤销文档更新。

## 历史 raw 披露

- Release 首次 1 个 timeout 失败的 `runtime-non-ui.trx` 已被同名重跑覆盖，未保留；不能称保留。
- R7-A raw 已被 R7-B 覆盖；R7-B/7C 保留。
