# 旧门户能力与组件依赖盘点（A）

> **状态：评审稿，未批准。** 本文只记录只读盘点结果，不构成实施授权，也不表示已选定首个业务插件。
>
> **文档编号：** A\
> **日期：** 2026-11-09\
> **执行方：** dsh-baton\
> **上游依据：** [A→B/C 执行计划](portal-platform-abc-execution-plan.md)、[下一步范围](portal-platform-next-scope.md)、[ADR-0001](../adr/0001-trust-and-run-plugins.md)、[ADR-0002](../adr/0002-stage-and-activate-plugin-updates.md)、[ADR-0003](../adr/0003-own-legacy-access-in-business-plugins.md)、[ADR-0004](../adr/0004-inventory-before-selecting-first-business-plugin.md)、[架构重审稿](../../PORTAL-PLUGIN-ARCHITECTURE-REVIEW.md)

## 0. 文档信息与边界

| 项目 | 内容 |
| --- | --- |
| 盘点对象 | 旧 YFClient（WinForms/DevExpress）、其启动器、发布工具、消息库、日志库，以及当前 HIS.Portal M1 |
| 代码基线 | `AvaClient/HIS.Portal`：Git HEAD `fbd3c44`（工作区存在未提交改动）；`DevClient` 与上级目录均不是 Git 仓库，按当前文件快照核对 |
| 允许动作 | 只读源码与文档；只写本文件、B、C 三份 Markdown |
| 未执行 | 未运行旧客户端或启动器；未构建、未安装、未连接任何 HIS 服务、数据库、凭据或生产环境；未读取真实患者数据；未修改旧项目、ADR、术语表或现有代码 |
| 生产证据 | **缺失。** 未取得生产菜单清单、岗位规则、组件调用频率、DLL/COM 分布和发布记录；本文不推测补全这些内容 |
| 下游 | [B：插件 SDK 与运行时规格](plugin-sdk-runtime-spec.md)、[C：插件更新与回滚规格](plugin-update-rollback-spec.md) |

### 0.1 路径基准

- `[R]` = 仓库根 `F:/Project/.vueTest/his-vue-nestjs`。除特别标注外，表中源码路径均相对 `[R]`。
- `[P]` = `AvaClient/HIS.Portal`（即 `[R]/AvaClient/HIS.Portal`）。当前门户源码标注为 `[P] ...`。
- 行号均指本文件写作时磁盘上的实际行号；行号是证据定位，不是稳定 API。

### 0.2 证据等级

| 等级 | 含义 | 使用方式 |
| --- | --- | --- |
| **S** | 静态源码已逐行核对，路径与行号可复查 | 可作为当前实现事实 |
| **R** | 代码路径存在，但结果依赖运行环境、注册表、数据库或 UI 交互 | 只能作为“待运行验证” |
| **F** | 现场证据缺失（生产菜单、岗位字典、调用频率、部署差异等） | 不得用目录结构或命名推测替代 |

### 0.3 能力 ID 约定

能力 ID 全局稳定，**B、C 不得重命名或复用为其他含义**。前缀含义：`BOOT` 启动、`AUTH` 会话与权限、`MENU` 菜单、`PAGE` 标签与页面、`COMP` 组件加载、`UPD` 更新、`MSG` 消息通知、`RPT` 报表打印、`CFG` 配置诊断、`DATA` 旧数据访问。

## 1. 结论摘要

1. 旧门户是“数据库驱动的菜单 + 文件级组件 + 进程内加载”的 WinForms 门户，不是插件平台。菜单、组件、权限和更新记录都在 Oracle 侧，客户端只负责查询、拼装和加载。
2. 权限至少在三处出现：登录权限、菜单权限（`USER_PERMISSION` + `ZJ`）、岗位限制与二次验证。但顶部 Ribbon 菜单的点击路径没有再次执行岗位校验和更新门禁，存在可绕过路径（`MainForm.cs:1051-1060`）。
3. 标签身份是“组件 ID + 规范化后的参数字符串”，没有插件 ID、路由 ID、实例键或版本身份（`DocFormBase.cs:125-133`）。同一组件不同参数会各开一个标签。
4. 组件加载有 7 种类型：VB6 COM、.NET DLL、宿主内部窗体、.NET 静态方法、VB.NET 综合查询、报表预览、Web 页面。.NET 程序集使用 `Assembly.Load(byte[])` 或 `Assembly.LoadFrom`，进入默认加载上下文，**没有可卸载边界**（`DllInvokeStandard.cs:17-32`、`DocFormManager.cs:423-462`）。
5. 旧更新是“文件哈希比对 + 下载覆盖”，不是“包 + 版本 + 签名 + 激活”。哈希算法取 `HashAlgorithm.Create()` 的默认实现，在 .NET Framework 上通常是 SHA-1；它具有完整性含义，**不具有发布者身份或可信签名含义**。
6. 旧客户端在下载后哈希与服务器记录不一致时，会反向修改服务器哈希记录（`ComponentUpdateDialog.cs:329-340`）。新平台不得继承这种“以下载结果修正可信记录”的做法。
7. 文件占用处理是“先删目标、再移动临时文件”；删除失败则把源/目标写入 `UserConfig.ini` 的 `FileBackup`，下次启动再复制（`ComponentUpdateDialog.cs:372-446`、`MainForm.cs:1527-1544`）。它能避免当场覆盖失败，但没有版本目录、没有上一可用版本指针，也没有健康检查。
8. 较新的启动器已经具备按 `seq` 的增量清单、暂存、哈希校验、备份、`File.Replace` 和单次事务内回滚（`DevClient/YFClient/YfClientLauncher/UpdateExecutor.cs:56-225`）。但它同样没有包签名校验、没有启动后健康检查，`rollbackPoint` 只被写入和读回，**没有任何代码用它执行跨重启回滚**。
9. 外部消息入口是 `WM_COPYDATA`。同一桌面会话中的任意进程都可以按约定 JSON 打开菜单、预览/打印报表或请求用户验证；接收端没有发送方身份校验（`MainForm.cs:1791-1968`、`MessageCorrespondent.cs:65-85`）。
10. 报表路径通过反射加载 `Form/UniversalInquire.dll`，并把连接字符串和参数传入报表程序集（`ReportHelper.cs:18-70`、`DocFormManager.cs:585-592`）。兼容期必须把它收进插件专属适配器或平台报表服务，不能把连接串继续扩散。
11. 当前 M1 仍有业务耦合（Demo、Outpatient、WebDemo 被宿主直接引用），但 `TabManager`、`PageHost`、退出前草稿确认、WebView 生命周期和诊断自测可以作为平台实现来源（`[P] TabManager.cs:38-157`、`MainWindow.axaml.cs:258-352`）。
12. **本文不选择首个业务插件。** 第 8 节只给出评分框架、硬性排除项和证据清单；任何候选排序都必须等生产证据补齐后另行评审。

## 2. 能力矩阵

四张表使用同一列定义，ID 全局唯一。`P` 采用重审稿定义：P0 为首个可用平台必须具备，P1 为真实业务迁移前必须具备，P2 为后续完善。`归属` 中的“平台服务”指未来 NestJS 侧服务；“适配器”指 ADR-0003 规定的插件专属旧访问边界。

### 2.1 启动、会话与菜单

