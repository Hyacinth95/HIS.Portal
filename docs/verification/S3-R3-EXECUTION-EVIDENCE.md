# S3 R3 收敛修复执行与专项/最终源码验收证据

- 日期：2026-11-11（Asia/Shanghai）
- 工作区：`F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal`；基线延续 R2 的 439/439 工作树，未 commit/stash/reset/push
- 输入：`docs/verification/S3-CODEX-REVIEW-R3.md`（两项源码实读）、`S3-CHATGPT-REVIEW-R3.md`（连接器故障回执）
- 环境：Windows 11 10.0.22621 x64；.NET SDK 10.0.403；PowerShell 7
- 结论：Codex R3 的两项 Runtime 收敛缺陷均已做最小修复，并有确定性新回归；同一最终源码 S3 Debug/Release **79/79**、全量装配 **444/444 各配置**、49/49 向量、83 必需 smoke、6 项正门禁、19/19 负例。**网页 ChatGPT R3 因连接器故障未成功读源码，FG-2 仍不是 PASS，待 R4**

---

## 1. 本轮最小变更

只改 Runtime 与测试，不动 Host 标签/草稿、S1 签名/验证器、生产入口：

| 文件 | 变更 |
| --- | --- |
| `src/HIS.Portal.Runtime/Lifecycle/PluginRuntime.cs` | 1) 删除 Transition 等待者取消/超时路径上的 `RemoveEmptySlot`：等待者永不拥有槽清理权，槽只由取得 transition 的所有者按身份条件移除；`RemoveEmptySlot` 增加 `IsCurrentSlot` + 门内 `Plugin/CleanupPending/StopPending/PageReferences` 条件。<br>2) 新增 `ResolveKnownPending(pluginId, version?)`：无槽/无实例的重复卸载统一查询活的 PendingUnload；活的返回 `Pending=true` 与原 AlcName/AlcId，死的清除并记录 `unload-reclaimed` 后才允许 `Unloaded=true`；不同版本记录独立保留。<br>3) `StopAndUnloadAsync`/`UnloadAsync` 无槽分支、`UnloadSlotAsync` 无 Plugin 分支、`StopAndUnloadSlotAsync` 空槽分支均走该查询；卸载结果登记（pending 弱引用）在移除槽之前完成。 |
| `tests/HIS.Portal.Tests.Runtime/S3R3RegressionTests.cs` | 2 项 Theory（cancel/timeout 等待者）+ 3 项 Fact（重复卸载身份、回收后完成、跨版本 pending），共 5 项 |
| `S3-R3-EXECUTION-EVIDENCE.md` | 本文件 |

未增加生产可设置的诊断旁路；测试通过现有 fixture、公共 `GetState/Diagnostics/IsUnloadPending` 观察，并用保留实例制造卸载观察窗口。

---

## 2. Codex R3 两项逐项闭环

### 2.1 等待者不得移除另一所有者的槽（Codex R3-1）

- **问题**：`LoadAndStartAsync` 在 `WaitTransitionAsync` 取消/超时后调用 `RemoveEmptySlot`。此时 transition 仍由另一操作持有：装载可能尚未执行 `slot.Plugin = attempt.Plugin`，卸载可能已清空 `Plugin` 但尚未写入 pending 弱引用。等待者若看到 `Plugin is null` 就移除槽，下一次装载会建立另一个槽，同版本可启动第二个实例。
- **修复**：
  - 等待返回 TimedOut/Cancelled 时**只返回结果，不触碰槽**；
  - 槽清理仅由取得 transition 的路径执行，`RemoveEmptySlot` 同时要求 `IsCurrentSlot`、门内 `Plugin is null`、无 `CleanupPending/StopPending/PageReferences`；
  - `RemoveSlot` 始终做当前槽身份比较，不按 PluginId 无条件删除；
  - 卸载路径先发布 pending 弱引用，再按 `removeFromMap` 移除槽；
  - Dispose/Drain 在取得 transition 后对真正空槽执行合理清理。
- **确定性回归**：`S3_R3_TransitionWaiter_DoesNotRemoveTheOwnersSlot`（Theory cancel/timeout）
  - 用强引用保留实例，`UnloadGcAttempts=80` 使卸载观察停留约 2s；先让 `StopAndUnloadAsync` 持有 transition 并把 `State` 置为 `Unloaded`，再用已取消或 300ms transition 超时的 `LoadAndStartAsync` 制造等待者。
  - 断言等待者返回非 Started、`GetState` 仍非 null（槽未被移除）、`started` journal 仍为 1、卸载最终为 Pending 且原 ALC 身份保留。
  - 旧实现会在等待者分支 `RemoveEmptySlot`，使 `GetState` 变 null；旧实现还会允许后续同版本建立新槽并启动第二实例，本测试的并发 Load 断言会失败。

