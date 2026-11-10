# S1/S2 R1 修复后｜统一集成工程复验证据

- 日期：2026-11-10 / 2026-11-11（Asia/Shanghai）
- 基线 HEAD：`13631aa37182ab5c1646d263ddfdf0ee111bf8eb`
- 工作区：`F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal`（只读验证，未改任何源码/测试/项目文件）
- 环境：Windows 10.0.22621 / x64；用户级 .NET SDK **10.0.403**；PowerShell 7
- 唯一运行目录：`E:\HIS.Portal-S1-S2-Lab\r1-integration-20261110-235814`
- 统一 ArtifactsPath：`<run>\artifacts`（Debug/Release 分子目录）；隔离生产发布：`<run>\publish\host`
- 结论：**同一固定源码快照上，Debug 365/365、Release 365/365（最终 Release 使用 Release 测试构建）、49/49 向量、S2 六真实子进程切点、100/83 Windows smoke、G1–G5/DG-1 与 19 个负向门禁均 PASS；生产 State/Host 无测试观察器；源码指纹前后完全一致。**
- 本轮是**工程验证**，与 ChatGPT R2 的**源码复审**相互独立。R2 裁定与证据见 [S1-S2-CHATGPT-REVIEW-R2.md](S1-S2-CHATGPT-REVIEW-R2.md)：PASS（限 S1/S2 非生产工程源码），并明确同用户并发替换窗口未证明、S3 加载前必须重新验签/验文件、不得把 `Import` 成功当作加载授权、FG-3/4 与 RG-4/D10 仍未确认。

---

## 1. 运行隔离、空间与 NuGet

| 项 | 值 |
| --- | --- |
| 运行目录 | `E:\HIS.Portal-S1-S2-Lab\r1-integration-20261110-235814`（全新，非复用） |
| 统一 ArtifactsPath | `<run>\artifacts`；Debug/Release 分别落在 `debug`/`release` 子目录 |
| 生产发布输出 | `<run>\publish\host`（独立目录，仅此一个） |
| S1 测试 lab | `HIS_PORTAL_S1_LAB=<run>\s1-lab\{debug,release,release-final}` |
| S2 store 根 | `HIS_PORTAL_S2_TEST_ROOT=<run>\s2-stores\{debug,release,release-final}` |
| SDK | 用户级 .NET 10.0.403，`-p:Platform=x64` |
| 磁盘起始 | E: free **7.90 GiB**；F: free **2.77 GiB** |
| 磁盘结束 | E: free **2.20 GiB**；F: free **2.77 GiB**（未写 F 新证据、未清理） |
| NuGet 源 | 仓库既有官方源 `https://api.nuget.org/v3/index.json` |
| NuGet fallback（只读） | S1-R1 `run-r1-20261110-232555\nuget\packages`、`S2-R1-solution-debug\packages`、`S2-R1-solution-release\packages`、`F:\nuget\.nuget\packages` |
| 新 E 缓存 | `<run>\nuget\packages`，实测新增 **0 MB**（全部由只读 fallback 提供，无缓存拷贝） |
| 只读约束 | 未修改 `F:\nuget\.nuget\packages`、未修改任何历史证据目录、未执行 git 写操作 |

说明：仅执行一次 solution restore；Debug/Release 共用同一 restore 与 ArtifactsPath，不重复 restore、不复制缓存。所有测试/store/日志/TRX/发布/门禁样本都在 E 运行目录内。

---

## 2. 命令、日志与退出码

以下均在仓库根执行，`<run>` 为上述运行目录。

