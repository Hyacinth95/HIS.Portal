# S3 R2 复审修复执行与统一工程验收证据

- 日期：2026-11-11（Asia/Shanghai）
- 工作区：`F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal`；基线 `2d3b87398887d14d20ee8d460d4c888c28922aa3`
- 输入：`docs/verification/S3-CHATGPT-REVIEW-R2.md`（R2-01～04）、`S3-CODEX-REVIEW-R2.md`（R2-L1～L5、R2-H1）
- 环境：Windows 11 10.0.22621 x64；.NET SDK 10.0.403；PowerShell 7
- 结论：两份 R2 审查的 10 个问题点（CG 4 + Codex 6，按标题去重后 9 类）均已修复并有可区分旧行为的回归；**同一最终源码**完成 Debug/Release 各 **439/439**、State 96/96、49/49 向量、Release TestBuild、发布隔离、83 项必需 smoke、G1–G5/DG-1、19/19 负例。**FG-2 仍不是 PASS**，待 R3；未进入 S4/S5

---

## 1. 本轮范围与保留

延续 R1 工作树，**未** commit/stash/reset/push；未删除任何历史 lab、旧证据、旧未跟踪材料。R1 已通过的“成功关闭归还 hold”“PageKeyMismatch 清理”“已验证材料不可变”“共享/私有程序集身份”未重做。

| 文件 | R2 变更 |
| --- | --- |
| `src/HIS.Portal.Runtime/Lifecycle/PluginRuntime.cs` | 每实例身份（slot + AlcId + generation）；迟到 auto-stop/cleanup/stop 绑定原实例；refs 增减与 Stop 判定统一在 slot 门内；Dispose 内部排空、重复/并发安全；启动失败/已启动停止失败/已停止/待回收四态区分；Faulted 不再一律可卸载；迟到成功 Start 先受控停止，迟到 Stop 完成才卸载；UnloadPending 弱引用抑制同版本；有界回调改为后台执行同步段、轮询取消、超时不同步等待插件取消回调；CreatePageFactory 的 OCE/同步异常统一清理 |
| `src/HIS.Portal.Runtime/Lifecycle/PluginRuntimeOptions.cs` | 新增 `FactoryTimeout`、`AutoStopStartDelay`（后者仅测试/诊断，生产默认 0） |
| `src/HIS.Portal.Runtime/Diagnostics/PluginRuntimeDiagnostics.cs` | 新增 ALC 绑定重载（SetState/PageReferences/Subscriptions/RemoveInstance），旧实例迟到回调不能改写新实例诊断；新增 `StopRequired` |
| `src/HIS.Portal.Host/Navigation/HostTabManager.cs` | 打开事务：发布/挂载/激活失败原子撤回，恢复原活动页；不借用 CanClose；Release/事件失败记录并继续；`ReleaseAllAsync` 逐页清理 |
| `src/HIS.Portal.Host/Plugins/PluginHostPageAdapter.cs` | 事件解除、页面释放、hold 归还各自独立尝试并记录；首个错误在结构清理后上抛给管理器；ALC 绑定订阅/引用计数 |
| `src/HIS.Portal.Host/Plugins/PluginTabHost.cs` | Rollback 改用 `RollbackOpenAsync`，不再走普通 `TryCloseAsync`；记录回滚/释放失败 |
| `src/HIS.Portal.Host/Shell/HostShellWindow.axaml.cs` | `PageFailure` 记录；视图释放/移除异常不跳过结构清理；无视图时抛错以触发打开事务撤回 |
| `tests/HIS.Portal.Tests.Runtime/S3R2RegressionTests.cs` | 新增 15 项确定性 R2 回归 |
| `tests/HIS.Portal.Tests.Runtime/P2_051_052_HostTabTests.cs` | 新增 3 项真实 Windows R2 UI 回归 |
| `tests/fixtures/...V1/V2` | 确定性开关：CanStop/Stop 抛错/挂起/取消、同步段阻塞、取消注册回调阻塞、工厂取消/阻塞、CanClose=false、激活/释放抛错、按插件限定 |

未改 S0 壳结构、S1 验证器、S2 State 语义、S4/S5；未新增生产信任捷径或测试材料到发布目录。

---

## 2. 两份审查逐项映射

### 2.1 R2-01 / R2-L2：旧 auto-stop 不能作用于新实例；引用计数同一同步