| 能力 ID | 旧功能 | P | 证据 | 源码（相对 `[R]`）:行 | 已证实行为 | 依赖与缺口 | 归属 | 迁移策略 | 验收方法 | 待验证 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| CAP-BOOT-001 | 单实例启动与二次启动激活 | P0 | S | `DevClient/YFClient/YfClientDev/Program.cs:46-66`、`:243-278` | 按进程名和可执行路径比对；已存在时枚举窗口、还原并置前；`Mandatory` 参数允许强制新实例 | 依赖 Win32 `EnumWindows`/`SetForegroundWindow`；无跨会话、RDP、多用户隔离策略 | 宿主 | 重写为命名 Mutex + 单实例激活通道；`Mandatory` 仅保留给更新后重启 | 第二次启动不创建第二主窗，已有窗口被激活；更新重启不被单实例拦截 | 多会话/RDP 下的行为；`Mandatory` 的生产用法 |
| CAP-BOOT-002 | 启动器与主程序入口 | P0 | S | `DevClient/YFClient/YfClientLauncher/Program.cs:28-160`、`:995-1030`；`DevClient/YFClient/YfClientDev/YfClientDev.csproj:12-80` | 启动器按 `x64/x86/auto` 选择 `YfClientDev.App.*.exe`；支持 `launch/check/download/apply` 模式；主程序为 .NET Framework 4.6.2 | 目录约定固定；主程序可被直接启动而绕过更新；启动器自身也走自更新替换 | 宿主 + Updater | 保留“启动器先于宿主”的边界；宿主不自我覆盖；入口选择做成可诊断配置 | 入口缺失、目录错误、启动器自更新失败均给出明确错误码且不启动错误目标 | 现场部署目录、快捷方式是否直指 App 入口 |
| CAP-AUTH-001 | 账号密码登录、登录权限与设备绑定 | P1 | S | `DevClient/YFClient/YfClientDev/Dialogs/Login.cs:69-149`；`DevClient/YFClient/YfClientDev/Services/LoginWorkflow.cs:58-83`；`DevClient/YFClient/YFClientDev.Service/OracleClientService.cs:62-75` | 校验密码、检查“登录权限”菜单权限、写登录日志、建立 `LoginManager` 会话并尝试 Web 登录；可选 MAC 绑定限制 | 密码以明文等值比较；会话是静态类；Web 令牌获取失败不阻断登录 | 宿主 + SDK + 身份适配器 | 首期用中性测试会话验证契约；生产登录在真实业务迁移前接入；MAC 绑定改为服务端策略 | 密码错误、无登录权限、非绑定设备均被明确拒绝；审计含用户、时间、结果 | NestJS 认证契约；生产是否启用 MAC 绑定；令牌刷新与失效 |
| CAP-AUTH-002 | 免密登录与过期回退 | P1 | S | `DevClient/YFClient/YfClientDev/Services/LoginWorkflow.cs:85-125`；`DevClient/YFClient/YfClientDev/Program.cs:299-301` | 命令行预置密码 + `UserConfig.ini` 过期时间；过期或失败回退普通登录；成功后写新过期时间 | 密码经命令行传递；过期时间存本机 ticks；无设备/会话绑定 | 宿主 | 不迁移命令行密码；改为短期、可撤销、服务端签发的免密令牌 | 过期、撤销、换机均回退登录且不泄露密码 | 生产是否启用；谁可签发；与锁屏/切换用户的交互 |
| CAP-AUTH-003 | 会话上下文 | P0 | S | `DevClient/YFClient/YfClientDev/Data/User.cs:16-69`、`:132-148`；`DevClient/YFHIS.CoreNew/YFHIS.CoreNew/Login/LoginManager.cs:37-47` | 静态 `User.ID/UserName/AccessToken/RefreshToken`；登录时加载权限 `DataTable`；登出清空 | 全局静态、单会话；权限是整表快照；无会话失效事件 | SDK + 宿主 | 改为不可变会话快照 + 变更事件；插件只读；宿主负责失效 | 切换用户后旧页面不能继续使用旧身份；会话失效后业务调用被拒绝 | 令牌生命周期；多机构/多科室语义；权限刷新时机 |
| CAP-AUTH-004 | 锁屏、切换用户、退出 | P1 | S | `DevClient/YFClient/YfClientDev/UI/MainForm.cs:214-265`、`:1124-1127`；`DevClient/YFClient/YfClientDev/Other/LockService.cs:25-95` | 手动锁屏；锁屏窗口可切换用户或退出；解锁后重置计时 | 自动锁屏的钩子/计时器在现网代码中已被注释；锁定只在调用点生效 | 宿主 | 重写为 `SessionManager`：锁定、解锁、切换用户、失效四态 | 锁定后菜单与已开页面不可操作；切换用户清理旧页面；取消不丢草稿 | 生产超时策略；锁屏期间后台任务是否继续 |
| CAP-MENU-001 | 按权限加载菜单树 | P0 | S | `DevClient/YFClient/YFClientDev.Service/OracleMenuService.cs:19-24`、`:323-378`；`DevClient/YFClient/YfClientDev/UI/MainForm.cs:904-987` | 以 `USER_PERMISSION(permissionStyle=0)` 连接 `ZJ`，只取 `enabled=TRUE`；自动补父菜单；左侧手风琴与顶部 Ribbon 同时生成 | 依赖 Oracle 表结构与权限数据；菜单树包含无权限父级；无插件来源概念 | 宿主 + Runtime | Manifest 路由注册 + 权限过滤；菜单由宿主统一生成 | 安装插件后菜单自动出现；无权限用户看不到也打不开；父级分组正确 | 生产菜单清单；停用菜单的历史数据；菜单排序规则 |
| CAP-MENU-002 | 岗位限制与二次验证审计 | P1 | S | `DevClient/YFClient/YfClientDev/UI/MainForm.cs:679-729`；`OracleClientService.cs:55-60`、`:262-273` | 菜单 `Restrict` 为岗位列表；当前岗位匹配则放行；否则弹出二次登录，校验被验证人岗位并异步写 `menu_verify_Log` | 岗位来自 `ywry.zw` 单值；二次验证使用他人账号密码；日志含 MAC/IP | SDK + 宿主 | 保留“受控授权”语义，改为 `IApprovalService`：审批人、原因、时限、审计 ID | 岗位不符被拒绝；审批人/被授权人/时间/菜单可追溯；超时和取消有结果 | 岗位字典；哪些菜单配置了 `Restrict`；审批是否允许批量 |
| CAP-MENU-003 | 收藏、最近使用、启动项 | P1 | S | `DevClient/YFClient/YfClientDev/UI/MainForm.cs:772-816`、`:823-875`、`:1616-1644`；`OracleMenuService.cs:297-315` | 收藏写入 `ZJ_FAVORITES`；最近菜单取当前树前 N 项；启动项与权限取交集后自动打开 | 最近列表只在关闭时按当前界面回写；启动项跳过带 `Restrict` 的菜单；无跨设备漫游验证 | 宿主 | 统一用户工作区偏好；权限变化时自动收敛 | 升级/换机后偏好保留；无权限项不自动打开；重复项去重 | 最近列表的数据库持久化范围；多客户端并发 |
| CAP-MENU-004 | 菜单→组件→参数绑定 | P0 | S | `DevClient/YFClient/YfClientDev/Components/DocFormManager.cs:161-195`、`:324-391`；`DevClient/YFClient/YFClientDev.Service/Models/NavigationMenu.cs:8-110`；`ComponentHandle.cs:8-61` | `ZJ.handleId → componentHandle`；参数以 `\|` 分隔；支持 `{userid}/{u}`、`{connstring}/{cs}`、`{handle}/{h}` 与标题/URL 的 `{n}` 占位符 | 参数是字符串协议，无 schema；连接串可进入参数；组件类型决定加载器 | 宿主 + SDK | 路由参数改为显式、可校验的 schema；旧参数由适配器翻译 | 错误组件、缺参数、非法占位符均被拒绝并给出可诊断原因 | 生产参数样本；哪些菜单使用连接串占位符 |

### 2.2 页面、标签与组件加载

