# S0 空宿主（FG-1）证据

日期：2026-11-10（Asia/Shanghai）
范围：仅 S0 / P2-002、P2-010、P2-011、P2-012、P2-013、P2-014。P2-001 已通过（R4）。
结论：初轮 **S0 本机 PASS**；R1 复审修复后的复测见 §9（Tests.Unit 50/50 + 旧测试 23/23 = 73/73，Windows 自测 26 项必需失败 0）；R2 复审修复后的复测见 §10（Tests.Unit 54/54 + 旧测试 23/23 = 77/77，独立 Host build/publish 及最终 smoke 见 [S0-REVIEW-R2-SUMMARY.md](S0-REVIEW-R2-SUMMARY.md)）。这是 S0 空宿主证据，不是 S1/S2 包、状态、TUI 或业务插件验收。

> **R1 复审更新（2026-11-10）：** `docs/verification/s0-review-r1.md` 的 B-S0-01/B-S0-02 与本地五项复核已定点修复。本文 §1–§8 保留初轮证据；R1 的新命令、负例、退出码和证据路径见 §9 与 [S0-REVIEW-R1-SUMMARY.md](S0-REVIEW-R1-SUMMARY.md)。

> **R2 复审更新（2026-11-10）：** `docs/verification/s0-review-r2.md` 的独立 Host build/publish 前置依赖已通过 build-only Gates 引用修复；本地追加草稿关闭竞态修复与独立入口负例见 §10 与 [S0-REVIEW-R2-SUMMARY.md](S0-REVIEW-R2-SUMMARY.md)。未自行宣布 FG-1 通过。

## 1. 环境与隔离

- Windows 10.0.22621 x64；工作区 `.NET SDK 10.0.403`，Runtime `10.0.14`。
- 命令显式使用：`C:\Users\Hyacinth\AppData\Local\Microsoft\dotnet\dotnet.exe`（未使用 PATH 的 .NET 9）。
- Avalonia `12.1.2`，vendored `third_party/AvaloniaFluentUI` `2.0.6`。
- 离线配置：`NuGet.offline.config` + 只读缓存 `F:\nuget\.nuget\packages`；未修改既有 `NuGet.config`。
- 唯一实验根：`D:\HIS.Portal-S0-Lab`（运行前不存在，本轮创建）。构建、测试、store、发布、日志全部在此。
- 未清理、覆盖或写入既有 M1 `artifacts/`；未修改 M1 源码、旧测试、第三方、实验、原型、NestJS 或旧系统。
- 未执行 Git add/commit/stash/push，未发布到生产。

## 2. 新增与修改

新增生产骨架（8 个）：

- `src/HIS.Portal.SDK`
- `src/HIS.Portal.SDK.Packaging`
- `src/HIS.Portal.UI.Avalonia`
- `src/HIS.Portal.State`
- `src/HIS.Portal.Packaging`
- `src/HIS.Portal.Updater`
- `src/HIS.Portal.Runtime`
- `src/HIS.Portal.Host`（WinExe，独立，不引用 `HIS.Portal.App`）

新增测试/工具：

- `tests/HIS.Portal.Tests.Unit`（37 项）
- `tools/HIS.Portal.Gates`（G1–G5、DG-1）
- `tools/gates/run-gates.ps1`、`tools/gates/test-gates-negative.ps1`

修改：

- `HIS.Portal.slnx`：只追加 10 个 S0 工程条目（8 生产 + Tests.Unit + Gates），保留 App 与旧 Tests。
- 未修改任何既有 M1 文件；工作树原有的 M1/配置/README/文档改动保持原样。

P2-014 只放最小可编译基线，未冻结、未虚构完整 SDK：

- `PageKey`、`PluginId`、`RouteId`、`InstanceKey`（`InstanceKey` 比较 `OrdinalIgnoreCase`）。
- `PageEditState`（Clean/Dirty/Saving/SaveFailed）。
- `PackageIdentity`（pluginId/version/packageHash）。
- `UI.Avalonia`、`State`、`Packaging`、`Runtime`、`Updater` 本轮只有可编译骨架；没有包验证、状态写入、ALC、更新逻辑或业务类型。

