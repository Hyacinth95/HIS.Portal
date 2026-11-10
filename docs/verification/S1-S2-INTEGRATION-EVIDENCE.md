# S1/S2 唯一集成与统一工程验收｜执行证据

- 日期：2026-11-10（Asia/Shanghai）
- 基线 HEAD：`13631aa37182ab5c1646d263ddfdf0ee111bf8eb`
- 工作区：`F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal`
- 环境：Windows 10.0.22621 / x64；用户级 .NET SDK **10.0.403**（`%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`）；Runtime 10.0.14
- 唯一验收运行目录：`F:\HIS.Portal-S1-S2-Lab\integration-20261110-185605-8f6da8`
- 结论：**全解决方案 restore/build/test、S1 45 向量、S2 子进程崩溃矩阵、Host 发布后 100/83 自测、G1–G5/DG-1 与全部负向门禁均 PASS，命令退出码 0。**
- 状态边界：这是 **S1/S2 统一工程验收**。**不是** FG-3/FG-4 格式冻结，**不是** D10 站点政策批准，**不是** RG-4/FG-7 生产发布。没有实现 S3/S5。

---

## 1. 结论摘要

| 项目 | 结果 | 退出码 |
| --- | --- | --- |
| 全解决方案 restore（16 个解决方案工程 + 1 个 third_party 传递工程，共 17 个） | 17/17 还原 | 0 |
| 全解决方案 build（x64，Debug，`StateTestHooks=true`） | 0 warning / 0 error；Host 构建入口 G1–G4 PASS | 0 |
| 全解决方案 test（4 个测试程序集） | **315 / 315 通过**（S0 87 + S1 144 + S2 84） | 0 |
| S1 验签向量 | **45 / 45**，含必需九类 | 0 |
| S2 真实 NTFS 子进程矩阵 | 84/84；75 个 store；9 个握手文件；**6 个提交点**；真实 `Process.Kill` 与跨进程竞争 | 0 |
| 独立 Win x64 Host publish + `--no-plugins --self-test` | **100 checks / 83 required / 0 failure**；15 张截图；store 未变；真实键盘输入 | 0 |
| 生产 State 构建（无测试钩子）隔离 | 生产/发布 DLL 无 `ICommitStepObserver`；测试构建有（阳性对照） | 0 |
| G1–G5 / DG-1 正向门禁 | 全部 PASS | 0 |
| 门禁负向用例（主套件 + G1 assets + metadata + build enforcement） | 19 个负例全部按预期拒绝 | 0 |
| S0 代码与已知占位 | 无 diff、无 status 变更；87 测试与 83 必需检查复验通过 | — |

S0/S1/S2 测试集合没有丢失：**S0 87 = Tests.Unit 64 + Tests 23；S1 = Tests.Packaging 144；S2 = Tests.State 84**。

---

## 2. 最小集成改动清单

本轮**只做了两处**必要集成改动，另新增本证据文件：

1. **`HIS.Portal.slnx`（+12 行）**：把四个工程以 `x64` 加入解决方案：
   - `/tests/`：`tests/HIS.Portal.Tests.Packaging/HIS.Portal.Tests.Packaging.csproj`
   - `/tests/`：`tests/HIS.Portal.Tests.State/HIS.Portal.Tests.State.csproj`
   - `/tests/`：`tests/HIS.Portal.TestDriver/HIS.Portal.TestDriver.csproj`
   - `/tools/`：`tools/HIS.Portal.PackageTool/HIS.Portal.PackageTool.csproj`
2. **`tests/HIS.Portal.Tests.State/TestInfrastructure.cs`（仅测试基础设施）**：修复全解决方案 `dotnet test` 下的 **crash driver 定位**问题（详见 §9）。只改 `TestDriverClient.ResolveDriver()`，不改 State、不改生产工程、不改测试断言。
3. **新增** `docs/verification/S1-S2-INTEGRATION-EVIDENCE.md`（本文件）。

**未修改**（已用 `git status`/`git diff` 核对为空）：

