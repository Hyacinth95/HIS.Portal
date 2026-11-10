# 插件 SDK 与运行时规格（B）

> **状态：PLAN-0 修订稿，待复审和批准。** 本文定义可实施、可验收的契约草案，但不是实施授权；规格批准前不启动平台编码。
>
> **文档编号：** B\
> **日期：** 2026-11-09\
> **修订：** PLAN-0（基于 dsh-baton 初稿）\
> **上游：** [A：旧门户能力盘点](legacy-portal-capability-inventory.md)、[C：插件更新与回滚规格](plugin-update-rollback-spec.md)、[ADR-0001](../adr/0001-trust-and-run-plugins.md)、[ADR-0002](../adr/0002-stage-and-activate-plugin-updates.md)、[ADR-0003](../adr/0003-own-legacy-access-in-business-plugins.md)、[ADR-0004](../adr/0004-inventory-before-selecting-first-business-plugin.md)、[下一步范围](portal-platform-next-scope.md)

## 0. 范围

本文回答四个问题：

1. 插件包如何声明自己（Manifest）。
2. 宿主如何发现、加载、创建页面、激活、保存、关闭、释放和停用一个插件。
3. 插件如何获得会话、权限、路由、事件、通知和诊断能力，且不越过宿主。
4. 宿主如何证明自己没有编译依赖任何业务插件。

**非目标：** 不定义业务页面、不选择首个业务插件、不定义业务数据库迁移、不定义生产安装 UI 的视觉设计、不定义进程外隔离方案（另立 ADR）。包格式、信任根、证书轮换/撤销和状态介质在 C 中仍标为待评审。

## 1. 术语与状态命名空间

A 的能力 ID 在本文件中原样复用；C 复用同一 ID。为避免“Active”一词在不同层混淆，本文按包、运行时和页面三个层面记录状态，**任何文档不得使用未限定层的裸 `Active`**：

| 命名空间 | 所有者 | 值 | 含义 |
| --- | --- | --- | --- |
| `VersionState` | C（更新器） | `Downloaded`、`Verified`、`Staged`、`PendingActivation`、`Trial`、`Active`、`Retained`、`Rejected`、`Quarantined` | 版本可运行状态；`RollbackPending/RolledBack` 只用于事务 |
| `PluginRuntimeState` | B（运行时） | `Discovered`、`Loaded`、`Initialized`、`Started`、`Stopping`、`Stopped`、`Faulted` | 插件实例状态，试运行实例不会自动获准对外服务 |
| `PageLifecycle` | B（宿主） | `Created`、`Open`、`Closing`、`Released` | 页面生命周期 |
| `PageVisibility` | B（宿主） | `Active`、`Inactive` | 标签可见性 |
| `PageEditState` | B（页面） | `Clean`、`Dirty`、`Saving`、`SaveFailed` | 草稿和保存状态 |

只有 C 的已提交版本、`serviceReady=true` 且本进程同版本实例就绪时可注册公开路由。`serviceReady` 是 C 事务记录中的布尔标志，不是状态枚举。`PluginRuntimeState.Started` 表示初始化完成。页面切换仅改变可见性。

其他术语沿用 [CONTEXT.md](../../CONTEXT.md)：门户宿主、业务插件、中性测试插件、插件专属适配器、待激活版本、上一可用版本。

## 2. 工程边界与依赖方向

### 2.1 生产工程和 UI 契约

| 工程 | 职责 | 允许引用 | 禁止引用 |
| --- | --- | --- | --- |
| `HIS.Portal.Host` | 窗口、标签、导航、会话展示、通知中心、设置、诊断、插件管理 UI | SDK、Runtime | 任何 `HIS.Plugins.*`、任何业务程序集、业务 SQL/连接串 |
| `HIS.Portal.SDK` | 公共契约、Manifest 模型、路由/事件/权限/通知接口、错误码 | 仅 BCL | Host、Runtime、Updater、任何插件 |
| `HIS.Portal.UI.Avalonia`（待批准） | Avalonia 页面展示契约 | SDK、宿主共享的 Avalonia | Host、Runtime、业务插件 |
| `HIS.Portal.Runtime` | 发现、加载、ALC、生命周期、权限执行、事件总线实现、卸载诊断 | SDK | Host、任何业务插件 |
| `HIS.Portal.Updater` | 包下载、验证、暂存、激活记录、回滚、隔离 | SDK 的包契约（不引用 Runtime/Host） | 任何业务插件、Host UI |

依赖方向：

```
Host ───────────► SDK + UI.Avalonia
  │
  └─────────────► Runtime ─────► SDK

UI.Avalonia ────► SDK + Avalonia

Updater ────────► SDK（仅包契约）

Plugin ─────────► SDK + UI.Avalonia + Avalonia（共享 UI 框架；不引用 Host/Runtime/Updater）
```

插件**不得**引用 Host、Runtime、Updater 或另一个插件的实现程序集。插件可编译引用 SDK、UI.Avalonia 和宿主共享的 Avalonia 包，但发布包不得携带这些共享程序集（见 3.3）。插件之间只能通过宿主提供的事件、导航和能力接口交互。

### 2.2 宿主零业务引用的定义

“零业务引用”是可自动验证的，不是团队约定：

1. Host/Runtime/Updater 的项目文件不得出现对 `plugins/**` 或 `HIS.Plugins.*` 的 `ProjectReference`/`Reference`。
2. 编译输出与发布输出不得包含业务插件程序集、测试插件程序集或业务类型。
3. Host/Runtime 源码不得出现业务命名空间、业务页面枚举、业务仓储接口、业务 SQL、Oracle 连接串或硬编码业务路由。
4. Host/Runtime 的 NuGet 依赖不得引入业务包。
5. 插件只能通过 Manifest 和 SDK 被发现；删除 `plugins/` 目录后宿主必须能正常启动。

门禁实现见第 11 节。

## 3. Manifest

### 3.1 最小业务无关示例

`sample.neutral` 是贯穿本文的中性测试插件，不对应任何 HIS 业务：

```json
{
  "schemaVersion": 1,
  "id": "sample.neutral",
  "version": "1.0.0",
  "displayName": "Neutral Test Plugin",
  "entry": {
    "assembly": "lib/net10.0/Sample.Neutral.dll",
    "type": "Sample.Neutral.NeutralPlugin"
  },
  "sdk": {
    "apiVersion": "1.0",
    "minHostVersion": "0.1.0",
    "maxHostVersion": "0.2.0"
  },
  "runtime": {
    "framework": "net10.0",
    "rid": "win-x64"
  },
  "routes": [
    {
      "id": "main",
      "title": "Neutral Test",
      "instance": "singleton",
      "requestedPermission": "sample.neutral.open"
    }
  ],
  "capabilities": [
    "notifications.publish",
    "events.publish"
  ],
  "dependencies": []
}
```

### 3.2 字段约束

