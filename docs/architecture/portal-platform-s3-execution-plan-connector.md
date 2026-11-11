<!-- 2026-11-11：以下是网页 ChatGPT 使用门户连接器实读后的回复，从可见页面归档。会话：https://chatgpt.com/c/6af2d8ab-7dec-83ea-8dfe-a63a235fef5f -->

# HIS.Portal｜S3 Runtime 与标签页最终实施计划（连接器实读版）

## 一、本轮连接器验收结果

连接成功，源码实读成功。可以据此派发非生产 S3 实施任务。

本轮实际调用了所选「Codex with ChatGPT · 门户程序」的 `workspace_info`、`list_directory`、`read_file`、`search_workspace` 和 `git_status`。

| 核对项 | 实际结果 |
| --- | --- |
| workspaceId | `ff48f460d884` |
| workspaceName | `his-vue-nestjs` |
| HIS.Portal 路径 | `AvaClient/HIS.Portal` |
| 仓库目录列举 | 成功，149 项 |
| 父工作区 Git | `isRepo=false` |
| 子仓库 HEAD | 未能由连接器 Git 接口独立确认 |
| 实施方式 | 只读规划，未构建、测试或修改文件 |

预期的 `2d3b873` HEAD 和 `19e9a37` S1/S2 代码基线仍应作为 dsh-baton 的 Git 核对项，不能从父工作区 `git.isRepo=false` 推断子仓库干净或没有未跟踪文件。

### 已实读的关键文件与结果

以下路径均相对 `AvaClient/HIS.Portal/`。

| 文件 | 本轮实读行号 | 结论 |
| --- | --- | --- |
| `docs/verification/S1-S2-R1-INTEGRATION-EVIDENCE.md` | 1–110（共 299 行） | 修复后的统一集成证据存在 |
| `docs/verification/S1-S2-CHATGPT-REVIEW-R2.md` | 1–110（共 287 行） | S1/S2 非生产源码 PASS，保留 TOCTOU 风险 |
| `docs/architecture/portal-platform-implementation-design.md` | 521–579、1247–1475 | S3 任务、ALC、标签及阶段边界明确 |
| `src/HIS.Portal.Runtime/HIS.Portal.Runtime.csproj` | 1–23 | `net10.0`；仅引用 SDK、SDK.Packaging、State |
| `src/HIS.Portal.Runtime/RuntimeLayer.cs` | 1–10 | 仍为 S0 骨架，尚无插件加载实现 |
| `HIS.Portal.slnx` | 1–59 | 已纳入平台及 S1/S2 测试项目，未纳入 S3 测试/fixture |
| `src/HIS.Portal.SDK/Plugins/PluginContracts.cs` | 1–89 | 已有 `IPlugin`、`IPluginContext`、`IPluginPageFactory` |
| `src/HIS.Portal.SDK/Plugins/IPluginPage.cs` | 1–44 | 已有编辑状态、保存、放弃及释放契约 |
| `src/HIS.Portal.SDK/Routing/PageKey.cs` | 1–66 | 版本不参与标签身份，InstanceKey 不区分大小写 |
| `src/HIS.Portal.UI.Avalonia/IAvaloniaPluginPageFactory.cs` | 1–35 | `CreateView` 返回未挂载 Control |
| `src/HIS.Portal.Host/Navigation/IHostPage.cs` | 1–54 | 已有 Save/Discard/Cancel 关闭决策 |
| `src/HIS.Portal.Host/Navigation/HostPageHost.cs` | 1–73 | 已有真实 Control 挂载、切换及移除入口 |

设计 §5.2 第 559–562 行与上一稿一致：

P2-050Runtime ALC/生命周期P2-051Host 标签集成P2-052草稿与关闭P2-053（诊断与卸载观察）依赖 P2-050，可与后续标签工作并行

P2-050 的正式前置依赖是 P2-022、P2-033、P2-043、P2-044。设计 §5.1 第 525–529 行确认：S3 负责真实签名中性插件进入标签；S4 才完成正式会话、权限、租约及 RouteGate；S5 才完成 Trial/Updater。

本次最重要的变化不是任务依赖，而是从“连接器故障下的条件性规划”转为已经核实 Runtime 仍为空骨架、共享 SDK 和 S0 标签能力确实可复用。

### 补充实读：现有 Host、验证端口与验收状态

本轮还确认了以下直接可复用的入口：