- `src/HIS.Portal.SDK.Packaging/**`（公共身份契约，`PackageIdentity` 原样）
- `src/HIS.Portal.Host/**`、`src/HIS.Portal.App/**`、`third_party/**`
- `tools/gates/**`、`tools/HIS.Portal.Gates/**`
- `HIS.Portal.slnx` 之外的解决方案/构建配置：`Directory.Build.props`、`NuGet.config`、`NuGet.offline.config`
- `docs/architecture/portal-platform-implementation-design.md`
- S1 提案 01–05 **未被采纳**；`SDK.Packaging` 契约、Host、S0-UX、冻结/生产政策均未变更。

未执行 `git add/commit/push/stash/reset`、未清理、未切分支、未修改只读缓存 `F:\nuget\.nuget\packages`、未新建 GitHub issue。

---

## 3. 隔离环境与 NuGet

- **唯一运行目录**：`F:\HIS.Portal-S1-S2-Lab\integration-20261110-185605-8f6da8`（脚本拒绝复用已存在目录）。
- **统一 ArtifactsPath**：`<run>\artifacts` 用于全解决方案 restore/build/test、S1 向量与门禁；
  `artifacts-prod` 仅用于 Host RID restore/publish；`prod-state\artifacts` 仅用于生产 State 构建；`enforce\artifacts` 仅用于 build/publish 入口负例。三者分开是为了避免“带测试钩子的 State”覆盖生产产物（§10）。
- **独立缓存**：`<run>\nuget\packages`；`F:\nuget\.nuget\packages` 只作只读 fallback。
- **NuGet 源**：沿用仓库官方源 `https://api.nuget.org/v3/index.json`（与 `NuGet.config` 一致），运行目录内自建 `NuGet.config`；未新增包源。
- **SDK/平台**：用户级 .NET 10.0.403；`-p:Platform=x64`；未使用 PATH 中的其他 .NET。
- 所有日志、TRX、向量 JSON、store、截图、发布产物都在 `<run>` 内；仓库内无新增构建输出。

---

## 4. 真实命令与退出码

以下命令均在 `F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal` 执行，`<run>` 指上述运行目录。

| # | 步骤 | 命令（摘要） | 退出码 |
| --- | --- | --- | --- |
| 1 | restore | `dotnet restore HIS.Portal.slnx --configfile <run>\NuGet.config -p:ArtifactsPath=<run>\artifacts -p:StateTestHooks=true --disable-parallel` | 0（17 项目） |
| 2 | build | `dotnet build HIS.Portal.slnx -c Debug --no-restore -p:Platform=x64 -p:ArtifactsPath=<run>\artifacts -p:StateTestHooks=true -m:1` | 0（0 warn/0 err） |
| 3 | test | `dotnet test HIS.Portal.slnx -c Debug --no-build --no-restore -p:Platform=x64 -p:ArtifactsPath=<run>\artifacts -p:StateTestHooks=true -m:1 --logger trx --results-directory <run>\results` | 0（315/315） |
| 4 | S1 向量 | `dotnet <run>\artifacts\bin\HIS.Portal.PackageTool\debug\HIS.Portal.PackageTool.dll vectors --out <run>\vectors` | 0（45/45） |
| 5 | Host RID restore | `dotnet restore src\HIS.Portal.Host\HIS.Portal.Host.csproj -r win-x64 --configfile <run>\NuGet.config -p:ArtifactsPath=<run>\artifacts-prod` | 0 |
| 6 | Host publish | `dotnet publish src\HIS.Portal.Host\HIS.Portal.Host.csproj -c Release -r win-x64 --self-contained false --no-restore -p:Platform=x64 -p:ArtifactsPath=<run>\artifacts-prod -o <run>\publish\host` | 0（64 项；G5 PASS） |
| 7 | Host 自测 | `HIS.Portal.Host.exe --no-plugins --self-test <run>\smoke\self-test.json --store-root <run>\smoke\store --diagnostics-dir <run>\smoke\diag` | 0（100/83/0） |
| 8 | 生产 State restore | `dotnet restore src\HIS.Portal.State\HIS.Portal.State.csproj --configfile <run>\NuGet.config -p:ArtifactsPath=<run>\prod-state\artifacts -p:Platform=x64` | 0 |
| 9 | 生产 State build（无钩子） | `dotnet build src\HIS.Portal.State\HIS.Portal.State.csproj -c Release --no-restore -p:Platform=x64 -p:ArtifactsPath=<run>\prod-state\artifacts` | 0 |
| 10 | 正向门禁 | `pwsh tools\gates\run-gates.ps1 -Root <repo> -LabRoot <run> -Publish <run>\publish\host -GateExe <gates.exe> -Design <design.md>` | 0 |
| 11 | 主负向门禁 | `pwsh tools\gates\test-gates-negative.ps1 -Root <repo> -LabRoot <run> -Publish <run>\publish\host -GateExe <gates.exe> -NuGetConfig <run>\NuGet.config` | 0 |
| 12 | G1 assets 负例 | `pwsh tools\gates\test-g1-assets.ps1 -Root <repo> -LabRoot <run> -GateExe <gates.exe>` | 0 |
| 13 | metadata 负例 | `pwsh tools\gates\test-metadata-gates.ps1 -Root <repo> -LabRoot <run> -Publish <run>\publish\host -GateExe <gates.exe>` | 0 |
| 14 | enforce restore | `dotnet restore src\HIS.Portal.Host\HIS.Portal.Host.csproj -r win-x64 --configfile <run>\NuGet.config -p:ArtifactsPath=<run>\enforce\artifacts` | 0 |
| 15 | build/publish 入口负例 | `pwsh tools\gates\test-build-enforcement.ps1 -Root <repo> -LabRoot <run>\enforce` | 0 |

