# S0 壳层 UX 改造证据（UX-01–05）

日期：2026-11-10（Asia/Shanghai）
范围：HIS.Portal S0 壳层 UX 增量；不含 S1/S2、运行时插件加载、包验证、状态写入、更新/回滚、生产连接。
结论：**本机执行 PASS，提交 ChatGPT 复审。** 三尺寸真实窗口截图、真实 Windows 键盘/焦点 smoke、85/85 全解决方案测试、G1–G5/DG-1 正负例、独立 Host-only restore/build/publish 均完成；未提交、暂存、推送或部署。

> 本文件是新增证据，不修改 `docs/verification/S0-EVIDENCE.md`、`s0-r1/`、`s0-r2/` 或任何既有复审记录。

## 1. 基线与隔离环境

| 项目 | 值 |
| --- | --- |
| 基线 | 已审 S0：77/77 测试（54 Tests.Unit + 23 旧测试），Windows smoke 26 项 |
| 本轮 | **85/85 测试**（62 Tests.Unit + 23 旧测试）；smoke **88 项检查 / 71 必需 / 必需失败 0** |
| OS | Windows 10.0.22621 x64 |
| .NET | SDK 10.0.403；Runtime 10.0.14 |
| Avalonia | 12.1.2；vendored `third_party/AvaloniaFluentUI` 2.0.6 |
| dotnet | `C:\Users\Hyacinth\AppData\Local\Microsoft\dotnet\dotnet.exe`（显式绝对路径） |
| 离线源 | `NuGet.offline.config` + 只读缓存 `F:\nuget\.nuget\packages`；无网络还原 |
| 独立实验根 | `F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37` |
| 磁盘 | 使用 F:，未清理既有目录或数据；D: 未被本轮实验写入 |

原有未提交改动全部保留。未执行 `git add/commit/stash/push`，未部署。

## 2. UX-01–05 落实

### UX-01 视觉基础

- 新增 `src/HIS.Portal.Host/Shell/PortalShellStyles.axaml` 与 `App.axaml` 通用资源：浅色 Fluent 色板、顶部 58px、左栏 232/60px、面包屑 36px、标签 43px、内容弹性、底栏 28px。
- 从原型复用的仅为通用色板、字体层级、NavItem/Card/Pill/TabView/搜索/对话框样式与通用图标；未引入业务页面、业务控件或原型命名空间。
- 顶部为品牌 + 真实平台搜索 + 快捷入口/通知/身份示例；右侧示例均有「待开发」「演示」「身份示例」等就地标识。
- 全局使用 `Microsoft YaHei UI`，正文 11–13px，卡片圆角与边框统一，三种尺寸无字体/边框错位。

### UX-02 导航布局

- 左栏分为「平台导航」「能力示例」「工作台示例」三组，三组**独立折叠**；每个分组头可单独收起/展开。
- 整栏可收起为 60px 图标模式，图标仍可操作；每个导航按钮均设置 `AutomationProperties.Name` 与 `ToolTip`，收起后标签隐藏但名称/提示保留。
- 活动真实页高亮工作区/诊断；演示预览打开时高亮对应演示导航项，关闭后恢复。
- 面包屑绑定真实 `PageKey` 与当前页标题；零标签显示「工作台 / 欢迎 / 未打开页面」，不构造医院/科室/患者路径。
- 1024×540 下隐藏左下重复状态卡，保证导航项可滚动可达；状态仍由全局底栏提供。

### UX-03 搜索与演示隔离

- 顶部搜索只索引真实宿主页（工作区、诊断）和独立 `DemoShellPreview` 合成项；两组在结果面板中分开显示并明确标注。
- 真实项带 host-only `PageKey`；演示项只带 `DemoKey`，`OpensBusinessPage` 恒为 false。
- 支持 Ctrl+K、键入过滤、Enter 打开选中项、Esc 关闭；Esc 后焦点恢复。演示选择只打开本地合成说明，不创建业务标签。
- 所有演示预览显著标注「待开发 · 合成演示」，弹窗内固定披露不写 store、不登录/改权限、不安装/更新、不发通知、不创建业务标签、不连生产。
- `DemoShellPreview` 为纯进程内静态数据；没有文件、网络、认证、插件目录或通知通道副作用。