Host 使用 `third_party/AvaloniaFluentUI` 主题，但不引用 M1 App。

## 3. 命令与退出状态

所有命令在 `F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal` 执行；`$lab = D:\HIS.Portal-S0-Lab`。

| # | 命令（摘要） | 退出 | 实测结果 |
| --- | --- | --- | --- |
| 1 | `dotnet restore HIS.Portal.slnx --configfile NuGet.offline.config --packages $lab\packages -p:ArtifactsPath=$lab\artifacts -p:UseArtifactsOutput=true --disable-parallel --no-http-cache` | 0 | 13 个项目全部还原 |
| 2 | 基线：`dotnet test HIS.Portal.slnx -c Debug --no-restore ... --results-directory $lab\test-results\baseline` | 0 | **旧测试 23/23 通过** |
| 3 | `dotnet restore ... -r win-x64 ...`（S0 全解决方案） | 0 | 8 生产 + Tests.Unit + Gates + App/Tests 全部还原 |
| 4 | `dotnet build HIS.Portal.slnx -c Debug --no-restore -m:1 --disable-build-servers -p:ArtifactsPath=$lab\artifacts` | 0 | 0 error；Debug 产物在 `$lab\artifacts\bin` |
| 5 | `dotnet test tests/HIS.Portal.Tests.Unit ... -c Debug --no-restore` | 0 | **37/37 通过** |
| 6 | `dotnet test HIS.Portal.slnx -c Debug --no-build --no-restore ...` | 0 | **37 + 23 = 60/60 通过** |
| 7 | `dotnet publish src/HIS.Portal.Host/HIS.Portal.Host.csproj -c Release -r win-x64 --self-contained false --no-restore ... -o $lab\publish\host` | 0 | 56 个文件；`HIS.Portal.Host.exe` 162,816 bytes |
| 8 | 真实自测（final-9） | 0 | 21 项检查，必需失败 0；store 哨兵未变；focus=true |
| 9 | 同 store 重启复测（final-10） | 0 | 21 项检查，必需失败 0；store 哨兵仍在 |
| 10 | 正常启动 + `WM_CLOSE`（normal-close-final3） | 0 | 窗口标题正确；0.28s 退出；`host.json` 已写 |
| 11 | `--help` | 0 | 打印首片 CLI 与退出码说明 |
| 12 | `--store-root ... --diagnostics-dir ...\store\logs`（违规） | 2 | 拒绝；store 前后均为 0 项 |
| 13 | `tools/gates/run-gates.ps1` | 0 | G1–G5、DG-1 全 PASS |
| 14 | `tools/gates/test-gates-negative.ps1` | 0 | 6 个独立负向样本全部被拒（各 gate exit=1） |
| 15 | `git status --short` / `git diff --stat` | 0 | 只新增 S0 文件并最小修改 slnx；既有 M1 改动保持 |

### 3.1 自测关键断言（final-9）

JSON：`D:\HIS.Portal-S0-Lab\smoke\final-9\self-test.json`

- `main-window-visible`：真实窗口 1200×760。
- `empty-workspace-at-startup`：tabs=0、emptyState=True。
- `open-workspace-page`、`open-diagnostics-page`：tabs/views 各 2。
- `duplicate-open-activates-same-tab`：重复打开不新增标签。
- `activation-selects-existing-tab`：激活已有诊断页。
- `tab-strip-renders-open-pages`：tabStripItems=2。
- `active-page-view-visible`：visibleViews=1。
- `diagnostics-observable`：诊断文本含宿主/插件/存储事实。
- `no-business-page-identity`：仅有 `host/workspace/default`、`host/diagnostics/default`。
- `close-page-removes-view`：关闭后 tabs=1、views=1。
- `second-instance-exits-cleanly`：第二进程 exit=0。
- `second-instance-activation-handled`：activationCount=1。
- `second-instance-result-json`：`IsPrimaryInstance=false`、`activationSignaled=true`。
- `second-instance-does-not-bootstrap-primary`：第一实例退出前不存在第二个 `host.json`。
- `secondary-instance-does-not-write-store`：storeExisted=True、entriesBefore=1、entriesAfter=1。
- `foreground-observed`（信息项）：`GetForegroundWindow` 匹配宿主 PID，本会话观测为 true。
- `all-pages-closed`：tabs=0、views=0、emptyState=True。

