# S3（P2-050～P2-053）执行与工程验证证据

- 日期：2026-11-11（Asia/Shanghai）
- 基线 HEAD：`2d3b87398887d14d20ee8d460d4c888c28922aa3`（`19e9a37` 为 S1/S2 源码基线）
- 工作区：`F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal`
- 环境：Windows 11 10.0.22621 x64；用户级 .NET SDK **10.0.403**；PowerShell 7
- 范围：**S3 非生产工程切片**。不含 S4 会话/权限/RouteGate/租约、S5 Trial/Updater 编排、生产 PKI/ACL/断电验收，不宣布 ABI 或包/状态格式冻结
- 结论：**S3 四个任务 ID 的工程实现与验证在 Debug/Release 均通过（各 408/408，其中 S3 新增 43/43）**；签名→State CAS 提交→复验→可回收 ALC→Initialize/Start→真实标签→草稿/关闭→卸载观察链路可运行。FG-2 仅“具备申请独立审查条件”，**不是** FG-2 PASS
- 本轮唯一未在断线前落盘的两项（本文件与 `run-s3-verification.ps1`）已补齐；未重跑全套，未清理任何历史目录
- **后续 R1（2026-11-11 晚）**：本文件是 R1 修复前的 43/43 基线快照；R1 的生命周期/页面持有/不可变材料/身份修复、56/56 Debug+Release 与逐项外审对应见 `docs/verification/S3-R1-EXECUTION-EVIDENCE.md`。若两者计数冲突，当前源码以 R1 文档为准

---

## 1. 本轮工作树与保留材料

### 1.1 变更（不提交、不 stash、不 reset、不 push）

`git status --porcelain` 共 27 项，均保留：

| 类别 | 内容 |
| --- | --- |
| 修改 | `HIS.Portal.slnx`（登记 `tests/HIS.Portal.Tests.Runtime`）；`src/HIS.Portal.Host/Bootstrap/HostBootstrapper.cs`（注入 Runtime）；`src/HIS.Portal.Host/Shell/HostShellWindow.axaml.cs`（插件视图注册/退出停止）；`tools/HIS.Portal.PackageTool/PackageFactory.cs`（仅测试打包工具新增多 DLL 载荷重载） |
| 新增 | `src/HIS.Portal.Runtime/{Loading,Lifecycle,Diagnostics}`；`src/HIS.Portal.SDK.Packaging/Loading/LoadMaterial.cs`；`src/HIS.Portal.Updater/Loading/CommittedPackageMaterialProvider.cs` 与 `Properties/AssemblyInfo.cs`；`src/HIS.Portal.Host/Plugins/`；`tests/HIS.Portal.Tests.Runtime/`；`tests/fixtures/HIS.Portal.Fixtures.Neutral.V1/V2`（含各自 `Private/Neutral.Private.Helper.V1/V2`） |
| 保留未跟踪 | `docs/architecture/portal-platform-s3-execution-plan*.md`、`docs/verification/S0-*`、`docs/verification/s0-*`、`docs/verification/s0-ux/`、`experiments/plan-1/A/_probe/`、`_theme_probe/`、`artifacts/` 等旧材料均未删除、未改写 |

未修改 S1/S2 生产语义；`IPackageVerifier`/`VerifiedPackage`/State 提交协议/Manifest/向量实现保持原样。测试专用扩展只在 `tools/HIS.Portal.PackageTool`，生产验证器未放宽。

### 1.2 现有构建输出与历史

所有新构建、包、Store、日志、TRX、截图均写入仓库外实验目录（§5），仓库内 `artifacts/` 未新增/删除文件；`git status` 中 `src/`、`tests/` 的变更均为源码/测试/项目文件。

---

## 2. 关键接口裁定：验证端口与依赖方向

设计 `§3.1:257` 把 `IPackageVerifier` 描述为 `SDK.Packaging` 端口，但仓库实际接口在 `src/HIS.Portal.Packaging/Contracts/PackageContracts.cs:154–168`，并携带 `Packaging` 自有类型（`PackageVerificationRequest/Result`、`VerifiedPackage`）。S3 按以下方式处理，**未搬迁 S1 公开 API**：

1. **Runtime 不引用 Packaging**。新增不可变窄端口 `IVerifiedLoadMaterialProvider` 与 DTO（`VerifiedLoadMaterial`/`VerifiedLoadFile`/`LoadMaterialResult`/`LoadMaterialValidation`/`PluginSharedAssemblyNames`）放在 `src/HIS.Portal.SDK.Packaging/Loading/LoadMaterial.cs`，只含 BCL + `PackageIdentity`/`PluginId`；`VerifiedPackage` 类型不透给 Runtime。
2. **验证适配落在 Updater**：`src/HIS.Portal.Updater/Loading/CommittedPackageMaterialProvider.cs` 组合 `State`（权威读取）+ `Packaging`（`PackageVerifier.VerifyForImportAsync`）+ 版本目录复核。它只做“受控加载材料”适配，**不是** S5 下载/暂存/T10/T10a/T10b/T12 编排；Updater 未新增 `Runtime` 反向引用。
3. **Host 组合根注入**：`HostBootstrapper.AttachPluginRuntime(PluginRuntime)` 显式注入；Host 项目引用表未新增 `HIS.Portal.Packaging`（G1 只允许 Host→SDK/UI.Avalonia/Runtime/Updater/AvaloniaFluentUI），走既有 `Host→Updater→Packaging` 可达路径。
4. **不新增生产 CLI/信任捷径**：`Program`/`HostOptions` 未加 `--trust-root`、`--allow-plugin` 或任何测试信任选项；正式 Host 仍无 `--no-plugins` 之外的插件加载路径，默认不加载任何插件，也不暗中加载 fixture。S3 链路通过“真实 Host shell + 组合根显式 attach”的测试入口运行，而不是在发布二进制中加入测试策略。