### UX-04 标签与生命周期

- 标签使用既有 `HostTabManager` 语义：同 PageKey 激活现有标签、不重建视图；切换仅改变 `HostPageHost` 可见性。
- 标签可关闭、活动/脏页标记保留；长标题 `MaxWidth=218` + `CharacterEllipsis` + 完整 ToolTip；TabView 自带横向滚动和滚动按钮。
- Ctrl+Tab / Shift+Ctrl+Tab 循环切换；Ctrl+W 按既有脏页规则关闭；脏页 Ctrl+W 弹出原关闭确认，Esc 取消后页面/草稿保留。
- Ctrl+K/Enter/Esc、Ctrl+Tab、Ctrl+W 均通过 Win32 `SendInput` 注入真实键盘事件验证。
- 禁用 `CanReorderTabs`、`DragDrop.AllowDrop`、拖出启动事件，单窗口内无跨窗口拖出路径。

### UX-05 空态与诊断

- 启动保持 0 标签、0 真实插件；欢迎区同时提供真实「平台工作区」「宿主诊断」卡片与“业务插件 0 / 未实现”真实空态说明，不伪造业务首页。
- 欢迎区下半部为独立合成演示区，五个入口 + 演示边界卡片；点击均只打开本地预览。
- 状态栏只显示「就绪 / 已打开 N 个平台页面、标签 N、插件 0、业务标签 0、主实例、存储：未写入」。
- 诊断页改为分组事实：实例与进程、存储与隔离、插件加载、活动计数、最近事件流水；完整路径、PID、Mutex、实例 ID、事件仅在此页出现。
- 工作区页说明平台边界、下一步、快捷键和 0 插件状态，不承载业务。

## 3. 改动文件

新增：

- `src/HIS.Portal.Host/Shell/PortalShellStyles.axaml`
- `src/HIS.Portal.Host/Shell/DemoShellPreview.cs`
- `src/HIS.Portal.Host/Shell/ShellSearchIndex.cs`
- `src/HIS.Portal.Host/Shell/HostShellWindow.SelfTest.cs`
- `src/HIS.Portal.Host/Infrastructure/KeyboardInput.cs`
- `src/HIS.Portal.Host/Navigation/WorkspaceView.axaml` / `.axaml.cs`
- `src/HIS.Portal.Host/Navigation/DiagnosticsView.axaml` / `.axaml.cs`
- `tests/HIS.Portal.Tests.Unit/DemoShellPreviewTests.cs`
- `tests/HIS.Portal.Tests.Unit/HostShellViewModelTests.cs`
- `tests/HIS.Portal.Tests.Unit/xunit.runner.json`
- `docs/verification/s0-ux/`（14 张截图）
- 本文件 `docs/verification/S0-UX-EVIDENCE.md`

修改：

- `src/HIS.Portal.Host/App.axaml`
- `src/HIS.Portal.Host/Shell/HostShellWindow.axaml` / `.axaml.cs`
- `src/HIS.Portal.Host/Shell/HostShellViewModel.cs`
- `src/HIS.Portal.Host/Navigation/PlatformPages.cs`
- `src/HIS.Portal.Host/SelfTest/HostSelfTestRunner.cs`
- `tests/HIS.Portal.Tests.Unit/HIS.Portal.Tests.Unit.csproj`（xUnit 串行配置）

未修改：原型、M1 `src/HIS.Portal.App`、根配置、旧测试 `tests/HIS.Portal.Tests`、设计、实验、`third_party`、NestJS/旧系统；既有工作树改动保持。

