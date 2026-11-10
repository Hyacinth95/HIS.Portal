# Avalonia HIS 插件式门户开发方案（重新立项评审稿）

方案版本： V2.0 · 架构重设\
工作区： `ff48f460d884`（his-vue-nestjs）\
目标平台： Windows x64 / .NET 10 / Avalonia，未来预留跨平台\
评审状态： 建议重新定义正式门户的架构与首期验收目标\
本轮操作： 已实际调用「Codex with ChatGPT · 门户程序」连接器，只读检查旧门户、关联组件、当前 M1、原计划与审查记录；未修改文件、执行程序或连接生产服务。

## 一、重新立项的核心结论

正式 HIS.Portal 应定位为通用插件运行平台，而不是包含各项 HIS 业务页面的桌面应用。

现有 M1 主要验证了 Avalonia 工作台、接诊演示页面、WebView 生命周期及桌面发布可靠性。这些成果有价值，但当前宿主仍直接包含业务模块，不能满足“独立开发、独立发布、动态安装和更新插件”的目标。

建议重新划分：

HIS.Portal.Host · 正式门户宿主

窗口 · 标签 · 导航 · 权限 · 会话 · 通知 · 插件管理 · 更新与回滚

稳定 SDK / 契约边界

门诊业务插件

独立发布

Web 业务插件

受控页面

其他业务插件

按需安装

每个插件独立管理 UI、业务逻辑和数据访问适配器

新架构应满足三个基本条件：

1. 宿主不引用任何具体业务插件程序集，也不包含业务数据模型与业务逻辑。
2. 新增、升级或移除插件不需要重新编译宿主。
3. 所有业务页面统一显示在宿主标签内，由平台管理权限、状态和生命周期。

此前 REVIEW: PASS 保留有效，其含义是旧 M1 代码质量审查通过，而不是新插件平台架构验收通过。

## 二、实际源码检查与关键证据

### 2.1 旧门户能力

以下路径相对于工作区。

| 能力      | 实际源码证据                                                                              | 结论                     |
| ------- | ----------------------------------------------------------------------------------- | ---------------------- |
| 启动与单实例  | `DevClient/YFClient/YfClientDev/Program.cs:30–63`                                   | 已实现单实例启动               |
| 登录与会话   | `Services/LoginWorkflow.cs:41–110`、`YFHIS.CoreNew/.../Login/LoginManager.cs:37–100` | 登录、权限加载、权限刷新           |
| 菜单权限    | `UI/MainForm.cs:679–722`                                                            | 菜单权限查询、岗位限制、二次验证与验证日志  |
| 动态菜单    | `UI/MainForm.cs:904–985`                                                            | 服务端菜单树、收藏、最近使用         |
| 菜单与组件绑定 | `Components/DocFormManager.cs:161–192`                                              | 菜单解析到组件，再创建页面          |
| 页面去重    | `DocFormManager.cs:203–218`、`DocFormBase.cs:125–133`                                | 按组件 ID 和参数查找已有页面       |
| 多技术组件加载 | `DocFormManager.cs:398–498`                                                         | VB6、.NET DLL、Web 页面等   |
| 标签与浮动   | `DocFormManager.cs:49–83`                                                           | 已有 TabbedView，部分组件允许浮动 |
| 主程序更新   | `Services/UpdateService.cs:74–157`                                                  | 启动器与旧更新机制并存            |
| 组件版本更新  | `UpdateService.cs:239–410`                                                          | 文件哈希、强制/可选更新判断         |
| 后台更新提醒  | `CheckComponentUpdateService.cs:63–143`                                             | 定时检查并触发发现更新事件          |
| 占用文件处理  | `UpdateService.cs:178–225`                                                          | 无法覆盖时标记需要重启            |
| 消息与通知   | `UI/MainForm.cs:1805–1959`                                                          | 提示、打开页面、报表、用户验证        |
| 外部消息入口  | `YFHis.Correspondent/.../MessageCorrespondent.cs:65–115、122–201`                    | 通过 Windows 消息发送业务指令    |
| 用户习惯与设置 | `UI/SettingDialog.cs:29–95`、`MainForm.cs:1551–1575`                                 | 皮肤、打印机、启动项、最近使用        |
| 锁屏      | `UI/MainForm.cs:214–235`                                                            | 会话锁定入口                 |
| 日志与诊断   | `UI/RunLogForm.cs:1–29`、`YFHIS.BaseNew/.../Log/LogHelper.cs:17–95`                  | 日志记录与查看                |

