# S5 最终非生产验收执行证据

- 仓库：`F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal`
- 基线：`8be0d30f5e2330f016c29a3e3efc626ca041997c`；原始验收时未 commit / push，后续已本地提交 `7527d264c52fa1e5f823b6e6d1f7ac5de04de2e8`，**未 push**。
- 唯一 Lab：`E:\HIS.Portal-S5-Final-20261113-Lab`；TEMP/TMP 均在 E。
- 完整验收时冻结输入：`S5-R8-B6-SOURCE-MANIFEST.sha256`，**48 项，0 不匹配**，SHA-256 `F9885FBDC6508F73DFB61B53AC80502742BD390DFE36EBED258D75B58B922F62`；之后仅 B6 test-only delta，见下节。当前新清单为 `S5-FINAL-SOURCE-MANIFEST.sha256`（E562D...），独立归档为 `S5-FINAL-B6-ASSERTION-SOURCE-MANIFEST.sha256`。
- **本文件不声称网页独立复审通过，也不替代复审。**



## 0. 2026-11-13 冻结后精度补强（仅测试）

- 完整验收旧冻结输入 `S5-R8-B6-SOURCE-MANIFEST.sha256`：48 项，SHA-256 `F9885FBDC6508F73DFB61B53AC80502742BD390DFE36EBED258D75B58B922F62`。
- 当前新清单 `S5-FINAL-SOURCE-MANIFEST.sha256` 与独立归档 `S5-FINAL-B6-ASSERTION-SOURCE-MANIFEST.sha256`：48 项，SHA-256 `E562D115D8222727E4767FD296C124A4FA14A86A19C1CDB7AD2ACEDBA2C6D7FB`。
- 逐文件比对：仅 `tests/HIS.Portal.Tests.Runtime/S5_R3_HostIntegrationTests.cs` 变化，无生产实现变化。
- 新增实测：B6 正例显式捕获旧 T12 RolledBack Published record/binding/ALC 弱引用，dispose 后 GC 确认旧 ALC 死亡；新 Host `RecoveryRunner` 后捕获新 binding/Published record/ALC，断言 fresh 实例与 Material，且保留原 txn/gen/RouteGate/repeat no-op。`AlcId` 为每 Runtime 本地序号，跨 Host 可能重置，未用数字差作身份证明。
- 本轮实际：`b6-assert-debug.trx`、`b6-assert-release.trx` 各 1/1；Host 集成组 Debug/Release 各 **23/23**。
- **本补强未重跑全量 580、E2E、fault、publish**；这些结果仍属于旧冻结输入 `S5-R8-B6-SOURCE-MANIFEST.sha256`（`F9885F...`），不能冒称对本轮最终源码重新执行。

## 1. 全量 Debug / Release

命令（既有项目脚本，串行，UI 分组不并行）：

```powershell
tests/acceptance/run-s5-regression.ps1 -LabRoot E:\HIS.Portal-S5-Final-20261113-Lab -Configuration Debug
tests/acceptance/run-s5-regression.ps1 -LabRoot E:\HIS.Portal-S5-Final-20261113-Lab -Configuration Release
```

| 配置 | 分组 | 结果 |
| --- | --- | --- |
| Debug | 7 组 | **580/580 passed，0 failed，0 skipped**；`trx\debug\summary.json` |
| Release | 7 组 | **580/580 passed，0 failed，0 skipped**；`trx\release\summary.json` |

Release 首次执行出现 1 个真实失败 `S3_R2_LateStartSuccess_IsControlledStoppedBeforeUnload`（等待超时）；隔离单测通过；随后**完整 Release 重跑 580/580**。**如实披露：首次失败的 `runtime-non-ui.trx` 已被后续同名重跑覆盖，当前该文件为 196/196 绿；未找到备份，不能声称保留。** 另有一次因测试环境 `HIS_PORTAL_S3_LAB` 未按脚本设置的 106 失败重试（`runtime-non-ui-retry.trx`，与 1 次 timeout 分开，不作为最终结果）。最终 Release 为完整重建后的 `580/580`。

构建属性：`-c Debug/Release -p:Platform=x64 -p:ArtifactsPath=<lab>\artifacts`；测试构建默认**未**启用 `S5TestHooks`。E2E/test-hook 场景另行显式 `-p:S5TestHooks=true`，普通发布使用 `S5TestHooks=false`。

## 2. 真实 Host normal E2E（13 场景 × Debug/Release）