| 能力 ID | 旧功能 | P | 证据 | 源码（相对 `[R]`）:行 | 已证实行为 | 依赖与缺口 | 归属 | 迁移策略 | 验收方法 | 待验证 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| CAP-PAGE-001 | 标签打开、激活、去重与版本显示 | P0 | S | `DocFormManager.cs:203-223`；`DocFormBase.cs:125-133`；`MainForm.cs:2369-2394` | 以 `componentId + 规范化参数` 查找已开页面；命中则按类型激活；未命中才创建；状态栏显示文件版本或程序集版本 | 无插件/路由/实例键；参数只把 `{userid}`→`{u}`、`{connstring}`→`{cs}` 再比较；版本不参与去重 | 宿主 + SDK | `PluginId + RouteId + InstanceKey` 作为标签身份；版本单独记录；重复打开激活已有标签 | 同一路由同一实例只出现一个标签；不同实例可并存；升级不产生重复业务标签 | 复合参数的规范化边界；大小写与空白处理 |
| CAP-PAGE-002 | 浮动、停靠、全屏 | P2 | S | `DocFormManager.cs:71-87`、`:119-152`；`MainForm.cs:1737-1789` | COM 页面禁止浮动；.NET 页面允许；全屏隐藏任务栏并置顶；快捷键 Ctrl+Alt+8/9/0 | 依赖 DevExpress `TabbedView`；全屏/还原状态与浮动状态耦合 | 宿主 | 保留单窗口标签体验；首期不做浮动窗口 | 全屏进入/退出无任务栏残留；浮动被禁用或明确提示 | 多显示器、DPI 125%、任务栏自动隐藏 |
| CAP-PAGE-003 | 页面关闭与资源释放 | P0 | S | `DNetDocForm.cs:79-84`、`:123-132`；`WebViewDocForm.cs:171-237`；`HandleDocForm.cs:59-63`、`:92-97` | 标签 `Disposed` 时关闭并移除；.NET 页面 `Close+Dispose+GC.Collect`；WebView 解绑 bridge、移除宿主对象、释放控件；COM 页面 `WM_CLOSE` | 无统一异步释放；`GC.Collect` 不保证程序集卸载；异常路径可能漏解绑 | SDK + 宿主 | `ReleaseAsync` + 取消 + 订阅登记；宿主跟踪未释放资源 | 关闭后无事件订阅、定时器、WebView 或 COM 句柄残留；重复关闭幂等 | 弱引用/句柄计数实测；COM 关闭后进程是否残留 |
| CAP-PAGE-004 | 草稿保护与关闭确认 | P0 | S | `[P] src/HIS.Portal.App/Shell/MainWindow.axaml.cs:258-352`；`[P] src/HIS.Portal.App/Navigation/TabManager.cs:73-137` | 当前 M1 已实现：退出时先收集所有脏页面决策，任一取消或保存失败则整体取消；保存成功后才丢弃/释放 | 旧门户没有脏标记/保存契约；M1 的实现只覆盖演示页面，未验证插件 | SDK + 宿主 | 把 M1 的“先决策、后应用”模式产品化；插件页面实现 `IsDirty/Save/Discard` | 保存失败、取消、部分页面脏时均不丢草稿；退出可被取消 | 插件保存超时；后台任务未完成时的退出 |
| CAP-COMP-001 | VB6/COM 组件承载 | P1 | S | `DocFormManager.cs:405-421`、`:638-685`；`DllInvoke.cs:16-32`；`Util/DllRegisterHelper.cs:22-109` | 通过 ProgID 激活 COM；失败则 `regsvr32 /s` 注册（非管理员会触发 UAC）；取得 HWND 后重父化到标签容器 | 依赖本机注册表、位数、管理员权限；COM 不能随包卸载；全局机器状态被修改 | 适配器 | 不兼容界面用 Avalonia 或受控 Web 重写；兼容期专属适配器仅封装批准的非 UI 调用 | 重写页面在统一标签显示及关闭；验证适配器失败有诊断；宿主无 COM 注册或窗口重父化 | 生产 COM 清单、位数、是否已注册、卸载影响 |
| CAP-COMP-002 | .NET WinForms DLL 组件 | P1 | S | `DocFormManager.cs:423-462`、`:526-545`；`DllInvokeStandard.cs:17-32` | `Assembly.Load(byte[])` 或 `Assembly.LoadFrom`；反射创建 `Form`；可注入静态 `ConnString` 属性 | 默认加载上下文，无法卸载；程序集从 `Form` 目录按文件名加载；私有依赖冲突不可控 | 适配器 | 新平台用 Avalonia 重写；兼容期用独立适配器/进程外方案另行评审 | 页面在标签内运行；关闭后不阻止后续版本替换（至少不覆盖运行中文件） | 私有依赖冲突；混用 .NET Framework 程序集的可行性 |
| CAP-COMP-003 | Web 页面组件（WebView2） | P1 | S | `DocFormManager.cs:463-478`；`WebViewDocForm.cs:37-169` | WebView2 嵌入标签；URL 支持 `{n}` 索引占位符和 `key=value` 查询；初始化成功后注册 `customHost` bridge；非 `000` 用户禁用右键和 DevTools | 依赖 WebView2 Runtime；无导航白名单、下载权限、证书策略；bridge 为同步关闭请求 | 宿主 + 插件 | 受控 Web 插件：宿主拥有容器、白名单、profile；插件只提供页面与消息契约 | 页面加载、关闭无残留；越界导航被阻止；bridge 仅暴露白名单方法 | 导航白名单；下载/打印；WebView2 profile 隔离；离线缓存 |
| CAP-COMP-004 | 报表预览组件 | P1 | S | `DocFormManager.cs:585-592`；`Infrastructure/ReportHelper.cs:18-70` | 反射加载 `Form/UniversalInquire.dll`，调用 `GetReportPreviewForm`，传入报表 ID、参数、父窗口和连接串 | 依赖固定 DLL 与连接串；异常只弹窗+写日志；无权限检查 | 平台报表服务 + 插件 | 收敛为平台能力接口；插件申请、宿主鉴权、审计；连接串不下发 | 预览在宿主标签内；无权限被拒绝；失败有可诊断错误 | 报表 DLL 版本、依赖、是否可脱离旧连接串 |
| CAP-COMP-005 | 遗留专用加载器（综合查询/内部窗体/反射方法） | P2 | S | `DocFormManager.cs:423-462`、`:547-583` | `ZHCX` 加载 `YYGL.Client.InputForm.dll` 并 `CreateForm`；`Internal` 反射创建 `YfClientDev.*`；`DNetDllMethod` 调用静态方法 | 固定文件名/当前目录；与宿主同程序集；无隔离、无版本 | 插件（重写）或适配器 | 首期不迁移；需要时以独立适配器或重写承接 | 宿主发布包不再包含这些业务类型；旧入口不可用时给出明确下线提示 | 使用频率、业务归属、是否仍有维护价值 |

### 2.3 更新、版本与回滚

