<!-- 2026-11-11：网页 ChatGPT 通过门户连接器实读后回复，按页面段落归档。会话：https://chatgpt.com/c/6af2d8ab-7dec-83ea-8dfe-a63a235fef5f -->

# HIS.Portal｜S3 修复后源码复审 R2 / FG-2

## 一、本轮实读与已确认的修复

本轮已成功调用所选「Codex with ChatGPT · 门户程序」，工作区为 `ff48f460d884 / his-vue-nestjs`。已读取 `S3-R1-EXECUTION-EVIDENCE.md:1–197`、Runtime 生命周期、Host 页面适配、R1 回归测试以及部分加载实现。连接器读取成功，但父工作区 `isRepo=false`，不能证明 HIS.Portal 子仓库 HEAD 或工作树状态。

首先确认两项原始缺陷已有直接源码闭环：

| R1 缺陷 | 源码裁定 | 实读依据 |
| --- | --- | --- |
| R1-01 成功打开后 PageHold 未移交 | PASS | `PluginTabHost.cs:118–121` 将 hold 转交适配器；`PluginHostPageAdapter.cs:72–87` 在释放页面的 `finally` 中归还 |
| R1-02 PageKeyMismatch 未释放原始页 | PASS | `PluginTabHost.cs:89–115,165–178,192–278` 已建立原始页与适配器分别负责的清理路径 |

相应测试 `P2_051_052_HostTabTests.cs:351–421` 明确检查真实 Windows 标签关闭后 references=0、订阅数=0、Tab/View=0、可控卸载成功，以及 PageKeyMismatch 的页面释放次数。

这两项不再需要按 R1 原缺陷返工。其他生命周期及并发问题仍需结合完整控制流判定。

## 二、发现三个仍需修复的 FG-2 阻断项

### R2-01｜HIGH：旧页面的自动停用任务可能作用于新实例

实读： `src/HIS.Portal.Runtime/Lifecycle/PluginRuntime.cs:409–440,480–500,977–986`

`ReleasePageHoldAsync` 在引用归零后启动后台任务，但只捕获 `pluginId`：

- 原页面释放时，创建旧实例的自动停用请求。
- 请求尚未执行时，旧实例可能已被其他生命周期操作卸载，新实例已启动。
- 后台任务最终调用 `StopAndUnloadAsync(pluginId)`，会重新查找当前实例，没有检查发起请求时的 Slot/AlcId。

这与“旧 auto-stop 任务不会影响已重启实例”的目标不一致。现有 `S3R1RegressionTests.cs:294–317` 只验证自动停用遵守 `CanStopAsync`，没有覆盖旧任务延迟执行后的实例身份。

最小修复： 自动停用请求绑定原 Slot 与 AlcId，在取得该 Slot 的转换所有权后，确认它仍是当前实例、引用为零且处于可停状态；不满足即丢弃旧请求。

验收断言： 旧版自动停用请求延迟执行期间完成受控重启，新实例必须保持 Started，且 `CanStop/Stop/Unload` 调用计数不增加。

### R2-02｜HIGH：Runtime.DisposeAsync 实际绕过了全部停止清理

实读： `PluginRuntime.cs:443–445,480–482,555–581,1018–1022`

`DisposeAsync` 先设置 `_disposed=1`，再调用 `StopAllAsync()`；后者循环调用公开的 `StopAndUnloadAsync()`，而该方法入口执行 `ThrowIfDisposed()`。

异常又被 `StopAllAsync:567–571` 捕获并忽略。因此，对仍有运行中实例的 Runtime 执行 `DisposeAsync`，不会通过这条路径真正停止或卸载它们。

最小修复： 区分“禁止新外部操作”的 Disposing 状态与内部清理权限；实现不经过公开 `ThrowIfDisposed` 的内部批量停止流程。清理过程中仍须遵守页面持有与 CanStop 约束，并记录拒绝或 Pending。

验收断言： 一个 Started 实例不预先调用 Stop/Unload，直接执行 `DisposeAsync`；必须观察到正确的 CanStop→Stop→Unload 顺序，或有明确且可追溯的拒绝/待清理结果，而不是静默跳过。

### R2-03｜HIGH：打开失败后可能留下已登记、但已释放的孤儿标签

实读：

- `Host/Navigation/HostTabManager.cs:71–103,145–156,284–303`
- `Host/Plugins/PluginTabHost.cs:138–178,192–232`
- `Host/Shell/HostShellWindow.axaml.cs:153–171,375–392`

`HostTabManager.OpenAsync` 先把页面加入 `_documents`，再触发挂载与 `OnActivatedAsync`。如果挂载或激活失败，`PluginTabHost` 会尝试通过正常的 `TryCloseAsync` 回滚。