Runtime 的引用方向保持 `SDK + SDK.Packaging + State + BCL`；无 Avalonia/Host/Packaging/Updater 引用。

---

## 3. P2-050：受控加载、复验与生命周期

### 3.1 实施点

`src/HIS.Portal.Runtime`：

| 文件 | 作用 |
| --- | --- |
| `Loading/PluginLoadContext.cs` | 每版本一个 `isCollectible:true` ALC；入口/私有依赖从**同一份已持有字节** `LoadFromStream`；`AssemblyDependencyResolver` 只提供候选，候选必须落在已验清单；私有缺失抛错，不回落 Host；原生依赖 `LoadUnmanagedDll` fail closed |
| `Loading/PluginLoader.cs` | 校验 material（manifest.json、`lib/**/*.dll`、根 `.nuspec`；拒绝其他载荷/共享程序集私有副本）；入口类型必须实现 `IPlugin`、有公共无参构造；失败不留下可用实例 |
| `Lifecycle/PluginRuntime.cs` | `LoadAndStartAsync`（State 闸门→S1 复验→装载→**执行边界再次复核**→Initialize→Start→取页面工厂）；页面持有 `PluginPageHold`；`StopAsync` 与页面持有互斥；`StopAndUnloadAsync`/`UnloadAsync`；最后页面释放后受控停止+卸载；后台有界 GC 观察（不阻塞 UI） |
| `Diagnostics/PluginRuntimeDiagnostics.cs` | 生命周期事件、实例（插件/版本/ALC 名与本进程 id/状态/页面引用数/事件订阅数/启动时间/故障原因）、卸载观察（`Unloaded`/`UnloadPending`/GC 次数/ALC/实例弱引用存活） |
| `Loading/PluginSharedAssemblies.cs` | 与 SDK.Packaging 的共享清单一致：SDK/SDK.Packaging/UI.Avalonia/Avalonia*/SkiaSharp*/HarfBuzz*/MicroCom/Tmds./System*/Microsoft.*/netstandard/mscorlib/WindowsBase |

`src/HIS.Portal.Updater/Loading/CommittedPackageMaterialProvider.cs` 的固定顺序：

1. `StateStore.ReadAuthoritativeState`（**完整**索引/墓碑/双 fence/active/相邻性与 journal 证明）；异常一律拒载；
2. 要求 `Transaction.State=Committed`、`ServiceReady=true`、`StartPhase=Started`、未禁用、有已提交版本；
3. 对 `<store>/packages/<id>/<version>.nupkg` 以 `PackageVerificationPurpose.RetainedReverification` 调 `PackageVerifier.VerifyForImportAsync`（当前 trust/revocation/时间/站点策略，允许吊销检查、不因“曾导入成功”而豁免）；
4. 验证 `PackageIdentity`/version/`PackageHash`/`Manifest.Sha256` 与快照 `CommittedPackageHash/CommittedManifestHash` 完全一致；
5. 重新枚举**实际**版本目录：拒绝缺失/额外文件、拒绝任何 reparse point、只允许 `manifest.json` + `lib/<tfm>/*.dll` + 根 `.nuspec`、拒绝共享程序集私有副本；
6. 对每个文件读取一次并计算 SHA-256，与 S1 已验证清单逐项比对；入口/私有 DLL 字节保存在 `VerifiedLoadFile`，Runtime 只从该字节加载；
7. 计算目录 fingerprint（排序 `相对路径|sha256` 的 SHA-256）并携带 State `generation/revision/snapshotHash/transactionId`；
8. `ValidateStillCurrentAsync` 在**执行边界**重读完整 State 并重算目录 fingerprint/hash；任何漂移 → `StaleSnapshot`/`FileHashMismatch`/`FingerprintChanged`，Runtime 不 Initialize/Start。

### 3.2 验证（P2-050，31 项）

Debug 全绿（TRX：`F:\HIS.Portal-S3-Lab\s3-20261111-054033\results\debug-s3\s3-debug.trx`；Release：`C:\HIS.Portal-S3-Lab\s3-20261111-074948-release\results\release\runtime.trx`）：

