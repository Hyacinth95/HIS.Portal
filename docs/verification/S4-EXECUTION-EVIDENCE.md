# HIS.Portal S4 执行证据（P2-060 → P2-063）

- 日期：2026-11-12（Asia/Shanghai）
- 工作区：`F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal`
- 基线：`master` / `23fb512c6f69e7bf8a59c3e56d1d18502d28ea59`（S3/FG-2 已验收）；开工时 `git status` 只含既有 S0 文档与 `experiments/plan-1` 未跟踪资料，均已保留
- 环境：Windows 11 10.0.22621 x64；.NET SDK 10.0.403；PowerShell 7；F: 约 34 GiB 可用；构建/测试/TEMP/发布/日志全部在仓外 `F:\HIS.Portal-S4-Lab`，仓库 `artifacts/` 未清理
- 性质：S4 **非生产**工程证据。未接入真实 HIS 身份/数据/PKI/站点签发，未推送、未提交、未操作网页 ChatGPT

## 0. 结论

| 任务 | 状态 | 主要落点 | 结论 |
| --- | --- | --- | --- |
| **P2-060 会话** | 完成 | `Runtime/Sessions/*`、`Host/Plugins/PluginHostPageAdapter`、`Host/Navigation/HostTabManager`、`Host/Shell/HostShellWindow` | 固定 `UnavailableSessionContext` 已替换；无会话默认拒绝页面；过期/锁定/封存/同身份重认证、晚到保存、身份隔离与真实遮罩均有测试 |
| **P2-061 权限/审计** | 完成 | `Runtime/Security/*`、`SDK/Capabilities|Routing` 最小端口 | 四层独立判定、跨插件双条件、强制审计先写后放行、审批 TTL/绑定/单次消费、能力句柄绑定实例与会话均通过 |
| **P2-062 租约/停用门** | 完成 | `Runtime/Leases/*`，Runtime 停用/自动停用共用门 | 单写者操作租约、导航 drain、页面/草稿/保存/工作/资源阻断、释放失败保留诊断、旧代际迟到释放隔离均通过 |
| **P2-063 路由闸门** | 完成（受控 S4 落点，见 §2） | `Runtime/Routing/*`、`Host/Routing/HostNavigationService` | 所有已接入入口同一判定；权威 State 读取 + 失效协议 + 同步提交边界；`RT-005a–h` 关键时序有确定性测试 |
| S1/S2/S3 回归 | 通过 | 仅测试装配改为先建中性会话 | Packaging 182×2、State 96×2、S3 80/80 均新跑 |
| S4 全量 | **Debug 138/138、Release 138/138** | — | 每配置：Runtime 138 + S0 23 + Unit 64 + Packaging 182 + State 96 = **503** |
| 83 必需 Windows smoke | 通过 | 发布版真实窗口 | **100 checks / 83 required / 83 passed / 0 failed**，15 截图 |
| G1–G5、DG-1 | 通过 | `run-gates.ps1` | 全部 exit 0 |
| 19 项既有门禁负例 | 通过（实际 **18** 项脚本样本，见 §8） | 4 个负例脚本 | 全部按预期拒绝 |
| S5 | 未开始 | — | 未写 T10/T10a/T10b/T12，未引用 Updater，未以 S4 屏障冒充跨进程更新 |

## 1. 权威 State 决策与可证明性（P2-063 前置）

### 1.1 现有权威写路径审计