- **旧行为**：`ReleasePageHoldAsync` 只捕获 `pluginId`，延迟任务重新查找当前实例；旧请求可停掉后来启动的新实例。引用增减与 Stop 判定不在同一协议内。
- **修复**：auto-stop 任务携带 `Slot + AlcId + Generation`，在取得**该 slot 的 transition** 后复核 `IsCurrentIdentity`、`PageReferences==0`、`State==Started`；不满足即记录 `auto-stop-stale` 丢弃。页面引用增减、`Stopping` 预留和 auto-stop 判定统一在 `slot.Gate` 内；取得 transition 后才改变生命周期。
- **回归**：`S3_R2_AutoStopTask_IsBoundToTheOriginalInstance`（延迟 500ms；显式卸载旧实例并启动新实例；900ms 后新实例仍 Started、`stopped` 仅 1 次、存在 `auto-stop-stale`）；`S3_R2_PageReferences_ConcurrentAcquireReleaseHasNoLostCount`（12 并发放取/释放，末值 0）。
- **证据**：`r2-green1` / `s3-r2-debug-final3` 通过；旧行为下该测试会看到新实例被停（journal `stopped` 变 2）。

### 2.2 R2-02 / R2-L1：Dispose 真正排空，且不因 disposed 保护跳过内部路径

- **旧行为**：`DisposeAsync` 先置 `_disposed=1`，再调用公开 `StopAndUnloadAsync`；入口 `ThrowIfDisposed` 抛错被 `StopAllAsync` 吞掉，运行中实例不会被停止/卸载。
- **修复**：`_disposeState` 区分 Active/Disposing/Disposed；`DisposeAsync` 只关闭新准入，内部 `DrainAsync` 直接运行实例转换（不经过公开 `ThrowIfDisposed`）；逐 slot 记录 `drain-result`/`drain-blocked`/`drain-error`；一个拒绝停止不会阻止后续实例；重复/并发 Dispose 复用同一任务，第二次不再重跑生命周期。
- **回归**：`S3_R2_Dispose_StopsAndUnloadsTheStartedInstance_AndIsIdempotent`（不预先 Stop，Dispose 后 `Unloads` 恰 1、`stopped` 1、状态 null、重复 Dispose 不重复卸载、Dispose 后 `StopAll` 抛 ODE）；`S3_R2_Dispose_RefusedStopDoesNotBlockOtherInstances`（中性插件 CanStop 拒绝，另一插件仍卸载；拒绝实例保持 Started 并有 `drain-result unloaded=False`）；`S3_R2_ConcurrentLoadAndDispose_DoesNotPublishAStartedInstance`（gate 控制 load 在验证中，Dispose 先完成；load 返回 Busy，绝不 Started）。

### 2.3 R2-03 / R2-H1：打开失败不留下已发布孤儿标签；释放异常仍完成宿主一致性

- **旧行为**：`HostTabManager.OpenAsync` 先 `_documents.Add` 再挂载/激活；失败后 `PluginTabHost` 用普通 `TryCloseAsync` 回滚，`CanClose=false` 会拒绝，页面/视图/活动页可能残留；适配器事件解除在 hold 的 finally 之外。
- **修复**：
  - `HostTabManager.OpenAsync` 成为事务：记录 previous active；`PageOpened`/激活失败时在持锁内调用 `RollbackOpenCoreAsync`，**不询问 CanClose/ClosePrompt/Exit**，移除文档、发 PageReleasing 拆视图、释放页面、恢复 previous active；异常继续向调用方抛出。
  - 新增 `RollbackOpenAsync` 供 `PluginTabHost` 显式撤回；不再调用普通关闭。
  - `PageReleasing`/`PageClosed`/`ActiveChanged`/页面释放异常各自捕获并记录 `PageFailure`，结构清理不跳过；`ReleaseAllAsync` 逐页清理，单页释放异常不终止剩余页。
  - 适配器分别尝试 Unsubscribe、页面 Release、hold Release，记录 `page-release-failed` 等，随后把首个异常交给管理器记录；`HostShellWindow` 移除视图失败不阻止 `_views.Remove`。
  - 最终 State 复核仍在实际挂载/入表前（`RevalidatePageHoldAsync`），未新增 S4 route gate。