环境变量（仅用于隔离，不是绕过入口）：`HIS_PORTAL_S1_LAB=<run>\s1-lab`、`HIS_PORTAL_S2_TEST_ROOT=<run>\stores`。S2 crash driver **不再需要** `HIS_PORTAL_S2_DRIVER`。

脚本汇总：`<run>\run-summary.json`（15 个步骤全部 `pass=true`）；`<run>\logs\*.log` 保存原始输出；`<run>\git-status.txt`、`<run>\git-diff-stat.txt`、`<run>\integration-diff.patch` 保存变更快照。

---

## 5. 测试结果（315/315）

| 程序集 | 数量 | 覆盖 | 耗时 | TRX |
| --- | ---: | --- | ---: | --- |
| `HIS.Portal.Tests.Packaging.dll` | 144 | S1 P2-020..P2-033 | 49 s | `<run>\results\*.trx` |
| `HIS.Portal.Tests.State.dll` | 84 | S2 P2-040..P2-044 | 14 s | 同上 |
| `HIS.Portal.Tests.Unit.dll` | 64 | S0 单元 | 0.9 s | 同上 |
| `HIS.Portal.Tests.dll` | 23 | S0 旧基线 | 0.4 s | 同上 |
| **合计** | **315** | S0 87 + S1 144 + S2 84 | — | — |

S1 分类（与 S1 证据一致）：`ManifestValidatorTests` 43、`SdkContractTests` 19、`AvaloniaPageFactoryTests` 4、`PackageVectorTests` 17、`TrustPolicyTests` 20、`SafeExtractionTests` 28、`PackageImporterTests` 13。

S2 按 ID：`P2_040` 24、`P2_041` 15、`P2_042` 6、`P2_043` 30、`P2_044` 9。

> 测试计数断言：集成驱动显式校验 `144/84/64/23` 与总数 `315`，任一集合缩水即失败；因此“S0 87、S1 144、S2 84 的现有集合”不会在后续集成中静默丢失。

---

## 6. S1 验签向量（45/45）