| 字段 | 必填 | 类型 | 约束与校验 |
| --- | --- | --- | --- |
| `schemaVersion` | 是 | int | 首期为 `1`；不支持的值直接拒绝 |
| `id` | 是 | string | `^[a-z][a-z0-9]*([.-][a-z0-9]+)+$`，3–128 字符；全局唯一、发布后不可变；`portal.` 前缀保留给宿主 |
| `version` | 是 | string | SemVer 2.0.0；构建元数据允许但不参与身份/排序；同一 `id` 的版本目录不可覆盖 |
| `displayName` | 是 | string | 1–80 字符；纯文本；不得含标记或路径 |
| `entry.assembly` | 是 | string | 包内相对路径；必须以 `.dll` 结尾；不得含 `..`、绝对路径、盘符、UNC；文件必须存在 |
| `entry.type` | 是 | string | 完整类型名；加载后必须实现 `IPlugin`；不得是抽象类/接口 |
| `sdk.apiVersion` | 是 | string | `major.minor`；主版本必须与宿主 SDK 相同，宿主次版本 ≥ 插件次版本 |
| `sdk.minHostVersion` | 是 | string | SemVer；`<=` 当前宿主版本 |
| `sdk.maxHostVersion` | 是 | string | SemVer；`>=` 当前宿主版本；必须 ≥ `minHostVersion` |
| `runtime.framework` | 是 | string | 首期只允许 `net10.0` |
| `runtime.rid` | 是 | string | 首期只允许 `win-x64`；未来可扩展；不接受通配或空值 |
| `routes` | 是 | array | 1–64 项；`id` 在插件内唯一，匹配 `^[a-z][a-z0-9-]{0,63}$` |
| `routes[].title` | 是 | string | 1–80 字符；纯文本；仅用于默认标签标题，不参与身份 |
| `routes[].instance` | 是 | string | `singleton` 或 `keyed`；首期只实现这两种 |
| `routes[].keyParam` | 条件 | string | `instance=keyed` 时必填；必须是参数名，匹配 `^[a-zA-Z][a-zA-Z0-9_]{0,31}$` |
| `routes[].requestedPermission` | 是 | string | 路由访问申请 ID。宿主用受控策略绑定 `(PluginId, RouteId)`；缺失策略或申请 ID 未被平台认可时拒绝。平台可以增加约束。公开入口须由平台显式配置 |
| `routes[].acceptsExternalOpen` | 否 | bool | 默认 `false`；为 `true` 才允许其他插件导航进入 |
| `capabilities` | 是 | array | 0–32 个字符串；必须来自第 7.3 节目录；重复项拒绝 |
| `dependencies` | 是 | array | 0–32 项；每项 `{id, versionRange, optional}`；不得依赖自身；不得成环 |
| 未知字段 | - | - | `schemaVersion=1` 下拒绝未知字段；`x-` 前缀的扩展字段忽略并记录诊断 |

**Manifest 本身不构成信任。** Manifest 由包签名封套保护；插件不能通过写 `trusted: true` 或伪造 `publisher` 获得信任。Manifest 中的 `capabilities` 只是**申请**，不是授权（见第 7 节）。

### 3.3 包布局

```text
sample.neutral.1.0.0.pkg
├── manifest.json
├── [签名元数据]            # 由 C 的包格式决定；不要求独立 .sig 文件
└── lib/
    └── net10.0/
        ├── Sample.Neutral.dll
        └── <私有依赖>.dll
```

约束：

- 包根只能有 `manifest.json`、签名封套和 `lib/`、`assets/`；不得有可执行安装脚本。
- `lib/net10.0/` 内允许私有依赖，但**不得**包含 `HIS.Portal.SDK.dll`、`HIS.Portal.UI.Avalonia.dll`、`Avalonia*.dll` 或宿主共享程序集清单内的文件；发现即拒绝安装（避免类型身份冲突）。
- 路径大小写不敏感冲突、符号链接、目录穿越、超长路径、重复文件均拒绝。
- 单包默认上限 100 MB、解压后 250 MB、文件数 5,000；可由宿主策略收紧。**待评审。**
- `assets/` 只读；插件运行期写入必须走 `IPluginStorage`，不得写包目录。

### 3.4 版本与兼容

- `version` 是包版本；`sdk.apiVersion` 是契约版本；`minHostVersion/maxHostVersion` 是宿主兼容范围；三者独立。
- 兼容规则：SDK 主版本相同、宿主 SDK 次版本 ≥ 插件编译次版本；宿主版本落在 `[minHostVersion, maxHostVersion]` 内。
- 任一不满足：安装阶段 `Rejected(HostOrSdkIncompatible)`，不得进入 `Staged`。
- 版本比较使用 SemVer 优先级；构建元数据不参与比较。
- 插件升级不得改变 `id`；`routeId` 在同一主版本内不得复用为不同语义；删除路由视为破坏性变更，必须提升主版本。

## 4. 路由与标签身份

### 4.1 标识

```text
PageKey = PluginId + "/" + RouteId + "/" + InstanceKey
```

- `PluginId`：Manifest `id`，全局唯一。
- `RouteId`：Manifest `routes[].id`，插件内唯一。
- `InstanceKey`：
  - `instance=singleton`：固定为 `default`。
  - `instance=keyed`：由宿主从 `RouteRequest.Parameters[keyParam]` 取值，去空白、URL 安全编码；大小写策略待评审（默认忽略大小写，避免同一业务键产生重复标签）；空值拒绝。
- `PluginVersion` **不进入** `PageKey`。页面实例在创建时绑定当时加载的版本；升级不得让同一业务标签变成两个。
- 显示标题不参与身份；标题变化不得导致新标签。

示例：

```text
sample.neutral/main/default
sample.neutral/detail/CASE-001
```

宿主不得理解 `CASE-001` 的业务含义，只把它当作不透明实例键。

### 4.2 重复打开

`INavigationService.OpenAsync` 的规则：

1. 解析路由，先按宿主受控策略检查当前会话、用户权限和调用插件能力，再计算 `PageKey`。菜单、深链、跨插件调用、标签恢复和激活已有标签均走同一检查。
2. 若已存在同 `PageKey` 页面且未在关闭中：激活该标签，返回 `Activated`；不得创建第二个页面。
3. 若页面正在关闭：等待关闭完成或返回 `Busy`；不得并发创建。
4. 若不存在：调用页面工厂 → 创建标签 → 返回 `Opened`。
5. 任何失败返回明确结果，不抛到宿主 UI 线程。

**验收：** 连续两次打开 `sample.neutral/main/default`，标签数不增加，第二次返回 `Activated`。关闭后再次打开才创建新实例。

### 4.3 旧菜单映射

兼容期由迁移映射表维护，而不是让宿主理解旧字段：

```text
legacyMenuId → pluginId / routeId / parameterMap
```

映射表是**插件或迁移配置**的责任；宿主只接受 `pluginId/routeId/instanceKey`。A 的 `CAP-MENU-004` 中“`ZJ.handleId → componentHandle`、参数以 `|` 分隔、`{connstring}` 注入”不得进入新宿主。

## 5. 生命周期

### 5.1 插件运行时状态

```text
Discovered → Loaded → Initialized → Started
                                      │
                                      ├── Stopping → Stopped
                                      └── Faulted
```

| 状态 | 进入条件 | 允许的宿主动作 | 失败去向 |
| --- | --- | --- | --- |
| `Discovered` | Manifest 解析、包验证通过（验证细节见 C） | 创建加载上下文 | 验证失败 → 不进入运行时；C 记录 `Rejected` |
| `Loaded` | 入口程序集加载、`IPlugin` 类型解析成功 | 调用 `InitializeAsync` | 加载异常 → `Faulted`；C 记录 `Quarantined`（有上一可用版本时先回滚） |
| `Initialized` | `InitializeAsync` 在超时内成功 | 创建页面工厂、调用 `StartAsync` | 初始化异常/超时 → `Faulted` |
| `Started` | `StartAsync` 成功 | 创建页面、导航、事件、通知 | 运行期未处理异常 → `Faulted` |
| `Stopping` | 宿主请求停用（退出、移除、版本切换） | 等待页面释放、后台任务结束 | 超时 → 记录并转下次启动 |
| `Stopped` | 所有页面释放、`StopAsync` 成功 | 尝试卸载 ALC | 卸载失败 → 记录 `UnloadPending`，下次启动 |
| `Faulted` | 加载/初始化/启动/运行期不可恢复错误 | 停止创建新页面；隔离版本 | 由 C 决定回滚/隔离 |

插件级超时默认：`InitializeAsync` 10 秒、`StartAsync` 10 秒、`StopAsync` 10 秒、页面创建 5 秒、保存 30 秒。超时值由宿主策略配置，**待评审**。

### 5.2 页面状态

| 维度 | 转移与规则 |
| --- | --- |
| `PageLifecycle` | `Created → Open → Closing → Released`。关闭取消或保存失败时仍是 `Open`。释放幂等。 |
| `PageVisibility` | `Active ⇄ Inactive`。只有 `Open` 可为 `Active`；切换不改变草稿。 |
| `PageEditState` | `Clean → Dirty → Saving → Clean`。保存失败进入 `SaveFailed`；`SaveFailed → Saving` 为重试，`SaveFailed → Clean` 仅在显式放弃后发生。取消关闭保留进入关闭前的 `Dirty` 或 `SaveFailed`。 |