- **回归（真实 Windows/Avalonia）**：
  - `S3_R2_FailedActivation_WithCanCloseFalse_RollsBackAndRestoresActivePage`：先打开工作区，再以 `CanClose=false` + 激活抛错打开插件；结果 Failed，Tab=1、View=1、RegisteredViews=1、Active=workspace、refs=0、订阅=0、`page-released` 1 次。
  - `S3_R2_ReleaseException_StillClosesPageAndReturnsTheHold`：页面 Release 抛错仍关闭成功，Tab/View/Registered=0、refs/订阅=0、`page-release-failed` 记录。
  - `S3_R2_ExitReleaseException_CleansEveryPageAndRecordsTheFailure`：确认退出时释放抛错，Tab/View/Registered=0、Active=null、运行诊断 `page-release-failed`、宿主诊断 `release-exit` 记录；SaveFailed/用户取消路径沿用既有 S0 测试（未改）。

### 2.4 R2-04：CreatePageFactory 的插件 OCE 必须统一清理

- **旧行为**：内层 catch 排除 OCE、外层取消 catch 要求调用者 token、一般 catch 也排除 OCE；插件自身抛 OCE 时逃逸，已装载实例未走失败卸载。
- **修复**：`CreatePageFactory` 通过有界后台调用执行；`Faulted(OperationCanceledException)` 与调用者取消分开归类，两者都进入 `FailStartedSlotAsync`：先 `CanStopAsync`/`StopAsync` 受控停止，成功后才卸载；停止拒绝/失败则保留 Faulted 所有权与诊断。同步异常同样走该路径。
- **回归**：`S3_R2_FactoryCancelledByPlugin_IsCleanedUpAndRestartable`：不抛异常，结果 `PageFactoryMissing` 且 detail 含 plugin cancelled；无 Started、无实例、`Unloads` 1、`stopped` 1；清开关后同 runtime 重启成功。`S3_R2_SyncFactoryTimeout_IsBoundedAndOtherPluginsContinue` 覆盖同步阻塞；`S3_R2_SyncInitializeTimeout_...`、`S3_R2_StartTimeout_DoesNotBlockOnSyncSegmentOrCancellationCallback` 覆盖初始化/启动同步段。

### 2.5 R2-L3：回调同步前段、调用者取消、超时路径不阻塞

- **旧行为**：先同步调用 `action(token)`，同步段/同步取消回调占住调用线程；超时后同步 `await` 清理宽限；调用者取消要等回调/超时才被察觉。
- **修复**：
  - `Initialize/Start/CanStop/Stop/CreatePageFactory` 一律 `Task.Run` 调到后台，同步阻塞段不再占调用线程；调用者取消通过 25ms 轮询及时观察（不注册会同步执行插件的取消回调）。
  - 超时/取消只返回 `Abandoned`（带后台 call 任务），**不同步等待插件取消回调**；`BeginCancel` 在独立后台 Task 执行，插件注册的阻塞 cancel callback 不阻塞 runtime 调用者；正常完成释放 CTS/registration。
  - 不合作回调由 `CleanupWhenCallbackCompletesAsync` 等待其返回，再在该实例转换下决定受控停止/卸载；等待期间 `CleanupPending` 保留所有权，其他插件/UI 继续。
  - 无界等待被限制为有界 transition 尝试（4 次，失败记录 `cleanup-blocked`，不无限 Task）。
- **回归**：`S3_R2_StartTimeout_DoesNotBlockOnSyncSegmentOrCancellationCallback`（同步 Start 3s + 取消回调 3s，300ms 超时，实测 <2s；另一插件正常 Started）；`S3_R2_SyncInitializeTimeout_IsBoundedAndOtherPluginsContinue`；`S3_R2_SyncFactoryTimeout_IsBoundedAndOtherPluginsContinue`；`S3_R2_StopTimeout_LateSuccessIsConfirmedBeforeUnload` 覆盖 Stop 超时后台完成。测试用 EnvScope 自行清开关并等待迟到回调收尾。

### 2.6 R2-L4：停止/卸载状态区分，Faulted 不一律可卸载