| 文件 | 实读行号 | 实施价值 |
| --- | --- | --- |
| `Host/Navigation/HostTabManager.cs` | 68–103、145–232、238–263 | 查找、PageKey 去重、关闭决策、释放全部页面 |
| `Host/Navigation/HostExitCoordinator.cs` | 16–109 | 先收集草稿决策，再保存/放弃；取消退出保留页面 |
| `Host/Shell/HostShellWindow.axaml.cs` | 166–235、354–437 | 平台页面打开、页面事件挂载/移除、窗口关闭 |
| `Host/Bootstrap/HostBootstrapper.cs` | 1–48 | 现有组合根；尚未装配 Runtime |
| `Host/Bootstrap/HostOptions.cs` | 12–36、63–124 | `--no-plugins`、`--safe-mode`、`--self-test` 已存在 |
| `State/StateStore.cs` | 295–320、413–541 | `ReadAuthoritativeState` 具备索引、墓碑、双 fence、快照与 journal 证明 |
| `Packaging/PackageVerifier.cs` | 60–70、443–462 | `VerifyForImportAsync` 返回完整验证结果与 VerifiedPackage |
| `Packaging/Contracts/PackageContracts.cs` | 145–181、190–240 | 验证目的、只读包字节、文件路径/长度/SHA-256 |
| `Updater/HIS.Portal.Updater.csproj` | 1–24 | 现有 Updater→Packaging 引用，可作为装配桥接 |
| `tools/gates/run-gates.ps1` | 1–51 | G1–G5/DG-1 正向入口 |

有一处真实接口差异必须在 S3 开工时解决： 设计 `§3.1:257` 将 `IPackageVerifier` 描述为 SDK.Packaging 端口，但实际接口在 `src/HIS.Portal.Packaging/Contracts/PackageContracts.cs:154–168`，且引用 Packaging 自有类型。不能直接让 Runtime 引用该接口，否则违反设计中的 Runtime 依赖方向。

最新统一集成证据 `S1-S2-R1-INTEGRATION-EVIDENCE.md:124–215,231–255` 进一步确认：修复后 Debug/Release 各 365/365、49/49 向量、六切点、83 项必需 smoke 和 19 项负向门禁均 PASS。此前 R2 文档中的“待补统一 smoke/门禁”已被这份后续集成证据补齐。仍存在 Release solution-only 误用 Debug TestBuild 的已归档问题，最终 Release 验收采用显式 Release TestBuild。

## 二、可直接派发给 dsh-baton 的实施计划

### P2-050｜Runtime ALC 与生命周期

责任人：Runtime 主线。所有权：`src/HIS.Portal.Runtime/**`。

先完成一个最小端到端：独立编译的中性 V1 插件，经测试 PKI 的官方 NuGet Author 签名、S1 验证、真实 State CAS 提交，然后由 Runtime 创建一个可回收 ALC 并调用 `IPlugin.InitializeAsync`、`StartAsync`。

Runtime 保持 `SDK + SDK.Packaging + State + BCL`，不引用 Packaging、Host 或 Avalonia。

具体接口建议为拟新增内部端口 `IVerifiedLoadMaterialProvider`，向 Runtime 返回不可变的包身份、验证摘要和受控程序集字节。由 Host 组合根注入；具体 S1 实现优先通过现有 Host→Updater→Packaging 引用路径提供只读验证适配，不提前开发 S5 下载、Trial 或更新编排。共享 DTO 若需加入 SDK.Packaging，由 dsh-baton 单独串行批准；禁止将 `VerifiedPackage` 类型直接泄漏至 Runtime。

可信加载顺序必须固定：

1. State `ReadAuthoritativeState`：必须已有已提交版本，双 fence、墓碑、代际、事务与包哈希一致；异常一律拒载。
2. 用当前信任材料重新调用 S1 完整验证，包括签名、链、SPKI、撤销、时间、Manifest、依赖、策略。对已提交保留版本明确指定复验目的，不允许绕过吊销。
3. 比较 `PackageIdentity`、已提交 manifestHash、版本与 State 快照；再对实际版本目录执行精确清单复核，禁止多余 DLL、缺失文件和重解析点。
4. 入口与私有托管依赖从复核时取得的同一份受控字节通过 `LoadFromStream` 加载；不能先验 A 文件，再按路径加载可能被换成的 B 文件。
5. `AssemblyDependencyResolver` 仅用于确定候选依赖身份与位置，所有解析结果必须落在已验清单；私有依赖缺失须抛错，不允许回退 Host 同名 DLL。
6. 共享 SDK、UI.Avalonia、Avalonia 框架程序集保持 Default ALC 单一类型身份；每插件版本独立 collectible ALC，同版本不可重复启动实例。

对于暂未实现安全绑定的插件私有原生依赖，S3 明确 fail closed。框架自身已有的共享原生运行库可继续按宿主框架加载方式使用。这里不制定生产原生 DLL 政策。