- 结果：`<run>\vectors\vectors-results.json`，`summary.total=45, pass=45, fail=0`。
- 九类必需向量全部 PASS：合法 `valid`、无签名 `unsigned`、坏签名 `bad-signature`、篡改 `content-tampered`、非允许 `other-publisher`、撤销 `revoked`（另有 `keyid-revoked`/`packagehash-revoked`）、过期 `expired`、撤销过期 `revocation-stale`（另有 `revocation-expired`）、伪根 `rogue-root`。
- 其余覆盖：`retired-key`/`retained-retired`、`manifest-invalid`/`manifest-traversal`、宿主不兼容、依赖缺失/环、策略拒绝/缺失/降级、撤销缺失/签名无效/未来时间/序列回退、信任过期/回退/缺失/签名无效、时钟回拨/非法、12 个容器级负例（穿越/绝对/盘符/UNC/混合斜杠/ADS/保留名/大小写重复/安装脚本/共享程序集/无 Manifest/ZIP 炸弹）。

---

## 7. S2 真实 NTFS 子进程矩阵

- 运行数据：`<run>\stores` 下 **75 个 store 目录**、**9 个 `handshake.json`**、**6 个不同提交点**：

| 提交点 | 握手数（本轮） |
| --- | ---: |
| `after-lock-acquired` | 2 |
| `after-next-written` | 1 |
| `after-fence-written` | 2 |
| `before-replace` | 1 |
| `after-replace` | 2 |
| `after-journal-appended` | 1 |

- 样例（真实 PID 当次有效，仅作证据）：

```json
{"point":"after-lock-acquired","pid":206712,"generation":1,"revision":1,"txnId":"txn-holder","fenceSlot":"","fenceSequence":0,"snapshotHash":""}
{"point":"after-fence-written","pid":184896,"generation":1,"revision":1,"txnId":"txn-first","fenceSlot":"A","fenceSequence":2,"snapshotHash":"sha256:a527..."}
{"point":"before-replace","pid":156844,"generation":2,"revision":2,"txnId":"txn-2","fenceSlot":"B","fenceSequence":3,"snapshotHash":"sha256:8f60..."}
{"point":"after-replace","pid":193540,"generation":2,"revision":2,"txnId":"txn-2","fenceSlot":"B","fenceSequence":3,"snapshotHash":"sha256:638d..."}
{"point":"after-journal-appended","pid":186776,"generation":2,"revision":2,"txnId":"txn-2","fenceSlot":"B","fenceSequence":3,"snapshotHash":"sha256:61a8..."}
{"point":"after-next-written","pid":197136,"generation":2,"revision":2,"txnId":"txn-2","fenceSlot":"","fenceSequence":0,"snapshotHash":"sha256:12ba..."}
```

- 跨进程：`P2_042` 6 个用例（持锁第二写者 `STATE_BUSY`、双进程并发首装一胜者、gate Busy、旧 txn/迟到回调 `StateConflict`、代际/修订不变量）全部通过。
- 重启读证：`P2_044` 9 个用例用真实子进程 + 真实 `Process.Kill` + 新进程 `recover`；`Process.Kill` **不等于**断电（见 §12）。

---

## 8. 独立 Host 发布 + 自测（83 项必需）

- 发布形态：framework-dependent `win-x64`，`PublishAot=false` / `SelfContained=false`；`<run>\publish\host`（递归 64 个文件，G5 PASS）。
- 自测命令与结果：

```text
HIS.Portal.Host.exe --no-plugins --self-test <run>\smoke\self-test.json
  --store-root <run>\smoke\store --diagnostics-dir <run>\smoke\diag
exit 0；checks=100，required=83，requiredFailed=0，allFailed=0
StoreUnchanged=True；RealKeyboardInputObserved=True；ForegroundObserved=True；截图 15 张
```

- 关键自测事实：`NoPlugins=true`、`PluginLoadingImplemented=false`、`PagesOpened=117 / Closed=117 / Released=117`、第二实例激活 `ActivationRequestCount=2`、真实窗口 3 种尺寸、UX 截图矩阵、模态/焦点/长标签等 100 项检查。
- 产物哈希（SHA-256，本机本轮）：