| 能力 ID | 旧功能 | P | 证据 | 源码（相对 `[R]`）:行 | 已证实行为 | 依赖与缺口 | 归属 | 迁移策略 | 验收方法 | 待验证 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| CAP-UPD-001 | 主程序更新 | P1 | S | `DevClient/YFClient/YfClientDev/Services/UpdateService.cs:74-123`、`:125-164`；`MainForm.cs:1240-1262`、`:1387-1443` | 旧的 `AutoUpdater.NET` 路径受 `EnableLegacyClientAutoUpdate` 开关控制；现网改为启动器 `--mode=download` 后台准备，退出码 11 表示已准备；重启生效 | 两条路径并存；旧路径只按 XML/哈希；无签名；开关值未知 | Updater + 启动器 | 宿主更新与插件更新彻底分离；宿主更新只走启动器 | 主程序更新不经插件仓库/插件状态机；失败可继续使用当前版本 | 生产开关值；启动器与主程序版本配套关系 |
| CAP-UPD-002 | 组件文件哈希检查与强制/可选更新 | P0 | S | `UpdateService.cs:252-390`；`CheckComponentUpdateService.cs:84-163` | 菜单/组件绑定的发布文件与本地哈希比对；`activated=false` 被过滤；强制更新直接进入下载，可选更新只提示 | 哈希算法取默认 `HashAlgorithm.Create()`（.NET Framework 通常 SHA-1）；无签名；无包级清单 | Updater | 包级签名 + 全文件哈希清单 + 版本状态机 | 哈希不符、未签名、签名错误均拒绝激活；可选更新不阻塞 | 生产哈希算法分布；历史哈希记录是否可信 |
| CAP-UPD-003 | 下载、覆盖与占用文件延迟补偿 | P0 | S | `UI/ComponentUpdateDialog.cs:226-266`、`:352-446`；`MainForm.cs:1527-1544` | 下载到 `DownloadTemp`；先删目标再移动；目标被占用时记录 `FileBackup` 到 `UserConfig.ini`，下次启动复制；ZIP 可就地解压 | 直接覆盖、无版本目录；失败可能半更新；ZIP 解压覆盖同目录 | Updater | 版本化暂存 + 原子切换；禁止覆盖运行中文件；失败保留当前版本 | 占用时不丢当前版本，下次启动完成或回滚；重复应用幂等 | 断电/进程被杀后的半更新；ZIP 覆盖范围 |
| CAP-UPD-004 | 增量清单与按序号暂存应用 | P1 | S | `DevClient/YFClient/YfClientLauncher/Program.cs:245-393`、`:656-716`；`UpdateExecutor.cs:56-225`；`UpdateStageStore.cs:108-177` | 按 `seq` 拉取 delta；下载到 `DownloadTemp/<seq>`；逐文件校验哈希；备份到 `UpdateBackup/<seq>`；`File.Replace` 替换；成功后推进 `currentSeq` | 无签名；无健康检查；`stage.Files` 只保留 `verified`；失败时依赖内存中的替换记录回滚 | Updater | 复用“序号 + 暂存 + 备份 + 原子替换”的思想；不复用其文件格式和状态名 | 重复应用同一 `seq` 幂等；中断后不产生半激活 | 崩溃发生在替换与状态保存之间；多进程并发 |
| CAP-UPD-005 | 发布端文件、绑定与变更日志 | P1 | S | `DevClient/ReleaseUpdate/ReleaseUpdate/Services/OracleReleaseService.cs:90-125`、`:174-209`、`:384-411`、`:556-561`；`SaveRelease.cs:34-89` | 发布文件记录、启停、强制/弹窗、哈希更新、`FileID` 递增、菜单/权限/处理程序绑定、变更日志 | 直接写生产库；无审批/签名/灰度；客户端可反向改哈希 | 平台服务（NestJS） | 新发布服务承接元数据与审计；客户端不直连发布库 | 发布记录可追溯；绑定关系可查询；变更需审批 | 现有发布流程、审批人、回滚发布方式 |
| CAP-UPD-006 | 失败回滚与版本保留 | P0 | S | `UpdateExecutor.cs:61-65`、`:363-388`；`LauncherStateStore.cs:61-96`（`RollbackPoint` 仅存取，无使用点） | 单次 `Execute` 内，关键文件失败会按备份记录回滚；`rollbackPoint` 持久化但全仓库检索无消费者；没有“上一可用版本”指针 | 无健康检查；无跨重启自动回滚；无隔离重试 | Updater | 由 C 定义 `previousGoodVersion`、待激活、隔离与回滚状态 | 更新后健康失败能恢复上一可用版本；故障版本不再重试 | 需要真实实现与故障注入 |
| CAP-UPD-007 | 离线运行与更新失败可启动 | P1 | S | `DevClient/YFClient/YfClientLauncher/Program.cs:455-499`；`LauncherConfig` 中 `AllowLaunchOnUpdateFailure` | 更新未配置时直接启动；清单获取失败时按配置允许继续启动；强制更新可 `ForceBlocked` | 强制更新与离线策略冲突；无“已验证本地版本”显式概念 | Updater + 宿主 | 离线继续使用已验证版本；仅强制安全更新可阻断 | 断网、清单 404、超时三种场景均可启动或给出明确阻断原因 | 生产是否允许强制阻断；离线时长上限 |

### 2.4 消息、通知、报表、配置与数据访问

| 能力 ID | 旧功能 | P | 证据 | 源码（相对 `[R]`）:行 | 已证实行为 | 依赖与缺口 | 归属 | 迁移策略 | 验收方法 | 待验证 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| CAP-MSG-001 | 外部消息打开菜单/组件 | P1 | S | `MainForm.cs:1791-1865`；`YFHis.Correspondent/MessageCorrespondent.cs:65-85`、`:208-211` | `WM_COPYDATA` 携带 `dwData=MessageCategory` 与 JSON；按 `InvokeType/OpenMenuType` 打开菜单或组件；`OpenEMR` 明确未实现 | 无发送方身份校验；无消息序号/去重/重放保护；同桌面任意进程可发 | 宿主 + 旧消息桥 | 受控 IPC/深链 + 发送方认证 + 授权 + 审计；旧桥只做翻译 | 合法消息打开已授权路由；伪造/越权消息被拒绝并审计 | 生产发送方清单；消息量；是否需要兼容旧发送端 |
| CAP-MSG-002 | 警报与通知展示 | P0 | S | `MainForm.cs:1813-1827`；`MessageCorrespondent.cs:123-202` | 警报弹窗（标题、文本、SVG 图标）；提供提示/警告/错误/成功快捷方法 | 无通知中心、历史、去重、分级；不能持久化 | 宿主 | 统一通知中心；插件只发结构化请求 | 通知可见、可关闭、可审计；重复通知按 key 合并 | UI 交互；通知是否含患者数据；免打扰策略 |
| CAP-MSG-003 | 外部请求用户验证 | P1 | S | `MainForm.cs:1953-1959`；`MessageCorrespondent.cs:90-106` | 外部进程请求弹出登录框，返回被验证用户代码（失败为 -1） | 同步阻塞发送方；只返回用户号；无原因/时限/审批记录 | SDK + 宿主 | 改为异步 `IApprovalService`，返回审批 ID、结果、时限 | 超时/取消/拒绝均有明确结果并审计 | 调用方清单；是否允许跨进程审批 |
| CAP-RPT-001 | 报表预览与打印 | P1 | S | `MainForm.cs:1871-1951`；`Infrastructure/ReportHelper.cs:18-70` | 外部消息触发预览/打印；按 `PrintType.Report/DataSet` 调用不同方法；参数名/值以 `\|` 分隔；打印异步执行 | 依赖 `UniversalInquire.dll`；连接串下发；无打印回执；无权限校验 | 平台报表服务 + 插件 | 平台能力接口：预览、打印、导出；宿主鉴权与审计 | 预览/打印在宿主标签内；无权限拒绝；失败有回执 | 打印机/驱动；打印是否必须同步；报表服务器 |
| CAP-RPT-002 | 打印机配置与默认打印机映射 | P2 | S | `DevClient/YFClient/YfClientDev/UI/SettingDialog.cs:51-72`；`MainForm.cs:1216-1223` | 读取本机已安装打印机；按打印类型从 `Form/HISPrinter.ini` 读取默认打印机；保存时写回 | 本机 INI，不随用户漫游；无设备能力校验 | 宿主 | 统一设置服务；按用户/站点/设备解析 | 设置持久化并生效；换机有明确默认策略 | 打印类型字典；网络打印机/共享打印机 |
| CAP-CFG-001 | 用户设置与偏好 | P1 | S | `DevClient/YFClient/YfClientDev/UI/SettingDialog.cs:29-98`；`MainForm.cs:1134-1214`、`:1551-1581` | 皮肤、菜单字号、最近数量、更新提醒、折叠 Ribbon、启动项、打印机；设置来自数据库配置项 + 本机 INI | 设置项由 `GetSettingMenus` 动态生成；部分仅本机；无版本化 | 宿主 | 统一 Settings；保留用户可感知语义；敏感项不入插件 | 升级后设置保留；非法值被拒绝；插件不能读他人设置 | 设置项全集；配置项来源；迁移兼容 |
| CAP-CFG-002 | 日志、运行日志与组件日志 | P1 | S | `DevClient/YFHIS.BaseNew/YFHIS.BaseNew/Log/LogHelper.cs:80-103`；`DevClient/YFClient/YfClientDev/UI/RunLogForm.cs:15-27`；`CheckComponentUpdateService.cs:15`、`:165-173` | 按模块/日期写文本日志；运行日志窗口累积文本；组件日志受 `EnableComponentLog` 开关控制 | 无关联 ID/结构化字段；日志可能含消息内容；无集中采集 | 宿主 | 结构化诊断 + 关联 ID + 脱敏；保留本地导出 | 能按插件/版本/会话定位失败；日志不含敏感数据 | 日志保留期；集中采集方案；脱敏规则 |
| CAP-DATA-001 | 旧 Oracle/HTTP 数据访问 | P1 | S | `OracleMenuService.cs:19-24`；`OracleClientService.cs:55-75`；`DevClient/YFClient/YfClientDev/Data/User.cs:71-104`；`[P] src/HIS.Portal.App/Infrastructure/Nest/NestApiCacheCandidate.cs:1-21` | 客户端直连 Oracle 执行菜单/用户/更新绑定 SQL；Web 登录通过 HTTP 发送用户名密码换取令牌 | 连接串在客户端；业务 SQL 散布；HTTP 是否 TLS 取决于配置 | 插件适配器 | 按 ADR-0003 由插件专属适配器封装；宿主无业务 SQL/连接串 | 宿主发布包与运行时无业务 SQL、Oracle 客户端依赖或连接串 | 全部 SQL/接口清单；NestJS 实际可用端点 |