- **旧行为**：启动失败与已启动后停止失败都只有 Faulted；StopAndUnload/Unload/Load 重试把 Faulted 当可卸载；迟到成功 Start 可能直接卸载，迟到 Stop 不确认完成就进入卸载。
- **修复**：slot 增加 `EverStarted`、`StopCompleted`、`StopPending`、`CleanupPending`；规则：
  - `!EverStarted` 的 Faulted = 启动失败，清理可卸载；
  - `EverStarted && !StopCompleted` 的 Faulted = 已启动未证实停止，`UnloadAsync` 拒绝 `StopRequired`；`StopAndUnload`/`Load` 重试先重新走 `CanStop→Stop`，只有成功后才卸载；
  - `Stopped && StopCompleted` 才正常卸载；
  - 迟到成功 Start：cleanup 将其标为 `EverStarted`，先受控 Stop；拒绝/失败保留 Faulted，不卸载；
  - 迟到 Stop：只有 call 成功才置 `StopCompleted` 并卸载；faulted/cancel 保留 Faulted 不卸载。
- **回归**：`StopFailure_RetainsOwnership...`（Stop 抛错后 StopAndUnload/Unload/Load 重试均不卸载；清开关后重试成功，`stopped` 1、`started` 2）；`CanStopFailure...`；`CanStopTimeout_Retains...`；`StopTimeout_LateSuccess...`（返回 Pending 时 `Unloads` 空，迟到 Stop 成功后才 1 条 Unloaded）；`LateStartSuccess_IsControlledStoppedBeforeUnload`（超时后未 Started，迟到 Start 成功后 `stopped` 出现才 Unloaded）。
- **诊断绑定**：`SetState/Adjust.../RemoveInstance` 使用 slot 的 `AlcId`，旧 ALC 迟到写入记录 `state-ignored-stale` 等，不污染新实例。

### 2.7 R2-L5：UnloadPending 保留弱引用并抑制同版本重载

- **旧行为**：卸载观察 Pending 时移除槽，允许同版本立即重载，旧 ALC 仍活着。
- **修复**：`PendingUnload` 仅保留 ALC/实例弱引用、AlcName/AlcId/version/detail/时间；`CanLoadVersion` 在每次 Load 时检查同 plugin+version，弱引用仍存活则返回 `UnloadPending` 并记录 `unload-suppressed`；弱引用死亡后移除并记录 `unload-reclaimed`，允许重载。文件/版本目录与诊断 unload 记录保留，不做删除。
- **回归**：`S3_R2_UnloadPending_SuppressesSameVersionReloadUntilCollected`：保留实例 → StopAndUnload Pending → 同版本 Load 返回 UnloadPending、版本文件存在；释放强引用并 GC 后 `IsUnloadPending=false`，重载 Started。Release 下用 `GC.KeepAlive` 确保强引用真实跨卸载；Debug/Release 均通过。

---

## 3. 红/绿记录

| 阶段 | 证据 | 结果 |
| --- | --- | --- |
| 新增 R2 断言首次实现运行 | `results\r2-red1\r2-red1.trx`、`logs\r2-red1.log` | 15 项中 **8 失败/7 通过**：调用方局部 `LoadedPlugin` 在卸载观察期间仍持有 ALC（Dispose/Faulted/auto-stop 等显示 Pending）、迟到/工厂清理断言未满足；这些是实际失败断言，暴露实现层引用/清理缺陷 |
| 修正引用与清理后 | `results\r2-red2\r2-red2.trx` | 14/15（仅 FactoryCancel 仍 Pending，定位为异常对象/局部引用阻止回收） |
| 工厂异常释放后 | `results\r2-green1\r2-green1.trx` | **15/15** |
| UI 事务首次 | `results\r2-ui1\r2-ui1.trx` | 2/3（退出释放异常未反映到宿主诊断，因适配器吞掉异常） |
| 适配器上抛后 | `results\r2-ui2\r2-ui2.trx` | **3/3** |
| 最终 S3 Debug | `results\s3-r2-debug-final3\s3-r2-debug-final3.trx` | **74/74** |
| 最终 S3 Release | `results\s3-r2-release-final2\s3-r2-release-final2.trx` | **74/74** |
| 脚本定向 | `results\debug-s3-20261111-131942\s3-debug.trx` | **18/18**（15 R2 + 3 UI R2），exit 0 |