| 场景 | 测试（节选） | 期望/实测 |
| --- | --- | --- |
| 真实签名 V1 链 | `P2_050_SignedCommittedV1_LoadsInitializesAndStarts` | Started；journal `initialized/started` |
| V2 私有依赖 | `P2_050_SignedCommittedV2_LoadsItsOwnPrivateDependency` | Started；`started` 记录 v2 |
| 双版本/共享身份 | `P2_050_TwoVersions_GetIndependentAlcsAndPrivateCopies_SharedSdkKeepsOneIdentity` | 两个 ALC 不同；同名私有依赖各取 v1/v2；`IPlugin` 与 Default 同一类型；共享 SDK/Avalonia 不在插件 ALC |
| 坏签名/内容篡改 | `P2_050_BadSignatureOrTamperedPayload_IsRejectedAndLoadsNothing`（2 例） | `PackageVerificationFailed`；无实例、无初始化 |
| 证书过期/吊销 | `P2_050_ExpiredCertificate_IsRejected`、`P2_050_RevokedSigner_IsRejected` | `CertificateTimeInvalid`、`RevocationKnown` |
| 无策略/信任过期 | `P2_050_MissingInstallPolicy_FailsClosed`、`P2_050_ExpiredTrustDocument_IsRejected` | `PolicyDenied`、`TrustStale` |
| 未就绪/禁用/恢复中 | `P2_050_StateGate_RejectsNotReadyOrDisabled`（4 例） | `ServiceNotReady`/`PluginDisabled`/`RecoveryPending` |
| 未提交/墓碑/损坏/fence 领先 | `P2_050_NotCommitted...`、`Tombstoned...`、`CorruptActiveSnapshot...`、`LeadingFenceWithOlderActive...` | `NotCommitted`/`StateInvalid`（`PLUGIN_TOMBSTONED`、`FENCE_LEADING`） |
| 替换 nupkg/入口/私有 DLL/额外文件/缺文件/reparse | 同名 6 项 | `PackageIdentityMismatch`/`FileHashMismatch`/`VersionDirectoryMismatch`/`ReparsePoint` |
| 验签后字节被替换 | `P2_050_FileReplacedAfterBytesRead_IsRejectedAtTheExecutionBoundary` | 边界复核拒绝（`FileHashMismatch`），不启动 |
| Initialize 期间路径被替换 | `P2_050_EntryReplacedDuringInitialize_StillStartsFromTheVerifiedBytes` | 用**已持有字节**完成启动；随后复验拒绝 |
| 共享程序集私有副本 | `P2_050_SharedAssemblyShippedPrivately_IsRejected` | S1 包级拒绝 + Runtime 装载器对材料再次拒绝 |
| 私有缺失不回落 | `P2_050_MissingPrivateDependency_FailsClosedWithoutHostFallback` | `LoadFailed`；消息含“not part of the verified package” |
| 启动失败隔离 | `P2_050_StartFailureIsIsolatedToTheFailingPlugin` | B 失败不影响已启动的 A |
| 页面持有/停止互斥 | `P2_050_PageHoldAndStopAreMutuallyExclusive` | `PagesHeld`；释放后卸载一次 |
| 未发布路由 | `P2_050_UnpublishedRouteCannotAcquireAPageHold` | 拒绝取页面持有（`routePublication=Publishing`） |
| 状态升级期间旧快照 | `P2_050_UpgradeDuringVerification_RefusesToStartTheOldSnapshot` | `StaleSnapshot`；新解析得到 V2 |

说明：`Pending`/`Publishing` 是 S2 `RoutePublication` 的既有值；S3 不新增枚举。

---

## 4. P2-051 / P2-052：真实 Host 标签、草稿与关闭

### 4.1 实施点

`src/HIS.Portal.Host/Plugins/`：

- `PluginHostPageAdapter`：把 SDK `IPluginPage` 适配为既有 `IHostPage`；转发 `PageKey/Title/CanClose/EditState/HasUnsavedChanges/OnActivated/Deactivated/Save/Discard/Release`；`EditStateChanged → StateChanged`；`ReleaseAsync` 幂等并**解除事件订阅**（诊断计数回落）。
- `PluginTabHost`：复用 `HostTabManager.OpenAsync/ActivateAsync/TryCloseAsync` 和 `HostPageHost.Add/Remove`，不重建标签系统。打开流程在同一 `_openGate` 下先查同 `PageKey` 已有页 → 激活；否则取 S3 页面持有 → `CreatePage` → 取真实 `Control` → 校验**未挂载、非 Window/TopLevel** → 通过 `IPluginViewHost.PreparePluginView` 注册 → `tabs.OpenAsync`。任何失败（工厂/页面/视图/挂载/竞态）都回滚：移除注册、释放页面与持有、解除订阅、必要时关闭临时页，**不留第二个标签/控件**。
- `HostShellWindow`：实现 `IPluginViewHost`（`PreparePluginView/AbandonPluginView`，复用既有 `PageOpened` 挂载与 `PageReleasing` 移除路径）；退出成功路径在 `ConfirmAndReleaseAllPagesAsync` 通过后调用 `PluginRuntime.StopAllAsync`。既有 `HostExitCoordinator`、`TryCloseAsync`、`ClosePrompt` 语义未改。
- `HostBootstrapper`：`PluginRuntime` 仅由组合根显式 `AttachPluginRuntime`；不添加业务引用；`--no-plugins`/safe mode/空工作台/S0 平台页保持原行为。

### 4.2 验证（P2-051/052，8 项，真实 Windows Avalonia）

`S3UiSession` 在 STA 线程启动真实 `HIS.Portal.Host.App`（`UsePlatformDetect().StartWithClassicDesktopLifetime`），测试体全部经真实 UI Dispatcher 执行；窗口为真实 Win32 窗口，截图 `evidence/p2-051-plugin-tab.png`（Debug 56,780 B；Release 56,917 B）。**不是 headless、不是模拟对象**；操作由测试 API 驱动，不是物理鼠标点击。