命令：

```powershell
tests/acceptance/run-s5-e2e.ps1 -LabRoot <lab>\e2e-debug -Configuration Debug
tests/acceptance/run-s5-e2e.ps1 -LabRoot <lab>\e2e-release -Configuration Release
```

- 各 13 个 scenario；其中 normal 已包含 2 个真实 kill/recover（after-t10 / after-p4），不是 13+2，另 2 张截图；两配置进程退出 0。
- Debug：`e2e-debug\e2e\summary.json`
- Release：`e2e-release\e2e\summary.json`
- normal 已含 2 个 kill/recover，fault-only 未重复这些普通点。

## 3. Fault-only（唯一新子根）

命令：

```powershell
tests/acceptance/run-s5-e2e.ps1 -LabRoot <lab>\e2e-fault -Configuration Release -FaultOnly
```

- 16 个 postkill/recover/seed JSON + 4 个真实 kill；B3 是 scenario，不是第 5 个 kill：
  - `r7-kill-after-p1`
  - `r7-kill-before-p5`
  - `r7-kill-after-p5`
  - `r7-up120-kill`（P3 + T10b 双失败）
  - `r7-b3-durable-reacquire-fail`（跨进程 durableReacquire）
- 精确 snapshot（`e2e-fault\e2e\results`）：
  - after-p1 postkill：gen2, active2.0.0, `Publishing`, navigation Busy；recover 后 **Disabled=true, Failed, Busy**（不伪造恢复）。
  - before-p5 postkill：gen2, active2.0.0, Published；recover 后 Published。
  - after-p5 postkill：gen2, active2.0.0, Published。
  - UP120：postkill gen2/2.0.0/Publishing；recover 后 **Disabled=true, routePublication=Failed**，未夸称恢复 v1。
  - B3：postkill `Published=None`；recover 后 Published，真实导航 Opened。
- 汇总：`e2e-fault\e2e\summary.json`。

## 4. 普通无 S5_TEST_HOOKS Release win-x64 publish + 门禁/负例/smoke

Publish（普通，显式关闭 hooks）：

```powershell
dotnet publish src/HIS.Portal.Host/HIS.Portal.Host.csproj -c Release -r win-x64 --self-contained false \
  -p:Platform=x64 -p:S5TestHooks=false -p:ArtifactsPath=<lab>\artifacts -o <lab>\publish\host
```

| 检查 | 结果 | 原始 |
| --- | --- | --- |
| G1–G5 + DG-1 | **6/6 exit 0** | `gates\G1..G5,DG-1.json` |
| G1 assets 负例 | **6/6 rejected** | `g1-assets-*` |
| metadata 负例 | **6/6 rejected** | `metadata-negative-*` |
| gate 负例 | **5/5 rejected** | `gate-negative\*` |
| build enforcement 负例 | **2/2 rejected** | `build-enforcement-*`；合计 **19/19** |
| 实例隔离 | **7/7 PASS**（junction ×3、空/非法、mixed-case ×2） | `instance-isolation-*` |
| 干净 store smoke | **100 checks / 83 required / 83 passed / 0 required failed**，exit 0，storeUnchanged=true | `smoke2\self-test.json` |
| ordinary no-hooks CLI | 真实 v1 install → v2 update：exit 0，gen2，active2.0.0，Published，ServiceReady，Gate Allowed，导航 Opened；trial `released and collected` | `ordinary-cli\install.json`、`update.json` |

- 普通 publish 的 Trial 观察只有 `internal WeakReference` + internal observer；无强根，`HIS_PORTAL_S5_FAULT_HOOK=1` 不会持有 ALC。此前 Release 隔离测试 `b6-isolation-release.trx` 仍成立。
- 第一次 publish 因默认 `ArtifactsPath` 触发 G1 assets 缺失而失败；按真实构建属性改用 lab artifacts 后成功，失败命令保留在日志/记录中。

## 5. 同源性与失败历史

- 最终 Debug/Release、E2E、publish、smoke、gates 均对应完整验收旧冻结输入 `S5-R8-B6-SOURCE-MANIFEST.sha256`（`F9885F...`）；B6 test-only 后清单为 E562D...。
- 保留失败：Release 首次 1 个超时、106 条错误环境重试、publish 首次 G1 失败、B6 早期红 TRX、B2 早期红 TRX、B3/UP120 历史。
- R7-A raw 已被 R7-B 覆盖（历史遗留，未恢复）；R7-B/7C 保留。
- B2 使用真实 State/verifier/CommitWithPrecheck，但 formal 故障由 `S5FakeHost` 触发。
- B6 的 revocation fallback 是真实 verifier `RevocationKnown` 的旧版 fallback 禁用，不等于动态撤销文档更新。
- S0 未跟踪文件保持未跟踪，未删除。



