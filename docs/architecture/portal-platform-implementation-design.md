# HIS.Portal 插件平台实施设计（PLAN-2）

> 本文引用的 PLAN-1 实验源码和原始证据位于本地实验工作区。已提交的设计保留这些引用用于追溯。

> **状态：R3 修复稿（B02/B04/B05 已按 R3 修正；B06/B08/T12/预 T10 保持 PASS），待复审；不是编码授权。**
>
> **阶段：** PLAN-2（文档阶段）。本文件只新增设计，不修改正式源码、现有规格、ADR、实验、旧门户、原型、NestJS 或上游模板；不提交、不发布、不接触生产。
>
> **日期：** 2026-11-10
>
> **基线：** 四份已接受 ADR；A 盘点稿与 B/C 规格（PLAN-0 修订稿）；R5 文本 PASS、R6 实验证据 PASS；PLAN-1 VERDICT 与 T10-REPORT。
>
> **实施方向（用户已批准用于设计）：** D5 官方 NuGet Author 签名；D6 内部专用根链 + SPKI pin/keyId；D7 同卷 NTFS JSON 原子快照 + journal + backup；D10 已知吊销拒绝、缺失/过期吊销拒绝新激活、站点批准离线宽限上限及到期受影响路由。D5/D6/D7/D10 的**正式部署政策**仍未签署，其中 D10 的站点数值与范围属于人工政策决定。
>
> **Trial 方向：** 候选 A（试运行隔离、提交后冷启动）作为首个实现方向；候选 B 仍未验证，不进入实现。
>
> **证据边界：** PLAN-1 的 `readiness.json`、测试证书、gen1 回退、Win32 模拟、`Process.Kill` 只作技术证据，**不是**生产原子格式、生产信任根、生产代际、Avalonia 生产挂载或断电一致性证明。本文件把它们放在“证据引用与限制”中，不当作验收结论。

---

## 目录

