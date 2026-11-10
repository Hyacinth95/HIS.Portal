# S0-UX R1 定点修订证据

日期：2026-11-10（Asia/Shanghai）
结论：**本机执行 PASS，提交 ChatGPT R2 判定。**
范围：仅 S0-UX 的 R1 修复；原 FG-1 架构结论不变。S1/S2、真实插件加载、包验证、状态写入、更新/回滚、生产连接不在本轮。
隔离根：`F:\HIS.Portal-S0-UX-Lab\20261110-112618-r1-d8814976`（新唯一子目录；旧 lab 与初版证据未清理、未修改）。

## 1. R1 修复结果

### 1.1 预览与覆盖层真正模态（P1）

- `DemoOverlay` 打开时禁用背景导航、标签、页面、搜索框、快捷入口、通知/身份按钮和欢迎区；指针只落到覆盖层。
- `Tab`/`Shift+Tab` 在弹窗内部循环，背景控件不可获得焦点。
- 弹窗打开期间 `Ctrl+K`、`Ctrl+W`、`Ctrl+Tab`、`Shift+Ctrl+Tab` 均被模态边界消费；真实测试中活动页仍为 `host/diagnostics/default`，标签数仍为 1，搜索未打开。
- `Esc` 和“关闭预览”按钮均正确退栈；关闭后恢复原焦点。
- 焦点恢复不再因调用 `Focus()` 就报成功：`RestoreFocus` 同时检查 `IsEffectivelyVisible`、`IsEffectivelyEnabled`、仍挂载 TopLevel，并核对 `FocusManager`/`IsFocused`；无效目标按 `BusinessTabs → 工作区入口 → 搜索框` 回退。
- 同样的边界补到脏页关闭确认：Tab/Shift+Tab 只在对话框内循环；Ctrl 快捷键不会关闭/切换背景页；Esc 取消后焦点和背景恢复。
- 搜索覆盖层也补了 `Ctrl+Tab`/`Ctrl+W` 背景隔离，并保留 `Esc`、结果 Enter 和焦点恢复。

实机键盘证据（Win32 `SendInput`，`RealKeyboardInputObserved=true`）：

```text
demo-modal-background-inert-and-focus-trapped  PASS  inert=True; focusInside=True; focused=DemoCloseButton
demo-modal-tab-and-shift-tab-cycle-inside      PASS  cycleInside=True; focused=DemoFooterCloseButton
demo-modal-blocks-background-shortcuts         PASS  active=host/diagnostics/default; tabs=1; search=False; inert=True
real-keyboard-demo-escape-restores-focus       PASS  focusRestored=True; interactive=True; focused=NavDiagnostics
demo-modal-close-button-has-focus              PASS  focused=DemoCloseButton
real-keyboard-close-button-restores-focus      PASS  focusRestored=True; interactive=True
dirty-dialog-focus-trapped                     PASS  focused=DialogSaveButton
dirty-dialog-tab-and-shift-tab-cycle-inside    PASS  focused=DialogCancelButton
dirty-dialog-blocks-background-shortcuts       PASS  active=host/probe-dirty/default; tabs=1; search=False; inert=True
dirty-dialog-cancel-restores-focus-and-background PASS focusRestored=True; interactive=True
```

### 1.2 用户文案与主工作区（P1）

- 普通工作区/欢迎区/面包屑/状态栏/搜索结果移除 `host/workspace`、`host/diagnostics`、PageKey、Mutex、store/路径、技术阶段、生命周期解释。
- 主层级改为：真实平台入口 → 下一步 → 暂无业务插件 → 合成能力预览；合成区保持琥珀色且明显退后。
- 删除重复解释、重复状态与“真实平台页可用”等冗余标识；状态栏只保留 `就绪 | 标签 N | 本机 · 暂无业务插件`。
- 顶部红色未读 `3` 删除，改为中性「通知 / 示例 · 待开发」；快捷入口同样显示「示例 · 待开发」。
- 工作区仅保留：开始使用、标签与切换、运行诊断、暂无业务插件；诊断页仍保留完整路径、PID、Mutex、事件等技术细节。
- 欢迎区仍是完整产品页，不是空白页；真实入口卡片在合成预览之前。

### 1.3 搜索相关性（P2）

