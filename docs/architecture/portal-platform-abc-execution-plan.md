# HIS.Portal 插件平台｜A→B/C 评审材料执行计划

**执行方：** dsh-baton\
**工作区：** `ff48f460d884`（his-vue-nestjs）\
**执行范围：** `AvaClient/HIS.Portal/` 内新增或编辑 Markdown\
**阶段目标：** 完成三份可评审的架构材料，不实施代码。

## 一、已确认的架构基线

开始执行前，读取：

- `AGENTS.md`、`CONTEXT.md`
- `docs/adr/0001-trust-and-run-plugins.md`
- `docs/adr/0002-stage-and-activate-plugin-updates.md`
- `docs/adr/0003-own-legacy-access-in-business-plugins.md`
- `docs/adr/0004-inventory-before-selecting-first-business-plugin.md`
- `docs/architecture/portal-platform-next-scope.md`
- `PORTAL-PLUGIN-ARCHITECTURE-REVIEW.md`

上述目标文件已由本轮连接器成功读取。四项 ADR 均标记为 `accepted`。

**已确认、不得自行改变的决策：**

1. 首期仅运行内部签名可信插件；宿主不编译引用业务插件。
2. 更新自动下载，空闲且能够安全卸载时激活，否则下次启动激活。
3. 兼容期由业务插件专属适配器封装旧访问。
4. 依赖盘点完成后再评审首个真实业务插件。

Windows x64、.NET 10、Avalonia 优先；未来跨平台。所有业务 UI 必须在宿主标签内。

## 二、A：旧门户能力与组件依赖盘点

**优先执行，建议输出：**

`docs/architecture/legacy-portal-capability-inventory.md`

### 证据读取范围

只读检查：

| 能力 | 优先核对的源码 |
|---|---|
| 启动、单实例、登录 | `DevClient/YFClient/YfClientDev/Program.cs`、`Services/LoginWorkflow.cs` |
| 会话、用户与权限 | `YFHIS.CoreNew/.../Login/LoginManager.cs`、`Service/ICoreService.cs` |
| 动态菜单、岗位验证 | `YfClientDev/UI/MainForm.cs:679–722、904–985` |
| 菜单组件绑定 | `Components/DocFormManager.cs:161–305`、`YFClientDev.Service/Models/NavigationMenu.cs` |
| DLL、VB6、Web 加载 | `DocFormManager.cs:398–520`、`HandleDocForm.cs`、`WebViewDocForm.cs` |
| 标签与去重 | `DocFormManager.cs:49–83、203–218`、`DocFormBase.cs:125–133` |
| 更新、版本、文件占用 | `Services/UpdateService.cs`、`CheckComponentUpdateService.cs`、`UI/ComponentUpdateDialog.cs` |
| 旧发布机制 | `ReleaseUpdate/ReleaseUpdate/Services/OracleReleaseService.cs`、`SaveRelease.cs` |
| 外部消息、通知 | `MainForm.cs:1805–1959`、`YFHis.Correspondent/.../MessageCorrespondent.cs` |
| 报表、打印、配置、日志 | `Infrastructure/ReportHelper.cs`、`UI/SettingDialog.cs`、`UI/RunLogForm.cs` |

以上行号是现有评审的定位线索，dsh-baton 必须重新核对当前源码，不得直接复制为已验证结论。

### 文档要求

逐项建立能力矩阵，字段至少包含：

`能力ID｜旧功能｜优先级P0/P1/P2｜源码路径及行号｜已证实行为｜依赖｜缺口｜平台/插件归属｜迁移策略｜验收方法｜待验证事项`

另外整理菜单 ID、组件 ID、组件类型、参数、权限及文件依赖的映射方式。

建立首迁候选评分模型，建议采用：业务独立性20%、旧依赖复杂度20%、重写成本20%、权限与数据风险20%、测试及回退可行性20%。

**只定义评分标准，不提前确定候选。**

### 完成标准

- 启动、会话、菜单、权限、组件、更新、消息、通知、打印、配置和诊断均有记录。
- 关键结论具有相对路径与准确行号。
- 区分静态代码证据、运行待验证和现场证据不足。
- 明确旧 DLL/VB6/WinForms 的重写或适配边界。
- 标注旧文件哈希异常、占用文件、更新失败等风险。
- 未掌握的生产菜单清单不得推测补全。

## 三、B：插件 SDK 与运行时规格

**在 A 的能力分类完成后启动。建议输出：**

`docs/architecture/plugin-sdk-runtime-spec.md`

### 必须定义