- [0. 结论摘要与可动工边界](#0-结论摘要与可动工边界)
- [1. 范围、基线与证据](#1-范围基线与证据)
- [2. 设计基线与不可变约束](#2-设计基线与不可变约束)
- [3. 目标架构与工程边界](#3-目标架构与工程边界)
- [4. 现有项目 → 拟建项目：入口与类型边界](#4-现有项目--拟建项目入口与类型边界)
- [5. 薄切片顺序、任务与依赖](#5-薄切片顺序任务与依赖)
- [6. 关键协议设计](#6-关键协议设计)
- [7. 测试、故障注入与验收矩阵](#7-测试故障注入与验收矩阵)
- [8. 门禁、冻结与发布](#8-门禁冻结与发布)
- [9. 变更文件、关键取舍与待人工决定](#9-变更文件关键取舍与待人工决定)
- [10. 附录](#10-附录)

---

## 0. 结论摘要与可动工边界

### 0.1 设计结论

1. **平台先于业务。** 首批实现只交付空宿主、SDK/UI 契约、Runtime、State、Packaging、Updater 和中性 fixture；不迁移任何真实 HIS 业务。首个真实业务插件仍受 ADR-0004 和 A §8 的独立证据门槛约束。
2. **候选 A 作为 Trial 首个方向。** 试运行实例只拿受限上下文；T10 提交正式指针后释放 trial 实例，再新建正式实例；正式启动成功后才把 `serviceReady=true` 持久化，之后路由闸门才放行。候选 B 不实现、不冻结 ABI。
3. **生产状态格式不是 PLAN-1 的旁路就绪文件。** `serviceReady` 放在权威快照的事务记录内，与 `generation`、`revision`、版本指针、包哈希、事务 ID 同一份原子文件；不设独立 `readiness.json`。
4. **包信任与传输信任分离。** HTTPS/feed 只证明传输与来源可达；包是否可信由 NuGet Author 签名、内部根链、SPKI pin、有效期、撤销与时间证据共同决定。仓库 countersignature 不作为内部发布者身份（PLAN-1 未验证）。
5. **宿主零业务、零数据库、零旧访问。** Host/Runtime/SDK/State 不得包含业务类型、业务 SQL、Oracle 客户端或连接串；所有业务页在宿主标签内；旧访问只存在于插件专属适配器。
6. **`generation` 与 `revision` 分离。** `generation` 只随版本指针提交变化；`revision` 随任意权威写入变化。这样 T10a 写 `serviceReady=true` 不会破坏“实例代际 = 快照代际”的门禁。该拆分与 C §5 的“每次有效写入递增 generation”字面冲突，列入待审查勘误，不暗改。
7. **断电验收独立。** `Process.Kill` 只证明进程终止恢复；生产发布前必须有真实断电/缓存丢失验收。本设计把该项列为生产阻断，不宣称已完成。
8. **D10 不设生产默认值。** 离线宽限上限、到期受影响路由、时钟可信度必须由站点以签名策略提供；代码只提供注入点、测试 seam 和失败关闭行为。生产验收因此受阻，但平台切片可并行。
9. **commit-fence 双槽不可互为兜底。** 已初始化 store 必须两槽合法、序号相邻、active 对最高槽完整匹配；任一失效 fail closed；只在可证明空 store 时显式 bootstrap。fence 领先不得说成“权威不变仍可读”。
10. **历史 Published 重启也等待会话。** `serviceReady=true + Published` 且需要会话时进入 `AwaitingSession`，不降级、不误 T10b；登录后新实例复验并重建当前 gate。

### 0.2 本阶段可动工边界

| 边界 | 现在（本文件阶段） | 设计批准后 | 冻结/发布后 |
| --- | --- | --- | --- |
| 源码 | **不动**；只新增本文件 | S0/S1/S2（宿主骨架、共享契约、包验证器、状态库）可开工；S2 格式冻结等 D-CONF-01 | 按门禁逐片推进 |
| 规格/ADR | **不动**；冲突只登记 | 以本文件附录 D 的勘误请求提交审查 | 规格修订后重新冻结 |
| 实验 | **不重跑、不修改** | 只作证据输入 | 不进入生产发布 |
| 生产 | **不接触** | 不接触 | 需政策、PKI、断电、安全、试点批准 |
| 业务插件 | 不选择 | 中性 fixture | 另设证据门槛（A §8） |

### 0.3 生产验收受阻与可并行工作（D10）

| 受阻项 | 阻塞原因 | 可并行工作 |
| --- | --- | --- |
| 生产离线宽限与到期路由 | 站点必须批准上限、受影响路由、到期行为、可信时钟；不得由实现擅设 | 策略注入接口、测试 seam、失败关闭、审计、中性场景 |
| 生产 PKI | 根/签发/发布者证书、HSM、轮换、撤销分发未建立 | 测试 PKI、验证器、双 pin、撤销向量、密钥生命周期演练 |
| 断电一致性 | 只有进程终止证据 | 状态协议、journal、备份、恢复矩阵、断电验收脚本与场地准备 |
| 真实业务迁移 | 生产证据缺失 | 中性 v1/v2、平台闭环、业务插件评分模板 |
| 生产部署 | 安装位置/ACL/更新主体未定 | 部署模型设计、安装器骨架、ACL 检查、运维手册 |

---

## 1. 范围、基线与证据

### 1.1 本轮实际读取

| 类别 | 文件 |
| --- | --- |
| 工作区约定 | `AGENTS.md`、`CONTEXT.md` |
| ADR | `docs/adr/0001-trust-and-run-plugins.md`、`0002-stage-and-activate-plugin-updates.md`、`0003-own-legacy-access-in-business-plugins.md`、`0004-inventory-before-selecting-first-business-plugin.md` |
| 执行计划 | `docs/architecture/portal-platform-abc-execution-plan.md`、`portal-platform-next-scope.md`、`portal-platform-plan-0-review.md`、`portal-platform-spec-review-plan.md` |
| 规格 A/B/C | `legacy-portal-capability-inventory.md`、`plugin-sdk-runtime-spec.md`、`plugin-update-rollback-spec.md` |
| 复审 | `portal-platform-spec-review-r5.md`、`portal-platform-spec-review-r6.md`、`portal-platform-implementation-design-review-r1.md`（R1）、`portal-platform-implementation-design-review-r2.md`（R2）、`portal-platform-implementation-design-review-r3.md`（R3，B06/B08/T12/预 T10 PASS） |
| 实验结论 | `experiments/plan-1/VERDICT.md`、`experiments/plan-1/C/T10-REPORT.md` |
| 实验证据 | `experiments/plan-1/results/run-all-summary.json`、`A/artifacts/A-host-evidence.json`、`results/B.json`、`results/C.json`、`results/C-T10.json`、`results/C-regression.json` |
| 实验实现（只读定位） | `experiments/plan-1/A/Plan1.A.Host/LoadContexts.cs`、`experiments/plan-1/C/src/Plan1.C.Store/Storage.cs`、`T10.cs`、`Transaction.cs` |
| 当前源码 | `HIS.Portal.slnx`、`Directory.Build.props`、`NuGet.config`、`src/HIS.Portal.App/**`、`tests/HIS.Portal.Tests/**`、`README.md` |
| 当前验证记录 | `artifacts/verification/REVIEW-R1-FIXES.md`、`artifacts/verification/VERIFICATION.md`、`artifacts/verification/COMMANDS.md` |

**本轮未做：** 未构建、未运行测试、未启动应用、未重跑 PLAN-1、未生成证书、未访问网络服务、未连接任何数据库、未修改任何既有文件。当前 Git 基线为 `fbd3c44`，工作区存在既有未提交改动（与 A 盘点记录一致）；本文件不改变这些改动。

### 1.2 当前源码/测试事实（用于“现有 → 拟建”映射）

| 事实 | 证据 |
| --- | --- |
| 解决方案只有 App 与 Tests 两个项目 | `HIS.Portal.slnx` |
| App 目标 `net10.0`、x64、Avalonia 12.1.2、Fluent UI 本地引用 | `src/HIS.Portal.App/HIS.Portal.App.csproj:1-46` |
| App 当前直接组合业务模块（Home/Outpatient/WebDemo） | `src/HIS.Portal.App/Infrastructure/Demo/DemoModuleFactory.cs:14-43` |
| 标签身份是 `PageKind + BusinessId`，不是插件路由 | `src/HIS.Portal.App/Navigation/PageKey.cs:6-19`、`PageKind.cs:3-8` |
| 标签去重、退出确认、页面宿主持有逻辑已存在 | `src/HIS.Portal.App/Navigation/TabManager.cs:41-56,77-137,144-157`；`Shell/MainWindow.axaml.cs:258-352,354-385` |
| 宿主仍直接查询合成接诊仓储 | `src/HIS.Portal.App/Shell/MainWindowViewModel.cs:45-65,183-197` |
| 测试直接断言业务模块工厂与业务页面 | `tests/HIS.Portal.Tests/ModuleBoundaryTests.cs:26-39` |
| 测试项目引用 App | `tests/HIS.Portal.Tests/HIS.Portal.Tests.csproj:26-28` |
| 现有自动测试 23 个 `[Fact]` | `tests/HIS.Portal.Tests/*.cs`（本轮计数，未运行） |
| README 记录 R1 后 23/23 自动测试、53/53 发布版自测 | `README.md:1-6`、`artifacts/verification/REVIEW-R1-FIXES.md` |
| 发布产物存在 | `artifacts/publish-r1/win-x64/HIS.Portal.App.exe`（仅存在性核对） |
| 本机 .NET | `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`，版本 `10.0.403`（本轮只读核对，未构建） |

### 1.3 证据等级

| 标记 | 含义 | 用法 |
| --- | --- | --- |
| **S** | 规格/ADR 明确文本 | 作为契约约束，可引用章节 |
| **C** | 当前源码已验证 | 作为现状事实 |
| **X** | PLAN-1 实验证据 | 只作技术可行性，不等于生产验收 |
| **D** | 本设计提案 | 待审查/批准，不是既定 |
| **U** | 未验证/未运行 | 必须保留为门禁或风险 |

### 1.4 关键证据引用与限制

| 结论 | 证据 | 限制（必须随引用） |
| --- | --- | --- |
| A：Avalonia 真实窗口、两个插件私有依赖、可回收 ALC、Tab 挂载/移除 | `experiments/plan-1/A/artifacts/A-host-evidence.json`（8/8）；`A/Plan1.A.Host/LoadContexts.cs:15-122` | 合成插件、合成 TabControl；不是生产 PageHost、不是全部控件、不是生产卸载 |
| B：NuGet 作者签名可区分合法/无签名/坏签名/篡改/非允许发布者/撤销/过期/撤销过期/伪根 | `experiments/plan-1/results/B.json`（9/9）；`experiments/plan-1/B/README.md` | 测试根仅进程内 `CustomRootTrust`；无 RFC3161；无 OS 信任库；撤销是测试策略；仓库签名未验证 |
| C：JSON 快照 + journal + `File.Replace` 在 5 个提交点进程终止后结果可解释 | `experiments/plan-1/results/C.json`（16/16）；`C/src/Plan1.C.Store/Storage.cs:98-115,142-198`；`Transaction.cs:466-537` | 使用 `Process.Kill`，不是断电；同卷 NTFS 合成 store；gen1 为实验种子 |
| T10/T10a/T10b：就绪持久化 + 本进程实例双条件 | `experiments/plan-1/results/C-T10.json`（9/9）；`C/T10-REPORT.md:34-46`；`C/src/Plan1.C.Store/T10.cs:168-262` | `readiness.json` 是旁路模拟；候选 B 未建模；T10b 部分故障为显式注入；无真实 ACL/IO 故障 |
| R5/R6：规格文本一致、PLAN-1-C 证据可收口 | `portal-platform-spec-review-r5.md:6-87`、`r6.md:3-75` | 只批准文本/证据；不批准生产选型、Trial ABI 或正式编码 |
| 当前 M1 可启动、可回归 | `README.md`、`artifacts/verification/REVIEW-R1-FIXES.md`、`artifacts/publish-r1/win-x64/` | 历史记录；本轮未重跑；M1 与业务耦合，不是平台宿主 |

**明确不作为证据的事项：**

- `readiness.json`、`active.json`、`gen-0001.json` 的字段/布局不直接成为生产格式；生产格式见 §6.4。
- 测试证书、测试根、`revocation.json` 不是生产 PKI；生产信任根/撤销分发必须另行建立并验证。
- `Process.Kill` 不是断电；`FileStream.Flush(true)` 只到 `FlushFileBuffers`，没有目录持久化/磁盘缓存丢失证明。
- Win32 `HWND`、`TopLevel.GetTopLevel` 观察不是 Avalonia 生产页面宿主的完整证明；生产仍需真实 PageHost、DPI、多显示器、125% 缩放验收。
- 实验中的 gen1 回退不是生产代际策略；生产恢复只采用 active 与 commit-fence 一致的快照，`.bak` 仅在 generation/fence 一致时可用，否则 fail closed。

---

## 2. 设计基线与不可变约束

### 2.1 ADR 约束

| ADR | 对设计的硬约束 | 设计落点 |
| --- | --- | --- |
| 0001 可信插件与运行模型 | 首期只运行内部签名可信插件；宿主零编译依赖业务插件；ALC 只是加载边界，不是沙箱；签名 ≠ 平台授权 | §3.1、§4、§6.2、§6.6 |
| 0002 自动下载与安全激活 | 独立暂存；校验签名/完整性/依赖/兼容；保留当前版本；空闲且可安全卸载才激活，否则下次启动；健康失败隔离并回滚；离线可用 | §6.6、§6.7、§6.8 |
| 0003 旧访问归插件适配器 | 业务数据库/旧 DLL/业务规则归插件或适配器；宿主无业务 SQL/连接串/业务类型；旧 UI 不兼容则重写，不跨进程窗口嵌入 | §3.5、§4.3、§8.4 |
| 0004 盘点后再选首业务插件 | 首个真实业务插件由可追溯证据和评审决定；平台闭环后才迁移 | §8.5、§9.3 |

### 2.2 D5/D6/D7/D10 设计基线

| 决策 | 本设计采用 | 仍待正式批准/人工决定 |
| --- | --- | --- |
| **D5 包格式** | 官方 NuGet `.nupkg` + Author 签名；验证在解包前；feed/传输信任与签名者信任分离 | 生产 feed 地址/镜像、TLS/代理、是否要求仓库签名、包大小/配额 |
| **D6 发布者信任** | 内部专用根链；发布者身份 = SPKI SHA-256 + `keyId`；双 pin 轮转；已知吊销拒绝；时间证据可注入 | 生产 PKI 所有者/HSM、根轮换周期、撤销分发 SLA、信任配置签署权 |
| **D7 持久化** | 同卷 NTFS JSON 快照 + journal + backup；单写者锁；generation/revision；flush→replace→journal 顺序；损坏/并发恢复 | 生产 store 位置/ACL、保留/配额、断电验收环境与判据、是否引入服务账户 |
| **D10 离线撤销** | 已知吊销拒绝；缺失/过期吊销拒绝新激活；已激活版本仅在站点批准且未过期的离线宽限内继续；到期关闭受影响路由；策略注入 | **站点离线宽限上限、到期受影响路由、可信时钟源、恢复联网条件** |

> D10 的数值/范围不得由实现写入默认值。代码只允许 `IOfflineGracePolicy` 返回站点签名策略；缺失策略 = 不满足条件（失败关闭），不是“默认放行”。

### 2.3 术语分层（不得使用未限定的 `Active`）

沿用 B §1 与 C §2.1，并新增两个设计字段（不是新状态）：

| 层 | 值/字段 | 所有者 |
| --- | --- | --- |
| `VersionState` | `Downloaded`、`Verified`、`Staged`、`PendingActivation`、`Trial`、`Active`、`Retained`、`Rejected`、`Quarantined` | C / Updater |
| `ActivationTransactionState` | `Prepared`、`RunningTrial`、`Committed`、`RollbackPending`、`RolledBack`、`RecoveryFailed` | C / Updater |
| `PluginRuntimeState` | `Discovered`、`Loaded`、`Initialized`、`Started`、`Stopping`、`Stopped`、`Faulted` | B / Runtime |
| `PageLifecycle` | `Created`、`Open`、`Closing`、`Released` | B / Host |
| `PageVisibility` | `Active`、`Inactive` | B / Host |
| `PageEditState` | `Clean`、`Dirty`、`Saving`、`SaveFailed` | B / 页面 |
| `generation`（D） | 版本指针提交代际；只在 T10/T12 指针变化时 +1 | State |
| `revision`（D） | 权威快照写入修订号；任意有效写入 +1 | State |
| `serviceReady`（C） | 事务内布尔；T10a/T12a 持久化（`Committed` 或 `RolledBack`） | State/Updater |

**路由准入的完整条件（D，收口 C §2.4/§6.3 与 B §6.2.2）：**

```text
Allowed =
    snapshot.pluginId == instance.pluginId
 && snapshot.committedActiveVersion == instance.version
 && snapshot.generation == instance.commitGeneration
 && snapshot.transaction.state in { Committed, RolledBack }
 && snapshot.transaction.serviceReady == true
 && snapshot.transaction.routePublication == Published
 && instance.processId == currentProcessId
 && instance.runtimeState == Ready
 && instance.routesPublished == true
 && admissionLease.IsValid
 && snapshot.disabled == false
 && trustAndPolicyStillValid
```

`instance.commitGeneration` 是正式实例启动时读取的 T10/T12 代际；T10a 的 `serviceReady` 写入只增加 `revision`，不改变 `generation`，因此不会让已启动实例失配。`RolledBack` 允许 `serviceReady=true` 是为了让 T12 恢复后的旧版能重新服务；这与 C §2.3 把 `serviceReady` 描述为 `Committed` 内标志存在字面差异，登记为 D-CONF-12，不暗改。

### 2.4 非目标

- 不实现进程外隔离/AppContainer（另立 ADR）。
- 不实现 Web 插件、第三方插件市场、跨平台、真实身份适配器、真实报表/打印。
- 不实现宿主自更新启动器；只定义边界。
- 不定义业务数据迁移脚本；只定义边界与门禁。
- 不选择首个真实业务插件。
- 不把 PLAN-1 实验代码提升为生产代码；只能参考其协议与失败经验。

---

## 3. 目标架构与工程边界

### 3.1 拟建工程与依赖方向

**已存在（保持原样到对应切片）：**

- `src/HIS.Portal.App`：M1 演示宿主，含业务模块；作为壳来源与回归基线，平台稳定后由评审决定归档/删除。
- `tests/HIS.Portal.Tests`：xunit，23 个测试；当前与 App 业务耦合。
- `third_party/AvaloniaFluentUI`：本地 Fluent UI 副本；Host 继续引用。
- `experiments/plan-1`：实验，不进入解决方案/发布。

**拟建（名称可评审调整，语义不变）：**

| 工程 | 类型 | 职责 | 允许引用 | 禁止引用 |
| --- | --- | --- | --- | --- |
| `src/HIS.Portal.SDK` | 类库 | 插件面契约：Manifest 模型、`IPlugin`、页面/会话/能力/事件/通知/错误、`PageKey`、能力目录、`ManifestValidator` | 仅 BCL | Avalonia、Host、Runtime、Updater、State、业务程序集 |
| `src/HIS.Portal.SDK.Packaging` | 类库 | 宿主/更新器面契约：包身份、验证结果、信任/撤销/离线策略接口、Trial/Activation/Stop 端口、状态 DTO | SDK、BCL | Avalonia、Host、Runtime、Updater、业务程序集 |
| `src/HIS.Portal.UI.Avalonia` | 类库 | Avalonia 页面展示契约：`IAvaloniaPluginPageFactory`、`CreateView` | SDK、Avalonia | Host、Runtime、Updater、业务程序集 |
| `src/HIS.Portal.State` | 类库 | D7 权威状态：布局、锁、generation/revision、快照/journal/备份、恢复 | SDK.Packaging、BCL | Avalonia、Host、Runtime、Updater、业务程序集 |
| `src/HIS.Portal.Packaging` | 类库 | NuGet Author 签名验证、内部链 + SPKI pin、撤销、时间、安全解包、包导入/导出 | SDK、SDK.Packaging、官方 `NuGet.Packaging`、`System.Security.Cryptography.Pkcs`、BCL | Avalonia、Host、Runtime、Updater、业务程序集 |
| `src/HIS.Portal.Updater` | 类库 | 下载、验证、暂存、T10/T10a/T10b/T12 编排、隔离/重试/禁用、离线策略应用 | SDK、SDK.Packaging、State、Packaging | Avalonia、Host、Runtime、业务程序集 |
| `src/HIS.Portal.Runtime` | 类库 | 发现、ALC、生命周期、Trial 实例、权限执行、事件/通知/存储、租约、路由闸门、实例登记 | SDK、SDK.Packaging、State | Avalonia、Host、Updater、业务程序集 |
| `src/HIS.Portal.Host` | WinExe | 壳、标签、导航、会话 UI、通知中心、设置、诊断、插件管理 UI、组合根、单实例 | SDK、UI.Avalonia、Runtime、Updater | `HIS.Portal.App`、`plugins/**`、任何业务程序集、Oracle/DB 客户端 |
| `src/HIS.Portal.Launcher`（后续，未建） | WinExe | 宿主更新替换；独立状态文件 | 仅自身/启动器契约 | 插件 store、Runtime、业务程序集 |
| `tests/HIS.Portal.Tests.Unit` | 测试 | 纯单元：Manifest、PageKey、页面状态、会话、策略、状态机 | SDK/State/Runtime/Updater | 不启动桌面 |
| `tests/HIS.Portal.Tests.Integration` | 测试 | 真实 ALC、Host、State、Packaging、Updater 集成 | 全部平台工程 + fixtures | 业务程序集 |
| `tests/HIS.Portal.Tests.Acceptance` | 测试/脚本 | 子进程故障注入、恢复矩阵、桌面 smoke | 平台 + TestDriver | 生产环境 |
| `tests/HIS.Portal.TestDriver` | 控制台 | 子进程承载：执行场景、在故障点终止/失败 | 平台工程 | 不发布 |
| `tests/fixtures/HIS.Portal.Fixtures.Neutral.V1/V2` | 类库 | 中性插件 v1/v2；无 HIS 业务类型/患者数据 | SDK、UI.Avalonia、Avalonia | Host/Runtime/Updater |
| `tools/HIS.Portal.PackageTool` | 控制台 | 打包/签名/验证/检查测试向量 | Packaging/SDK | 不发布到客户端 |

**依赖图（生产）：**

```text
Host ───────────────► SDK + UI.Avalonia
  │
  ├──────────────────► Runtime ─────► SDK + SDK.Packaging + State
  │                        │
  │                        └────────► State ─────► SDK.Packaging
  │
  └──────────────────► Updater ─────► SDK + SDK.Packaging + State + Packaging

UI.Avalonia ─────────► SDK + Avalonia
Packaging ───────────► SDK + SDK.Packaging + NuGet 官方库
Plugin ──────────────► SDK + UI.Avalonia + Avalonia（不引用 Host/Runtime/Updater）
```

**关键端口方向（避免 Updater→Runtime 反向引用）：** `SDK.Packaging` 定义 `IPluginTrialHost`、`IPluginActivationHost`、`IPluginStopGate`、`IRouteGate`、`IPackageVerifier` 等端口；Runtime/State/Packaging 实现；Host 在组合根注入。Updater 只依赖端口，不引用 Runtime。这样满足 B §2.1 的 Updater 依赖方向，同时实现 C §6.1 的“更新器通过 Runtime 停用协议取得同一租约”。`IAuthoritativeStateStore` 由 State 提供，Updater/Runtime 直接引用 State（不是端口反向）。

### 3.2 进程、部署与隔离

| 项 | 设计 |
| --- | --- |
| 进程模型 | 首期单进程：Host 内加载 Runtime/Updater；插件进程内（ADR-0001）。ALC 不是安全沙箱。 |
| 单实例 | 命名 Mutex + 激活通道；第二实例不得写 store；维护工具必须获取同一 store 锁。 |
| 安装目录 | 只读；Host 不写 EXE 目录；不覆盖运行中文件。 |
| 机器信任目录 | `%PROGRAMDATA%\HIS.Portal\trust\`：`trust.json`、`trust.cms`、`revocation.json`、`revocation.cms`、`site-policy.json`、`site-policy.cms`；管理员安装，普通用户只读。 |
| 用户 store | 默认 `%LOCALAPPDATA%\HIS.Portal\store\`：`active.json`、`journal.jsonl`、`versions/`、`packages/`、`data/`、`quarantine/`；普通用户可写，但包必须通过签名验证才可加载。 |
| 插件数据 | `store/plugins/<id>/data/`；`IPluginStorage` 命名空间隔离；不得写包目录/安装目录；配额待政策。 |
| 日志/审计 | `%LOCALAPPDATA%\HIS.Portal\logs\`、`audit\`；JSONL；脱敏；哈希链；保留期待政策。 |
| WebView2 | 后续 Web 插件才启用；profile 继续放 LocalAppData（现有 `WebViewProfile.cs:10-31` 可作为参考，不直接复制到平台首片）。 |
| 网络 | Host 无业务网络；Updater 只访问受控 HTTPS feed；插件网络由插件自己/适配器负责，宿主不代理业务令牌。 |
| 权限 | 普通用户运行；插件安装/信任配置/策略更新需要管理员；不要求管理员运行宿主。 |
| 发布 | `win-x64`、self-contained 或 framework-dependent 由部署政策定；首期按现有 `net10.0`/x64；不做单文件/AOT（现有 `PublishAot=false` 保持）。 |

> **部署模型待人工决定：** 每用户 store vs 机器级 store + 服务账户。设计默认前者（无需服务），但信任/策略在 ProgramData；若站点要求共享安装，State 抽象不变，仅根路径与 ACL 改变。
>
> **同用户篡改边界：** 每用户 store 对当前用户可写，因此**不把同用户视为安全边界**。该用户可以篡改 `active.json`/`commit-fence`/选择器，从而**改变宿主尝试选择/加载的合格版本**，或使恢复失败/拒绝服务；但任何加载/激活仍必须重新验证包签名、链/pin、撤销、站点策略、依赖与兼容性，**这些检查不能因选择器被改而绕过**。若站点要求抵抗本地用户篡改（包括版本选择操纵/降级/拒绝服务），必须采用机器级 store + 受限服务账户（人工政策）。

### 3.3 宿主零业务的定义与门禁

“零业务”必须是可自动验证的：

1. Host/Runtime/SDK/State/Packaging/Updater 的 `csproj`/`project.assets.json` 不含 `plugins/**`、`HIS.Plugins.*`、`HIS.Portal.App`。
2. 输出程序集不含 `HIS.Portal.Modules.*`、`VisitRecord`、`IVisitRepository`、`PageKind.Visit*`、`DemoModuleFactory`。
3. 源码/资源不含 `Oracle`、`OraOLEDB`、`Data Source=`、`User Id=`、`Password=`、业务路由字面量（白名单仅测试/迁移映射）。
4. Host/Runtime 不引用 Oracle/SQL Server/Npgsql/EF 等数据访问包；Updater 的 `HttpClient` 只允许 feed 客户端，且 URL 白名单。
5. 删除 `plugins/` 后 Host 必须能启动并显示空工作区。
6. 测试 fixture/`experiments/**` 不进入发布目录。

门禁实现见 §8.2 G1–G16。

### 3.4 全部业务页在标签内、宿主无业务与数据库

- Host 只承载 **插件路由** 与 **宿主壳页**（欢迎/空工作区/设置/诊断/插件管理）。壳页无业务数据、无仓储、无查询。
- 所有插件页面通过 `IAvaloniaPluginPageFactory.CreateView` 返回未挂载 `Control`，Host 的 `PageHost` 挂载；插件不得创建 `Window`/`TopLevel`/托盘/模态框（B §6.2）。
- 现有 Home/Outpatient/WebDemo 页面迁出 Host：作为 `sample.demo` fixture 或删除；不得把 `VisitRecord`/`IVisitRepository` 带入 Host。
- 宿主无数据库连接、无 Oracle 客户端、无业务 SQL；旧访问只在插件专属适配器（ADR-0003）。
- 旧门户菜单/组件/参数映射只存在于插件或迁移配置；Host 只接受 `pluginId/routeId/instanceKey`（B §4.3）。

### 3.5 旧访问边界

| 旧能力 | 平台边界 | 验收 |
| --- | --- | --- |
| Oracle/HTTP 旧访问（CAP-DATA-001） | 插件专属适配器；宿主无 SQL/连接串/令牌 | G4/G11；Host 发布包无 Oracle/DB 包 |
| 旧 .NET/WinForms DLL（CAP-COMP-002） | 不兼容 UI 重写；非 UI 旧调用由适配器承接（进程内/外另评） | 宿主无 WinForms/DevExpress 引用 |
| VB6/COM（CAP-COMP-001） | UI 重写；不注册 COM、不重父化窗口 | 宿主无 `regsvr32`/COM 对象 |
| 报表 DLL（CAP-COMP-004） | 平台报表能力或插件适配器；不传连接串 | 审计、鉴权、无连接串 |
| `WM_COPYDATA`（CAP-MSG-001） | 旧桥只翻译；新入口认证/授权/审计 | 伪造/越权消息拒绝 |
| 旧哈希/覆盖更新（CAP-UPD-002/003） | 不复用；新包/版本/签名/回滚 | 不覆盖运行中文件 |

---

## 4. 现有项目 → 拟建项目：入口与类型边界

### 4.1 工程级映射

| 现有 | 拟建 | 动作 | 说明 |
| --- | --- | --- | --- |
| `HIS.Portal.App`（WinExe） | `HIS.Portal.Host`（WinExe） | **移植壳，不引用 App** | 复制/改写 `TabManager`、`PageHost`、退出确认、诊断、Fluent 样式；App 冻结为 M1 基线 |
| `HIS.Portal.App/Navigation/TabManager.cs` | `Host/Navigation/HostTabManager.cs` | 移植并泛化为 `IHostPage` | 去掉 `PageKind`/`PageDocument` 业务依赖；去重、激活、关闭、退出顺序保留 |
| `HIS.Portal.App/Navigation/PageKey.cs` | `SDK/Routing/PageKey.cs` | **新类型**，不复用旧类型 | `PluginId + RouteId + InstanceKey`；旧 `Kind+BusinessId` 删除 |
| `HIS.Portal.App/Navigation/PageKind.cs` | 删除（Host） | 不迁移 | 业务枚举不得进入平台 |
| `HIS.Portal.App/Navigation/PageRegistry.cs`、`Contracts/IModuleFactory.cs`、`IPageModule.cs` | Runtime `PluginPageFactoryRegistry` + SDK `IPluginPageFactory` | 替换 | 页面创建由插件工厂提供，Host 不组合业务模块 |
| `HIS.Portal.App/Navigation/PageDocument.cs`、`WorkspacePage.cs` | Host `HostPage`/`HostPageViewModel` + SDK `IPluginPage` | 拆分 | Host 管生命周期/可见性；插件管编辑状态/保存/释放 |
| `HIS.Portal.App/Infrastructure/Demo/DemoModuleFactory.cs` | `tests/fixtures/sample.demo`（或删除） | 迁出 | 不得成为 Host 组合根 |
| `HIS.Portal.App/Modules/Home|Outpatient|WebDemo` | fixture/样例插件 | 迁出 | 业务页/合成数据不进 Host |
| `HIS.Portal.App/Contracts/IVisitRepository.cs`、`VisitRecord.cs` | 样例插件/适配器 | 迁出 | Host 无业务仓储 |
| `HIS.Portal.App/Infrastructure/Nest/NestApiCacheCandidate.cs` | 删除出 Host | 删除 | 只是调查证据；不得成为宿主依赖 |
| `HIS.Portal.App/Diagnostics/RuntimeDiagnostics.cs` | Host `Diagnostics` + Runtime `PluginDiagnostics` | 拆分 | 页面/插件/ALC/句柄计数；导出 JSON |
| `HIS.Portal.App/Diagnostics/SelfTestRunner.cs` | Host `SelfTest`（中性场景）+ fixture 测试 | 重写 | 业务自测留在 M1 或 fixture；平台自测只验证中性插件 |
| `HIS.Portal.App/Infrastructure/Platform/WebViewProfile.cs` | 后续 Host Web 容器 | 暂不迁移 | 首片不做 Web 插件；保留隔离经验 |
| `tests/HIS.Portal.Tests` | `Tests.Unit`/`Integration`/`Acceptance` | 拆分/重写 | 现有 23 个测试中业务断言迁到 fixture 测试 |
| `third_party/AvaloniaFluentUI` | 保持 | 继续引用 | 上游不修改 |

### 4.2 关键入口（拟建）

| 入口 | 责任 | 说明 |
| --- | --- | --- |
| `Host/Program.cs` | 解析 `--no-plugins`、`--safe-mode`、`--self-test`、`--store-root`；单实例；构建 `HostBootstrapper`；启动 Avalonia | 对应现有 `Program.cs:5-15` |
| `Host/App.axaml.cs` | 创建 `HostShellWindow`；不创建业务仓储 | 对应现有 `App.axaml.cs:16-37` |
| `Host/Bootstrap/HostBootstrapper.cs` | 组合 State/Packaging/Updater/Runtime/Session/Navigation/Diagnostics | 唯一组合根；禁止业务类型 |
| `Host/Bootstrap/RecoveryRunner.cs` | 启动前读取 store，执行恢复/冷启动/T10a/T10b 续作 | 恢复失败不阻止 Host 启动；目标插件禁用 |
| `Host/Shell/HostShellWindow.axaml.cs` | 标签、PageHost、退出确认、通知中心 | 移植 `MainWindow.axaml.cs:258-352,354-385` 的行为 |
| `Host/Navigation/NavigationService.cs` | 所有入口（菜单/深链/跨插件/恢复标签）统一鉴权、去重、路由闸门 | 对应 B §4.2/§8.1 |
| `Host/Session/SessionManager.cs` | 会话快照、过期冻结、重认证、身份封存 | 对应 B §7.1 |
| `Host/Plugins/PluginManagerViewModel.cs` | 安装/更新/回滚/隔离/诊断 UI | 不直接读写文件，调用 Updater |
| `Runtime/Loading/PluginLoadContext.cs` | 可回收 ALC；共享/私有解析 | 参考 `experiments/.../LoadContexts.cs:15-122`，生产重写 |
| `Runtime/Loading/PluginLoader.cs` | 只加载已验证版本目录；入口类型/契约检查 | 不信任 Manifest 路径 |
| `Runtime/Lifecycle/PluginInstanceRegistry.cs` | 当前进程实例登记；代际/版本/Ready | T10a 双条件 |
| `Runtime/Routing/RouteGate.cs` | 路由资格判定；所有导航入口共用 | §2.3 条件 |
| `Runtime/Leases/PluginLeaseService.cs` | 单写者操作租约、后台工作/资源租约、停用门 | 与 Updater 共享 |
| `Runtime/Trial/TrialHost.cs` | 候选 A：trial ALC/实例、受限上下文、健康 | 不含正式权限 |
| `Runtime/Activation/ActivationHost.cs` | 正式实例冷启动/停止/禁用；serviceReady 配合 | T10a/T10b |
| `State/AuthoritativeStateStore.cs` | 读/提交/恢复；锁；generation/revision | §6.4 |
| `Packaging/PackageVerifier.cs` | Author 签名、链、pin、撤销、时间、内容完整性 | §6.2/§6.3 |
| `Packaging/PackageImporter.cs` | 安全解包、版本目录固化、包哈希 | §6.3 |
| `Updater/PluginUpdater.cs` | 下载/验证/暂存/激活/回滚/隔离 | §6.6 |
| `tools/HIS.Portal.PackageTool/Program.cs` | 打包/签名/验证/检查 | 测试向量/运维 |

### 4.3 类型边界：已存在 / 拟建

| 类型/成员 | 现状 | 目标 | 边界规则 |
| --- | --- | --- | --- |
| `PageKey` | `record struct(PageKind, string)`（C） | `readonly record struct(PluginId, RouteId, InstanceKey)`（D） | 版本不进 Key；InstanceKey 用 `OrdinalIgnoreCase` 比较，显示保留原值 |
| `PageKind` | 业务枚举（C） | 删除 | 不得进入 SDK/Host/Runtime |
| `IWorkspacePage` | Host 页面接口（C） | 拆为 SDK `IPluginPage` + Host `IHostPage` | 插件不引用 Host 类型 |
| `IWorkspacePageViewModel` | 含 `IsDirty/SaveAsync/DiscardChanges/Release`（C） | SDK `IPluginPage` 的 `EditState/HasUnsavedChanges/SaveAsync/DiscardAsync/ReleaseAsync` | `SaveFailed` 必须保留草稿 |
| `TabManager` | 具体类，接受 `IWorkspacePage`（C） | `HostTabManager`，接受 `IHostPage` | 去重/激活/关闭/退出顺序不变 |
| `RuntimeDiagnostics` | 页面/WebView 计数（C） | `HostDiagnostics` + `PluginDiagnostics` | 诊断不含患者数据/令牌/连接串 |
| `IModuleFactory/IPageModule` | 业务模块组合（C） | 删除 | 由 Manifest 路由 + `IPluginPageFactory` 替代 |
| `IVisitRepository/VisitRecord` | 业务仓储/模型（C） | 样例插件/适配器 | Host 零引用 |
| `IPlugin` | 规格草案（S） | SDK 实现 | 入口类型必须实现；生命周期语义按 B §5 |
| `IPluginTrial`（D） | B 未定 | `SDK` 新接口 | 候选 A 要求实现；ABI 在 S5 后冻结 |
| `IPluginContext` | 规格草案（S） | SDK 实现 | 不含 `IServiceProvider`/窗口/令牌/连接串 |
| `IAvaloniaPluginPageFactory` | 规格草案（S） | UI.Avalonia 实现 | 返回未挂载 `Control`；Host 挂载 |
| `IAuthoritativeStateStore` | 无 | State 实现 | 读写原子快照；不暴露文件路径给插件 |
| `IPackageVerifier` | 无 | Packaging 实现 | 先验证后解包；结果含原因码/签名者/pin/撤销/时间 |
| `IPluginTrialHost` | 无 | Runtime 实现 | 只接受已验证包；受限上下文 |
| `IPluginActivationHost` | 无 | Runtime 实现 | 正式实例冷启动；T10a/T10b |
| `IPluginStopGate` | 无 | Runtime 实现 | Updater 获取同一租约 |
| `IRouteGate` | 无 | Runtime 实现 | 所有导航入口共用 |

### 4.4 关键契约草案（名称可调，语义冻结）

```csharp
// SDK: plugin-facing
public interface IPlugin
{
    ValueTask InitializeAsync(IPluginContext context, CancellationToken ct);
    ValueTask StartAsync(CancellationToken ct);
    IPluginPageFactory CreatePageFactory();
    ValueTask<StopReadiness> CanStopAsync(CancellationToken ct);
    ValueTask StopAsync(CancellationToken ct);
}

public interface IPluginTrial
{
    ValueTask InitializeTrialAsync(ITrialPluginContext context, CancellationToken ct);
    ValueTask<PluginHealthResult> CheckHealthAsync(IPluginHealthContext context, CancellationToken ct);
    ValueTask ReleaseTrialAsync(CancellationToken ct);
}

public interface IPluginPage
{
    PageKey Key { get; }
    string Title { get; }
    bool CanClose { get; }
    PageEditState EditState { get; }
    bool HasUnsavedChanges { get; }
    event EventHandler? EditStateChanged;
    event EventHandler<PageCloseRequestedEventArgs>? CloseRequested;
    ValueTask OnActivatedAsync(CancellationToken ct);
    ValueTask OnDeactivatedAsync(CancellationToken ct);
    ValueTask<bool> SaveAsync(CancellationToken ct);
    ValueTask DiscardAsync(CancellationToken ct);
    ValueTask ReleaseAsync(CancellationToken ct);
}

// UI.Avalonia
public interface IAvaloniaPluginPageFactory : IPluginPageFactory
{
    Control CreateView(IPluginPage page); // UI thread; unmounted; no Window/TopLevel
}

// SDK.Packaging: host/updater-facing ports
public interface IPackageVerifier
{
    ValueTask<PackageVerificationResult> VerifyAsync(
        PackageVerificationRequest request, CancellationToken ct);
}

public interface IPackageImporter
{
    ValueTask<StagedPackage> ImportAsync(
        VerifiedPackage package, string storeRoot, string txnId, CancellationToken ct);
}

public interface IPluginTrialHost
{
    ValueTask<TrialResult> RunTrialAsync(TrialRequest request, CancellationToken ct);
    ValueTask ReleaseTrialAsync(TrialResult trial, CancellationToken ct);
}

public interface IPluginActivationHost
{
    ValueTask<FormalStartResult> StartCommittedAsync(FormalStartRequest request, CancellationToken ct);
    ValueTask StopAsync(PluginInstanceId instance, CancellationToken ct);
    ValueTask DisableAsync(string pluginId, string reasonCode, CancellationToken ct);
}

public interface IPluginStopGate
{
    ValueTask<IPluginStopLease> AcquireAsync(string pluginId, CancellationToken ct);
}

public interface IRouteGate
{
    RouteEligibility Check(PageKey key);
}
```

> `IPluginTrial` 是 B §6.2.2 留待选择的两条路径之一；本设计选“独立接口 + 候选 A”，要求入口类型实现它；未实现时激活拒绝 `TrialContractMissing`。这是 ABI 决定，不修改 B 的语义。

### 4.5 类型清单与归属（拟建，名称可评审）

| 程序集/命名空间 | 类型 | 归属 | 已存在/拟建 |
| --- | --- | --- | --- |
| `HIS.Portal.SDK.Manifest` | `PluginManifest`、`RouteManifest`、`SdkRange`、`RuntimeTarget`、`PluginDependency`、`ManifestValidator`、`ManifestValidationResult` | SDK | 拟建 |
| `HIS.Portal.SDK.Plugins` | `IPlugin`、`IPluginTrial`、`IPluginContext`、`ITrialPluginContext`、`IPluginPageFactory`、`IPluginPage`、`IPluginHealthContext`、`PluginHealthResult`、`StopReadiness` | SDK（插件面） | 拟建 |
| `HIS.Portal.SDK.Routing` | `PluginId`、`RouteId`、`InstanceKey`、`PageKey`、`RouteRequest`、`NavigationResult`、`RouteEligibility` | SDK | 拟建；替代现有 `PageKey/PageKind` |
| `HIS.Portal.SDK.Sessions` | `ISessionContext`、`SessionState`、`SessionChangedEventArgs` | SDK | 拟建 |
| `HIS.Portal.SDK.Capabilities` | `CapabilityCatalog`、`AuthorizationRequest/Decision`、`ApprovalRequest/Result`、`IAuthorizationService`、`IApprovalService` | SDK | 拟建 |
| `HIS.Portal.SDK.Events` | `IEventBus`、`EventEnvelope<T>`、`EventDataClass`、`IDisposable` 订阅 | SDK | 拟建 |
| `HIS.Portal.SDK.Notifications` | `INotificationService`、`NotificationRequest`、`NotificationId`、`NotificationUpdate/Completion` | SDK | 拟建 |
| `HIS.Portal.SDK.Storage/Work` | `IPluginStorage`、`IBackgroundWorkRegistry`、`IPluginResourceRegistry` | SDK | 拟建 |
| `HIS.Portal.SDK.Errors` | `PluginError`、稳定错误码常量 | SDK | 拟建 |
| `HIS.Portal.UI.Avalonia` | `IAvaloniaPluginPageFactory`、`CreateView` | UI 契约 | 拟建 |
| `HIS.Portal.SDK.Packaging` | `PackageIdentity`、`SignerIdentity`、`PackageVerificationRequest/Result`、`IPackageVerifier`、`IPackageImporter`、`ITrustPolicyProvider`、`IRevocationPolicy`、`IOfflineGracePolicy`、`IPluginTrialHost`、`IPluginActivationHost`、`IPluginStopGate`、`IRouteGate` | 宿主/更新器端口 | 拟建 |
| `HIS.Portal.State` | `AuthoritativeStateStore`、`PluginStateSnapshot`、`VersionEntry`、`TransactionState`、`StateCommitRequest/Result`、`RecoveryReport`、`StoreLayout`、`DurableFile` | State | 拟建；参考实验但不复用实验格式 |
| `HIS.Portal.Packaging` | `NuGetAuthorSignatureVerifier`、`ChainTrustEvaluator`、`PinnedPublisherPolicy`、`RevocationPolicy`、`TimeEvidence`、`SafePackageExtractor`、`PackageImporter` | Packaging | 拟建 |
| `HIS.Portal.Updater` | `PluginUpdater`、`UpdateCheck`、`ActivationTransaction`、`QuarantineStore`、`OfflinePolicyEvaluator` | Updater | 拟建 |
| `HIS.Portal.Runtime` | `PluginLoadContext`、`PluginLoader`、`PluginInstanceRegistry`、`PluginLeaseService`、`TrialHost`、`ActivationHost`、`RouteGate`、`RouteCommitBoundary`、`PluginDiagnostics` | Runtime | 拟建；ALC 参考实验重写 |
| `HIS.Portal.Host` | `HostBootstrapper`、`RecoveryRunner`、`HostShellWindow`、`HostTabManager`、`HostPage`、`NavigationService`、`SessionManager`、`PluginManagerViewModel`、`HostDiagnostics` | Host | 拟建；部分行为来自现有 App |
| 现有 `HIS.Portal.Navigation.*` | `PageKey`、`PageKind`、`TabManager`、`PageDocument`、`PageRegistry`、`NavigationCatalog` | App（M1） | **已存在**；不进入平台 |
| 现有 `HIS.Portal.Contracts/Demo` | `IVisitRepository`、`VisitRecord`、`DemoModuleFactory`、`IModuleFactory`、`IPageModule` | App（M1） | **已存在**；迁出/删除，不进 Host |

### 4.6 差距表（现状 → 目标 → 缺口 → 任务）

| 差距 ID | 现状/证据 | 目标 | 缺口与风险 | 任务 | 验收 | 状态 |
| --- | --- | --- | --- | --- | --- | --- |
| GAP-01 宿主业务耦合 | `DemoModuleFactory.cs:14-43`；`PageKey`/`PageKind`；`IVisitRepository` | Host 零业务 | 业务类型/仓储/页面进入宿主会破坏 ADR-0001/0003 | P2-010/012/091 | G1–G4/G11 | 设计 |
| GAP-02 无插件 SDK | 解决方案只有 App/Tests | 插件面契约 | 无 Manifest/页面/会话/能力契约 | P2-020 | 独立 fixture 编译 | 设计 |
| GAP-03 无 Avalonia UI 契约 | `IPageModule` 直接组合 View | 未挂载 Control 契约 | 插件视图无法交给宿主 | P2-021 | 视图挂载/关闭 | 设计 |
| GAP-04 无 Runtime/ALC | 现有代码无插件加载 | 可回收 ALC/生命周期 | 默认上下文不可卸载；类型身份冲突 | P2-050/053 | 双版本/卸载观察 | 设计 |
| GAP-05 无生产状态 | 只有实验 JSON | 快照/journal/备份/锁/恢复 | 无权威指针/代际/损坏恢复 | P2-040..044 | ST-001..046 | 设计 |
| GAP-06 无包/信任 | 旧哈希不是签名；无验证器 | NuGet Author + 链 + pin | 坏包/伪根/篡改无法拒绝 | P2-030/031 | PKG-001..020 | 设计 |
| GAP-07 无撤销/离线 | C 只给建议 | 已知吊销/过期/宽限策略 | 医疗连续性与撤销风险未定 | P2-032/080 | SEC-021/022/030 | 设计（政策未决） |
| GAP-08 无更新/回滚 | 旧覆盖式更新 | T10/T10a/T10b/T12 | 半更新/无法回滚 | P2-070/071/072 | UP-100..108 | 设计 |
| GAP-09 无会话/权限/审计 | 现有 M1 无真实会话 | 四层权限/冻结/审计 | 越权/过期丢草稿 | P2-060/061 | RT-012/SEC-010 | 设计 |
| GAP-10 无租约/停用门 | TabManager 只关页 | 操作/工作/资源租约 | 更新强行关页/半停用 | P2-062 | UP-011/012/RT-020 | 设计 |
| GAP-11 无路由闸门/实例登记 | `TabManager.Find` 仅去重 | 统一闸门 | serviceReady=false 仍可打开 | P2-063 | UP-101/102 | 设计 |
| GAP-12 无审计 sink | 仅 `RuntimeDiagnostics` 文本 | JSONL+哈希链 | 授权/回滚不可追溯 | P2-061/082 | G16 | 设计 |
| GAP-13 无架构门禁 | 只有人工约定 | G1–G16 | 业务类型/DB/实验漏入发布 | P2-010/091 | RG-1/3 | 设计 |
| GAP-14 测试业务耦合 | `ModuleBoundaryTests.cs:26-39` | 单元/集成/验收分层 | 平台回归被业务断言绑架 | P2-013/090 | 分层测试 | 设计 |
| GAP-15 无中性 fixture | 无 `sample.neutral` | v1/v2 独立打包 | 无法证明宿主未重编 | P2-030/090 | v1/v2 端到端 | 设计 |
| GAP-16 无安装/ACL | 现有发布 zip | 安装器/目录/ACL | 普通用户权限/信任目录 | P2-100 | RG-4 | 设计 |
| GAP-17 无断电证据 | PLAN-1 仅 Process.Kill | 断电验收 | 生产一致性未证 | P2-101 | PL-001..008 | **阻断** |
| GAP-18 无生产 PKI | 测试根仅进程内 | 生产根/签发/撤销 | 生产信任未建立 | P2-102 | PKG-100 | **阻断** |
| GAP-19 无业务证据 | A §9.3 现场缺失 | 首业务插件证据 | 不能选首个真实业务 | P2-104 | ADR-0004/A §8 | **另设** |
| GAP-20 无宿主启动器 | 现有外部启动器 | 宿主更新分离 | 宿主/插件更新互相覆盖 | P2-105 | RG-4 | 后续 |
| GAP-21 旧访问/DB 边界 | 旧客户端直连 Oracle | 插件适配器 | 宿主可能残留连接串/SQL | P2-091 | G4/G11 | 设计 |
| GAP-22 无运维手册 | 无回滚/吊销 runbook | 安装/回滚/吊销/审计 | 现场无法处置 | P2-103 | RG-4 | 设计 |

---

## 5. 薄切片顺序、任务与依赖

### 5.1 切片总览

| 切片 | 目标 | 关键交付 | 依赖 | 停点 |
| --- | --- | --- | --- | --- |
| **S0** 空宿主与骨架 | 无插件可启动、零业务、门禁可用 | 全部生产工程空骨架 + **P2-014 共享契约 stub**；G1–G5；单实例；空工作区 | 设计批准；**不依赖 S1+ 的 SDK 行为、中性 fixture 或业务代码** | 空宿主不启动/含业务类型 → 不进入 S1 |
| **S1** 包格式与验证器 | 签名包可被区分，先验证后解包 | `PackageTool`；测试 PKI；9+ 向量；安全解包 | S0（含 **P2-014 共享契约**） | 任一坏包被接受 → 停 |
| **S2** 权威状态 | D7 生产快照/journal/恢复 | State；提交/恢复/并发；崩溃 harness | S0（含 **P2-014 共享契约**；可并行 S1） | 损坏自动回退未验证版本 → 停 |
| **S3** 运行时与标签 | 签名中性插件进入标签、草稿、释放 | Runtime ALC/生命周期；Host PageHost；PageKey 去重 | S1 + S2（**P2-043/044 恢复验收完成**） | 类型身份/重复标签/释放残留 → 停 |
| **S4** 会话、权限、租约 | 四层权限、冻结、停用门 | Session/Permission/Audit；lease；route gate | S3 | 未授权可打开/会话过期丢草稿 → 停 |
| **S5** 更新与 Trial A | T10/T10a/T10b/T12、serviceReady | Updater；Trial A；实例门；回滚 | S4 | `serviceReady=false` 却放行 → 停 |
| **S6** 撤销、离线、审计 | D10 seam、双 pin、密钥生命周期 | 策略/撤销/时间；审计加固 | S5 | 已知吊销仍激活/缺失策略默认放行 → 停 |
| **S7** 中性 v1/v2 闭环 | v2 更新/失败/回滚/移除 | E2E；门禁 G6–G16；发布 | S6 | 宿主重编才能更新/发布含 fixture → 停 |
| **S8** 发布硬化 | 安装/ACL/断电计划/运维 | 安装器；ACL；断电验收计划；手册 | S7 | 生产政策未批 → 只到发布候选，不进生产 |

**执行顺序：** `S0 → (S1 ∥ S2) → S3 → S4 → S5 → S6 → S7 → S8`。每个切片结束都必须保持“可启动、可回归、可停止”；不得以“下个切片再修”为由合并未验证的 T10/T10a 门禁。

### 5.2 任务表（ID、依赖、验收）

> 状态列中“设计”表示本文件已定义；“未开工”表示批准后才可创建源码。**本轮不创建任何任务代码。**

| ID | 切片 | 任务 | 输出 | 依赖 | 验收 | 状态 |
| --- | --- | --- | --- | --- | --- | --- |
| P2-001 | S0 | 设计基线与冲突登记 | 本文件 | — | ChatGPT 审查通过；冲突有编号 | 设计 |
| P2-002 | S0 | 设计任务图静态校验（D-TOPO） | 由 §5.2 任务表生成依赖校验报告 | P2-001 | 43 ID 唯一；依赖存在；无后向边；S0 不依赖 S1+；S1/S2 共用 P2-014；Runtime 依赖 S2 恢复验收；不手写任务图 | 设计 |
| P2-010 | S0 | 解决方案骨架与门禁 | 全部生产工程空骨架 + 依赖引用 + G1–G5 脚本 | P2-002 | 解决方案构建；Host 无业务引用；空工程不引用业务 | 未开工 |
| P2-014 | S0 | 共享契约基线（S1/S2 共用前置） | SDK/State/Packaging 的 DTO/接口 stub（无行为、无插件加载） | P2-010 | S1/S2 可并行引用；不要求 fixture/SDK 行为；契约可编译 | 未开工 |
| P2-011 | S0 | 空宿主与单实例 | `Program`/`App`/`HostBootstrapper`；命名 Mutex | P2-010 | `plugins/` 为空可启动；第二实例不建第二主窗 | 未开工 |
| P2-012 | S0 | 壳移植 | `HostTabManager`/`PageHost`/退出确认/诊断 | P2-011 | 标签打开/激活/关闭/退出取消通过；无 `PageKind` | 未开工 |
| P2-013 | S0 | 测试分层与基线 | Unit 项目；现有测试迁移清单 | P2-010 | 基线测试可运行；业务断言只列迁移清单，不在 S0 创建 fixture/SDK 行为 | 未开工 |
| P2-020 | S1 | SDK 契约 v0 | Manifest/Plugin/Page/Session/Capability/Error/PageKey | P2-014 | 纯 BCL；无 Avalonia/Host 引用 | 未开工 |
| P2-021 | S1 | UI.Avalonia 契约 | `IAvaloniaPluginPageFactory` | P2-020 | 独立插件可编译；返回未挂载 Control | 未开工 |
| P2-022 | S1 | Manifest 校验器 | `ManifestValidator` + 负例 | P2-020 | 未知字段/路径/版本/依赖/路由被拒 | 未开工 |
| P2-030 | S1 | 测试 PKI 与向量 | `PackageTool`、证书生成、向量包 | P2-022 | 合法/无签名/坏签名/篡改/非允许/撤销/过期/撤销过期/伪根 | 未开工 |
| P2-031 | S1 | Author 签名与信任验证 | `PackageVerifier`（CMS/链/SPKI pin） | P2-030 | 先验证后解包；失败码稳定 | 未开工 |
| P2-032 | S1 | 撤销/时间 seam | `IRevocationPolicy`、`ITimeProvider` | P2-031 | 已知/缺失/过期/时钟回拨可注入 | 未开工 |
| P2-033 | S1 | 安全解包与导入 | `PackageImporter`；路径/链接/大小写/炸弹拒绝 | P2-031 | 无半成品版本目录；包哈希一致 | 未开工 |
| P2-040 | S2 | State 布局与规范 JSON | `store` 布局、canonical JSON、快照哈希 | P2-014 | 字段/模式/哈希稳定 | 未开工 |
| P2-041 | S2 | 提交协议 | temp→flush→replace→backup→journal | P2-040 | 同卷检查；替换后权威可读 | 未开工 |
| P2-042 | S2 | 锁、generation/revision | 单写者锁、版本不变量、并发 Busy | P2-041 | 双进程一提交一 Busy；代际单调 | 未开工 |
| P2-043 | S2 | 恢复矩阵 | 快照/fence/备份/journal/损坏/回滚续作 | P2-042 | 不出现 serviceReady=false 却可用；不 gen1/`.bak` 降代；fence 领先 fail closed | 未开工 |
| P2-044 | S2 | 子进程崩溃 harness | `TestDriver`；故障点/终止 | P2-043 | 5+ 提交点可重复；结果可解释 | 未开工 |
| P2-050 | S3 | Runtime ALC 与生命周期 | `PluginLoadContext`/`PluginLoader`/状态机 | P2-022、P2-033、**P2-043、P2-044** | 私有依赖双版本；共享类型身份；卸载观察；S2 恢复验收已完成 | 未开工 |
| P2-051 | S3 | Host 标签集成 | `IHostPage`/`HostPage`/PageHost 挂载 | P2-050 | 同 PageKey 不新增标签；关闭移除视图 | 未开工 |
| P2-052 | S3 | 草稿与关闭 | 页面状态/保存失败/放弃/释放 | P2-051 | `SaveFailed` 保留草稿；取消关闭保留状态 | 未开工 |
| P2-053 | S3 | 诊断与卸载观察 | ALC/订阅/句柄/未回收对象 | P2-050 | `UnloadPending` 可诊断；不覆盖文件 | 未开工 |
| P2-060 | S4 | 会话 | `SessionManager`；过期冻结/重认证/封存 | P2-052 | 过期不释放脏页；不同身份不可见 | 未开工 |
| P2-061 | S4 | 权限与审计 | 四层权限、能力目录、`IAuditSink` | P2-060 | 未授权拒绝+审计；审计失败不放行 | 未开工 |
| P2-062 | S4 | 租约与停用门 | 操作/工作/资源租约；`CanStopAsync` | P2-061 | 有页面/任务/资源时不激活；租约互斥 | 未开工 |
| P2-063 | S4 | 路由闸门与实例登记 | `RouteGate`、`PluginInstanceRegistry`、菜单过滤 | P2-062 | 所有入口同一判定；菜单不可绕过 | 未开工 |
| P2-070 | S5 | 更新暂存与 Trial A | `PluginUpdater`；trial ALC/受限上下文/健康 | P2-063 | Trial 无正式权限/无路由/无写 | 未开工 |
| P2-071 | S5 | T10/T10a/T10b/T12 | 提交、发布意图、就绪、实例门、回滚 | P2-070 | P1 Publishing→T10a→P3/P4/P5；失败回滚；无“短暂允许” | 未开工 |
| P2-072 | S5 | 隔离/重试/禁用/幂等 | quarantine、RollbackPending 续作、禁用 | P2-071 | 重复恢复无新提交；无旧版则禁用 | 未开工 |
| P2-073 | S5 | Updater 端口与组合根 | `IPluginStopGate` 等端口；Host 注入 | P2-071 | Updater 不引用 Runtime；租约同一 | 未开工 |
| P2-080 | S6 | 离线策略 seam | `IOfflineGracePolicy`、站点策略 DTO | P2-071 | 无策略=拒绝新激活；无默认数值 | 未开工 |
| P2-081 | S6 | 双 pin 轮转与紧急吊销 | 信任配置、密钥状态、撤销序列 | P2-080 | 新包用新 pin；旧 pin 仅保留版本；吊销生效 | 未开工 |
| P2-082 | S6 | 站点策略与审计加固 | `site-policy` 签名/校验；审计哈希链 | P2-081 | 策略不可由插件/用户改写；审计无 PII | 未开工 |
| P2-090 | S7 | 中性 v1/v2 闭环 | v1 安装/打开/草稿；v2 更新/回滚 | P2-082 | 宿主 EXE/DLL 哈希不变；失败回滚 | 未开工 |
| P2-091 | S7 | 架构门禁 G6–G16 | 脚本/测试/发布检查 | P2-090 | 无业务类型/字符串/DB 包；fixture 不进发布 | 未开工 |
| P2-092 | S7 | 中性桌面自测 | `--self-test`；截图/JSON | P2-090 | 真实窗口、标签、草稿、关闭、卸载 | 未开工 |
| P2-100 | S8 | 安装/ACL/部署 | 安装器骨架；ACL 检查；目录约定 | P2-091 | 普通用户可运行；信任目录只读 | 未开工 |
| P2-101 | S8 | 断电验收 | 计划、脚本、场地、判据 | P2-043、P2-100 | 每个提交点真实断电后无半状态 | **阻断**（未执行） |
| P2-102 | S8 | 生产 PKI 验证 | 根/签发/发布者/HSM/撤销分发 | P2-081 | 生产证书链+pin+撤销+时间可验证 | **阻断**（未执行） |
| P2-103 | S8 | 运维手册 | 安装/回滚/吊销/审计/故障处置 | P2-100 | 可执行、可审计 | 未开工 |
| P2-104 | S8 | 首业务插件证据门槛 | A §8 评分表+证据清单 | ADR-0004 | 生产菜单/权限/数据/回退证据齐全 | **阻断**（另设评审） |
| P2-105 | S8 | 宿主/启动器分离 | 启动器边界与状态文件 | P2-100 | 插件更新不写宿主文件 | 后续 |

### 5.3 阶段图与任务图校验

**任务表（§5.2）是唯一权威**；本文件不再手写任务级 DAG。以下仅展示阶段，不表示任务依赖：

```text
S0 ──► (S1 ∥ S2) ──► S3 ──► S4 ──► S5 ──► S6 ──► S7 ──► S8
```

**阶段条件（由任务表生成/校验，不靠手图）：**

- S1/S2 都以 `P2-014` 为共享前置，彼此不互相依赖。
- S3（Runtime）必须等 `P2-043/P2-044` 恢复验收完成。
- S0 只依赖骨架/空宿主/共享契约，不依赖 S1+ 行为、中性 fixture 或业务代码。
- S5 之前不得把 Trial 接口写入“冻结 ABI”清单。

**D-TOPO（B08）：** `P2-002` 从 §5.2 任务表生成依赖校验；检查 43 个 ID 唯一、依赖存在、无后向边、上述阶段条件。若表与阶段条件不一致，任务表优先并修正阶段条件；**不得**反向维护手写任务图。`DG-1` 以同一校验为门禁。

---

## 6. 关键协议设计

### 6.1 Manifest、包格式与验证顺序

#### 6.1.1 Manifest

沿用 B §3.1/§3.2 的 `schemaVersion=1` 字段，不新增必填字段，不把发布者写进 Manifest：

- 发布者身份来自签名证书的 SPKI/`keyId`，不是 `manifest.publisher`；插件不能通过字段自称可信。
- `id`、`version`、`entry.assembly/type`、`sdk.*`、`runtime.*`、`routes[]`、`capabilities[]`、`dependencies[]` 的约束按 B §3.2。
- `routes[].requestedPermission` 只是**申请**；平台用站点策略 `routeRequirements[pluginId/routeId]` 决定实际要求，缺失即拒绝。
- 未知字段拒绝（`x-` 前缀仅诊断）；路径不得绝对/UNC/`..`；路由 `id` 插件内唯一；依赖无环。
- `InstanceKey` 比较使用 `OrdinalIgnoreCase`（B §4.1 默认），显示保留原值；空值拒绝。

**Manifest 样例（中性）：**

```json
{
  "schemaVersion": 1,
  "id": "sample.neutral",
  "version": "1.0.0",
  "displayName": "Neutral Test Plugin",
  "entry": { "assembly": "lib/net10.0/Sample.Neutral.dll", "type": "Sample.Neutral.NeutralPlugin" },
  "sdk": { "apiVersion": "1.0", "minHostVersion": "0.1.0", "maxHostVersion": "0.2.0" },
  "runtime": { "framework": "net10.0", "rid": "win-x64" },
  "routes": [
    { "id": "main", "title": "Neutral Test", "instance": "singleton", "requestedPermission": "sample.neutral.open" }
  ],
  "capabilities": ["notifications.publish", "events.publish"],
  "dependencies": []
}
```

**入口类型要求（D）：** 必须实现 `IPlugin`；激活（含首次安装）还要求实现 `IPluginTrial`，否则 `Rejected(TrialContractMissing)`。这是候选 A 的 ABI 选择，B 明确把该接口留待决定。

#### 6.1.2 包格式

- 物理格式：`.nupkg`（NuGet 包），不是自定义 ZIP/封套。B 的 `.pkg` 只是示意名；生产统一 `.nupkg`。
- 布局映射：
  - 包根：`manifest.json`（通过 `PackagePath="manifest.json"` 打入）。
  - 载荷：`lib/net10.0/<entry>.dll` 与私有依赖。
  - 可选只读：`assets/**`。
  - 禁止：`build/`、`buildTransitive/`、`tools/` 中的自动执行脚本、`.ps1`/`.bat`/`.cmd`、`regsvr32`、安装脚本。
- 包内不得含 `HIS.Portal.SDK.dll`、`HIS.Portal.SDK.Packaging.dll`、`HIS.Portal.UI.Avalonia.dll`、`Avalonia*.dll` 或宿主共享清单内文件。
- 单包/解压/文件数限制由 `PackagePolicy` 配置；测试默认沿用 B-D2 的 100 MB/250 MB/5,000，**生产值待评审**。
- 包与解包目录均只读；运行期写入只走 `IPluginStorage`。

#### 6.1.3 传输信任与签名者信任分离

| 层 | 证明什么 | 不证明什么 | 设计 |
| --- | --- | --- | --- |
| feed/传输 | 服务器可达、TLS 通道、来源 URL 允许 | 包由谁发布 | HTTPS + feed 白名单 + 大小/重定向限制；可选 feed 元数据签名只作辅助 |
| 包 Author 签名 | 包内容由某证书私钥签署且未被篡改 | 该证书是否被本站点信任 | 官方 NuGet Author 签名 + 内容完整性 |
| 内部根链 + SPKI pin | 签名者属于本站点允许的发布者 | 插件行为安全、能力已授权 | 内部根 `CustomRootTrust` + SPKI pin + `keyId` |
| 撤销/时间 | 签名者未被撤销、证书/撤销数据在有效期内 | 业务正确性 | 签名撤销表 + 时间证据 + 失败关闭 |

**明确不做：**

- 不把 OS 证书库作为首期唯一信任源；PLAN-1 证明官方 `dotnet nuget verify` 依赖机器信任库，会拒绝测试链。
- 不把 NuGet 仓库 countersignature 当作内部发布者身份；仓库签名只记录为诊断，不参与“是否允许内部发布者”的判定。
- 不因 TLS 成功或 feed 可信就跳过包签名验证。

#### 6.1.4 验证顺序（先验证、后解包）

`schemaVersion`、签名、链、pin、撤销、时间、Manifest、宿主/SDK/RID、依赖、站点策略、解包，顺序固定：

| # | 步骤 | 输入 | 失败结果 |
| --- | --- | --- | --- |
| 1 | 容器预检 | 文件长度/扩展名/包结构；不解压 | `Rejected(PackageInvalid/TooLarge)` |
| 2 | Author 签名存在性 | `.signature.p7s` 类型必须为 Author | `Rejected(Unsigned)` / `Rejected(RepositoryOnlySignature)` |
| 3 | CMS 密码学校验 | `SignedCms.CheckSignature` | `Rejected(SignatureInvalid)` |
| 4 | 内容完整性 | `PackageArchiveReader.ValidateIntegrityAsync` + 全文件清单 | `Rejected(IntegrityInvalid)` |
| 5 | 内部链 | `X509Chain` + `CustomRootTrust`（仅进程内根） | `Rejected(ChainUntrusted)` |
| 6 | 发布者 pin | SPKI SHA-256 对照 `trust.json`：新激活只接受 `Active`/`Next`；保留版本复验可接受 `Retired`（未吊销且在保留窗口） | `Rejected(PinMismatch/KeyRetired)` |
| 7 | 证书时间 | `NotBefore <= VerificationTime <= NotAfter` | `Rejected(CertificateTimeInvalid)` |
| 8 | 撤销 | 签名撤销表：已知/缺失/过期/序列回退 | `Rejected(RevocationKnown/RevocationMissing/RevocationStale)` |
| 9 | 信任/撤销配置新鲜度 | `trust.nextUpdate`、`revocation.nextUpdate`、序列高水位 | `Rejected(TrustStale/RevocationStale)` |
| 10 | Manifest schema | B §3.2；包内 Manifest 与签名覆盖的清单一致 | `Rejected(ManifestInvalid)` |
| 11 | 宿主/SDK/RID | `apiVersion`/`minHost`/`maxHost`/`framework`/`rid` | `Rejected(HostOrSdkIncompatible)` |
| 12 | 依赖 | 必需依赖可解析、范围满足、无环 | `Rejected(DependencyMissing/DependencyCycle)` |
| 13 | 站点策略 | 安装允许列表、版本策略、是否允许降级 | `Rejected(PolicyDenied)` |
| 14 | 安全解包 | §6.1.5 | `Rejected(UnpackFailed/UnsafePath)` |
| 15 | 解包后复读 | 包内 Manifest/哈希与验证结果一致 | `Rejected(ManifestMismatch)` |

**只有 1–13 全通过才进入 14。** 任何失败都不改变当前已提交版本；`Rejected` 记录原因、包哈希、签名者（若可读）和策略 ID，但不创建运行时实例。

**验证结果（D）：**

```csharp
public sealed record PackageVerificationResult(
    bool Accepted,
    string? ReasonCode,
    PackageIdentity? Package,
    SignerIdentity? Signer,          // publisherId, keyId, spkiSha256, serial, notBefore/notAfter
    string? TrustSequence,
    string? RevocationSequence,
    DateTimeOffset VerifiedAt,
    IReadOnlyList<string> Diagnostics);
```

#### 6.1.5 安全解包

必须拒绝 C §4.3 的全部路径：`..`、绝对路径、盘符、UNC、符号链接/硬链接/重解析点、大小写不敏感冲突、Windows 保留名/尾随空格或点/ADS 冒号、超长路径、超深目录、超文件数、超解压比、可执行安装脚本。

- 解包到 `plugins/<safePluginId>/versions/<version>.tmp-<txnId>/`，完成后原子改名为 `plugins/<safePluginId>/versions/<version>/`。
- 失败清理半成品；不得留下可被发现的半版本。
- 版本目录不可变；已提交/上一可用/待激活/事务引用的目录不得删除。
- 解包后重新计算文件哈希并与签名清单比对；不一致即 `Rejected(IntegrityInvalid)`。

### 6.2 信任根、密钥生命周期、撤销与时间

#### 6.2.1 信任锚与配置分层

| 文件 | 位置 | 签署者 | 内容 | 谁能改 |
| --- | --- | --- | --- | --- |
| `trust-anchors.json` | Host 安装目录（随 Host 安装包发布；由安装 ACL 保护，若 Host 代码签名则一并受保护） | Host 发布签名 | 当前/下一个内部根证书（公钥 DER/base64）及其 SPKI（双槽） | Host 更新 |
| `trust.json` + `trust.cms` | `%PROGRAMDATA%\HIS.Portal\trust\` | 当前或下一个内部根 | 签发者/发布者 pin、状态、序列、`nextUpdate` | 管理员/PKI 运行方 |
| `revocation.json` + `revocation.cms` | 同上 | 内部根/签发 CA | 序列、`generatedAt`/`nextUpdate`、吊销条目 | 管理员/PKI 运行方 |
| `site-policy.json` + `site-policy.cms` | 同上 | 内部根 | 安装允许、路由权限映射、能力授予、离线宽限、保留/审计策略 | 站点授权方 |

**分层规则：**

- Host 只内置**根锚**（两槽），不内置发布者列表；发布者轮换不需要更新 Host。
- 根轮换需要 Host 更新：新根先进入 `next` 槽；过渡期接受由 current 或 next 根签署的 trust/revocation；Host 更新后提升 next 为 current。两槽之外一律拒绝。
- trust/revocation/site-policy 必须验签；缺失、签名无效、`sequence` 低于 store 记录的高水位、`nextUpdate` 过期，均按失败关闭处理（不同操作后果见 §6.2.4）。
- 插件、普通用户、feed 不得提供或修改信任根/策略。

#### 6.2.2 发布者身份与双 pin 轮转

`keyId` 规范（D）：

```text
keyId = "spki-sha256:" + base64url(SHA-256(SubjectPublicKeyInfo))
```

不使用证书指纹作为主身份：证书重签会使指纹漂移；SPKI 在密钥不变时稳定。证书 SHA-1/SHA-256 指纹只作诊断字段。

`X509Chain` 构建使用 `trust-anchors.json` 中的根证书作为 `CustomRootTrust` 锚；`trust.json` 的 `issuers[]` 携带必要的中间证书（公钥）。根/中间证书只从受保护配置读取，不从包内读取；包内证书只作签名者信息，不能自建锚。

`trust.json` 的发布者条目：

```json
{
  "schemaVersion": 1,
  "sequence": 12,
  "generatedAt": "2026-11-10T00:00:00Z",
  "nextUpdate": "2027-02-10T00:00:00Z",
  "issuers": [
    { "keyId": "spki-sha256:...", "spkiSha256": "...", "certificate": "base64:...", "notBefore": "...", "notAfter": "..." }
  ],
  "publishers": [
    {
      "publisherId": "his.internal.core",
      "keyId": "spki-sha256:...",
      "spkiSha256": "...",
      "state": "Active",
      "notBefore": "...",
      "notAfter": "...",
      "allowedPluginIdPrefixes": ["sample."]
    },
    {
      "publisherId": "his.internal.core",
      "keyId": "spki-sha256:...",
      "spkiSha256": "...",
      "state": "Next",
      "notBefore": "...",
      "notAfter": "...",
      "allowedPluginIdPrefixes": ["sample."]
    }
  ]
}
```

**轮转时间线（D）：**

1. 新密钥对生成/证书签发（HSM 或受控机器）；`trust.json` 同时保留旧 `Active` 与新 `Next`。
2. 新包用 `Next` 密钥签名；验证器接受 `Active` + `Next` 用于**新激活**。
3. 灰度/试点通过后，发布新 `trust.json`：新密钥改 `Active`，旧密钥改 `Retired`；`sequence` 递增。
4. `Retired` 密钥只允许**已提交的保留版本**在保留窗口内复验/回滚；不得用于新安装/新激活。
5. 保留窗口结束/旧密钥吊销后，从 `trust.json` 移除；已提交版本若仍依赖旧密钥，按 T14 禁用/回滚，不得“为了可用”继续信任已撤销密钥。

**根轮换：** 双锚槽 → 新根签 trust/revocation → Host 更新提升 → 旧根进入退役期；旧根签发的包在退役期内仍可按其 pin 验证，但新激活要求由当前/下一根链签发的新 trust 配置。

#### 6.2.3 撤销

`revocation.json` 由内部根/签发 CA 的 detached CMS 签署，包含：

```json
{
  "schemaVersion": 1,
  "sequence": 34,
  "generatedAt": "2026-11-10T00:00:00Z",
  "nextUpdate": "2026-11-17T00:00:00Z",
  "entries": [
    { "kind": "keyId", "value": "spki-sha256:...", "reason": "keyCompromise", "revokedAt": "..." },
    { "kind": "serial", "value": "00C3...", "reason": "superseded", "revokedAt": "..." },
    { "kind": "packageHash", "value": "sha256:...", "reason": "malware", "revokedAt": "..." }
  ]
}
```

规则：

- 已知吊销（keyId/serial/packageHash 命中）→ **新激活拒绝**；已提交版本按 T14 关闭路由、隔离、回滚/禁用。
- 撤销信息缺失、签名无效、`nextUpdate` 过期、`sequence` 回退 → **新激活拒绝**。
- 已提交版本在“未知/过期”下是否继续，只由站点签名策略决定；无策略 = 失败关闭（不公开需要该证据的路由）。
- 撤销表不得由插件/普通用户/feed 提供；不得接受未签名的“本地撤销”。
- 每次接受新撤销表，将 `sequence` 写入 `store.meta.json` 高水位；低序列拒绝。

#### 6.2.4 时间证据

PLAN-1 没有 RFC3161，也不代表生产时间可信。本设计：

| 机制 | 设计 | 不能声称 |
| --- | --- | --- |
| 本地 UTC | `ITimeProvider.UtcNow`，所有验证可注入 `VerificationTime` | 墙钟可信 |
| 高水位 | `store.meta.json.lastSeenUtc` 单调推进；当前时间明显低于高水位 → `CLOCK_ROLLBACK` | 防住管理员改表 |
| 证书/撤销有效期 | 用 `VerificationTime` 判断，不用文件 mtime | 长期签名有效性 |
| RFC3161（后续） | 预留 `ITimeStampEvidence` 端口；未实现前不得引用 | 已实现时间戳 |

**测试 seam：** `FakeTimeProvider` 可在测试中推进/回拨；生产实现使用系统时钟 + 高水位；生产可信时钟源（域控/NTP/TSA）由站点政策决定。

#### 6.2.5 密钥生命周期与应急

| 阶段 | 动作 | 证据/审计 |
| --- | --- | --- |
| 根生成 | 离线/HSM；双锚槽导出 SPKI；不导出私钥 | 根指纹、生成记录、保管人 |
| 签发 CA | 受控环境；签发布者证书/trust/revocation | CA 证书链、序列 |
| 发布者证书 | Code Signing EKU；私钥在 HSM/受控存储；有效期由 PKI 政策 | 证书/SPKI/serial、保管记录 |
| 正常轮转 | §6.2.2 双 pin；提前发布 trust；灰度 | trust 序列、包签名者 |
| 紧急吊销 | 撤销 keyId/serial；提升 revocation 序列；分发；T14 | 撤销条目、受影响包、处置审计 |
| 根轮换 | 双锚槽 + Host 更新 | Host 版本、锚变更审计 |
| 退役 | 移除旧 pin；保留版本按策略重新签名/回滚 | 退役记录 |

**生产 PKI 验证（P2-102，阻断）：** 必须用生产根/中间/发布者证书、真实撤销分发、HSM 签名、时间源跑通“合法/坏签名/篡改/非允许/撤销/过期/撤销过期/伪根”向量；测试证书不得进入生产信任目录。

**测试 PKI 处理：** 测试根/私钥只生成到临时目录（测试运行结束清理，不入库、不写 OS 信任库）；测试 `trust.json` 只在测试进程内使用；不得把测试根复制到 `%PROGRAMDATA%` 或生产包。

### 6.3 权限、站点策略与审计

#### 6.3.1 四层权限（沿用 B §7.2）

| 层 | 问题 | 决策者 | 证据 | 失败 |
| --- | --- | --- | --- | --- |
| 发布者信任 | 包是否由可信发布者签名 | PackageVerifier | 签名/链/pin/撤销/时间 | 拒绝安装/激活 |
| 安装批准 | 本站是否允许安装该插件 | 站点策略 | `installation.allow`/版本策略 | 拒绝安装 |
| 平台能力 | 插件是否被授予能力 | 站点策略 | `capabilities.grant` | 拒绝调用+审计 |
| 用户业务权限 | 用户能否访问路由/操作 | 身份/权限服务 | 用户/角色/岗位/数据范围 | 拒绝打开+审计 |

**签名可信 ≠ 自动授权。** `requestedPermission` 只是申请；`routeRequirements` 缺失 → 拒绝。

#### 6.3.2 `site-policy.json`（D）

```json
{
  "schemaVersion": 1,
  "sequence": 7,
  "generatedAt": "...",
  "nextUpdate": "...",
  "installation": {
    "allow": [{ "pluginId": "sample.neutral", "versionRange": "[1.0.0,2.0.0)" }],
    "allowDowngrade": false
  },
  "routeRequirements": [
    { "pluginId": "sample.neutral", "routeId": "main", "permissions": ["sample.neutral.open"] }
  ],
  "capabilities": {
    "sample.neutral": ["notifications.publish", "events.publish"]
  },
  "offlineGrace": {
    "policyId": "site-2026-001",
    "maxDuration": null,
    "affectedRoutes": [],
    "onExpiry": null,
    "clockSource": "site-approved"
  },
  "retention": { "keepCommitted": true, "keepPreviousGood": true },
  "audit": { "retentionDays": null }
}
```

- `maxDuration`、`affectedRoutes`、`onExpiry` 必须由站点填写；`null`/空表示**未批准**，不是默认值。
- 策略文件必须签名；无签名/过期/序列回退 → 安装/激活/需要策略的路由失败关闭。
- 策略不可由插件读写；普通用户只读。

#### 6.3.3 审计

`IAuditSink` 写 JSONL（按日/大小轮转），字段：

```text
auditId, timestampUtc, correlationId, sessionIdHash, userIdHash,
pluginId, pluginVersion, capability, resource, decision, reasonCode,
actorType (User/Admin/System), approverUserId?, policyId?, prevHash, recordHash
```

规则：

- 不含患者数据、令牌、连接串、密码；资源用不透明 ID。
- 授权/审批/安装/激活/回滚/吊销/隔离/策略变更必须审计。
- 审计写入失败：授权/审批/安装/激活**失败关闭**（拒绝）；诊断类降级并记录本地错误。
- 哈希链（`prevHash`/`recordHash`）只做篡改可见，不是防篡改存储；集中采集/保留期由站点政策决定。
- 审计文件 ACL：运行用户可追加，不可改历史（尽力而为）；管理员可读。

#### 6.3.4 授权/审批接口

沿用 B §7.4 的 `IAuthorizationService`/`IApprovalService`；补充：

- `AuthorizationRequest` 只能追加约束，不能降低路由/能力/岗位要求。
- `ApprovalRequest.RequiredJobTitles` 是请求，宿主策略可收窄/拒绝。
- 审批 TTL 可配置；测试默认 5 分钟（B-D6），生产值待评审。
- 审批结果过期必须重新审批；插件不得缓存“已审批”。

### 6.4 生产状态：快照、journal、锁与恢复（D7）

#### 6.4.1 目录布局

```text
<storeRoot>/
  store.meta.json                 # schema、storeId、lastSeenUtc、lastAcceptedTrustSequence、lastAcceptedRevocationSequence
  plugins.index.json              # 权威：已初始化/墓碑插件 ID 注册表（见 §6.4.1）
  store.lock                      # 跨进程独占锁（写事务）
  audit/audit-YYYYMMDD.jsonl
  downloads/<safePluginId>/       # 包下载（不构成插件初始化证据）
  packages/<safePluginId>/<version>.nupkg  # 已验证包（不可变）
  staging/<txnId>/                # 下载/解包临时（不构成插件初始化证据）
  plugins/<safePluginId>/
    active.json                   # 权威快照（唯一权威）
    active.json.bak               # 上一份有效快照
    active.json.next              # 写入临时文件，绝不作为权威
    commit-fence-A.json           # 已授权提交高水位（双槽，交替写）
    commit-fence-B.json
    recovery.claim.json           # 恢复计划认领（非权威，仅防重复/诊断）
    journal.jsonl                 # 事务/恢复记录
    snapshots/gen-0001.json       # 已提交代际历史（可选保留，用于审计/恢复）
    versions/<version>/           # 不可变解包目录（含 manifest.json）
    quarantine/g-<gen>-<txn>.json
    data/                         # IPluginStorage（插件私有；不得写包目录）
```

- `active.json`/`active.json.bak`/`active.json.next`/`journal.jsonl` 必须同卷；启动时检查卷，不同卷拒绝启用 Updater（Host 仍可启动）。
- 启动时检查卷文件系统为 NTFS；非 NTFS（网络盘/ FAT/ 重定向）拒绝启用 Updater，除非站点评审明确例外并重跑断电验收。`File.Replace` 的同卷/原子语义不能假定在网络文件系统成立。
- `versions/<version>/` 创建后只读；更新只新增目录。
- `snapshots/gen-*.json` 不可变；清理只允许删除未被已提交/上一可用/待激活/事务引用的代际。
- `commit-fence-A/B.json` 是**同卷、双槽、带序号/哈希的提交栅栏**（“已提交高水位”的耐久实现）。二者不是互为备份：**已初始化的 store 必须两槽均合法、序号相邻，且 active 对最高槽做完整身份匹配**（generation/revision/txnId/packageHash/snapshotHash）；任一槽缺失/损坏/序号不相邻/active 不匹配 → **fail closed**，不得用另一槽或旧 active 兜底。
- **插件命名空间与索引：** 每个插件独立目录 `plugins/<safePluginId>/`（下含 `active.json`、双 fence、journal、versions/packages/staging/quarantine/data）；`safePluginId` 只接受 Manifest `id` 的 canonical 形式（`^[a-z][a-z0-9]*([.-][a-z0-9]+)+$`、3–128 字符），不得路径化/大小写折叠/Unicode 归一化；同名或大小写冲突 → fail closed。
- `plugins.index.json`（store 根）是**“哪些插件已初始化/已墓碑”的唯一权威**，含 `schemaVersion`、`sequence`、`plugins`（`pluginId → {state: Initialized|Tombstoned, createdAt, initTxnId, tombstonedAt?}`）、`indexHash`。索引写入用 temp→flush→replace，并在**同一现有 `GlobalCommitGate` + `store.lock`** 内与插件命名空间初始化串行；索引缺失/损坏而命名空间已有任何证据 → fail closed；索引是空且 store 真正为空才允许全局 bootstrap；**不得用目录扫描重建索引**。

```json
{"schemaVersion":1,"sequence":3,"plugins":{
  "sample.alpha":{"state":"Initialized","initTxnId":"init-alpha-1"},
  "sample.beta":{"state":"Tombstoned","tombstonedAt":"..."}
},"indexHash":"sha256:..."}
```

- **按插件 bootstrap（不是按 store 根非空判断）：** 取得全局 gate + `store.lock`，校验索引；`plugins.index.json` 为该插件**无条目**、该插件命名空间**无任何证据**、且无 tombstone，才写该插件双槽初始模式（A0/B1、gen0、txnId=`bootstrap`、packageHash/snapshotHash=null、无 active），最后追加索引 `Initialized`。插件 A 已安装或包缓存存在**不阻塞**插件 B 首装；`downloads/packages/staging` 是全局下载/暂存，不属于插件命名空间初始化证据；B 只初始化自己的命名空间。
- **已登记但删光/损坏：** 索引有条目但双槽/active 缺失或损坏（包括“全删光”）→ **fail closed**，不得重新 bootstrap；tombstone 条目也禁止自动重装（需管理员显式清除墓碑 + 审计 + 完整复验）。
- 初始化中断（只写槽未写索引，或索引已写槽不全）→ 下次 fail closed；不补写、不删坏文件、不用 `.bak`/`.next`/intent/目录扫描“修复”成空 store。
- **正常中断**只指断点表中 active 与两槽仍一致、或 fence 领先但已明确 fail closed 的情况；`fence` 领先**不得**被说成“权威不变仍可读”，也不得采用旧 active/`.bak`。
- 目录扫描（`snapshots/gen-*`、`versions/*`）只作证据/清理，**不得**用来挑选权威版本或判断初始化。
- `store.meta.json`（高水位）也走 temp→flush→replace；损坏/不可读时按保守策略拒绝新激活，不得把“读不到高水位”当成放行。

#### 6.4.2 权威快照

```json
{
  "schemaVersion": 1,
  "pluginId": "sample.neutral",
  "generation": 2,
  "revision": 17,
  "committedActiveVersion": "1.1.0",
  "committedPackageHash": "sha256:...",
  "committedManifestHash": "sha256:...",
  "previousGoodVersion": "1.0.0",
  "candidateVersion": null,
  "preTrialService": null,
  "disabled": false,
  "versions": {
    "1.0.0": { "state": "Retained", "packageHash": "sha256:...", "verifiedKeyId": "spki-sha256:..." },
    "1.1.0": { "state": "Active", "packageHash": "sha256:...", "verifiedKeyId": "spki-sha256:..." }
  },
  "transaction": {
    "id": "txn-20261110-0001",
    "state": "Committed",
    "serviceReady": false,
    "startPhase": "Started",
    "routePublication": "None",
    "fromGeneration": 1,
    "toGeneration": 2,
    "reason": "T10"
  },
  "trust": {
    "trustSequence": 12,
    "revocationSequence": 34,
    "verifiedAt": "2026-11-10T00:00:00Z"
  },
  "updatedAt": "2026-11-10T00:00:00Z",
  "snapshotHash": "sha256:..."
}
```

- `generation`：指针提交代际；T10/T12 指针变化 +1；首次安装从 0 → 1，不预置 gen1。
- `revision`：任意权威写入 +1（含暂存状态、隔离、`serviceReady`、事务状态）。
- `serviceReady` 在 `transaction` 内；T10 写 `false`，T10a/T12a 写 `true`；不设独立 `readiness.json`。
- `snapshotHash`：对去掉 `snapshotHash` 的 canonical JSON 做 SHA-256；写入前校验，读取时重算。
- `versions` 的状态与指针一致：`committedActiveVersion` 非空时必须指向 `Active`；`previousGoodVersion` 不得指向失败版本/自己。
- `transaction.startPhase`（D）：`Starting`、`AwaitingSession`、`Started`；只表示正式启动阶段，不是 `PluginRuntimeState`。`AwaitingSession` 不是故障，不触发 T10b。
- `transaction.routePublication`（D）：`None`、`Publishing`、`Prepared`、`Published`、`Failed`；只表示路由公开阶段，不是 `VersionState`。路由闸门要求 `Published`。
- `preTrialService`（D）：预 T10 旧服务证据；首次安装为明确 `null`。非空时必须是不可变对象：`sourceGeneration`、`sourceVersion`、`sourcePackageHash`、`sourceManifestHash`、`sourceTransactionId`、`sourceTransactionState`（只允许 `Committed` 或原合法 `RolledBack`）、`sourceServiceReady`、`sourceRoutePublication`、`sourceSnapshotHash`、`capturedAt`。在写 `Prepared` 的同一 CAS 中从**已验证旧 active** 捕获，跨 `RunningTrial` 不变；不得由 Trial/旧实例/旧授权生成。

```json
"preTrialService": {
  "sourceGeneration": 1,
  "sourceVersion": "1.0.0",
  "sourcePackageHash": "sha256:...",
  "sourceManifestHash": "sha256:...",
  "sourceTransactionId": "txn-old-1",
  "sourceTransactionState": "Committed",
  "sourceServiceReady": true,
  "sourceRoutePublication": "Published",
  "sourceSnapshotHash": "sha256:...",
  "capturedAt": "..."
}
```

- `preTrialService` **清空**：T10 CAS 写新指针新代际时置 `null`；预 T10 恢复确认原指针服务状态并完成 CAS 后置 `null`；T10 之后的回滚只按 T12/`previousGood` 恢复，不复制 trial marker。缺失/错配且无“首次安装”证据 → fail closed/禁用，禁止猜测。
- `commit-fence` 的 `generation/revision/txnId/packageHash/snapshotHash` 是 CAS 的期望值来源；每次提交前写槽，`active.json` 替换后才成为“可证明恢复点”。

**Canonical JSON：** UTF-8、键序固定（按 schema 定义）、无缩进/无多余空白、数字 invariant、时间 UTC `O` 格式、排除 `snapshotHash` 后计算。跨版本 schema 变更必须提升 `schemaVersion`。

#### 6.4.3 journal

每行一条 JSON，追加 + `Flush(true)`；末尾半行在恢复时忽略。

```json
{"seq":1,"txnId":"txn-...","event":"intent","fromGeneration":1,"toGeneration":2,"candidateVersion":"1.1.0","candidateHash":"sha256:...","at":"...","prevHash":"...","recordHash":"..."}
```

事件：`intent`、`trial-started`、`trial-passed`、`trial-failed`、`committed`、`service-ready`、`rollback-started`、`rolled-back`、`recovery-completed`、`quarantined`、`disabled`。

**权威规则：** 快照是唯一权威；journal 只解释事务、辅助恢复、提供审计。journal 中的 `committed` 不能单独把某个 generation 提升为权威；必须存在通过哈希/模式/版本目录复验的快照。

#### 6.4.4 写入协议（固定顺序）与 CAS

**所有事务相关写入都是 CAS**：调用方必须携带期望的 `generation`、`revision`、`txnId`、`packageHash`，以及指针的 `null`/tombstone 语义。`null` 不是通配符：`ExpectedCommittedVersion = null` 表示“当前必须没有已提交版本”；`ExpectedPackageHash = null` 表示“当前必须没有包哈希”。任一字段不匹配 → `StateConflict`，**不写入**；调用方必须停止/释放自己刚启动的实例，再重新读取；不得覆盖并发获胜者，也不得回滚并发提交的新版本。（`recovery.claim.json` 是非权威诊断记录，不参与事务/CAS。）

```csharp
public sealed record StateCasRequest(
    string PluginId,
    int ExpectedGeneration,
    long ExpectedRevision,
    string ExpectedTxnId,
    ExpectedValue<string?> ExpectedCommittedVersion, // specified + value; null means must be null
    ExpectedValue<string?> ExpectedPackageHash,
    ExpectedValue<string?> ExpectedStartPhase,
    ExpectedValue<string?> ExpectedRoutePublication,
    PluginStateSnapshot Next);
```

**commit-fence（D）：**

```json
{
  "schemaVersion": 1,
  "pluginId": "sample.neutral",
  "sequence": 8,
  "generation": 2,
  "revision": 18,
  "txnId": "txn-20261110-0001",
  "packageHash": "sha256:...",
  "snapshotHash": "sha256:...",
  "createdAt": "2026-11-10T00:00:00Z",
  "recordHash": "sha256:..."
}
```

- **双槽基线不可互为兜底**：已初始化 store 必须两槽均合法、`|sequenceA - sequenceB| = 1`，且 active 的 `generation/revision/txnId/packageHash/snapshotHash` 与最高 `sequence` 槽完整一致。任一槽缺失/损坏/序号不相邻/active 不匹配 → fail closed；不得用另一槽、旧 active 或 `.bak` 继续。
- 初始合法模式（仅显式 bootstrap）：`A.sequence=0`、`B.sequence=1`、`generation=0`、`txnId="bootstrap"`、`packageHash=null`、`snapshotHash=null`、无 active。首次 T10 写 `sequence=2,generation=1`。
- `recordHash` 覆盖除自身外的字段；每个槽写后 `Flush(true)` 并尽力 flush 目录。滚动提交只更新**一个**槽到 `sequence+1`，另一槽保留相邻旧序号；两槽必须始终相邻。
- `generation/snapshotHash/packageHash/txnId/revision` 必须与 active 快照一致才可作为恢复点；栅栏领先/缺失/损坏/单槽 → fail closed。**栅栏领先不是“权威不变仍可读”**，不得采用旧 active/`.bak`。

**正常提交（T10/T12/T12a/T10a、暂存、隔离、禁用）写入顺序：**

```text
1. 获取 store.lock（跨进程独占；超时 → Busy）
2. 读取 active.json + 两个 commit-fence 槽；校验 snapshotHash/schema/recordHash、两槽均合法且序号相邻、active 对最高槽完整匹配；任一不满足 → fail closed，不写
3. CAS 预检：generation/revision/txnId/packageHash/指针/null 语义全部匹配；
   不匹配 -> StateConflict，释放锁，调用方停止/释放自己的实例，不写
4. 在内存构造 next 快照；snapshotHash = hash(canonical)
5. 写 active.json.next（同目录、同卷）→ FileStream.Flush(true)（FlushFileBuffers）
6. 写下一个 commit-fence 槽（双槽交替，sequence+1）：
   包含 generation/revision/txnId/packageHash/snapshotHash + recordHash
   → Flush(true) → 尽力 flush 目录
7. 若 active.json 不存在（首次安装）：File.Move(active.json.next, active.json)
   否则 File.Replace(active.json.next, active.json, active.json.bak, ignoreMetadataErrors:false)
8. 尽力 flush 目录
9. 追加 journal 事件 → Flush(true)
10. 释放 store.lock
```

- 不直接覆盖 `active.json`；不先删后写；除首次安装无目标文件外，不用 `File.Move` 替代 `File.Replace`。
- `ignoreMetadataErrors:false`；步骤 5/6/7 任一失败则中止，保留 `.next`/栅栏供诊断。步骤 5 失败（fence 未推进）active 仍为旧版；步骤 6 失败：槽完整未写则不得替换，槽被写坏/只剩单槽 → **fail closed**；步骤 7 失败（fence 已推进但替换未完成）→ **fail closed**，不得说“active 未变仍可读”。**栅栏失败不得进入替换**。
- `active.json.bak` 由 `File.Replace` 生成；不得手工删除。
- **intent 不授予提交**：`journal` 的 `intent`/`trial-*` 只记录意图；没有“有效 active 快照 == commit-fence”的证据，不得把任何 generation 当作已提交。
- **非常规写入也不得绕过 CAS**：T10a（`serviceReady`）、T12a（恢复就绪）、T10b（RollbackPending）、隔离、禁用、`routePublication` 变更、恢复完成记录，全部使用同一 CAS；旧实例的回调即使晚到，也只能得到 `StateConflict` 并释放，不能写回旧值。
- **并发获胜者保护**：CAS 失败方不得执行“补偿性回滚”去覆盖获胜者；只能停止自己的候选/实例并记录 `Superseded`。
- **tombstone/卸载/禁用**：`ExpectedCommittedVersion=null`、`ExpectedPackageHash=null` 是明确期望“当前为空”，不是通配；禁用/卸载还须匹配 `disabled`、`txnId`、`revision`。旧事务不得把 tombstone 当“任意值”写回。

**断点与耐久边界：**

| 断点 | active | commit-fence | 恢复判定 |
| --- | --- | --- | --- |
| 步骤 5 前 | 旧 g | 旧 g | 采用旧 active；`.next` 丢弃 |
| 步骤 5 后、步骤 6 前 | 旧 g | 旧 g | 采用旧 active；`.next` 丢弃（未授权提交） |
| 步骤 6 后、步骤 7 前 | 旧 g | 新 g+1 | **fail closed**：不得采用旧 g；不得把栅栏当提交；保留 `.next`/栅栏证据，目标插件禁用/待人工 |
| 步骤 7 后、步骤 9 前 | 新 g+1 | 新 g+1 | 采用新 active；journal 可幂等补记 |
| 步骤 9 后 | 新 g+1 | 新 g+1 | 正常 |
| 仅一个 fence 槽存在/损坏 | 任意 | 无法证明最高序号 | **fail closed**；不补槽、不删坏槽、不初始化 |
| 最新槽损坏、旧槽 + 旧 active 恰好匹配 | 旧 g | 最新不可读 | **fail closed**；旧槽不是兜底 |
| bootstrap 只写成一个槽后中断 | 无/旧 | 单槽 | **fail closed**；不自动完成 bootstrap |

> 栅栏是“可能已提交”的耐久下界，不是提交证明；只有 active 快照与栅栏的 generation/revision/snapshotHash/packageHash/txnId 一致，才是可证明恢复点。栅栏领先时**不能**自动回退到旧 active/`.bak`，也不能自动补提交；必须 fail closed 或走人工恢复。
>
> 栅栏双槽交替写、带 `sequence`/`recordHash`；每槽写后 `Flush(true)` 并尽力 flush 目录。**任一槽损坏/缺失或两槽序号不相邻 → fail closed；不得用另一有效槽兜底**，不得补写/删除/重建。目录中的 `snapshots/gen-*`/`versions/*` 只作证据/清理，不是权威选择器。

#### 6.4.5 锁、恢复分阶段与导航租约

| 锁/租约 | 范围 | 规则 |
| --- | --- | --- |
| 单实例 Mutex | 进程 | 第二 Host 实例不写 store，激活已有窗口 |
| `StartupLease` | 单插件恢复/启动 | 同一插件只允许一个恢复/冷启动计划；不跨进程 |
| `PluginOperationLease` | 单插件写者 | 停用/激活/用户切换；与 Updater 共享；路由 drain 的关闭方 |
| `NavigationAdmissionLease` | 单次导航（读） | 从闸门判定到挂载的线性化；不持有 store.lock/GlobalCommitGate/PluginOperationLease |
| `GlobalCommitGate` | 依赖图 + 提交 | 安装/移除/激活/回滚/恢复；避免并发提交用旧依赖图 |
| `store.lock` | 跨进程写事务 | `FileStream(FileShare.None)`；短持锁；超时 `Busy`；进程死亡由 OS 释放 |

**锁顺序（防死锁）：**

```text
StartupLease → PluginOperationLease → GlobalCommitGate → store.lock → CAS 写
NavigationAdmissionLease 是读侧租约：只读快照/鉴权/创建视图，绝不获取上述写锁
```

- **恢复分三阶段（B01）：**
  1. **R1 短锁计划**：取 `StartupLease`；取 `GlobalCommitGate` + `store.lock`；读 active/栅栏/journal，校验并生成 `RecoveryPlan`（`planId/action/expectedGeneration/expectedRevision/expectedTxnId/expectedPackageHash/instanceSpec/needsSession`）；写 `recovery.claim.json`（非权威，同卷 temp→flush→replace）；释放 `store.lock`/`GlobalCommitGate`。
  2. **R2 锁外启动**：取 `PluginOperationLease`（单插件写者）；正式冷启动、Trial 释放、插件回调、会话等待都在锁外；期间不写权威状态；`AwaitingSession` 时释放 `PluginOperationLease`/`StartupLease`，不占租约。
  3. **R3 短锁 CAS**：重新取 `GlobalCommitGate` + `store.lock`（仍持 `StartupLease`/`PluginOperationLease`）；重新读取并核对 expected 值；CAS 成功才写恢复结果（`serviceReady`/T12 指针/`routePublication`）；失败 → `StateConflict`，停止/释放刚启动实例，重新计划或 fail closed；结束后释放全部租约。
- **不得在持锁时调用会重入状态写的插件/UI**：T10a/T12/T12a 的正式启动、`CanStopAsync`、页面释放、登录等待全部在锁外；锁内只读/CAS/写文件。
- **跨进程单写者**：单实例 Mutex + `store.lock`；第二进程写一律 `Busy`，不得等锁后提交。路由读取不取锁；读者看到旧或新完整快照。
- **恢复期间的 RouteGate**：R1/R2 一律 `RecoveryPending`/不开放；R3 CAS 成功且实例登记 Ready 后才允许；不得用恢复前缓存/旧快照提前放行。
- **T12 恢复顺序（统一）：** 指针前只做旧版复验与无正式权限的准备（不创建正式实例、不发布）；R3 CAS 提交 T12 新代际（`generation+1`、`serviceReady=false`、`routePublication=None`、`startPhase=Starting`）；随后锁外按**新代际**冷启动旧版；实例 Ready 后走 T12a（P1–P5）就绪/公开。旧指针仍为原版的预 T10 恢复是另一支：不增代际，只 CAS 恢复旧服务状态 + T10a 式就绪/公开。任一步 `StateConflict` → 停止实例，不覆盖获胜者。

#### 6.4.6 `generation` / `revision`：确定技术语义与规格对齐门槛

**确定技术语义（D，S0 不阻塞）：**

- `generation` = 版本指针提交代际；只在 T10/T12 指针变化时 +1；`commit-fence`、快照、实例 `commitGeneration` 都用它。
- `revision` = 任意权威写入修订号；T10a/T12a、暂存、隔离、`routePublication`、恢复标记都 +1，但不改变 `generation`。
- 路由门禁比较 `snapshot.generation == instance.commitGeneration`，并要求 `serviceReady`、`routePublication=Published`、实例 `Ready`；因此 T10a 写就绪不会让已启动实例失配。

**规格对齐（不得暗改）：** C §5 字面写“每次有效写入递增 generation”，与 C §2.4/T10a 的实例比对冲突。本文把它登记为 `D-CONF-01`，需 C 规格勘误确认；这是**技术勘误**，不是站点政策，不得写入 `site-policy`，也不得宣称 C §5 已按原文实现。

| 门槛 | 影响 | 是否阻塞 S0 | 是否阻塞 S2 | 是否阻塞 S5 |
| --- | --- | --- | --- | --- |
| D-CONF-01 确认 | State 格式冻结（FG-3）、对外宣称 C §5 合规 | 否 | **阻塞格式冻结**，不阻塞 S2 编码/测试 | 否（S5 依赖已冻结的 State 读写接口） |
| D-CONF-06 确认（T12a 就绪序列） | Trial/回滚 ABI 冻结（FG-5） | 否 | 否 | **阻塞 ABI 冻结**，不阻塞 S5 编码/测试 |
| D-CONF-12 确认（`RolledBack + serviceReady`） | 路由/回滚语义冻结（FG-5） | 否 | 否 | **阻塞 ABI 冻结**，不阻塞 S5 编码/测试 |

> D5/D6/D7 的设计授权已覆盖本文的实现方向；其生产部署政策、生产 PKI、断电验收、部署 ACL 与 D10 是 RG-4 独立门禁，**不作为 S0/S1/S2 的前置**。D-CONF-01/06/12 未确认时，可继续编码/测试，但不得冻结对应格式/ABI，也不得宣称规格原文已满足。

**D-CONF-06（T12a 就绪序列）确定语义：** T10b 只写回滚意图；T12 提交恢复指针；恢复实例启动成功后用 T12a 写 `serviceReady=true`（复用 T10a 的“就绪→准备→公开”序列），不新增事务状态。C §3.2 只写“回滚成功”，未写恢复实例的就绪；本设计补足，但 **FG-5 冻结前必须由 C 规格确认**。不影响 S0；S2 可先实现状态原语；S5 可编码但不得冻结。

**D-CONF-12（`RolledBack + serviceReady`）确定语义：** 路由闸门允许 `transaction.state ∈ {Committed, RolledBack}` 且 `serviceReady=true`、实例 Ready、`routePublication=Published`。这样 T12 恢复后的旧版能重新服务；但 C §2.3 把 `serviceReady` 描述为 `Committed` 内标志，需 C 规格勘误。**FG-5 冻结前必须确认**；不阻塞 S0/S2，S5 可编码但不得冻结/宣称原文满足。

**技术勘误纪律：** 上述三项都是技术语义对齐，不是站点政策，不得写入 `site-policy`，不得用“站点批准”替代规格确认；修订只在本文件登记，不改已审 A/B/C/ADR。

#### 6.4.7 恢复算法（确定性、fail closed）

启动/恢复必须按“短锁计划 → 锁外启动 → 短锁 CAS”执行；以下判定在 R1 完成，R2/R3 只执行计划并 CAS 复核：

**Bootstrap（唯一允许的自动初始化，按插件命名空间）：** 先在 `GlobalCommitGate`+`store.lock` 内校验 `plugins.index.json`；仅当 store 真正为空（无索引/无任何命名空间证据）才创建空索引；对目标插件，只有索引**无该插件条目**、其命名空间无任何证据、且无 tombstone 时，才写该插件 A0/B1（gen0、txnId=bootstrap、packageHash/snapshotHash=null、无 active）并追加索引 `Initialized`。`downloads/packages/staging` 是全局下载/暂存，不算初始化证据；插件 A 已安装/已下载包不阻塞 B 首装；已登记/墓碑/索引缺失但有命名空间证据 → fail closed，不补写、不删坏文件、不用 `.bak`/`.next`/intent/目录扫描清空。首次 T10 从 generation 0→1。

0. **Bootstrap 判定**：先校验 `plugins.index.json`；仅对无索引条目、无命名空间证据、无墓碑的目标插件写 A0/B1（全局空 store 先建空索引）；否则进入 1。任何既有/部分证据 → fail closed，不自动初始化。
1. 取 `StartupLease`；R1 取锁；读 active + 两个 fence 槽 + journal + `store.meta` + `plugins.index.json`（存在才读；缺失不单独构成空 store 证据）；校验 schema/snapshotHash/recordHash/序号。
2. **校验索引/命名空间**：`plugins.index.json` 无条目但命名空间有证据、条目 `Tombstoned`、索引缺失而命名空间有证据、或 `safePluginId` 不合法/冲突 → **fail closed**；不得用目录扫描补索引。
3. **校验双槽基线**：两槽都必须合法（schema/recordHash/pluginId）；`|sequenceA-sequenceB|=1`；任一缺失/损坏/不相邻 → **fail closed**，不得用另一槽兜底，也不得补写/删除/重建。
4. **校验 active 对最高槽**：取 `sequence` 最高的槽；若 active 存在，必须与最高槽的 `generation/revision/txnId/packageHash/snapshotHash` 完整一致；若 active 不存在，只有“两槽为 bootstrap 初始模式（gen0/txnId=bootstrap）”才可作为已初始化的空 store；其余（active 缺失但 fence 非 bootstrap、或 active 与最高槽不一致）一律 fail closed。
5. 若 active 无效或 `active.generation != fence.generation`：**不得采用 `.bak` 的更低代际**；不得用 `snapshots/gen-*` 目录扫描替代；标记 `RecoveryFailed`/禁用目标，保留 active/bak/next/fence/journal 证据；需要人工恢复。
6. 若 active 有效且与 fence 一致：
   - `transaction.state == RollbackPending`：旧版复验/无正式权限准备（指针前）→ R3 CAS 提交 T12 新代际（generation+1，serviceReady=false，routePublication=None）→ R4 锁外按新代际正式启动旧版 → R5 走 T12a（P1–P5）就绪/公开；旧指针未变的预 T10 恢复不走此支。
   - `routePublication ∈ {Publishing, Prepared, Failed}`：无论 `serviceReady` 真假，均按失败关闭处理（T10b/禁用），不自动重新 T10a；只有 `None/Published` 可进入正常启动/就绪分支。
   - `Committed && serviceReady == false`：若 `startPhase=AwaitingSession`，保持等待（不 T10a/T10b、不占租约）；否则 T10a 计划；R2 启动正式实例；R3 CAS `serviceReady=true`。
   - `RolledBack && serviceReady == false`：T12a 计划；R2 启动旧版；R3 CAS readiness。
   - `startPhase=AwaitingSession`：保持等待（保留现有 `serviceReady`/`routePublication`；历史 Published 不降级），不 T10b、不占租约；登录后新实例复验并重建 gate。
   - `serviceReady == true && routePublication != Published`：**失败关闭**；不得当作正常冷启动；T10b/禁用。
   - `Committed/RolledBack && serviceReady == true && routePublication == Published`：冷启动计划；R2 启动；若需要会话且无有效会话 → `AwaitingSession`（保留 Published，不 T10b）；R3 做实例登记/门禁，不写 `Published`；若需要修复状态，用 CAS。
   - `Prepared`/`RunningTrial`：**候选隔离**；从 `preTrialService`（非空、与旧 active/双槽一致）恢复；**CAS 恢复旧版合法服务状态**（旧指针/generation 不变，`serviceReady=false`、`routePublication=None`、`startPhase=Starting`，仅 revision+1，完成后 `preTrialService=null`）；R2 冷启动旧版；随后按 T10a 式就绪/P1–P5；不得 T10，不得用 candidate，不得复制旧实例/授权。`preTrialService` 缺失/错配且非首次安装 → fail closed/禁用。
   - `version == null`（首次安装未提交）：候选隔离；无路由；不创建实例。
7. 旧版复验失败（撤销/哈希/依赖/宿主兼容）：跳过旧版，尝试更早的 `previousGoodVersion`；都失败 → 禁用目标；不自动修复。
8. **恢复不创造新版本**：唯一允许的单调新代际是 T12 恢复事务——旧版复验通过 + 旧指针可证明 + CAS 提交（generation+1）；其余损坏/不一致一律 fail closed/人工，不用“新代际”掩盖无法证明的状态。
9. 恢复写 `recovery-completed` 仅一次；重复恢复是 no-op；journal 末尾半行忽略。
10. 释放锁；Host 启动；插件失败不阻止 Host。

**恢复判定表：**

| 现场 | 权威证据 | 动作 | 路由 |
| --- | --- | --- | --- |
| active 有效、generation == fence | active + 双槽最高 | 按事务状态计划 | 实例 Ready 且 `routePublication=Published` 后开放 |
| active 不存在、双槽 bootstrap（gen0，相邻）、索引 `Initialized` | 双槽 + 索引 | 已初始化空插件；B 首装只初始化 B，不影响 A | 不开放 |
| 索引无条目但该插件命名空间有证据 | 命名空间 | **fail closed**；不得当首装/删光新建 | 不开放 |
| 索引有条目但该插件双槽/active 全缺失 | 索引 | **fail closed**；不得重新 bootstrap | 不开放 |
| 任一 fence 槽无效/不相邻 | 无法证明最高序号 | **fail closed**；不补槽、不用旧槽兜底 | 不开放 |
| 最新槽损坏、旧槽 + 旧 active 恰好匹配 | 旧槽/旧 active | **fail closed**；不得接受旧代际 | 不开放 |
| active 有效、generation < fence | fence 领先 | **fail closed**；不采用旧 active/`.bak`；保留证据 | 不开放 |
| active 无效、`.bak` 为更低代际 | fence 更高 | **fail closed**；`.bak` 不是恢复点 | 不开放 |
| `Committed` + `startPhase=AwaitingSession` | active + 双槽 | 保持等待；登录后 T10a；不 T10b | `AWAITING_SESSION` |
| 历史 `Published + serviceReady=true + startPhase=AwaitingSession` | active + 双槽 | 保持等待；保留 Published，不降级；登录后新实例复验并重建 gate | `AWAITING_SESSION` |
| `Prepared`/`RunningTrial` | active 旧版 + 双槽 | 隔离候选；CAS 恢复旧版合法服务状态（gen 不变）；冷启动；T10a 式就绪/公开 | 实际导航成功前不开放 |
| 首次安装未提交（active null） | journal/候选 | 候选隔离；无旧版 | 不开放 |
| 旧版撤销/哈希/依赖失败 | active + trust | 跳过旧版；更早版本或禁用 | 不开放 |
| `routePublication=Publishing/Prepared/Failed`（任意 `serviceReady`） | active + fence | **失败关闭**；T10b/禁用；不自动重新 T10a/公开 | 不开放 |
| T10a/T12/T12a 恢复 | active + fence + 事务 | R2 锁外启动；R3 CAS | 成功且 Ready + Published 后开放 |
| journal 末尾半行 | active | 忽略半行；补记录 | 按 active |
| active/fence/journal 全损坏 | 无 | 禁用；人工恢复；不夸大保证 | 不开放 |

**明确禁止：**

- 用 journal 的 `committed` 或 `intent` 单独提升代际。
- 损坏时自动回退到 `.bak`/gen1/目录扫描到的“最高版本”。
- 单槽损坏时用另一槽/旧 active 兜底，或补写/删除/重建槽。
- 在非“无索引条目、无命名空间证据、无墓碑”时自动 bootstrap；因插件 A/下载缓存存在而阻止 B 首装；用目录扫描重建索引或把“删光”当新建；自动重装 tombstone 插件。
- 在非“可证明空 store”时自动 bootstrap，或通过删坏文件/`.bak`/`.next`/intent/目录扫描清空。
- `serviceReady=false` 或 `routePublication != Published` 时用旧实例/候选实例顶替。
- 静默删除/quarantine 失败版本而不留证据。
- 在持 `store.lock` 时调用插件、UI、会话等待或任何可能重入状态写的代码。

#### 6.4.8 断电验收前置

本协议只保证“进程终止后可由快照解释”，**不保证断电**。生产发布前必须：

- 在目标硬件/VM 上关闭写缓存或明确缓存策略；在每个提交点（intent/Trial/active.next 写后/fence 写后/替换后/serviceReady/routePublication/回滚）执行真实断电；
- 重启后运行恢复，断言：无半指针、无 `serviceReady=false` 却开放路由、无 `routePublication != Published` 却开放、无丢失上一可用版本、无静默 gen1/`.bak` 降代、fence 领先时 fail closed；
- 记录磁盘/文件系统/驱动/电源策略、每点次数、失败注入方式；
- 未通过前，只能称“进程终止恢复已验证”，不得称“断电安全”。

### 6.5 运行时、ALC 与候选 A

#### 6.5.1 ALC 加载模型

- 每个**插件版本**一个 `PluginLoadContext`，`isCollectible: true`。
- 入口程序集用 Manifest 的包内路径；解析器用 `AssemblyDependencyResolver(entryPath)`；私有依赖只从插件目录解析。
- 共享清单（首期）：
  - `HIS.Portal.SDK`
  - `HIS.Portal.SDK.Packaging`（插件不应引用；若引用也共享）
  - `HIS.Portal.UI.Avalonia`
  - `Avalonia*`、`SkiaSharp*`、`HarfBuzzSharp*`、`MicroCom*`、`Tmds.*`、`System*`、`Microsoft.*`、`netstandard`、`mscorlib`、`WindowsBase`
  - 宿主明确声明的其他平台程序集（待评审，例如 `CommunityToolkit.Mvvm`）
- 不在共享清单的程序集一律私有；缺失即依赖失败，不借用宿主目录碰巧存在的副本。
- 同一版本只加载一次；不同版本不同 ALC；Trial 与正式实例不同 ALC（候选 A）。

**ALC 局限（必须写入验收）：** 不提供安全隔离、CPU/内存/崩溃隔离；原生资源不受管理；`Unload()` 只是发起；未回收记 `UnloadPending`，下次启动，不覆盖文件（B §9.3）。

#### 6.5.2 生命周期与启动激活

```text
Discovered → Loaded → Initialized → Started
                                      ├─ Stopping → Stopped
                                      └─ Faulted
```

- 发现只读 Manifest + 已提交版本目录，不加载程序集。
- 启动时 `StartupActivation` 对每个有已提交版本的插件按并发 1 冷启动：
  - `serviceReady=true`（含历史 `Published`）：冷启动正式实例；若需要会话且当前无有效会话，进入 `AwaitingSession`，**保留 Published，不降级为失败中间态、不 T10b**；登录后新实例复验并重新建立当前 gate。
  - `serviceReady=false`：T10a（正式启动 → 持久化 true → 路由准备/公开）；若需要会话且无有效会话，CAS 写 `startPhase=AwaitingSession`，释放租约，等待登录，不误回滚。
- `AwaitingSession` 不是故障：不触发 T10b、不设登录等待超时；登录后按 §6.5.7 恢复；T12/预 T10 恢复同样适用。
- 菜单可显示“启动中/等待登录/暂不可用”，但**路由执行**必须等路由闸门 `Allowed`；菜单项不得绕过闸门。
- 启动超时/异常：仅 `InitializeAsync/StartAsync` 单次调用超时/异常 → 目标插件 `Faulted/禁用`；Host 与其他插件继续。

#### 6.5.3 候选 A 时序（首个实现）

| 阶段 | 动作 | 上下文/权限 | 失败处理 |
| --- | --- | --- | --- |
| A1 | 创建 trial ALC + 实例，调用 `InitializeTrialAsync` | `ITrialPluginContext`：Identity/Diagnostics；无 Session/Navigation/Events/Notifications/Storage 写/Work/Resources | 隔离候选；不提交 |
| A2 | `CheckHealthAsync`（无副作用、可取消、可重复） | 仅健康上下文 | `Quarantined`；事务不提交 |
| A3 | T10 原子提交 | 指针提交；`serviceReady=false` | 按 §6.4.7 恢复 |
| A4 | 释放 trial 实例 + ALC | 解除引用；`Unload()` + GC 观察 | `UnloadPending` → T10b（T12 恢复指针）、隔离候选；下次启动 |
| A5 | 新 ALC + 正式实例：`InitializeAsync` + `StartAsync` | 完整 `IPluginContext`；四层授权 | 需要会话且无有效会话 → `AwaitingSession`（非故障）；启动失败/超时 → T10b |
| A6 | 正式启动成功 → 轻量就绪持久化（`serviceReady=true`）→ 路由准备/公开（§6.7.8） | 正式授权 | 就绪/准备/公开失败 → T10b；见 §6.7.8 的失败关闭证据 |

**Trial 约束：**

- Trial 不发布菜单/路由/事件/通知，不创建公开标签，不读业务数据，不调用写能力；能力请求返回 `Denied` + 审计。
- Trial 不持有用户会话；不得用 Trial 伪造/缓存旧会话。
- 提交后正式启动需要会话而当前无有效会话时，进入 `AwaitingSession`（§6.5.7）；不 T10b、不占租约、不设登录等待超时；登录后完成 T10a。
- 提交后正式启动失败/超时/就绪持久化失败/路由准备或公开失败 → T10b；不得把半启动版本暴露。

#### 6.5.4 候选 B（不实现）

- 不实现同实例 `PromoteToActiveAsync`、不冻结/提升令牌、不复用 Trial 上下文。
- 若未来评审候选 B，必须先证明：无静态/缓存 Trial 上下文、无提前注册回调、进程终止后冷启动、无令牌提升；当前证据不足。
- ABI 冻结只基于候选 A；不得因候选 B 设计而推迟候选 A 的接口冻结。

#### 6.5.5 实例登记与路由闸门

```csharp
public sealed record PluginInstanceRecord(
    string PluginId,
    string Version,
    int CommitGeneration,
    int ProcessId,
    long AlcId,
    InstanceState State,          // Starting, Ready, Stopping, Faulted
    bool ServiceReady,
    bool RoutesPublished,
    DateTimeOffset StartedAt);
```

`RouteGate` 返回：

| 结果 | 条件 | 导航结果 |
| --- | --- | --- |
| `Allowed` | §2.3 全部满足 | `Opened/Activated` |
| `PluginNotInstalled` | 无已提交版本 | `NotFound` |
| `PluginDisabled` | `disabled=true` 或 `Quarantined` | `NotFound`（审计） |
| `ServiceNotReady` | 快照 `serviceReady=false` | `Busy`（原因码 `SERVICE_NOT_READY`） |
| `AwaitingSession` | `startPhase=AwaitingSession`，等待登录 | `Busy`（`AWAITING_SESSION`） |
| `InstanceNotRunning` | 快照 true，本进程无实例 | `Busy`（`INSTANCE_NOT_RUNNING`） |
| `InstanceStarting` | 实例 Starting | `Busy`（`INSTANCE_STARTING`） |
| `RouteNotPublished` | 快照 `routePublication != Published` 或实例未登记路由 | `Busy`（`ROUTE_NOT_PUBLISHED`） |
| `GateClosed` | 关闭/停用/T10 正在 drain | `Busy`（`GATE_CLOSED`） |
| `GenerationMismatch` | 实例代际 ≠ 快照 | `Busy`（`GENERATION_MISMATCH`） |
| `RecoveryPending` | `RollbackPending`/恢复中 | `Busy`（`RECOVERY_PENDING`） |
| `DeniedByPolicy/Permission` | 站点策略/用户权限 | `Denied` |

- 闸门在所有入口调用：菜单、深链、跨插件、标签恢复、外部消息桥。
- 闸门每次读取快照（小文件）+ 内存实例登记；不得长期缓存 `Allowed`；状态/撤销/禁用事件必须立即失效。
- 菜单可显示“启动中”，但点击必须重新过闸门；不得用 UI 状态替代判定。
- `NavigationResult` 增加可选 `ReasonCode`（additive，D-CONF-11），用于把 `Busy` 细分为 `SERVICE_NOT_READY`/`AWAITING_SESSION`/`INSTANCE_NOT_RUNNING`/`INSTANCE_STARTING`/`ROUTE_NOT_PUBLISHED`/`GATE_CLOSED`/`GENERATION_MISMATCH`/`RECOVERY_PENDING`；不改变 `Opened/Activated/Denied/NotFound/Busy/Failed` 的语义。

#### 6.5.6 导航准入线性化（B04）

**问题：** 导航通过闸门后若被暂停，T10 可在其间提交，随后旧版页面被创建（TOCTOU）。

**协议：**

1. `NavigationService` 在判定前取 `NavigationAdmissionLease`，记录 `PageKey/PluginId/Version/Generation/SessionEpoch/AuthorizationDecisionId`。`CreatePage/CreateView` **不在短同步 `RouteCommitBoundary` 内，但全程持有该租约**；租约从判定前取得，直到挂载注册或放弃且已创建页面/视图清理后 `finally` 释放；期间不持 `store.lock`/提交锁。
2. **最终提交边界（唯一线性化点）：** `RouteCommitBoundary` 是同一 UI 调度器上的**短同步、不可重入事务**；只做纯内存/已缓存读取，不调用插件、不 await、不做 I/O。它在同一个边界内完成：
   - 检查 `GateOpen`、`routePublication=Published`、实例 `Ready`、`snapshot.generation == instance.commitGeneration`、`SessionEpoch`、授权决策；
   - 通过则**原子提交标签注册/挂载**并标记准入租约 `Committed`；
   - 任一失败则标记 `Aborted`，由调用方在边界外释放已创建页面/视图。
3. `GateClose`、会话/权限失效与 `RouteCommitBoundary` 使用**同一调度器边界**串行化：
   - **GateClose 先赢**：后续边界看到 `GateClosed`，导航 Abort；T10 可 drain 后提交。
   - **提交先赢**：页面已注册，随后 GateClose/失效必须走“冻结/关闭已有页面”路径，不能假装未发生；T10 的安全门看到打开页面后推迟，不得强关。
   - **会话/权限失效**与 GateClose 共享边界：失效后新提交失败；已提交页面按会话冻结/权限撤销处理，不得继续使用旧授权。
4. `RouteGate.CloseAndDrainAsync(pluginId)`：同一调度器边界置 `GateClosed` → 等待 `NavigationAdmissionLease` 计数归零（超时）→ 超时则取消本次 T10/停用并保持 `PendingActivation`/下次启动。只有本次 GateClose 是唯一关闭原因且无独立会话/权限失效时，才可显式恢复 `GateOpen` 给旧版；若 gate 已被会话/权限失效独立关闭，**不得重开**，保持关闭并走冻结/拒绝。
5. 只有 drain 完成（或安全门证明无打开页面/准入）后，T10/停用才继续；T10 后旧版不得再创建新页面。
6. 页面挂载完成/失败/关闭都必须在 `finally` 释放准入租约；`RouteCommitBoundary` 本身不等待、不回调插件。

**S29 并发时序（实际调度，不用 GUI 点击证明原子性）：**

- `RT-005a`：导航已取得租约、通过初判、暂停在 `CreatePage` 前 → 启动 T10：`GateClose` 置关闭并在 drain 等待（**尚未提交**）→ resume 导航：`RouteCommitBoundary` 看到 `GateClosed`，Abort、释放页面 → 租约归零、drain 完成 → T10 提交。断言暂停期间 T10 未提交、无旧版标签。
- `RT-005b`：导航已 `CreateView`、暂停在提交边界前 → T10 `GateClose` 并在 drain 等待 → resume：边界 Abort、释放 view、不挂载 → drain 完成 → T10 提交。断言无 view 泄漏、无旧版标签。
- `RT-005c`：**无租约的 stale handle** 跨 T10：页面/句柄不持准入租约；T10 提交后关闭/激活旧句柄必须拒绝或路由到新版本，不能服务旧版。
- `RT-005d`：drain 超时 → T10 不提交；仅当无独立会话/权限失效时显式恢复 `GateOpen` 给旧版；否则保持关闭；旧版继续服务/下次启动，无半关闭 gate。
- `RT-005h`：`CreatePage`/`CreateView` 进行中且持有准入租约 → `GateClose` 进入 drain 等待，**暂停期间 drain 不能完成、T10 不能提交** → 恢复完成后释放/拒绝旧页，租约在 `finally` 归零，drain 才完成。
- `RT-005e`：提交先赢 → 随后会话失效：页面已注册，必须立即冻结/遮罩，旧授权不可继续；不得回头删除已提交记录。
- `RT-005f`：GateClose 先赢 → 随后会话/权限失效：导航 Abort，无页面；失效与 gate 边界串行，不出现“先挂载后失效”的孤儿。
- `RT-005g`：附着前/后竞争赢家各一：提交前 GateClose → Abort；提交后 GateClose → 页面保留并冻结/等待安全门。两者都不得让 T10 与导航同时跨过 drain。

> 原子性由 `RouteCommitBoundary` 的同步边界和测试屏障证明，不由真实 GUI 操作/人工点击证明；边界内禁止 await/插件调用/I/O。

#### 6.5.7 AwaitingSession（B06）

`AwaitingSession` 是 `transaction.startPhase` 的值，不是 `VersionState`，也**不是故障**：

| 项 | 规则 |
| --- | --- |
| 进入 | 冷启动/T10a/T12a/预 T10 恢复需要会话但当前无有效会话；包括历史 `serviceReady=true + routePublication=Published` 的重启 |
| 持久化 | CAS 写 `startPhase=AwaitingSession`；**保留现有 `serviceReady` 与 `routePublication`**（历史 Published 不得降级为 None/Publishing/Failed）；不得写 `true`；仅 revision+1 |
| 超时 | **不设“等待登录”超时**；只有 `InitializeAsync/StartAsync` 单次调用超时。等待登录期间释放 `StartupLease`/`PluginOperationLease`，不占租约 |
| 路由 | 所有入口 `AWAITING_SESSION`（Busy）；菜单可显示“登录后可用”，不得开放页面；历史 Published 也不得因持久化状态放行 |
| 触发 | 有效登录/会话恢复事件按 `pluginId + generation + sessionId + startPhase` 去重；只允许一个恢复者 |
| 恢复 | 重新取 `StartupLease`/`PluginOperationLease`；CAS 复核 `generation/revision/txnId/packageHash/startPhase=AwaitingSession`；锁外创建**新实例**并复验签名/版本/依赖/权限；若历史 `serviceReady=true + Published`，重建当前 gate（不重复写 Published）；否则走 T10a/T12a 的 P1–P5；成功后才开放 |
| 权限变化 | 启动/公开前重新计算路由与能力授权；无权限则保持等待/拒绝，不用旧授权启动；注销/过期/撤销是独立失效事件 |
| 重启 | `startPhase=AwaitingSession`：无论 `serviceReady` 真假都保持等待，不 T10b、不冷启动“已就绪”；登录后按上行恢复 |
| 旧会话 | 过期/锁定/不同身份的旧会话不得触发；必须当前有效会话；不得复用旧令牌/旧 `SessionId`/旧实例 |
| 重复登录 | 重复事件只允许一个恢复；第二个得到 `Busy/AlreadyStarting`，不得创建第二实例 |

新增验收：`UP-110`（未登录不误回滚）、`UP-111`（登录后完成 T10a/T12a 并实际导航）、`UP-112`（重复登录/并发会话只一个实例）、`UP-113`（等待期间权限变化/重启恢复）、`UP-114`（已 Published+true 重启未登录：不降级、不 T10b，登录后新实例复验并重建 gate）、`UP-115`（注销/过期独立失效，旧实例/旧授权不复用）、`UP-116`（权限撤销后等待/恢复拒绝）。

**统一等待：** T10a、T12a、预 T10（Prepared/RunningTrial）恢复、历史 Published 冷启动全部走同一 `AwaitingSession`；等待无锁、可重复、幂等；不复制旧实例/旧授权。

### 6.6 路由、会话、标签、租约

#### 6.6.1 路由与标签身份

```text
PageKey = PluginId + "/" + RouteId + "/" + InstanceKey
```

- `PluginVersion` 不进入 Key；升级不产生第二个业务标签。
- `singleton` → `InstanceKey="default"`；`keyed` → 从 `RouteRequest.Parameters[keyParam]` 取值，trim、拒绝空值、`OrdinalIgnoreCase` 比较、保留原值显示。
- 标题不参与身份；标题变化不新建标签。
- 去重：已存在同 Key 且未 Closing → 激活返回 `Activated`；Closing → 等待或 `Busy`；不存在 → 创建。
- 每个入口先取 `NavigationAdmissionLease`（§6.5.6）；判定后、Create 前、挂载前均做最终 generation/session/授权复验；T10/停用必须先关闭 gate 并 drain，不得在 in-flight 导航中提交。
- 所有入口同一鉴权/闸门：菜单、深链、跨插件（需 `acceptsExternalOpen` + `navigation.openExternal:<pluginId>`）、标签恢复、旧消息桥。
- 参数总大小 ≤ 8 KB、键 ≤ 256、值 ≤ 2,048（B §6.3，待评审）；连接串/令牌/患者数据禁止作为参数。

#### 6.6.2 会话

沿用 B §7.1 的状态与流程；实现顺序：

| 事件 | 顺序 | 禁止 |
| --- | --- | --- |
| `Expired` | 1) 关闭能力/导航门；2) 更新快照 `Expired`；3) 发布 `Changed`；4) 遮罩受保护内容；5) 保留页面/草稿 | 调 `ReleaseAsync`、丢草稿、把过期当停用 |
| 同身份重认证 | 1) 新 `SessionId`；2) 更新快照/身份代际；3) 解除冻结；4) 允许重试保存；中断的 `Saving` → `SaveFailed` | 复用旧令牌/旧身份 |
| 重认证失败/取消 | 保持冻结；内存草稿保留；退出/关闭需显式放弃并审计 | 静默丢弃 |
| 不同身份 | 旧页面封存（tab 保留、内容遮罩、不可激活）；新身份不可见/不可合并；旧身份重认证恢复 | 新身份读取旧草稿 |
| 主动切换用户 | 先按停用门处理页面（有脏页则要求保存/放弃/取消），再建新会话 | 旧页面继续用旧身份 |

- 会话快照只读；不暴露密码/令牌/连接串；`JobTitles` 由身份适配器映射，插件不解释岗位字符串。
- 页面记录 `SessionEpoch`；能力调用校验页面 epoch 与当前会话；不同身份页面不能调用。

#### 6.6.3 页面与标签

| 维度 | 规则 |
| --- | --- |
| `PageLifecycle` | `Created → Open → Closing → Released`；取消/保存失败仍 `Open`；释放幂等 |
| `PageVisibility` | 仅 `Open` 可 `Active`；切换不改变草稿 |
| `PageEditState` | `Clean → Dirty → Saving → Clean`；失败 `SaveFailed`；重试 `Saving`；仅显式放弃 `Clean` |
| 关闭 | `CanClose` → 保存/放弃/取消；`SaveFailed` 不关闭、不清输入；`ReleaseAsync` 幂等 |
| 退出 | 先收集所有脏页决策；任一取消/失败取消退出；全部确认后逐页 `ReleaseAsync` → `StopAsync` → 卸载 |
| 隐藏脏页 | 仍阻止更新；切换标签/取消关闭不清草稿 |
| 会话过期 | 冻结，不释放；不改变 `PageEditState` |

**UI 挂载：**

- Host 在 UI 线程调用 `CreateView`；返回未挂载 `Control`；拒绝已挂载/TopLevel/Window。
- Host 缓存 view 长期持有，标签只持有 header；切换只改可见性，不重建 view。
- 关闭：停止交互 → 从 PageHost 移除 view → `ReleaseAsync` → 清宿主引用 → 卸载 ALC。
- 插件不得创建额外窗口/托盘/模态框；所有业务 UI 在标签内。

#### 6.6.4 租约、任务与停用门

| 租约 | 获取者 | 语义 |
| --- | --- | --- |
| `PluginOperationLease` | Runtime 停用、Updater 激活、用户切换 | 单写者；阻止新工作进入；与 Updater 共享同一实现 |
| `IBackgroundWorkRegistry` 租约 | 插件 | 启动工作前登记；`finally` 释放；取消请求不减计数 |
| `IPluginResourceRegistry` 租约 | 插件 | 原生/回调资源；实际释放后结束 |
| 事件/通知/回调 | Host 登记 | 停用时强制解除并记录残留 |

停用门顺序：

```text
获取 PluginOperationLease
→ 关闭该插件新页面/任务/回调入口
→ 检查页面/草稿/任务/通知/资源
→ IPlugin.CanStopAsync
→ StopAsync
→ 清宿主引用
→ Unload ALC + GC 观察
```

- 有页面/脏页/保存中/任务/资源 → `Busy/Refused`；继续服务旧版，不强制关页。
- 超时/ALC 未回收 → `PendingActivation/OnNextStart`；不加载候选。
- 已进入不可逆停用 → 不复用旧实例；插件可短时不可用；Host 与其他插件继续。
- 会话过期/锁定不是停用请求；不得因此 `ReleaseAsync`。

### 6.7 更新、提交、回滚与离线

#### 6.7.1 端到端顺序

```text
0. 检查更新（feed/策略）
1. 下载到 staging/<txn>/<version>.partial → 长度/哈希 → 改名 .nupkg
2. 验证（§6.1.4 1–13）→ Verified；失败 Rejected，指针不变
3. 安全解包到 plugins/<safePluginId>/versions/<version>.tmp-<txn> → 原子改名 → Staged
4. 写激活意图 Prepared（journal + revision+1；指针不变）：**同一 CAS 从已验证旧 active 捕获并不可变保存 `preTrialService`**（旧 committed identity/合法事务/历史 readiness/publication；首次安装明确 null）
5. 获取 PluginOperationLease → **关闭 RouteGate 并 drain 准入租约** → 停用门 → 停旧实例（如有）；drain 超时 → 不进入 T10
6. 创建 Trial ALC/实例（候选 A）→ 健康 → RunningTrial
7. GlobalCommitGate 内复验：generation、候选哈希、信任、撤销、依赖、反向依赖、宿主兼容
8. T10：CAS 写新快照（generation+1，committed=候选，previousGood=旧，transaction=Committed，serviceReady=false，**preTrialService=null**）→ 替换 → journal committed
9. 释放 Trial 实例/ALC（A4）
10. 新 ALC + 正式实例 Initialize/Start（A5）；需要会话且无有效会话 → `AwaitingSession`
11. 正式实例 Ready 后：CAS 写 `routePublication=Publishing`（恢复时失败关闭的 pending intent）→ CAS 写 `serviceReady=true`（T10a）；两步都不放行路由
12. 路由准备（不可见，可失败）→ CAS `routePublication=Prepared` → CAS `routePublication=Published` → 单次内存 gate swap → 路由闸门放行（§6.7.8）
13. 失败分支：
    - 2/3 失败 → Rejected；旧版不变
    - 6/7 失败 → Quarantined；RollbackPending；旧版继续/恢复
    - 9 失败 → T10b
    - 10 启动失败 → T10b；需要会话 → AwaitingSession
    - 11/12 失败（含 `routePublication` CAS 失败、T10b 写入失败）→ 失败关闭证据；重启不得自动放行；T10b/禁用
14. T10b：关闭路由 → CAS `routePublication=Failed` + `serviceReady=false`（若 CAS 失败，gate 保持关闭并由重启失败关闭）→ 释放新实例 → 隔离候选
15. T12：指针前只做旧版复验/无正式权限准备；CAS 提交恢复新代际（generation+1，serviceReady=false，routePublication=None）→ 锁外按新代际正式启动旧版 → T12a（P1–P5）就绪/公开；旧指针仍为原版的预 T10 恢复不增代际，走另一支
16. 无合格旧版 → 保持空指针/禁用目标；路由关闭；Host 继续
17. 回滚中崩溃 → 下次启动续作；重复恢复幂等；耗尽 → RecoveryFailed + 禁用
```

#### 6.7.2 T10 / T10a / T10b / T12 的精确写入

所有行都是 CAS：期望 `generation/revision/txnId/packageHash`（含 null/tombstone）；任一项不匹配返回 `StateConflict`，不写、释放自己的实例、不覆盖获胜者。

| 转换 | CAS 写入 | `generation` | `revision` | 就绪/启动/发布字段 | 路由 |
| --- | --- | --- | --- | --- | --- |
| T10 | 新快照，`committed=候选`，`previousGood=旧`，`transaction=Committed`，`startPhase=Starting`，`routePublication=None`，`preTrialService=null` | +1 | +1 | `serviceReady=false` | 关闭（目标插件） |
| T10a-P1 | CAS `routePublication=Publishing`（必须先于 true） | 不变 | +1 | `serviceReady=false`，`Publishing` | 关闭 |
| T10a-P2 | CAS `serviceReady=true` | 不变 | +1 | `serviceReady=true`，`Publishing` | 仍关闭（未 Published） |
| T10b | CAS `transaction=RollbackPending`，`routePublication=Failed`，`serviceReady=false` | 不变 | +1（每次 CAS） | false | 回滚完成前关闭 |
| T12 | CAS 恢复旧版为 `Active`，失败版 `Quarantined`，`transaction=RolledBack`，`startPhase=Starting`，`routePublication=None` | **+1（T12 CAS 新代际）** | +1 | false | 不开放，等待 T12a |
| T12a-P1 | CAS `routePublication=Publishing` | 不变 | +1 | false，`Publishing` | 关闭 |
| T12a-P2 | CAS `serviceReady=true` | 不变 | +1 | true，`Publishing` | 仍关闭 |
| P3/P4 | CAS `Prepared` → CAS `Published`（期望 gen/rev/txn/packageHash） | 不变 | +1/次 | `Published` | P4 成功后仍等 P5 gate swap |

- T12 的顺序固定：指针前只做复验/无正式权限准备；T12 CAS 新代际且 `serviceReady=false`；之后才锁外按新代际正式启动；最后 T12a 发布。不得在指针前创建正式实例或发布。
- T12 从 `previousGoodVersion`/保留版本恢复，**不读取/不复制 `preTrialService`**；`preTrialService` 只用于预 T10 恢复，T10 提交时已清空。
- T10b 只标记回滚意图并关闭入口；真正恢复指针是 T12 的提交（指针变化时 generation+1）。两者不是两次指针提交。
- T12 成功后重算 `previousGoodVersion`：取恢复点之前仍合格且保留的版本，或 `null`；不得指向失败版本/自己。
- T12 之后复用 T10a 的“发布意图→就绪→准备→发布”序列（“T12a”只是描述，不新增事务状态）。
- 旧版复验失败（撤销/哈希/依赖/宿主兼容）：跳过该版本，尝试更早的 `previousGoodVersion`；都失败则禁用目标，不得回退到未复验版本。
- T10a/T12a 的 `serviceReady` CAS 失败：即使实例已启动，路由闸门也不得放行；走 T10b。
- T10a 前若信任/撤销/站点策略已变化且不再满足，直接 T10b，不得先写 `serviceReady=true`。
- `routePublication` 失败/公开失败：按 §6.7.8 失败关闭；不得留下可点击入口。
- 旧实例/旧回调晚到：CAS 期望值已过期 → `StateConflict`；只能释放自己，不能回滚并发获胜版本。

#### 6.7.3 崩溃阶段矩阵

| 崩溃阶段 | 权威证据 | 恢复 | 路由 |
| --- | --- | --- | --- |
| 下载/验证/解包 | 无新快照 | 清理 staging/tmp；旧版不变 | 旧版按原状态 |
| `Prepared`，旧实例已停/进程退出 | 旧 active + 双槽一致；无 T10 | 隔离候选；CAS 恢复旧版合法服务状态（gen 不变）；冷启动；T10a 式就绪/公开 | 实际导航成功前不开放 |
| `RunningTrial`，进程退出 | 旧 active + 双槽一致；候选未提交 | 隔离候选；CAS 恢复旧版合法服务状态（gen 不变）；冷启动；T10a 式就绪/公开 | 实际导航成功前不开放 |
| fence 前、替换前 | 旧 active + 双槽旧 | 丢弃 `.next`；旧版可按原状态服务 | 旧版原状态 |
| fence 后、替换前 | 旧 active + 新 fence | **fail closed**；不得说“权威不变仍可读” | 不开放 |
| 替换后、journal committed 前 | 新快照（generation+1，serviceReady=false） | 视为已提交；T10a；失败 T10b | 不开放 |
| T10 后需要会话、未登录 | active + `startPhase=AwaitingSession` | 保持等待；登录后 T10a；不 T10b | `AWAITING_SESSION` |
| 历史 `Published+true` 重启未登录 | active + 双槽 + Published | 保持 Published，不降级、不 T10b；登录后新实例复验并重建 gate | `AWAITING_SESSION` |
| T10a 持久化前 | 新快照，false | T10a | 不开放 |
| T10a 持久化后、进程终止/重启（无本进程实例） | 新快照，true；重启后实例登记为空 | 冷启动新实例；失败 T10b | 实例 Ready 前不开放 |
| T10b 回滚中 | RollbackPending | 续作 T12；幂等 | 不开放 |
| T12 恢复实例启动中 | 旧版 Active，false | 完成启动 + T12a 就绪序列 | 不开放 |
| 快照/备份损坏 | 见 §6.4.7 | 有效 backup 仅当与 fence 一致；否则禁用 | 不开放 |

**`Prepared`/`RunningTrial` 恢复分支（B05）：** 旧实例可能已被停用/卸载，不能依赖它仍在内存。

| 分支 | 条件 | 动作 | 路由 |
| --- | --- | --- | --- |
| 首次安装无旧版 | active 为 null；`preTrialService` 明确为 null；候选已 Staged/Trial | 隔离候选；不创建正式实例；保留证据；插件保持未安装/禁用 | 无路由 |
| 有合格旧版 | `preTrialService` 非空且与旧 active/双槽一致；包/哈希/信任/依赖复验通过 | **CAS 恢复旧版合法服务状态**：从 `preTrialService` 取旧 `sourceTransactionState`（只允许 `Committed` 或原合法 `RolledBack`）、版本/generation/packageHash 作为身份；**不复制旧实例/旧授权，旧指针不变、generation 不变**；置 `serviceReady=false`、`routePublication=None`、`startPhase=Starting`（revision+1），完成后 `preTrialService=null`；冷启动旧版，走 T10a 式就绪→P1–P5；重新验当前会话/权限 | 实际导航成功前不开放 |
| 旧版失信 | 旧版撤销/哈希/依赖/宿主兼容失败 | 若需切换到其他合格指针 → **必须走 T12**；没有任何可证明旧版 → 禁用 | 不开放 |
| marker 缺失/错配 | `preTrialService` 缺失或与旧 active/双槽不一致，且非首次安装 | **fail closed/禁用**；不得猜旧状态、不得从旧实例/日志/授权重建 | 不开放 |
| 旧版需要会话 | 当前无有效会话 | `AwaitingSession`；不 T10b；登录后新实例复验并完成就绪/公开 | 不开放 |

**旧 committed 服务 marker 证据：** 只能来自 `active.json` 的 `preTrialService` 对象（`sourceTransactionState` 为 `Committed` 或原合法 `RolledBack`、版本、generation、txnId、packageHash、snapshotHash、历史 readiness/publication）；首次安装为明确 `null`。不得从旧实例、旧上下文、旧授权、日志文本或 UI 状态复制。旧指针未变时不得增代际；只有 T12 切换指针才写新代际。

新增验收：`RT-040`（首次安装 Prepared：`preTrialService=null`，无旧版可恢复）、`RT-041a`（Prepared→RunningTrial→杀进程→冷启动：旧 `Committed` 恢复 + **实际导航成功** + generation 不变）、`RT-041b`（同上但原合法 `RolledBack` 恢复 + 实际导航 + generation 不变）、`RT-042`（RunningTrial 旧版失信/切换必须 T12）、`RT-043`（旧版冷启动后 T10a/T12a 门禁 + 导航）、`RT-044`（已登记旧版但 `preTrialService` 缺失/错配 → fail closed/禁用，不猜测）。

#### 6.7.4 隔离、重试、禁用

- 失败版本按插件 ID/版本/包哈希/原因/事务/时间隔离；同一哈希不自动重试。
- 清除隔离需人工 + 完整复验（签名/撤销/依赖/兼容），不得重新信任已撤销签名。
- 下载暂态错误可有界重试；签名/哈希/撤销/健康失败不自动重试。
- 回滚遇文件占用/卸载失败 → `RollbackPending`，下次启动重试；目标插件不可用不阻止 Host。
- 重试耗尽 → `RecoveryFailed` + 禁用目标 + 保留证据。
- **T16 仅限有权限管理员在 Trial 开始前取消待激活**；用户取消关闭页面/取消退出不是 T16（S26），不得把 `PendingActivation` 改回 `Staged`。

#### 6.7.5 离线与 D10

| 情形 | 新激活 | 已提交版本 |
| --- | --- | --- |
| 已知吊销 | 拒绝 | T14：关闭路由、隔离、回滚/禁用 |
| 撤销信息缺失 | 拒绝 | 仅站点签名策略明确允许且在宽限内；否则关闭受影响路由 |
| 撤销信息过期 | 拒绝 | 同上；到期按 `onExpiry`（政策决定） |
| 完整性正常、无已知吊销、策略有效 | 允许（仍需签名/链/pin/兼容） | 允许，审计告警 |
| 离线无新包 | 不适用 | 继续使用已验证版本；更新失败不阻止启动 |

- 宽限上限、受影响路由、到期行为、可信时钟源由 `site-policy.json` 提供；代码不设默认值。
- 策略缺失/无效 → 不满足离线继续条件（失败关闭）；不得“默认 7 天/全部路由”。
- 恢复联网后重新拉取撤销/信任配置；序列回退拒绝；到期状态解除需新策略。

**T14 执行顺序：** 先关闭该插件路由/菜单（不再新开），再按停用门尝试停用；有脏页/任务时保留旧实例但不再新增，登记下次启动；停止成功后隔离并回滚；停止失败保留证据，下次启动处理。不得强制丢弃草稿或强制关页。

#### 6.7.6 依赖与反向依赖

- 安装期缺失/冲突/环 → `Rejected(Dependency*)`；不创建 ALC/实例。
- 已安装后依赖被移除/隔离/升级不兼容 → `RuntimeDependencyLost`；禁用/隔离依赖方，关闭路由；不混用 `Rejected`。
- 激活/回滚在 `GlobalCommitGate` 内复验候选正向依赖 + 所有已提交插件反向依赖；破坏范围/成环 → 阻止切换，给出依赖链。
- 不允许插件私带 SDK/Avalonia；共享清单固定。

#### 6.7.7 升级、降级与业务数据迁移

- 降级默认拒绝；需显式策略 + 审计（C S20）。
- 破坏性路由删除必须提升主版本；`routeId` 复用语义需评审。
- 业务数据迁移归插件/适配器：版本号、幂等、可重入、备份、可恢复、审计；更新器不执行 SQL、不调用业务代码。
- 自动更新只做向后兼容扩展；破坏性迁移必须人工批准/维护窗口，不得由自动激活触发。
- 新版本写入的数据旧版必须能容忍（expand-only）；不可逆迁移时 `RollbackPending` 升级人工处理，不得假装回滚成功。
- 首期不实现自动业务迁移。

#### 6.7.8 路由准备、公开与失败关闭（B07）

**目标：** 即使 `serviceReady=true` 已持久化、路由准备/公开失败、T10b 写盘也失败，重启后候选也不能被自动放行。

**分离阶段：**

| 阶段 | 持久化/动作 | 失败处理 | 重启判定 |
| --- | --- | --- | --- |
| P0 提交 | T10 已提交 `serviceReady=false` | T10b | 按 §6.4.7 |
| P1 发布意图 | CAS `routePublication=Publishing`（失败关闭标记）、`serviceReady=false`；不公开 | CAS 失败 → 不写 true；T10b/禁用 | `Publishing` → 不公开；T10b/禁用 |
| P2 就绪 | CAS `serviceReady=true`（T10a）；仍不公开（`Publishing`） | CAS 失败 → gate 关闭；T10b/禁用 | `serviceReady=true` 但 `Publishing` → **不公开**；T10b/禁用 |
| P3 准备 | 锁外构建路由描述/校验/分配（不可见、无状态写）；成功后 CAS `routePublication=Prepared` | 准备/CAS 失败 → CAS `Failed`；CAS 失败 → gate 关闭；T10b | `Prepared`/`Failed`/`Publishing` → 不公开；T10b/禁用 |
| P4 发布许可 | CAS `routePublication=Published`（期望 gen/rev/txnId/packageHash/`Prepared`） | CAS 失败 → gate 关闭；T10b | `Published` 但无本进程 gate → 冷启动后重新验证/公开；实例 Ready 前不公开 |
| P5 公开 | **单次内存 gate swap**（无 I/O/回调/分配；设计为不可失败） | 进程在 swap 前/后终止 → 重启不继承 gate；重新验证后建立 | 只有实例 Ready + `Published` + gate open 才开放 |

**规则：**

- P1 必须先于 P2；不得先写 `serviceReady=true` 再写发布意图。P1 的 CAS 失败时，`serviceReady` 保持 false，不得进入 T10a。
- `routePublication` 只能按 `None → Publishing → Prepared → Published` 或 `→ Failed` 转移；不得从 `Failed` 直接回 `Published`，必须 T10b/重新提交。
- P3 准备失败、P4 CAS 失败：gate 保持关闭；T10b 尝试 CAS `Failed` + `serviceReady=false`。**若 T10b 的 CAS 也失败**，gate 仍在内存关闭，重启按 `Publishing/Prepared/Failed` 失败关闭，不自动放行候选。
- 重启时 `serviceReady=true` 且 `routePublication=Publishing/Prepared/Failed`：不得当作正常冷启动服务；必须 T10b/禁用并保留证据。只有 `Published` 才允许在实例 Ready 后重新验证/公开。
- P5 是“可验证的非失败原子交换”：只做一次引用替换；不做文件名/注册表/网络/插件回调/分配。若实现仍可能抛异常，视为实现缺陷，不是正常恢复路径；测试必须证明 swap 无 I/O/分配/回调。进程在 swap 前/后终止时，重启不继承 gate，从持久化状态重新建立。
- **不夸大保证：** 若 active/fence/backup/journal 全部损坏或同时丢失，无法证明任何版本；只能禁用/人工恢复，不承诺自动恢复。

**T10b 写盘失败的负例（必须测试）：**

| 测试 ID | 场景 | 期望 |
| --- | --- | --- |
| `UP-120` | T10a true 已写；P3 准备失败；T10b CAS 也失败；kill；重启 | `Publishing/Failed` + true → 不公开候选；T10b/禁用；无旧版则禁用 |
| `UP-121` | P1 `Publishing` 后、P2 true 前 kill；重启 | `serviceReady=false + Publishing` → T10b/禁用；不自动完成 T10a |
| `UP-122` | P4 `Published` 后、P5 swap 前 kill；重启 | gate 关闭；冷启动并重新准备，实例 Ready 后才开放；不因 `Published` 单独放行 |
| `UP-123` | P5 后 kill；重启 | 重新建立 gate；旧进程开放状态不继承；实例 Ready 后开放 |
| `UP-124` | P3 失败、T10b 成功 | 旧版恢复；无候选路由/入口残留 |

> 不再使用“发布前可短暂允许”的表述；任何“短暂允许”都不是可接受设计。原 UP-106 已删除，由 UP-120–124 取代（见 §7.3）。

### 6.8 宿主更新与插件更新分离

| 维度 | 宿主/启动器更新 | 插件更新 |
| --- | --- | --- |
| 触发 | 启动器检查/下载/应用 | Updater 检查/下载/暂存/激活 |
| 文件 | Host EXE/DLL、运行时、SDK | 插件版本目录 |
| 生效 | 重启宿主（启动器替换） | 安全门后激活或下次启动 |
| 回滚 | 启动器备份/交换 | 版本指针 + 上一可用版本 |
| 状态 | 启动器 `update-state.json` | 插件 `active.json`/`journal.jsonl` |
| 禁止 | 运行中覆盖自身 | 运行中覆盖插件 DLL |
| 首期 | 不实现启动器；现有外部启动器保持原样 | 平台实现 |

规则：插件 Updater 不修改 Host/SDK/Avalonia/启动器；宿主升级不删除插件数据/版本；宿主升级后重校验插件兼容，不兼容则隔离/禁用，不阻止 Host 启动；两者失败域独立。

---

## 7. 测试、故障注入与验收矩阵

### 7.1 测试分层

| 层 | 内容 | 环境 | 证据 |
| --- | --- | --- | --- |
| 单元 | Manifest/PageKey/页面状态/会话/策略/状态机/信任判定 | 无 UI | xunit JSON/TRX |
| 打包向量 | 合法/无签名/坏签名/篡改/非允许/撤销/过期/撤销过期/伪根/大小/路径 | 测试 PKI，进程内根 | `results/*.json` |
| 状态 | 提交点终止、并发、损坏、备份、恢复、幂等 | 子进程 + 临时 NTFS 目录 | journal/快照/哈希 |
| 运行时 | ALC、私有依赖、类型身份、页面挂载、草稿、释放、卸载 | 真实 Avalonia 桌面 | 截图/弱引用/诊断 |
| 更新 | T10/T10a/T10b/T12、回滚、隔离、离线、依赖 | 子进程 + fixture | 状态/事件/审计 |
| 桌面 smoke | 空宿主、v1/v2、标签、退出、DPI | Windows x64 | 自测 JSON/截图 |
| 断电 | 真实断电/缓存丢失 | 独立环境 | 录像/日志/恢复报告 |

### 7.2 故障注入点

`IFaultInjector` 只存在于测试工程/TestDriver；生产构建不含注入分支，或由编译符号 + 环境变量双重门禁。

| 点 | 注入 | 断言 |
| --- | --- | --- |
| `PKG_AFTER_VERIFY` | Kill/Throw | 未解包；无 Staged |
| `PKG_BEFORE_UNPACK` | FailWrite | Rejected；无半成品 |
| `PKG_AFTER_UNPACK` | Kill | 恢复为 Staged 或清理；无 Active 变化 |
| `STATE_BEFORE_INTENT` | Kill | 旧指针 |
| `STATE_AFTER_INTENT` | Kill | 旧指针；候选隔离 |
| `STATE_BEFORE_FENCE` | Kill/FailWrite | active 旧；不替换 |
| `STATE_AFTER_FENCE` | Kill | fence 领先 → fail closed；不采用旧 active/`.bak` |
| `STATE_FENCE_ONE_SLOT` | 删除/损坏一槽 | fail closed；不补槽/不兜底 |
| `STATE_BEFORE_REPLACE` | Kill/FailReplace | 旧指针；`.next`/fence 可诊断 |
| `STATE_AFTER_REPLACE` | Kill | 新快照可解释；serviceReady=false |
| `STATE_R1_PLAN` | Kill | 重新计划；无提交 |
| `STATE_R2_START` | Kill | 无状态写；重启重新计划 |
| `STATE_R3_CAS` | FailCAS | StateConflict；不覆盖；实例释放 |
| `STATE_BEFORE_SERVICE_READY` | Kill/FailWrite | 不开放；恢复 T10a/T10b |
| `STATE_AFTER_SERVICE_READY` | Kill | true 持久化；无实例不开放 |
| `STATE_DURING_ROLLBACK` | Kill | RollbackPending；续作幂等 |
| `STATE_AFTER_ROLLBACK` | Kill | 旧版 Active；无新提交 |
| `RT_AFTER_TRIAL` | Kill | 候选不公开 |
| `RT_BEFORE_FORMAL_START` | FailStart | T10b |
| `RT_AFTER_FORMAL_START` | Kill | true 前不开放 |
| `RT_AWAITING_SESSION` | Kill/登出 | 保持等待；不 T10b；登录后 T10a |
| `RT_AFTER_GATE` | 并发屏障 | stale admission 不创建页面 |
| `RT_COMMIT_BOUNDARY` | 屏障/同步边界 | 最终 gate/版本/sessionEpoch/授权检查+标签注册原子；边界内无 await/插件/I/O |
| `RT_SESSION_INVALIDATE` | 会话/权限失效 | 与 GateClose 同边界；提交后冻结、提交前 Abort |
| `RT_BEFORE_MOUNT` | 并发屏障 | stale 页面释放；不挂载 |
| `RT_GATE_DRAIN` | 超时 | 不 T10；旧版继续/下次启动 |
| `ROUTE_PUBLISH_PREPARED` | FailPrepare | 不公开；T10b |
| `ROUTE_PUBLISH_PUBLISHED` | Kill/FailCAS | gate 关闭；重启不自动公开 |
| `ROUTE_GATE_SWAP` | Kill | 重启重建；不继承开放 |
| `RT_BEFORE_ROUTE_PUBLISH` | FailPublish | 不公开；T10b；无“短暂允许” |
| 文件占用 | 打开版本 DLL | PendingActivation/下次启动 |
| 双进程 | 同时提交 | 一成功一 Busy；无双指针 |
| 损坏 | 截断/翻位/非法 JSON/删 `.bak` | active 与 fence 一致才用；否则 fail closed/禁用；不 gen1/降代 |
| 撤销 | 测试根签撤销；注入时钟 | 已知拒绝；过期拒绝新激活 |
| 权限 | 缺能力/错路由/跨插件 | Denied + 审计 |
| 会话 | 过期/重认证/不同身份 | 不丢草稿；旧身份不可见 |

### 7.3 场景矩阵（S1–S32 映射）

> 阶段：P1=S0–S4，P2=S5–S6，P3=S7–S8，PROD=政策/PKI/断电后。状态均为“设计”，不是已运行。

| 规格场景 | 测试 ID | 阶段 | 期望 | 证据 |
| --- | --- | --- | --- | --- |
| S1 无插件启动 | HOST-001 | P1 | 空工作区正常 | 截图/日志 |
| S2 未签名/坏签名 | PKG-002/003 | P1 | Rejected；Active 不变 | 向量 JSON |
| S3 安装期缺依赖 | PKG-010 | P1 | Rejected(DependencyMissing)；不加载 | 验证结果 |
| S3b 运行期失去依赖 | UP-020 | P2 | RuntimeDependencyLost；禁用/隔离 | 状态/审计 |
| S4 重复打开 | RT-004 | P1 | Activated；标签不增 | 计数/弱引用 |
| S5 草稿时更新 | UP-011 | P2 | PendingActivation；不关页 | 状态/草稿 |
| S6 ALC 无法卸载 | RT-020 | P1 | 下次启动；不覆盖 | 诊断 |
| S7 健康失败 | UP-030 | P2 | RolledBack；旧版 Active | 事务/路由 |
| S7b T10b | UP-031/032/033 | P2 | 撤销入口/回滚/禁用 | 状态 |
| S8 离线 | SEC-030 | P2 | 已验证版本可用 | 启动日志 |
| S9 越权能力 | SEC-010 | P1 | Denied + 审计 | 审计 |
| S10 移除/替换 | RT-030 | P1 | Host/其他插件不受影响 | 菜单/事件 |
| S11 哈希不符 | PKG-005 | P1 | Rejected(HashMismatch) | 向量 |
| S12 Manifest 损坏 | PKG-006 | P1 | Rejected(ManifestInvalid) | 向量 |
| S13 RID/SDK 不兼容 | PKG-007 | P1 | Rejected(HostOrSdkIncompatible) | 向量 |
| S14 磁盘满 | PKG-020 | P1 | Rejected(UnpackFailed)；无半成品 | FS 快照 |
| S15 解包后指针前崩溃 | ST-040 | P2 | Staged/清理；无 Active 变化 | journal |
| S16 提交点崩溃 | ST-041..046 / ST-052 / UP-040 | P2 | 按 §6.4.7/§6.7.3 | 快照/fence |
| S17 回滚崩溃 | UP-041 | P2 | RollbackPending 续作 | journal |
| S18 回滚文件占用 | UP-042 | P2 | 下次启动；当前可用 | 诊断 |
| S19 并发更新 | ST-030 | P2 | 单写者；Busy | 双进程 |
| S20 降级 | UP-050 | P2 | 默认拒绝；显式批准+审计 | 审计 |
| S21 待激活吊销 | SEC-021 | P2 | Quarantined；不激活 | 撤销表 |
| S22 依赖成环 | PKG-011 | P1 | Rejected(DependencyCycle) | 验证 |
| S23 有页面移除 | RT-031 | P1 | 不强制关；下次启动清理 | 页面/状态 |
| S24 后台任务更新 | UP-012 | P2 | PendingActivation | 租约 |
| S25 宿主升级不兼容 | UP-060 | P3 | 插件隔离；Host 继续 | 兼容矩阵 |
| S26 用户取消关闭/退出 | RT-011 | P1 | 保留草稿；PendingActivation | 状态 |
| S27 管理员取消待激活 | UP-013 | P2 | T16→Staged；指针不变 | 状态 |
| S28 破坏反向依赖 | UP-021 | P2 | 阻止切换；记录链 | 依赖图 |
| S29 提交前并发导航 | RT-005a–h | P2 | 全程持准入租约；GateClose/drain 与提交边界串行；创建挂起时 drain 不完成；提交前 Abort、提交后冻结；超时仅在无独立失效时恢复 GateOpen | 导航/租约 |
| S30 Trial 写/通知 | SEC-040 | P2 | Denied + 审计 | 审计 |
| S31 撤销过期 | SEC-022 | P2 | 新激活拒绝；Active 按策略 | 策略/审计 |
| S32 首装健康失败 | UP-032 | P2 | 空指针；隔离 | 状态 |

**T10/T10a/T10b/T12 生产验收（对应 PLAN-1 增量，不复用实验实现）：**

| 测试 ID | 场景 | 期望 |
| --- | --- | --- |
| UP-100 | T10→T10a 正常；无终止 | T10 先提交 false；正式实例启动后 P1 `Publishing` → P2 true → P3/P4/P5；路由仅在实例 Ready + `Published` + gate swap 后开放；进程退出后无实例 → 不开放；冷启动后重新验证再开放 |
| UP-101 | T10 后、正式启动前终止 | 指针新代际、false；路由 `SERVICE_NOT_READY`；恢复 T10a；二次恢复 no-op |
| UP-102 | 正式实例启动后、true 持久化前终止 | 路由仍关闭；恢复 T10a；不得用已启动内存实例放行 |
| UP-103 | true 已持久化、进程终止/重启（**重启后没有当前进程实例**） | 不得假定同进程 Ready；路由 `INSTANCE_NOT_RUNNING`；冷启动新实例并 Ready 后才开放 |
| UP-104 | T10b 正式启动失败 | 撤销入口；回滚旧版；候选 Quarantined；旧路由恢复 |
| UP-105 | T10b 就绪持久化失败 | 旧版恢复；候选路由从不公开 |
| UP-107 | T10b/T12 回滚中终止 | 下次启动续作；幂等；指针字节/代际不变或只按 T12 提交 |
| UP-108 | 无合格旧版 | 目标禁用；路由关闭；重复恢复 disabled-noop |
| UP-109 | 并发 T10 同插件 | 单写者；一成功一 Busy；无双指针/双 Active |

> 这些测试的故障注入是**显式注入/进程终止**，不是 OS I/O/ACL 故障，也不是断电；通过它们不等于生产断电验收。

**R1 B01–B08 新增验收索引：**

| 审查项 | 新增/更新验收 | 关键断言 |
| --- | --- | --- |
| B01 恢复锁 | `ST-060`（T10a 恢复无死锁）、`ST-061`（T12 恢复无死锁） | 短锁计划/锁外启动/短锁 CAS；无持锁回调/重入写 |
| B02 静默倒代 | `ST-050`–`ST-067` | 双槽均须合法/相邻；最新槽坏不得用旧槽/旧 active；按插件 bootstrap；索引登记但删光不得新建 |
| B03 CAS 不足 | `ST-056`、`ST-057`、`UP-109` | 过期 gen/rev/txn/packageHash 写入返回 Conflict；旧回调不覆盖新事务 |
| B04 路由 TOCTOU | `RT-005a`–`RT-005h` | 全程持租约（创建不在短边界内）；创建挂起时 GateClose 只能等 drain；提交前 Abort、提交后冻结；超时仅在无独立失效时恢复 GateOpen |
| B05 旧版恢复支路 | `RT-040`–`RT-044` | `preTrialService` 持久证据；旧 Committed/原 RolledBack 恢复；gen 不变；实际导航；marker 缺失/错配 fail closed |
| B06 AwaitingSession | `UP-110`–`UP-116` | 未登录不误回滚；登录完成并实际导航；单实例；历史 Published 不降级；注销/权限撤销独立 |
| B07 公开失败持久性 | `UP-120`–`UP-124` | true 后失败 + T10b 写盘失败 + 重启也不放行；准备/公开分离 |
| B08 切片拓扑 | `D-TOPO` | 任务 ID/依赖/切片顺序一致；S0 不依赖 S1+；Runtime 等 S2 恢复验收 |

**B02/B03 关键负例：**

| 测试 | 场景 | 期望 |
| --- | --- | --- |
| `ST-050` | T10 提交 gen2 后 active 损坏；`.bak` 为有效 gen1；fence gen2 | 不得采用 gen1；fail closed/禁用；保留证据 |
| `ST-051` | active 损坏 + 只有目录扫描可见 gen2 | 目录扫描不作权威；无 fence 一致证据 → fail closed |
| `ST-052` | fence 写后、active 替换前 kill | active gen1 + fence gen2 → 不自动采用 gen1，也不自动完成 gen2 |
| `ST-053` | active 替换后、journal committed 前 kill | active gen2 == fence → 采用 gen2；journal 幂等补记 |
| `ST-054` | 重放旧 active gen1/fence 旧副本 | 低代际/CAS 期望不符 → 拒绝；不得降代 |
| `ST-055` | 一个 fence 槽损坏/两槽不相邻 | **fail closed**；不得用另一槽兜底 |
| `ST-062` | 最新 fence-B 损坏；旧 fence-A 与旧 active 恰好匹配 | **fail closed**；旧槽不是兜底，不接受旧代际 |
| `ST-063` | bootstrap 只写成一个槽后中断；或两槽缺失但存在其他 store 证据 | **fail closed**；不补槽/不删坏文件/不自动初始化 |
| `ST-064` | 两槽缺失、store 根为空/索引为空（真正未初始化） | 仅此情形允许显式 bootstrap（A0/B1）；首次 T10 前无路由 |
| `ST-065` | A 已安装（索引有 A）；首次安装 B（B 无条目、无命名空间证据） | 只初始化 B 的 A0/B1 与索引条目；A 的 active/双槽/代际不变；B 可首装，不被 A/包缓存阻塞 |
| `ST-066` | B 已在索引登记 `Initialized`，但 B 双槽/active 全缺失（删光） | **fail closed**；不得重新 bootstrap/当新建；保留索引/证据，人工恢复 |
| `ST-067` | 历史有效正常中断：两槽相邻且 active 对最高槽完整匹配 | 按断点表采用 active；不得用 `.bak`/目录扫描 |
| `ST-056` | T10a 启动期间并发 T12/T10 获胜 | 旧 T10a CAS 返回 Conflict；停止自己的实例；不覆盖获胜版本 |
| `ST-057` | T12 恢复期间并发提交 | 指针/CAS 期望失配 → 停止恢复实例；不回滚获胜者 |
| `ST-060` | T10a 恢复：R2 启动后 R3 CAS | 无死锁；锁外启动；CAS 成功才放行；失败不写 |
| `ST-061` | T12 恢复：R2 旧版启动、R3a/R4/R5 | 无死锁；不持锁回调；冲突停止实例 |

**B06/B07 新增验收：**

| 测试 | 场景 | 期望 |
| --- | --- | --- |
| `UP-110` | T10 后正式启动需要会话、当前未登录 | `AwaitingSession` 持久化；不 T10b、不超时回滚；路由 `AWAITING_SESSION` |
| `UP-111` | 登录后恢复 | 只创建一个正式实例；T10a + P1–P5；实例 Ready + `Published` 后放行 |
| `UP-112` | 重复登录/并发会话事件 | 单实例；第二个 `Busy/AlreadyStarting`；无第二 ALC/页面 |
| `UP-113` | 等待中权限变化/重启 | 不用旧授权；重启保持 AwaitingSession；登录后重新计算权限 |
| `UP-114` | 历史 `Published+true` 重启、未登录 | 保留 Published，不降级、不 T10b；路由 AWAITING_SESSION；登录后新实例复验并重建 gate |
| `UP-115` | 注销/会话过期 | 独立失效；旧实例/旧授权不复用；所有入口关闭 |
| `UP-116` | 等待期间权限撤销 | 不启动/不公开；恢复后仍拒绝，不用旧授权 |
| `UP-117` | T12/预 T10 恢复需要登录 | 无锁等待；登录后新实例复验；重复事件幂等 |
| `UP-120` | true 已写；P3 失败；T10b CAS 也失败；kill/重启 | 不公开候选；T10b/禁用；无旧版则禁用 |
| `UP-121` | P1 Publishing 后、P2 true 前 kill | false + Publishing → 不自动 T10a；T10b/禁用 |
| `UP-122` | P4 Published 后、P5 swap 前 kill | gate 关闭；重启后实例 Ready 且重新准备才开放 |
| `UP-123` | P5 后 kill | 不继承旧进程 gate；重启重新建立 |
| `UP-124` | P3 失败、T10b 成功 | 旧版恢复；无候选入口残留 |

### 7.4 验收矩阵（目标 → 任务/测试/门禁）

| 目标/约束 | 依据 | 设计 | 任务 | 测试 | 门禁 | 当前 |
| --- | --- | --- | --- | --- | --- | --- |
| 空宿主可启动 | ADR-0001；B 10.1 | §3.4 | P2-011 | HOST-001 | G1–G5 | 设计 |
| 宿主零业务/零数据库 | ADR-0003；B 2.2 | §3.3 | P2-010/091 | G1–G16 | RG-1 | 设计 |
| 所有业务页在标签内 | ADR-0001/0003 | §3.4/§6.6 | P2-051/090 | RT-004/010 | G7/G8 | 设计 |
| 仅签名可信插件 | ADR-0001 | §6.1/§6.2 | P2-030/031 | PKG-001..010 | G15 | 设计 |
| 先验证后解包 | D5 | §6.1.4 | P2-031/033 | PKG-020 | G15 | 设计 |
| 发布者 SPKI pin | D6 | §6.2.2 | P2-031/081 | PKG-004 | G15 | 设计 |
| 双 pin 轮转 | D6 | §6.2.2 | P2-081 | PKG-030 | RG-3 | 设计 |
| 已知吊销拒绝 | D10 | §6.2.3 | P2-032/080 | SEC-021 | G15 | 设计 |
| 缺失/过期拒绝新激活 | D10 | §6.7.5 | P2-080 | SEC-022 | G15 | 设计 |
| 离线宽限政策注入 | D10 | §6.3.2/§6.7.5 | P2-080/082 | SEC-030 | RG-4 | 设计（政策未决） |
| 原子快照+journal+备份 | D7 | §6.4 | P2-040..044 | ST-001..061 | G14 | 设计 |
| 提交高水位/降代拒绝 | B02 | §6.4.4/§6.4.7 | P2-041/043 | ST-050..067 | G14 | 设计 |
| 全写 CAS/旧回调 | B03 | §6.4.4/§6.7.2 | P2-041/042/071 | ST-056/057、UP-109 | G14 | 设计 |
| 恢复锁分阶段 | B01 | §6.4.5/§6.4.7 | P2-043/044 | ST-060/061 | G14 | 设计 |
| 导航准入线性化 | B04 | §6.5.6 | P2-063 | RT-005a–h | G9/G14 | 设计 |
| Prepared/RunningTrial 恢复 | B05 | §6.4.7/§6.7.3 | P2-043/072 | RT-040–044 | G14 | 设计 |
| AwaitingSession | B06 | §6.5.7 | P2-060/071 | UP-110–117 | G14 | 设计 |
| 路由准备/公开分离 | B07 | §6.7.8 | P2-071/072 | UP-120–124 | G14 | 设计 |
| 设计任务图 | B08 | §5.1–5.3 | P2-002 | D-TOPO | DG-1 | 设计 |
| 锁/并发/恢复 | D7 | §6.4.5/§6.4.7 | P2-042/043 | ST-030/040/060 | RG-1 | 设计 |
| 断电验收 | D7 | §6.4.8 | P2-101 | PL-001..008 | RG-4 | **阻断** |
| Trial 隔离/无路由 | 候选 A | §6.5.3 | P2-070 | SEC-040 | G9 | 设计 |
| T10 后不开放 | C §3.2 | §6.7.2 | P2-071 | UP-100 | G14 | 设计 |
| T10a 先持久化再放行 | C §3.2/T10a | §6.7.2 | P2-071 | UP-101 | G14 | 设计 |
| 本进程实例门 | C §2.4 | §6.5.5 | P2-063/071 | UP-102 | G14 | 设计 |
| T10b 回滚 | C §3.2 | §6.7.2 | P2-071/072 | UP-031 | G14 | 设计 |
| T12 幂等恢复 | C §3.2 | §6.7.2 | P2-072 | UP-041 | G14 | 设计 |
| 草稿保护 | B 5.2/5.3 | §6.6.3 | P2-052 | RT-011 | G8 | 设计 |
| 会话冻结/封存 | B 7.1 | §6.6.2 | P2-060 | RT-012 | G8 | 设计 |
| 四层权限/审计 | B 7.2/7.4 | §6.3 | P2-061 | SEC-010 | G9 | 设计 |
| 旧访问只在插件 | ADR-0003 | §3.5 | P2-091 | G4/G11 | RG-1 | 设计 |
| 首业务插件证据门槛 | ADR-0004 | §8.5 | P2-104 | 评审 | RG-5 | **另设** |
| 生产 PKI | D6 | §6.2.5 | P2-102 | PKG-100 | RG-4 | **阻断** |

### 7.5 验证命令

**当前基线（本轮未运行；仅记录命令）：**

```powershell
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
$root = 'F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal'

& $dotnet --info
& $dotnet test "$root\HIS.Portal.slnx" -c Debug --no-build --no-restore --nologo -m:1
```

**实验复现（本轮未运行；仅记录）：**

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File experiments/plan-1/scripts/run-all.ps1
pwsh -NoProfile -ExecutionPolicy Bypass -File experiments/plan-1/C/run-t10.ps1
```

**平台切片（批准后；路径/项目名以 S0 创建为准）：**

```powershell
& $dotnet build "$root\HIS.Portal.slnx" -c Debug -p:Platform=x64
& $dotnet test "$root\HIS.Portal.slnx" -c Debug --no-build --no-restore --nologo -m:1
pwsh -NoProfile -File "$root\tests\acceptance\run-platform.ps1" -Phase S3
pwsh -NoProfile -File "$root\tests\packaging\run-vectors.ps1"
pwsh -NoProfile -File "$root\tests\state\run-crash-matrix.ps1"
pwsh -NoProfile -File "$root\tests\acceptance\run-power-loss.ps1" -DryRun
# 设计任务图静态校验（P2-002 固化；不构建、不运行插件）
pwsh -NoProfile -File "$root\tools\verify-design-graph.ps1"
```

### 7.6 当前未运行/未验证清单

- 未运行任何构建、测试、应用、实验；未重跑 23/23 或 53/53。
- 未生成生产/测试证书；未写 OS 信任库；未接生产 PKI/撤销服务。
- 未验证真实断电、磁盘缓存丢失、卷拔出、网络文件系统。
- 未验证生产规模并发、多 Windows 会话/RDP、125% DPI、多显示器、第二台机器。
- 未验证真实 Avalonia PageHost 下的全部控件/原生资源卸载。
- 未验证 WebView2 生产隔离/导航白名单（首期不做 Web 插件）。
- 未验证 NestJS/旧 Oracle/旧 DLL/报表/打印/真实身份。
- 未选择首个真实业务插件；未取得生产菜单/岗位/调用频率证据。
- 未实现候选 B；未验证同实例提升/令牌。
- 未验证生产安装/ACL/更新主体/启动器。

## 8. 门禁、冻结与发布

### 8.1 设计/实现停点

| 停点 | 条件 | 未满足 |
| --- | --- | --- |
| FG-0 设计审查 | ChatGPT 审查本文件；冲突登记有结论 | 不创建源码 |
| FG-1 空宿主 | S0 通过；G1–G5；D-TOPO；无业务类型；**不依赖 S1+ SDK 行为/中性 fixture** | 不进入加载 |
| FG-2 加载与 ABI 草案 | S3 通过；**S2 的 P2-043/044 恢复验收完成**；中性插件独立编译；PageKey/租约/页面状态测试 | 不冻结插件 ABI |
| FG-3 状态格式 | S2 通过；**D-CONF-01 已确认**；D7 设计基线已授权（生产介质/断电归 RG-4） | 不冻结 State 格式 |
| FG-4 包/信任 | S1 向量 + D-CONF-02/03 已确认；D5/D6 设计基线已授权（生产 PKI/部署归 RG-4） | 不启用生产信任 |
| FG-5 Trial ABI | S5 T10/T10a/T10b/T12 通过；候选 A 端到端；**D-CONF-06/12 已确认** | 不冻结 Trial ABI |
| FG-6 平台发布 | S7 全绿；v1/v2；门禁；发布检查 | 不发布平台 |
| FG-7 生产试点 | 政策/PKI/断电/安全/部署批准 | 不进生产 |

### 8.2 架构门禁

| 门禁 | 检查 | 失败 |
| --- | --- | --- |
| G1 项目依赖 | Host/Runtime/SDK/State/Packaging/Updater 无 `plugins/**`、`HIS.Plugins.*`、`HIS.Portal.App` | 构建失败 |
| G2 程序集依赖 | `System.Reflection.Metadata` 扫描输出，禁止业务程序集/命名空间 | 构建失败 |
| G3 业务类型 | 禁止 `IVisitRepository`、`VisitRecord`、`PageKind`、`DemoModuleFactory`、`HIS.Portal.Modules.*` | 构建失败 |
| G4 业务字符串 | 源码/资源扫描 `Oracle`、`OraOLEDB`、`Data Source=`、`User Id=`、`Password=`、业务路由字面量 | 构建失败（白名单） |
| G5 发布包 | 不含 fixture/`tests/**`/`experiments/**`/业务 DLL | 发布失败 |
| G6 SDK 兼容 | Manifest `apiVersion`/宿主范围/RID/依赖逐项 | 拒绝安装/激活 |
| G7 ALC 行为 | 加载/私有依赖/类型身份/挂载/关闭/卸载 | 测试失败 |
| G8 去重/草稿 | 重复打开、SaveFailed、取消关闭、退出取消 | 测试失败 |
| G9 权限 | 未授权能力/路由拒绝 + 审计；签名可信未授权仍拒绝 | 测试失败 |
| G10 fixture 隔离 | fixture 只在 tests，不进 Host/发布 | 构建/发布失败 |
| G11 数据访问 | Host/Runtime/SDK/UI 无 DB 客户端；Updater 仅 feed `HttpClient` | 构建失败 |
| G12 旧项目隔离 | Host 不引用 App；App 不进入平台发布 | 构建失败 |
| G13 实验隔离 | `experiments/**` 不进解决方案/发布 | 构建失败 |
| G14 状态格式 | 无 `readiness.json` 旁路；快照/commit-fence/CAS/代际/恢复不变量；`serviceReady`/`routePublication` 在快照内 | 测试失败 |
| G15 信任/撤销 | 无签名/坏链/pin 不匹配/已知吊销/过期/回退序列均拒绝 | 测试失败 |
| G16 审计 | 必需字段；无 PII/令牌/连接串；失败关闭 | 测试失败 |
| DG-1 设计任务图 | 由 §5.2 任务表生成依赖校验并与阶段条件等值：43 ID 唯一、依赖存在、无后向边、S0 不依赖 S1+、S1/S2 共用 P2-014、Runtime 依赖 S2 恢复验收；不手写任务级 DAG | 设计审查失败 |

### 8.3 ABI 冻结时机

| ABI | 冻结条件 | 不冻结的内容 |
| --- | --- | --- |
| 插件面 `IPlugin`/`IPluginContext`/`IPluginPage`/UI 契约 | S3 通过 + 一个外部编译 fixture + 真实标签挂载/关闭/卸载 | Trial 接口（等 S5） |
| `IPluginTrial`/`ITrialPluginContext`/健康 | S5 候选 A 端到端 T10/T10a/T10b/T12 + 失败回滚 | 候选 B/提升令牌 |
| Manifest `schemaVersion=1` | S1 向量 + 负例 + 兼容矩阵 | 未来字段 |
| 包/信任格式 | D5/D6 设计基线 + S1 向量 + D-CONF-02/03 确认；生产 PKI/部署是 RG-4 | 生产 feed 细节 |
| State 格式 | D7 设计基线 + D-CONF-01 确认（FG-3）；生产介质/断电是 RG-4，不是格式冻结前提 | 生产 ACL/部署 |
| 路由/会话/页面状态 | S4 + 会话/权限/租约测试 + D-CONF-12 确认 | 业务权限映射细节 |
| Trial/回滚 | S5 + D-CONF-06/12 确认；T10b/T12a 通过 | 候选 B/生产试点 |

### 8.4 发布门禁

- RG-1 平台可启动：S0–S3；空宿主、单插件、标签/草稿/释放；G1–G10。
- RG-2 平台可更新：S4–S6；Trial A；T10/T10a/T10b/T12；撤销/离线 seam；G14/G15。
- RG-3 平台可发布：S7；v1/v2；回滚；门禁；发布包；签名 Host。
- RG-4 生产试点：FG-7；**D5/D6/D7 生产部署政策与 D10 站点政策批准**；生产 PKI；断电；安全/隐私/部署评审；站点验收。
- RG-5 首业务插件：ADR-0004/A §8 证据门槛；不由平台验收替代。

### 8.5 首业务插件证据门槛（不放宽）

必须至少有：

1. 生产菜单/组件 ID 到业务功能的映射；
2. 权限/岗位/数据范围的可追溯证据；
3. Oracle/DLL/HTTP/报表/打印依赖清单；
4. 读写/事务边界与回退办法；
5. 非生产测试数据/脱敏方案；
6. 业务负责人/验收人；
7. A §8 评分表 + 硬性排除项检查；
8. 迁移/回退/灰度计划。

**中性 fixture 通过不等于业务插件可迁移；平台闭环也不等于首业务证据齐全。**

## 9. 变更文件、关键取舍与待人工决定

### 9.1 本阶段变更

| 文件 | 变更 |
| --- | --- |
| `docs/architecture/portal-platform-implementation-design.md` | **新增后本轮修订**（B01–B08 闭环、D-CONF-01/06/12、UP-103 更正） |

未修改：`portal-platform-implementation-design-review-r1.md` 审查记录、正式源码、测试、A/B/C 规格、ADR、实验、旧门户、PortalPrototype、NestJS、`third_party`、`AGENTS.md`、`CONTEXT.md`。未提交、未发布、未接触生产、未运行代码/实验。

### 9.2 关键取舍

| 取舍 | 选择 | 理由 | 代价/缓解 |
| --- | --- | --- | --- |
| 新 Host vs 原地改造 App | 新建 `HIS.Portal.Host`，App 冻结为 M1 基线 | 不破坏已验收 M1；可对照；避免大爆炸改造 | 短期重复壳代码；用 P2-091/G12 保证不引用；平台稳定后评审归档 App |
| Trial 候选 | A（提交后重建） | 可证明提交前无正式权限；PLAN-1 只验证冷启动风格 | 双初始化/资源；用租约/超时/卸载诊断 |
| Trial 期间旧版可用性 | **Trial 前停旧实例**（首实现） | 同一时刻只有一个可服务版本，简化权限/租约/路由；符合 C 6.2 “已停用则暂不可用” | Trial 期间目标插件暂不可用；若站点要求 trial 期间旧版继续，改为 trial 先行、T10 前停旧，并补路由/会话/权限验证（不作为首实现） |
| 包格式 | NuGet Author 签名 | 官方工具链/内容完整性；PLAN-1 已验证 | 官方 CLI 信任库限制；用官方库 API + 自定义链/pin；仓库签名不信任 |
| 发布者身份 | SPKI pin + keyId | 重签不漂移；可轮转 | 需 trust 配置/运维；测试证书不得生产 |
| 状态介质 | JSON + journal + backup | 可审计/可恢复/无服务依赖 | 需严格 flush/断电验收；性能足够（插件数少） |
| 恢复点证明 | active + **commit-fence** 双槽，不采用旧 `.bak` 降代 | 避免静默倒代；fence 领先时 fail closed | 栅栏领先会造成目标插件暂不可用；需人工恢复；断电验收 |
| 事务写 | 所有写入 CAS gen/rev/txnId/packageHash | 防旧回调覆盖新事务；可判定并发获胜者 | 调用方必须处理 Conflict/释放实例；接口更严格 |
| 路由公开 | `Publishing/Prepared/Published/Failed` 分离，先失败关闭意图再准备/许可 | true 后失败 + T10b 写盘失败也不会重启放行 | 状态字段增多；需测试重启/公开失败 |
| 需要会话 | `AwaitingSession` 非故障，不设登录等待超时 | 避免未登录被误回滚；登录后完成 T10a | 目标插件可能长时间“等待登录”；需 UI/审计 |
| 导航准入 | 准入租约 + 同一短同步提交边界 + drain | 关闭 gate→drain→T10，消除 TOCTOU；提交前 Abort、提交后冻结 | 导航延迟/超时；drain 超时会推迟 T10 |
| SDK 拆分 | SDK + SDK.Packaging + UI.Avalonia | 依赖方向可执行；插件面纯净 | 工程多；用命名/评审控制 |
| generation/revision | 指针代际 + 写修订 | T10a 不破坏实例门；恢复可判新旧 | 需 C §5 勘误；FG-3 关闭直到确认 |
| 路由闸门读快照 | 每次打开读小快照 + 实例登记 | 不缓存过期 Allow；撤销即时 | IO 开销可接受；失败即拒绝 |
| 审计 | 本地 JSONL + 哈希链 | 简单/可导出/无服务 | 非防篡改；集中采集待政策 |
| Web 插件 | 首期不做 | 降低 UI/导航/原生风险 | WebView 经验留待后续 |
| 业务迁移 | 不自动执行 | 更新器不碰业务数据；避免不可逆 | 迁移由插件/适配器负责；破坏性人工窗口 |

### 9.3 仍需人工决定（仅政策/授权，不含技术细节）

1. **D10 站点离线宽限**：上限、到期受影响路由、到期行为、可信时钟源、恢复联网条件。**生产验收阻断。**
2. **D6 生产 PKI**：根/签发/发布者证书所有者、HSM/保管、根轮换周期、撤销分发渠道/SLA、trust/revocation/site-policy 签署权。
3. **D7 生产介质/部署**：每用户 store vs 机器级 store + 服务账户；ACL；保留/配额；断电验收环境与判据。
4. **D5 生产包/feed**：正式 feed/镜像、TLS/代理、是否要求仓库签名、包大小/配额；生产部署政策批准 NuGet Author 签名（设计方向已授权）。
5. **审计/隐私**：保留期、集中采集、脱敏规则、谁可读。
6. **首业务插件**：按 ADR-0004/A §8 选择；平台验收不能替代。
7. **M1 App 处置**：平台稳定后归档/删除/保留为样例。
8. **宿主更新主体**：启动器/服务/手工；首期不实现，但部署政策需明确。
9. **是否允许第三方/非内部插件**：ADR-0001 首期仅内部；若改变需新 ADR。

**技术设计已自行决定、不需人工逐项批准的事项：** 工程拆分、接口命名（评审可调整）、锁顺序、CAS/fence、路由闸门状态、`AwaitingSession`、路由准备/公开状态、测试注入点、canonical JSON、审计字段、候选 A 时序、SDK.Packaging 端口方向。若审查认为其中某项属于政策，再升级为人工决定。

**不属于站点决策的事项：** `D-CONF-01/06/12` 是技术语义/规格对齐，由 ChatGPT/规格所有者确认，不得写入 `site-policy`，也不得以“站点批准”替代规格勘误。

### 9.4 建议 ChatGPT 重点审查的问题

1. `generation`/`revision` 拆分（D-CONF-01）是否可接受；若不接受，是否有不依赖 sidecar 的替代；是否同意“不阻塞 S0/S2 编码，只阻塞 FG-3 格式冻结”。
2. T12a 复用 T10a 就绪/公开序列（D-CONF-06）是否符合 C §3.2；是否应按 `RolledBack` 单独定义就绪步骤。
3. `RolledBack + serviceReady + routePublication=Published`（D-CONF-12）是否与 C §2.3 的事务语义冲突；如何做最小规格勘误。
4. Updater 通过 `SDK.Packaging` 端口取得 Runtime 租约（D-CONF-03）是否满足 B 的依赖方向。
5. 候选 A 在 Trial 前停旧实例的可用性取舍是否可接受；是否要求 Trial 期间旧版继续。
6. 每用户 store 的篡改边界（§3.2）是否满足站点安全要求；是否必须机器级 store/服务。
7. 断电验收判据与测试次数是否足够；是否需要第三方/硬件级验证。
8. 首业务插件证据门槛（§8.5）是否覆盖 ADR-0004 的全部要求。

### 9.5 B01–B08 闭环对照（R1/R2）

| B | R1 问题 | 修订位置 | 新增/更新验收 | 状态 |
| --- | --- | --- | --- | --- |
| B01 | 恢复持锁调用 T10a/T12 可能自锁 | §6.4.5 恢复 R1/R2/R3；§6.4.7 | `ST-060`/`ST-061`：恢复无死锁；锁外启动/短锁 CAS | 已修订 |
| B02 | 损坏 active 后采用旧 `.bak` 静默倒代 | §6.4.1/6.4.4/6.4.7 双槽基线、按插件 bootstrap、索引、fail closed | `ST-050`–`ST-067`：最新槽坏不得兜底；A 装后 B 首装只初始化 B；已登记 B 删光不得重建 | 已修订 |
| B03 | T10a 旧结果覆盖新事务 | §6.4.4 CAS；§6.7.2 全部 CAS；旧回调释放 | `ST-056`/`ST-057`、`UP-109`：过期 gen/rev/txn/packageHash → Conflict | 已修订 |
| B04 | 闸门后暂停，T10 后创建旧版页面 | §6.5.6 全程持租约/创建不在短边界/GateClose/drain/提交边界；§6.6.1 | `RT-005a`–`RT-005h`：创建挂起 drain 不完成、T10 不提交；提交前 Abort、提交后冻结；超时仅无独立失效时 GateOpen | 已修订 |
| B05 | Prepared/RunningTrial 旧实例已停、无恢复分支 | §6.4.7 分支表；§6.7.3 分支 | `RT-040`–`RT-044`：`preTrialService` 恢复旧 Committed/原 RolledBack、实际导航、gen 不变；marker 缺失/错配 fail closed | 已修订 |
| B06 | 启动需要会话与超时回滚冲突 | §6.5.7；§6.5.2/6.5.3；§6.4.7 | `UP-110`–`UP-117`：未登录不误回滚；历史 Published 不降级；注销/权限独立 | 已修订 |
| B07 | true 后公开失败且 T10b 写盘失败，重启再启用 | §6.7.8 准备/提交/公开分离；§6.7.1/6.7.2；UP-106 删除“短暂允许” | `UP-120`–`UP-124`：失败关闭；重启不自动放行 | 已修订 |
| B08 | S1/S2 依赖与 S0 退出条件不一致 | §5.1/5.2/5.3：任务表唯一权威，删除手写 DAG，阶段图仅阶段；D-TOPO 由表生成/等值 | `D-TOPO`、`P2-002`：43 ID/依赖/阶段条件校验；不维护手图 | 已修订 |
| D-CONF-01 | generation/revision 字面冲突 | §6.4.6；附录 D | 不阻塞 S0/S2 编码；阻塞 FG-3 格式冻结 | 待规格确认 |
| D-CONF-06 | T12a 就绪序列未在 C 明确 | §6.4.6；§6.7.2；附录 D | 不阻塞 S0/S2/S5 编码；阻塞 FG-5 ABI 冻结 | 待规格确认 |
| D-CONF-12 | `RolledBack + serviceReady` 与 C §2.3 字面差异 | §2.3；§6.4.6；附录 D | 不阻塞 S0/S2/S5 编码；阻塞 FG-5 ABI 冻结 | 待规格确认 |

**R2 对照（R2 判定；不擅称 PASS）：**

| 项 | R2 判定 | 本轮修订 | 最小反例/验收 ID |
| --- | --- | --- | --- |
| B01 | PASS（不改） | §6.4.5 保持 | ST-060/061 |
| B02 | FAIL → 已修 | §6.4.1/6.4.4/6.4.7：双槽均须合法、相邻、active 对最高槽完整匹配；单槽/最新槽坏不得兜底；仅可证明空 store 显式 bootstrap | `ST-062`（最新槽坏+旧槽/旧 active 匹配）、`ST-063`（bootstrap 中断/有证据）、`ST-064`（真正空 store 才 bootstrap） |
| B03 | PASS（不改） | §6.4.4/6.7.2 CAS 保持 | ST-056/057、UP-109 |
| B04 | FAIL → 已修 | §6.5.6：GateClose/drain 与同一 UI 调度器提交边界串行；提交前 Abort、提交后冻结；drain 超时显式 GateOpen | `RT-005a/b`（暂停→close→T10 等→resume→Abort→drain→T10）、`RT-005c`（无租约 stale handle）、`RT-005d`（超时 GateOpen）、`RT-005e/f/g` |
| B05 | FAIL → 已修 | §6.4.7/6.7.3：CAS 恢复旧版合法服务状态（旧指针/gen 不变）、旧 marker 来自 `preTrialService`、T10a 式就绪/公开；切换其他指针走 T12 | `RT-041a/b`（实际导航成功）、`RT-042`（旧版失信走 T12/禁用）、`RT-043/044` |
| B06 | FAIL → 已修 | §6.5.2/6.5.7/6.4.7：历史 `Published+true` 重启也进入 AwaitingSession，保留 Published、不降级不 T10b；登录后新实例复验并重建 gate | `UP-114`（Published 重启未登录）、`UP-115/116`（注销/权限撤销）、`UP-117`（T12/预 T10 等待） |
| B07 | PASS（不改） | §6.7.8 P1–P5 保持 | UP-120–124 |
| B08 | FAIL（轻微）→ 已修 | §5.3 删除手写任务级 DAG，任务表唯一权威；阶段图仅阶段；D-TOPO 由表生成/等值 | `D-TOPO`、`P2-002`：43 ID/依赖/阶段条件；不维护手图 |

**R3 对照（R3 判定；不擅称 PASS）：**

| 项 | R3 判定 | 本轮修订 | 最小验收 |
| --- | --- | --- | --- |
| B02 | FAIL → 已修 | §6.4.1：按插件命名空间 + `plugins.index.json` 权威；A 装后 B 首装只初始化 B；登记后删光/索引缺失 fail closed；删除旧的单槽兜底规则 | `ST-065`（A 后首装 B）、`ST-066`（B 登记后双槽删光不得 bootstrap）、`ST-062–064` |
| B04 | CHANGES → 已修 | §6.5.6：`CreatePage/CreateView` 不在短边界内但**全程持准入租约**至挂载/放弃清理；新增 `RT-005h`；超时仅无独立失效时 GateOpen | `RT-005h`（创建挂起 drain 不完成/T10 不提交）、`RT-005a–g` |
| B05 | FAIL → 已修 | §6.4.2/6.4.7/6.7.3：新增 `preTrialService` 持久字段；Prepared 同 CAS 捕获；跨 RunningTrial；T10 清空；预 T10 恢复后清空；T12 不复制 | `RT-041a/b`（Committed/RolledBack 恢复+实际导航+代际不变）、`RT-044`（缺失/错配 fail closed）、`RT-040` |
| B06 | PASS（不改） | §6.5.7 保持 | `UP-110–117` |
| B08 | PASS（不改） | §5.3 保持 | `D-TOPO` |
| T12/预 T10 | PASS（不改） | §6.4.5/6.4.7/6.7.2 保持 | `RT-041a/b`、`RT-042`、`UP-120–124` |

**本轮一致性检查（静态）：** B01–B08 均有设计位置/验收；B02 按插件 bootstrap/索引、B04 全程租约、B05 `preTrialService` 已覆盖；UP-103 为“重启后无当前进程实例”；UP-106 的“短暂允许”已删除；D-CONF-01/06/12 均明确为技术勘误、非站点政策、非 S0 前置。任务表静态校验结果：43 个任务 ID、43 个唯一、0 个缺失依赖、0 个后向边；`P2-030→P2-022`、`P2-040→P2-014`、`P2-050→P2-043/044`、`P2-020/P2-040→P2-014` 已对齐。未运行代码/实验。

## 10. 附录

### 附录 A：状态/事务/路由不变量清单

1. 每个插件最多一个 `committedActiveVersion`；非空时必须指向 `Active`。
2. `candidateVersion != committedActiveVersion`；Trial 不发布路由/菜单/写能力。
3. `previousGoodVersion` 是已确认、保留、可复验的版本；不指向失败版本/自己。
4. `serviceReady=false` 或 `routePublication != Published` 时不得以该版本发布路由，也不得用旧/候选实例顶替。
5. 路由准入 = 快照版本 + `generation` + `serviceReady` + `routePublication=Published` + 本进程实例 Ready + 有效准入租约（§2.3）。
6. T10 是新版本指针的提交点；T10a 先持久化就绪再放行；T10b 是提交后失败的回滚入口；T12 是恢复到旧版本的提交点；T12a 复用 T10a 就绪/公开序列。
7. 失败版本 `Quarantined`；回滚事务 `RolledBack`；两者不互斥。
8. 损坏快照不自动 gen1/`.bak` 降代；只有 active 与 commit-fence 一致才是可证明恢复点；否则 fail closed/禁用。
9. 同插件单写者；第二写者 `Busy`；所有事务写入 CAS 期望 gen/rev/txnId/packageHash；读者见完整快照。
10. 审计失败不得静默放行敏感操作；`AwaitingSession` 不是故障、不设登录等待超时。

### 附录 B：关键文件/目录约定

```text
<install>/HIS.Portal.Host.exe
<install>/trust-anchors.json
<install>/plugins/                 # 可选；不存在=空宿主
%PROGRAMDATA%\HIS.Portal\trust\trust.json(.cms)
%PROGRAMDATA%\HIS.Portal\trust\revocation.json(.cms)
%PROGRAMDATA%\HIS.Portal\trust\site-policy.json(.cms)
%LOCALAPPDATA%\HIS.Portal\store\...
%LOCALAPPDATA%\HIS.Portal\logs\...
%LOCALAPPDATA%\HIS.Portal\audit\...
```

### 附录 C：当前证据索引（准确路径）

| 证据 | 路径 |
| --- | --- |
| PLAN-1 总结论 | `experiments/plan-1/VERDICT.md:3-10,18-33,37-51` |
| T10 增量 | `experiments/plan-1/C/T10-REPORT.md:5-17,34-46,48-64` |
| A 证据 | `experiments/plan-1/A/artifacts/A-host-evidence.json`；`A/Plan1.A.Host/LoadContexts.cs:15-122` |
| B 证据 | `experiments/plan-1/results/B.json`；`experiments/plan-1/B/README.md` |
| C 证据 | `experiments/plan-1/results/C.json`、`C-T10.json`、`C-regression.json`；`C/src/Plan1.C.Store/Storage.cs:98-115,142-198`、`T10.cs:168-262`、`Transaction.cs:466-537` |
| 当前源码 | `src/HIS.Portal.App/**`（具体行见 §1.2/§4.1） |
| 当前测试 | `tests/HIS.Portal.Tests/**`（23 个 `[Fact]`） |
| 当前发布 | `artifacts/publish-r1/win-x64/HIS.Portal.App.exe`（仅存在性） |
| 规格 B | `docs/architecture/plugin-sdk-runtime-spec.md`（§2.1、§3.2、§4、§5、§6.2.2、§7、§9、§11、§13.2、§14） |
| 规格 C | `docs/architecture/plugin-update-rollback-spec.md`（§2–§8、§10–§12、§16、§18.1） |
| 复审 | `docs/architecture/portal-platform-spec-review-r5.md:6-87`、`r6.md:3-75,77-145` |

### 附录 D：规格冲突/待审查勘误登记

| ID | 位置 | 冲突/缺口 | 本设计处理 | 需要谁确认 |
| --- | --- | --- | --- | --- |
| D-CONF-01 | C §5 “每次有效写入递增 generation” vs C §2.4/§3.2 T10a | T10a 写 serviceReady 会使 generation 变化，实例门失配 | 拆 `generation`（指针）/`revision`（写修订）；**不阻塞 S0/S2 编码**，阻塞 FG-3 格式冻结直到确认 | ChatGPT 审查 + 规格复审 |
| D-CONF-02 | C §4.2/§11 “证书指纹” vs D6 SPKI pin | 指纹随重签漂移；D6 要求 SPKI/keyId | SPKI 为身份；指纹仅诊断 | 规格复审确认 D6 优先 |
| D-CONF-03 | B §2.1 Updater 仅 SDK 包契约 vs C §6.1 更新器通过 Runtime 取得租约 | Updater→Runtime 会违反依赖方向 | SDK.Packaging 定义端口，Runtime 实现，Host 注入 | 规格复审确认端口方案 |
| D-CONF-04 | B §6.2.2 Trial ABI 未定 vs 本设计要求 `IPluginTrial` | 需新增/选择接口 | 候选 A + 独立 `IPluginTrial`；S5 后冻结 | ChatGPT + SDK 评审 |
| D-CONF-05 | B §4.1 InstanceKey 大小写“待评审，默认忽略” | 未冻结 | `OrdinalIgnoreCase` 比较，保留显示 | SDK 评审 |
| D-CONF-06 | C §3.2 T10b/T12 未明确恢复实例的就绪序列 | 回滚后如何放行不明 | T12 恢复指针，T12a 复用 T10a 就绪/公开序列；**不阻塞 S0/S2/S5 编码**，阻塞 FG-5 ABI 冻结 | 规格复审 |
| D-CONF-07 | C §2.2/§2.3 serviceReady 在快照事务内 vs PLAN-1 sidecar | 实验不是生产格式 | 生产放快照；sidecar 仅证据 | 已在设计中明确 |
| D-CONF-08 | B §3.3 `.pkg` 示例 vs D5 NuGet `.nupkg` | 文件扩展名 | 统一 `.nupkg`；`.pkg` 只作文档示意 | 评审确认 |
| D-CONF-09 | B §13.2 B-D2 包大小/超时等“待评审” | 实现需要默认 | 配置化；测试默认沿用 B；生产值待评审 | 评审 |
| D-CONF-10 | C §12.4 “已 Active 失败开放” vs D10 站点宽限 | 默认行为不同 | 无站点策略=失败关闭；有策略按策略 | 站点授权方 |
| D-CONF-11 | B §8.1 `NavigationResult` 无原因码 | 路由闸门需要 `SERVICE_NOT_READY`/`INSTANCE_NOT_RUNNING` 等 | 增加可选 `ReasonCode`（additive）；不改变现有枚举语义 | SDK 评审 |
| D-CONF-12 | C §2.3 `serviceReady` 描述为 `Committed` 内标志 vs T12 `RolledBack` 后需就绪 | 回滚后旧版无法按原文放行 | 允许 `RolledBack` + `serviceReady=true` + `routePublication=Published` + 实例 Ready；**不阻塞 S0/S2/S5 编码**，阻塞 FG-5 ABI 冻结 | 规格复审 |

### 附录 E：证据边界声明（必须随设计引用）

- 本设计没有把 PLAN-1 的 `readiness.json` 当生产格式；生产 `serviceReady` 在 `active.json` 事务内。
- 本设计没有把测试证书/测试根当生产信任；生产 PKI 未建立。
- 本设计没有把 gen1/`.bak` 回退当生产代际；生产只采用 active 与 commit-fence 一致的恢复点，fence 领先/缺失一律 fail closed。
- 本设计没有把 Win32/`TopLevel` 观察当生产 Avalonia 页面宿主证明；生产仍需真实 PageHost/DPI/多显示器验收。
- 本设计没有把 `Process.Kill` 当断电；断电验收未执行，生产发布阻断。
- 本设计没有声称候选 B 可用；候选 B 未建模、未验证。
- 本设计没有声称 D5/D6/D7/D10 已正式批准；只是按用户批准的方向做实施设计。

---

**本文件结束。** 下一步：ChatGPT 独立审查；若通过，按 FG-0 → S0/S1 的停点启动实现；任何规格冲突按附录 D 先确认，不暗改。