### 2.2 无槽重复卸载不得误报 Unloaded（Codex R3-2）

- **问题**：`StopAndUnloadAsync`/`UnloadAsync` 无槽分支、`StopAndUnloadSlotAsync`/`UnloadSlotAsync` 无 Plugin 分支直接返回 `Unloaded=true`，即使 `_pendingUnloads` 中仍有活的 ALC 弱引用；还会丢失原 AlcName/AlcId。
- **修复**：
  - 统一 `ResolveKnownPending` 查询：按 PluginId（可选 version）筛 pending；活弱引用返回 `PluginUnloadResult.Pending` 与记录中的 AlcName/AlcId/version；死的移除并记录 `unload-reclaimed`，无活记录时才返回 `Unloaded=true`；
  - 不同版本 key 独立，查询/清除某版本不删除其他版本；
  - `UnloadSlotAsync` 的空 Plugin 分支先查询 pending 再移除空槽；正常卸载仍先写 pending 再移除槽；
  - 重复调用 `StopAndUnloadAsync`/`UnloadAsync` 均返回同一 pending 身份，不新增或覆盖其他版本记录。
- **确定性回归**：
  - `S3_R3_RepeatedUnload_ReportsLivePendingWithTheSameAlcIdentity`：保留实例 → 首次 Pending → 重复 StopAndUnload/Unload 均 Pending，AlcId/AlcName 与首次一致，`Load` 返回 `UnloadPending`。
  - `S3_R3_CollectedPending_RepeatedPublicUnloadReportsCompleted`：释放强引用并强制 GC → `IsUnloadPending=false` → 两个公开入口才返回 `Unloaded=true`。
  - `S3_R3_PendingAcrossVersions_IsPreservedAndPrunedIndependently`：V1 pending 后切 V2 再 pending；回收 V1 后 V1 记录清除而 V2 仍 Pending；回收 V2 后才完成。
  - 旧实现下首次无槽调用即返回 `Unloaded=true`，上述 `Pending` 断言失败。

### 2.3 关于 ChatGPT R3 回执

`S3-CHATGPT-REVIEW-R3.md` 明确记录 `workspace_info`、`PluginRuntime.cs:160–184`、`637–681` 均因门户连接器 `The tool failed internally.` 失败，未调用后续两段，未成功读取任何源码；其裁定为 **BLOCKED**，并说明候选缺陷“待源码复核”。本证据不把该回执当作独立确认，也不宣布 FG-2 PASS。Codex 的本地两项发现已按要求修复，等待 Codex 串联网页 ChatGPT R4。

---

## 3. 红/绿与测试计数

| 阶段 | 证据 | 结果 |
| --- | --- | --- |
| 首轮 R3 回归 | `results\r3-debug1\r3-debug1.trx`、`logs\r3-debug1.log` | 4 项中 **2 失败/2 通过**：两个 pending 重载测试的回收等待只轮询、未强制 GC，弱引用保持存活；属于测试收尾问题，暴露后改为强制 GC 循环 |
| 修正回收等待后 | `results\r3-debug-final\r3-debug-final.trx` | **5/5** |
| 最终 S3 Debug | `results\s3-r3-debug1\s3-r3-debug1.trx` | **79/79**（R2 74 + R3 5） |
| 最终 S3 Release | `<rel>\results\s3-r3-release1\s3-r3-release1.trx` | **79/79** |
| R3 脚本定向 | `results\debug-s3-20261111-170635\s3-debug.trx` | **5/5**，exit 0 |
| 全量装配 | 见 §4 | **444/444 各配置**（23+64+182+96+79） |

S3 分组：P2-050 31、P2-051/052 13、P2-053 4、S3R1 11、S3R2 15、S3R3 5。R3 新增 5 项，不是旧测试重复计数。

---

## 4. 命令、退出码与最终源码验收

路径：`<dbg>`=`F:\HIS.Portal-S3-Lab\s3-20261111-054033`；`<rel>`=`C:\HIS.Portal-S3-Lab\s3-20261111-074948-release`。