但 `TryCloseAsync` 会拒绝 `CanClose=false` 的页面。此时回滚代码仍可直接释放适配器，却没有保证从 `_documents` 移除该页面；`AbandonPluginView` 也只移除准备登记的视图，不负责移除标签管理器中的页面。

影响： 页面打开返回失败后，可能留下已释放的标签、无效活动页或仍挂载的视图，违反设计 §6.6.3 的生命周期要求。

最小修复： 让 `HostTabManager` 的未完成打开事务支持原子撤销，不通过用户正常关闭/CanClose 决策。撤销时恢复活动页、移除标签与视图，再幂等释放插件页和 hold。

验收断言： 对 `CanClose=false` 的插件页，在挂载或首次激活阶段发生异常，最终必须满足 Tab=0、View=0、refs=0、订阅=0；再次打开相同 PageKey 不受残留影响。

这三项由本轮实读控制流直接支持，均不能仅靠新增全量测试而不改代码解决。

### R2-04｜MEDIUM：插件工厂抛出非调用者取消异常时，启动清理不完整

实读： `PluginRuntime.cs:244–281`

`CreatePageFactory()` 抛出 `OperationCanceledException`，但调用者的 `cancellationToken` 未取消时：

- 内层 `catch` 明确排除了该异常；
- 外层取消捕获要求调用者令牌已取消；
- 外层一般异常捕获同样排除 `OperationCanceledException`。

异常因而直接传播；`finally` 只释放转换信号量。已装载的插件没有进入统一失败卸载路径。

最小修复： 对插件自身抛出的取消异常与调用者取消分别归类，但都执行统一清理。验收应断言无 Started 实例、无未登记的 ALC 持有者、诊断结果完整，后续重启不依赖再次启动时顺带清理旧对象。

## 三、R1 六项逐项闭环裁定

| R1 项 | R2 裁定 | 源码依据与限制 |
| --- | --- | --- |
| R1-01 页面持有所有权 | PASS | `PluginTabHost.cs:118–121`、`PluginHostPageAdapter.cs:72–87`；关闭后归还 hold |
| R1-02 PageKeyMismatch | PASS | `PluginTabHost.cs:109–115,165–278`；原始页有独立释放路径。其他挂载失败仍有 R2-03 |
| R1-03 重启自锁 | PASS（原缺陷） | `PluginRuntime.cs:128–156,1013–1016`；每插件转换槽取代嵌套 `_gate`。但旧自动停用竞态 R2-01 未关闭 |
| R1-04 取消/超时清理 | CHANGES REQUIRED | `PluginRuntime.cs:185–242,787–848` 对有界 Initialize/Start 已建立迟到回调隔离；同步工厂异常仍存在 R2-04 |
| R1-05 权威 State 准入 | PASS（S3 范围） | `PluginRuntime.cs:341–407`；获取同一实例工厂与 hold，并通过提供者复核 State/指纹 |
| R1-06 Stop 所有权与 CanStop | CHANGES REQUIRED | `PluginRuntime.cs:443–652` 的单转换所有者和 CanStop 路径已改善；但 R2-01、R2-02 仍破坏完整停止/卸载生命周期 |

R1 原始修复整体评价：主要修复方向正确，但尚不足以给出 S3 源码 PASS。

## 四、其余关键边界的核验

| 检查 | 本轮结果 | 实际依据 |
| --- | --- | --- |
| 权威快照 + 当前 S1 复验 | PASS | `CommittedPackageMaterialProvider.cs:76–126,257–314`；使用 State 权威读、RetainedReverification，并匹配包身份/Manifest |
| 目录清单与实际加载字节 | PASS（声明的同用户边界内） | Provider `128–209,317–435`；文件逐项哈希、重读比较；`VerifiedLoadFile.OpenRead()` 从持有字节创建流 |
| 已验材料不可变 | PASS | `LoadMaterial.cs:57–80,89–131`；复制数组，文件集合只读 |
| 共享身份与私有 DLL 禁止 Host 回退 | PASS | `PluginLoadContext.cs:59–140`；共享程序集经 Default ALC 解析，私有缺失抛错；原生依赖 fail closed |
| 迟到 Initialize/Start 回调不发布 Started | PASS | `PluginRuntime.cs:185–242,787–848`；`CleanupPending` 保留所有权，返回后执行清理 |
| 正常 UI 关闭 refs/订阅归零 | PASS | `PluginHostPageAdapter.cs:72–109`；UI 测试 `P2_051_052_HostTabTests.cs:351–390` 验证 refs=0、订阅=0、可控卸载成功 |
| PageKey 去重、保存失败、取消/放弃 | PASS | UI 测试 `101–146,204–320`；沿用 S0 标签与退出协调器 |
| 卸载/UnloadPending 真实性 | 基本 PASS，生命周期待修 | `PluginRuntime.cs:748–784` 采用 ALC 弱引用；`P2_053_UnloadDiagnosticsTests.cs:19–87` 含正常回收与故意保持引用测试 |

