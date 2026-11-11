<!-- 2026-11-11：初次连接器部分读取中断，以下为定向重试成功后，从网页可见答复归档。会话：https://chatgpt.com/c/6af2d8ab-7dec-83ea-8dfe-a63a235fef5f -->

# HIS.Portal｜S3 R1 定向源码复审：核心生命周期

结论：CHANGES REQUIRED；FG-2：BLOCKED。

本轮所选门户连接器读取成功，已在源码中独立确认多项影响 S3 工程正确性的缺陷。它们不属于可以简单延期至 S4、S5 或生产 ACL 的事项。

## 一、本轮实际读取结果

`workspace_info` 成功，工作区为 `ff48f460d884 / his-vue-nestjs`。父工作区 `isRepo=false`，不能据此判断 HIS.Portal 子仓库的 Git 状态。

按指定顺序，以下六次 `read_file` 全部成功，没有发生连续内部错误：

| 文件（相对 `AvaClient/HIS.Portal/`） | 实读行号 |
| --- | --- |
| `src/HIS.Portal.Host/Plugins/PluginTabHost.cs` | 80–148 |
| `src/HIS.Portal.Host/Plugins/PluginHostPageAdapter.cs` | 54–88 |
| `src/HIS.Portal.Runtime/Lifecycle/PluginRuntime.cs` | 95–185 |
| 同上 | 225–245 |
| 同上 | 287–391 |
| 同上 | 443–460 |

以下发现来自本轮连接器直接读取的代码，不是照搬 Codex 本地结论。没有执行测试或修改文件。

## 二、已确认的 FG-2 阻断项

### S3-R1-01｜HIGH：成功打开页面后，PageHold 未移交

源码：

- `PluginTabHost.cs:89–106,118–145`
- `PluginHostPageAdapter.cs:58–65`
- `PluginRuntime.cs:225–239`

`AcquirePageHoldAsync()` 会增加 `PageReferences`，但 `PluginHostPageAdapter` 的构造没有接收 hold。成功打开后，`opened=true`，`finally` 只在 `!opened` 时调用回滚。

因此，本轮代码没有看到成功路径将 hold 的释放责任交给页面，也没有成功路径的对应释放调用。

影响： 关闭标签后引用计数无法归零，正常 `StopAsync()` 被 `PagesHeld` 拒绝，ALC 卸载受阻。

最小修复： 将 `PluginPageHold` 所有权转交页面适配器或独立的页面生命周期对象；`ReleaseAsync` 在 `finally` 中幂等释放 hold，包括插件 `ReleaseAsync` 抛异常的情况。

验收断言： 成功打开 → 引用数 1；成功关闭 → 引用数 0；重复关闭不负计数；保存失败/取消关闭时仍为 1。

### S3-R1-02｜MEDIUM：PageKeyMismatch 后未释放已创建的插件页

源码： `PluginTabHost.cs:99–106,141–145`

`CreatePage()` 已返回页面，随后发现 `page.Key` 不符时直接 `return Failed(...)`。此时 `adapter` 尚未构造，传给 `RollbackAsync` 的 `adapter` 为 null。

回滚入口因此未取得刚创建的 `IPluginPage` 对象。本轮可确认当前方法未将该页面交给释放路径。

影响： 失败页面可能遗留订阅、资源或插件内部引用。

最小修复： 从 `CreatePage` 返回起立即建立页面清理责任；所有提前返回、异常及取消路径均调用幂等 `ReleaseAsync`，成功挂载后才转移所有权。

验收断言： PageKeyMismatch → 零标签、零视图、零 PageHold、页面 Release 恰好一次。

### S3-R1-03｜CRITICAL：重启路径重复获取同一 SemaphoreSlim

源码：

- `PluginRuntime.cs:95–108`
- `PluginRuntime.cs:443–455`

`LoadAndStartAsync()` 已在第 97 行取得 `_gate`，遇到非 Started 的既有实例时，第 106 行调用 `UnloadCoreAsync(existing)`。

该重载又在第 448 行等待同一个 `_gate`，而外层直到第 185 行才释放。

这是确定的异步自锁路径，不需要依赖特殊文件系统竞态。

影响： 已停止或故障实例再次启动时可能永久等待，阻断正常生命周期。

最小修复： 将卸载所需状态在锁内原子登记，退出锁后执行卸载；或提供明确要求已持锁的内部方法，但不得在持锁路径再次 `WaitAsync`。

验收断言： `Load → Stop → Load` 和 `Faulted → Retry` 均在限定时间完成，实例与 ALC 登记无重复。

### S3-R1-04｜HIGH：启动取消没有完成失败清理

源码： `PluginRuntime.cs:121–185`

ALC 已创建后，`InitializeAsync`、`StartAsync`、`CreatePageFactory` 的异常捕获均排除 `OperationCanceledException`。

取消会直接离开方法；`finally` 只释放 `_gate`，并不卸载已创建的插件或移除诊断登记。