失败停点： 签名失效、State 不一致、目录修改、依赖解析到未验目录、共享类型冲突、加载期间字节被替换，任一出现均不得产生可用插件实例。

### P2-051｜Host 真实标签集成

责任人：Host 标签流。所有权：经确认的 Host 插件适配文件及对应测试。依赖 P2-050。

新增 `PluginHostPageAdapter`（拟建），把 SDK `IPluginPage` 适配为现有 `IHostPage`：转发 PageKey、编辑状态、保存、放弃、激活、释放，并把 `EditStateChanged` 转为 Host `StateChanged`。关闭后必须解除事件订阅。

通过 `IAvaloniaPluginPageFactory.CreateView()` 创建真实 Control，先检查 `AvaloniaPageView.IsUnmounted()`，拒绝 Window、TopLevel 和已挂载 Control。

直接复用 `HostTabManager.OpenAsync`、`HostPageHost.Add/Remove` 和 `HostShellWindow` 页面事件，不重建标签系统。相同 PageKey（版本不参与 Key）必须激活已有页；若重复请求已创建了临时页面，需释放临时实例，不能留下第二个 Control。

关键负例：`CreatePage`、`CreateView` 或挂载失败时，清理已创建的页面、视图及事件订阅；不得残留孤儿标签。

生产 Host 保留 S0 平台页面、原导航布局和 `--no-plugins`。 正常模式不能暗中加载测试插件。

### P2-052｜草稿、关闭与释放

责任人：Host 页面生命周期流。依赖 P2-051。

复用 `HostTabManager.TryCloseAsync` 和 `HostExitCoordinator`，不要创建第二套保存策略。

必须真实验证 `Clean → Dirty → Saving → SaveFailed`、保存重试、显式放弃、取消关闭、取消退出。保存失败或取消时，页面、输入内容、Control、事件订阅及其 ALC 持有关系均保持；只有确认关闭才先移除视图，再 `ReleaseAsync`，最后释放插件页面引用。

`HostPageHost.Remove` 已在第 40–50 行移除 Control。新增适配时应证明插件事件和宿主其他引用也已解除，不能仅以视觉上标签消失作为通过。

S3 可实现页面持有计数和加载期间的最小生命周期保护，供 FG-2 的租约/页面测试使用；S4 才实施完整 `PluginOperationLease`、会话权限、RouteGate 和导航准入线性化协议，不提前宣称已满足 P2-063。

### P2-053｜诊断与卸载观察

责任人：Runtime 诊断流。依赖 P2-050，可与 051/052 并行。

记录插件 ID、版本、ALC 标识、实例状态、页面引用数、事件订阅数、卸载请求及弱引用存活状态。最后一个页面释放后执行 Stop/Unload，有限次 GC 观察仍存活则报告 `UnloadPending`，记录可能残留的页面、回调、任务或原生句柄；不得覆盖版本文件、强制认定已卸载或清空诊断。

## 三、测试实施顺序及文件所有权

| 顺序 | 工作与交付 | 文件所有权 |
| --- | --- | --- |
| S3-0 | 确认 HEAD、未跟踪文件、窄 S1 适配端口与构建图 | dsh-baton 公共契约/项目 |
| S3-1 | V1/V2 中性 fixture 编译、打包、测试签名 | `tests/fixtures/HIS.Portal.Fixtures.Neutral.V1/V2/**` |
| S3-2 | P2-050 单插件可信加载成功 | `src/HIS.Portal.Runtime/**` |
| S3-3 | V1/V2 私有依赖隔离、共享身份、坏包与 TOCTOU 负例 | 拟建 `tests/HIS.Portal.Tests.Runtime/**` |
| S3-4 | P2-051 真实 Windows Avalonia 标签 | Host 插件适配层及桌面测试 |
| S3-5 | P2-052 草稿/关闭及 P2-053 卸载观察 | Host 生命周期、Runtime 诊断分别独占 |
| S3-6 | 串行集成、全量回归、FG-2 证据 | dsh-baton 独占 `.slnx`、公共脚本及验收报告 |

先做 V1 最小真实链路，再做 V2、故障与并发负例。 不允许各流同时编辑 SDK.Packaging、`HIS.Portal.slnx` 或公共门禁。

新增 fixture 路径采用设计 §3.1 第 238 行的 `tests/fixtures/...Neutral.V1/V2`。现有 PackageTool 支持 `gen-pki`、`pack`、`sign`、`verify`、`import`、`vectors`（`tools/HIS.Portal.PackageTool/Program.cs:48–62`）；如需多 DLL 载荷，只扩展测试打包工具，不放宽生产验证器。

## 四、Windows 实验与回归命令