| 写路径 | 位置 | 锁/顺序 | 结论 |
| --- | --- | --- | --- |
| 首次 bootstrap（fence A/B、index、meta） | `StateStore.BootstrapPlugin` | `GlobalCommitGate → store.lock`；已有证据时 fail closed | 一次性初始化，不参与路由读 |
| 权威快照提交 | `StateStore.Commit` | 同一租约；读 active+双 fence+journal → CAS → `active.next` flush → fence 槽 flush → `File.Replace(active.json.bak)` → journal append | **唯一**快照写入口，S2 协议未改 |
| tombstone | `StateStore.TombstonePlugin` | 同一租约 + index sequence CAS | 失败关闭 |
| 恢复 | `RecoveryEngine` 只产出计划，落地仍走 `Commit` CAS | 同 S2 | 无旁路写 |
| 路由/诊断读取 | `StateStore.ReadAuthoritativeState` | 同一租约（短持 `store.lock`），完整校验 index/双 fence/active/journal | 读不会与协作写交错 |

### 1.2 采用的 S4 落点

1. **存储所有权租约**：`StoreAuthorityLease` 以 `FileStream(FileShare.None)` 独占 `<storeRoot>/authority.owner.lock`，进程生命周期持有；拒绝 UNC、非 Fixed 卷、缺失根。拿不到即 `AUTHORITY_UNPROVEN`，**所有**插件路由拒绝；没有“宽松默认”。
2. **权威读取**：`AuthorityStateReader.ReadAsync` 每次经 `StateStore.ReadAuthoritativeState` 短持 S2 的 `GlobalCommitGate + store.lock`，完整校验后才产生 `VerifiedRouteState`；插件调用与 UI 最终提交期间**不持任何 store 锁**。
3. **失效协议**：`Invalidate()` 在读/写前递增失效版本；candidate 携带该版本与最新快照哈希。`RouteCommitBoundary.TryCommit` 是同一 UI 调度器上的短同步、不可重入事务，只做内存比较：失效版本、最新快照、实例 Ready/Published、代际、会话、授权版本，通过后原子挂载；否则 abort 并由调用方在边界外清理。
4. **关闭闸门与会话/权限失效**与提交边界共用同一把锁串行化：GateClose 先赢则提交 abort；提交先赢则页面保留，随后冻结/停用门看到页面而推迟。

### 1.3 为什么“可证明”（限定为协议参与者）

- `FileShare.None` 独占句柄由 **OS 强制**，两个 S4 进程不可能同时持有同一个 `authority.owner.lock`；第二个进程被拒绝，不会“等锁后放行”。
- 所有协作读/写都经过 S2 的同一把跨进程 `store.lock`；读在锁内完成 index/双 fence/active/journal 一致性校验，写在同一锁内完成 CAS+fence+replace+journal。因此**协作进程集合内**不存在读到半提交或旧实例回写的窗口。
- 单实例 Mutex 只用于“第二 Host 不写 store、激活已有窗口”，**不作为**所有权证明；FileSystemWatcher、双读、缓存、UI mutex、文档约定均未用于放行判断。
- S4 没有新的权威 State 写入；若后续增加，只能走 `StateStore.Commit` 的 CAS，并在写前 `Invalidate()`、写后重新读取复验。

### 1.4 不能证明的边界（硬阻断，留 S5/S8）

- 不协作的第三方写入（手工编辑 `active.json`、忽略协议的其他二进制）无法由进程内机制证明被排除；这需要 **S8 的 ACL/服务账户/目录只读**，本设计不声称已解决。
- 真实跨进程更新协调、T10/T10a/T10b/T12 的 CAS 复验、断电验收属于 **S5/S8**；本轮只用 S4 屏障测试，未冒充。
- 因而当前组合明确标记 `non-production`：必须显式注入站点策略与审计槽，且独占所有权成功才创建 `HostSecurityComposition`；否则插件导航全部拒绝。

## 2. 实施内容（关键类型）

### P2-060