1. **Manifest：** 插件 ID、版本、入口程序集、类型、SDK 版本、宿主兼容范围、RID、路由、权限、能力和依赖。
2. **项目依赖：** Host→SDK/Runtime，Runtime→SDK，插件→SDK；Host 不得静态引用业务插件。
3. **路由：** `PluginId + RouteId + InstanceKey`，版本与标签身份分离；重复打开激活已有页面。
4. **生命周期：** 发现、加载、初始化、创建页面、激活、Dirty、保存、放弃、取消、关闭、释放、停用。
5. **会话与权限：** 会话上下文、用户授权、岗位验证、插件能力授权及审计。
6. **交互：** 页面导航、事件总线、通知、订阅解除、错误和取消处理。
7. **ALC：** 私有依赖解析、SDK/Avalonia 共享程序集、引用清理、协作式卸载及失败诊断。
8. **架构门禁：** 包依赖检查、业务类型检查、测试夹具排除、SDK 兼容检查。

强调：ALC 不提供安全隔离；签名可信不等于自动获得全部平台权限。

### 完成标准

使用中性测试插件描述从安装、注册、打开标签、发布通知、编辑草稿到关闭释放的完整顺序；不得引用门诊专属模型。

## 四、C：插件自动更新与回滚规格

**与 B 协调编写。建议输出：**

`docs/architecture/plugin-update-rollback-spec.md`

### 必须定义

版本状态机：

`Downloaded → Verified → Staged → PendingActivation → Active`

失败分支包含 `Rejected、Quarantined、RollbackPending、RolledBack`，并明确合法状态转换。

覆盖：

- 下载来源、签名验证、哈希、安全解包。
- SDK、RID、宿主及插件依赖校验。
- 自动下载与版本化暂存。
- 无活动标签、草稿和任务时的安全激活。
- 无法卸载时延至下次启动。
- 激活记录原子生效和崩溃恢复。
- 健康检查失败隔离及上一可用版本回滚。
- 离线继续运行旧版本。
- 宿主更新与插件更新的职责分离。
- 草稿、打开标签、后台任务与更新的冲突处理。

**待评审而非既定：** 包采用签名 NuGet 或自定义签名封套、信任根、证书轮换与撤销、状态持久化介质、依赖冲突策略。

### 完成标准

通过状态转换表与测试案例，说明所有成功、失败、取消及异常中断的处理结果；禁止通过覆盖运行中的 DLL 实现更新。

## 五、执行顺序与交叉检查

**步骤 1：** 核对 ADR 和术语，先完成 A 的证据表、能力矩阵与未确认事项。

**步骤 2：** 使用 A 的平台能力清单定义 B；明确所有通用能力的 SDK 接口和调用方向。

**步骤 3：** 依据 B 的生命周期、权限和依赖契约编写 C。B/C 可交叉修订，但不能产生不同的状态或术语定义。

**步骤 4：** 对三份文档执行一致性审查。

必须逐项核对以下场景：

| 场景 | 必须得到一致结论 |
|---|---|
| 无插件启动 | 宿主正常运行 |
| 未签名或坏签名 | 拒绝安装或激活 |
| 插件缺少依赖 | 隔离失败插件 |
| 重复打开同一路由 | 不产生重复标签 |
| 草稿未保存时更新 | 推迟激活 |
| ALC 无法卸载 | 转下次启动 |
| 更新后健康检查失败 | 恢复上一可用版本 |
| 网络中断或离线 | 当前已验证版本可用 |
| 插件越权请求 | 拒绝、记录审计 |
| 插件被移除或替换 | 宿主与其他插件不受影响 |

核对三份文档中的能力 ID、Manifest 字段、路由标识、状态名称、权限和更新门禁是否一致。

## 六、交付与限制

最终只交付上述三份 Markdown，列出实际读取文件、证据缺口、待决策问题及各自评审结论。

不得修改 `AGENTS.md`、`CONTEXT.md` 或已接受 ADR；若发现冲突，应在对应规格中记录 ADR 编号、冲突及建议，等待评审。

**允许写入：** `AvaClient/HIS.Portal/` 内本阶段 Markdown。\
**只读范围：** 旧门户、关联工程、NestJS、PortalPrototype、上游库。

禁止读取凭据、真实患者数据或访问生产环境；不执行代码实现、构建、部署、数据库操作、缓存清理或 GitHub 工单操作。

空宿主、中性插件 v1/v2、插件安装器和更新器的**编码阶段全部待三份规格批准后启动**。

**阶段完成判定：** A 的旧能力有证据，B 的插件契约不含具体业务依赖，C 的更新状态机可验证，三份文档一致且待决策项清晰。此时提交评审，不自动进入实施阶段。