| # | 步骤 | 命令（摘要） | 退出码 | 原始日志 |
| --- | --- | --- | ---: | --- |
| 1 | solution restore（无 `StateTestHooks`） | `dotnet restore HIS.Portal.slnx --configfile <run>\NuGet.config -p:Platform=x64 -p:ArtifactsPath=<run>\artifacts --disable-parallel` | 0 | `<run>\logs\restore-solution.log` |
| 2 | Debug build | `dotnet build HIS.Portal.slnx -c Debug --no-restore -p:Platform=x64 -p:ArtifactsPath=<run>\artifacts -m:1` | 0（0 warn/0 err） | `build-debug.log` |
| 3 | **Debug test** | `dotnet test HIS.Portal.slnx -c Debug --no-build --no-restore -p:Platform=x64 -p:ArtifactsPath=<run>\artifacts -m:1 --logger trx --results-directory <run>\results\debug` | **0** | `test-debug.log`、`results\debug\*` |
| 4 | Release build | `dotnet build HIS.Portal.slnx -c Release --no-restore ...` | 0（0 warn/0 err） | `build-release.log` |
| 5 | **Release test（solution-only）** | 先输出到 `results\release`，保留为 `release-solution-only`：`dotnet test ... -c Release --no-build ... --results-directory <run>\results\release` | **0** | `test-release.log`、`results\release-solution-only\*` |
| 6 | Release 测试构建补齐 | `dotnet build tests\HIS.Portal.Tests.State\HIS.Portal.Tests.State.csproj -c Release --no-restore -p:Platform=x64 -p:ArtifactsPath=<run>\artifacts -m:1` | 0 | `build-release-testbuild.log` |
| 7 | **Release test（最终，Release TestBuild）** | `dotnet test HIS.Portal.slnx -c Release --no-build --no-restore ... --results-directory <run>\results\release` | **0** | `test-release-final.log`、`results\release\*` |
| 8 | S1 向量（同轮 PackageTool） | `dotnet <run>\artifacts\bin\HIS.Portal.PackageTool\debug\HIS.Portal.PackageTool.dll vectors --out <run>\vectors` | **0** | `vectors.log`、`vectors\vectors-results.json` |
| 9 | Host RID restore | `dotnet restore src\HIS.Portal.Host\... -r win-x64 --configfile <run>\NuGet.config -p:ArtifactsPath=<run>\artifacts` | 0 | `restore-host-rid.log` |
| 10 | Host publish（Release win-x64） | `dotnet publish src\HIS.Portal.Host\... -c Release -r win-x64 --self-contained false --no-restore -p:ArtifactsPath=<run>\artifacts -o <run>\publish\host` | **0**（G1–G5 PASS） | `publish-host.log` |
| 11 | smoke 第一次 | `HIS.Portal.Host.exe --no-plugins --self-test ... --store-root <run>\smoke\store` | **3**（setup 条件，已归档） | `smoke\self-test-missing-store.json` |
| 12 | **smoke 最终** | 预建空 `<run>\smoke\store` 后同命令 | **0**（100/83/0） | `smoke\self-test.json`、`smoke\diag\host.json` |
| 13 | 正向门禁 | `tools\gates\run-gates.ps1 -Root <repo> -LabRoot <run> -Publish <run>\publish\host -GateExe <gates.exe> -Design <design.md>` | **0** | `gates-positive.log`、`<run>\gates\*.json` |
| 14 | 门禁负向主套件 | `test-gates-negative.ps1 ... -NuGetConfig <run>\NuGet.config` | 0（5 例全拒绝） | `gates-negative-main.log` |
| 15 | G1 assets 负向 | `test-g1-assets.ps1 ...` | 0（6 例全拒绝） | `gates-negative-g1-assets.log` |
| 16 | metadata 负向 | `test-metadata-gates.ps1 ...` | 0（6 例全拒绝） | `gates-negative-metadata.log` |
| 17 | build/publish enforcement | 先以 `<run>\enforce\artifacts` restore Host（默认与 win-x64，均 0），再 `test-build-enforcement.ps1 ...` | 0（2 例全拒绝） | `enforce\...`、`gates-negative-enforce.log` |

验证运行前后（本证据文件创建前）`git status` 均为 **74 行且完全一致**；`__s0_gate_negative__.cs` 运行后不存在；未产生仓库内新构建输出。

---

## 3. 测试结果（同一快照 Debug/Release）

### 3.1 Debug（默认测试构建，未传 `StateTestHooks`）

| 程序集 | 通过/总数 |
| --- | ---: |
| `HIS.Portal.Tests.Packaging.dll` | **182/182** |
| `HIS.Portal.Tests.State.dll` | **96/96** |
| `HIS.Portal.Tests.Unit.dll` | **64/64** |
| `HIS.Portal.Tests.dll` | **23/23** |
| **合计** | **365/365** |

- 耗时：177.1 s；TRX：`<run>\results\debug\*.trx`。
- S0 = 64 + 23 = **87**；S1 = **182**；S2 = **96**。

S1 分类：`ManifestValidatorTests` 43、`SdkContractTests` 19、`AvaloniaPageFactoryTests` 4、`PackageVectorTests` 17、`TrustPolicyTests` 20、`SafeExtractionTests` 28、`PackageImporterTests` 13、`S1R1TrustTests` 13、`S1R1ImportTests` 17、`S1R1RedTests` 8。

