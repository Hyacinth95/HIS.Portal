# S0 复审 R2 执行摘要（仓库可读）

日期：2026-11-10
台账：`docs/verification/s0-review-r2.md`（CHANGES REQUIRED，剩余 R-GATES 前置依赖）
状态：**R2 两项定点修复与独立入口复测完成**；不自行宣布 FG-1 通过，等待独立复审。

## 1. 修复内容

### A. Gates 进入 Host restore graph，且不进入运行产物

- `HIS.Portal.Host.csproj` 增加一条 **build-only** `ProjectReference` 到 `tools/HIS.Portal.Gates`，元数据严格为：
  `ReferenceOutputAssembly=false`、`Private=false`、`PrivateAssets=all`、`ExcludeAssets=all`。
- 只 restore Host 时，Gates 随之还原并构建；Host build/publish 的 `--no-restore` 不再依赖预 restore。
- G1 只允许这一条精确路径 + 上述元数据；非 Host 引用、错误路径、缺失/错误元数据均拒绝。
- G2/G5 新增 `HIS.Portal.Gates` 禁止项；Host output/deps/publish 中没有 Gates 组件。
- 去掉构建目标/脚本对 `DOTNET_HOST_PATH` 和脚本内二次 `dotnet build Gates` 的依赖；不再有独立进程构建 Gates 的竞态/重复路径。
- 保留 G1–G5 失败关闭；普通 `dotnet build/publish src/HIS.Portal.Host` 仍是强制入口，DesignTimeBuild 跳过。未实测 Visual Studio，实测 .NET 10 CLI。

### B. 草稿/关闭竞态

- `HostExitCoordinator` 在**每一次** `DiscardAsync` 前重新检查该页是否在等待期间被编辑；若变化则中止，不调用该页 Discard、不 ReleaseAll。此前已经完成的显式 Discard 不回滚、不伪装成可撤销。
- `HostTabManager.TryBeginExit` 在同一把内部 gate 下原子判断：`IsExitInProgress` 或已有 `_closing` 单页关闭时返回 false；不会与单页关闭同时提示/保存/释放同一页。
- 新增回归：
  - A 的 `DiscardAsync` 挂起时 B 编辑，恢复后中止且 B 草稿保留。
  - 单页关闭 prompt 挂起时 BeginExit 被拒；取消后退出入口恢复。
  - 两个并发 BeginExit 只有一个成功。
- Tests.Unit 由 50 增至 **54**。

## 2. 独立干净目录实测（未预 restore solution/gate）

### 2.1 仅 Host restore → Host build

目录：`D:\HIS.Portal-S0-Lab\r2\independent-build-cf5f230c`

```powershell
$dotnet = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Microsoft/dotnet/dotnet.exe'
$dotnet restore src/HIS.Portal.Host/HIS.Portal.Host.csproj --configfile NuGet.offline.config --packages D:\HIS.Portal-S0-Lab\packages -p:ArtifactsPath=<dir>\artifacts --disable-parallel --no-http-cache
$dotnet build   src/HIS.Portal.Host/HIS.Portal.Host.csproj -c Debug --no-restore -m:1 --disable-build-servers -p:ArtifactsPath=<dir>\artifacts
```

| 步骤 | 退出 | 结果 |
| --- | --- | --- |
| Host restore | 0 | Gates 出现在 Host restore graph（日志含 Gates 还原） |
| Host build `--no-restore` | 0 | G1/G2/G3/G4 PASS；Host 编译成功 |
| 负例：临时源含 `Oracle`，同目录 build | 1 | `ForbiddenBusinessString`，MSBuild 失败 |
| 移除负例后 clean build | 0 | G1–G4 PASS |
| 成功 output 的 Gates 文件 / deps 条目 | - | **0 / 0** |

### 2.2 仅 Host RID restore → Host publish

目录：`D:\HIS.Portal-S0-Lab\r2\independent-publish-44353379`

```powershell
$dotnet restore src/HIS.Portal.Host/HIS.Portal.Host.csproj -r win-x64 --configfile NuGet.offline.config --packages D:\HIS.Portal-S0-Lab\packages -p:ArtifactsPath=<dir>\artifacts --disable-parallel --no-http-cache
$dotnet publish src/HIS.Portal.Host/HIS.Portal.Host.csproj -c Release -r win-x64 --self-contained false --no-restore -m:1 --disable-build-servers -p:ArtifactsPath=<dir>\artifacts -o <dir>\publish
```

