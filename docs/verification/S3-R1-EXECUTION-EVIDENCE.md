# S3 R1 修复执行与工程验证证据

- 日期：2026-11-11（Asia/Shanghai）
- 基线：`2d3b87398887d14d20ee8d460d4c888c28922aa3`；S1/S2 源码基线 `19e9a37`
- 工作区：`F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal`（直接延续，不重做 S3）
- 规格：实施设计 §6.5/6.6/8.1；输入：`docs/verification/S3-CHATGPT-REVIEW-R1.md`（6 项）、`S3-CODEX-REVIEW-R1.md`（7 项，按标题去重）
- 环境：Windows 11 10.0.22621 x64；.NET SDK 10.0.403；PowerShell 7
- **后续 R2（2026-11-11 午）**：本文件是 R1 修复后的 56/56 快照；R2 的旧任务身份、Dispose、标签事务、停止/卸载状态、UnloadPending、同步段/工厂清理与 74/74 全套验收见 `docs/verification/S3-R2-EXECUTION-EVIDENCE.md`。冲突时以 R2 文档为准。
- 结论：**外审 6 项 + 本地 7 项中的两轴阻断项均已有失败断言、修复与 Debug/Release 回归（S3 56/56 ×2）**。同用户 TOCTOU、ALC 非沙箱、S4/S5 范围未改变；**FG-2 仍不是 PASS**，待网页 ChatGPT R2 复审

---

## 1. 本轮变更与保留

直接在当前工作树修复，**未** commit/stash/reset/push，未删除历史 lab/证据/旧未跟踪文档。

| 文件 | 变更 |
| --- | --- |
| `src/HIS.Portal.Runtime/Lifecycle/PluginRuntime.cs` | 重写为“每插件单槽 + 单转换所有者”；有界 Initialize/Start/CanStop/Stop；取消/失败统一清理；不合作回调保留所有权；停止单所有者且所有路径先 `CanStopAsync`；重启不再嵌套等待信号量 |
| `src/HIS.Portal.Runtime/Lifecycle/PluginRuntimeOptions.cs` | 新增（初始化/启动/停止/CanStop/转换/清理超时、GC 次数） |
| `src/HIS.Portal.Runtime/Loading/PluginLoadContext.cs` | 共享程序集经可信 Default ALC 解析并核对实际名称/契约版本；私有程序集加载后核对实际身份，缺失仍不回退 |
| `src/HIS.Portal.SDK.Packaging/Loading/LoadMaterial.cs` | `VerifiedLoadFile` 不再暴露字节视图；`VerifiedLoadMaterial` 复制文件集为只读集合；持有字节/集合归材料所有 |
| `src/HIS.Portal.Host/Plugins/PluginHostPageAdapter.cs` | 适配器接收并拥有 `PluginPageHold`；`ReleaseAsync` 在 `finally` 归还 hold（插件 release 抛异常也归还） |
| `src/HIS.Portal.Host/Plugins/PluginTabHost.cs` | 原子取得“同一实例的工厂 + hold”；创建/挂载/激活失败统一清理；PageKeyMismatch 释放原始页；挂载前最终准入复核；回滚固定用独立清理令牌 |
| `tests/HIS.Portal.Tests.Runtime/S3R1RegressionTests.cs` | 新增 11 项 R1 失败断言（重启、停止所有权、CanStop、取消/超时、页面准入、不可变材料、身份、并发加载、自动停止、StopAll） |
| `tests/HIS.Portal.Tests.Runtime/P2_051_052_HostTabTests.cs` | 新增 2 项真实 Windows 标签 R1 回归（关闭归零+受控卸载、PageKeyMismatch 零残留）与 `EnsureStartedAsync` |
| `tests/fixtures/...V1/V2` | 新增确定性开关：初始化延迟、启动挂起（可限定插件）、停止拒绝/延迟、错误 PageKey、日志目录按实例捕获 |

未改 S1 验证器、S2 State 语义、`IPackageVerifier`/`VerifiedPackage`、生产 CLI/信任捷径；未新增 S4/S5 能力。

---

## 2. 两份 R1 外审逐项对应（按标题去重）

### 2.1 成功打开后 PageHold 未移交（ChatGPT R1-01 / Codex R1-01）