当前连接器不提供主机实时磁盘容量，因此不能把旧记录的 E: 2.20 GiB、F: 2.77 GiB 当成当前剩余空间。dsh-baton 执行前应先运行：

```powershell
Get-PSDrive -PSProvider FileSystem |
    Select-Object Name, Free, Used

Get-CimInstance Win32_LogicalDisk |
    Select-Object DeviceID, FileSystem, FreeSpace
```

选定仓库外空间充足的本地 NTFS 卷；同一轮 State、staging、versions 保持同卷，Debug/Release 使用统一 ArtifactsPath 的不同配置目录，不复制整个 NuGet 缓存或覆盖旧证据。容量不足直接停在环境准备，不清理既有历史实验。

拟新增 `tests/HIS.Portal.Tests.Runtime/run-s3-verification.ps1`，负责独立 fixture、官方签名、测试 State seed、真实 Avalonia 窗口、负例与弱引用 JSON；测试入口应明确 `-Root`、`-LabRoot`、`-Configuration`，运行目录唯一。

统一集成时使用以下命令模板，实际 `$root`、`$lab`、NuGet fallback 由执行者核对：

```powershell
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'

& $dotnet restore "$root/HIS.Portal.slnx" --disable-parallel `
  -p:Platform=x64 -p:ArtifactsPath="$lab/artifacts"

& $dotnet build "$root/HIS.Portal.slnx" -c Debug --no-restore `
  -p:Platform=x64 -p:ArtifactsPath="$lab/artifacts" -m:1

& $dotnet test "$root/HIS.Portal.slnx" -c Debug --no-build --no-restore `
  -p:Platform=x64 -p:ArtifactsPath="$lab/artifacts" -m:1

& $dotnet build "$root/HIS.Portal.slnx" -c Release --no-restore `
  -p:Platform=x64 -p:ArtifactsPath="$lab/artifacts" -m:1

# 已知 Release TestBuild 问题：显式构建正确配置
& $dotnet build "$root/tests/HIS.Portal.Tests.State/HIS.Portal.Tests.State.csproj" `
  -c Release --no-restore -p:Platform=x64 `
  -p:ArtifactsPath="$lab/artifacts" -m:1

& $dotnet test "$root/HIS.Portal.slnx" -c Release --no-build --no-restore `
  -p:Platform=x64 -p:ArtifactsPath="$lab/artifacts" -m:1
```

独立复跑 S1 49 向量、S2 六真实进程切点及 S0 87 项；S3 增量测试单列计数，不再以“365 项”充当新增 S3 的全量总数。

Windows smoke 要包含真实插件 Control 挂载、相同 PageKey 只产生一个标签、脏页保存失败/取消、关闭后弱引用释放、`UnloadPending`、两版私有依赖以及故意篡改入口/依赖后的拒载。另以正式发布 Host 执行 `--no-plugins --self-test`，保持原有 83 项必需 smoke 全通过，并扫描生产发布目录没有 fixture、测试根、私钥、TestBuild、PackageTool 或业务程序集。

G1–G5/DG-1 使用现有 `tools/gates/run-gates.ps1` 及四套负向脚本；G6/G7/G8 在 S3 提供可执行场景测试，完整 G6–G16 自动门禁仍归 P2-091。

## 五、FG-2 验收和最终停点

| 门槛 | 本次派发的判据 |
| --- | --- |
| S3 工程 PASS | 独立签名 fixture、State 权威证明、当前 S1 复验、真实加载字节绑定、ALC、真实标签、草稿保护、卸载诊断全部通过 |
| FG-2 审查 | 上述 S3 证据 + S2 P2-043/044 恢复通过 + PageKey、最小持有/租约、页面状态和外部独立编译 fixture 证据 |
| FG-3 / FG-4 | 仍需 D-CONF-01/02/03；本次不冻结 State 或包/信任格式 |
| S4 / S5 | 完整会话/权限/停用门、RouteGate、Trial、Updater、T10/T10a/T10b/T12 均不冒充 S3 完成 |
| RG-4 / D10 | 生产信任、ACL、断电、离线政策继续人工审批 |

硬停止条件： 任何已提交目录的篡改仍能进入 ALC、私有 DLL 从 Host 回退、实际加载字节未与 S1 复验绑定、保存失败丢草稿、重复标签或引用未释放却宣称卸载成功，均不得提交 S3 PASS。

最终派发裁定：可以开始 P2-050。 本轮实读证实项目骨架、依赖方向、Host 标签能力和 S1/S2 前置接口均存在；dsh-baton 只需先解决验证适配端口的实际位置差异并确认子仓库 HEAD，即可按任务依赖实施。FG-2 需独立审查，本计划不授予 ABI 冻结、格式冻结或生产批准。