| 步骤 | 退出 | 结果 |
| --- | --- | --- |
| Host RID restore | 0 | Gates 在 restore graph |
| Host publish `--no-restore` | 0 | G1–G5 PASS；56 个文件 |
| 负例：预置 `HIS.Portal.App.dll` 后 publish | 1 | `ForbiddenPublish`，MSBuild 失败 |
| 成功 publish 的 Gates 文件 / deps 条目 | - | **0 / 0** |

### 2.3 解决方案并行与全量测试

- `dotnet build HIS.Portal.slnx -c Debug --no-restore`（默认并行）：exit 0，G1–G4 PASS，Gates 构建行 **1** 次（无重复）。
- `dotnet test HIS.Portal.slnx ...`：exit 0，**Tests.Unit 54/54 + 旧 Tests 23/23 = 77/77**。

## 3. 最终产物 smoke

使用独立 publish：`D:\HIS.Portal-S0-Lab\r2\independent-publish-44353379\publish\HIS.Portal.Host.exe`

| 项目 | 退出 | 结果 |
| --- | --- | --- |
| 自测 `r2\smoke\final` | 0 | 26 项检查，必需失败 0；哨兵 1→1；focus=true |
| 同 store 重启 `r2\smoke\restart` | 0 | 26 项检查，必需失败 0；storeEntries=1 |
| 正常启动 + `WM_CLOSE` | 0 | 0.36s |

100 次诊断开关：`subscribers=0`，`weakViewCount=100; aliveAfterForcedGc=0`，已投递 Refresh 被忽略（3→3）。

## 4. 门禁

- 正向 G1–G5、DG-1：全 exit 0；DG-1 43 ID；G2 扫描 39 托管、合法 native 3。
- G1 精确 assets 负例：禁止引用、重复 assets、stale path、传递 Oracle、非 Host Gates 边、错误 Gates 元数据，全部 exit 1。
- G2/G3 空目录、损坏 PE、锁定 DLL、缺生产程序集：exit 1。
- 原 G2/G3/G4/G5/DG-1 负例：exit 1。
- 实例：diagnostics/store junction、diagnostics-in-store、空/非法路径 exit 2；混合大小写双进程 secondary/primary 均 0。

## 5. 证据路径

- 独立 build：`D:\HIS.Portal-S0-Lab\r2\independent-build-cf5f230c\`（`restore.log`、`build-success.log`、`build-negative.log`、`build-clean.log`）
- 独立 publish：`D:\HIS.Portal-S0-Lab\r2\independent-publish-44353379\`（`restore.log`、`publish-success.log`、`publish-negative.log`）
- 最终测试：`D:\HIS.Portal-S0-Lab\logs\r2-final-tests.log`
- 正向门禁：`D:\HIS.Portal-S0-Lab\logs\r2-positive-gates.log`
- 负向门禁：`D:\HIS.Portal-S0-Lab\logs\r2-g1-assets-final.log`、`r2-metadata-final.log`、`r2-instance-final.log`、`r2-gates-negative.log`
- 自测：`D:\HIS.Portal-S0-Lab\r2\smoke\final\self-test.json`、`restart\self-test.json`
- 仓库截图：`docs/verification/s0-r2/empty-workspace.png`、`docs/verification/s0-r2/platform-pages.png`
- 构建入口负例：`D:\HIS.Portal-S0-Lab\r2\independent-build-cf5f230c\build-negative.log`
- 发布入口负例：`D:\HIS.Portal-S0-Lab\r2\independent-publish-44353379\publish-negative.log`

## 6. 限制

- 未实测 Visual Studio/Designer；实测 .NET 10 CLI。`DesignTimeBuild=true` 跳过门禁。
- 真实脏页退出确认按钮仍未实际点击，由 `HostExitCoordinator` 单元测试覆盖；干净关窗实测。
- 未验证 RDP/不同权限会话、125%/多显示器、断电、生产 PKI/离线策略、真实业务。
- 未执行 Git 暂存/提交/推送，未接触生产。