已读取 `ReleaseUpdate/ReleaseUpdate/Services/OracleReleaseService.cs:29–155` 和 `SaveRelease.cs:34–80`，证实旧发布端支持发布文件记录、启停、哈希更新、菜单/组件关联及变更日志。

值得注意：`ComponentUpdateDialog.cs:319–340` 在下载文件哈希与远端记录不同时存在更新远端哈希记录的逻辑。新平台不能继承这种以下载结果反向修正可信发布记录的做法。

### 2.2 当前 M1 的架构偏差

已读源码：

| 文件（相对于 `AvaClient/HIS.Portal/`）                | 行号    | 关键问题                                                   |
| ---------------------------------------------- | ----- | ------------------------------------------------------ |
| `src/HIS.Portal.App/Shell/MainWindow.axaml.cs` | 15–67 | 直接依赖 Demo、Outpatient、WebDemo 命名空间                      |
| 同文件                                            | 27–65 | 直接创建 `DemoVisitRepository` 与 `DemoModuleFactory`       |
| `Infrastructure/Demo/DemoModuleFactory.cs`     | 1–44  | 静态 `new HomeModule`、`OutpatientModule`、`WebDemoModule` |
| `Navigation/PageKind.cs`                       | 1–9   | 业务页面类型写死为枚举                                            |
| `Navigation/PageKey.cs`                        | 1–20  | Home、VisitList、VisitDetail、WebDemo 写死                  |
| `Navigation/NavigationCatalog.cs`              | 17–43 | 菜单由三个业务页面静态定义                                          |
| `Contracts/IModuleFactory.cs`                  | 1–14  | 只支持 `CanCreate(PageKind)`、`Create(PageKey)`            |
| `Contracts/IVisitRepository.cs`                | 1–26  | 门诊专用数据接口放入宿主契约                                         |
| `Modules/Outpatient/OutpatientModule.cs`       | 1–43  | 具体接诊页面在宿主工程内创建                                         |
| `Modules/WebDemo/WebDemoModule.cs`             | 1–23  | Web 演示页面在宿主工程内创建                                       |
| `HIS.Portal.App.csproj`                        | 1–46  | 业务源码与宿主共同编译                                            |

这说明：M1 有模块接口，但没有真正的插件安装、发现与独立加载机制。

即使把 `DemoModuleFactory` 换成依赖注入，也不能自动解决插件发布、程序集隔离和卸载更新。

### 2.3 可保留的工程成果

已确认：

- `Navigation/TabManager.cs:1–167`：通用标签激活、关闭与释放逻辑。
- `Shell/MainWindow.axaml.cs:258–352`：退出前草稿确认及取消退出。
- `Shell/MainWindow.axaml.cs:370–417`：PageHost 页面驻留与切换。
- `Modules/WebDemo/WebDemoView.axaml.cs:71–137、410–475`：WebView 状态和资源释放实践。
- `Infrastructure/Platform/NativeWindowProbe.cs:1–62`：Windows 原生窗口诊断。
- `Diagnostics/SelfTestRunner.cs`：已建立桌面自动化回归基础。

这些能力可以作为新平台的技术参考和通用实现来源。

原 M1 的 23/23 单测与 53/53 桌面自测仍是有价值的工程质量记录，但新的验收必须增加动态插件、版本替换及依赖边界。

## 三、旧门户能力保留矩阵

优先级定义：P0 为新平台首个可用版本必须具备；P1 为真实业务迁移前必须具备；P2 为后续完善。