S2 按 ID：`P2_040` 24、`P2_041` 19、`P2_042` 6、`P2_043` 30、`P2_044` 9、`P2_R1_08` 6、`P2_R1_default` 2。

### 3.2 Release（最终，Release 测试构建）

| 程序集 | 通过/总数 |
| --- | ---: |
| `HIS.Portal.Tests.Packaging.dll` | **182/182** |
| `HIS.Portal.Tests.State.dll` | **96/96** |
| `HIS.Portal.Tests.Unit.dll` | **64/64** |
| `HIS.Portal.Tests.dll` | **23/23** |
| **合计** | **365/365** |

- 最终 Release 耗时：267.8 s；TRX：`<run>\results\release\*.trx`。
- solution-only Release 先跑也得到 365/365（耗时 183.1 s），TRX 保留在 `<run>\results\release-solution-only`；但该次把非 solution 的 `HIS.Portal.State.TestBuild` 构建到了 `debug`（详见 §9）。
- 最终 Release 的 `Tests.State\release\HIS.Portal.State.TestBuild.dll` 与 `<run>\artifacts\bin\HIS.Portal.State.TestBuild\release\...` SHA-256 一致：`95c544823f02250da1a739764b640e24a4638290f3fcf31fe6bb96c88d0491de`（127,488 B）；Debug 测试加载的副本为 `c4a754f6d438efd105943b1ba464b57e8aeb8a9d192c098d5bcd317ec9091ac0`（132,096 B）。两份副本均含 `ICommitStepObserver` 阳性字符串。

### 3.3 六真实子进程切点（未跳过）

Debug 与 Release（最终）各自的 S2 store 现场：

| 指标 | Debug | Release |
| --- | ---: | ---: |
| store 目录 | 81 | 81 |
| `handshake.json` | 9 | 9 |
| `after-lock-acquired` | 2 | 2 |
| `after-next-written` | 1 | 1 |
| `after-fence-written` | 2 | 2 |
| `before-replace` | 1 | 1 |
| `after-replace` | 2 | 2 |
| `after-journal-appended` | 1 | 1 |

Debug 样例（真实 PID 当次有效）：

```json
{"point":"after-lock-acquired","pid":198716,"generation":1,"revision":1,"txnId":"txn-holder","fenceSlot":"","fenceSequence":0,"snapshotHash":""}
{"point":"after-fence-written","pid":192092,"generation":1,"revision":1,"txnId":"txn-first","fenceSlot":"A","fenceSequence":2,"snapshotHash":"sha256:bac5be62..."}
{"point":"after-journal-appended","pid":191860,"generation":2,"revision":2,"txnId":"txn-2","fenceSlot":"B","fenceSequence":3,"snapshotHash":"sha256:140d127f..."}
{"point":"after-next-written","pid":200372,"generation":2,"revision":2,"txnId":"txn-2","fenceSlot":"","fenceSequence":0,"snapshotHash":"sha256:afa4aa23..."}
```

`P2_044` 9 项、`P2_042` 6 项均为真实子进程/跨进程测试，未被过滤或跳过。

---

## 4. S1 向量（同轮 PackageTool）

- 命令：`<run>\artifacts\bin\HIS.Portal.PackageTool\debug\HIS.Portal.PackageTool.dll vectors --out <run>\vectors`
- 结果：**49/49 PASS**，`total=49 pass=49 fail=0`
- JSON：`<run>\vectors\vectors-results.json`
- 覆盖原 45 项 + R1 新增 4 项（`trust-publisher-signed`、`revocation-publisher-signed`、`nuspec-id-mismatch`、`intermediate-not-in-trust`）。

---

## 5. Host 发布与 Windows smoke

- 发布：Release `win-x64`，framework-dependent（`--self-contained false`），`<run>\publish\host`，64 个文件；发布日志含 G1–G4 构建门禁与 G5 发布门禁 PASS。
- 最终 smoke（发布产物实际运行）：

```text
HIS.Portal.Host.exe --no-plugins --self-test <run>\smoke\self-test.json
  --store-root <run>\smoke\store --diagnostics-dir <run>\smoke\diag
exit 0；checks=100，required=83，requiredPassed=83，failed=0
StoreUnchanged=True；ForegroundObserved=True；RealKeyboardInputObserved=True；截图 15
```

