# S5 R8 FINAL 网页独立复审记录

- 会话：`https://chatgpt.com/c/6af58d6b-fc84-83ea-8efc-aecd386abaf4`
- 结论：**HIS.Portal-S5-R8-FINAL_SOURCE_REVIEW_PASS**
- 范围：源码/证据只读复审；**不是生产批准**。
- 本轮不声称网页对补强后源码重新复审；网页实读记录针对补强前快照，补强后仅测试文件变化，需由复审方按新清单复核。

## 网页实读摘要

- R7-B 两个阻断项已关闭。
- B2～B6 核心通过。
- 未发现源码安全阻断。
- 网页实读 `tests/HIS.Portal.Tests.Runtime/S5_R3_HostIntegrationTests.cs` 约 884–954 行，指出 B6 正例只有 `TryGetPublished(... out _)`、`newRuntime` 被 discard，未实际比较旧/新 ALC。
- 该指正正确；此前 B6 证据的“已比较 AlcId”表述已更正，并已补强测试（仅测试文件）。

## 补强后的实读位置

- `S5_R3_HostIntegrationTests.cs:919-935`：旧 T12 RolledBack Published record/binding/ALC 捕获，旧 Host dispose 后 GC 断言旧 ALC 死亡。
- `S5_R3_HostIntegrationTests.cs:952-965`：新 Host 真实 RecoveryRunner 后新 binding/Published record/ALC 捕获，断言 fresh 实例/Material/collectible ALC。
- 原 txn/gen/RouteGate/repeat no-op 断言保留。

## 真实/fake 边界

- 真实：HostUpdateHost、StateStore/CAS、T12/T10b、真实签名包、RecoveryRunner、RouteGate、真实 ALC。
- fake：B2 的 formal 故障由 `S5FakeHost` 触发；其 State/verifier/CommitWithPrecheck 为真实实现。
- B6 Trial/Recovery 使用真实 Host/Trial ALC；B6 revocation 是真实 verifier 的 fallback 禁用，不等于动态撤销文档更新。

## 仓外 raw

- E 盘 TRX/raw 由主协调复核，网页复审不是对仓外 raw 的重新统计。
- 历史 R7-A raw 已被 R7-B 覆盖；该事实保留在最终证据。

## 边界

- 网页结论不是生产批准；S6、生产 PKI/ACL、真实断电、业务迁移、FG-5 等仍未覆盖。
- **历史状态**：本条原审查时未 commit / push；后续已本地提交 `7527d264c52fa1e5f823b6e6d1f7ac5de04de2e8`，**未 push**。


## DELTA_PASS 归档（2026-11-13）

- 网页原会话裁定：**HIS.Portal-S5-R8-FINAL-B6_DELTA_REVIEW_PASS**，维持 **SOURCE_REVIEW_PASS**。
- 网页实读当前 B6 区域约 884–1007（当前方法实际 884–989，1007 附近已到 B5 起始）：
  - 旧 ALC 弱引用死亡断言；
  - 新 `PublishedRouteRecord` 与新 `Material` 的 `NotSame`；
  - 新 ALC collectible 解析与存在；
  - 原 txn/generation/RouteGate/repeat no-op 保留。
- 网页确认：真实 ALC 生命周期比跨 Host `AlcId` 数字更正确；test-only delta 不需要重跑 580/E2E/publish/gates。
- 网页**未独立重算仓外 raw/manifest**；由主协调本地逐项核对。
- 本地不可变归档：`S5-FINAL-B6-ASSERTION-SOURCE-MANIFEST.sha256`，字节复制，SHA-256 `E562D115D8222727E4767FD296C124A4FA14A86A19C1CDB7AD2ACEDBA2C6D7FB`；旧 `S5-R8-B6-SOURCE-MANIFEST.sha256` 保留 `F9885FBDC6508F73DFB61B53AC80502742BD390DFE36EBED258D75B58B922F62`。逐项 diff 仅 `tests/HIS.Portal.Tests.Runtime/S5_R3_HostIntegrationTests.cs`。
- 网页唯一剩余为两份清单独立归档与状态更新，不是源码缺陷。


## 归档核验（2026-11-13 文档收口）

- 网页实读确认两份清单均为 **48 unique、顺序一致**；仅第 46 行测试文件 hash 从 `37d4c1ee` 变为 `12b183ac`，其余 **47 项完全一致**。
- 旧：`S5-R8-B6-SOURCE-MANIFEST.sha256` SHA-256 `F9885FBDC6508F73DFB61B53AC80502742BD390DFE36EBED258D75B58B922F62`。
- 新：`S5-FINAL-B6-ASSERTION-SOURCE-MANIFEST.sha256` SHA-256 `E562D115D8222727E4767FD296C124A4FA14A86A19C1CDB7AD2ACEDBA2C6D7FB`（当前 `S5-FINAL-SOURCE-MANIFEST.sha256` 同 hash）。
- 网页表示本次文件名纠正后可给 **HIS.Portal-S5_ARCHIVE_CLOSE_DONE**；在网页再次实读前，本文不提前声称网页已无保留 DONE。
- 本地提交：`7527d264c52fa1e5f823b6e6d1f7ac5de04de2e8`（未 push）。