| 旧能力               | 优先级   | 迁移策略                    | 可验证验收                     |
| ----------------- | ----- | ----------------------- | ------------------------- |
| 独立启动、单实例          | P0    | 宿主重写/复用                 | 防重复启动；异常退出可恢复             |
| 动态菜单和插件入口         | P0    | Manifest 注册，权限过滤        | 新插件安装后菜单出现，无需重编           |
| 标签去重与状态保持         | P0    | 抽取 TabManager           | 相同路由实例只激活已有标签             |
| 页面关闭及草稿保护         | P0    | 通用页面生命周期契约              | 保存失败、取消均阻止关闭              |
| 插件发现、安装和校验        | P0    | 新建 PluginManager        | 安装合法包成功，损坏包被拒绝            |
| 更新与版本回滚           | P0    | 新建独立更新机制                | v1→v2→失败→回滚               |
| 事件与通知             | P0    | 统一事件总线和通知中心             | 测试插件可发布、订阅并显示通知           |
| 登录、权限、岗位验证        | P1    | 兼容身份适配器，逐步迁移            | 未授权插件及页面不可打开              |
| 收藏、最近使用、启动项       | P1    | 宿主统一管理                  | 插件升级后仍保留用户设置              |
| 强制/可选更新与提醒        | P1    | 更新策略和通知中心               | 强制/可选/离线场景均有明确结果          |
| 外部消息打开菜单          | P1    | 旧消息桥接到统一路由              | 合法消息能打开已授权插件              |
| 打印和报表调用           | P1    | 平台能力接口，业务插件申请调用         | 受权限约束，记录审计                |
| 锁屏、切换用户、会话失效      | P1    | SessionManager          | 会话失效后阻止业务操作               |
| 用户配置和日志诊断         | P1    | 统一 Settings、Diagnostics | 可定位插件版本和异常                |
| 旧 Oracle/HTTP 访问  | P1    | 插件专属适配器                 | 宿主无业务 SQL 或连接字符串          |
| 旧 VB6/WinForms 业务 | P1/P2 | 按业务价值重写                 | Avalonia 或受控 Web 页面在标签内运行 |
| 完整插件生态管理后台        | P2    | 后续与 NestJS 平台服务配套       | 审批、发布、渠道、历史可追踪            |

这里的“保留”是指保留用户可感知的业务能力和交互语义，不是要求复用所有旧技术实现。

另外，旧菜单权限、组件绑定和更新机制已从静态源码确认；完整生产菜单清单、每个 DLL 的实际运行方式、调用频率及岗位规则仍需单独盘点，不能仅凭目录推断迁移顺序。

## 四、当前 HIS.Portal 代码如何处置

建议在新基线中按四类处理：

| 分类     | 当前代码                                                                                | 处理方式              |
| ------ | ----------------------------------------------------------------------------------- | ----------------- |
| 保留     | Shell 视觉布局、Fluent 样式、PageHost、TabManager                                            | 作为通用宿主核心          |
| 抽取通用能力 | PageKey、PageRegistry、关闭确认、WebView 生命周期、诊断、单窗口管理                                     | 改为独立平台 SDK 与运行时实现 |
| 移出生产宿主 | HomeModule、OutpatientModule、IVisitRepository、DemoRepository、WebDemoModule、demo.html | 迁至测试夹具或独立样例插件     |
| 归档参考   | PORTAL-M1-PLAN、R1 修复报告、原型发布结果、旧 SelfTestRunner                                      | 保存工程质量与技术验证证据     |

首页可以保留一个平台级空白首页，仅显示插件状态、通知、最近工作空间等通用信息，不包含门诊预约数量或患者数据。

`NestApiCacheCandidate.cs` 不应继续位于宿主运行时。它是历史接口调查证据，可移入架构文档或测试项目。

建议保留当前 M1 完整快照，不直接在已验收代码上进行大面积删除；新插件平台从明确的架构基线重组。

## 五、推荐的最小项目边界

不建议一开始拆分十几个平台类库。首期以四个生产项目加测试工程建立边界。

```
AvaClient/HIS.Portal/
├── src/
│   ├── HIS.Portal.Host/
│   │   ├── Shell/
│   │   ├── Navigation/
│   │   ├── Notifications/
│   │   ├── Diagnostics/
│   │   └── Bootstrap/
│   │
│   ├── HIS.Portal.SDK/
│   │   ├── Plugins/
│   │   ├── Pages/
│   │   ├── Routing/
│   │   ├── Events/
│   │   ├── Security/
│   │   └── Notifications/
│   │
│   ├── HIS.Portal.Runtime/
│   │   ├── Discovery/
│   │   ├── Loading/
│   │   ├── Lifecycle/
│   │   └── Permissions/
│   │
│   └── HIS.Portal.Updater/
│       ├── Packages/
│       ├── Verification/
│       ├── Activation/
│       └── Rollback/
│
├── tests/
│   ├── HIS.Portal.UnitTests/
│   ├── HIS.Portal.IntegrationTests/
│   └── Fixtures/
│       ├── NeutralPlugin.V1/
│       ├── NeutralPlugin.V2/
│       └── BrokenPlugin/
│
├── plugins/
│   ├── staging/
│   ├── versions/
│   └── active/
│
└── docs/
    ├── architecture/
    └── migration/
```