| 场景 | 测试 | 实测 |
| --- | --- | --- |
| 打开/去重/并发 | `P2_051_RealTabDeduplicatesConcurrentOpensAndMountsTheFixtureControl` | 1 个 Opened；重复与 6 个并发全部 Activated；Tab=1、View=1；控件文本含“中性插件测试”和 `private helper v1`；关闭后 Tab/View=0 |
| 页面工厂失败 | `P2_051_PageCreationFailureLeavesNoTabAndReleasesTheHold` | `Failed`，无标签/视图；事后可正常打开（持有已释放） |
| 非法视图 | `P2_051_InvalidViewIsRejectedWithoutATab`（Window / 已挂载 2 例） | `ViewIsTopLevel`/`ViewAlreadyMounted`，无标签；事后可正常打开 |
| 保存失败保留草稿 | `P2_052_SaveFailureKeepsDraftControlAndTab_ThenRetrySavesTheSameDraft` | 保存失败后 Tab/View 保留、`SaveFailed`、`IsReleased=false`；重试保存的仍是原草稿；释放一次 |
| 取消关闭 | `P2_052_CancelCloseKeepsPageThenExplicitDiscardReleasesOnce` | 取消后页面/视图/草稿保留；显式放弃后才移除并释放一次 |
| 退出取消 | `P2_052_CancelledExitKeepsPageDraftAndView_ThenDiscardExitSucceeds` | 取消退出：页面/视图保留、退出闸门释放、未释放；改为放弃后退出成功 |
| S0 回归 | `P2_051_S0PlatformPagesAndEmptyWorkspaceKeepWorking` | 工作区页与插件页共存（Tab/View=2）；关闭后回到空工作台 |

`TryCloseAsync` 的保存失败/取消路径、`HostExitCoordinator` 的“先收集决策再执行”均未改；适配器只在页面状态与释放上转接。

---

## 5. P2-053：诊断与卸载观察

`src/HIS.Portal.Runtime/Diagnostics/PluginRuntimeDiagnostics.cs` 记录：插件 ID/版本/ALC 名与进程内自增 ALC id（不是 OS PID）/实例状态/页面引用数/事件订阅数/加载与启动时间/故障原因/卸载请求与弱引用存活/`Unloaded` 或 `UnloadPending`。卸载：

- `PluginRuntime` 在停止后调用 `AssemblyLoadContext.Unload()`，在**后台线程**做最多 20 次有界 `GC.Collect/WaitForPendingFinalizers/Collect`（每次 25 ms）；
- Runtime 在等待期间清空自身对 `InstanceSlot/LoadedPlugin/VerifiedLoadMaterial` 的强引用（这是首轮自测发现并修复的问题：否则观察等待本身阻止回收）；
- 仍存活 → `UnloadPending`（记录可能残留的页面/回调/任务/原生句柄线索），不清空诊断、不覆盖版本文件；UI 线程不等待强制 GC。

验证（4 项）：

| 测试 | 结果 |
| --- | --- |
| `P2_053_NormalRelease_RecordsUnloadedAndWritesDiagnostics` | 最后一个页面释放后 `Unloaded=true`、`Pending=false`、GC 次数>0、ALC 弱引用死亡；诊断 JSON `evidence/p2-053-unloaded.json`；版本目录文件未变 |
| `P2_053_IntentionalRetention_ReportsUnloadPendingAndKeepsFiles` | 蓄意持有实例 → `UnloadPending`、ALC 仍存活；文件保留；JSON `evidence/p2-053-unload-pending.json` |
| `P2_053_StoppingWhileAPageIsHeld_DoesNotUnload` | 页面持有时停止不卸载；释放后卸载一次 |
| `P2_053_EventSubscriptionsAreReleasedWhenPagesAreReleased` | 卸载后无实例登记，订阅计数归零 |

对照不是“只看 Unload 调用”：正常与蓄意保留分别断言弱引用存活状态，并对文件存在性做校验。

---

## 6. Fixture、测试 PKI 与 State CAS 链

- **fixture 独立编译**：`tests/fixtures/HIS.Portal.Fixtures.Neutral.V1/V2` 为独立类库（不在 `HIS.Portal.slnx`，不被 Host/Runtime/测试项目引用），只引用 SDK/UI.Avalonia/Avalonia 和各自私有依赖；入口项目 `<Compile Remove="Private/**/*.cs" />` 保证私有依赖是**独立程序集**而非同源复制。
- **私有同名依赖两版**：`Private/Neutral.Private.Helper.V1.csproj` 与 `...V2.csproj` 都生成程序集 `Neutral.Private.Helper`（同 AssemblyVersion 1.0.0.0），内容分别返回 v1/v2；`NeutralPluginBase` 在私有程序集中，入口类型继承它，因此缺少私有 DLL 时类型加载必然失败。
- **显式“中性插件测试”**：页面显示“中性插件测试”，无 HIS 业务类型/患者数据/数据库。
- **真实签名**：`TestPki` 生成仓库外临时测试 PKI（root/签发/发布者、撤销表、trust/revocation 及其 CMS）；`PackageFactory.CreatePackageFromFiles` 用官方 `PackageBuilder` 打包（入口 + 私有 DLL + manifest.json），`PackageFactory.SignAsync` 通过 `sign-worker` 子进程产生**官方 NuGet Author 签名**（`AuthorSignPackageRequest`，`AllowUntrustedRoot=true`，附加 issuer 证书）。包写入 `<store>/packages/sample.neutral/<version>.nupkg`。
- **真实 State 提交**：`PackageVerifier.VerifyForImportAsync` 通过后 `PackageImporter` 解包到 `<store>/plugins/sample.neutral/versions/<version>/`；`StateStore.BootstrapPlugin` + `Commit(StateCasRequest)`（显式 CAS：generation/revision/txnId/committedVersion/packageHash/startPhase/routePublication）写入 `Committed/ServiceReady=true/Started/Published` 与版本清单。S3 不写旁路 ready 文件，不使用导入成功或测试授权作为生产准入。
- **测试隔离**：PKI、包、Store、journal、截图均在仓库外 lab；未写 OS 信任库、未加默认信任、未把 fixture/私钥加入发布。