> `[P] src/HIS.Portal.App/Infrastructure/Nest/NestApiCacheCandidate.cs:1-21` 是历史接口调查证据（`GET /api/v2/apicache`，标注 `candidate-not-connected`），不是可用客户端，也不应继续作为宿主运行时依赖。

## 3. 菜单、组件、权限与文件依赖的映射方式

### 3.1 实体关系（静态可见）

```
ZJ (菜单)
  zjid, parent_id, zjName, image, enabled, handleId, parameters, restrict
        │
        ├── USER_PERMISSION (yscode, tag=zjid, permissionStyle=0, restrict)
        │        └── 决定菜单是否出现在该用户树中
        │
        └── componentHandle (handleId)
                 id, handleName, componentType(DllStyle), fileName,
                 className, invokeMethodName, url, folderId, enabled
                        │
                        └── zj_update (zjid, fullPath, style)
                                 style: Navigation / Menu / NavigationGroup / Handle
                                        │
                                        └── updateFile (fileFullPath, name, folder, hash,
                                                        manadatory, activated, needRegister,
                                                        registerType, popupUpdate, fileId, releaseSeq)
```

| 映射 | 证据 | 含义 | 新平台对应 |
| --- | --- | --- | --- |
| 菜单 → 组件 | `DocFormManager.cs:161-177`；`DevClient/YFClient/YFClientDev.Service/Models/NavigationMenu.cs:63-70` | `ZJ.handleId` 指向 `componentHandle`；为空则报“未设置处理程序” | Manifest `routes[]`；无路由则菜单不出现 |
| 组件 → 加载器 | `DevClient/YFClient/YFClientDev.Service/Enums/NavigationEnums.cs:8-45`；`DocFormManager.cs:398-519` | `DllStyle` 决定 COM、.NET、Web、报表、综合查询等加载路径 | 插件类型（首期 Avalonia/受控 Web）与宿主页面工厂 |
| 菜单/组件 → 发布文件 | `DevClient/ReleaseUpdate/ReleaseUpdate/Services/OracleReleaseService.cs:556-614`；`zj_update.style` | 一个文件可绑定多个菜单/组件/处理程序；`style` 区分类型 | 包 → 路由/能力；不再按文件绑菜单 |
| 文件 → 更新记录 | `DevClient/ReleaseUpdate/ReleaseUpdate/Services/OracleReleaseService.cs:90-125`、`:174-209` | `updateFile` 记录哈希、强制、启停、注册方式、发布序号 | 包清单 + 版本状态；文件级信息只作完整性校验 |
| 参数 → 页面 | `DocFormManager.cs:379-391`；`DocFormBase.cs:29-39`；`WebViewDocForm.cs:72-106` | `\|` 分割；命名占位符在打开前替换；索引占位符用于标题和 URL | 路由参数 schema；宿主不解释业务字段 |

### 3.2 参数与组件类型

- 命名占位符：`{userid}`/`{u}`、`{connstring}`/`{cs}`、`{handle}`/`{h}`（`DocFormManager.cs:383-388`）。
- 索引占位符：标题 `{0}`、`{1}`…（`DocFormBase.cs:33-36`）；Web URL `{n}`（`WebViewDocForm.cs:84-106`）。
- 组件类型：`VBDll`、`DNetDll`、`Internal`、`DNetDllMethod`、`ZHCX`、`ReportPreview`、`WebPage`（`DevClient/YFClient/YFClientDev.Service/Enums/NavigationEnums.cs:8-45`）。
- 关键风险：`{connstring}` 会把数据库连接串放进参数列表；`DNetDllMethod` 还会把它注入目标类型的静态 `ConnString` 属性（`DocFormManager.cs:444-453`）。新平台必须禁止把连接串作为通用路由参数。

### 3.3 权限执行点与已发现的绕过

旧门户的权限检查分布：

1. **登录时**：`DevClient/YFClient/YfClientDev/Dialogs/Login.cs:112` 调 `CheckLoginPermission`，查 `USER_PERMISSION.permissionName='登录权限'`（`OracleClientService.cs:62-68`）。
2. **菜单加载时**：`GetPermissionNavigationMenus` 只返回有权限且启用的菜单（`OracleMenuService.cs:323-378`）。
3. **菜单点击时**：左侧手风琴路径执行 `CheckMenuPermission`，含岗位限制和二次验证（`MainForm.cs:679-729`）。

**绕行证据：** 顶部 Ribbon 的 `Item_ItemClick` 直接调用 `_docFormManager.OpenForm(componentID)`，既没有 `CheckMenuPermission`，也没有 `UpdateService.CheckUpdate`（`MainForm.cs:1051-1060`）。因此“菜单可见”与“点击时再次校验”并不可靠，不能把旧行为当作新平台权限模型的验收依据。新平台必须在“打开路由”和“调用能力”两处都由宿主强制执行，不能依赖 UI 入口。

### 3.4 重写/适配/不迁移边界

PLAN-0 明确区分旧行为证据和新平台验收。旧代码的 HWND 重父化仅作为历史事实。需要迁移的不兼容业务界面以 Avalonia 或受控 Web 重写，并通过宿主统一标签承载。插件专属适配器只封装获准的非 UI 旧调用。