依赖方向：

```
Host ───────────► SDK
  │
  └─────────────► Runtime ─────► SDK

Updater ────────► SDK（仅包契约）

NeutralPlugin ──► SDK
```

业务插件不得被 Host 或 Runtime 项目静态引用。

插件打包、运行和升级时，插件自身引用同一公共 SDK 版本契约，独立携带私有依赖，但不私自装载另一份公共 SDK 或 Avalonia 核心程序集。

### 5.1 插件 Manifest 建议

以下是新设计提案，当前源码尚无该插件 Manifest。

```

{
  "schemaVersion": 1,
  "id": "his.sample.neutral",
  "version": "1.0.0",
  "type": "avalonia",
  "entryAssembly": "HIS.Sample.Neutral.dll",
  "entryType": "HIS.Sample.Neutral.PluginEntry",
  "minHostVersion": "2.0.0",
  "sdkApiVersion": "1.0",
  "runtime": {
    "framework": "net10.0",
    "rid": "win-x64"
  },
  "routes": [
    {
      "id": "main",
      "title": "中性测试页面",
      "navigationGroup": "测试"
    }
  ],
  "permissions": [],
  "capabilities": ["notifications.publish"],
  "dependencies": []
}

```

包签名、文件哈希和发布渠道元数据应由可信包清单或签名封套保护，不能只信任插件自己填写的 Manifest。

### 5.2 路由与标签身份

建议把当前 `PageKind` 枚举替换为插件路由标识。

```
pluginId + routeId + instanceKey
```

例如：

```
his.sample.neutral / main / default
his.outpatient / visit-detail / VIS-001
```

语义：

- `pluginId`：全局唯一插件标识。
- `routeId`：插件内部声明的页面。
- `instanceKey`：具体业务实例唯一键。
- `PageKey`：上述三者形成的稳定标识，不应包含显示标题。
- `pluginVersion`：由页面运行时另行记录，不应作为默认去重键，否则升级后可能意外生成重复业务标签。

需要兼容旧门户菜单时，由迁移映射表维护：

`legacyMenuId → pluginId / routeId / 参数映射`

禁止宿主直接理解门诊号、收费单号、病历号等业务字段。

## 六、SDK、权限、会话、事件与通知契约

### 6.1 插件基础契约

建议提供以下能力：

| 契约                      | 作用                  |
| ----------------------- | ------------------- |
| `IPlugin`               | 初始化、激活、停止和资源清理      |
| `IPluginContext`        | 获取允许的宿主服务           |
| `IPageFactory`          | 创建插件页面              |
| `IPageLifetime`         | Dirty、保存、放弃、关闭、释放   |
| `INavigationService`    | 通过 RouteKey 打开/激活标签 |
| `ISessionContext`       | 获取当前用户、机构和会话状态      |
| `IAuthorizationService` | 检查插件、页面与操作权限        |
| `IEventBus`             | 发布与订阅结构化事件          |
| `INotificationService`  | 提示、待办、进度与错误通知       |
| `IPluginStorage`        | 限定范围内的插件本地配置        |
| `IDiagnostics`          | 日志、关联 ID、生命周期指标     |

关键原则：

SDK 定义能力，宿主控制能力的授予。

插件不能自行声明“我是管理员”，也不能将 Manifest 中声明的权限直接视为已授权。

### 6.2 会话与权限

建议会话上下文包含：

`UserId、OrganizationId、DepartmentId、SessionId、AuthState、GrantedCapabilities`

首期可以通过中性测试会话模拟权限状态，但不能伪造实际生产登录契约。

正式身份适配应在核实旧 `LoginManager` 和未来 NestJS 认证机制后决定。

权限至少在三个位置执行：