- `Runtime/Sessions/RuntimeSession.cs`：`SessionPrincipal`（稳定 SubjectId + 机构/科室/岗位集合 + 已批准 scope + 策略版本；**DisplayName 不参与身份比较**）、`RuntimeSessionSnapshot`、`SessionBinding`、原因码、身份摘要。
- `Runtime/Sessions/RuntimeSessionManager.cs`：`Begin` 新 SessionId/递增 Epoch；`Lock/Unlock`；`Expire` 顺序为“先关闸门 → 更新状态 → `Changed` → `FreezeRequested`（遮罩）”，**不 Release、不改草稿**；同身份重认证新 SessionId/新 Epoch；`Seal` 保留封存主体；`SignOut` 显式放弃；`Evaluate` 处理时钟过期。
- `PluginRuntime`：构造可注入会话管理器，`Session` 改为只读视图；`AcquirePageHoldAsync` 在无 `Authenticated` 会话时抛 `PluginSessionRequiredException`（稳定 reason）；页面 hold 携带实例绑定、会话绑定、主体摘要；能力/导航端口随实例创建并在卸载时处置。
- Host：`PluginHostPageAdapter` 增加会话绑定、保存操作序号、`Saving→SaveFailed` 覆盖、封存/恢复、交互阻断；`HostTabManager` 增加 `SealPagesAsync / RestoreSealedPagesAsync / ReleaseSealedAsync / ReleaseForAbandonAsync / RegisterOpen / ActivateAfterOpenAsync`，激活/关闭/打开均检查 `IsInteractionBlocked`；`HostShellWindow` 增加不透明遮罩（真实 hit-test 覆盖、`SetShellInteractionEnabled(false)`、键盘隧道直接吞掉），并接线会话事件。

### P2-061

- SDK 兼容增量：`SessionState.Locked`；`RouteManifest.AcceptsExternalOpen`（缺省 false，仅在 true 时写入 manifest）；`IPluginContext.Capabilities/Navigation`；`SDK.Capabilities` 与 `SDK.Routing` 最小端口。
- `ManifestSyntax` 对文档化能力名 `navigation.openExternal:<pluginId>` 做唯一白名单例外（后缀仍须是合法插件 id），其余仍要求小写点分；不改 ABI 语义。
- `Runtime/Security/SitePolicy.cs`：显式安装批准/版本区间/降级、路由要求、能力授予、能力用户权限；缺失/过期/序列回退/未验证一律拒绝；无默认数值。
- `Runtime/Security/PluginSecurityService.cs`：四层独立判定；路由要求缺失拒绝；附加约束只收紧；跨插件必须“目标 manifest `acceptsExternalOpen` + 源实例持有 `navigation.openExternal:<target>` 且 manifest 已声明”；允许/拒绝都强制审计，审计失败/超时/未知 → 拒绝且无副作用。
- `Runtime/Security/AuditSink.cs`：JSONL、按日/大小轮转、`prevHash/recordHash` 哈希链；资源不透明化（敏感/原始参数转 SHA-256 摘要），身份只写摘要。
- `Runtime/Security/ApprovalService.cs`：绑定主体摘要/操作/资源/策略版本 + TTL；过期、撤回、绑定篡改、重复消费分别拒绝；消费前审计确认，审计失败回退可重试。
- `Runtime/Security/CapabilityProxy.cs`：`RuntimeCapabilityPort` 绑定 `PluginInstanceBinding`（PluginId/Version/Generation/AlcId/PackageHash）+ 实例权威校验；Dispose 或实例换代后拒绝旧句柄。

### P2-062

- `Runtime/Leases/PluginLeaseService.cs`：每插件单写者 `PluginOperationLease`；导航准入租约与 drain；后台工作租约（取消是请求、计数只在真正结束后减少）；资源租约绑定 Slot/AlcId/Generation，释放失败保留 `LastFailure` 并继续阻断；关闭原因带 owner，只有“唯一 owner + 版本/会话/权限仍有效”才可重开。
- `Runtime/Leases/PluginStopCoordinator.cs`：统一序列 `TryBeginStop → 关新入口 → drain → 占用检查 → CanStop/Stop（Runtime）→ 清理/卸载`；超时/取消/拒绝时恢复 gate 与操作租约，旧实例继续服务。
- `PluginRuntime.AutoStopGate`：自动停用走同一共享门；拒绝则保留实例。
- 保留 `_sync → slot.Gate` 顺序、Transition 所有权、Pending ALC 先登记后移除槽、重复卸载诊断。

