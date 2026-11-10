# S1/S2 实施计划归档

[ChatGPT 原会话](https://chatgpt.com/c/6af2d8ab-7dec-83ea-8dfe-a63a235fef5f)

2026-11-10，门户连接器恢复后重跑。下方为 ChatGPT 网页回复的 Markdown 归档。末尾附 Codex 的本地核对记录。

## HIS.Portal｜S1/S2 下一阶段实施计划（连接器实读版）

结论：本次连接器读取成功，S1/S2 具备并行规划条件。 当前仓库确实包含 S0 宿主、共享契约和门禁工程，而 Packaging、State 仍是无实际行为的骨架。建议由 dsh-baton 统一前置契约和公共入口，随后分派 S1、S2 两条独立实施流，最终串行集成。

本轮只读检查，未运行构建、测试、应用，未修改任何文件。

### 一、本轮连接器实读结果

连接状态：成功

已实际调用 workspace_info、list_directory、read_file、search_workspace。

workspace_info 返回：

| 字段 | 实际结果 |
| --- | --- |
| workspaceId | ff48f460d884 |
| workspaceName | his-vue-nestjs |
| 根别名 | workspace:/ |
| HIS.Portal 相对目录 | AvaClient/HIS.Portal |
| 根工作区 Git | isRepo=false |

list_directory(AvaClient/HIS.Portal) 成功，返回 144 项。根工作区的 Git 结果不能证明子目录没有未提交改动，必须继续保护现有工作树。

#### 实际读取的主要文件

以下行号均来自本轮连接器响应，不是先前附件：

| 文件（均相对 HIS.Portal） | 实读行号 | 结果 |
| --- | --- | --- |
| docs/architecture/portal-platform-implementation-design.md | 510–1245、1845–1965、2000–2055，分段读取 | §5.2 任务表、S1/S2 协议、冻结门禁、人工决策 |
| docs/verification/S0-UX-CHATGPT-REVIEW-R2.md | 1–12 | R2 PASS、87 测试、83 必需 smoke |
| experiments/plan-1/VERDICT.md | 1–55 | A 8/8、B 9/9、C 16/16 |
| experiments/plan-1/C/T10-REPORT.md | 1–75 | T10 9/9、C 回归 16/16 |
| HIS.Portal.slnx | 1–47 | 现有平台及测试项目 |
| src/HIS.Portal.SDK.Packaging/PackageIdentity.cs | 1–19 | 共享包身份 |
| src/HIS.Portal.Packaging/HIS.Portal.Packaging.csproj | 1–26 | net10.0 骨架 |
| src/HIS.Portal.State/HIS.Portal.State.csproj | 1–21 | net10.0 骨架 |
| Packaging/PackagingLayer.cs、State/StateLayer.cs | 各 1–11 | 均为 S0 标记，无实际验证或状态写入 |
| tools/gates/run-gates.ps1 | 1–44 | G1–G5/DG-1 真实入口 |
| tools/gates/test-gates-negative.ps1 | 1–60 | 负向门禁入口 |

另外实读了 docs/architecture/portal-platform-implementation-design-review-r4.md 第 1–17 行：FG-0 已 PASS，批准 S0 开工。 不能因设计正文仍保留早期“待复审”状态而忽略这份较新的独立裁定。

docs/verification/S0-EVIDENCE.md 第 1–63 行确认 S0 的 P2-014 已建立，且不包含验证器、状态写入或插件加载行为。

此次指定的九个文件全部成功读取，未发现路径读取失败。

### 二、现状及最小共同约定

HIS.Portal.slnx:5–46 已包含 SDK、SDK.Packaging、UI.Avalonia、Packaging、State、Updater、Runtime、Host、两套 Tests 和 Gates；保留原 App 基线。

PackageIdentity.cs:10–18 已实现：

```csharp
PackageIdentity(
    PluginId PluginId,
    string Version,
    string PackageHash)
```

S1/S2 先共用这些字段，不在并行分支中分别扩展。IsComplete 仅验证非空，不能作为包安全证明。

Packaging.csproj:3–6,20–24 明确尚无 NuGet.Packaging、System.Security.Cryptography.Pkcs 引用；State 项目仅引用 SDK.Packaging。

按 §5.2 第 544–566 行：

- P2-014 是两流共同前置。
- 两流之间没有直接依赖。
- S3 的 P2-050 必须依赖 P2-022、033、043、044。
- S0 不依赖 S1+ 行为，不允许借 S0 壳绕过验证器或 State。

共同冻结前仅确认三个交界： 包身份与不可变字节交接、验证结果/失败码、State CAS 的期望字段和空值语义。需要改变共享接口时，由集成者先审批再派发。

### 三、S1｜SDK 与包信任流

独占所有权： src/HIS.Portal.SDK/**、src/HIS.Portal.UI.Avalonia/**、src/HIS.Portal.Packaging/**；拟建 tools/HIS.Portal.PackageTool/**、tests/packaging/**。

SDK.Packaging 属于公共契约区，S1 只能提交接口变更提案，由集成者统一修改。

| 顺序 | P2-ID 与交付 | 验证、失败停点 |
| --- | --- | --- |
| 1 | P2-020：SDK v0 契约 | 纯 BCL，无 Host/Avalonia 依赖 |
| 2 | P2-021：UI.Avalonia 页面工厂 | 返回未挂载 Control；不创建业务 Window |
| 3 | P2-022：ManifestValidator | 未知字段、非法路径/版本/路由/依赖必须拒绝 |
| 4 | P2-030：测试 PKI、PackageTool、9 类向量 | 合法、无签名、坏签名、篡改、非允许、撤销、过期、撤销过期、伪根 |
| 5 | P2-031：官方 Author CMS、内容完整性、内部根、SPKI/keyId | 签名和内部信任分别成立；失败码稳定 |
| 6 | P2-032：撤销、时间注入 | 缺失、过期、已知吊销、时钟回拨均有确定结果 |
| 7 | P2-033：安全解包和导入 | 验签前不解包；拒绝路径穿越、重解析点、大小写冲突、压缩炸弹；失败无半版本 |

依据 §6.1 第 665–711 行，只有前 13 项验证成功才能解包；解包后还须复核 Manifest 与文件哈希。

交接必须使用同一份已经验证的不可变包字节，不从可变 feed 或路径重新读取。

测试默认包大小/解压大小/文件数上限为 100 MB/250 MB/5000；生产配额另行审批。任一坏包被接受，S1 立即停止。

测试根、测试私钥、假时钟和撤销夹具不得进入生产信任库或客户端发布产物。

### 四、S2｜权威 State 流

独占所有权： src/HIS.Portal.State/**；拟建 tests/state/**、tests/HIS.Portal.TestDriver/**。

| 顺序 | P2-ID 与交付 | 验证、失败停点 |
| --- | --- | --- |
| 1 | P2-040：同卷 NTFS 布局、canonical JSON、快照哈希 | schema/哈希稳定；每插件索引、命名空间和墓碑一致 |
| 2 | P2-041：完整提交协议与 CAS | 同卷、flush、fence、replace、backup、journal 顺序正确 |
| 3 | P2-042：跨进程锁、generation/revision | 双进程一提交一 Busy；旧事务 StateConflict |
| 4 | P2-043：启动及恢复矩阵 | 坏槽、领先 fence、旧快照、.bak 不静默降代 |
| 5 | P2-044：子进程 crash harness | 至少五个提交点；恢复重复执行幂等 |

§6.4.4 第 1044–1127 行要求 CAS 比较 generation、revision、txnId、packageHash 和指针空值；null 是明确期望，不是通配符。

双槽 fence 规则不可放宽： 已初始化插件必须双槽合法、序号相邻，active 与最高槽完整匹配。fence 领先、坏槽或仅旧 .bak 可读，全部 fail closed，保留证据。

Bootstrap 必须按插件索引、命名空间证据及墓碑判定，不能因删光目录而重新初始化；A 已存在不得阻止合法的 B 首装。

generation 仅随版本指针提交递增，revision 随权威写入递增；serviceReady 与 routePublication 属于权威快照事务。不得复制 PLAN-1 的 readiness.json 旁路格式。

S2 只交付 T10/T12 将来需要的状态原语，不抢做 S3 Runtime 或 S5 Trial/Updater 编排。Process.Kill 是进程恢复测试，不是物理断电认证。

### 五、并行、集成与验证入口

建议 dsh-baton 作为唯一公共集成者，持有：

HIS.Portal.slnx、NuGet.offline.config、Directory.Build.props、SDK.Packaging 共享接口、公共 Gates，以及最终验证记录。

分派前记录文件清单与现有改动。可选隔离工作树或目录副本；不得要求提交、stash、reset、覆盖用户未提交内容。两流互不编辑对方文件。

合并顺序：

1. 核验 P2-014 与公共接口。
2. S1、S2 各自完成 ID 顺序与负向测试。
3. 集成者先合共享契约，再串行合项目/测试入口及 .slnx。
4. 统一编译、测试、G1–G5/DG-1、Windows smoke。
5. 失败则停在对应 ID，不以“后续切片补测”合并。

拟用 PowerShell 命令模板（未执行）：

```powershell
$root = "AvaClient/HIS.Portal"
$dotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"

& $dotnet build "$root/HIS.Portal.slnx" -c Debug -p:Platform=x64
& $dotnet test "$root/HIS.Portal.slnx" -c Debug --no-build --no-restore --nologo -m:1

pwsh -NoProfile -File "$root/tools/gates/run-gates.ps1" -Root $root -LabRoot $lab
pwsh -NoProfile -File "$root/tools/gates/test-gates-negative.ps1" -Root $root -LabRoot $lab
```

门禁脚本已存在，但要求预先构建 Gates 可执行文件及对应发布目录，故 $lab、GateExe、Publish 必须由集成者按隔离环境指定，不能直接假设默认目录可用。

以下属于拟建、目前不存在的验证入口：

```powershell
pwsh -NoProfile -File "$root/tests/packaging/run-vectors.ps1"
pwsh -NoProfile -File "$root/tests/state/run-crash-matrix.ps1"
```

每步留存命令、退出码、测试 JSON、失败向量和恢复前后快照摘要。S0 历史基线为 87 项全解测试与 83 项必需 Windows smoke，合并后必须重新跑，不将历史 PASS 当成当前 PASS。

### 六、准入、冻结与人工决策

| 门槛 | 必须满足 | 未满足 |
| --- | --- | --- |
| FG-1 / S0 | 原空宿主、G1–G5/DG-1、零业务 | 不接入未验加载 |
| S3 准入 | S1 022/033 与 S2 043/044 通过 | 不开始 P2-050 |
| FG-3 | S2 PASS、D-CONF-01 规格确认 | State 格式不得冻结 |
| FG-4 | S1 向量 PASS、D-CONF-02/03 确认 | 包/信任格式不得冻结 |
| FG-5 | 后续 S5、D-CONF-06/12 确认 | Trial ABI 不冻结 |
| RG-4 / FG-7 | 生产政策、PKI、真实断电、安全/部署验收 | 不进入生产 |

D-CONF-01 是 generation/revision 与 C 规格的技术勘误；D-CONF-02 涉及证书指纹与 SPKI 身份；D-CONF-03 涉及 Updater 通过 SDK.Packaging 端口获取 Runtime 能力的引用方向。这些由规格所有者确认，不能用站点政策替代。

D-CONF-06/12 属于后续 T12a 就绪与回滚语义，不阻塞 S2 工程编码，但阻塞相关 ABI 冻结。

D10 独立保留为站点决策： 离线宽限上限、到期受影响路由、可信时钟和恢复联网条件不得写死生产默认值。生产 PKI/HSM、撤销分发、每用户或机器级 store、ACL 和真实断电，也都属于 RG-4 审批，不是 S1/S2 的工程前置。

### 七、交给 dsh-baton 的最终执行要求

保持 ADR-0001/0003 的平台边界：宿主负责统一标签、导航、会话和平台服务；业务逻辑、旧系统访问及数据适配归独立插件。所有业务页在宿主标签内呈现，Host 不编译依赖业务插件，ALC 不视为安全沙箱。中性样例与测试数据必须显式标记为测试，不进入正式发布。

本次结果是“仓库实读后形成的可派发计划”，不是 S1/S2 已完成，也不是生产批准。 dsh-baton 应以 §5.2 的原始依赖表建立任务看板，按上述文件所有权分派，并以可复核证据逐步推进。

## Codex 本地核对

- 任务编号以[实施设计](portal-platform-implementation-design.md) §5.2 为准。FG-3 还要求已授权的 D7 设计基线，FG-4 还要求已授权的 D5/D6 设计基线。生产审批仍按 RG-4/FG-7 独立处理。
- 上文命令是模板。运行前应在隔离环境设定绝对项目路径、实验目录、当前构建的 Gates 可执行文件和 Host 发布目录，并通过 `-GateExe`、`-Publish` 显式传给两个门禁脚本。构建与测试应使用一致的 `Platform=x64` 和本轮构建产物。新增测试后，以 S0 用例全部通过为回归条件，允许总数增长。
- S0 壳层保留按既定设计标为「待开发」的 UI 占位。测试签名材料、验证夹具和中性测试插件应排除在正式发布之外。
- 本轮交付范围为规划归档。尚未派发 dsh-baton 或运行构建与测试。