`HasUnsavedChanges` 在 `Dirty/Saving/SaveFailed` 时为真。保存失败后不得退回 `Dirty`，编辑状态固定为 `SaveFailed`，直到重试成功或显式放弃；错误提示、取消关闭和连续失败都不清除输入或草稿。`Saving` 时拒绝重复保存，宿主等待操作完成再重新评估关闭。页面以 `EditStateChanged` 报告状态，宿主维护生命周期及可见性。确认关闭后禁止新的页面交互；释放失败进入诊断并阻止运行中替换。隐藏的脏页或保存失败页仍阻止更新，切换标签、取消关闭或保存失败不能清除草稿。会话过期不改变 `PageEditState`，按 7.1 的冻结流程处理。

### 5.3 从发现到释放的完整顺序

| # | 宿主动作 | 插件回调/契约 | 失败处理 |
| --- | --- | --- | --- |
| 1 | 扫描插件目录，读取 Manifest | 无 | 解析失败 → 拒绝安装/隔离（C） |
| 2 | 验证包签名、哈希、SDK/宿主/RID、依赖 | 无 | 拒绝，不加载（C） |
| 3 | 创建可回收 ALC，加载入口程序集 | 无 | 记录加载失败；隔离 |
| 4 | 解析 `IPlugin`，创建上下文 | 构造函数不得做重活 | 类型不合法 → 拒绝 |
| 5 | 调用 `InitializeAsync` | 读取会话、注册能力、准备资源 | 异常/超时 → `Faulted` |
| 6 | 调用 `StartAsync` | 完成启动；不得打开窗口 | 异常/超时 → `Faulted` |
| 7 | 用户打开路由，创建页面 | `IPluginPageFactory.Create` | 异常 → 通知 + 审计；不创建标签 |
| 8 | 激活标签 | `OnActivated`（可选） | 异常 → 记录错误；页面保持可关闭，不新增页面状态 |
| 9 | 用户编辑 | `EditStateChanged` | 宿主更新脏标记或 `SaveFailed` 标记 |
| 10 | 用户保存 | `SaveAsync` | 返回 false/异常 → 进入 `SaveFailed`，`HasUnsavedChanges=true`，不清除草稿，标签不关闭 |
| 11 | 用户放弃 | `DiscardAsync` | 异常 → 保持当前 `Dirty`/`SaveFailed`，提示；不得假装已清除 |
| 12 | 用户取消关闭 | 无 | 页面保持原状态 |
| 13 | 关闭确认后 | `ReleaseAsync` | 异常 → 记录；仍从标签移除，资源泄漏进入诊断 |
| 14 | 插件停用 | `StopAsync` | 超时/异常 → 记录；不强制卸载 |
| 15 | 卸载 ALC | 无 | 未回收 → `UnloadPending`；转下次启动 |

**退出应用**：宿主先收集所有脏页面决策（沿用 A 的 CAP-PAGE-004 模式），任一取消/保存失败则取消退出；全部确认后才逐页 `ReleaseAsync`，再 `StopAsync`，最后卸载。不得先卸载再询问。

### 5.4 插件停用的安全门

宿主与 C 持有同一插件的单写者租约。先关闭该插件的新页面、任务和回调入口，再在此边界内检查页面/草稿、任务、通知回调和资源登记。已有工作可完成；仍有页面、草稿、正在保存、任务或未释放资源时，解除本次闸门并继续提供旧版服务，不主动关页。

通过后调用 `IPlugin.CanStopAsync`，再调用 `StopAsync` 并按 9.2 清理引用和尝试回收 ALC。不可停用、超时或资源阻塞时记录原因；旧版本尚未停用则继续服务。已开始不可逆停用或无法确认 ALC 回收时，不复用旧实例，也不加载候选；待下次启动继续，期间该插件可能暂不可用，宿主与其他插件继续运行。普通忙碌允许重新检查；无法安全停用登记下次启动。**会话过期、锁定或登录失效不是停用请求**，按 7.1 冻结并保留草稿；不得以此触发 `ReleaseAsync` 或关闭页面。

## 6. SDK 契约

以下接口是契约草案；命名空间、程序集名和参数可在评审中调整，但语义不得改变。

### 6.1 插件入口与上下文

```csharp
public interface IPlugin
{
    ValueTask InitializeAsync(IPluginContext context, CancellationToken cancellationToken);
    ValueTask StartAsync(CancellationToken cancellationToken);
    IPluginPageFactory CreatePageFactory();
    ValueTask<StopReadiness> CanStopAsync(CancellationToken cancellationToken);
    ValueTask StopAsync(CancellationToken cancellationToken);
}

public interface IPluginContext
{
    PluginIdentity Identity { get; }              // id, version, package hash
    ISessionContext Session { get; }
    INavigationService Navigation { get; }
    IEventBus Events { get; }
    INotificationService Notifications { get; }
    IAuthorizationService Authorization { get; }
    IApprovalService Approval { get; }
    IPluginStorage Storage { get; }
    IBackgroundWorkRegistry Work { get; }
    IPluginResourceRegistry Resources { get; }
    IDiagnostics Diagnostics { get; }
}
```

约束：

- `IPluginContext` 从 `InitializeAsync` 开始有效，到 `StopAsync` 完成或插件进入 `Faulted` 后失效；失效后调用返回 `ObjectDisposed` 类错误。
- 上下文不暴露 `IServiceProvider`、程序集、窗口句柄、连接字符串、令牌或宿主任意服务。
- 插件不得用静态字段或其他长寿命对象持有上下文；宿主在停用时清理引用并记录静态引用诊断。
- Trial 与正式启动的上下文分离、提交后重新初始化或提升上下文的两条候选时序见 6.2.2。`IPlugin` 是否新增 `InitializeTrialAsync`，或由独立 `IPluginTrial` 承载，**ABI 未定**，由 PLAN-1 结果决定；在此之前不得把 Trial 接口写入正式 SDK 冻结清单。

### 6.1.1 停用、任务和资源登记

`StopReadiness(Allowed, ReasonCode)` 仅表示插件自身的停用意见。Runtime 综合宿主登记和 ALC 观察，输出 `StoppedAndUnloaded`、`Busy`、`Refused`、`TimedOut`、`StopFailed` 或 `UnloadPending`，并记录 `OpenPages`、`UnsavedChanges`、`BackgroundWork`、`Callbacks`、`NativeResources`、`PluginRefused` 等原因。未知资源状态按阻塞处理。`CanStopAsync` 应只读、可取消且可重复。

`IBackgroundWorkRegistry.Register(string kind, Func<CancellationToken, ValueTask>? requestCancellation)` 在启动工作前返回 `IDisposable` 租约；停止接收新工作时拒绝登记。工作终止后在 `finally` 释放租约，取消请求本身不减少计数。`IPluginResourceRegistry.Register(string kind)` 返回 `IDisposable` 租约，跟踪原生资源或需回调的资源，插件实际释放后结束租约。宿主记录超时或未释放资源并延后激活；登记是可信插件遵守的协议。

### 6.2 页面工厂与页面

```csharp
public interface IPluginPageFactory
{
    IPluginPage Create(PageRequest request);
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

    ValueTask OnActivatedAsync(CancellationToken cancellationToken);
    ValueTask OnDeactivatedAsync(CancellationToken cancellationToken);
    ValueTask<bool> SaveAsync(CancellationToken cancellationToken);
    ValueTask DiscardAsync(CancellationToken cancellationToken);
    ValueTask ReleaseAsync(CancellationToken cancellationToken);
}
```