截图：

- `D:\HIS.Portal-S0-Lab\smoke\final-9\empty-workspace.png`
- `D:\HIS.Portal-S0-Lab\smoke\final-9\platform-pages.png`

重启：

- `D:\HIS.Portal-S0-Lab\smoke\final-10\self-test.json`（同一 `final-9\store`，21 项必需失败 0）
- 该 store 内仅有测试前写入的 `sentinel.txt`，两个实例均未修改。

## 4. 门禁结果

正向报告：`D:\HIS.Portal-S0-Lab\gates\G1.json` … `DG-1.json`；日志 `D:\HIS.Portal-S0-Lab\logs\gates-positive-final5.log`。

| 门禁 | 退出 | 实测 |
| --- | --- | --- |
| G1 项目依赖 | 0 | 8 生产项目；无 App/plugins/tests/experiments/fixtures；传递 assets 无业务包 |
| G2 程序集依赖 | 0 | 元数据扫描 39 个托管程序集，跳过 3 个 native/不可读；无业务程序集/命名空间 |
| G3 业务类型 | 0 | 无 `IVisitRepository`/`VisitRecord`/`PageKind`/`DemoModuleFactory`/`HIS.Portal.Modules.*` |
| G4 业务字符串 | 0 | 扫 28 个生产源码/资源文件；白名单 0 条；无 Oracle/连接串/业务字面量 |
| G5 发布包 | 0 | 56 个文件；含 Host apphost；无 M1/fixture/tests/experiments/业务 DLL |
| DG-1 任务图 | 0 | 从设计 §5.2 读取 43 个 ID；唯一、依赖存在、无后向边、S0 不依赖后续、P2-014 共享、P2-050 依赖 P2-043/044 |

负向样本（证明门禁真的拒绝，且返回非零）：

`D:\HIS.Portal-S0-Lab\gate-negative\20261110-072716-d880e28e`

| 门禁 | 退出 | 拒绝原因 |
| --- | --- | --- |
| G1 | 1 | `ForbiddenProjectReference`（临时 csproj 引用 `HIS.Portal.App`） |
| G2 | 1 | `ForbiddenBusinessType`（临时程序集 `HIS.Portal.Modules.Negative.VisitRecord`） |
| G3 | 1 | `ForbiddenBusinessType`（同一临时程序集） |
| G4 | 1 | `ForbiddenBusinessString`（临时源码 `"Oracle"`） |
| G5 | 1 | `ForbiddenPublish`（临时发布目录含 `HIS.Portal.App.dll` 与 `tests/`） |
| DG-1 | 1 | `DuplicateTaskId`（临时设计表重复 ID/缺失依赖/错误数量） |

日志：`D:\HIS.Portal-S0-Lab\logs\gates-negative-final4.log`。

## 5. 测试分层与旧测试迁移清单