## 4. 全解决方案与测试

命令（显式 .NET 10、离线、隔离输出）：

```powershell
$lab='F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37'
$dotnet="$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
$base=@("-p:ArtifactsPath=$lab\artifacts",'-p:UseArtifactsOutput=true','--disable-build-servers')
& $dotnet build HIS.Portal.slnx -c Debug --no-restore -m:1 @base
& $dotnet test  HIS.Portal.slnx -c Debug --no-build --no-restore @base
```

结果：

| 步骤 | 结果 |
| --- | --- |
| Host-in-solution build | exit 0；**0 warning / 0 error**；G1–G4 自动 PASS |
| Tests.Unit | **62/62 通过**（54 基线 + 8 新增） |
| 旧 `tests/HIS.Portal.Tests` | **23/23 通过**（未改） |
| 合计 | **85/85 通过** |
| 全量日志 | `F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\logs\s0-ux-final2-solution.log` |

新增测试覆盖：

- `DemoShellPreviewTests`：合成标记、唯一 key、搜索分组、真实 host-only `PageKey`、演示永不 `OpensBusinessPage`。
- `HostShellViewModelTests`：PageCount/面包屑/状态通知、空态欢迎面包屑、瞬时状态通知。

说明：`Tests.Unit` 使用 `xunit.runner.json` 串行执行测试集合。原因是在并行测试负载下，既有 Windows 命名 Mutex 放弃所有权测试存在 OS 时序抖动；串行后 62/62 稳定通过。产品 `SingleInstanceGuard` 未改动。

## 5. 真实 Windows smoke（发布产物）

入口：

```text
F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\independent-final\publish-81b867a0\host\HIS.Portal.Host.exe
```

命令：

```powershell
$exe='F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\independent-final\publish-81b867a0\host\HIS.Portal.Host.exe'
& $exe --no-plugins --store-root "$lab\smoke\final-ux\store" `
       --diagnostics-dir "$lab\smoke\final-ux\diag" `
       --self-test "$lab\smoke\final-ux\self-test.json"
```

首次结果：**exit 0；88 项检查；71 必需；必需失败 0；真实键盘 SendInput=true；store 哨兵不变。**
同 store 重启：**exit 0；88/71；必需失败 0；`StoreUnchanged=true`；哨兵 SHA-256 不变。**

| 关键断言 | 实测 |
| --- | --- |
| 真实窗口 1440×900 | visible=true；启动 0 标签 |
| 三尺寸截图矩阵 | 12 张必需截图 + 演示预览 + 长标签，共 14 张仓库证据 |
| 标签切换保持 view | `sameView=True; tabs=2` |
| 标签可访问/可关闭 | 实测 TabViewItem：`IsClosable` + `AutomationProperties.Name` |
| 禁止拖出 | `CanReorderTabs=false; AllowDrop=false; tear-out path absent` |
| 分组独立折叠 | 真实组、演示组分别收起，工作台组保持展开；恢复成功 |
| 收起图标可操作 | 60px 图标模式聚焦“宿主诊断”后真实 Enter 激活既有诊断标签 |
| Ctrl+K / Enter / Esc | 真实键盘；搜索打开、焦点进入、查询 `平台`（real=2/demo=6）、Esc 后焦点恢复 |
| Ctrl+Tab / Shift+Ctrl+Tab | 真实键盘；诊断 → 工作区循环正确 |
| Ctrl+W | 真实键盘关闭干净标签，活动标签切到诊断 |
| 演示搜索 Enter | 真实键盘；`real=0/demo=1`，打开 identity 本地预览，标签数不变，全为 host 页 |
| 演示 Esc | 真实键盘；关闭预览、焦点恢复、store 快照不变 |
| 脏页关闭 | 真实键盘 Ctrl+W 弹出确认；Esc 取消后页面仍在；置清洁后关闭成功 |
| 长标签 | 6 个中性 host probe；横向溢出=true；MaxWidth/省略号/完整 ToolTip=true；活动标签在视口内 |
| 100 次诊断开关 | 订阅数=0；100 个弱引用强制 GC 后存活=0；已释放视图忽略投递 Refresh |
| 第二实例 | 退出码 0；主实例激活计数增加；不写 host.json、不写 store |
| 正常启动 + WM_CLOSE | exit 0；约 3.26s；`host.json` 写出；`PluginLoadingImplemented=false` |