建议采用独立 `HIS.Portal.UI.Avalonia` 契约，核心 SDK 仅依赖 BCL。首期 UI 插件的工厂实现 `IAvaloniaPluginPageFactory : IPluginPageFactory`，额外提供 `Avalonia.Controls.Control CreateView(IPluginPage page)`。Host 按共享类型校验工厂，在 UI 线程各创建一次页面和未挂载的 Control，由 PageHost 挂载、缓存和移除。页面/视图任一步失败时回收已创建对象；释放时先停止交互并移除视图，调用 `ReleaseAsync`，再清除宿主引用。拒绝 `TopLevel`、已经挂载的控件及不兼容的共享类型。该契约需经 PLAN-1 独立加载、展示、关闭和卸载验证。

- `Create` 与 `CreateView` 在 UI 线程调用；不得阻塞超过 5 秒；不得打开额外窗口。
- `CloseRequested` 只表示“插件希望关闭”，最终决策在宿主。
- `SaveAsync` 返回 `false` 表示业务保存失败；宿主将 `PageEditState` 置为 `SaveFailed`、保持 `HasUnsavedChanges=true`、显示错误，不得关闭标签或清除输入。重试保存从 `SaveFailed` 进入 `Saving`；失败仍回到 `SaveFailed`。
- `ReleaseAsync` 必须幂等；释放事件订阅、定时器、原生资源、后台任务；异常被记录但不阻止标签移除。
- 页面不得直接引用 `Window`、`TopLevel` 或创建 `Window`；所有 UI 在宿主标签内。

### 6.2.1 候选健康检查

建议 `IPluginHealthCheck.CheckHealthAsync(IPluginHealthContext context, CancellationToken ct)` 返回 `ValueTask<PluginHealthResult>`，结果包含 `Healthy` 和失败原因码。`IPluginHealthContext` 仅提供候选身份、版本及本地诊断，无用户会话、导航、写能力、事件、通知或任务登记。候选初始化同样使用受限能力，正式提交后才开放完整上下文和路由；具体采用 6.2.2 的候选 A 还是候选 B，由 PLAN-1 决定。超时或调用被拒绝时报告给 C，不自动提升权限。健康接口签名与受限初始化形态在 PLAN-1 验证后冻结。

### 6.2.2 Trial 生命周期候选（F6，ABI 未定）

本节给出两种可供 PLAN-1 验证的候选协议。接口形态、是否新增 `IPluginTrial`、是否允许同实例提升，均由 PLAN-1 结果决定；**当前不冻结 ABI**。B 与 C 只共享“受限上下文、提交点、服务就绪”三个概念。

**共同约束：**

1. Trial 实例只获得受限视图 `ITrialPluginContext`（或等价接口）：`Identity`、`Diagnostics`、`CheckHealthAsync`。不注入 `Session`、`Navigation`、`Events`、`Notifications`、`Approval`、`Storage` 写、`Work`、`Resources`。
2. Trial 不发布菜单/路由/事件/通知，不创建公开标签，不读取业务数据，不调用写能力；任何能力请求返回 `Denied` 并审计。
3. 提交前不得执行需要正式用户/业务权限的初始化；健康检查必须无副作用、可取消、可重复。
4. 提交点由 C 的 T10 原子快照定义；提交本身不授予任何能力，正式上下文仍按 7.2 的四层授权执行。
5. 提交后正式启动、就绪持久化或路由发布失败必须按 C 的 T10b 回滚并释放候选；不得把半启动版本暴露给用户。
6. 正式启动需要用户会话时，可延迟到下一次有会话的启动；不得用 Trial 上下文伪造或缓存旧会话。候选或新提交版本 `serviceReady=false` 期间不得以该版本开放路由；旧已提交版本仅在旧实例实际就绪且未停用时可按 C 6.2/6.3 继续服务，T10 后统一返回暂不可用。
7. 释放顺序：停止定时器/工作 → 释放资源 → 释放视图/页面 → 释放上下文 → 卸载 ALC；卸载失败记录 `UnloadPending`，下次启动处理。Trial 与候选实例不得写入静态缓存。
8. 路由/菜单准入必须同时满足：权威快照中版本匹配、generation 匹配、`serviceReady=true`，且本进程同版本实例已正式启动并就绪；T10 后、T10a 前、重启恢复期间实例未启动时一律不公开。
9. 进程重启后，即使快照 `serviceReady=true`，也必须重新验证签名、版本、依赖、权限并冷启动同版本正式实例；不得恢复或复用旧 Trial 实例、冻结上下文或提升令牌；实例就绪后才允许路由，失败按 C T10b 处理。

**候选 A：提交后重建实例（两实例/两 ALC）**

| 阶段 | 动作 | 上下文/权限 | 失败处理 |
| --- | --- | --- | --- |
| A1 | 创建 trial ALC 与实例，调用 `InitializeTrialAsync` | `ITrialPluginContext`；无会话、无路由、无写能力 | 隔离候选或拒绝；不提交 |
| A2 | 调用 `CheckHealthAsync` | 仅健康上下文 | 候选 `Quarantined`，事务不提交 |
| A3 | C T10 原子提交快照 | 指针提交；`serviceReady=false` | 提交失败按 C 8.1 恢复 |
| A4 | 释放 trial 实例与 ALC | 解除所有引用 | `UnloadPending` → 不启动正式实例；按 C T10b 回滚指针、隔离候选，下次启动重试或人工处理 |
| A5 | 新建 ALC 与实例，调用 `InitializeAsync` + `StartAsync` | 完整 `IPluginContext`；仍受四层授权 | C T10b：回滚指针、释放新实例、隔离候选；恢复旧已提交版本（必要时重新加载） |
| A6 | 正式启动成功后，将 `serviceReady=true` 持久化到权威快照；持久化成功后路由闸门才允许路由/菜单生效 | 正式授权 | 持久化或发布失败 → T10b：撤销已发布入口、隔离候选、回滚旧版；无合格旧版则有诊断地禁用目标 |

**候选 B：同实例提交后提升上下文**

| 阶段 | 动作 | 上下文/权限 | 失败处理 |
| --- | --- | --- | --- |
| B1 | 创建 trial ALC 与实例，调用 `InitializeTrialAsync` | `ITrialPluginContext`；无会话、无路由、无写能力 | 隔离候选或拒绝；不提交 |
| B2 | 调用 `CheckHealthAsync` | 仅健康上下文 | 候选 `Quarantined`，事务不提交 |
| B3 | C T10 原子提交快照 | 指针提交；`serviceReady=false` | 提交失败按 C 8.1 恢复 |
| B4 | 仅当同进程原 Trial 实例仍存活时，调用 `PromoteToActiveAsync(IPluginContext)` 与 `StartAsync`；否则按冷启动重建正式实例 | 完整上下文；插件不得缓存 trial 上下文；不恢复/复用旧 Trial 实例或提升令牌 | C T10b：释放实例、回滚指针、隔离候选；恢复旧已提交版本 |
| B5 | 正式启动成功后，将 `serviceReady=true` 持久化到权威快照；持久化成功后路由闸门才允许路由/菜单生效 | 正式授权 | 持久化或发布失败 → T10b：撤销已发布入口、隔离候选、回滚旧版；无合格旧版则有诊断地禁用目标 |

**候选 B 的冷启动边界：** 同实例提升只在同一进程且原 Trial 实例仍存活时有效。进程终止/恢复后不得恢复或复用旧 Trial 实例、冻结上下文或提升令牌；必须重新验证签名、版本、依赖、权限，按冷启动重建同一已提交版本的正式实例，并按 C 8.1 的持久化就绪状态决定是否公开。重建失败按 C T10b 处理。

**选择标准（待 PLAN-1）：** 候选 A 更容易证明“提交前无正式权限”，但需要两次初始化并承担双份资源；候选 B 资源占用少，但必须证明插件没有缓存受限上下文、静态引用或提前注册回调，且不得把同进程实例或提升令牌当作可持久化的就绪证据。两种候选都必须在“正式启动失败”时释放新实例、回滚指针并保留旧已提交版本；不得以 Trial 成功替代正式启动验收。

### 6.3 页面请求

```csharp
public sealed record PageRequest(
    PageKey Key,
    string RouteId,
    IReadOnlyDictionary<string, string> Parameters,
    string? InstanceKey);
```