---

## 7. 验证环境、空间与 NuGet

| 项 | 值 |
| --- | --- |
| 容量复测（开工前） | C 3.74、D 1.87、E 1.00、F 2.75 GiB free |
| 收尾时（最后复测） | C 2.16、D 3.20、E 1.00、F 1.95 GiB free（较运行中最低点 C 1.91/F 1.96 有波动；未清理历史） |
| Debug/专项 lab | `F:\HIS.Portal-S3-Lab\s3-20261111-054033`（NTFS，State/staging/versions 同卷） |
| Release lab | `C:\HIS.Portal-S3-Lab\s3-20261111-074948-release`（NTFS） |
| 统一 ArtifactsPath | 各自 `<lab>\artifacts`（Debug/Release 分开）；fixtures 在 `<lab>\fixtures-artifacts` |
| SDK | `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`（10.0.403） |
| NuGet | 官方 `https://api.nuget.org/v3/index.json` + 仓库外只读 fallback `F:\nuget\.nuget\packages`；每 lab 独立 `globalPackagesFolder`，未复制缓存、未修改 fallback；两轮 restore 均 exit 0 |
| 历史 | 未删除/覆盖旧 lab、旧证据、旧未跟踪文档；新构建不写入仓库 |

**为什么没有“单条 solution-only”结果**：SDK 明确拒绝 solution 级 RID 构建（`NETSDK1134`）；不带 RID 的全 solution 单配置输出实测约 2.4 GiB，与另一配置同时存在会超过收尾时剩余空间（F 1.96 GiB）。因此采用**逐项目 RID 构建 + 逐测试项目运行**：17 个项目 Debug/Release 全部 build exit 0（日志见 §8.1），五个测试项目分别产生 TRX，计数相加 408。另：State 测试项目按 S2 既有断言以**无 RID** 构建/运行（否则输出目录名 `debug_win-x64` 触发 `P2_R1_DefaultTestEntry...` 的 `debug/release` 断言），这也是 S2 证据的原配置；其余四个测试项目用 win-x64 RID。两种方式源码/配置一致，仅资产选择不同。

---

## 8. 命令、退出码与计数

路径缩写：`<dbg>` = F Debug lab，`<rel>` = C Release lab。

### 8.1 构建

| 步骤 | 命令（摘要） | 退出码 | 日志 |
| --- | --- | --- | --- |
| Debug 逐项目 restore | `dotnet restore <proj> --configfile <dbg>\NuGet.config -p:Platform=x64 -p:ArtifactsPath=<dbg>\artifacts -p:RuntimeIdentifier=win-x64` | 0（17/17） | `<dbg>\logs\build-debug-*.log`（restore 前置；失败 0） |
| Debug 逐项目 build | `dotnet build <proj> -c Debug --no-restore ... -m:1` | 0（17/17） | `<dbg>\logs\build-debug-<project>.log` |
| Release 逐项目 restore/build | 同上，`-c Release`、`<rel>` | 0（17/17） | `<rel>\logs\build-release-*.log` |
| fixture V1/V2（两配置） | `dotnet build tests\fixtures\... -c <config> -p:ArtifactsPath=<lab>\fixtures-artifacts -p:RuntimeIdentifier=win-x64` | 0 | `<lab>\logs\build-<config>-fixture-V1.log` 等 |

### 8.2 测试（同一源码，Debug 与 Release）

| 程序集 | Debug | Release | TRX |
| --- | ---: | ---: | --- |
| `HIS.Portal.Tests.dll`（S0/M1 基线） | 23/23 | 23/23 | `<dbg>\results\solution-debug\baseline.trx`；`<rel>\results\release\baseline.trx` |
| `HIS.Portal.Tests.Unit.dll`（S0） | 64/64 | 64/64 | `unit.trx` |
| `HIS.Portal.Tests.Packaging.dll`（S1） | 182/182 | 182/182 | `packaging.trx` |
| `HIS.Portal.Tests.State.dll`（S2） | 96/96 | 96/96 | `state.trx` |
| `HIS.Portal.Tests.Runtime.dll`（**S3 新增**） | **43/43** | **43/43** | `<dbg>\results\debug-s3\s3-debug.trx`；`<rel>\results\release\runtime.trx` |
| **合计** | **408/408** | **408/408** | 全部 exit 0 |