## 5.1 可复跑确切参数与日志

- 全量 Debug/Release
  - `tests/acceptance/run-s5-regression.ps1 -LabRoot E:\HIS.Portal-S5-Final-20261113-Lab -Configuration Debug|Release`
  - 日志/TRX：`trx\debug\*`、`trx\release\*`；汇总 `summary.json`。
- normal E2E
  - `tests/acceptance/run-s5-e2e.ps1 -LabRoot E:\HIS.Portal-S5-Final-20261113-Lab\e2e-debug -Configuration Debug`
  - `...-LabRoot ...\e2e-release -Configuration Release`
  - `e2e-debug\e2e\summary.json`、`e2e-release\e2e\summary.json`，results/logs 同目录。
- fault-only
  - `tests/acceptance/run-s5-e2e.ps1 -LabRoot ...\e2e-fault -Configuration Release -FaultOnly`
  - `e2e-fault\e2e\summary.json`、`results\`、`logs\`。
- publish
  - `dotnet publish src/HIS.Portal.Host/HIS.Portal.Host.csproj -c Release -r win-x64 --self-contained false -p:Platform=x64 -p:S5TestHooks=false -p:ArtifactsPath=E:\HIS.Portal-S5-Final-20261113-Lab\artifacts -o E:\HIS.Portal-S5-Final-20261113-Lab\publish\host`
  - 首次因未指定 ArtifactsPath 触发 G1 assets 缺失失败仅控制台，无独立日志。
- G1–G5 + DG-1
  - `tools/gates/run-gates.ps1 -Root <repo> -LabRoot E:\HIS.Portal-S5-Final-20261113-Lab -Publish ...\publish\host -GateExe ...\artifacts-gates\...\HIS.Portal.Gates.exe`
  - `gates\G1.log..G5.log`、`DG-1.log`、同名 JSON。
- 19 负例
  - `tools/gates/test-g1-assets.ps1 -Root <repo> -LabRoot ... -GateExe ...` → `g1-assets-20261113-124145-a9f3b171`
  - `tools/gates/test-metadata-gates.ps1 ... -Publish ...\publish\host` → `metadata-negative-20261113-124155-0d17cb7e`
  - `tools/gates/test-gates-negative.ps1 ... -Publish ...\publish\host` → `gate-negative\20261113-...`
  - `tools/gates/test-build-enforcement.ps1 -Root <repo> -LabRoot ...` → `build-enforcement-20261113-124206-dfd18237`
- 实例隔离
  - `tools/gates/verify-instance-isolation.ps1 -Root <repo> -LabRoot ... -Publish ...\publish\host`
  - `instance-isolation-20261113-124401-ea2e6b31`。
- smoke
  - `...\publish\host\HIS.Portal.Host.exe --no-plugins --store-root ...\smoke2\store --diagnostics-dir ...\smoke2\diag --self-test ...\smoke2\self-test.json`
  - `smoke2\self-test.json`（100 checks / 83 required）。
- ordinary CLI
  - Host：`...\publish\host\HIS.Portal.Host.exe --nonproduction-lab --enable-plugin-updates --store-root ...\ordinary-cli\store --trust-dir ...\e2e-release\e2e\s3lab\pki --policy-file ...\e2e-release\e2e\policy.json --s5-scenario ...\ordinary-cli\install.scenario.json`
  - update 用 `update.scenario.json`；输出 `install.json`、`update.json`。

## 6. 残余/边界

- **网页独立 R8 复审未通过/未完成**，本证据不声称网页批准或最终 S5 PASS。
- 未进入 S6；未使用生产 PKI/ACL/断电/格式/ABI/业务迁移。
- 未做真实 UI 点击插件页面（E2E 用真实 RouteGate/导航与窗口场景）。
- 磁盘 E 当前约 **0.57 GB free**（`214,178,516,992 used / 569,843,712 free`），后续大构建需先清理。
- 原始验收时未 commit / push；后续本地提交 `7527d264c52fa1e5f823b6e6d1f7ac5de04de2e8`，未 push。