### P2-063

- `Runtime/Routing/AuthorityStateReader.cs`：S4 权威读取 + 失效版本 + 最新已验证候选；不透明到插件。
- `Runtime/Routing/PluginInstanceRegistry.cs`：`PluginInstanceRecord`（Version/CommitGeneration/CommitRevision/PackageHash/ProcessId/AlcId/State/ServiceReady/RoutesPublished）；`MarkReady` 只接受权威快照并逐项核对 `committedActiveVersion`、generation、package hash、`serviceReady`、`routePublication=Published`、`disabled=false`、进程内；**测试无法直接把 serviceReady 置 true**。
- `Runtime/Routing/RouteGate.cs`：每次读取权威 State + 实例登记 + 当前会话 + 四层安全 + 关闭闸门，输出 `Allowed/PluginNotInstalled/PluginDisabled/ServiceNotReady/AwaitingSession/InstanceNotRunning/InstanceStarting/RouteNotPublished/GateClosed/GenerationMismatch/RecoveryPending/RouteUnknown/DeniedByPolicy/DeniedByPermission/AuthorityUnproven`。
- `Runtime/Routing/RouteCommitBoundary.cs`：唯一线性化点；同步、无 await、无插件调用、无 I/O；GateClose/会话失效同锁；`CloseAndDrainAsync` 超时只允许唯一 owner 且仍有效时恢复旧版，独立失效保持关闭。
- `Host/Routing/HostNavigationService.cs`：`Menu/Search/TabSelection/PluginRequest/Restore/DeepLink/LegacyBridge` 全部同一 `OpenAsync`；先取准入租约，判定后创建页面/视图，提交边界原子注册，abort 时 finally 清理并释放租约。
- 平台页（`host/*`）不承受插件业务权限，走独立分支；未接入的真实外部通道没有伪造接线。

## 3. 测试先红后绿

| 轮次 | 命令范围 | 总计 | 通过 | 失败 | 说明 |
| --- | --- | --- | --- | --- | --- |
| 基线 | S3 Runtime（改动前） | 80 | 80 | 0 | 确认基线 |
| 红 1（S4 首次） | `P2_060/061/062/063` | 51 | 43 | 8 | 身份封存、锁定交互、晚到保存、disabled 装载、跨插件能力名、阻断原因、卸载状态、审计 id 期望 |
| 绿 1（修复后） | 同上 | 51 | 50 | 1 | 仅跨插件源插件 id 不在安装策略 |
| 绿 2 | 同上 | 51 | 51 | 0 | `s4-run4.trx` |
| 新增权限撤销 | `P2_061_PermissionRevoked` | 1 | 1 | 0 | 重认证撤销 scope 后下一次能力调用拒绝 |
| 最终 Debug | Runtime 非 UI | 135 | 135 | 0 | `s4-final-debug.trx` |
| 最终 Debug | Runtime UI | 3 | 3 | 0 | `s4-final-ui-debug2.trx` |
| 最终 Release | Runtime 非 UI | 135 | 135 | 0 | `s4-final-release.trx` |
| 最终 Release | Runtime UI | 3 | 3 | 0 | `s4-final-ui-release2.trx` |

TRX 位置：`F:\HIS.Portal-S4-Lab\results\s4-final-*\*.trx`、`s4-red1`、`s4-run2/3/4`。

### S4 测试 ID（按类）