- **失败断言**：`S3_R1_CloseTab_ReturnsTheHoldAndSubscriptions_AndAllowsControlledUnload`
  - 修复前：打开成功、关闭后 `PageReferences` 仍为 1，`StopAndUnload` 被 `PagesHeld` 拒绝（红）。
- **修复**：`PluginPageHold` 随页面适配器构造传入；`ReleaseAsync` 在 `finally` 中 `await hold.DisposeAsync()`；hold 释放时清空对工厂/材料的强引用，避免调用方仍持有已释放 hold 时阻止 ALC 回收。
- **验收（真实 Windows 标签）**：打开 → refs=1、订阅=2；关闭 → refs=0、订阅=0、Tab/View=0；随后 `StopAndUnloadAsync` → `Unloaded=true`、`Pending=false`、`Instances=0`、`Unloads=1`。

### 2.2 PageKeyMismatch 已创建原始页未释放（ChatGPT R1-02 / Codex R1-06）

- **失败断言**：`S3_R1_PageKeyMismatch_ReleasesTheRawPageAndLeavesNoResidue`
  - 修复前：`page.Key` 不符时直接返回，原始 `IPluginPage` 既无适配器也无释放（journal 无 `page-released`，红）。
- **修复**：`CreatePage` 返回后立即进入显式清理所有权；KeyMismatch 先 `ReleaseAsync` 原始页、再释放 hold；之后失败路径由适配器统一释放。回滚一律使用 `CancellationToken.None`，不再沿用调用方可能已取消的令牌。
- **验收**：`Failed/PageKeyMismatch`、Tab=0、View=0、refs=0；journal 中 `page-created` 1 次、`page-released` 1 次；失败后恢复正常打开成功。

### 2.3 停止后重新加载嵌套 `_gate` 自锁（ChatGPT R1-03 / Codex R1-02）

- **失败断言**：`S3_R1_RestartAfterStop_DoesNotDeadlockAndReusesOneSlot`（`WaitAsync(10s)`；修复前红/挂起）。
- **修复**：删除全局 `_gate`。每插件一个 `Slot` 与 `SemaphoreSlim Transition`；`LoadAndStart` 在持槽转换时直接清理旧实例，不再调用会再次等待同一信号量的方法；清理/卸载只使用已持有或独立获取的槽转换，不存在嵌套等待。
- **验收**：`Load → Stop → Load` 在 10s 内完成、状态 Started、诊断仅 1 个实例；`StopAndUnload` 后可再次启动（UI 测试亦复用同一 fixture 重载）。

### 2.4 取消/超时/异常的统一清理与隔离（ChatGPT R1-04 / Codex R1-04）

- **失败断言**：`S3_R1_CancelDuringInitialize_UnloadsAndLeavesNoRegisteredInstance`、`S3_R1_StartTimeout_IsDiagnosableBlocksSecondStartAndDoesNotBlockOtherPlugins`
  - 修复前：取消直接离开、实例/ALC 残留；无超时，卡住插件拖住其他插件。
- **修复**：
  - Initialize/Start 每次调用有界（`InitializeTimeout`/`StartTimeout`），通过 linked token 请求取消；
  - 超时/取消且回调不返回：标记 `CleanupPending`、状态 Faulted、记录 `callback-abandoned`，**不卸载、不标已卸载、不并发重启同一实例**；回调返回后由独立清理任务在槽转换内卸载/移除；
  - 取消/异常在回调已返回时：统一 `FailLoadedSlotAsync` 清理 ALC、诊断与槽；
  - 每个插件独立转换状态与占位，回调不在任何全局锁内执行。
- **验收**：取消 Initialize → 无 Started、实例清空、`Unloads` 记录；启动挂起 5s → 300ms 超时返回 `StartTimeout`，第二次 Load 返回 `Busy`（不重启），另一插件仍正常启动；迟到回调返回后不发布 Started（journal 无 `started`）。

### 2.5 页面准入未复核当前权威 State / 工厂与 hold 未绑定（ChatGPT R1-05 / Codex R1-03）

- **失败断言**：`S3_R1_PageHoldAfterAuthoritativeStateChange_IsRejected`
  - 修复前：State 已切到 V2，旧实例仍可取得 hold（红）。