S3 43 = P2-050 **31** + P2-051/052 **8** + P2-053 **4**（从 TRX 按类名统计）。S0 = 23+64 = **87**。上述 TRX 即完整运行的原始结果；之后为补齐构建日志做了逐项目 no-op 重建（同源码、exit 0），不改变 TRX 对应源码。

说明：State 的 Debug 首次在 RID 输出上运行出现 15 项环境性失败（测试期望 `debug/release` 目录名、junction 参数中的正斜杠被 `mklink` 当成开关、未设 `HIS_PORTAL_S2_DRIVER`）；改用无 RID 构建 + 反斜杠 `HIS_PORTAL_S2_TEST_ROOT`/显式 driver 后 **96/96**，未改任何 S2 测试/产品代码，旧失败 TRX 已被最终 TRX 覆盖，这里如实记录。S3 UI 测试首轮曾因测试代码跨线程读取 Avalonia 属性与未绑定 Dispatcher 轮询而挂起（无产品代码变更），修复测试会话后最终 43/43。

### 8.3 S1 签名向量（49）

```
dotnet <rel>\artifacts\bin\HIS.Portal.PackageTool\release_win-x64\HIS.Portal.PackageTool.dll vectors --out <rel>\vectors
```
- 退出码 **0**；`SUMMARY total=49 pass=49 fail=0`
- JSON：`<rel>\vectors\vectors-results.json`（49 个用例，含 `host-incompatible`、`shared-assembly-entry`、`revoked`、`expired`、`trust-expired`、`revocation-stale`、`nupkg` 身份/路径/压缩炸弹等）
- 日志：`<rel>\logs\vectors.log`

### 8.4 S2 六真实崩溃切点

State 测试使用真实子进程终止（TestDriver），handshake JSON 证明六个切点均实际发生：

| 配置 | 切点计数（`after-lock-acquired / after-next-written / after-fence-written / before-replace / after-replace / after-journal-appended`） | 现场 |
| --- | --- | --- |
| Debug | 4 / 2 / 4 / 2 / 4 / 2（18 个 handshake；该目录经历一次失败重跑，计数为两次之和） | `<dbg>\s2-stores-debug` |
| Release | 2 / 1 / 2 / 1 / 2 / 1（9 个 handshake） | `<rel>\s2-stores-release` |

`P2_042/P2_044` 的跨进程/终止测试在各配置均通过（含于 96/96）。

### 8.5 生产发布与 S0 Windows smoke

```
dotnet publish src\HIS.Portal.Host -c Release -r win-x64 --self-contained false --no-restore `
  -p:ArtifactsPath=<rel>\artifacts -o <rel>\publish\host
HIS.Portal.Host.exe --no-plugins --self-test <rel>\smoke\self-test.json `
  --store-root <rel>\smoke\store --diagnostics-dir <rel>\smoke\diag
```

| 项 | 结果 |
| --- | --- |
| publish 退出码 | 0；构建门禁 G1–G4/G5 PASS；发布 **64 个文件** |
| smoke 退出码 | **0**；`checks=100`、`required=83`、`requiredPassed=83`、`failed=0`、`storeUnchanged=True`、`foregroundObserved=True`、`realKeyboardInputObserved=True`、15 张截图 |
| 证据 | `<rel>\smoke\self-test.json`、`<rel>\smoke\diag\host.json`、`<rel>\smoke\*.png`、`<rel>\logs\smoke.log` |
| 生产隔离扫描 | `fixture/TestDriver/TestBuild/PackageTool/Tests/Gates/xunit/.pfx/.snk/.cer/.key` 命中 **0**；64 个文件仅平台/产品 DLL 与宿主依赖 |

smoke 使用预建空 store（与 S0 既有前置条件一致；S0 设计不创建 store）；`--no-plugins` 语义与 S0 相同。

### 8.6 门禁 G1–G5/DG-1 与 19 个负例

正向（`tools\gates\run-gates.ps1 -Root <repo> -LabRoot <rel> -Publish <rel>\publish\host -GateExe <rel>\artifacts\bin\HIS.Portal.Gates\release_win-x64\HIS.Portal.Gates.exe`）：全部 **exit 0**：

| 门禁 | Notes |
| --- | --- |
| G1 | `assetsFiles=19`（19 个项目资产，含新增 S3 测试项目；PASS） |
| G2 | `scannedManaged=47; legalNativeSkipped=3; unreadable=0` |
| G3 | 同上 |
| G4 | `scannedFiles=89; whitelistEntries=0` |
| G5 | `files=64` |
| DG-1 | `taskCount=43; slices=S0..S8` |

负向（4 套，共 **19 例全部按预期拒绝**，套件均 exit 0）：

| 套件 | 例数 | 结果 | 证据 |
| --- | ---: | --- | --- |
| 主套件（G2/G3/G4/G5/DG-1） | 5 | 全部 exit=1：`ForbiddenBusinessType`×2、`ForbiddenBusinessString`、`ForbiddenPublish`、`DuplicateTaskId` | `<rel>\gates-negative-main.log`、`<rel>\gate-negative\<stamp>` |
| G1 assets | 6 | 全部 exit=1：`ForbiddenProjectReference`、`DuplicateAssetsForProject`、`AssetsMissingForProject`、`ForbiddenTransitivePackage`、`GateReferenceOnlyFromHost`、`GateReferenceMetadataInvalid` | `<rel>\gates-negative-g1-assets.log`、`<rel>\g1-assets-<stamp>` |
| metadata | 6 | 全部 exit=1：`NoAssemblies`、`CorruptPeImage`、`UnreadableAssembly`、`ExpectedProductionAssemblyMissing` | `<rel>\gates-negative-metadata.log`、`<rel>\metadata-negative-<stamp>` |
| build/publish enforcement | 2 | G4 build exit=1 `ForbiddenBusinessString`；G5 publish exit=1 `ForbiddenPublish`；`residue=False` | `<rel>\gates-negative-enforce.log`、`<rel>\build-enforcement-<stamp>` |