| 项目 | 命令（摘要） | 退出码 | 证据 |
| --- | --- | --- | --- |
| S3 Debug | `dotnet test ...Tests.Runtime -c Debug --no-build` | 0 | **79/79** `<dbg>\results\s3-r3-debug1\s3-r3-debug1.trx` |
| S3 Release | 同上 `-c Release` | 0 | **79/79** `<rel>\results\s3-r3-release1\s3-r3-release1.trx` |
| R3 定向 | `run-s3-verification.ps1 -Filter S3_R3` | 0 | **5/5** `<dbg>\results\debug-s3-20261111-170635\s3-debug.trx` |
| S0 baseline Debug/Release | `dotnet test ...Tests` | 0/0 | 23/23、23/23（`results\r3-debug-baseline`、`<rel>\results\r3-release-baseline`） |
| S0 Unit Debug/Release | `dotnet test ...Tests.Unit` | 0/0 | 64/64、64/64 |
| S1 Packaging Debug/Release | 复用 R2 已验证（Runtime 变更不影响 Packaging） | 0/0 | 182/182、182/182（`final-debug-packaging`、`<rel>\results\final-release-packaging`） |
| S2 State Debug/Release | 复用 R2 已验证（State 源码/配置未改；含六切点） | 0/0 | 96/96、96/96（`final-debug-state`、`<rel>\results\final-release-state`） |
| 合计 Debug/Release | 23+64+182+96+79 | 0/0 | **444/444 各配置**；逐项目装配，非单条 solution（NETSDK1134 仍未改） |
| S1 向量 | `HIS.Portal.PackageTool.dll vectors --out <lab>\vectors-r2` | 0/0 | Debug/Release `total=49 pass=49 fail=0`（`vectors-r2`） |
| Release TestBuild | `dotnet build tests\HIS.Portal.State.TestBuild -c Release` | 0 | `...\release\HIS.Portal.State.TestBuild.dll` SHA256 `A2BF2F84EFEC2177F3B7745F8F2D0493B0EE383C93F1EC7F4EDDE92AF9556198` |
| Debug TestBuild | 同上 Debug | 0 | SHA256 `C19D4C19029405CD94F97A1FE3B7C4BA496C535806972942D68BF917E3985297` |
| 正式发布 | `dotnet publish Host -c Release -r win-x64 --no-restore -o <dbg>\publish-r3\host` | 0 | 64 文件；构建内 G1–G5 PASS |
| 发布隔离 | `verify-host-publish.ps1` + 手工扫描 | 0 | G5 PASS；fixture/TestDriver/TestBuild/PackageTool/Tests/Gates/xunit/私钥命中 **0** |
| 83 必需 smoke | `HIS.Portal.Host.exe --no-plugins --self-test` | 0 | **100 checks / 83 required / 83 passed / 0 failed**；15 截图；真实键盘；store unchanged |
| 正门禁 | `run-gates.ps1` | 0 | G1–G5、DG-1 全 0 |
| 负例门禁 | 主 5 + G1 6 + metadata 6 + build 2 | 0 | **19/19 拒绝**；`gates-r3-negative-main.log`、`gates-r3-g1-assets.log`、`gates-r3-metadata.log`、`gates-r3-build-enforcement.log` |

真实 Windows 标签截图：Debug `<dbg>\evidence\p2-051-plugin-tab.png`（56,719 B，17:01:24）；Release `<rel>\evidence\p2-051-plugin-tab.png`（56,769 B，17:04:52）。

### Source fingerprint

- `src/HIS.Portal.Runtime/Lifecycle/PluginRuntime.cs` SHA256：`3ABB4A7F723D1FD4B064103C19E9706EFDBC57E232B137D68A9F58A2C604D91D`
- `tests/HIS.Portal.Tests.Runtime/S3R3RegressionTests.cs` SHA256：`D1761321461CA8C9BFDD9FAADD2D215C84A407956E05616C9264C085AAE84626`

---

## 5. 容量、复用与未运行项

- 复测磁盘：**C 0.80 GiB、F 36.75 GiB、D 2.74、E 0.99**；R3 的发布/smoke/负例/新结果放在 F lab，C 仅新增小型 TRX/日志，未删历史。
- 复用 R2 产物的项目：Packaging 182×2、State 96×2、49 向量×2、TestBuild 两个哈希、R2 的旧 S3 56/74 已包含在当前 79 中。**这些只作为“源码未受影响”的复用证据，不重新算作 R3 新执行项**；R3 新执行项为 S3 79×2、R3 定向 5、baseline/unit 23/64×2、发布/smoke、正负门禁。
- 未运行：S4/S5、生产 PKI/ACL/断电、物理鼠标轨迹、ABI/包/状态格式冻结；`run-s3-verification.ps1 -Full` 单脚本路径未跑（其逐项目等价命令已执行）。
- 网页 ChatGPT R3 连接器失败，未成功读取源码；本文件不将其计为独立复审通过，最终 R4/FG-2 由 Codex 串联。

---

## 6. 最终裁定

- Codex R3 两项：**源码已修复并有两类确定性回归**；s3 Debug/Release 79/79，全量 444/444 各配置，49 向量、83 必需 smoke、G1–G5/DG-1、19/19 负例、发布隔离均通过。
- **FG-2 仍不是 PASS**：网页 ChatGPT R3 因连接器故障为 BLOCKED，R3 只是收敛修复与工程证据；不进入 S4，不宣布 ABI/格式冻结或生产许可，待 Codex 组织 R4 复审。