- **修复**：`AcquirePageHoldAsync` 在槽转换内：要求 Started、Published、调用 `ValidateStillCurrentAsync` 复核完整 fingerprint/generation/revision；复核后再次核对槽身份/版本/工厂，增引用并返回**绑定同一实例工厂的 hold**。`PluginTabHost` 不再先 `TryGetPageFactory`；挂载前调用 `RevalidatePageHoldAsync` 做最终准入，失败则释放临时页/视图/hold、零标签。范围仍为 S3 局部，不宣称 S4 租约线性化。
- **验收**：状态切换后取 hold 抛错且 refs=0；真实标签打开在状态变化时返回 `AdmissionStale` 且无残留（由同一个 `RevalidatePageHoldAsync` 路径保证）。

### 2.6 停止可重入 / 绕过 `CanStopAsync`（ChatGPT R1-06 / Codex R1-05）

- **失败断言**：`S3_R1_ConcurrentStopEntries_RespectCanStopAndStopThePluginOnce`
  - 修复前：并发 Stop + StopAndUnload 会重复进入停止/卸载，且 `StopAndUnload` 跳过 CanStop（红）。
- **修复**：只有 Started→Stopping 的单一所有者（槽转换）；`StopAsync`、`StopAndUnloadAsync`、最后页面自动停止、`StopAllAsync` 全部经过 `StopStartedSlotAsync`：先 `CanStopAsync`；拒绝则恢复 Started、保留实例、记录 `stop-refused`；取消/失败/超时记录原因，超时回调不返回则保留 `CleanupPending`/Faulted 所有权，不标记已卸载；只有成功 Stop 后才允许卸载。
- **验收**：`BLOCK_STOP=1` 下并发 Stop/StopAndUnload → 两者均未成功、journal `stopped`=0、状态 Started、`Unloads` 空；`CanStop` 调用被记录。自动停止同样尊重 CanStop（`S3_R1_AutoStopOnLastPage_HonoursCanStop`，600ms 后仍 Started、无卸载）。`StopAll` 独立停止两插件（`S3_R1_StopAll_StopsEveryPluginIndependently`）。并发 Load 只启动一次（`S3_R1_ConcurrentLoads_StartTheInstanceOnce`）。

### 2.7 VerifiedLoadMaterial 不可变性（Codex R1-07）

- **失败断言**：`S3_R1_VerifiedMaterial_DoesNotExposeCallerMutableState`
  - 修复前：`Content` 暴露 `ReadOnlyMemory<byte>`（可用 `MemoryMarshal` 取得底层数组并改写），构造器直接保留调用方文件列表（调用方 `Add` 会改变材料）（红）。
- **修复**：删除 `Content`/字节属性；`VerifiedLoadFile` 构造复制字节、只提供 `OpenRead()` 的新副本流；`VerifiedLoadMaterial` 以 `Array.AsReadOnly(files.ToArray())` 拥有只读文件集。
- **验收**：传入数组后续修改不影响读取；构造后修改原列表不影响 `Files`；`Files as IList` 的 `Add` 抛 `NotSupportedException`；类型上不存在 `Content/Bytes` 属性。

### 2.8 共享/私有程序集身份（Codex R1 附注）

- **失败断言**：`S3_R1_SharedContractAssemblyWrongVersion_IsRejected`、`S3_R1_PrivateAssemblyIdentityMismatch_IsRejectedExplicitly`
- **修复**：共享程序集请求先由 Default ALC 已加载实例/`LoadFromAssemblyName` 解析，核对实际名称；`HIS.Portal.SDK`/`SDK.Packaging`/`UI.Avalonia` 还核对请求版本与宿主版本。私有程序集从已验字节 `LoadFromStream` 后核对实际程序集名与请求名一致，否则抛 identity 错误；缺失仍不回退 Host。
- **验收**：请求 `HIS.Portal.SDK, Version=9.9.9.9` 抛身份错误；正常请求得到的 SDK 位于 Default ALC；私有文件被替换成其他程序集时显式报 identity mismatch 并失败关闭，不启动。

---

## 3. 行为变化与边界