`host.json`：`NoPlugins=True`、`PluginLoadingImplemented=False`、`ActivationRequestCount=2`、`PagesOpened=117`、`PagesClosed=117`、`PagesReleased=117`、`PageOpenFailures=0`。

**第一次 smoke 失败并归档**：未预建空 store root 时，`store-root-present` 必需检查失败，退出码 **3**；原 JSON 保留为 `smoke\self-test-missing-store.json`。该失败是 S0 设计“不创建 store”导致的验证环境前置条件，不是代码缺陷；预建空目录后重跑 **0 / 100 / 83**。两次结果都保留，未覆盖。

### 5.1 EXE / DLL SHA-256（发布产物）

| 文件 | SHA-256 | 字节 |
| --- | --- | ---: |
| `HIS.Portal.Host.exe` | `72867535b12c697410f68c702fe84f6bd3f61dbf9e3caf2d2284449a6f72fbea` | 162,816 |
| `HIS.Portal.Host.dll` | `176b9c3658fbf2832a8bcd2b0e13abae78502dc535572d247fa68e81a683e3cb` | 321,024 |
| `HIS.Portal.State.dll` | `853c92e0be5b656eda36c2d186047d46a4651752b727949f241bb3f3196cd73d` | 124,416 |
| `HIS.Portal.SDK.dll` | `4c91d33e17d5bdff33f26e6b8c69b834e0e40085ce23f0e134f9d6ad5b2f34d3` | 75,776 |
| `HIS.Portal.SDK.Packaging.dll` | `1d1d343cef5799b52abd031b33a9b58529d2fb314dc20e1efd5d024aaf60cd6b` | 6,656 |
| `HIS.Portal.Packaging.dll` | `7ac3b6f0efe971438298f99d500397326aa5a42039251fb23009f87c0e352b19` | 146,944 |
| `HIS.Portal.UI.Avalonia.dll` | `58b320925924645942f15ef3660531d42e72c82463a7dbeebd08d7ce8da214dd` | 4,608 |
| `HIS.Portal.Runtime.dll` | `942213e93e3016d226379b2a5f2940b5c5468f9f422c3aff78c3d9dcc3c9c4fa` | 4,096 |
| `HIS.Portal.Updater.dll` | `5b7fe43cf2b85860c2be78ac9dbd58419b60e4c576db3345d9d94e1111d06935` | 4,096 |

生产 State（Debug/Release 非发布）SHA：

| 产物 | SHA-256 | 字节 |
| --- | --- | ---: |
| `<run>\artifacts\bin\HIS.Portal.State\debug\HIS.Portal.State.dll` | `c17af43cd396376bec340f3bb8315297320f71fe56b2b4e88f5be1d3dde4dd8b` | 129,024 |
| `<run>\artifacts\bin\HIS.Portal.State\release\HIS.Portal.State.dll` | `853c92e0be5b656eda36c2d186047d46a4651752b727949f241bb3f3196cd73d` | 124,416 |

---

## 6. 生产/测试构建隔离

字节扫描（Latin1 全文匹配类型名）：

| 产物 | `ICommitStepObserver` | `HIS.Portal.State.TestBuild` | 说明 |
| --- | --- | --- | --- |
| 生产 State Debug | **False** | False | 生产程序集无观察器 |
| 生产 State Release | **False** | False | 生产程序集无观察器 |
| 发布 `HIS.Portal.State.dll` | **False** | False | 发布产物无观察器 |
| `State.TestBuild` Debug | **True** | True | 唯一允许的测试观察器（阳性对照） |
| `State.TestBuild` Release | **True** | True | 唯一允许的测试观察器（阳性对照） |
| 发布 `HIS.Portal.Host.dll` | False | False | 无测试构建引用 |

发布目录（64 个文件）递归扫描：`TestDriver=0`、`TestBuild=0`、`PackageTool=0`、`HIS.Portal.Tests=0`、`Gates=0`、`xunit=0`、`fixture=0`、`.pfx=0`、`.snk=0`、`.cer=0`、`.key=0`。

说明：生产 State 字节中存在字符串 `HIS.Portal.TestDriver`，来源是程序集级 `InternalsVisibleTo("HIS.Portal.TestDriver")` 友元声明，不是 TestDriver 代码或观察器；发布目录中不存在任何 TestDriver/TestBuild/PackageTool 文件。

---

## 7. G1–G5 / DG-1 与负向门禁