| 文件 | SHA-256 | 字节 |
| --- | --- | ---: |
| `HIS.Portal.Host.exe` | `72867535B12C697410F68C702FE84F6BD3F61DBF9E3CAF2D2284449A6F72FBEA` | 162,816 |
| `HIS.Portal.Host.dll` | `454C1489F374B303536F8D21E4ADC6FB95A69F4ACC160BE8F5DC1DE6BF0C3554` | 321,024 |
| `HIS.Portal.State.dll` | `8ECE21689F6D875391DD91B0EA77DD01ED7029BF78B4C91FC95A015D022C3FAE` | 116,736 |
| `HIS.Portal.SDK.dll` | `7245D9DC2198681A8835DAF9FF14CEF7F284F0D259AA176487CF15A65231C4D0` | 75,264 |
| `HIS.Portal.SDK.Packaging.dll` | `353401B25CBD529359C36A3779BE9676FA4D755D1AF11E14DD7C0A452AD0CB07` | 6,656 |
| `HIS.Portal.Packaging.dll` | `982637E77A0F29F9D7AAD69D1DFEF875FE2F18B6C2D6944AF2AB69BA1F8F2C15` | 128,512 |
| `HIS.Portal.UI.Avalonia.dll` | `01A1D19CB427D8B760AF6EE99C7464B9C8FA31DC70CF16E6D453042447EB9E62` | 4,608 |

---

## 9. 全解决方案 `dotnet test` 的 crash driver 定位问题（已修复）

**首次运行暴露的真实问题**：`dotnet test HIS.Portal.slnx` 下 `HIS.Portal.Tests.State` 有 **10 个用例失败**：

```text
System.IO.FileNotFoundException : HIS.Portal.TestDriver.exe was not found.
  at HIS.Portal.Tests.State.TestDriverClient.ResolveDriver()
```

原因有两个：

1. 原 `ResolveDriver()` 假设测试输出在 `<artifacts>\bin\<project>\<config>`，把 `DirectoryInfo.Parent` 当作 `bin`，实际得到的是 `<artifacts>\bin\HIS.Portal.Tests.State`，拼出的路径多了一层。
2. `ProjectReference … ReferenceOutputAssembly="false"` 会把 `HIS.Portal.TestDriver.exe/deps.json/runtimeconfig.json` 复制到测试输出目录，但**不复制** `HIS.Portal.TestDriver.dll`；直接运行该 apphost 会报 “The application to execute does not exist”。

**修复（仅测试基础设施）**：

1. 仅当本地同时存在 `HIS.Portal.TestDriver.exe` **与** `HIS.Portal.TestDriver.dll` 时才使用本地副本。
2. 否则从测试输出目录向上最多 4 层查找并列的 artifacts 工程目录 `HIS.Portal.TestDriver/{debug,Debug,release,Release}/HIS.Portal.TestDriver.exe`，适配 `<bin>/<project>/<config>[/<tfm>]` 布局。
3. 环境变量 `HIS_PORTAL_S2_DRIVER` 仍优先，保留 S2 脚本兼容性。

**修复后**：单独 S2 84/84；全解决方案 315/315；`dotnet test` 不再需要设置任何 driver 环境变量。

---

## 10. StateTestHooks 隔离证明

设计：`src/HIS.Portal.State` 与 `tests/HIS.Portal.TestDriver` 只在 `-p:StateTestHooks=true` 时定义 `STATE_TEST_HOOKS`；生产默认构建不包含 `ICommitStepObserver`、观察点属性或注入分支。

本轮分别构建三种产物并做**程序集字节扫描**（ASCII/Latin1 全文匹配）：