### 8.7 Release TestBuild（§9.1 的显式同配置）

- Release 构建/测试显式构建 `tests\HIS.Portal.Tests.State -c Release`（无 RID），其 `HIS.Portal.State.TestBuild` 输出在 **release** 目录：
  - `<rel>\artifacts\bin\HIS.Portal.State.TestBuild\release\HIS.Portal.State.TestBuild.dll`
  - SHA-256 `0F3CA548B001713AE9EEB635481DD6C8EF5A5799D3115852FB5938E2C9303232`，127,488 B
  - `HIS.Portal.Tests.State\release\HIS.Portal.State.TestBuild.dll` 哈希相同（Release 测试实际加载 Release 版本）
- Debug 与 Release 的 S3 测试、State 测试均在各自配置完成；未出现“Release 测试误用 Debug TestBuild”。
- solution-only 与逐项目运行的差别见 §7：本轮 Release 的 408 由五个测试项目 TRX 相加，**没有**单条 solution-only TRX。

---

## 9. G6–G8 场景对应

| 门禁 | 本轮证据 | 说明 |
| --- | --- | --- |
| **G6 SDK 兼容** | S1 向量 `host-incompatible`（49 套件）；`PackageVerifier` 的 host/SDK/RID 步骤；S3 provider 每次加载都重新执行 S1 复验；`ManifestValidator` 在 Loader 再次校验入口/manifest | 未重写 S1 兼容实现；S3 不绕过 |
| **G7 ALC 行为** | P2-050 31 项：双版本独立 ALC、私有同名依赖、共享 SDK 类型身份、缺失私有不回落、替换/额外/重解析拒绝、启动失败隔离、卸载观察 | 真实进程内 collectible ALC；不是沙箱 |
| **G8 去重/草稿** | P2-051/052 8 项：PageKey 并发只 1 标签、视图失败无标签、SaveFailed 保留草稿/控件、取消关闭/取消退出保留、释放一次、S0 平台页回归 | 复用既有 `HostTabManager`/`HostExitCoordinator`，无第二套策略 |

G6–G16 的完整自动化门禁仍归 P2-091；本文件只给 S3 可执行场景与现有门禁证据。

---

## 10. 证据索引