- 旧 `tests/HIS.Portal.Tests`：**保留未改**，23/23 通过。继续作为 M1 基线，不在 S0 中删除或重写。
- 新 `tests/HIS.Portal.Tests.Unit`：37/37 通过，覆盖 PageKey、HostOptions、SingleInstanceGuard、HostTabManager、HostExitCoordinator。
- 红→绿记录：HostTabManager 首次运行 4 个 SingleInstanceGuard 测试失败（同进程/同线程命名 Mutex 递归导致第二实例误判；`Global\` 校验顺序错误），修复进程内 admission 与名称校验后 37/37 通过。

迁移清单（简洁，不在 S0 创建 fixture）：

| 旧测试/内容 | 后续去向 |
| --- | --- |
| `TabManagerTests`（M1 具体 `PageKey`/`PageDocument`） | 已由 `HostTabManagerTests` 的泛化 `IHostPage` 行为覆盖；M1 旧测试保留到 App 归档评审 |
| `ModuleBoundaryTests`（`DemoModuleFactory`/`PageRegistry`/Nest 候选/WebView profile） | 业务模块与 Web 容器留到 fixture/后续切片；不在 S0 迁移 |
| `VisitDomainTests`（`VisitRecord`/仓储/门诊页面） | 业务插件/适配器；S0 明确不创建 |
| M1 `RuntimeDiagnostics`/自测中的 WebView 断言 | 保留在 M1；S0 只验证中性平台页与宿主诊断 |

## 6. 实测 / 单元测试边界

| 行为 | 证据 | 类型 |
| --- | --- | --- |
| 真实窗口启动、空工作区、标签渲染、活动页可见 | final-9 自测 + 截图 | 实测 |
| 打开/去重/激活/关闭/释放平台页 | final-9 + HostTabManagerTests | 实测 + 单元 |
| 第二实例退出、激活已有窗口、焦点观测、不写 store | final-9 第二进程 + 哨兵 | 实测 |
| 宿主退出后同 store 重启 | final-10 | 实测 |
| 正常窗口关闭（无脏页） | normal-close-final3 + WM_CLOSE | 实测 |
| 取消退出/保存失败不释放/放弃释放/非可关闭页退出释放 | `HostExitCoordinatorTests` | 单元 |
| 脏页退出确认 UI 的实际按钮点击 | 未执行 | **未实测**；当前仅协调器单元测试与真实干净关窗 |

## 7. 已知限制 / 未验证

- 仅 S0：不加载插件、不验证包、不读写生产状态、不做会话/权限/租约/更新/回滚/Launcher。
- `Runtime`/`Updater`/`State`/`Packaging`/`UI.Avalonia` 为可编译骨架；无 ABI 冻结、无半成品行为。
- 发布为 framework-dependent `win-x64`；未测试 self-contained、单文件、AOT/Trim。
- G2 只读元数据，不执行程序集；跳过 3 个 native/不可读 DLL。G5 只检查发布目录与 deps.json，不证明每条依赖代码路径。
- 前景窗口在本会话观测为 true；其他远程/非交互会话可能拒绝 `SetForegroundWindow`，自测把该项标为信息项而非必需项。
- 未验证 125%/多显示器/RDP、断电/缓存丢失、生产 PKI/撤销/离线策略、真实业务数据或生产部署。
- 未执行 Git 提交/暂存/推送；未接触生产环境。

## 8. 关键绝对路径

- 宿主发布：`D:\HIS.Portal-S0-Lab\publish\host\HIS.Portal.Host.exe`
- 最终自测：`D:\HIS.Portal-S0-Lab\smoke\final-9\self-test.json`
- 重启自测：`D:\HIS.Portal-S0-Lab\smoke\final-10\self-test.json`
- 宿主诊断：`D:\HIS.Portal-S0-Lab\smoke\final-9\diag\host.json`
- 第二实例诊断：`D:\HIS.Portal-S0-Lab\smoke\final-9\diag\second-instance.json`
- 空工作区截图：`D:\HIS.Portal-S0-Lab\smoke\final-9\empty-workspace.png`
- 平台页截图：`D:\HIS.Portal-S0-Lab\smoke\final-9\platform-pages.png`
- 门禁正向：`D:\HIS.Portal-S0-Lab\gates\`
- 门禁负向样本：`D:\HIS.Portal-S0-Lab\gate-negative\20261110-072716-d880e28e`
- 最终全量测试日志：`D:\HIS.Portal-S0-Lab\logs\s0-test-solution-final4.log`
- 正常关闭日志：`D:\HIS.Portal-S0-Lab\logs\normal-close-final3.log`
- CLI 行为日志：`D:\HIS.Portal-S0-Lab\logs\cli-final2.log`
- 非法 CLI 隔离：`D:\HIS.Portal-S0-Lab\smoke\cli-final2\diag\startup-error.txt`（store 未写入）
- 基线测试日志：`D:\HIS.Portal-S0-Lab\logs\baseline-test.log`

## 9. R1 复审修复与复测（2026-11-10）

### 9.1 修复点

- **B-S0-01**：`DiagnosticsView` 显式订阅/退订（`IDisposable`）；释放后已投递 `Refresh` 不刷新；`HostDiagnostics.ChangedSubscriberCount` 可观测。自测重复开关诊断页 100 次，订阅数 0；100 个弱引用在 `GC.Collect` + UI 队列排空后全部可回收。
- **B-S0-02**：`MetadataGate` 只跳过有效 PE 且无 CLR metadata 的 native DLL；空目录、损坏 PE、锁定/不可读 DLL、缺少 8 个预期生产程序集均非零拒绝；合法 native 保留。
- **R-INSTANCE**：`CreateName` 对 Windows 路径大小写归一；拒绝 device path/junction/reparse；secondary 完全不写文件（store/diagnostics/第二实例 JSON 均不写），证据改为退出码 + 主实例激活计数 + store 哨兵。CLI 空/非法路径返回 2；Mutex/Event 构造失败清理占位与句柄。
- **R-TABS**：关闭提交时重新读取当前活动页/索引，跳过 `_closing` 候选；新增异步屏障测试。`HostExitCoordinator` 加 tab exit gate；脏的不可关闭页也提示；Save 声称成功仍脏、等待中切换/新编辑/新开页均中止且不 ReleaseAll；取消恢复入口。
- **R-GATES**：G1 以 `restore.projectPath` 绑定本次构建的精确 assets，拒绝重复/同名/过期/不完整/传递禁止包；移除 `--skip-assets`。Host 专用 `Directory.Build.targets` 让普通 Host build 自动执行 G1–G4、Host publish 自动执行 G5，违规即非零。

### 9.2 复测数字

- 全解决方案：**50 + 23 = 73/73** 通过（`review-final-tests-4.log`；此前初轮为 37+23=60）。
- Host build：自动 G1–G4 PASS；Host publish：自动 G1–G5 PASS，56 个发布文件。
- 真实 Windows 自测 `review-r1\smoke\final6`：**26 项检查，必需失败 0**；store 哨兵 1→1；focus=true。
- 同 store 重启 `final7`：26 项检查，必需失败 0，storeEntries=1。
- 正常启动 + `WM_CLOSE`：exit 0，0.30s。
- G1 精确 assets 负例 4 项、G2/G3 空/损坏/锁定/缺程序集负例 6 项、实例/junction/大小写负例 7 项：全部按预期非零或 exit 2。
- Host build 入口负例：G4 `ForbiddenBusinessString`，build exit=1；Host publish 入口负例：G5 `ForbiddenPublish`，publish exit=1。

### 9.3 R1 证据路径

- 仓库摘要：[S0-REVIEW-R1-SUMMARY.md](S0-REVIEW-R1-SUMMARY.md)
- 仓库截图：`docs/verification/s0-r1/empty-workspace.png`、`docs/verification/s0-r1/platform-pages.png`
- 最终自测：`D:\HIS.Portal-S0-Lab\review-r1\smoke\final6\self-test.json`
- 重启：`D:\HIS.Portal-S0-Lab\review-r1\smoke\final7\self-test.json`
- 最终发布：`D:\HIS.Portal-S0-Lab\review-r1\publish\host\HIS.Portal.Host.exe`
- 最终全量测试：`D:\HIS.Portal-S0-Lab\logs\review-final-tests-4.log`
- 构建入口负例：`D:\HIS.Portal-S0-Lab\logs\review-build-enforcement-final.log`
- 正向门禁：`D:\HIS.Portal-S0-Lab\logs\review-positive-gates-final2.log`
- 负向门禁：`D:\HIS.Portal-S0-Lab\logs\review-gates-negative-final.log`、`review-g1-assets-final.log`、`review-metadata-final.log`、`review-instance-final.log`

### 9.4 R1 限制

- 真实脏页退出确认按钮点击仍未实测；当前由 `HostExitCoordinator` 单元测试与真实干净关窗覆盖。
- 未验证 RDP/不同权限会话、125%/多显示器、断电、生产 PKI/撤销/离线策略、真实业务。
- Host 专用构建门禁依赖 `pwsh` 与已还原的 Gates 项目；DesignTimeBuild 跳过，普通 `dotnet build/publish` 默认强制执行。
- 未执行 Git 暂存/提交/推送，未接触生产。

## 10. R2 复审修复与独立入口复测（2026-11-10）

### 10.1 A：Gates 进入 Host restore graph 且不进入运行产物

- Host 增加一条 build-only `ProjectReference` 到 `tools/HIS.Portal.Gates`：`ReferenceOutputAssembly=false`、`Private=false`、`PrivateAssets=all`、`ExcludeAssets=all`。
- G1 只放行这一条精确路径与元数据；非 Host 引用、错误路径、缺失/错误元数据均拒绝。G2/G5 新增 `HIS.Portal.Gates` 禁止项。
- 移除脚本二次 `dotnet build Gates` 与 `DOTNET_HOST_PATH` 前置；Gates 由 Host 项目图构建。普通 .NET 10 CLI 实测；未实测 Visual Studio。
- 独立目录 `r2\independent-build-cf5f230c`：**仅** Host restore exit 0 → Host build `--no-restore` exit 0（G1–G4 PASS）；同目录临时负例 build exit 1（`ForbiddenBusinessString`）；清理后 build exit 0。成功 output 的 Gates 文件 **0**、deps Gates 条目 **0**。
- 独立目录 `r2\independent-publish-44353379`：**仅** Host RID restore exit 0 → Host publish `--no-restore` exit 0（G1–G5 PASS，56 文件）；预置 `HIS.Portal.App.dll` 的 publish 负例 exit 1（`ForbiddenPublish`）。成功 publish 的 Gates 文件 **0**、deps Gates 条目 **0**。
- 解决方案默认并行 build：exit 0，G1–G4 PASS，Gates 构建行 1 次（无重复）。

### 10.2 B：草稿/关闭竞态

- `HostExitCoordinator` 在每个 `DiscardAsync` 调用前重新检查 `changedDuringExit`；A 的 Discard 挂起期间 B 编辑，恢复后中止，不调用 B.Discard、不 ReleaseAll；A 已执行的显式 Discard 不回滚。
- `HostTabManager.TryBeginExit` 在同一 gate 下原子检查 `_closing`；单页关闭 prompt 挂起时退出入口返回 false；并发 BeginExit 只有第一个成功。新增异步屏障测试。
- Tests.Unit 54/54；全解决方案 **54 + 23 = 77/77**。

### 10.3 最终产物 smoke 与门禁

- 使用独立 publish：`D:\HIS.Portal-S0-Lab\r2\independent-publish-44353379\publish\HIS.Portal.Host.exe`。
- 自测 `r2\smoke\final`：26 项检查，必需失败 0；哨兵 1→1；focus=true；100 次诊断开关 subscribers=0、aliveAfterForcedGc=0、已投递 Refresh 被忽略。
- 同 store 重启 `r2\smoke\restart`：26 项检查，必需失败 0；storeEntries=1。
- 正常启动 + `WM_CLOSE`：exit 0，0.36s。
- 正向 G1–G5、DG-1 exit 0；G1 六类负例、G2/G3 六类负例、旧负例、实例/junction/大小写负例全部按预期非零或 exit 2。
- 最终摘要：[S0-REVIEW-R2-SUMMARY.md](S0-REVIEW-R2-SUMMARY.md)
- 测试：`D:\HIS.Portal-S0-Lab\logs\r2-final-tests.log`；门禁：`r2-positive-gates.log`、`r2-g1-assets-final.log`、`r2-metadata-final.log`、`r2-instance-final.log`、`r2-gates-negative.log`
- 独立 build/publish 日志：`D:\HIS.Portal-S0-Lab\r2\independent-build-cf5f230c\`、`D:\HIS.Portal-S0-Lab\r2\independent-publish-44353379\`
- 最终 smoke：`D:\HIS.Portal-S0-Lab\r2\smoke\final\self-test.json`、`restart\self-test.json`
- 仓库截图：`docs/verification/s0-r2/empty-workspace.png`、`docs/verification/s0-r2/platform-pages.png`

### 10.4 R2 限制

- 未实测 Visual Studio/Designer；实测 .NET 10 CLI。`DesignTimeBuild=true` 跳过门禁。
- 真实脏页退出确认按钮仍未实际点击；由协调器单元测试覆盖，干净关窗与 100 次诊断开关为真实进程实测。
- 未验证 RDP/不同权限会话、125%/多显示器、断电、生产 PKI/离线策略、真实业务。
- 未执行 Git 暂存/提交/推送，未接触生产。