1. 显示菜单前过滤。
2. 打开插件或路由前检查。
3. 插件调用宿主能力或后端接口时再次检查。

旧门户的岗位二次验证流程可保留业务语义，但应迁移为可审计的受控授权操作。

### 6.3 事件与通知

建议采用结构化事件封套：

```
EventId
EventType
SchemaVersion
SourcePluginId
Timestamp
CorrelationId
Payload
```

首期事件示例：

- `portal.plugin.activated`
- `portal.plugin.update.available`
- `portal.page.closed`
- `portal.notification.created`

事件默认不包含真实患者数据。业务事件需要额外定义数据分级和订阅权限。

通知服务统一处理：

- 信息、成功、警告、错误。
- 更新可用及更新完成。
- 插件安装失败。
- 需要用户操作的更新。
- 长任务进度。

必须支持事件订阅解除、取消订阅及关闭页面后的资源回收，避免事件总线引用阻止插件卸载。

## 七、插件运行方式的技术取舍

首期推荐

A. 可信 Avalonia 进程内插件

适用于同一开发团队、经过签名审核的原生业务插件。

通过 `AssemblyLoadContext` 和 `AssemblyDependencyResolver` 加载插件私有依赖，并统一共享宿主 SDK 和 Avalonia 相关核心类型。

优势是原生 UI 直接进入 PageHost，性能和交互一致性较好。

按需引入

B. 受控 Web 插件

适合以后迁移现有 Vue/NestJS 业务页面。

宿主拥有 WebView 容器，插件提供页面地址或受控本地资源、生命周期和消息桥接契约。

业务仍在同一标签中运行；需要验证导航白名单、会话、WebView2 profile 和下载权限。

后续阶段

C. 进程外服务或工作进程

适用于不可信扩展、易崩溃组件或复杂旧系统适配。

通过明确 IPC/HTTP/gRPC 协议提供服务；可使用宿主内受控 Web 前端展示业务 UI，但不将外部进程的 Win32 窗口强行嵌入 Avalonia。

### 7.1 AssemblyLoadContext 的关键限制

微软官方文档确认：