- `P2_060_SessionTests`：无会话拒绝、SessionId/Epoch、显示名非身份、过期顺序与草稿保留、锁定阻断、Saving 中断→SaveFailed、取消保存、晚到保存重排、异身份封存/同身份恢复、同 PageKey 草稿隔离、重认证失败保持冻结、主动切换脏页 Cancel/Save 失败不换会话、显式放弃释放。
- `P2_061_SecurityTests`：四层独立负例、策略缺失/过期/回退/未验证、审计失败/超时/未知、能力未申请/未授予/允许、附加约束收紧、拒绝后权限撤销、跨插件双条件、能力句柄过期/已处置、审批过期/篡改/重放/撤回、JSONL 不透明与哈希链。
- `P2_062_LeaseTests`：单写者、页面/脏页/保存中阻断、导航 drain 超时、工作取消不减计数、资源释放失败阻断、旧代际迟到释放隔离、关闭原因 owner、停用协调器成功/持有页面拒绝、自动停用受共享门阻断。
- `P2_063_RouteGateTests`：存储所有权独占/失效、未安装/禁用/未就绪/恢复中/未发布、未知路由、Started 未 Ready、MarkReady 只认权威快照、代际失配、过期/锁定/冻结、关闭闸门、权限拒绝、GateClose 先赢/提交先赢、drain 等待与超时恢复、全部入口同一判定且拒绝无视图。
- `P2_060_063_UiTests`：真实窗口的 gate 打开/去重/拒绝无视图、遮罩 hit-test/键盘/标签激活阻断、封存标签隐藏且保留挂载视图、原身份恢复。

## 4. RT-005 时序与计数

| 场景 | 测试 | 断言 |
| --- | --- | --- |
| RT-005a/b（导航已取租约，提交前 GateClose） | `P2_063_CommitBoundary_GateCloseFirst_AbortsWithoutMounting`、`P2_063_CloseAndDrain_WaitsForAdmission_CleanupReleasesIt` | close 未完成时 drain 不归零；resume 后提交 abort，mount=0 |
| RT-005c（无租约旧句柄跨代） | `P2_063_GenerationMismatch_AfterANewCommittedVersion_IsDenied`、`P2_062_LateReleaseOfAnOldGeneration...` | 旧实例/旧租约不能服务或释放新实例占用 |
| RT-005d（drain 超时） | `P2_063_DrainTimeout_ReopensOnlyForTheSoleOwner...` | 唯一 owner 恢复旧版；独立失效保持关闭 |
| RT-005e（提交先赢，随后失效） | `P2_063_CommitBoundary_CommitFirst_ThenCloseRetainsThePage...` | mounted=1 保留；后续提交 abort |
| RT-005f/g（失效与 gate 串行） | `P2_063_SessionInvalid_DeniesEveryRoute`、`P2_063_ClosedGate_And_SecurityDenial_AreReported` | 失效后无新提交，原因码稳定 |
| RT-005h（创建中持租约） | `P2_063_CloseAndDrain_WaitsForAdmission_CleanupReleasesIt` | 重活期间 drain 不完成，finally 释放后完成 |

计数：RT-005 相关 9 个测试，全部通过；无 `Thread.Sleep` 依赖的“等待固定时间”断言，drain 使用信号量与有界超时。

## 5. 测试与构建命令（实际执行）

通用环境：

```powershell
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
$root   = 'F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal'
$lab    = 'F:\HIS.Portal-S4-Lab'
$ap     = "$lab\artifacts"
$env:TEMP = "$lab\temp"; $env:TMP = $env:TEMP
$env:HIS_PORTAL_S3_ROOT = $root
$env:HIS_PORTAL_S3_FIXTURE_ARTIFACTS = "$lab\fixtures-artifacts"
$env:HIS_PORTAL_S3_LAB = "$lab\s4-final-debug"     # 每次运行使用唯一目录
```