| 内容 | 路径 |
| --- | --- |
| 本文件 | `docs/verification/S3-EXECUTION-EVIDENCE.md` |
| 可复跑入口 | `tests/HIS.Portal.Tests.Runtime/run-s3-verification.ps1` |
| Debug S3 TRX（43） | `F:\HIS.Portal-S3-Lab\s3-20261111-054033\results\debug-s3\s3-debug.trx` |
| Debug 全套 TRX（408） | `...\results\solution-debug\{baseline,unit,packaging,state,runtime}.trx` |
| Release S3 TRX（43） | `C:\HIS.Portal-S3-Lab\s3-20261111-074948-release\results\release\runtime.trx` |
| Release 全套 TRX（408） | `...\results\release\{baseline,unit,packaging,state,runtime}.trx` |
| 脚本定向复跑 TRX（8，P2_051 filter） | `F:\HIS.Portal-S3-Lab\s3-20261111-054033\results\debug-s3-20261111-091747\s3-debug.trx`；日志 `logs\run-s3-script-smoke.log`；脚本解析检查 `parse errors: 0` |
| S1 向量 | `<rel>\vectors\vectors-results.json`、`vectors\vectors.json`、`logs\vectors.log` |
| S2 崩溃现场/握手 | `<dbg>\s2-stores-debug`、`<rel>\s2-stores-release`（`handshake.json`/`plugins.index.json`） |
| 发布/host/smoke | `<rel>\publish\host`（64 文件）、`<rel>\smoke\self-test.json`、`diag\host.json`、`*.png`、`logs\smoke.log` |
| 门禁正向/负向 | `<rel>\gates\{G1..G5,DG-1}.json`、`logs\gates-positive.log`、`logs\gates-negative-*.log`、`<rel>\gate-negative\`、`g1-assets-*`、`metadata-negative-*`、`build-enforcement-*` |
| S3 UI 截图 | `<dbg>\evidence\p2-051-plugin-tab.png`（56,780 B）；`<rel>\evidence\p2-051-plugin-tab.png`（56,917 B） |
| 卸载诊断 JSON | `<dbg>\evidence\p2-053-unloaded.json`、`p2-053-unload-pending.json`；Release 同目录 |
| 构建日志 | `<dbg>\logs\build-debug-*.log`、`<rel>\logs\build-release-*.log`（17 项目 ×2 配置，均 exit 0） |
| S2 证据（历史） | `docs/verification/S1-S2-R1-INTEGRATION-EVIDENCE.md`、`S1-S2-CHATGPT-REVIEW-R2.md` |
| 设计/计划 | `docs/architecture/portal-platform-implementation-design.md`、`...-s3-execution-plan-connector.md` |

---

## 11. 未运行 / 证据缺口 / 限制

1. **无单条 solution-only 构建/测试 TRX**：SDK 不支持 solution 级 RID；无 RID 全 solution 输出约 2.4 GiB/配置，收尾剩余空间不足。已用 17 项目逐项目构建 + 5 个测试项目分别运行，计数相加；未以“365/408 单命令”冒充。
2. **真实 Windows UI 的交互方式**：S3 UI 测试在真实桌面、真实 Win32 窗口、真实 `Control` 上运行，截图与 `NativeHandle` 已取证；但测试通过 API 驱动，不含物理鼠标/键盘轨迹。S0 smoke 另有真实键盘输入检查（属 S0 证据）。
3. **同用户威胁模型**：每用户 store 对同用户可写，`ALC` **不是安全沙箱**。S3 已做到：每次加载按当前信任/撤销/时间复验、绑定 State 生成/修订/快照哈希、对实际目录做全集/哈希/reparse 复核、只执行已持有字节、边界再复核；但“验证→读取→执行”对**恶意同用户并发写者**不能原子化（S1/S2 已列为生产前限制，S3 未消除），本地用户仍可拒绝服务/改变可用版本选择。生产级 ACL/机器级 store/服务账户仍归 D7/RG-4。
4. **仅受控托管测试插件**：不支持插件私有原生依赖（`LoadUnmanagedDll` fail closed）；框架自身共享原生库仍由 Default 上下文加载。未制定生产原生 DLL 政策。
5. **未进入 S4/S5**：无完整会话/权限/RouteGate/`PluginOperationLease`、无 Trial/Updater/T10 系列；S3 的页面持有只是本地页面计数与 stop 互斥，不宣称 P2-063/S4 完成。
6. **未执行生产验收**：测试 PKI 在仓库外临时目录；未接生产 PKI/撤销服务、未改 OS 信任库、未做 ACL/断电/卷拔出/网络盘/RDP/多 DPI/多显示器/第二台机器；未做 Trial/回滚/RG-4/D10。
7. **未冻结 ABI/格式**：SDK 页面契约与 `IPlugin` 仍为 S3 草案；`VerifiedLoadMaterial` 为 S3 内部端口，不是冻结 ABI；不宣称 FG-3/FG-4。
8. **历史失败的披露**：State Debug 首次 81/96（环境/路径/驱动）、S3 UI 首轮挂起（测试会话线程问题）均已在 §8.2 说明；最终运行通过，未通过删除证据或改产品断言掩盖。\n9. **脚本 `-Full` 路径未在本轮执行**：`run-s3-verification.ps1` 的定向参数/执行路径已实际跑通（P2_051 filter，8/8，exit 0），脚本解析错误 0；`-Full` 与 §8 的逐项目全量命令等价，但未再次用脚本跑整套，避免无意义重跑与覆盖既有 TRX。

---

## 12. FG-2 结论

**具备申请独立 FG-2 审查的条件，但不是 FG-2 PASS。**

| FG-2 条件（设计 §8.1） | 本轮证据 | 状态 |
| --- | --- | --- |
| S3 通过（签名 fixture、State 权威证明、当前 S1 复验、加载字节绑定、ALC、真实标签、草稿保护、卸载诊断） | §3–§6、43/43 Debug+Release、真实 UI 截图、卸载 JSON | 满足 |
| S2 P2-043/044 恢复验收完成 | 96/96（两配置）、六切点真实子进程 | 满足（调用既有证据/复跑） |
| PageKey、最小持有/租约、页面状态 | P2-051/052 8 项 + P2-050 页面持有/停止互斥 | 满足（S3 局部，不冒充 S4） |
| 外部独立编译 fixture | `tests/fixtures/...V1/V2` 独立项目、独立私有依赖、非 Host 引用 | 满足 |

仍待：**独立审查**（本轮不自我宣布 PASS）、ABI 冻结评审、S4/S5、生产 PKI/ACL/断电。**不授予 ABI/格式冻结或生产许可。**

---

## 13. 复跑

S3 专项（推荐，写唯一 lab；不删除历史）：

```powershell
pwsh -NoProfile -File tests\HIS.Portal.Tests.Runtime\run-s3-verification.ps1 `
  -Configuration Debug
```

复用既有 Debug lab、只跑受影响 P2_051（本轮已实际验证，exit 0，8/8）：

```powershell
pwsh -NoProfile -File tests\HIS.Portal.Tests.Runtime\run-s3-verification.ps1 `
  -Root F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal `
  -LabRoot F:\HIS.Portal-S3-Lab\s3-20261111-054033 `
  -Configuration Debug -Filter FullyQualifiedName~P2_051
```

全量（逐项目构建 + 五个测试项目 + 49 向量；State 自动无 RID）：

```powershell
pwsh -NoProfile -File tests\HIS.Portal.Tests.Runtime\run-s3-verification.ps1 `
  -Configuration Release -Full
```

完整发布/门禁/smoke 不在脚本内自动执行，以避免误发布；命令见 §8.5/§8.6，发布与门禁只读引用 `<rel>` 现有产物即可复跑。