| 产物 | 构建方式 | `ICommitStepObserver` | `CommitStepObserver` |
| --- | --- | --- | --- |
| 生产 State（`prod-state\artifacts\…\release\HIS.Portal.State.dll`） | 单独 `dotnet build`，**无** `StateTestHooks` | absent | absent |
| 测试 State（`artifacts\…\debug\HIS.Portal.State.dll`） | 解决方案构建，`-p:StateTestHooks=true` | **FOUND（阳性对照）** | **FOUND** |
| 发布 State（`publish\host\HIS.Portal.State.dll`） | 独立 Host publish，**无** `StateTestHooks` | absent | absent |

发布目录隔离检查（递归 64 个文件）：`HIS.Portal.TestDriver*`=0、`HIS.Portal.PackageTool*`=0、`HIS.Portal.Tests*`=0、`HIS.Portal.Gates*`=0、`*xunit*`=0、`*fixture*`=0、`*experiment*`=0、`*.pfx`=0。发布中只有生产依赖（含 Host→Runtime/Updater→Packaging 带来的 NuGet/Pkcs 运行时库，属预期运行依赖，不是工具/测试夹具）。

> 统一测试构建用 `-p:StateTestHooks=true` 是**测试构建**；生产 Host publish 与生产 State 构建均为**独立调用、无该属性**，且用不同 ArtifactsPath，因此不存在“同一路径下带钩子产物覆盖生产产物”的竞争。

---

## 11. 门禁结果

### 11.1 正向（对发布产物，正确参数）

| 门禁 | 退出码 | 关键 note |
| --- | ---: | --- |
| G1 项目/依赖/assets | 0 | assetsFiles=17；无 App/tests/fixtures/plugins 引用 |
| G2 程序集元数据 | 0 | scannedManaged=47；legalNativeSkipped=3；unreadable=0 |
| G3 业务类型 | 0 | 同上 |
| G4 业务字符串 | 0 | scannedFiles=74；whitelistEntries=0 |
| G5 发布包 | 0 | files=64；publish=`<run>\publish\host` |
| DG-1 设计任务图 | 0 | taskCount=43；slices=S0..S8 |

### 11.2 负向（全部被拒）

| 套件 | 负例 | 结果 |
| --- | --- | --- |
| `test-gates-negative.ps1` | G2/G3 `ForbiddenBusinessType`、G4 `ForbiddenBusinessString`、G5 `ForbiddenPublish`、DG-1 `DuplicateTaskId`（5 例） | 全部 exit=1，套件 exit 0 |
| `test-g1-assets.ps1` | `ForbiddenProjectReference`、`DuplicateAssetsForProject`、`AssetsMissingForProject`、`ForbiddenTransitivePackage`、`GateReferenceOnlyFromHost`、`GateReferenceMetadataInvalid`（6 例） | 全部 exit=1，套件 exit 0 |
| `test-metadata-gates.ps1` | G2/G3 `NoAssemblies`、`CorruptPeImage`、`UnreadableAssembly`、`ExpectedProductionAssemblyMissing`（6 例） | 全部 exit=1，套件 exit 0 |
| `test-build-enforcement.ps1` | Host build 被 G4 拒绝、Host publish 被 G5 拒绝（2 例） | 两个入口均 exit=1，套件 exit 0 |

门禁 JSON/日志：`<run>\gates\G1.json…DG-1.json`、`<run>\logs\gates-*.log`、`<run>\gate-negative\…`、`<run>\g1-assets-…`、`<run>\metadata-negative-…`、`<run>\enforce\build-enforcement-…`。

---

## 12. S0 未改与已知占位

- 对 S0 路径执行 `git diff --name-only -- src/HIS.Portal.Host src/HIS.Portal.App third_party tests/HIS.Portal.Tests tests/HIS.Portal.Tests.Unit tools/gates tools/HIS.Portal.Gates docs/architecture/portal-platform-implementation-design.md`：**空**。
- 对同一路径执行 `git status --porcelain`：**空**。
- S0 测试：`HIS.Portal.Tests.Unit` **64/64** + `HIS.Portal.Tests` **23/23** = **87/87**。
- 发布形态自测：**100 checks / 83 required / 0 failure**，`PluginLoadingImplemented=false`，空插件启动、真实窗口与真实键盘输入均复验。
- 已知占位（`--safe-mode` 仅记录意图、S0 不写 store、不加载插件）保持原样；无 diff 即证明未改。