```powershell
# 离线还原（唯一可用路径；网络源会挂起）
& $dotnet restore $root\HIS.Portal.slnx --configfile $root\.tmp\NuGet.local.config -p:ArtifactsPath=$ap

# Debug / Release 构建（Host 构建内含 G1–G4）
& $dotnet build $root\HIS.Portal.slnx -c Debug   --no-restore -p:ArtifactsPath=$ap
& $dotnet build $root\HIS.Portal.slnx -c Release --no-restore -p:ArtifactsPath=$ap

# Runtime（S3+S4）非 UI；UI 因 Avalonia 单进程单生命周期必须单独进程执行
& $dotnet test $root\tests\HIS.Portal.Tests.Runtime\... -c Debug --no-build --no-restore `
  -p:ArtifactsPath=$ap --filter "FullyQualifiedName!~P2_060_063_UiTests"
& $dotnet test $root\tests\HIS.Portal.Tests.Runtime\... -c Debug --no-build --no-restore `
  -p:ArtifactsPath=$ap --filter "FullyQualifiedName~P2_060_063_UiTests"

# S0 / Unit / Packaging（含 49 向量）/ State（含 6 切点）
& $dotnet test $root\tests\HIS.Portal.Tests\...          -c Debug --no-build --no-restore -p:ArtifactsPath=$ap
& $dotnet test $root\tests\HIS.Portal.Tests.Unit\...     -c Debug --no-build --no-restore -p:ArtifactsPath=$ap
& $dotnet test $root\tests\HIS.Portal.Tests.Packaging\... -c Debug --no-build --no-restore -p:ArtifactsPath=$ap
& $dotnet test $root\tests\HIS.Portal.Tests.State\...    -c Debug --no-build --no-restore -p:ArtifactsPath=$ap
```

发布与 smoke：

```powershell
& $dotnet restore $root\src\HIS.Portal.Host\HIS.Portal.Host.csproj --configfile $root\.tmp\NuGet.local.config -r win-x64 -p:ArtifactsPath=$ap
& $dotnet publish $root\src\HIS.Portal.Host\HIS.Portal.Host.csproj -c Release -r win-x64 --no-restore -p:ArtifactsPath=$ap -o "$lab\publish\host"
# -> G1..G5 PASS；61 个文件

& "$lab\publish\host\HIS.Portal.Host.exe" --no-plugins `
  --store-root "$lab\smoke-debug2\store" --diagnostics-dir "$lab\smoke-debug2\diag" `
  --self-test "$lab\smoke-debug2\self-test.json"
# exit 0；100 checks / 83 required / 83 passed / 0 failed；15 截图
```

门禁：

```powershell
pwsh -File $root\tools\gates\run-gates.ps1 -Root $root -LabRoot $lab -Publish "$lab\publish\host"
# G1..G5、DG-1 全部 exit 0

pwsh -File $root\tools\gates\test-gates-negative.ps1  ... # 5/5 拒绝
pwsh -File $root\tools\gates\test-g1-assets.ps1       ... # 5/5 拒绝
pwsh -File $root\tools\gates\test-metadata-gates.ps1  ... # 6/6 拒绝
pwsh -File $root\tools\gates\test-build-enforcement.ps1 ... # 2/2 拒绝
```

## 6. 结果矩阵