| 旧实现 | 新平台边界 | 理由 | 验收 |
| --- | --- | --- | --- |
| VB6/COM（CAP-COMP-001） | UI 重写为 Avalonia 或受控 Web；仅批准的非 UI 调用可经插件专属适配器承接，其运行位置另行评审 | 需要本机注册、管理员权限、全局机器状态；无法随包卸载 | 宿主进程不调用 `regsvr32`、不持有 COM 对象 |
| .NET Framework WinForms DLL（CAP-COMP-002） | 不兼容 UI 重写为 Avalonia 或受控 Web；适配器进程仅承接批准的非 UI 调用 | 运行时/UI 框架不兼容；默认上下文无法卸载 | 宿主发布包无 WinForms/DevExpress 引用 |
| 综合查询/内部窗体/反射方法（CAP-COMP-005） | 不迁移；有业务价值时重写 | 与宿主同程序集、固定文件名、无隔离 | 宿主不再包含 `YfClientDev.*` 业务窗体 |
| Web 页面（CAP-COMP-003） | 受控 Web 插件，宿主拥有 WebView 容器、白名单和 profile | 可复用现有页面，但必须收紧导航/下载/桥接 | 页面在标签内；越界导航被拒绝 |
| Oracle/HTTP 旧访问（CAP-DATA-001） | 插件专属适配器；宿主零业务 SQL/连接串 | ADR-0003；权限、审计、部署环境约束 | 宿主无 Oracle 客户端依赖、无业务连接串 |
| 报表 DLL（CAP-COMP-004） | 平台报表能力接口或插件适配器 | 连接串扩散、DLL 依赖不可控 | 报表调用有鉴权与审计，不传连接串 |
| 旧哈希/文件覆盖更新（CAP-UPD-002/003） | 不复用；改用 C 的包/版本/签名/暂存/回滚模型 | 哈希不是签名；直接覆盖会半更新 | 不覆盖运行中文件；失败保留当前版本 |
| `WM_COPYDATA` 外部消息（CAP-MSG-001） | 只保留旧桥翻译；新入口用受控 IPC/深链 | 无发送方认证、无重放保护 | 伪造/越权消息被拒绝并审计 |

## 4. 组件加载、标签与关闭的时序（静态重建）

```text
点击菜单
  → MainForm.OpenMenu(menuId)                         [MainForm.cs:737-750]
      → UpdateService.CheckUpdate(menuId)             [UpdateService.cs:252-291]
      → DocFormManager.OpenForm(menuId)               [DocFormManager.cs:161-181]
          → IMenuService.GetNavigationMenu(menuId)    [OracleMenuService]
          → OpenComponent(handleId, parameters)
              → ActiveForm(componentId, parameters)    [DocFormManager.cs:203-223]
                  → 命中：ActivateDocument(existing)  → 结束
              → LoadComponent(...)                    [DocFormManager.cs:278-313]
                  → GetDllInfo → DllComponent
                  → LoadDll(cmp, isTab)               [DocFormManager.cs:398-519]
                      → VBDll: COM 激活/注册 → HandleDocForm → SetParent
                      → DNetDll: Assembly.Load → Form → DNetDocForm
                      → WebPage: WebView2 → WebViewDocForm
                      → ReportPreview: ReportHelper → Form
                      → ZHCX/Internal/DNetDllMethod: 专用反射
          → IncreaseComponentUsageCount
```

关闭路径：

```text
标签关闭
  → DllDoc.Disposed
      → DocFormBase.Close()
          → DNetDocForm: DllForm.Close + Dispose + GC.Collect
          → WebViewDocForm: 解绑 bridge → RemoveHostObject → Dispose WebView → Dispose Parfrm
          → HandleDocForm: CloseWindow(HWND)
      → 从 _docFormList 移除
```

**结论：** 旧门户的“关闭”只保证 UI 对象被释放，不保证程序集、COM 服务器、WebView2 运行时或静态事件被回收。新平台必须把“页面关闭成功”“插件卸载成功”“可安全替换”作为三个独立事实分别验证。

## 5. 更新、哈希、占用与回滚现状

### 5.1 两代更新路径

| 代际 | 入口 | 机制 | 证据 |
| --- | --- | --- | --- |
| 旧客户端内更新 | 菜单打开前 / 定时提醒 / “组件管理” | 远端文件表 + 本地哈希比对；`WebClient` 下载到 `DownloadTemp`；删目标后移动；占用则下次启动复制 | `UpdateService.cs:252-390`；`ComponentUpdateDialog.cs:226-446` |
| 启动器增量更新 | 宿主启动前 `--mode=download` / `launch` | `seq` 清单 + delta；按 `seq` 暂存、校验、备份、`File.Replace`；状态写 `update-stage.json` / `update-state.json` | `DevClient/YFClient/YfClientLauncher/Program.cs:245-393`；`UpdateExecutor.cs:56-225`；`UpdateStageStore.cs:108-177` |

两代机制可以并存：主程序由启动器更新，组件仍由客户端内文件更新。新平台必须把这两类更新统一到“包/版本”模型，但宿主更新与插件更新仍分开。

### 5.2 哈希完整性 ≠ 可信签名

这是本盘点最重要的安全结论之一：

- 旧客户端 `GetFileHash` 使用 `HashAlgorithm.Create()`，未显式指定算法（`UpdateService.cs:397-408`；`ComponentUpdateDialog.cs:485-496`）。在 .NET Framework 上这通常解析为 SHA-1（需在目标运行时复核）。
- 启动器 `FileHashUtility` 在 `hashType` 为空时也回退到 `HashAlgorithm.Create()` 或 SHA-1（`DevClient/YFClient/YfClientLauncher/FileHashUtility.cs:28-56`）。
- 启动器 `ManifestClient` 会解析 `signature` 字段（`DevClient/YFClient/YfClientLauncher/ManifestClient.cs:44`、`:91`），但只把它存入模型并由 `DevClient/YFClient/YfClientLauncher/Program.cs:750` 原样传递；**在 `DevClient` 的 C# 源码中未检索到包签名验证实现**。`X509` 相关命中仅出现在 HTTP 证书回调等位置，未见用于包签名的代码。
- 下载完成后，若哈希与服务器记录不同，客户端会把**本地下载文件的哈希写回服务器记录**（`ComponentUpdateDialog.cs:329-340`）。这使“发布记录”不再可信，必须在新平台中明确禁止。

因此：旧机制能发现传输损坏或文件被替换，但不能证明“谁发布了这个包”。新平台的信任模型必须由 C 规格定义签名封套/信任根，不能把 SHA-1/SHA-256 哈希当作发布者身份。

### 5.3 文件占用、半更新与回滚

- **占用检测**：删除目标文件时捕获 `UnauthorizedAccessException`，加入 `FileCantDeleteList`（`ComponentUpdateDialog.cs:371-385`）。
- **延迟补偿**：把源/目标路径序列化到 `UserConfig.ini` 的 `[Main] FileBackup`；下次 `MainForm_Load` 读取并弹出复制窗口（`ComponentUpdateDialog.cs:435-446`；`MainForm.cs:1527-1544`）。
- **半更新风险**：多个文件逐个删除/移动，没有事务；中途失败会留下部分新、部分旧的状态。`DownloadTemp` 中临时文件按时间戳命名（`ComponentUpdateDialog.cs:247-251`），没有版本目录。
- **启动器回滚**：`UpdateExecutor` 在关键文件失败时按本次替换记录回滚（`UpdateExecutor.cs:363-388`）；`rollbackPoint` 持久化（`UpdateExecutor.cs:61-65`；`LauncherStateStore.cs:61-96`），但检索不到消费者，**不能据此声称支持跨重启自动回滚**。
- **健康检查**：旧客户端与启动器都没有启动后健康检查；没有“上一可用版本”字段；没有故障版本隔离。

### 5.4 旧启动器与组件版本（静态）