---

## 13. 逐 ID 验收

### S1（P2-020…P2-033）

| ID | 结论 | 本轮证据 |
| --- | --- | --- |
| P2-020 SDK v0 | **PASS** | `SdkContractTests` 19；SDK 纯 BCL |
| P2-021 Avalonia 页面工厂 | **PASS** | `AvaloniaPageFactoryTests` 4 |
| P2-022 Manifest 校验 | **PASS** | `ManifestValidatorTests` 43 |
| P2-030 测试 PKI/PackageTool/向量 | **PASS** | 45/45 向量；PackageTool 已入 slnx 并构建 |
| P2-031 Author CMS/链/pin | **PASS** | 官方 NuGet CMS + 链/pin/keyId 用例 |
| P2-032 撤销/时间 seam | **PASS** | 撤销 8 类 + 时钟/序列边界用例 |
| P2-033 安全解包与导入 | **PASS** | `SafeExtractionTests` 28 + `PackageImporterTests` 13 + 12 容器向量 |

### S2（P2-040…P2-044）

| ID | 结论 | 本轮证据 |
| --- | --- | --- |
| P2-040 布局/canonical JSON/快照哈希 | **PASS** | 24 用例 |
| P2-041 提交协议与 CAS | **PASS** | 15 用例；真实步骤顺序 |
| P2-042 跨进程锁/generation/revision | **PASS** | 6 用例（含双进程一胜者、Busy、旧事务 Conflict） |
| P2-043 恢复矩阵 | **PASS** | 30 用例（fail closed、不降代、不补槽） |
| P2-044 子进程 crash harness | **PASS** | 9 用例；6 提交点；真实 Kill/重启读证 |

### 共同前置与冻结状态

| 项 | 结论 |
| --- | --- |
| P2-014 共享契约 | **PASS**（原样复用；`PackageIdentity` 三字段未变，`IsComplete` 仍仅非空检查） |
| FG-3 State 格式冻结 | **BLOCKED**（D-CONF-01 未确认） |
| FG-4 包/信任格式冻结 | **BLOCKED**（D-CONF-02/03 未确认；S1 提案 01–05 未采纳） |
| RG-4 / FG-7 生产发布 | **BLOCKED**（生产 PKI、ACL、断电、站点政策未执行） |
| S3/S5 | 未实现（按要求） |

---

## 14. 失败停点与处置

| 停点 | 现象 | 处置 | 状态 |
| --- | --- | --- | --- |
| 全解决方案 crash driver 定位 | 首轮 10/84 S2 失败（FileNotFound） | 修测试基础设施 resolver；适配 artifacts 布局与“仅复制 apphost 不复制 dll” | 已修复，84/84 |
| 测试钩子与生产产物混用风险 | 全解决方案测试需要 `STATE_TEST_HOOKS`，生产不得有 | 测试构建显式 `-p:StateTestHooks=true`；生产 State/Host publish 独立构建 + 独立 ArtifactsPath；字节级阳性/阴性对照 | 已证明隔离 |
| 其余 | 无 | — | — |

没有需要人工政策决策才能继续的本阶段阻断；没有不可复验步骤。生产 PKI/撤销分发/D10/ACL/真实断电仍属 RG-4 人工决策，本轮未做也未声称。

---

## 15. 限制（不得由本证据外推）

