# S0 复审 R1 修复摘要（仓库可读）

日期：2026-11-10
台账：`docs/verification/s0-review-r1.md`（ChatGPT CHANGES REQUIRED）
状态：**R1 两项阻塞缺陷与本地五项复核问题已定点修复并复测**；是否通过 FG-1 仍由后续独立 review 判定，本文件不是执行结果之外的结论。

## 1. 本轮改动（仅 S0）

- B-S0-01：`DiagnosticsView` 实现 `IDisposable`，挂载失败/释放时显式退订；`Refresh` 与事件回调在已释放后不刷新；`HostDiagnostics` 暴露订阅者计数；自测 100 次开关诊断页验证订阅数归零、100 个弱引用在强制 GC 与 UI 队列排空后全部可回收，并验证已投递 `Refresh` 回调被忽略。
- B-S0-02：`MetadataGate` 只跳过 **PEReader 验证通过的纯 native DLL**；空目录、损坏 PE、不可读/锁定 DLL、CLR metadata 读取失败、缺少 8 个预期生产程序集均拒绝并返回非零；合法 native 保留。
- R-INSTANCE：路径比较大小写归一化；拒绝 device path、junction/reparse；secondary **完全不写文件**（不写 store、不写 diagnostics、不写第二实例 JSON），证据改为退出码 + 主实例激活计数 + store 哨兵；CLI 空/非法路径返回 2；Mutex/Event 构造失败清理进程内占位与已获句柄。
- R-TABS：`TryCloseAsync` 在真正提交关闭时重新读取当前活动页/索引，跳过正在关闭的候选；新增异步屏障回归。`HostExitCoordinator` 为退出加 tab gate，脏的不可关闭页也提示，Save 声称成功仍脏、等待期间切换/新编辑/新开页均中止且不 ReleaseAll；取消后恢复入口。
- R-GATES：G1 以 `restore.projectPath` 绑定本次构建的精确 assets，拒绝重复、同名覆盖、过期路径、不完整及传递禁止包；取消 `--skip-assets` 绕过。Host 专用 `Directory.Build.targets` 让普通 Host build 自动跑 G1–G4、Host publish 自动跑 G5，失败即非零；已用临时负例验证 build/publish 入口。

## 2. 复测结果（实际退出码）

| 命令 | 退出 | 结果 |
| --- | --- | --- |
| `dotnet build HIS.Portal.slnx -c Debug --no-restore -p:ArtifactsPath=D:\HIS.Portal-S0-Lab\artifacts` | 0 | Host build 自动 G1/G2/G3/G4 PASS |
| `dotnet test HIS.Portal.slnx -c Debug --no-build --no-restore` | 0 | **Tests.Unit 50/50 + 旧 Tests 23/23 = 73/73** |
| `dotnet publish src/HIS.Portal.Host -c Release -r win-x64 --self-contained false --no-restore -o D:\HIS.Portal-S0-Lab\review-r1\publish\host` | 0 | 56 文件；自动 G1–G5 PASS |
| 真实自测 `review-r1\smoke\final6` | 0 | 26 项检查，必需失败 0；store 哨兵 entries 1→1；focus=true |
| 同 store 重启 `review-r1\smoke\final7` | 0 | 26 项检查，必需失败 0；storeEntries=1 |
| 正常启动 + `WM_CLOSE` `review-r1\smoke\normal-close-final2` | 0 | 0.30s 退出 |

自测关键指标：

- `diagnostics-subscribers-zero-after-100-cycles`：subscribers=0。
- `disposed-diagnostics-view-ignores-refresh`：disposed=True，RefreshCount 3→3（已投递回调被忽略）。
- `diagnostics-views-collectable`：weakViewCount=100，aliveAfterForcedGc=0，pageHostChildren=0。
- `second-instance-exits-cleanly`：exit=0；`second-instance-activation-handled`：activationCount=1。
- `second-instance-case-variant-exits-cleanly`：exit=0；大小写变体 activationCount=2。
- `second-instance-does-not-bootstrap-primary`：主实例退出前无第二个 host.json；secondary 不产生任何文件。
- `secondary-instance-does-not-write-store`：store 哨兵前后均为 1 项。
- `all-pages-closed-after-100-cycles`：tabs=0、views=0。