| 组件 | 版本/目标 | 证据 |
| --- | --- | --- |
| 旧客户端 | .NET Framework 4.6.2；x86/x64 两套输出（`YfClientDev.App.x86/x64`） | `DevClient/YFClient/YfClientDev/YfClientDev.csproj:12-80` |
| DevExpress | 25.1.11.0（Bars、Reports、Drawing 等） | `DevClient/YFClient/YfClientDev/YfClientDev.csproj:115`、`:200-203` |
| WebView2 | 1.0.3485.44 | `DevClient/YFClient/YfClientDev/YfClientDev.csproj:218-225` |
| Newtonsoft.Json | 13.0.3 | `DevClient/YFClient/YfClientDev/YfClientDev.csproj:227-228` |
| AutoUpdater.NET | 1.9.2 | `DevClient/YFClient/YfClientDev/YfClientDev.csproj:100-101` |
| 启动器 | .NET Framework 4.6.2；程序集名 `YfClientDev` | `DevClient/YFClient/YfClientLauncher/YfClientLauncher.csproj:8-11` |
| LauncherSwapper | .NET Framework 4.6.2；`Exe` | `DevClient/YFClient/LauncherSwapper/LauncherSwapper.csproj:8-11` |
| 发布工具 | .NET Framework 4.5.2 | `DevClient/ReleaseUpdate/ReleaseUpdate/ReleaseUpdate.csproj:8-11` |
| 消息库 | .NET Framework 4.0 | `DevClient/YFHis.Correspondent/YFHis.Correspondent/YFHis.Correspondent.csproj:8-12` |

> 版本信息用于判断重写/适配成本，不代表这些组件会进入新平台。新宿主为 .NET 10 + Avalonia，旧 WinForms/DevExpress 代码不能直接复用。

## 6. 外部消息、通知、报表、配置与诊断

### 6.1 外部消息协议

- 传输：`WM_COPYDATA`（`DevClient/YFClient/YfClientDev/Infrastructure/Message.cs:26`；`MessageCorrespondent.cs:65-85`）。
- 载荷：`COPYDATASTRUCT.dwData` 为 `MessageCategory`，`lpData` 为 JSON；接收端替换 `\u0001` 后反序列化（`MainForm.cs:1806-1809`）。
- 类别：`ShowAlert=1`、`OpenMenu=2`、`OpenEMR=3`、`PreviewReports=4`、`PrintReports=5`、`UserValidate=6`、`BusinessReports=7`（`DevClient/YFHis.Correspondent/YFHis.Correspondent/Infrastructure/Message.cs:44-54`）。
- 风险：无发送方认证、无重放保护、无参数 schema 校验；`OpenMenu` 可直接打开菜单/组件，`UserValidate` 可触发登录框并返回用户号。
- 兼容策略：旧桥只做“旧消息 → 新深链/审批请求”的翻译；新入口必须校验发送方、目标路由、用户权限和参数范围，并记录审计。

### 6.2 通知

旧通知是“警报弹窗 + 图标”，没有通知中心、历史、去重或分级持久化（`MainForm.cs:1813-1827`）。新平台应把通知作为宿主能力：插件提交结构化请求，宿主负责展示、去重、审计和生命周期；插件关闭后不得再持有通知回调。

### 6.3 报表与打印

- 预览：`ShowReportPreview` / `ShowDataSetReportPreview`；打印：`PrintReport` / `PrintDataSetReport`；报表预览组件：`GetReportPreviewForm`（`MainForm.cs:1897-1948`；`DocFormManager.cs:585-592`）。
- 参数：`ParameterNames`/`Parameters` 以 `|` 分隔，长度必须一致，否则拒绝（`MainForm.cs:1883-1895`、`:1924-1936`）。
- 风险：把连接串传给报表 DLL；打印没有回执；报表 DLL 的依赖和版本不在客户端包管理中。
- 新平台：报表是“平台能力 + 业务插件申请”，必须鉴权、审计、限制参数类型；首期可用中性测试报表或纯本地打印验证契约，不接生产报表。

### 6.4 配置与诊断

- 用户设置来自数据库动态配置项（`DevClient/YFClient/YfClientDev/UI/SettingDialog.cs:93-98`）与本机 INI（`HISPrinter.ini`、`UserConfig.ini`）。
- 日志按模块/日期写文本文件（`DevClient/YFHIS.BaseNew/YFHIS.BaseNew/Log/LogHelper.cs:80-103`）；运行日志窗口只累积内存文本（`DevClient/YFClient/YfClientDev/UI/RunLogForm.cs:15-27`）。
- 组件更新日志受 `EnableComponentLog` 控制（`CheckComponentUpdateService.cs:15`、`:165-173`；`ComponentUpdateDialog.cs:25`）。
- 缺失：关联 ID、插件/版本维度、结构化字段、集中采集、脱敏规则、日志保留策略。

## 7. 跨项目读取证据

> 本节表格中的文件路径相对该行“项目/目录”列；其余章节的源码路径相对 `[R]`，`[P]` 开头的路径相对 `AvaClient/HIS.Portal`。

| 项目/目录 | 读取的代表文件:行 | 证明的事实 | 局限 |
| --- | --- | --- | --- |
| `DevClient/YFClient/YfClientDev` | `Program.cs:46-66`；`Services/LoginWorkflow.cs:41-125`；`UI/MainForm.cs:679-729`、`:904-987`、`:1791-1968`；`Components/DocFormManager.cs:161-519` | 启动、登录、菜单、权限、组件、消息、标签 | 未运行；生产数据未知 |
| `DevClient/YFClient/YFClientDev.Service` | `OracleMenuService.cs:19-24`、`:276-378`；`OracleClientService.cs:55-75`、`:262-273`；`Models/NavigationMenu.cs`；`Models/ComponentHandle.cs` | 菜单/权限/岗位/审计 SQL 与模型 | 依赖 Oracle 表结构；未连库 |
| `DevClient/YFHIS.CoreNew` | `Login/LoginManager.cs:37-101`；`Service/ICoreService.cs:8-16` | 会话与权限快照接口 | 仅静态；`ICoreService` 为 internal |
| `DevClient/YFHis.Correspondent` | `MessageCorrespondent.cs:65-247`；`DevClient/YFHis.Correspondent/YFHis.Correspondent/Infrastructure/Message.cs:44-54`；`Models/OpenComponentInfo.cs` | 外部消息发送契约 | 只覆盖发送端；接收端在 MainForm |
| `DevClient/YFClient/YfClientLauncher` | `DevClient/YFClient/YfClientLauncher/Program.cs:245-393`、`:656-760`；`UpdateExecutor.cs:56-225`；`UpdateStageStore.cs:108-177`；`ManifestClient.cs:20-139`；`FileHashUtility.cs:9-56` | 增量更新、暂存、校验、状态介质、自更新 | 未运行；无签名校验 |
| `DevClient/YFClient/LauncherSwapper` | `Program.cs:13-102` | 进程退出后替换主程序、哈希校验、失败回滚 | 仅主程序自更新；未覆盖插件 |
| `DevClient/ReleaseUpdate/ReleaseUpdate` | `Services/OracleReleaseService.cs:90-125`、`:174-209`、`:384-411`、`:556-614`；`SaveRelease.cs:34-89` | 发布端记录、绑定、哈希、启停、变更日志 | 直连生产库；未读取生产数据 |
| `DevClient/YFHIS.BaseNew` | `Log/LogHelper.cs:80-103` | 文件日志实现 | 无结构化/脱敏 |
| `AvaClient/HIS.Portal` | `src/HIS.Portal.App/Shell/MainWindow.axaml.cs:1-90`、`:258-352`；`Navigation/TabManager.cs:38-157`；`Navigation/PageKey.cs:1-20`；`HIS.Portal.App.csproj:26-34` | M1 业务耦合、可复用标签/草稿/WebView、依赖版本 | 工作区有未提交改动；未构建 |
| `backend-nestjs` | 仅 `.vscode/*`，无 `src` | 当前 checkout 不能提供 NestJS API 证据 | 未作为本轮结论依据 |
| `backend-nestjs-mono/backend-main` | 仅列目录（`access-control`、`user`、`modules` 等） | 存在可用于后续核实认证/权限的工程 | 本轮未逐文件核对，不能引用具体接口 |