1. 不是断电验收：S2 使用真实 `Process.Kill` + `Flush(true)`；未验证掉电、磁盘缓存丢失、卷拔出。
2. 不是格式冻结：FG-3/FG-4 未通过；D-CONF-01/02/03 未确认。
3. 不是生产发布：无生产 PKI/HSM、无真实撤销分发、无安装 ACL、无站点策略；RG-4/FG-7 未批准。
4. Host 发布为 framework-dependent win-x64（非自包含、非 AOT、非单文件）；只在本机 Windows 10 x64 验证。
5. 仅本地 NTFS、单机、合成数据；未验证网络文件系统、多 Windows 会话/RDP、生产规模并发。
6. 未实现 S3 Runtime/Host 插件装载、S4 会话权限、S5 Updater/Trial/route gate、S6 撤销/离线、S7 E2E。
7. 测试材料（测试 PKI、向量包、TestDriver、PackageTool）只在隔离 lab；未进入客户端发布（§10 已扫描）。
8. 未执行 Git 提交/清理；工作树中的未跟踪文件均为用户/前序会话产出，原样保留。
9. `run-integration.ps1` 是 **lab 侧**驱动（`F:\HIS.Portal-S1-S2-Lab\run-integration.ps1`，不在仓库内），用于本轮一键复跑；仓库内复现按 §4 命令逐条执行。

---

## 16. 复跑方式

一键（lab 侧驱动，创建新的唯一运行目录）：

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File F:\HIS.Portal-S1-S2-Lab\run-integration.ps1
```

等价的手工步骤（任选新 `<run>`）：

```powershell
$root = 'F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal'
$run  = 'F:\HIS.Portal-S1-S2-Lab\integration-<unique>'
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
# 1) 自建 <run>\NuGet.config（官方 nuget.org + F:\nuget 只读 fallback + <run>\nuget\packages）
# 2) restore/build/test（带 -p:StateTestHooks=true，-m:1）
# 3) S1 vectors
# 4) Host RID restore + publish（无 StateTestHooks；独立 artifacts-prod）
# 5) 发布 exe --no-plugins --self-test
# 6) 生产 State 构建（无 StateTestHooks）+ 字节扫描
# 7) run-gates / test-gates-negative / test-g1-assets / test-metadata-gates / test-build-enforcement
```

期望：所有步骤 exit 0；`<run>\run-summary.json` 中 `tests.total=315`、`vectors.total=45`、`hostSelfTest.required=83` 且 `requiredFailed=0`。

---

## 17. 原始证据索引（唯一运行目录）

`<run>` = `F:\HIS.Portal-S1-S2-Lab\integration-20261110-185605-8f6da8`

| 内容 | 路径 |
| --- | --- |
| 汇总（步骤退出码/测试/向量/自测/门禁/隔离/变更快照） | `<run>\run-summary.json` |
| restore/build/test 原始日志 | `<run>\logs\restore-solution.log`、`build-solution.log`、`test-solution.log` |
| TRX（4 个程序集） | `<run>\results\*.trx` |
| S1 向量清单/结果/包 | `<run>\vectors\vectors.json`、`vectors-results.json`、`vectors\packages\*` |
| S1 向量日志 | `<run>\logs\s1-vectors.log` |
| S2 stores/握手 | `<run>\stores\`（75 store；9 个 `handshake.json`） |
| Host publish | `<run>\publish\host\`（64 项） |
| Host 自测 JSON/截图/host.json | `<run>\smoke\self-test.json`、`<run>\smoke\*.png`、`<run>\smoke\diag\host.json` |
| 生产 State 构建 | `<run>\prod-state\artifacts\…`；日志 `<run>\logs\build-state-prod.log` |
| 门禁 JSON/日志 | `<run>\gates\*.json`、`<run>\logs\gates-*.log` |
| 门禁负例样本 | `<run>\gate-negative\…`、`<run>\g1-assets-…`、`<run>\metadata-negative-…`、`<run>\enforce\build-enforcement-…` |
| NuGet 配置/缓存 | `<run>\NuGet.config`、`<run>\nuget\packages\` |
| 变更快照 | `<run>\git-status.txt`、`git-diff-stat.txt`、`integration-diff.patch` |
| S1/S2 各自证据 | `docs/verification/S1-EXECUTION-EVIDENCE.md`、`docs/verification/S2-EXECUTION-EVIDENCE.md` |

> 本轮所有计数均来自上述新运行；S1/S2 历史证据仅作为实现说明与范围输入，不被当作本轮结果。