- 生命周期改为**每插件单槽单所有者**；全局锁仅用于字典/计数短临界区，异步插件回调在全局锁外执行；一个卡住插件只阻塞自身。
- 超时只针对 S3 进程内回调（Initialize/Start/CanStop/Stop），默认 5–15s，可注入；不改变 S4 会话/RouteGate/租约或 S5 Trial/更新。
- 启动取消/失败统一清理；不合作回调保留诊断与所有权，迟到结果不发布，仍可通过后续卸载完成清理；不会并发启动同一实例。
- 页面关闭顺序：`PageReleasing` 拆视图 → 解除页面事件订阅 → 插件页 `ReleaseAsync` → `finally` 归还 hold；保存失败/取消保留页面与 hold。
- `PageKeyMismatch`、`CreateView`/挂载/激活失败、取消、`CanClose=false` 的未提交临时页统一走失败清理，不借用“用户否决正常关闭”。
- 诊断区分 `Unloaded` 与 `UnloadPending`；卸载观察在后台有界 GC，不阻塞 UI，不覆盖版本文件。

---

## 4. 红/绿记录

| 阶段 | 命令/证据 | 结果 |
| --- | --- | --- |
| 失败断言（修复前） | `logs\r1-red.log`、`results\r1-red\` | 观察到 `PageHoldAfterStateChange` 未抛错、`ConcurrentStop` 在 CanStop=false 时仍卸载；重启用 `WaitAsync` 超时，且运行时释放再次等待同一槽导致运行挂起（该缺陷即 R1-03 自锁） |
| 渐进修复 | `results\r1-green1..green5\*.trx`、`logs\r1-green1..green4.log`（`r1-green5` 只落 TRX） | 8→…→13 项 R1/UI 回归逐步转绿；期间修正 fixture 超时作用域与日志目录按实例捕获，避免迟到回调污染下一测试 |
| **最终 S3 Debug** | `results\s3-r1-debug-final4\s3-r1-debug-final4.trx` | **56/56，失败 0，exit 0** |
| **最终 S3 Release** | `<rel>\results\s3-r1-release-final4\s3-r1-release-final4.trx` | **56/56，失败 0，exit 0** |
| 脚本定向复跑 | `run-s3-verification.ps1 -Filter FullyQualifiedName~S3_R1` → `results\debug-s3-20261111-105446\s3-debug.trx` | **13/13，exit 0**（11 回归 + 2 UI R1） |

最终 56 = 原 43 + R1 回归 11 + UI R1 2；分类：P2-050 31、P2-051/052 10、P2-053 4、S3R1 11。

---

## 5. 命令、退出码与证据路径

路径缩写：`<dbg>` = `F:\HIS.Portal-S3-Lab\s3-20261111-054033`；`<rel>` = `C:\HIS.Portal-S3-Lab\s3-20261111-074948-release`。

| # | 命令（摘要） | 退出码 | 证据 |
| --- | --- | --- | --- |
| 1 | `dotnet build tests\HIS.Portal.Tests.Runtime\... -c Debug -p:RuntimeIdentifier=win-x64` | 0 | `<dbg>\logs\build-debug-*.log`；Release 构建 `<rel>\logs\build-release-*.log` |
| 2 | fixture V1/V2 Debug/Release（新开关） | 0 | `<lab>\fixtures-artifacts\bin\...` |
| 3 | `dotnet test ...Tests.Runtime -c Debug --no-build` | **0** | `<dbg>\results\s3-r1-debug-final4\s3-r1-debug-final4.trx` |
| 4 | 同上 `-c Release` | **0** | `<rel>\results\s3-r1-release-final4\s3-r1-release-final4.trx` |
| 5 | `run-s3-verification.ps1 -Filter S3_R1` | **0** | `<dbg>\results\debug-s3-20261111-105446\s3-debug.trx` |
| 6 | S0 baseline + Unit（Debug/Release） | 0/0 | 23/23、64/64（`results\solution-r1-debug`、`<rel>\results\solution-r1-release`） |
| 7 | S1 packaging（Debug，受 SDK.Packaging 变更影响面） | **0** | `<dbg>\results\solution-r1-debug\packaging-r1.trx`：182/182 |
| 8 | `dotnet publish ...Host -c Release -o <rel>\publish-r1b\host` | 0 | 64 文件；构建内 G1–G5 PASS |
| 9 | `<rel>\publish-r1b\host\HIS.Portal.Host.exe --no-plugins --self-test ...` | **0** | `smoke-r1b\self-test.json`：100 checks / 83 required / 83 passed / 0 failed；15 截图；真实键盘；`storeUnchanged=true` |
| 10 | `run-gates.ps1`（G1–G5/DG-1） | **0** | `<rel>\gates\*.json`、`logs\gates-r1b-positive.log` |
| 11 | `test-gates-negative.ps1`（主套件 5 例） | **0**（全部拒绝） | `logs\gates-r1b-negative-main.log`、`gate-negative\20261111-102640-*` |
| 12 | 发布隔离扫描（fixture/TestBuild/TestDriver/PackageTool/Tests/Gates/xunit/私钥） | 命中 **0** | `<rel>\publish-r1b\host` |

真实 Windows 标签证据：`<dbg>\evidence\p2-051-plugin-tab.png`（56,826 B，10:52:30）与 Release 同名文件；由真实 `HostShellWindow`（`NativeHandle != 0`）渲染，不是 headless。

---

## 6. 本轮重跑与仅属旧快照的结果

| 结果 | 状态 |
| --- | --- |
| S3 56/56 Debug/Release | **本轮重跑（最终源码）** |
| S0 baseline 23/23、Unit 64/64（Debug+Release） | **本轮重跑** |
| S1 packaging 182/182（Debug） | **本轮重跑**（SDK.Packaging 构建面受影响） |
| S0 smoke 83 required / 100 checks | **本轮重跑**（新发布 `publish-r1b`） |
| G1–G5/DG-1、主负例 5 例 | **本轮重跑** |
| S2 State 96/96、六切点 | **未重跑**：State 源码/协议未改；结论仍引用 `S1-S2-R1-INTEGRATION-EVIDENCE.md` 与旧 TRX（仅属旧快照） |
| S1 49 签名向量 | **未重跑**：Packaging 验证器未改；引用旧快照 49/49 |
| g1-assets / metadata / build-enforcement 共 14 负例 | **未重跑**：门禁源码未改；引用旧快照（主套件 5 例本轮已重跑） |
| Debug/Release 408 全套 | **未重跑**：仅旧快照；本轮为 S3 56 + 受影响 S0/S1 回归，不可把 408 当作 R1 后全套结果 |
| Release TestBuild 显式构建 | 本轮未改 State；旧证据中的 Release TestBuild 哈希仍有效，但未重新生成 |

---

## 7. 未运行/限制（不扩大范围）

1. 仍未做生产 PKI/ACL/断电、机器级 store、服务账户；同用户并发“验证→读取→执行”原子性仍是 S1/S2 已声明的生产前限制；ALC 非沙箱。
2. 未进入 S4 会话/权限/RouteGate/完整租约线性化；S3 页面准入只是局部 fingerprint/generation 复核。
3. 未进入 S5 Trial/Updater/T10 系列；Updater 中的适配器仍只是 S1 复验适配，不是加载编排。
4. 真实 Windows 标签为真实窗口/控件，但操作由测试 API 驱动，不是物理鼠标/键盘轨迹；smoke 另有真实键盘检查。
5. 未执行脚本 `-Full` 全量路径（与逐项目命令等价）；定向路径本轮已复跑 13/13。
6. State/S1 向量/其余 14 个门禁负例未在本轮重跑，见 §6，仅作旧快照引用。

---

## 8. FG-2 结论（本轮）

- ChatGPT R1 的 6 项、Codex R1 的 7 项（去重后 7 个问题 + 共享身份附注）均已修复并有失败断言、修复实现、Debug/Release 及真实 UI 回归。
- 生命周期/页面持有/停止所有权/取消清理/材料不可变与身份核对在最终源码上通过；S3 56/56（两配置）。
- **FG-2 仍不是 PASS**：本轮是 R1 修复与工程复验，仍待网页 ChatGPT R2 独立复审；不冻结 ABI/格式，不授予生产许可，不进入 S4/S5。

---

## 9. 复跑

```powershell
# S3 专项（当前源码，唯一外部 lab）
pwsh -NoProfile -File tests\HIS.Portal.Tests.Runtime\run-s3-verification.ps1 `
  -Root F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal `
  -LabRoot F:\HIS.Portal-S3-Lab\s3-20261111-054033 `
  -Configuration Debug -Filter FullyQualifiedName~S3_R1
```

完整 S3：

```powershell
pwsh -NoProfile -File tests\HIS.Portal.Tests.Runtime\run-s3-verification.ps1 -Configuration Debug
pwsh -NoProfile -File tests\HIS.Portal.Tests.Runtime\run-s3-verification.ps1 -Configuration Release
```

S0/S1 回归与发布/门禁命令见 §5；均只读引用既有 lab，不覆盖旧结果。