## 3. 门禁负例（实际 exit 非零）

| 门禁 | 负例 | 退出 | 拒绝码 |
| --- | --- | --- | --- |
| G1 | 禁止项目引用 + 匹配 assets | 1 | `ForbiddenProjectReference` |
| G1 | 同 projectPath 重复 assets | 1 | `DuplicateAssetsForProject` |
| G1 | 同名 stale projectPath | 1 | `AssetsMissingForProject` |
| G1 | 传递 `Oracle.ManagedDataAccess` | 1 | `ForbiddenTransitivePackage` |
| G2/G3 | 空目录 | 1 | `NoAssemblies` |
| G2/G3 | 损坏 PE | 1 | `CorruptPeImage` |
| G2 | 锁定 DLL | 1 | `UnreadableAssembly` |
| G2 | 只有 legal native，无预期程序集 | 1 | `ExpectedProductionAssemblyMissing` |
| G2/G3/G4/G5/DG-1 | 原负例脚本 | 1 | `ForbiddenBusinessType` / `ForbiddenBusinessString` / `ForbiddenPublish` / `DuplicateTaskId` |

正向门禁：G1–G5、DG-1 全 exit 0；G2 扫描 39 个托管程序集、合法 native 跳过 3、不可读 0；DG-1 从设计 §5.2 读取 43 个 ID。

构建/发布入口负例（Host 专用目标，非手工选项）：

| 入口 | 负例 | 退出 | 拒绝码 |
| --- | --- | --- | --- |
| `dotnet build src/HIS.Portal.Host` | 临时源文件含 `Oracle` | 1 | `ForbiddenBusinessString` |
| `dotnet publish src/HIS.Portal.Host` | publish 目录预置 `HIS.Portal.App.dll` | 1 | `ForbiddenPublish` |

## 4. 单实例/路径负例（实际 exit）

| 用例 | 退出 | 断言 |
| --- | --- | --- |
| diagnostics 经 junction 实际指向 store | 2 | store 前后均 0 项 |
| store 根为 junction | 2 | 拒绝 |
| diagnostics 纯词法在 store 内 | 2 | 拒绝 |
| 空 `--store-root` | 2 | 拒绝且不崩溃 |
| 非法路径字符 | 2 | 拒绝且不崩溃 |
| 混合大小写真实双进程 | secondary 0；primary WM_CLOSE 0 | 同一 store 仅哨兵 1 项 |

## 5. 证据位置

仓库内：

- `docs/verification/S0-EVIDENCE.md`（初轮证据 + 本 R1 追加段）
- `docs/verification/s0-r1/empty-workspace.png`
- `docs/verification/s0-r1/platform-pages.png`

工作站隔离根（原始全日志，非仓库）：

- 自测：`D:\HIS.Portal-S0-Lab\review-r1\smoke\final6\self-test.json`、`final7\self-test.json`
- gate 日志：`D:\HIS.Portal-S0-Lab\logs\review-*.log`
- 发布：`D:\HIS.Portal-S0-Lab\review-r1\publish\host\HIS.Portal.Host.exe`
- 构建/发布入口负例：`D:\HIS.Portal-S0-Lab\logs\review-build-enforcement-final.log`
- G1/元数据/实例负例样本：`D:\HIS.Portal-S0-Lab\g1-assets-*`、`metadata-negative-*`、`instance-isolation-*`

## 6. 限制

- 未执行真实脏页退出确认按钮点击；由 `HostExitCoordinator` 单元测试 + 真实干净关窗覆盖，R1 复审仍按“未实测”记录。
- 未验证 RDP/不同权限会话、125%/多显示器、断电、生产 PKI/撤销/离线策略、真实业务。
- G2/G3 只读元数据，不执行程序集；G5 只检查发布的文件/deps 名称。
- 构建门禁是 Host 专用 MSBuild target；依赖 `pwsh` 与已还原的 Gates 项目。DesignTimeBuild 跳过，普通 `dotnet build/publish` 默认执行。
- 未执行 Git add/commit/push，未接触生产。