证据 JSON：

- 首次：`F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\smoke\final-ux\self-test.json`
- 重启：`F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\smoke\final-ux-restart\self-test.json`
- 正常关闭：`F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\smoke\final-normal-close\diag\host.json`

### 5.1 真实键盘与内部检查的边界

- **真实 UI 输入**：Ctrl+K、键入查询、Esc、Enter、Ctrl+Tab、Shift+Ctrl+Tab、Ctrl+W、脏页确认/取消，均通过 Win32 `SendInput` 在当前宿主前台窗口上执行；`RealKeyboardInputObserved=true`。
- **真实副作用检查**：发布 EXE 进程、第二实例、同 store 重启、`WM_CLOSE`、store 哨兵、100 次真实窗口诊断开关。
- **内部方法驱动**：截图矩阵中的搜索状态使用内部 `OpenSearchForSelfTest`/`SetSearchTextForSelfTest` 构造；长标题状态使用内部中性 host probe 页（`HostShellWindow.SelfTest.cs`）构造，未走正常导航/搜索。它们仅用于 UI 布局证据，不冒充键盘输入。
- **未实测**：关闭确认里的「保存」「放弃」按钮鼠标点击仍未实测；Esc 取消路径已实测。Visual Studio/Designer 未测。

## 6. 截图（实际运行窗口客户区）

截图目录：`docs/verification/s0-ux/`。全部由发布 EXE 所在真实运行窗口的 `RenderTargetBitmap` 客户区渲染，尺寸等于实际 `ClientSize`；不含业务数据、路径、PID、Mutex 或事件流水（诊断只出现在标签标题/未激活页，内容不进入截图）。

| 文件 | 尺寸 | 状态 |
| --- | --- | --- |
| `s0-ux/1440x900-01-empty.png` | 1440×900 | 空工作区 + 欢迎/合成演示 |
| `s0-ux/1440x900-02-dual-tabs.png` | 1440×900 | 工作区/诊断双标签，工作区活动 |
| `s0-ux/1440x900-03-nav-collapsed.png` | 1440×900 | 整栏 60px 图标模式 |
| `s0-ux/1440x900-04-search.png` | 1440×900 | 搜索 `平台`，真实/演示分组 |
| `s0-ux/1200x760-01-empty.png` | 1200×760 | 空工作区 |
| `s0-ux/1200x760-02-dual-tabs.png` | 1200×760 | 双标签 |
| `s0-ux/1200x760-03-nav-collapsed.png` | 1200×760 | 侧栏收起 |
| `s0-ux/1200x760-04-search.png` | 1200×760 | 搜索 |
| `s0-ux/1024x540-01-empty.png` | 1024×540 | 最窄尺寸空态；内容纵向滚动 |
| `s0-ux/1024x540-02-dual-tabs.png` | 1024×540 | 双标签无重叠 |
| `s0-ux/1024x540-03-nav-collapsed.png` | 1024×540 | 图标侧栏 |
| `s0-ux/1024x540-04-search.png` | 1024×540 | 620px 搜索层在 540px 高度内 |
| `s0-ux/1024x540-05-demo-preview.png` | 1024×540 | 合成通知预览，全部显著标记 |
| `s0-ux/1024x540-06-long-tabs.png` | 1024×540 | 6 个长标题 host probe + 横向滚动/省略号 |

