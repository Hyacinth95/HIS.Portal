# S3 R4 锁顺序修复与收尾验证证据

- 日期：2026-11-11（Asia/Shanghai）
- 工作区：`F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal`；延续 R3 的 79/79 工作树，未 commit/stash/reset/push
- 本地输入：R4 锁顺序确认；网页 ChatGPT R4 回执见 `docs/verification/S3-CHATGPT-REVIEW-R4.md`：连接器两次内部错误，成功实读 0，两项为 BLOCKED，未发现新增硬阻断（见 §6）
- 环境：Windows 11 10.0.22621 x64；.NET SDK 10.0.403；PowerShell 7
- 结论：`RemoveEmptySlot` 的 `slot.Gate → _sync` 倒序已消除，全 Runtime 统一为 `_sync → slot.Gate`；新增有界并发回归和锁顺序审计。最终源码 S3 Debug/Release **80/80**、全量装配 **445/445 各配置**、83 必需 smoke、6 项正门禁、19/19 负例。**FG-2 仍不是 PASS**，待 R5/Codex 串联

---

## 1. 最小源码变更

只改 `src/HIS.Portal.Runtime/Lifecycle/PluginRuntime.cs` 的 `RemoveEmptySlot`（以及对应新测试），不改 Host 标签/草稿、签名、生产入口或其他业务功能。

修复前：

```csharp
if (!IsCurrentSlot(slot)) return;        // _sync -> slot.Gate
lock (slot.Gate)
{
    if (...empty...)
        RemoveSlot(slot);                // slot.Gate -> _sync  (reverse!)
}
```

修复后：

```csharp
// Only the transition owner calls this. Identity check + empty condition + removal stay in one
// short _sync -> slot.Gate critical section. Never call RemoveSlot from inside slot.Gate:
// GetState/IsCurrentIdentity take _sync before slot.Gate, so the reverse order would deadlock.
lock (_sync)
{
    if (!_slots.TryGetValue(slot.PluginId.Value, out var current) || !ReferenceEquals(current, slot))
        return;

    lock (slot.Gate)
    {
        if (slot.Plugin is null && !slot.CleanupPending && !slot.StopPending && slot.PageReferences == 0)
            _slots.Remove(slot.PluginId.Value);
    }
}
```

删除仍在 `_sync` + `slot.Gate` 的同一短临界区内完成，并按 `ReferenceEquals(current, slot)` 条件删除；没有按 PluginId 无条件删除，也没有在 `slot.Gate` 内调用 `RemoveSlot`。

---

## 2. 锁顺序审计

| 位置 | 锁顺序 | 说明 |
| --- | --- | --- |
| `GetState` | `_sync → slot.Gate` | 先查当前槽，再读 `State` |
| `IsCurrentIdentity` | `_sync → slot.Gate` | 先查当前槽，再核对 AlcId/Generation |
| `RemoveEmptySlot` | **`_sync → slot.Gate`** | 本轮修复：身份+空条件+删除同一临界区 |
| `RemoveSlot` | `_sync` | 不再从 `slot.Gate` 内调用 |
| `GetOrCreateSlot`/`FindSlot`/`IsCurrentSlot`/`CanLoadVersion`/`ResolveKnownPending` | `_sync` | 只操作字典/待回收记录 |
| 生命周期状态/回调路径 | `slot.Gate` | 不与 `_sync` 嵌套；`RemoveSlot` 均在该锁释放后调用 |
| `UnloadSlotAsync` pending 登记 | 先无锁观察 → `_sync` 写 pending → 再 `RemoveSlot` | 保持“结果先登记、槽后移除” |
| Transition | `SemaphoreSlim` | 只做生命周期串行化；等待者取消/超时不取得所有权，不清理槽 |

审计结论：Runtime 中仅 `GetState`、`IsCurrentIdentity`、`RemoveEmptySlot` 出现 `_sync` 与 `slot.Gate` 的嵌套，三者均为 `_sync → slot.Gate`；没有反向路径。R3 已验的“等待者不得删槽”“pending 先登记再移除槽”“实例身份条件删除”均保留。

---

## 3. 有界回归

新增 `tests/HIS.Portal.Tests.Runtime/S3R4RegressionTests.cs`：

- 使用真实 S1/S2 committed 材料派生一个 **entry 不在 verified 文件集** 的 forged material；provider 接受并在 `ValidateStillCurrentAsync` 返回 current，使 `PluginLoader.LoadAsync` 在槽登记之后、`slot.Plugin = ...` 之前失败。
- 该失败路径正是 `RemoveEmptySlot` 的唯一无实例入口。
- 4 个读者线程并发执行 `GetState`（`_sync→gate`）、`IsUnloadPending`、`Diagnostics.Instances`；写者循环 200 次失败 Load。
- 全部操作通过 `Task.WhenAll(...).WaitAsync(20s)` 与 Dispose 的 20s 上限收尾，测试自身不会留下无法结束的线程。
- 修复前该场景存在 `gate→sync` 与 `sync→gate` 并存；没有在正常测试宿主运行旧代码（会永久挂住），因此以锁顺序审计 + 修复后压力回归作为证明，而不是制造不可回收的挂起线程。

Debug 实测：`r4-debug1` 1/1，24s；最终完整 S3 80/80。

---

## 4. 验证结果