- `DemoShellPreview.Match` 只匹配导航标题、弹窗标题和专属同义词；不再匹配长说明、事实卡、卡片正文或“平台/示例/演示”等通用词。
- 真实页优先：`平台` → 2 个真实页面、0 个演示；`通知` → 0 个真实页、1 个 `notifications` 演示；`无结果` → 0/0。
- 搜索分组标题改为「可用页面」和「待开发 · 合成演示」，真实结果副标题不再显示 Host 路由。

实机/单测结果：

```text
search-state-1440x900 / 1200x760 / 1024x540  PASS  real=2; demo=0
real-keyboard-relevance-platform-real-only   PASS  query='平台'; real=2; demo=0
demo-search-notification-targeted            PASS  query='通知'; real=0; demo=1
real-keyboard-search-no-results              PASS  query='无结果'; real=0; demo=0
search-popup-blocks-background-shortcuts     PASS  active unchanged; tabs unchanged
```

## 2. 改动文件

- `src/HIS.Portal.Host/Shell/HostShellWindow.axaml(.cs)`：模态边界、焦点循环/恢复、背景失活、状态栏/面包屑/欢迎区/搜索/弹窗文案。
- `src/HIS.Portal.Host/Shell/HostShellViewModel.cs`：普通状态简化，去掉路径/技术标识。
- `src/HIS.Portal.Host/Shell/DemoShellPreview.cs`：专属搜索词、精简合成说明、去通用命中。
- `src/HIS.Portal.Host/Shell/ShellSearchIndex.cs`：真实页搜索副标题去 Host 路由。
- `src/HIS.Portal.Host/Shell/HostShellWindow.SelfTest.cs`：真实模态/焦点/背景断言辅助。
- `src/HIS.Portal.Host/SelfTest/HostSelfTestRunner.cs`：键盘模态、Tab 循环、快捷键隔离、无结果、通知演示、关闭按钮、脏页弹窗测试与 R1 截图。
- `src/HIS.Portal.Host/Navigation/WorkspaceView.axaml`：面向用户的工作区重写。
- `tests/HIS.Portal.Tests.Unit/DemoShellPreviewTests.cs`、`HostShellViewModelTests.cs`：搜索相关性、无结果、文案/状态断言。
- 新增 `docs/verification/s0-ux-r1/` 与本文；初版 `docs/verification/s0-ux/`、`S0-UX-EVIDENCE.md` 未改。

## 3. 测试与 Windows smoke

命令使用：

```text
C:\Users\Hyacinth\AppData\Local\Microsoft\dotnet\dotnet.exe
NuGet.offline.config
F:\nuget\.nuget\packages
```

| 项目 | 实测 |
| --- | --- |
| 全解决方案 build | exit 0；0 warning / 0 error；G1–G4 PASS |
| Tests.Unit | **64/64** |
| 旧测试 | **23/23**（未改） |
| 合计 | **87/87** |
| 发布 EXE smoke | **100 checks / 83 required / 0 failure** |
| 真实键盘 | `RealKeyboardInputObserved=true` |
| store 哨兵 | 首次与同 store 重启均不变 |
| 同 store 重启 | exit 0；100/83；0 failure；`StoreUnchanged=true` |
| 正常 WM_CLOSE | exit 0；约 2.48s；`host.json`；`PluginLoadingImplemented=false` |

日志：

```text
F:\HIS.Portal-S0-UX-Lab\20261110-112618-r1-d8814976\logs\r1-final-solution.log
F:\HIS.Portal-S0-UX-Lab\20261110-112618-r1-d8814976\smoke\r1-final\self-test.json
F:\HIS.Portal-S0-UX-Lab\20261110-112618-r1-d8814976\smoke\r1-final-restart\self-test.json
F:\HIS.Portal-S0-UX-Lab\20261110-112618-r1-d8814976\smoke\r1-normal-close\diag\host.json
```

## 4. 门禁与两入口构建