尺寸由 `System.Drawing.Image` 实测为表中值。文件 SHA-256（完整性）：

```text
45CE7F8D20E602D7BA871B52C6D5B210ED4E958B9D45B63FE6E4E93B76BA3375  1024x540-01-empty.png
A54649486A7A71DDE71A9F3FA2F6F42FEB0C08DE9876B93F81DDCF7B8AAE7020  1024x540-02-dual-tabs.png
22F59B93D664543741623B0DE464A093EC80036AF3DDD8F39A150126D5C5B1FC  1024x540-03-nav-collapsed.png
F2C4D538E69A1B3CA55528F9FE358671CC6A42F45A2A4CBA9831FF8B31181D1B  1024x540-04-search.png
818BEC52993586150169E6D1EC97CA4C124737BB8DD73C174B1FF8DEF99AA1BA  1024x540-05-demo-preview.png
8B4F46FD9CB8A52AC9EF8A1554F7F98C3ADD4AB7647C99D4D091FAEAE5C73EAD  1024x540-06-long-tabs.png
A65DD7B41710F1176AF8BC2FE7EE7B460DE47BF559BBC169F3DFA95304315172  1200x760-01-empty.png
C2C7FFE4BDAEDB199B33A9D63741DDD86DADD3A945A7898DD8ACDBE0169FD047  1200x760-02-dual-tabs.png
B417DB9BE99A09E4C2466FADD536D7D64492166FCC29D8539280EC5E01414293  1200x760-03-nav-collapsed.png
11D8467DE4BACE846E865785B93754B609EE32D10ADE4191C311908D476A792A  1200x760-04-search.png
A29463425EA45B6B1C38CA55AE2459323E4A558A310477A63D1492224FFC4B2C  1440x900-01-empty.png
B665F666827376AB3DE5C5A5B13B8E2505CB8117F409DA0B008821881EFEFB42  1440x900-02-dual-tabs.png
FC9D766D3F1FE1D1FCA5F0D5D609B74C972F6807809C8A1D6F5C4A28739D9E33  1440x900-03-nav-collapsed.png
C15CC7E28E5CD1B4D9DAE8BD8CB676989E203F08C215D70B677C6A4E97F4E192  1440x900-04-search.png
```

![1440×900 空工作区](s0-ux/1440x900-01-empty.png)

![1024×540 搜索](s0-ux/1024x540-04-search.png)

![1024×540 合成演示预览](s0-ux/1024x540-05-demo-preview.png)

![1024×540 长标签](s0-ux/1024x540-06-long-tabs.png)

## 7. 门禁与独立入口

### 7.1 G1–G5 / DG-1（正向）

| 门禁 | 退出 | 实测 |
| --- | --- | --- |
| G1 项目依赖 | 0 | assetsFiles=13；无 App/plugins/tests/experiments |
| G2 程序集依赖 | 0 | scannedManaged=39；无业务程序集/命名空间 |
| G3 业务类型 | 0 | 无 `IVisitRepository`/`VisitRecord`/`PageKind`/业务模块 |
| G4 业务字符串 | 0 | scannedFiles=40；白名单 0；无 Oracle/`就诊` 等 |
| G5 发布包 | 0 | 56 项（53 文件 + 3 目录）；无 M1/tests/Gates |
| DG-1 任务图 | 0 | 43 个任务 ID；唯一/依赖存在/无后向边 |

日志/JSON：`F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\logs\s0-ux-final2-positive-gates.log`、`...\gates\*.json`。

### 7.2 代表负例