路径：`<dbg>`=`F:\HIS.Portal-S3-Lab\s3-20261111-054033`；`<rel>`=`C:\HIS.Portal-S3-Lab\s3-20261111-074948-release`。

| 项目 | 命令（摘要） | 退出码 | 结果/证据 |
| --- | --- | --- | --- |
| S3 Debug | `dotnet test ...Tests.Runtime -c Debug --no-build` | 0 | **80/80** `<dbg>\results\s3-r4-debug1\s3-r4-debug1.trx` |
| S3 Release | 同上 `-c Release` | 0 | **80/80** `<rel>\results\s3-r4-release1\s3-r4-release1.trx` |
| R4 定向 | `run-s3-verification.ps1 -Filter S3_R4` | 0 | **1/1** `<dbg>\results\debug-s3-20261111-173414\s3-debug.trx` |
| R4 单测 | `dotnet test ... --filter S3_R4` | 0 | **1/1** `<dbg>\results\r4-debug1\r4-debug1.trx` |
| S0 baseline Debug/Release | `dotnet test ...Tests` | 0/0 | 23/23、23/23（`results\r4-debug-baseline`、`<rel>\results\r4-release-baseline`） |
| S0 Unit Debug/Release | `dotnet test ...Tests.Unit` | 0/0 | 64/64、64/64 |
| S1 Packaging Debug/Release | 复用 R2 已验证（Runtime 变更不影响 Packaging） | 0/0 | 182/182、182/182 |
| S2 State Debug/Release | 复用 R2 已验证（State 源码/配置未改；含六切点） | 0/0 | 96/96、96/96 |
| 合计 Debug/Release | 23+64+182+96+80 | 0/0 | **445/445 各配置**（逐项目装配；solution 级 RID 仍不改） |
| S1 向量 | 复用 `vectors-r2`（SDK.Packaging 未改） | 0/0 | 49/49、49/49 |
| Release TestBuild | 复用 R3/R2 同配置构建 | 0 | SHA256 `A2BF2F84EFEC2177F3B7745F8F2D0493B0EE383C93F1EC7F4EDDE92AF9556198` |
| Debug TestBuild | 同上 | 0 | SHA256 `C19D4C19029405CD94F97A1FE3B7C4BA496C535806972942D68BF917E3985297` |
| 发布 | `dotnet publish Host -c Release -r win-x64 --no-restore -o <dbg>\publish-r4\host` | 0 | 64 文件；构建内 G1–G5 PASS |
| 发布隔离 | `verify-host-publish.ps1` + 手工扫描 | 0 | G5 PASS；测试/私钥/命名命中 **0** |
| 83 必需 smoke | `HIS.Portal.Host.exe --no-plugins --self-test` | 0 | **100 checks / 83 required / 83 passed / 0 failed**；15 截图；真实键盘 |
| 正门禁 | `run-gates.ps1` | 0 | G1–G5、DG-1 全 0 |
| 负例门禁 | 主 5 + G1 6 + metadata 6 + build 2 | 0 | **19/19 拒绝**；`gates-r4-*.log` |

S3 分组：P2-050 31、P2-051/052 13、P2-053 4、S3R1 11、S3R2 15、S3R3 5、S3R4 1 = **80**。R3 的 79/79 保留，R4 只新增 1 项有界锁顺序回归。

真实 Windows 标签截图：Debug `<dbg>\evidence\p2-051-plugin-tab.png`（56,794 B，17:29:40）；Release `<rel>\evidence\p2-051-plugin-tab.png`（56,871 B，17:33:01）。

---

## 5. Source fingerprint 与复用边界

- `src/HIS.Portal.Runtime/Lifecycle/PluginRuntime.cs` SHA256：`E8E4758BCE224855B113F4B2E26A854A07E01D9531BDC8E6A7D8A30F1D34C6BB`
- `tests/HIS.Portal.Tests.Runtime/S3R4RegressionTests.cs` SHA256：`F70417C74C4335734A5E1FD226A2D82AD8CD77D46E46D1CCA32DEAC303580A9E`

本轮新执行：S3 80×2、R4 定向 1、baseline 23×2、Unit 64×2、publish/smoke、正负门禁。复用：Packaging/State/49 向量/TestBuild（源码未受影响；不重新算作本轮新执行项）。R2/R3 的旧 TRX/日志/发布均保留，新结果在 `s3-r4-*`、`r4-*`、`publish-r4`、`smoke-r4`、`gates-r4-*` 唯一目录。

容量：C 约 0.80 GiB、F 约 36.48 GiB、D 2.74、E 0.99；本轮发布/smoke/门禁/负例均在 F，C 仅新增小型 TRX/日志。未删历史。

---

## 6. 缺口与最终裁定

- `S3-CHATGPT-REVIEW-R4.md` 记录新标签打开原会话后 `workspace_info` 与 `PluginRuntime.cs:160–174` 重试均报 `The tool failed internally.`，成功实读 0；R3-01/R3-02 均 BLOCKED，但明确“没有发现可复核的新增硬阻断项”。本文件不将其计为独立复审；Codex 将用新会话继续 R5。
- 未进入 S4/S5；未做生产 PKI/ACL/断电、物理鼠标轨迹、ABI/包/状态格式冻结；未运行 `run-s3-verification.ps1 -Full` 单脚本（逐项目等价命令已执行）。
- **FG-2 仍不是 PASS**：本轮完成锁顺序收敛与收尾验证，待 Codex 串联 R5；不宣布生产通过。