### 7.1 正向（同一发布产物）

| 门禁 | 退出码 | Notes |
| --- | ---: | --- |
| G1 | 0 | `assetsFiles=18`（TestBuild 加入依赖图后比旧轮多 1；PASS） |
| G2 | 0 | `scannedManaged=47; legalNativeSkipped=3; unreadable=0` |
| G3 | 0 | 同上 |
| G4 | 0 | `scannedFiles=78; whitelistEntries=0` |
| G5 | 0 | `files=64` |
| DG-1 | 0 | `taskCount=43; slices=S0..S8` |

JSON：`<run>\gates\{G1..G5,DG-1}.json`；日志：`<run>\logs\gates-positive.log`。

### 7.2 负向（全部按预期拒绝）

| 套件 | 负例数 | 结果 | 期望 token |
| --- | ---: | --- | --- |
| 主套件 | 5 | 全部 exit=1，套件 exit=0 | `ForbiddenBusinessType`（G2/G3）、`ForbiddenBusinessString`（G4）、`ForbiddenPublish`（G5）、`DuplicateTaskId`（DG-1） |
| G1 assets | 6 | 全部 exit=1，套件 exit=0 | `ForbiddenProjectReference`、`DuplicateAssetsForProject`、`AssetsMissingForProject`、`ForbiddenTransitivePackage`、`GateReferenceOnlyFromHost`、`GateReferenceMetadataInvalid` |
| metadata | 6 | 全部 exit=1，套件 exit=0 | `NoAssemblies`、`CorruptPeImage`、`UnreadableAssembly`、`ExpectedProductionAssemblyMissing` |
| build/publish enforcement | 2 | G4 build exit=1、G5 publish exit=1，套件 exit=0 | `ForbiddenBusinessString`、`ForbiddenPublish` |

合计 **19 个负例**全部拒绝；enforcement 结束后临时源文件已删除（`residue=False`）。

---

## 8. 源码指纹与“未改源码”证明

- 覆盖范围：tracked + untracked 的 `src/`、`tests/`、`tools/`、`third_party/` 及根构建文件；排除 `docs/`、`artifacts/`、`bin/`、`obj/`、`.packages/`、二进制/测试产物。
- 文件数：**691**
- 聚合指纹（排序后 `相对路径<TAB>SHA256` 再 SHA-256）：`07253ecf3ef1574b05af0899815006a6a3be8f46f5f63829c1d0600573714cf1`
- 运行前文件：`<run>\source-fingerprint-before.{txt,json}`
- 运行后文件：`<run>\source-fingerprint-after.{txt,json}`
- 对比：**逐字节完全相同**（`identical=True`）；前后 `git status --porcelain` 均为 74 行且无差异；HEAD 仍为 `13631aa...`。
- 结论：本轮只运行验证，未修改生产/测试源码、项目文件、`HIS.Portal.slnx`、设计/ADR、策略或证据文档；Git 索引/暂存/仓储均未写。

---

## 9. 发现与处置（未改代码）

### 9.1 Release solution 构建把 `State.TestBuild` 放到 Debug

- 现象：`dotnet build HIS.Portal.slnx -c Release` 的日志显示
  `HIS.Portal.State.TestBuild -> ...\artifacts\bin\HIS.Portal.State.TestBuild\debug\...`；
  solution-only Release 365/365 虽通过，但 `Tests.State\release` 复制的是 Debug TestBuild。
- 直接构建 `tests\HIS.Portal.Tests.State -c Release` 时，TestBuild 正确输出到 `release`（已用独立 `probe-config` 复核）。
- 处置（仅验证命令，不改代码）：保留 solution-only Release 结果；显式构建测试工程 Release，再 `dotnet test solution -c Release --no-build` 重跑，最终 Release 365/365 使用 Release TestBuild（SHA `95c544...`）。
- 建议（不属于本轮只读范围）：集成者在后续变更中把 `tests/HIS.Portal.State.TestBuild` 纳入 solution 配置映射，或在测试工程 ProjectReference 上显式固定 `Configuration`；当前 PASS 不依赖该建议。

### 9.2 第一次 smoke 的前置条件失败

- 未预建空 store root → `store-root-present` 失败，exit 3；已归档 `self-test-missing-store.json`，预建后重跑 exit 0 / 83 required。非代码缺陷。

---

## 10. 边界与剩余风险（与 R2 一致）