## 8. 首迁候选评分框架（只定义，不选业务）

### 8.1 维度与权重

| 维度 | 权重 | 5 分（最有利） | 3 分 | 1 分（最不利） |
| --- | --- | --- | --- | --- |
| 业务独立性 | 20% | 单一职责、边界清晰、与其他业务无共享状态 | 少量共享查询/字典 | 跨多个业务、共享事务或全局状态 |
| 旧依赖复杂度 | 20% | 仅 HTTP/简单查询，无 COM、无旧 DLL | 有可封装的旧 DLL 或报表 | 多 COM/VB6、设备、打印、全局钩子 |
| 重写成本 | 20% | 2-3 个简单页面，无复杂表格/打印 | 中等表单/列表/打印 | 大量复杂交互、第三方控件、离线逻辑 |
| 权限与数据风险 | 20% | 只读、低敏感、权限规则清晰 | 有写入但可回退、权限可映射 | 高敏感、写多表、事务边界不清 |
| 测试及回退可行性 | 20% | 有非生产数据、可快速回退、失败不影响他人 | 部分可测、回退需人工 | 无测试数据、回退困难、影响面大 |

### 8.2 计分与门槛

- 每个维度 0-5 分；加权得分 = Σ（维度分 × 权重），范围 0-5；乘以 20 得到 0-100 分。
- 评分必须附证据：菜单 ID/组件 ID、源码路径、权限记录、依赖清单、非生产数据来源、回退步骤。
- **硬性排除项**（任一命中则不得进入候选）：
  1. 无法取得非生产测试数据或明确的脱敏方案。
  2. 业务负责人/验收人无法确定。
  3. 写操作的事务边界、补偿或回退方式无法说明。
  4. 依赖无法替代的 COM/设备/OCR/打印驱动，且首期没有适配方案。
  5. 与其他业务共享全局状态，移除插件会影响宿主或其他插件。
  6. 权限/岗位规则无法追溯到菜单 ID 或数据范围。
- **本轮不输出任何业务候选、排序或推荐**。评分表模板如下，待生产证据补齐后填写：

| 候选（待填） | 业务独立性 | 旧依赖 | 重写成本 | 权限/数据风险 | 测试/回退 | 加权分 | 硬性排除 | 证据链接 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 待评审 | - | - | - | - | - | - | - | - |

## 9. 风险、待运行验证与缺失证据

### 9.1 已证实的风险

| 风险 | 证据 | 影响 | 建议 |
| --- | --- | --- | --- |
| 哈希被当作可信记录并可被下载结果反向修改 | `ComponentUpdateDialog.cs:329-340` | 发布记录失真，无法证明发布者 | 新平台禁止；签名与哈希分离 |
| .NET 程序集无法卸载 | `DllInvokeStandard.cs:17-32`；`DocFormManager.cs:423-462` | 无法热替换；只能下次启动 | C 规格把“无法卸载”作为正常分支 |
| COM 注册修改全局机器状态 | `DllRegisterHelper.cs:89-120` | 需要 UAC；影响其他应用；难回滚 | 兼容期适配器/进程外；首期不迁移 |
| 顶部菜单绕过岗位校验与更新门禁 | `MainForm.cs:1051-1060` | 权限与更新策略可被绕过 | 新平台在路由/能力层强制校验 |
| 外部消息无认证 | `MainForm.cs:1791-1965` | 任意同桌面进程可打开菜单/打印 | 新入口认证、授权、审计 |
| 连接串进入组件参数与报表 DLL | `DocFormManager.cs:383-388`、`:444-453`；`ReportHelper.cs:41` | 凭据扩散 | 宿主不下发连接串；适配器持有 |
| 直接覆盖运行目录文件 | `ComponentUpdateDialog.cs:372-393` | 半更新、文件占用、回滚困难 | 版本目录 + 原子切换 |

### 9.2 待运行验证（R）

- 旧客户端的单实例在 RDP/多会话下的行为。
- COM 组件在 32/64 位、已注册/未注册、无管理员权限下的加载与关闭。
- WebView2 页面关闭后进程/用户数据目录是否残留。
- 标签去重在参数为空、参数含 `|`、参数含连接串时的实际匹配结果。
- 锁定/切换用户后已打开页面的实际行为。
- 更新过程中断电/杀进程后的目录状态与下次启动结果。
- 报表打印的同步/异步、失败回执和打印机依赖。

### 9.3 现场证据缺失（F）

- 生产菜单清单、菜单 ID 与业务功能的完整映射。
- 岗位字典、`Restrict` 配置范围、二次验证的实际使用规则。
- 各组件/DLL/COM 的调用频率、负责团队、是否仍维护。
- 生产发布记录、审批流程、回滚记录。
- 打印机型号/驱动、报表服务器、WebView2 运行时版本分布。
- NestJS 认证/权限/报表接口的实际契约（当前 `backend-nestjs` checkout 无 `src`）。
- 真实患者数据的范围与脱敏/非生产数据方案（本轮未接触）。

## 10. 与已接受 ADR 的一致性

| ADR | 本文对应 | 结论 |
| --- | --- | --- |
| [0001 可信插件与运行模型](../adr/0001-trust-and-run-plugins.md) | CAP-COMP-001/002/003、CAP-UPD-002/004 | 旧实现是进程内、默认上下文加载，不是可信插件模型；新平台需 ALC 边界与签名/授权分离 |
| [0002 自动下载与安全激活](../adr/0002-stage-and-activate-plugin-updates.md) | CAP-UPD-003/004/006/007、CAP-PAGE-004 | 旧实现有“下载/占用延迟”，但没有“待激活/健康检查/回滚”；C 需补齐 |
| [0003 旧访问归插件适配器](../adr/0003-own-legacy-access-in-business-plugins.md) | CAP-COMP-001/002/004/005、CAP-DATA-001 | 旧访问（Oracle/COM/DLL/报表）必须收进适配器；宿主不得保留业务 SQL/连接串 |
| [0004 盘点后再选首个业务插件](../adr/0004-inventory-before-selecting-first-business-plugin.md) | 第 8 节 | 本文只给评分框架，不选候选；生产证据缺失，不能进入选择 |

未发现与 ADR 的直接冲突。需要评审确认的边界：仅对获准的非 UI 旧调用评审适配器放在进程内或进程外。按 ADR-0003，旧窗口重父化及跨进程窗口嵌入不作为正式标签迁移的验收方式。

## 11. 评审结论与未完成项

**A 的完成判定（对照计划）：**

- 启动、会话、权限、菜单、组件、更新、消息、通知、打印、配置、诊断均有记录：**满足**（第 2、3、4、5、6 节）。
- 关键结论具有相对路径与准确行号：**满足**；行号为本快照实测。
- 区分静态证据、运行待验证、现场缺失：**满足**（S/R/F 与第 9 节）。
- 明确旧 DLL/VB6/WinForms 的重写或适配边界：**满足**（CAP-COMP-001/002/005、第 10 节）。
- 标注哈希异常、占用文件、更新失败风险：**满足**（5.2、5.3、9.1）。
- 未推测生产菜单清单：**满足**；清单明确标为缺失。
- 只给评分框架、不提前选业务：**满足**（第 8 节）。

**未完成/待评审：**

1. 生产菜单、岗位规则、组件清单与调用频率未取得，无法形成真实迁移排序。
2. 旧 COM/报表/综合查询的实际运行方式未验证。
3. NestJS 认证/权限/报表契约未核实。
4. 旧更新状态与文件格式是否需要在兼容期读取，尚未决定。
5. 本文不提出实施工单，不修改任何旧项目或 ADR。

**下一步：** 以本文件的能力 ID 为输入编写 B；B 不得引入业务类型，不得把旧哈希描述成签名。B/C 完成后按计划第 5 节做 10 个场景的交叉检查。