影响： 取消中的启动可能留下实例、ALC 与资源引用。

最小修复： 对加载成功后的所有失败/取消使用统一 `try/finally` 清理。清理应使用有界、独立的清理令牌，避免调用者的已取消令牌阻止资源回收。

验收断言： 在 Initialize、Start、工厂创建期间取消，均无 Started 实例、无残留页面、ALC 进入可观察卸载流程。

### S3-R1-05｜HIGH：页面持有检查未重新确认当前权威 State

源码： `PluginRuntime.cs:225–239`

`AcquirePageHoldAsync()` 仅检查内存实例为 `Started`，以及缓存的：

`slot.Material.RoutePublication == "Published"`

没有调用本轮可见的 `ValidateStillCurrentAsync`，也没有检查最新的 State generation、revision、packageHash 或墓碑。

而 `PluginTabHost.cs:96` 的注释声称会重新检查 generation/revision/fingerprint；注释与实际调用链不一致。

影响： 启动后 State 已变化，旧实例仍可能获得页面持有并进入创建流程。

最小修复： 在页面准入时通过材料提供者重新验证权威状态和完整加载指纹；对异步验证前后的实例身份与代际再次比较。挂载提交前还需一次最终准入校验，失败时释放新建页面。

验收断言： 启动成功后分别改变 State 代际、包哈希或墓碑状态，再请求开页：不得新增标签。

这属于 S3 的当前加载/页面准入责任，不能以 S4 完整 RouteGate 尚未完成为由延期。

### S3-R1-06｜HIGH：停止路径可重入，并绕过 CanStopAsync

源码： `PluginRuntime.cs:287–328,334–370`

发现两个独立问题：

1. `StopAsync()` 只拒绝 `Stopped/Unloaded`，未拒绝已经 `Stopping` 的实例；第 299 行可重复设置 Stopping，随后多次执行插件 `CanStopAsync/StopAsync`。
2. `StopAndUnloadAsync()` 对 Started 实例直接进入 `Stopping`，第 361 行调用插件 `StopAsync()`，完全跳过 `CanStopAsync()`。

同时，插件停用调用在锁外进行，另一条停用路径可观察到中间状态并继续操作。

影响： 并发 Stop/Unload 可能重复执行停止逻辑；插件明确拒绝停止时，仍可能被直接卸载。

最小修复： 建立唯一停止状态所有者，只有一次调用能从 Started 转入 Stopping；正式停用统一先经过 `CanStopAsync`，拒绝则恢复 Started 且保留实例。卸载必须等待唯一停止流程完成，不得并发越过。

验收断言： 两个并发 Stop 和一个 StopAndUnload 只有一次实际停止；`CanStop=false` 时实例仍 Started，卸载次数为零。

## 三、与 Codex 本地双轴发现的对照

| Codex 本地发现 | 本轮独立源码判断 |
| --- | --- |
| 成功打开 PageHold 未转移 | 确认，R1-01 |
| PageKeyMismatch 提前返回未释放 | 确认存在缺失清理责任，R1-02 |
| 停止后重启重复取得信号量 | 确认，R1-03 |
| 取消启动未清理 | 确认，R1-04 |
| PageHold 只检查缓存 Published | 确认，R1-05 |
| Stop 重入或绕过 CanStop | 确认，R1-06 |

需要保留一项审查边界：本轮没有读取 `RollbackAsync` 的完整实现、`PluginPageHold` 类和诊断内部代码。因此，上述结论针对已明确可见的控制流和所有权缺口；尚未声称执行过内存泄漏或死锁的动态复现。

## 四、阶段裁定

| 项目 | 裁定 | 依据 |
| --- | --- | --- |
| P2-050 Runtime ALC/生命周期 | CHANGES REQUIRED | R1-03/04/05/06 |
| P2-051 Host 标签集成 | CHANGES REQUIRED | R1-01/02/05 |
| P2-052 草稿与关闭 | CHANGES REQUIRED | PageHold 释放未闭环，停止可能越过持有约束 |
| P2-053 诊断与卸载 | BLOCKED | 生命周期基础存在阻断，且本轮未读诊断内部实现 |
| FG-2 | BLOCKED | 生命周期、页面状态与持有/卸载证据不满足设计门槛 |

建议修复顺序： 先解决 R1-03 的自锁和 R1-06 的停止单一所有权，再修 R1-01/02 的页面资源交接、R1-04 的取消清理，最后完成 R1-05 的 State 页面准入复核。之后补齐确定性回归，并重新审查 P2-053 的弱引用和 `UnloadPending` 真实性。

本轮发现的是非生产 S3 自身需要闭环的问题，与生产前的同用户路径隔离、ACL、PKI 或 D-CONF 决策不同。当前不授予 FG-2、ABI 冻结或生产批准；没有运行命令、修改文件，也没有输出攻击或复现代码。