1. **同用户并发对象替换未证明**：S1 最终清单检查到 `Directory.Move` 之间、S2 路径校验到实际 open/replace 之间仍有窗口；本轮 junction/路径测试是静态现场，不等同恶意同用户并发写者下的安全隔离。详见 R2 §二。
2. **S3 加载前必须重新验证实际包与文件**：不得把 `PackageImportResult.Imported=true` 或 staging 清单当作加载授权；S3 必须对实际将加载的包/文件重新验签与校验。
3. **格式/生产未冻结**：FG-3（D-CONF-01）、FG-4（D-CONF-02/03）仍 BLOCKED；RG-4/FG-7/D10（生产 PKI、ACL、真实断电、站点政策）仍未批准；本轮不构成生产发布或生产安全认证。
4. **非断电验收**：S2 为真实 `Process.Kill` + `Flush(true)`，不是掉电/卷拔出。
5. **非 S3/S5**：未实现 Runtime/ALC 加载、会话权限、Updater/Trial/route gate；S1 提案 01–05 未采纳。
6. **Release 配置边界**：`dotnet build solution -c Release` 单独执行时 TestBuild 落到 Debug（§9.1），最终 Release 验收使用显式 Release 测试构建；若后续要求“单条 solution Release 命令即满足 Release TestBuild”，需项目配置修正。
7. **本轮与 R2 独立**：R2 是连接器实读源码的复审 PASS（限非生产）；本轮是同一工作树的工程运行验证；两者不能互相替代。

---

## 11. 证据索引

`<run>` = `E:\HIS.Portal-S1-S2-Lab\r1-integration-20261110-235814`

| 内容 | 路径 |
| --- | --- |
| 本文件 | `docs/verification/S1-S2-R1-INTEGRATION-EVIDENCE.md` |
| ChatGPT R2 复审 | `docs/verification/S1-S2-CHATGPT-REVIEW-R2.md` |
| S1 R1 证据 | `docs/verification/S1-R1-EXECUTION-EVIDENCE.md` |
| S2 R1 证据 | `docs/verification/S2-R1-EXECUTION-EVIDENCE.md` |
| 历史统一集成证据 | `docs/verification/S1-S2-INTEGRATION-EVIDENCE.md` |
| restore/build/test 日志 | `<run>\logs\restore-solution.log`、`build-debug.log`、`build-release.log`、`test-debug.log`、`test-release.log`、`test-release-final.log` |
| TRX（Debug/Release） | `<run>\results\debug\*.trx`、`<run>\results\release\*.trx`、`<run>\results\release-solution-only\*.trx` |
| 向量 | `<run>\vectors\vectors-results.json`、`<run>\vectors\packages\*` |
| S2 store/握手 | `<run>\s2-stores\{debug,release,release-final}\`（各 81 store、9 handshake） |
| 发布产物 | `<run>\publish\host\`（64 文件） |
| smoke | `<run>\smoke\self-test.json`、`self-test-missing-store.json`、`<run>\smoke\*.png`、`<run>\smoke\diag\host.json` |
| 门禁 JSON/日志 | `<run>\gates\*.json`、`<run>\logs\gates-*.log` |
| 负向样本 | `<run>\gate-negative\`、`g1-assets\`、`metadata-negative\`、`enforce\` |
| NuGet 配置 | `<run>\NuGet.config` |
| 源码指纹 | `<run>\source-fingerprint-before.{txt,json}`、`<run>\source-fingerprint-after.{txt,json}` |
| Git 快照 | `<run>\git-status-before.txt`、`git-status-after.txt`、`git-diff-before.txt` |

---

## 12. 复跑

```powershell
$root='F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal'
$run='E:\HIS.Portal-S1-S2-Lab\r1-integration-<unique>'
$dotnet=Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
# NuGet：官方源 + 上述只读 fallback + <run>\nuget\packages
# 1) restore（无 StateTestHooks）  2) build Debug  3) test Debug
# 4) build Release  5) build tests.state -c Release  6) test Release
# 7) PackageTool vectors  8) restore Host -r win-x64  9) publish Host -o <run>\publish\host
# 10) 预建空 <run>\smoke\store 后运行 Host --no-plugins --self-test
# 11) run-gates + 四个负向套件
```

期望：Debug 365/365、Release 365/365、向量 49/49、六切点、smoke 83 required / 0 fail、G1–G5/DG-1 与 19 个负例 PASS、源码指纹前后一致。