这里的 PASS 是对应机制或测试覆盖的局部判断，不是整个 S3 放行。

另须保留一个恢复能力边界：`PluginRuntime.cs:808–822` 的迟到回调清理任务若未能在转换超时内取得槽所有权，会记录 `cleanup-blocked` 后直接返回。该实例仍被保留、未错误放行，因此不是本轮独立的安全放行漏洞；但建议在生命周期修复时增加可重试或可显式接管的清理机制，防止永久卡在 CleanupPending。

### S3 与 S4/S5、生产的区分

`RevalidatePageHoldAsync` 已在真实挂载前再次复核 State，但它没有建立设计 §6.5.6 的完整导航准入线性化。State 可以在最终复核后、异步挂载完成前变化。S3 局部复核可验收；完整会话/授权/停用门竞争仍按任务表归 S4 P2-063，不能把局部 PASS 宣称为完整 RouteGate 安全证明。

已实读的 `HostBootstrapper.cs:43–57` 只支持显式附着 Runtime，正式 `Program.cs` 没有自动注入测试 PKI。`S3-R1-EXECUTION-EVIDENCE.md:132–136` 归档的 Release 发布扫描显示测试材料命中零；这是归档执行证据，我没有本轮重新扫描发布二进制。Updater 当前提供 S1/S2 加载材料适配，没有在实读范围发现 S5 Trial/T10 编排。

同用户恶意替换目录的完整操作系统级隔离、生产 ACL/PKI/断电以及 ALC 非沙箱问题，仍分别属于生产前限制或既有设计边界，不扩大为本轮 S3 新阻断；但不能以这些边界豁免 R2-01～04 的确定性生命周期缺陷。

## 五、R1 运行证据与 FG-2 补验条件

已实读 `S3-R1-EXECUTION-EVIDENCE.md:105–166`，报告记录：

| 项目 | 修复后归档结果 |
| --- | --- |
| S3 Debug / Release | 各 56/56 |
| R1 定向 | 13/13 |
| S0 baseline / Unit | Debug、Release 各 23/23、64/64 |
| S1 Packaging | Debug 182/182 |
| Windows smoke | 100 checks，83 required 全通过 |
| 正向门禁 | G1–G5/DG-1 PASS |
| 主门禁负例 | 5/5 拒绝 |
| S2 96 项与六切点 | 本轮未重跑 |
| S1 49 向量 | 本轮未重跑 |
| 其余 14 个门禁负例 | 本轮未重跑 |
| Debug/Release 原 408 全套、`-Full` | 本轮未重跑 |
| Release TestBuild | 本轮未显式重建 |

这份证据对未重跑项目的标注是准确的；不得将旧 408/408 重新描述为 R1 修复后全套结果。

建议 dsh-baton 的验收顺序： 先修 R2-01～04，并新增四类确定性失败断言；再在同一最终源码快照下重跑 S3 Debug/Release、真实 Windows 标签与卸载证据。之后进行一次统一工程验收：S0、S1、S2 96 项及六切点、49 向量、完整 19 项门禁负例、Host 发布隔离与 83 项必需 smoke。Release 必须显式构建并验证正确配置的 State TestBuild/TestDriver。可以使用逐项目方式，不强制要求单条 solution 命令；TRX、产物哈希和源码指纹须可互相对应。

S2、向量和门禁旧证据仍能证明各自原阶段曾通过，但不能替代新的同一源码快照最终集成记录。

## 六、最终裁定

| 交付项 | 裁定 |
| --- | --- |
| P2-050 Runtime ALC/生命周期 | CHANGES REQUIRED |
| P2-051 Host 标签集成 | CHANGES REQUIRED |
| P2-052 草稿与关闭 | CHANGES REQUIRED（打开失败回滚缺口） |
| P2-053 诊断与卸载观察 | CHANGES REQUIRED（自动停用与 Runtime Dispose 缺口） |
| S3 R2 源码复审 | CHANGES REQUIRED |
| FG-2 | BLOCKED |

FG-2 目前有两层阻断：第一层是 R2-01～04 必须修复；第二层是修复后尚需补齐最终工程证据。 即使现在补跑全部测试，也不能代替修复；即使修复代码完成，也不能直接授予 FG-2。

本轮未执行测试、未修改源码或 Git 工作树。所有缺陷判断均来自本轮成功实读的指定连接器源码；测试通过数量来自归档报告，不冒充本轮实际执行结果。不授予插件 ABI、State/包格式冻结或生产批准。