宿主不解释参数业务含义；插件负责校验。参数总大小上限 8 KB，键/值长度上限 256/2,048 字符。**待评审。**

## 7. 会话、权限与审批

### 7.1 会话上下文

```csharp
public interface ISessionContext
{
    string SessionId { get; }
    string UserId { get; }
    string DisplayName { get; }
    string OrganizationId { get; }
    string DepartmentId { get; }
    IReadOnlyList<string> JobTitles { get; }
    SessionState State { get; }                   // Active, Locked, Expired
    IReadOnlySet<string> GrantedCapabilities { get; } // 仅当前插件已获授予的能力
    DateTimeOffset ExpiresAt { get; }

    event EventHandler<SessionChangedEventArgs>? Changed;
}
```

- 只读快照；插件不得修改会话。
- **不暴露密码、访问令牌、刷新令牌、连接字符串。** 后端调用由宿主或插件适配器代理，令牌不进入插件。
- `State=Locked` 时宿主阻止页面交互，但不改变页面生命周期、可见性或编辑状态。
- `State=Expired` 时执行“先冻结、后重认证”，不得静默释放页面或丢弃草稿：
  1. 立即停止业务交互、导航、授权/能力调用，旧身份不得继续执行；页面保持 `Open`，`PageEditState` 保持 `Dirty`/`Saving`/`SaveFailed`。
  2. 隐藏受保护内容（遮罩或空白，遮挡缓存数据）；不调用 `ReleaseAsync`，不改变 `HasUnsavedChanges`。
  3. 同身份重认证成功：恢复同一用户与机构/岗位身份（允许新 `SessionId`）的页面交互，清除冻结；可重试保存；中断的 `Saving` 按 `SaveFailed` 处理。
  4. 重认证取消或失败：保持冻结并保留内存草稿；退出/关闭必须显式确认放弃并审计，不得静默丢弃。
  5. 不同身份认证成功：将旧会话页面草稿封存到当前进程内的隔离区；新身份不得看到受保护内容或合并草稿；旧身份重新认证后可恢复。封存仅限当前进程内存，**不是跨重启草稿存储政策**；进程退出前未恢复的草稿按显式放弃处理。
- 主动切换用户：宿主先按第 5.4 节停用插件页面，再建立新会话；不得让旧页面继续使用旧身份。**会话过期不是插件停用理由**，不得按停用流程释放 `Dirty`/`SaveFailed` 页面；过期后的不同身份重认证走上面第 5 条封存流程，封存完成后再建立新会话。
- `JobTitles` 来自身份服务；旧 `Restrict` 语义由映射层翻译，不由插件自行解释岗位字符串。

宿主内部会话流程（不新增 SDK 枚举）：

| 内部流程 | 触发 | 页面与数据 |
| --- | --- | --- |
| `FreezeOnExpiry` | 检测到 `Expired` | 停止交互/授权；页面保持 `Open`；受保护内容隐藏；草稿保留 |
| `ReauthPending` | 启动同身份重认证 | 冻结保持；不得调用插件业务方法 |
| `ReauthSameIdentity` | 同一用户与机构/岗位身份成功（允许新 `SessionId`） | 解除冻结；恢复交互；允许重试保存 |
| `ReauthCanceledOrFailed` | 取消、超时或认证失败 | 保持冻结；内存草稿保留；关闭/退出需显式放弃 |
| `SealedForOtherIdentity` | 不同身份认证成功 | 旧草稿封存到进程内隔离区；新身份不可见；旧身份重新认证后可恢复 |

### 7.2 四层权限模型

| 层 | 问题 | 决策者 | 证据 | 失败结果 |
| --- | --- | --- | --- | --- |
| 发布者信任 | 这个包是否由可信发布者签名？ | 包验证器（C） | 签名、信任根、哈希清单 | 拒绝安装/激活 |
| 安装批准 | 这台机器/这个站点是否允许安装该插件？ | 管理员策略 | 允许列表、站点策略、配额 | 拒绝安装 |
| 平台能力授权 | 该插件是否被授予某项平台能力？ | 宿主策略/管理员 | 能力授予记录 | 拒绝调用 + 审计 |
| 用户业务权限 | 当前用户是否有权访问该路由/操作/数据？ | 身份与权限服务 | 用户/角色/岗位/数据范围 | 拒绝打开/调用 + 审计 |

**签名可信不等于自动获得全部平台权限。** Manifest 中声明 `capabilities` 只是申请；宿主必须按第 7.3 节逐项授予。未授予时调用返回 `Denied`，并记录审计事件。

### 7.3 平台能力目录（首期草案）

| 能力 | 允许的动作 | 默认 | 约束 |
| --- | --- | --- | --- |
| `notifications.publish` | 发布信息/成功/警告/错误通知 | 拒绝 | 不得弹模态框；去重键必填 |
| `events.publish` | 发布事件 | 拒绝 | 事件类型必须以插件 ID 前缀开头；载荷 ≤ 64 KB |
| `events.subscribe` | 订阅事件 | 拒绝 | 只能订阅宿主公开事件或其他插件声明可订阅的事件 |
| `navigation.open` | 打开自己的路由 | 允许 | 只能打开本插件路由；跨插件需额外授权 |
| `navigation.openExternal:<pluginId>` | 打开指定插件的路由 | 拒绝 | 目标路由必须 `acceptsExternalOpen=true` |
| `storage.read` / `storage.write` | 读写插件私有存储 | 拒绝 | 命名空间隔离；配额；不得写包目录 |
| `reports.preview` / `reports.print` | 调用平台报表能力 | 拒绝 | 参数白名单；审计；不传连接串 |
| `approval.request` | 请求二次审批 | 拒绝 | 必须说明原因、岗位范围、时限 |
| `work.background` | 注册后台任务 | 拒绝 | 必须可取消；安全停用前计数为 0 |

能力字符串格式：`^[a-z][a-z0-9]*(\.[a-z][a-z0-9]*)*(:\S+)?$`。新增能力必须走评审，不得由插件自定义后自动生效。

### 7.4 授权与审批

```csharp
public interface IAuthorizationService
{
    ValueTask<AuthorizationDecision> CheckAsync(
        AuthorizationRequest request, CancellationToken cancellationToken);
}

public interface IApprovalService
{
    ValueTask<ApprovalResult> RequestAsync(
        ApprovalRequest request, CancellationToken cancellationToken);
}
```

`AuthorizationRequest` 包含 `Capability`、`Resource` 和可选的 `AdditionalPermission`。宿主按可信策略计算必需权限，调用方只能追加约束，不能降低路由、能力或岗位要求。签名只认证发布者。安装授权、路由授权和能力调用授权分别执行。\
`AuthorizationDecision`：`Allowed/Denied`、`ReasonCode`、`AuditId`。\
`ApprovalRequest`：`Reason`、`RequiredJobTitles`、`Scope`、`TimeToLive`。\
`ApprovalResult`：`Approved/Denied/Cancelled/Expired`、`ApproverUserId`、`AuditId`、`ExpiresAt`。

规则：

- 审批由宿主 UI 执行；插件不得读取审批人密码，不得自行判定“已审批”。`RequiredJobTitles` 只是请求，宿主策略可以收窄或拒绝，插件不能借此扩大审批范围。
- 审批结果有 TTL；过期后再次操作必须重新审批。
- 所有授权/审批/拒绝写审计：时间、会话、插件 ID/版本、能力、资源、结果、原因码、审批人（如适用）、关联 ID；**不含患者数据**。
- 审计写入失败不得静默放行；至少降级为拒绝并记录本地诊断。

## 8. 交互：导航、事件、通知

### 8.1 导航

```csharp
public interface INavigationService
{
    ValueTask<NavigationResult> OpenAsync(
        RouteRequest request, CancellationToken cancellationToken);
}

public sealed record RouteRequest(
    PageKey Key,
    IReadOnlyDictionary<string, string> Parameters,
    NavigationSource Source);
```