| 样本 | 退出 | 拒绝 token |
| --- | --- | --- |
| G1 forbidden-project-reference | 1 | `ForbiddenProjectReference` |
| G1 duplicate-assets | 1 | `DuplicateAssetsForProject` |
| G1 stale-project-path | 1 | `AssetsMissingForProject` |
| G1 transitive-forbidden-package | 1 | `ForbiddenTransitivePackage` |
| G1 gate-edge-non-host / bad-metadata | 1 | `GateReferenceOnlyFromHost` / `GateReferenceMetadataInvalid` |
| G2/G3 forbidden business type | 1 | `ForbiddenBusinessType` |
| G4 forbidden string | 1 | `ForbiddenBusinessString` |
| G5 forbidden publish | 1 | `ForbiddenPublish` |
| DG-1 duplicate task | 1 | `DuplicateTaskId` |
| Host build G4 enforcement | 1 | `ForbiddenBusinessString`，临时源文件已删除 |
| Host publish G5 enforcement | 1 | `ForbiddenPublish` |

样本目录：`...\gate-negative\20261110-105121-9339ee04`、`...\g1-assets-20261110-105134-6a732c06`、`...\build-enforcement-20261110-102938-e467fdcd`。`src/HIS.Portal.Host/__s0_gate_negative__.cs` 已确认不存在。

### 7.3 两个独立干净入口

| 入口 | 结果 |
| --- | --- |
| Host-only restore（build 根） | exit 0 |
| Host-only build（`--no-restore`） | exit 0；G1–G4 PASS；0 warning/0 error |
| Host-only RID restore（publish 根） | exit 0 |
| Host-only publish（`--no-restore`，Release win-x64，framework-dependent） | exit 0；G1–G5 PASS；56 项 |
| Gates 混入 Host 运行输出 | **0 文件** |
| Gates 混入发布目录 / deps | **0 / false** |
| 发布 EXE | 162,816 bytes；SHA-256 `DFB611508554EBCB89150D60414D5C37BFC2B53C66CBA8AB0740D86C22807B0A` |

根路径：

- build：`F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\independent-final\build-81b867a0`
- publish：`F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\independent-final\publish-81b867a0`
- 日志：`...\independent-final\independent-final-81b867a0.log`

## 8. 绝对入口与路径

```text
运行入口（framework-dependent win-x64）：
F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\independent-final\publish-81b867a0\host\HIS.Portal.Host.exe
SHA-256：
DFB611508554EBCB89150D60414D5C37BFC2B53C66CBA8AB0740D86C22807B0A

最终 smoke：
F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\smoke\final-ux\self-test.json
同 store 重启：
F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\smoke\final-ux-restart\self-test.json
正常关闭：
F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\smoke\final-normal-close\diag\host.json

仓库截图：
docs\verification\s0-ux\
全量测试日志：
F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\logs\s0-ux-final2-solution.log
正向门禁日志：
F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\logs\s0-ux-final2-positive-gates.log
负向门禁：
F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\logs\s0-ux-final2-gates-negative.log
F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\logs\s0-ux-final2-g1-negative.log
F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\logs\ux-build-enforcement-2.log
```

运行示例：

```powershell
& 'F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\independent-final\publish-81b867a0\host\HIS.Portal.Host.exe' `
  --no-plugins `
  --store-root 'F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\run\store' `
  --diagnostics-dir 'F:\HIS.Portal-S0-UX-Lab\20261110-092842-dff00c37\run\diag'
```

## 9. 已知限制

- 截图是真实运行窗口的 **RenderTargetBitmap 客户区**（尺寸等于 `ClientSize`），不是 OS 合成层/PrintWindow 截图；不含标题栏。
- 关闭确认的「保存」「放弃」按钮鼠标点击未实测；真实键盘 Esc 取消路径和协调器单元测试已覆盖。
- 未验证 Visual Studio/Designer、RDP/不同权限会话、125%/多显示器、断电、生产 PKI/撤销/离线策略。
- 长标题截图使用内部中性 host probe 页（仅自测，正常导航/搜索不可达），不是插件页。
- S1/S2、真实插件加载、包验证、状态存储、会话/权限、更新/回滚、Launcher 未在本轮实现。
- 未执行 Git 暂存/提交/推送，未部署到生产环境。
