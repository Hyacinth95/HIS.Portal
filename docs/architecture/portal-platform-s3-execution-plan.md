# S3 Runtime 与标签页实施计划归档

[ChatGPT 原会话](https://chatgpt.com/c/6af2d8ab-7dec-83ea-8dfe-a63a235fef5f)

2026-11-11。以下是 ChatGPT 按 Codex 本地核对材料修订的网页可见回复。

```text
HIS.Portal｜S3 Runtime 与标签页核验版实施计划

结论：可启动非生产 S3 工程实施，不必等待连接器恢复。 按设计执行 P2-050 → P2-051 → P2-052；P2-053 依赖 P2-050，可与标签集成并行。S3 的关键验收是：真实签名中性插件，经权威 State 确认和 S1 当前复验后，安全绑定实际加载字节，最终进入 S0 统一标签。

本轮来源说明： 按要求仅重试一次：

read_file(AvaClient/HIS.Portal/src/HIS.Portal.Runtime/HIS.Portal.Runtime.csproj, 1–28)

原始错误：`The tool failed internally.`

以下仓库状态、API、行号和测试结果均来自用户提供的 Codex 本地实读材料，不是本轮连接器读取结果。本文仅制定计划，未构建、测试或修改文件。

一、基线和前置条件

当前 HEAD 据本地核对为 2d3b87398887d14d20ee8d460d4c888c28922aa3；`19e9a37` 是 S1/S2 代码基线，后续两次提交仅归档实验与验收材料。无 tracked 工作树修改；全部未跟踪材料保留，不清理、不 stash、不 reset。

设计 §5.2 第 559–562 行确定：

任务	正式内容	依赖
P2-050	Runtime ALC/生命周期	P2-022/033/043/044
P2-051	Host 标签集成	P2-050
P2-052	草稿和关闭	P2-051
P2-053	诊断与卸载观察	P2-050

S1/S2 最终归档为 Debug、Release 各 365 测试，49 个包向量、六个进程故障切点、83 项必需 Windows smoke 和 19 项门禁负例。它们是 S3 前置证据，新增代码后仍须回归。

二、P2-050｜优先完成最小可信加载链

所有权： src/HIS.Portal.Runtime/**。

现有 Runtime 仅 RuntimeLayer.cs 与 net10.0 项目，已引用 SDK、SDK.Packaging、State。按设计 §229–238、1249–1262，继续保持 Runtime 纯 BCL，不得新增 Runtime→Packaging/Host/Avalonia 引用。

最小链路：

独立编译 tests/fixtures/HIS.Portal.Fixtures.Neutral.V1/V2，利用现有 PackageTool 生成测试证书签名 .nupkg。
在隔离 lab 中经真实 State CAS、全局锁及双 fence 提交合法测试状态，不模拟生产 Trial 已通过。
Runtime 调用 StateStore.ReadAuthoritativeState(PluginId)（本地核对 StateStore.cs:295），证明索引、墓碑、版本、generation/revision、双 fence 与快照一致。
Host 注入最窄的 S1 复验端口；适配器调用 PackageVerifier.VerifyForImportAsync（本地核对 PackageVerifier.cs:68），核对当前签名、SPKI、撤销、时间、策略及 Manifest 与 State 的身份和哈希。
对实际已提交目录重新核验文件全集。加载入口 DLL 和私有托管依赖时，使用同一份已核验并受控持有的字节，不能“先验磁盘 A、随后按可变路径加载 B”。

建议由集成者定义内部加载授权结果，包含 packageHash、ManifestHash、版本、generation/revision、签名者、验证时刻及已验文件内容。不把 Imported=true 当作授权；无信任配置默认拒绝。

每插件版本一个 collectible ALC。`AssemblyDependencyResolver` 仅可提供已验目录的候选解析位置；SDK/UI/Avalonia 共享程序集保持 Default ALC 类型身份，私有依赖缺失立即失败，禁止向 Host 目录回退。S3 可仅支持托管 fixture；不能安全绑定的原生依赖明确拒载，不提前制定生产原生策略。ALC 不是安全沙箱。

停点： 快照与包不匹配、目录被篡改、加载前或加载中对象被替换、私有依赖回退，任一出现即不得创建插件实例。

三、P2-051/052｜真实 Avalonia 标签与草稿

P2-051 所有权： Host 的 Runtime 装配适配层及对应测试；不得重写 S0 标签管理器。

SDK 已有 IPlugin、`IPluginContext`、`IPluginPageFactory`；UI.Avalonia 的 IAvaloniaPluginPageFactory.CreateView(IPluginPage) 返回未挂载 Control。

复用本地核对入口：

Navigation/IHostPage.cs
HostTabManager.cs:68/71/145/238：查找、打开、关闭、全部释放
HostPageHost.cs:22/40：挂载、移除
HostShellWindow.axaml.cs:166/221：平台页面及关闭

实现一个真实 Windows Avalonia 测试宿主，将中性插件 Control 挂入现有标签容器，按 PageKey 去重。不得创建独立业务 Window、替换 S0 壳或让 Host 编译依赖 fixture。

P2-052 在 P2-051 基础上验证保存失败、取消关闭均保留标签及草稿；成功关闭才解除事件、移除 Control、释放页面持有引用。S3 只实现必要的页面持有与关闭生命周期，S4 再完成正式会话、权限、租约和 RouteGate P2-063。

四、P2-053｜诊断与卸载

所有权： Runtime 诊断模块及专项测试；可在 P2-050 稳定后并行。

记录 ALC 实例、插件版本、页面持有数量、卸载请求和剩余引用。最后一个页面释放后调用 Unload()，通过弱引用与受限 GC 观察区分 Unloaded、`UnloadPending`；后者保留诊断，不宣称卸载成功，也不覆盖运行中 DLL。

负例必须包含共享 SDK 类型身份冲突、V1/V2 私有依赖隔离、缺失依赖、坏签名、State fence 领先、已墓碑、入口/依赖篡改、重复 PageKey、关闭取消及残留事件引用。每项断言失败时零新标签、零非授权实例。

五、dsh-baton 派发及集成顺序

先由集成者确认最小验证端口和 PageKey 契约，再按 050 最小端到端 → 051 真标签 → 052 草稿关闭 推进；053 可在 050 后独立实现。Runtime、Host、fixture、诊断测试各自独占文件；SDK 共享接口、`HIS.Portal.slnx` 和公共门禁只由 dsh-baton 串行修改。

先取得一个成功的测试签名插件标签，再扩展负例，避免尚未跑通真实加载就开发完整更新系统。

六、实验环境与验收

本地核对可用空间：C 3.55、D 2.02、E 2.19、F 2.77 GiB。优先复用一个经容量检查的仓库外 NTFS lab，按 Debug/Release 分目录使用，不重复创建完整构建树。State、staging、versions 必须在同一 NTFS 卷；保留历史证据，不清理旧实验目录。

复用现有 S1/S2 测试脚本、`tools/gates/run-gates.ps1` 与负向门禁。拟新增：

tests/HIS.Portal.Tests.Runtime/run-s3-verification.ps1

该入口须运行独立 fixture 编译、签名、真实加载、Windows Avalonia 标签、G6/G7/G8 相关场景与负例。随后串行复跑 S0 87、S1 182/49、S2 96/六切点、83 必需 Windows smoke、正负门禁。

Release 特别停点： 不沿用默认 TestBuild 可能选择 Debug 产物的历史局限；先显式构建 Release TestBuild/TestDriver，再运行同配置测试，必要时作最小集成修正。提交证据包括命令、退出码、TRX、签名向量、窗口操作记录、ALC 弱引用诊断及生产发布包排除清单。

七、阶段裁定

S3 非生产实施：可以开始。 FG-2 仍须 S3 全部通过、S2 恢复证据、独立 fixture，以及 PageKey、页面状态和必要租约测试，经审查后方可讨论插件 ABI 冻结。

FG-3/FG-4 的 D-CONF-01/02/03、RG-4 生产 PKI/ACL/断电和 D10 站点政策保持独立，不扩大为当前 S3 编码阻塞。完整 G6–G16 自动门禁留给 P2-091；S3 当期提供 G6/G7/G8 可执行场景证据。

最终交付： 独立测试签名中性插件可进入现有标签、可信加载字节可追溯、关闭及卸载结果可验证；生产 Host 保留 S0 壳和 --no-plugins，不含测试私钥、fixture 或业务代码。
```