`NavigationResult`：`Opened`、`Activated`、`Denied`、`NotFound`、`Busy`、`Failed`。\
规则：

- 只能打开已安装、已激活版本、且路由存在的目标。
- 跨插件打开必须满足 `acceptsExternalOpen` + `navigation.openExternal:<pluginId>`；否则 `Denied`。
- 同一 `PageKey` 去重；并发打开串行化。
- 插件不得通过导航传递连接串、令牌或患者数据；参数由目标插件校验。
- 插件不得直接激活/关闭其他插件的标签；关闭只能由宿主或页面自身请求。

### 8.2 事件总线

事件封套：

```csharp
public sealed record EventEnvelope<T>(
    Guid EventId,
    string EventType,
    int SchemaVersion,
    string SourcePluginId,
    DateTimeOffset OccurredAt,
    string CorrelationId,
    EventDataClass DataClass,
    T Payload);
```

字段约束：

- `EventType`：`^[a-z][a-z0-9]*(\.[a-z0-9-]+){2,}$`；插件事件必须以 `<pluginId>.` 开头；`portal.*` 保留给宿主。
- `SchemaVersion`：从 1 开始；破坏性变更提升主版本。
- `DataClass`：首期只允许 `Public`、`Internal`；`Restricted` 需要单独 ADR/评审，默认拒绝。
- `Payload`：JSON 可序列化；≤ 64 KB；默认不得包含患者标识、诊断、联系方式等敏感数据。
- 事件只保证进程内、尽力而为、同一发布者 FIFO；不保证跨发布者顺序、不持久化、不重放。

订阅：

```csharp
public interface IEventBus
{
    IDisposable Subscribe<T>(
        string eventType,
        Func<EventEnvelope<T>, CancellationToken, Task> handler);

    ValueTask PublishAsync<T>(
        string eventType,
        T payload,
        EventPublishOptions? options = null,
        CancellationToken cancellationToken = default);
}
```

- `Subscribe` 返回的 `IDisposable` 必须由插件在页面释放/插件停用时调用；宿主同时登记，停用时强制解除并记录残留数量。
- 处理器异常被宿主捕获、记录，不得传播到发布者或宿主 UI 线程。
- 处理器不得阻塞超过 1 秒；长任务走 `IBackgroundWorkRegistry`。
- 宿主在 ALC 卸载前清除事件表；未解除的订阅是卸载失败的首要诊断项。

### 8.3 通知

```csharp
public interface INotificationService
{
    ValueTask<NotificationId> ShowAsync(
        NotificationRequest request, CancellationToken cancellationToken);

    ValueTask UpdateAsync(
        NotificationId id, NotificationUpdate update, CancellationToken cancellationToken);

    ValueTask CompleteAsync(
        NotificationId id, NotificationCompletion completion, CancellationToken cancellationToken);
}
```

`NotificationRequest`：`Severity`（Info/Success/Warning/Error）、`Title`、`Message`、`DedupeKey`、`CorrelationId`、`Timeout`、可选 `ActionRoute`。\
规则：

- 通知由宿主通知中心渲染；插件不得创建模态窗口或托盘图标。
- `DedupeKey` 必填；同一键在窗口内合并，避免刷屏。
- 插件关闭/停用后，宿主取消其未完成通知的回调。
- 通知文本不得包含患者数据；需要业务上下文时只放不透明关联 ID。
- 更新/完成通知必须幂等；过期 ID 返回 `NotFound`，不抛异常。

### 8.4 错误与取消

统一错误模型：

```csharp
public sealed record PluginError(
    string Code,            // 稳定错误码，如 sample.neutral.save_failed
    string Message,         // 可展示，不含敏感数据
    string? CorrelationId,
    bool Retryable);
```

- 插件抛出的异常由宿主捕获并转换为 `PluginError`；不得让异常穿透到宿主消息循环。
- 取消使用 `CancellationToken`；`OperationCanceledException` 不算故障，不写错误审计。
- 宿主取消页面创建/保存/关闭时，插件必须尽快返回；不得在取消后继续更新 UI。
- 错误码在插件内稳定；宿主按 `Code` 做诊断和用户提示，不解析 `Message`。

## 9. AssemblyLoadContext 运行时

### 9.1 加载模型

- 每个**插件版本**一个 `PluginLoadContext`，`isCollectible: true`。
- 入口程序集路径来自 Manifest；解析器使用 `AssemblyDependencyResolver(entryAssemblyPath)` 解析插件私有依赖。
- 只对共享清单中的程序集从默认上下文解析。按受控版本与程序集身份校验 SDK、UI.Avalonia、Avalonia 和框架程序集。其他程序集用插件私有解析器，缺失时报告依赖失败，不借宿主目录碰巧存在的副本。首期共享清单：
  - `HIS.Portal.SDK`
  - `Avalonia*`（Avalonia、Avalonia.Desktop、Avalonia.Controls.*、Avalonia.Themes.* 等）
  - `System.*`、`netstandard`、`mscorlib` 等框架程序集
  - 宿主明确声明的其他平台程序集（**待评审**，例如 `CommunityToolkit.Mvvm`）
- 插件私有依赖（业务 SDK、第三方库）留在插件 ALC；不得把私有依赖复制到宿主目录。
- 同一插件版本只加载一次；不同版本使用不同 ALC，互不共享实例。

### 9.2 卸载协议

此序列只在页面关闭已由用户或正常生命周期确认后执行。更新流程不得以步骤 1 为由强制关闭打开的标签。

```text
1. 关闭该插件所有页面（ReleaseAsync）
2. 停止后台任务，等待计数为 0
3. 取消/完成通知回调
4. 调用 IPlugin.StopAsync
5. 解除事件订阅、导航回调、诊断回调
6. 清空宿主侧对插件对象的强引用（页面、工厂、上下文、缓存）
7. context.Unload()
8. GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect()
9. 轮询 WeakReference.IsAlive，最多 10 次、总时长 5 秒
10. 仍存活 → 记录 UnloadPending，转下次启动；不覆盖文件
```

**卸载是协作式的，不是强制的。** 以下任一存在即可能阻止回收：

- 页面/视图/视图模型仍被宿主或静态字段引用。
- 事件订阅未解除。
- 定时器、线程、`Task` 延续、`CancellationTokenSource` 未释放。
- WebView2、COM、原生窗口句柄、GDI 对象未释放。
- 静态缓存、`Lazy<T>`、单例持有插件类型。
- 调试器/分析器/事件源持有引用。

### 9.3 ALC 的局限（必须写入验收）