| 项目 | 配置 | 命令 | 退出码 | 结果 / TRX |
| --- | --- | --- | --- | --- |
| Runtime 非 UI | Debug | `dotnet test ... --filter !~P2_060_063_UiTests` | 0 | **135/135** `results\s4-final-debug2\s4-final-debug.trx` |
| Runtime UI | Debug | `--filter ~P2_060_063_UiTests` | 0 | **3/3** `results\s4-final-ui-debug2\...trx` |
| Runtime 非 UI | Release | 同上 | 0 | **135/135** `results\s4-final-release2\...trx` |
| Runtime UI | Release | 同上 | 0 | **3/3** `results\s4-final-ui-release2\...trx` |
| S0 baseline | Debug / Release | `Tests` | 0 / 0 | 23/23、23/23 |
| Unit | Debug / Release | `Tests.Unit` | 0 / 0 | 64/64、64/64 |
| S1 Packaging（含 49 向量） | Debug / Release | `Tests.Packaging` | 0 / 0 | 182/182、182/182（**本轮新跑，非复用**） |
| S2 State（含 6 切点） | Debug / Release | `Tests.State` | 0 / 0 | 96/96、96/96（**本轮新跑**） |
| 合计/配置 | — | — | 0 | **503/503** |
| S4 定向（含 UI） | Debug | `P2_060..063` | 0 | 58/58 |
| 发布 | Release win-x64 | `dotnet publish` | 0 | 61 文件；G1–G5 PASS |
| 发布隔离 | — | `verify-host-publish.ps1` + G5 | 0 | G5 PASS；测试/私钥/命名命中 0 |
| 83 必需 smoke | Release 发布 | `--no-plugins --self-test` | 0 | 100 checks / 83 required / 83 passed |
| 正门禁 | — | `run-gates.ps1` | 0 | G1–G5、DG-1 全 0 |
| 负例门禁 | — | 4 个脚本 | 0 | **18/18 拒绝**：主 5 + G1 5 + metadata 6 + build 2 |

> 负例数量说明：S3 记录为“主 5 + G1 6 + metadata 6 + build 2 = 19”；本轮实际执行脚本中 G1 资产负例为 **5** 个样本（`duplicate-assets`、`stale-project-path`、`transitive-forbidden-package`、`gate-edge-non-host`、`gate-edge-bad-metadata`），故按实际记为 **18**，未夸大为 19。

## 7. Windows / Avalonia 真实证据

| 证据 | 路径 | SHA-256 |
| --- | --- | --- |
| 会话冻结遮罩（标签保留、内容不可达） | `F:\HIS.Portal-S4-Lab\s4-final-debug\evidence\p2-060-session-mask.png` | `842d4b5b…58ded7` |
| 异身份封存后（标签 0、无内容入口） | `F:\HIS.Portal-S4-Lab\s4-final-debug\evidence\p2-060-sealed-other-identity.png` | `61b4e377…42b089` |
| S3 插件标签基线 | `F:\HIS.Portal-S4-Lab\s4-final-debug\evidence\p2-051-plugin-tab.png` | `8b2bbd28…65f1c` |
| JSONL 审计样本（敏感参数→不透明摘要，含 prevHash/recordHash） | `F:\HIS.Portal-S4-Lab\evidence-s4\audit-sample.jsonl` | `e548ff80…c887ea0` |

- 遮罩验证不是“看截图”：`InputHitTest` 命中 `SessionMask` 及其后代；真实 `KeyDownEvent`（Ctrl+W）经隧道被吞掉且标签数不变；`BusinessTabs/PageHost/NavHost` 均 `IsEnabled=false`；同一 PageKey 的 TabSelection 入口被拒绝。
- 封存验证：异身份标签数 0、可见视图 0，但挂载视图计数仍为 1（草稿/控件未重建）；原身份重新登录后标签与视图恢复。
- **未做**：物理鼠标轨迹、真实点击穿透、断电、生产 PKI/ACL。

## 8. 源码指纹

- 送审文件 **50** 个（S4 新增 28 + 修改 22，含 S3 测试装配最小改动），按仓库相对路径排序，`SHA256␠␠path` 以 LF 连接。
- **清单 SHA-256**：`EE5A79E99D8F14128DFFC2287CA68D769141BF52429B9334F8F54C7BDC06FFBA`
- 清单文件：`docs/verification/S4-SOURCE-MANIFEST.sha256`
- 关键文件：