| 项目 | 结果 |
| --- | --- |
| G1 / G2 / G3 / G4 / G5 / DG-1 | 全部 exit 0 |
| G1 六类负例 | 全部拒绝 |
| G2/G3 业务类型负例 | 拒绝 `ForbiddenBusinessType` |
| G4 业务字符串负例 | 拒绝 `ForbiddenBusinessString` |
| G5 发布包负例 | 拒绝 `ForbiddenPublish` |
| DG-1 重复任务负例 | 拒绝 `DuplicateTaskId` |
| Host-only restore/build | exit 0；G1–G4 PASS；0 warning/0 error |
| Host-only RID restore/publish | exit 0；G1–G5 PASS；发布 56 项 |
| Gates 混入 Host 输出 / 发布 / deps | 0 / 0 / false |
| 发布形态 | framework-dependent win-x64 |

```text
build:   F:\HIS.Portal-S0-UX-Lab\20261110-112618-r1-d8814976\independent\build-85626f0e
publish: F:\HIS.Portal-S0-UX-Lab\20261110-112618-r1-d8814976\independent\publish-85626f0e
logs:    ...\independent\independent-85626f0e.log
positive:...\logs\r1-final-positive-gates.log
negative:...\logs\r1-gates-negative.log
G1 neg:  ...\logs\r1-g1-negative.log
samples: ...\gate-negative\20261110-113730-6b9a3481
         ...\g1-assets-20261110-113745-09e0e4b8
```

## 5. 截图

仓库目录：`docs/verification/s0-ux-r1/`，共 14 张，均为发布 EXE 的真实运行窗口客户区（`RenderTargetBitmap`，尺寸=ClientSize），只含空工作区或合成内容。

| 文件 | 尺寸 | 状态 |
| --- | --- | --- |
| `1440x900-01-empty.png` | 1440×900 | 空工作区，真实入口先、合成区后 |
| `1440x900-02-dual-tabs.png` | 1440×900 | 双标签、工作区活动 |
| `1440x900-03-nav-collapsed.png` | 1440×900 | 60px 图标侧栏 |
| `1440x900-04-search.png` | 1440×900 | 搜索“平台”，仅真实页面 |
| `1200x760-01-empty.png` | 1200×760 | 空工作区 |
| `1200x760-02-dual-tabs.png` | 1200×760 | 双标签 |
| `1200x760-03-nav-collapsed.png` | 1200×760 | 侧栏收起 |
| `1200x760-04-search.png` | 1200×760 | 搜索 |
| `1024x540-01-empty.png` | 1024×540 | 窄窗空态，纵向滚动 |
| `1024x540-02-dual-tabs.png` | 1024×540 | 窄窗双标签 |
| `1024x540-03-nav-collapsed.png` | 1024×540 | 窄窗图标侧栏 |
| `1024x540-04-search.png` | 1024×540 | 窄窗搜索 |
| `1024x540-05-demo-preview.png` | 1024×540 | 模态合成预览，背景失活 |
| `1024x540-06-long-tabs.png` | 1024×540 | 长标签、横向溢出、活动标签可见 |

![1440×900 空工作区](s0-ux-r1/1440x900-01-empty.png)

![1024×540 搜索](s0-ux-r1/1024x540-04-search.png)

![1024×540 模态合成预览](s0-ux-r1/1024x540-05-demo-preview.png)

![1024×540 长标签](s0-ux-r1/1024x540-06-long-tabs.png)

## 6. 运行入口

```text
F:\HIS.Portal-S0-UX-Lab\20261110-112618-r1-d8814976\independent\publish-85626f0e\host\HIS.Portal.Host.exe
```

- apphost SHA-256：`DFB611508554EBCB89150D60414D5C37BFC2B53C66CBA8AB0740D86C22807B0A`
- `HIS.Portal.Host.dll` SHA-256：`33F3610D4DC15F4B1CBB0F4243BA59AC29BC8BF1CBEB035420E4F7AB6D07F84F`
- 默认 `--no-plugins` 运行；store 使用空目录；诊断目录独立。

## 7. 限制

- 截图是真实运行窗口客户区的 `RenderTargetBitmap`，不含标题栏；不是 OS 合成层截图。
- 关闭确认的「保存」「放弃」按钮鼠标点击仍未实测；Esc 取消、Tab 焦点循环、快捷键隔离和取消后焦点恢复已实测。
- 长标签截图使用内部中性 host probe 页，仅自测可达，不是业务插件页。
- 未验证 Visual Studio/Designer、RDP、125%/多显示器、生产 PKI/离线策略。
- 未执行 Git add/commit/stash/push 或部署。