官方依据：[.NET 插件加载](https://learn.microsoft.com/en-us/dotnet/core/tutorials/creating-app-with-plugin-support)和[程序集协作式卸载](https://learn.microsoft.com/en-us/dotnet/standard/assembly/unloadability)。两份资料说明依赖解析、同进程信任边界和卸载条件。Avalonia 页面及其原生资源是否能在本项目可靠卸载，仍需在平台验收时实测。

- **ALC 不提供安全隔离。** 插件代码与宿主同进程，拥有相同用户权限；可读环境变量、文件、注册表、网络。
- ALC 不提供 CPU/内存/崩溃隔离；插件未处理异常或 `StackOverflow` 可终止宿主。
- ALC 不是沙箱；签名只证明发布者，不限制插件行为。能力授权是行为边界，不是安全边界。
- 原生资源不受 ALC 管理；COM/WebView2 的生命周期必须由插件显式释放。
- `Unload()` 只是发起；不能假设一定成功。
- 因此：**不可信代码、高故障风险组件必须进程外隔离（另立 ADR），不得仅靠 ALC。**

### 9.4 诊断

每个插件记录：

| 项 | 内容 |
| --- | --- |
| 身份 | `PluginId`、`Version`、包哈希、Manifest 哈希 |
| 加载 | ALC 名称/ID、入口程序集、解析失败的依赖、共享/私有程序集列表 |
| 状态 | `PluginRuntimeState`、三维页面状态计数、脏页面数、后台任务数 |
| 卸载 | 尝试次数、耗时、`WeakReference.IsAlive`、残留对象类型（若可安全获取） |
| 订阅 | 事件订阅数、未释放的 `IDisposable` 数 |
| 原生 | WebView2/COM/窗口句柄计数（可得时） |
| 错误 | 稳定错误码、关联 ID、最后异常类型/消息（脱敏） |

诊断导出为 JSON/文本，默认写本地诊断目录；不得包含密码、令牌、连接串、患者数据。宿主 UI 可显示“插件版本/状态/失败原因”，但不得显示业务数据。

## 10. 中性测试插件贯穿流程

`sample.neutral` 仅用于验证平台，不含 HIS 业务类型、患者数据或门诊模型。

### 10.1 v1：安装、打开、草稿、通知、关闭

| 步骤 | 操作 | 期望结果 | 验证点 |
| --- | --- | --- | --- |
| 1 | 安装 `sample.neutral 1.0.0`（签名有效） | 安装成功；菜单出现“Neutral Test” | 发现/验证/注册；宿主未重编 |
| 2 | 打开路由 `sample.neutral/main/default` | 新标签“Neutral Test”；页面显示会话用户显示名 | `PageKey` 正确；会话只读 |
| 3 | 再次打开同一路由 | 不新增标签；返回 `Activated` | 去重 |
| 4 | 在文本框输入内容 | 标签出现脏标记；`PageEditState.Dirty` | `EditStateChanged` |
| 5 | 发布 `sample.neutral.draft.changed`，载荷 `{ "revision": 1 }` | 宿主诊断订阅者收到；审计记录；无患者数据 | 事件封套/能力 |
| 6 | 请求通知“Draft saved locally”（Info） | 通知中心显示一条；同 `DedupeKey` 再发合并 | 通知能力/去重 |
| 7 | 关闭标签，选择“保存”，模拟保存失败 | 标签保持打开；`PageEditState.SaveFailed`；`HasUnsavedChanges=true`；输入保留；显示错误 | 保存失败不关闭、不清除草稿 |
| 8 | 再次关闭，选择“放弃” | 标签关闭；`ReleaseAsync` 调用；事件订阅数归零 | 释放/取消订阅 |
| 9 | 退出宿主 | 无脏页面；`StopAsync` 调用；ALC 尝试卸载 | 退出顺序 |
| 10 | 未安装任何插件启动 | 宿主正常显示空工作区 | 空宿主 |

### 10.2 v2：更新、激活、回滚（与 C 联调）

> 本节 v2 的提交/试运行时序以 6.2.2 的候选协议和 C 6.2 为准；ABI 尚未冻结。

| 步骤 | 操作 | 期望结果 | 关联 |
| --- | --- | --- | --- |
| 1 | 安装/下载 `1.1.0`（仅改显示文本） | 进入 `Staged`，不改变当前 `Active` | C |
| 2 | 保持页面打开且有草稿 | 版本进入 `PendingActivation`，不关闭页面 | C；B 5.4 |
| 3 | 保存/放弃草稿并关闭页面 | 满足安全门后激活；若 ALC 未回收则登记下次启动 | C；B 9.2 |
| 4 | 模拟 v2 健康检查失败 | 恢复 v1；v2 进入 `Quarantined`；菜单可用 | C |
| 5 | 断网重启 | 仍使用已验证的 v1；不因更新失败阻止启动 | C |
| 6 | 移除插件 | 菜单消失；宿主与其他插件不受影响 | ADR-0003 |

**验收硬条件：** 第 4 步不得通过覆盖运行中 DLL 实现；第 5 步不得因无法联网而阻止启动；第 6 步不得留下菜单/路由/事件残留。

**F1 保存失败补充断言：** 连续两次保存失败均保持 `SaveFailed`；保存失败后取消关闭仍保持 `SaveFailed`；只有重试成功进入 `Clean` 或显式放弃才清除草稿。

### 10.3 会话过期、冻结与草稿（F2）

| # | 操作 | 期望结果 |
| --- | --- | --- |
| 1 | 在 `Inactive` 且 `Dirty` 的页面上使会话过期 | 页面冻结；受保护内容隐藏；旧身份导航/能力调用被拒绝；不调用 `ReleaseAsync`，草稿与 `HasUnsavedChanges=true` 保留 |
| 2 | 使用同一身份重新认证 | 恢复交互与保存能力；重试保存成功后 `PageEditState.Clean` |
| 3 | 取消或失败同身份重认证 | 保持冻结；草稿仍在内存；关闭/退出必须显式确认放弃并审计 |
| 4 | 使用不同身份认证 | 旧草稿封存到进程内隔离区；新身份不可见、不可合并；旧身份重新认证后可恢复 |
| 5 | 封存状态下退出进程 | 必须显式确认放弃；不得宣称跨重启恢复，不得静默丢弃 |

**边界：** 本节仅定义当前进程内的冻结/封存行为，不引入正式跨重启草稿存储政策；跨重启草稿恢复需另行评审。

## 11. 架构门禁

门禁必须是自动测试/构建步骤，不是文档约定。

| 门禁 | 检查 | 失败处理 |
| --- | --- | --- |
| G1 项目依赖 | Host/Runtime/Updater 的 `csproj`/`project.assets.json` 不含 `plugins/**`、`HIS.Plugins.*` | 构建失败 |
| G2 程序集依赖 | 反射扫描 Host/Runtime/Updater 输出，禁止业务程序集名/命名空间 | 构建失败 |
| G3 业务类型 | 禁止 `IVisitRepository`、`VisitRecord`、`PageKind.Visit*` 等业务类型进入 Host/Runtime | 构建失败 |
| G4 业务字符串 | Host/Runtime 源码/资源扫描 `Oracle`、`OraOLEDB`、`Data Source=`、`User Id=`、`Password=`、业务路由字面量 | 构建失败；允许测试/迁移映射白名单 |
| G5 发布包 | 发布输出不含测试插件、`tests/**`、`*.TestPlugin.dll`、业务 DLL | 发布失败 |
| G6 SDK 兼容 | 插件 Manifest `sdk.apiVersion`、宿主范围、RID、依赖逐项校验 | 拒绝安装/激活 |
| G7 ALC 行为 | 集成测试：加载 fixture、创建页面、关闭、卸载、弱引用回收 | 测试失败 |
| G8 去重/草稿 | 重复打开不新增标签；保存失败进入 `SaveFailed` 且不关闭；退出可取消；取消关闭保留 `SaveFailed` | 测试失败 |
| G9 权限 | 未授权能力/路由被拒绝并产生审计；签名可信但未授权仍拒绝 | 测试失败 |
| G10 测试夹具隔离 | 测试插件只在 `tests/Fixtures`，不被 Host 引用、不进发布 | 构建/发布失败 |

**G2/G3 的实现建议：** 用 `Mono.Cecil` 或 `System.Reflection.Metadata` 读取程序集引用/类型名；不要加载业务程序集（避免副作用）。**待评审。**

**G5 的实现建议：** 发布前生成文件清单与哈希；与允许清单比对；`tests/**` 不进入 publish。**待评审。**

## 12. 与 A 的能力 ID 对照

| A 能力 ID | A 的旧结论 | B 承接 | 验收要点 |
| --- | --- | --- | --- |
| CAP-BOOT-001、CAP-BOOT-002 | 单实例、启动器入口 | 宿主单实例 + 启动器契约（B 2、C 14） | 二次启动不建第二主窗；入口错误可诊断 |
| CAP-AUTH-001、CAP-AUTH-002 | 密码/免密登录 | 身份适配器 + 会话（B 7.1） | 不迁移命令行密码；令牌不进入插件 |
| CAP-AUTH-003、CAP-AUTH-004 | 静态会话、锁屏/切换 | `ISessionContext` + `SessionManager`（B 7.1） | 旧页面不能复用旧身份；锁定阻止操作 |
| CAP-MENU-001、CAP-MENU-002 | 权限菜单、岗位校验 | 路由注册 + 四层权限（B 4、7.2） | 无权限不可见/不可打开；审批可审计 |
| CAP-MENU-003 | 收藏/最近/启动项 | 宿主工作区偏好（B 非目标，后续） | 升级后保留；无权限不自动打开 |
| CAP-MENU-004 | 菜单→组件→参数 | Manifest 路由 + 参数 schema（B 3、4） | 宿主不解释业务字段；禁止连接串参数 |
| CAP-PAGE-001 | 标签去重 | `PageKey` 去重（B 4.2） | 同路由同实例只一个标签 |
| CAP-PAGE-002 | 浮动/全屏 | 首期只保留标签（B 6.2） | 插件不得自建窗口 |
| CAP-PAGE-003 | 关闭释放 | `ReleaseAsync` + 订阅登记（B 6.2、9.2） | 关闭后订阅/句柄不残留 |
| CAP-PAGE-004 | 草稿保护 | 页面状态 + 保存/放弃/取消（B 5.2、5.3） | 保存失败进入 `SaveFailed` 且不关闭；退出可取消 |
| CAP-COMP-001、CAP-COMP-002、CAP-COMP-005 | COM/.NET/遗留加载器 | 不进入宿主；适配器/进程外另评（B 2、9.3） | 宿主无 COM/DLL 业务加载 |
| CAP-COMP-003 | WebView2 页面 | 受控 Web 插件（B 6.2；导航白名单待评审） | 页面在标签内；越界导航被阻止 |
| CAP-COMP-004 | 报表预览组件 | 平台报表能力（B 7.3） | 不传连接串；鉴权/审计 |
| CAP-UPD-001、CAP-UPD-002、CAP-UPD-003、CAP-UPD-004 | 两代更新、哈希、占用 | C 的版本状态机（C 3、5；B 5.4） | 不覆盖运行中文件；占用转下次启动 |
| CAP-UPD-005 | 发布端 | 平台发布服务（C 待评审） | 客户端不直连发布库 |
| CAP-UPD-006、CAP-UPD-007 | 回滚/离线 | C 的上一可用版本/离线策略 | 健康失败回滚；断网可用 |
| CAP-MSG-001、CAP-MSG-002、CAP-MSG-003 | WM_COPYDATA/通知/验证 | 受控 IPC/导航/通知/审批（B 8） | 发送方认证；拒绝可审计 |
| CAP-RPT-001、CAP-RPT-002 | 报表/打印/打印机 | 平台报表能力（B 7.3，后续） | 打印有审计；无权限拒绝 |
| CAP-CFG-001、CAP-CFG-002 | 设置/日志 | 宿主 Settings/Diagnostics（B 9.4） | 插件不能读他人设置；日志脱敏 |
| CAP-DATA-001 | 旧 Oracle/HTTP | 插件适配器边界（ADR-0003） | 宿主零业务 SQL/连接串 |

## 13. 待评审决策（与已决分开）

本轮跨规格推荐及验证门禁见 [PLAN-0 评审包](portal-platform-plan-0-review.md)。

### 13.1 已决（ADR，不得在本规格中改变）

- 首期只运行内部签名可信插件；宿主不编译引用业务插件。
- 更新自动下载；空闲且可安全卸载时激活，否则下次启动。
- 兼容期由插件专属适配器封装旧访问。
- 依赖盘点后再评审首个真实业务插件。
- Windows x64、.NET 10、Avalonia 优先；业务 UI 必须在宿主标签内。

### 13.2 待评审（本文提出建议，但未批准）

| 编号 | 决策 | 建议 | 影响 |
| --- | --- | --- | --- |
| B-D1 | Manifest 未知字段策略 | `schemaVersion=1` 拒绝未知字段，`x-` 扩展忽略 | 前向兼容/拼写错误 |
| B-D2 | 单包/解压/文件数上限 | 100 MB / 250 MB / 5,000 | 安装体验/磁盘 |
| B-D3 | 共享程序集清单 | SDK、UI.Avalonia、明确列出的 Avalonia 与框架程序集；其余默认私有，清单待验证 | 类型身份/依赖冲突 |
| B-D4 | 路由实例策略 | 首期 `singleton` + `keyed` | 业务标签语义 |
| B-D5 | 能力目录命名 | 第 7.3 节 | SDK 稳定性 |
| B-D6 | 审批 TTL/审批人范围 | 默认 5 分钟；岗位范围由请求声明 | 安全/体验 |
| B-D7 | 事件 `Restricted` | 首期禁止 | 数据分级 |
| B-D8 | 跨插件导航 | 默认禁止，按目标路由 opt-in | 耦合/权限 |
| B-D9 | 插件存储位置/配额/加密 | `LocalAppData/HIS.Portal/plugins/<id>/data`，配额待定 | 数据隔离 |
| B-D10 | 插件是否可创建辅助窗口 | 已由 ADR-0001/0003 约束，所有业务 UI 在标签内 | 体验/生命周期 |
| B-D11 | 卸载超时/重试 | 5 秒/10 次 | 启动时延 |
| B-D12 | Web 插件导航白名单/下载/打印 | 宿主策略，默认拒绝 | 安全 |
| B-D13 | SDK 次版本兼容细节 | 宿主次版本 ≥ 插件次版本；补丁任意 | 发布节奏 |
| B-D14 | Trial ABI 与生命周期 | 候选 A（提交后重建实例）或候选 B（同实例提升上下文）；由 PLAN-1 决定，暂不冻结 | 运行时/UI ABI |

## 14. 验收清单（B）

- [ ] Manifest 最小示例可解析；非法字段/路径/版本/依赖被拒绝。
- [ ] 安装 `sample.neutral` 后菜单出现，宿主 EXE/DLL 哈希不变（未重编）。
- [ ] 重复打开同一路由不新增标签。
- [ ] 草稿保存失败进入 `SaveFailed` 且 `HasUnsavedChanges=true`；取消关闭/连续失败/重试不清除草稿；放弃关闭释放订阅。
- [ ] 事件发布/订阅/解除可验证；无权限被拒绝并审计。
- [ ] 通知去重、更新、完成、关闭后取消回调可验证。
- [ ] 会话切换后旧页面不能继续使用旧身份。
- [ ] 会话过期后冻结旧身份、隐藏受保护内容、不静默释放 `Dirty`/`SaveFailed` 页面；同身份重认证恢复，不同身份封存于当前进程。
- [ ] 审批流程返回审批人/时限/审计 ID；插件无法读取密码。
- [ ] ALC 可加载私有依赖；共享 SDK/Avalonia 不重复加载。
- [ ] 关闭页面后弱引用可回收；不可回收时记录 `UnloadPending`，不覆盖文件。
- [ ] Trial 只使用受限上下文；候选 A/B 至少一种完成 PLAN-1 验证；提交前无正式权限调用；提交后启动失败按 C T10b 回滚并释放。
- [ ] T10a 先持久化 `serviceReady=true` 再允许路由；路由准入同时校验权威快照（版本/generation/就绪）与本进程同版本实例就绪；重启/未启动实例不得提前公开。
- [ ] 候选 B 只在同进程原实例存活时提升；进程终止后按冷启动重建，不复用 Trial 实例/冻结上下文/提升令牌，并重新验证签名、版本、依赖、权限。
- [ ] Host/Runtime/Updater 通过 G1–G5；测试插件不进入发布包。
- [ ] 空宿主可启动；移除插件不影响宿主与其他插件。

## 15. 评审结论

B 已把 A 的平台能力映射为可实施的 SDK 契约，并明确了“签名信任/安装批准/能力授权/用户权限”四层分离。ALC 只作为加载与协作式卸载边界，**不宣称安全隔离**。Manifest、页面生命周期、路由、会话、事件、通知和门禁均可验收。

**尚未批准：** 第 13.2 节的 14 项决策（含 B-D14 Trial ABI）、C 的包格式/信任根/状态介质/依赖策略。Trial 候选 A/B 的 ABI 由 PLAN-1 决定，当前不冻结。规格批准前不启动平台编码。

**未完成：** 未编写任何代码、未创建工程、未安装/构建、未修改旧项目或 ADR。