- 可使用独立的 ALC 与 `AssemblyDependencyResolver` 支持插件及其依赖版本。
- `Unload()` 只是发起协作式卸载。
- 未完成任务、线程栈、事件订阅、静态引用和强 GC 引用都可能阻止卸载。
- ALC 不提供安全隔离，同进程代码仍拥有进程权限。&#x20;

  [image](https://www.google.com/s2/favicons?domain=https://learn.microsoft.com\&sz=32)

  Microsoft Learn+2



因此必须区分：

页面关闭成功 ≠ 插件程序集卸载成功 ≠ 可安全热替换。

如果插件仍有打开标签、运行中的任务、原生资源、静态引用或订阅，默认不能卸载该版本。

首期可通过弱引用检测 ALC 是否真正回收，但必须把它当作可验证能力，而不是发布策略的前提。

## 八、独立插件更新与回滚设计

建议更新器独立于宿主业务逻辑，负责包的完整生命周期。

插件版本流转

发现可用版本 / 下载包

签名、哈希、兼容性、依赖校验

版本化暂存目录 / 不覆盖运行版本

空闲激活 / 下次启动激活 / 已验证热替换

健康检查及版本提交

通过 → 保留新版本

失败 → 恢复上一版本

### 8.1 校验和安装

建议独立包格式使用带签名的版本化包。首期可以选择签名 NuGet 包，也可以定义 ZIP 加签名封套，但不能仅靠 SHA-256 判断发布者身份。

如使用 NuGet 签名包，官方 `dotnet nuget verify --all` 提供签名验证能力；对于自定义格式则必须自行设计可信签名验证，不可直接套用 NuGet 验证结论。

[image](https://www.google.com/s2/favicons?domain=https://learn.microsoft.com\&sz=32)

Microsoft Learn+1



安装时按顺序验证：

1. 包签名及可信发布者。
2. 全文件哈希与签名清单一致。
3. 包内路径安全，拒绝目录穿越和覆盖宿主文件。
4. SDK、宿主版本、运行系统与 RID 兼容。
5. 插件依赖版本与冲突检查。
6. 插件 ID、RouteId 和能力声明合法。
7. 安装配额、允许目录及版本策略。

任何失败都不能影响已激活的旧版本。

### 8.2 三种更新激活策略

| 策略        | 条件                         | 首期要求         |
| --------- | -------------------------- | ------------ |
| 自动下载、延后激活 | 已发现合法更新                    | 必须支持         |
| 空闲时激活     | 插件无活动页面、无任务、无未保存状态         | 必须支持         |
| 下次启动激活    | 文件仍被占用、插件无法卸载或需要宿主升级       | 必须支持         |
| 运行中热替换    | ALC 真实卸载、资源释放、状态迁移和回滚均验证成功 | 首期仅做实验，不默认启用 |

首期默认：允许自动下载，不允许强制关闭有草稿的业务页面来激活更新。

### 8.3 回滚语义

采用版本目录和激活指针：

```
plugins/
└── his.sample.neutral/
    ├── versions/
    │   ├── 1.0.0/
    │   └── 2.0.0/
    ├── staging/
    └── state.json
```

`state.json` 只记录经过验证的版本状态、当前版本、上一可用版本及待激活版本。

更新事务需要写入日志，切换激活记录应采用可恢复操作，确保掉电或异常退出后能判定上一次激活是否完成。

健康检查至少覆盖：

- 插件可装载。
- Manifest 解析成功。
- SDK 初始化成功。
- 主要路由可创建页面。
- 简单页面可显示。
- 关闭和资源释放正确。
- 没有未处理的初始化异常。

失败时恢复上一已知正常版本，并将新版本标记为隔离；避免启动时无限重复失败更新。

### 8.4 离线与打开标签

离线时继续使用已验证的本地版本，不应因无法连接更新服务而阻止所有业务。

更新过程中：

- 有未保存草稿：必须保留，延后激活。
- 有打开标签但无草稿：默认等插件空闲。
- 插件支持状态迁移：另行验证状态序列化、版本兼容及恢复。
- 无法证明真正卸载：下次启动激活。
- 下载或校验失败：保持当前版本。
- 更新后健康检查失败：自动回滚。

正式主程序更新与插件更新须分开管理。宿主自身升级由启动器/更新器负责，不使用正在运行的宿主直接覆盖自身文件。

## 九、首期平台里程碑与验收闭环

建议重新定义平台 M1，不再把接诊演示页面作为主要交付物。

| 阶段           | 交付内容                                   | 阶段门禁           |
| ------------ | -------------------------------------- | -------------- |
| M0 架构冻结      | SDK、Manifest、路由、权限、更新状态机               | 宿主禁止引用业务程序集    |
| M1-A 空宿主     | Fluent Shell、PageHost、TabManager、通知与诊断 | 无业务插件也能独立启动    |
| M1-B 插件发现    | 扫描、验证、注册、动态菜单                          | 安装新插件无需重编宿主    |
| M1-C 中性插件 v1 | 独立插件包、简单表单、事件/通知                       | 插件 UI 在宿主标签内运行 |
| M1-D 中性插件 v2 | 独立发布、升级检测、版本切换                         | 不重新构建宿主        |
| M1-E 故障与回滚   | 错签名、缺依赖、初始化失败、更新失败                     | 旧插件可用，故障包被隔离   |
| M1-F 生命周期验证  | 标签关闭、草稿取消、卸载检测、延后激活                    | 不丢草稿，不泄漏明显资源   |
| M1-G 发布验收    | Windows x64 包、自动测试、依赖门禁、环境记录           | 形成可重复的发布闭环     |

### 9.1 中性插件必须验证

首期只做一个中性测试插件，不包含 HIS 患者数据。

v1 提供：

- 简单表单。
- 可编辑草稿。
- 页面打开和关闭。
- 一条事件发布。
- 一条通知显示。

v2 在 v1 基础上修改显示文本或增加一个字段，用来证明版本确实改变。

测试流程：

1. 启动空宿主。
2. 安装 v1，菜单自动出现。
3. 打开标签，重复打开仍保持一个实例。
4. 编辑草稿并取消关闭。
5. 触发事件和通知。
6. 下载 v2，保留当前 v1 页面。
7. 空闲后激活 v2；若不能卸载，则下次启动激活。
8. 安装故意损坏的包，确认隔离。
9. 模拟 v2 健康检查失败，确认恢复 v1。
10. 核查宿主 EXE/DLL 哈希与测试前相同，证明未重新编译宿主。

测试夹具、合成门诊插件和故障插件不得进入正式生产发布包。

### 9.2 架构依赖门禁

建议在 CI 中对 `HIS.Portal.Host` 和 `HIS.Portal.Runtime` 建立明确检查：

- 不允许引用 `HIS.Plugins.*` 业务程序集。
- 不允许使用业务插件命名空间。
- 不允许直接引用 `IVisitRepository` 等业务专属接口。
- 不允许在正式宿主中出现硬编码业务 PageKind。
- 不允许在正式发布包内复制测试插件 DLL。
- 允许在独立集成测试中以动态方式装载测试插件。

这些检查应作为自动测试，而不只是团队开发规范。

## 十、真实业务迁移策略

建议先完成上述平台闭环，再选择第一个真实业务插件。

候选选择标准：

| 标准     | 要求                      |
| ------ | ----------------------- |
| 业务范围   | 单一且边界清晰                 |
| 旧依赖    | DLL、Oracle、全局状态依赖可盘点    |
| UI 复杂度 | 可以用 Avalonia 或受控 Web 重写 |
| 数据访问   | 存在可验证的接口或明确兼容适配方式       |
| 权限     | 菜单 ID、岗位限制可追溯           |
| 测试     | 有可使用的非生产数据              |
| 风险     | 失败不影响其他业务插件             |

兼容期可以让插件内部通过专用适配器访问必要的旧服务，但不得把旧数据库连接、业务 SQL 和旧 DLL 调用放回宿主。

当前仍不能直接确定哪一个真实业务最适合首迁，因为尚未完成生产菜单清单及组件依赖关系盘点。

建议下一阶段通过只读证据表选定一个依赖最少的真实插件，而不是默认选择门诊接诊。

## 十一、待确认和未验证事项

### 已证实

- 旧门户具有动态菜单、权限控制、组件加载、消息、通知、更新及用户配置等平台能力。
- M1 静态绑定具体业务模块，尚非独立插件平台。
- 旧 M1 的单窗口标签、草稿保护和 WebView 生命周期实现具有可复用价值。
- 现有测试主要覆盖原型及演示业务，不覆盖插件独立打包和安装。

### 待运行验证

- Avalonia 页面实例与 collectible ALC 的实际卸载兼容性。
- 插件私有依赖与共享 Avalonia/SDK 程序集的冲突行为。
- 多插件事件订阅和静态引用是否阻止卸载。
- 原生 WebView 资源与 ALC 卸载顺序。
- Windows 125% DPI。
- 第二台 Windows 的独立部署。
- 旧菜单/组件对应的完整生产使用清单。

### 建议在正式实施前决定

以下为架构评审选项，不会直接修改项目或启动实施。

平台宿主与插件信任关系

仅允许内部签名可信插件（推荐首期）

未来允许第三方插件，但先全部进程外隔离

更新激活默认策略

自动下载、空闲激活；失败转下次启动（推荐）

所有插件只在下次启动激活

旧业务兼容边界

插件专属适配器封装旧访问（推荐）

统一建设独立旧系统服务网关

首个真实插件选择

完成依赖盘点后再选（推荐）

现在由业务负责人指定候选

提交架构评审选择

## 十二、下一步建议执行范围

建议先停止按旧 M1 继续增加门诊演示功能，也不立即迁移真实业务。

下一轮应集中交付三份评审成果：

1. 《旧门户能力与组件依赖盘点》：明确真实菜单、组件、权限、更新、通知及旧访问边界。
2. 《HIS.Portal 插件 SDK 与运行时契约》：冻结 Manifest、PageKey、Session、Permission、Event、Notification、Lifecycle 及依赖方向。
3. 《插件更新与回滚规格》：明确签名、版本目录、暂存、激活、失败隔离、离线、回滚和打开标签处理。

这三项评审完成后，再安排 dsh-baton 实现空宿主与中性插件 v1/v2 的最小闭环。

最终建议：保留 M1 已通过的底层工程成果，否定其以演示业务为中心的正式宿主划分，重新以“可信插件优先、通用宿主、独立发布、可靠更新、兼容期渐进迁移”为正式架构基线。