说明：S3 测试类最终禁用 xunit 并行（进程级 fixture 开关/日志目录共享）；脚本曾因并行出现过 1 次 18 项中 1 项 late-start 超时，串行后 18/18。在“不 commit/stash/reset、保留工作树”的约束下，没有另行回退源码生成旧实现 TRX；上述测试按旧行为设计（例如旧 auto-stop 会命中新实例、旧 Dispose 会跳过、旧回滚走 CanClose），红记录来自首次实现运行的实际失败，最终为绿。新增测试计数：S3 由 56 增至 **74**（P2-050 31、P2-051/052 13、P2-053 4、S3R1 11、S3R2 15）。

---

## 4. 统一工程验收（同一最终源码）

路径缩写：`<dbg>`=`F:\HIS.Portal-S3-Lab\s3-20261111-054033`；`<rel>`=`C:\HIS.Portal-S3-Lab\s3-20261111-074948-release`。

| 项目 | 命令（摘要） | 退出码 | 结果/证据 |
| --- | --- | --- | --- |
| S3 Debug | `dotnet test ...Tests.Runtime -c Debug --no-build` | 0 | **74/74** `<dbg>\results\s3-r2-debug-final3\s3-r2-debug-final3.trx` |
| S3 Release | 同上 `-c Release` | 0 | **74/74** `<rel>\results\s3-r2-release-final2\s3-r2-release-final2.trx` |
| S3 脚本定向 | `run-s3-verification.ps1 -Filter S3_R2` | 0 | **18/18** `<dbg>\results\debug-s3-20261111-131942\s3-debug.trx` |
| S0 baseline Debug/Release | `dotnet test ...Tests` | 0/0 | 23/23、23/23（`results\final2-debug-baseline`、`<rel>\results\final2-release-baseline`） |
| S0 Unit Debug/Release | `dotnet test ...Tests.Unit` | 0/0 | 64/64、64/64 |
| S1 Packaging Debug/Release | `dotnet test ...Tests.Packaging` | 0/0 | **182/182、182/182** |
| S2 State Debug/Release（无 RID，S2 输出契约） | 逐项目 no-RID build + `dotnet test`；`HIS_PORTAL_S2_TEST_ROOT`、`HIS_PORTAL_S2_DRIVER` 显式 | 0/0 | **96/96、96/96**（含六切点）；`results\final-debug-state`、`<rel>\results\final-release-state` |
| 合计 Debug/Release | 23+64+182+96+74 | 0/0 | **439/439 各配置**（逐项目装配，非单条 solution 命令；solution 级 RID 仍不支持 NETSDK1134） |
| S1 向量 | `HIS.Portal.PackageTool.dll vectors --out <lab>\vectors-r2` | 0/0 | Debug/Release 均 `total=49 pass=49 fail=0`；`vectors-r2\vectors-results.json` |
| Release TestBuild | `dotnet build tests\HIS.Portal.State.TestBuild -c Release` | 0 | `...\bin\HIS.Portal.State.TestBuild\release\HIS.Portal.State.TestBuild.dll`，SHA256 `A2BF2F84EFEC2177F3B7745F8F2D0493B0EE383C93F1EC7F4EDDE92AF9556198` |
| Debug TestBuild | 同上 `-c Debug` | 0 | SHA256 `C19D4C19029405CD94F97A1FE3B7C4BA496C535806972942D68BF917E3985297` |
| 正式发布 | `dotnet publish Host -c Release -r win-x64 --no-restore -o <rel>\publish-r2b\host` | 0 | 64 文件；构建内 G1–G5 PASS；`logs\publish-r2b-host.log` |
| 发布隔离 | `verify-host-publish.ps1` + 手工扫描 | 0 | G5 PASS；fixture/TestBuild/TestDriver/PackageTool/Tests/Gates/xunit/私钥命中 **0** |
| 83 项必需 smoke | `HIS.Portal.Host.exe --no-plugins --self-test` | 0 | **100 checks / 83 required / 83 passed / 0 failed**；15 截图；真实键盘 true；store unchanged true；`smoke-r2b\self-test.json` |
| 正向门禁 | `run-gates.ps1` | 0 | G1–G5、DG-1 全 0；`logs\gates-r2b-positive.log` |
| 负例门禁 | 主套件 5 + G1 assets 6 + metadata 6 + build-enforcement 2 | 0 | **19/19 拒绝**；最终负例在 F lab：`logs\gates-r2b-negative-main-f.log`(5)、`gates-r2b-g1-assets-f.log`(6)、`gates-r2b-metadata-f.log`(6)、`gates-r2-build-enforcement-f.log`(2) |