| 文件 | SHA-256 |
| --- | --- |
| `src/HIS.Portal.Runtime/Lifecycle/PluginRuntime.cs` | `7b60be8d…13dc8` |
| `src/HIS.Portal.Runtime/Sessions/RuntimeSessionManager.cs` | `40eb0099…6bc8a` |
| `src/HIS.Portal.Runtime/Security/PluginSecurityService.cs` | `a5cd960a…e4eb` |
| `src/HIS.Portal.Runtime/Leases/PluginLeaseService.cs` | `2bcaca21…8936` |
| `src/HIS.Portal.Runtime/Routing/RouteGate.cs` | `b63b6541…8ee1` |
| `src/HIS.Portal.Runtime/Routing/AuthorityStateReader.cs` | `d9b6a041…c381` |
| `src/HIS.Portal.Runtime/Routing/RouteCommitBoundary.cs` | `69308231…2497` |
| `src/HIS.Portal.Host/Shell/HostShellWindow.axaml.cs` | `f30b0b59…20e2` |
| `tests/HIS.Portal.Tests.Runtime/S4Harness.cs` | `6465ee6b…6a1d` |

## 9. 复用/未跑与剩余阻断

**本轮新跑，无复用**：S4 全部、S3 全部、S1 Packaging（含 49 向量）、S2 State（含六切点）、S0/Unit、publish、smoke、正负门禁。

**未跑**：`run-s3-verification.ps1 -Full` 单脚本（逐项目等价命令已执行）；S5 更新/Trial；实际 T10/T10a/T10b/T12；生产 SSO/站点签发/PKI/ACL/离线策略/断电；格式与 ABI 冻结。

**剩余阻断（不宣称生产通过）**：

1. **不协作写入者**无法由 S4 进程内机制证明排除；需要 S8 ACL/服务账户/目录只读。当前 `HostSecurityComposition` 只证明“协议参与者 + OS 独占所有权”，并在拿不到所有权时拒绝放行。
2. **真实跨进程更新协调**（T10/T10a/T10b/T12、Updater/CAS 复验）属 S5；S4 的屏障测试不冒充。
3. **站点策略签名**未实现：`FileSitePolicySource` 无 verifier 即 `Unverified` 拒绝；S4 演示使用显式 `NeutralSitePolicySource`（标记 `NonProductionNeutral`），Host 命令行没有宽松默认。
4. `ManifestSyntax` 为文档化能力名 `navigation.openExternal:<pluginId>` 增加唯一大小写例外，需在 ABI/格式冻结时正式登记。
5. 主动切换用户的完整 UI 决策流（脏页 Save/Discard/Cancel 对话框）在 `HostTabManager/ReleaseForAbandonAsync` 与 `PluginStopCoordinator` 层已具备；未新增专用切换对话框，真实切换由测试直接调用会话/页面 API。
6. S3 测试装配为满足“无会话默认拒绝”先建立了中性会话（`S3Lab.NewRuntime`/`S3UiSession`），断言未放宽；修改的 12 个既有测试文件已列入清单。

## 10. 复审入口

1. `src/HIS.Portal.Runtime/Sessions/RuntimeSessionManager.cs`：过期顺序、身份比较、重认证/封存。
2. `src/HIS.Portal.Runtime/Security/PluginSecurityService.cs` + `SitePolicy.cs` + `AuditSink.cs` + `ApprovalService.cs`：四层、审计先写、审批绑定。
3. `src/HIS.Portal.Runtime/Leases/PluginLeaseService.cs` + `PluginStopCoordinator.cs`：共享门、drain、旧代际释放。
4. `src/HIS.Portal.Runtime/Routing/AuthorityStateReader.cs` + `RouteGate.cs` + `RouteCommitBoundary.cs`：所有权/失效/线性化。
5. `src/HIS.Portal.Host/Routing/HostNavigationService.cs` + `Host/Plugins/PluginHostPageAdapter.cs` + `Host/Shell/HostShellWindow.axaml(.cs)`：所有入口、遮罩、封存。
6. `tests/HIS.Portal.Tests.Runtime/P2_060..063*.cs`、`S4Harness.cs`、`S4UiSession.cs`：可重复的判定/时序。