真实 Windows 标签截图：Debug `<dbg>\evidence\p2-051-plugin-tab.png`（56,720 B，13:16:23）；Release `<rel>\evidence\p2-051-plugin-tab.png`（56,727 B，13:18:43）；仅作为整套 S3 运行中的真实窗口证据，R2 事务测试本身由同一真实窗口/控件执行。

---

## 5. 容量、配置与未运行项

- 最新磁盘复测：**C 仅剩 0.12 GiB**、F 35.16 GiB、D 2.81、E 0.99；C Release lab 原占 1.86 GiB。最后一项 `test-build-enforcement.ps1` 首次在 C 上因磁盘不足（复制 `libSkiaSharp.pdb` 失败）未得到 `ForbiddenPublish` 而退出 1；改在 F lab 重跑同一脚本后 G4/G5 均按要求拒绝（exit 1 + 正确 token），最终 19/19 负例成立。
- 受容量限制，未新建第二套完整 lab；所有新 TRX/日志/截图写入既有 F/C lab 的**唯一新子目录**（`s3-r2-*`、`final2-*`、`r2-*`、`vectors-r2`、`publish-r2b`、`smoke-r2b`），旧目录未覆盖/删除；S3 测试类已禁用并行，避免进程级 fixture 开关互相污染。
- 网络/配置障碍：State 无 RID 构建后，Host 的 RID 资产被改写；重新 restore 需拉取未缓存的 `SkiaSharp.NativeAssets.Linux/WebAssembly`，NuGet 网络当时返回 EOF/SSL 错误。最终使用既有 RID `project.assets.json` 与 `dotnet publish --no-restore` 成功发布 64 文件；未通过联网补包，也未删除旧 lab。该事实不影响已运行的 439 项、向量、发布/门禁，但说明“从干净状态全量 restore”本轮未重新执行。
- 未运行：`run-s3-verification.ps1 -Full` 单脚本路径（其逐项目等价命令已分别执行）；单条 solution 级 `-p:RuntimeIdentifier` 构建（已知 NETSDK1134，未改工程）；S4 会话/RouteGate/租约、S5 Trial/Updater 编排、生产 PKI/ACL/断电验收；物理鼠标轨迹（smoke 有真实键盘/窗口检查）；未做 ABI/包/状态格式冻结。
- 未新增生产测试信任、未把测试材料带入发布、未改 S0 壳。

---

## 6. FG-2 结论

- R2-01～04 与 Codex L1～L5/H1 的阻断项均有源码闭环、失败断言/红记录和最终绿回归；R1 已通过项未回退。
- 同一最终源码完成 S3 Debug/Release 74/74、State 96/96、49 向量、Release TestBuild、439 项装配测试（各配置）、19 负例、83 必需 smoke、发布隔离与门禁。
- **FG-2 仍不是 PASS**：这是 R2 修复与统一工程证据，需网页 ChatGPT R3/Codex 串联独立复审；不宣布通过，不进入 S4/S5，不授予 ABI/格式冻结或生产许可。

---

## 7. 关键复跑命令

```powershell
$root='F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal'
$dbg='F:\HIS.Portal-S3-Lab\s3-20261111-054033'
$rel='C:\HIS.Portal-S3-Lab\s3-20261111-074948-release'
$dotnet="$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"

# S3 定向（R2）
pwsh -NoProfile -File "$root\tests\HIS.Portal.Tests.Runtime\run-s3-verification.ps1" `
  -Root $root -LabRoot $dbg -Configuration Debug -Filter "FullyQualifiedName~S3_R2"

# S3 全量 Debug / Release
& $dotnet test "$root\tests\HIS.Portal.Tests.Runtime\HIS.Portal.Tests.Runtime.csproj" -c Debug --no-build --no-restore `
  -p:Platform=x64 -p:ArtifactsPath="$dbg\artifacts" -p:RuntimeIdentifier=win-x64
& $dotnet test "$root\tests\HIS.Portal.Tests.Runtime\HIS.Portal.Tests.Runtime.csproj" -c Release --no-build --no-restore `
  -p:Platform=x64 -p:ArtifactsPath="$rel\artifacts" -p:RuntimeIdentifier=win-x64
```

发布/门禁/smoke 命令见 §4；State 无 RID 与 Driver 路径见 §4 行。所有新结果均在唯一子目录，可逐项对应 TRX/日志。






