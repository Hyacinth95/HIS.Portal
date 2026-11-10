# S1 插件 SDK、包签名与安全导入 — 执行证据（P2-020～P2-033）

- 工作区：`F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal`
- 基线 HEAD：`13631aa37182ab5c1646d263ddfdf0ee111bf8eb`
- 实施与唯一验收运行：2026-11-10（Asia/Shanghai）
- 运行环境：Windows 10.0.22621 / x64；用户级 .NET SDK `10.0.403`（`%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`）
- 结论：**S1 工程实现完成，144/144 测试、45/45 验签向量通过，全部命令退出码符合预期。**
- 状态边界：这是 **S1 工程验收**，不是格式冻结、不是 FG-4/RG-4 批准、不是生产发布。包/信任格式仍未冻结，生产 PKI 仍未建立。

> 本轮没有执行任何 `git add/commit/push/stash/reset`、没有切换分支、没有清理他人文件、没有创建 GitHub issue、没有实现 S3/S5、没有把测试工程注册进 `HIS.Portal.slnx`。S0 壳与 Host 保持不接线。

---

## 1. 逐 ID 结论（PASS / FAIL / BLOCKED）

| ID | 交付 | 状态 | 直接证据 |
| --- | --- | --- | --- |
| P2-020 | SDK 契约 v0（Manifest/Plugin/Page/Session/Capability/Error/PageKey，纯 BCL） | **PASS** | `SdkContractTests` 19 例；`HIS.Portal.SDK.dll` 引用程序集断言无 Avalonia/Host/Runtime/Packaging |
| P2-021 | UI.Avalonia 页面工厂契约（返回未挂载 `Control`） | **PASS** | `AvaloniaPageFactoryTests` 4 例：测试程序集独立实现 `IAvaloniaPluginPageFactory`（等价于独立插件编译面），断言 `TopLevel.GetTopLevel(control) == null`、`Parent == null`、非 `Window` |
| P2-022 | ManifestValidator 与严格负例 | **PASS** | `ManifestValidatorTests` 43 例（未知字段、`x-` 诊断、路径/版本/路由/依赖/环） |
| P2-030 | 测试 PKI、PackageTool、≥9 类验签向量 | **PASS** | 45/45 向量；`tools/HIS.Portal.PackageTool`；`vectors.json`/`vectors-results.json` |
| P2-031 | 官方 NuGet Author CMS/内容完整性、内部根/用途、SPKI SHA256/keyId | **PASS** | 官方 `NuGet.Packaging` 签名与 `ValidateIntegrityAsync`；`TrustPolicyTests` 20 例；向量 `valid/bad-signature/content-tampered/rogue-root/other-publisher/expired` |
| P2-032 | 撤销与可信时间注入 | **PASS** | 向量 `revoked/keyid-revoked/packagehash-revoked/revocation-missing/revocation-signature-invalid/revocation-expired/revocation-generated-future/revocation-sequence-rollback/trust-*/clock-*`；`TrustPolicyTests` 时钟/序列边界用例 |
| P2-033 | 安全解包与导入（staging→发布） | **PASS** | `SafeExtractionTests` 28 例 + `PackageImporterTests` 13 例 + 12 个容器级向量；TOCTOU/目标已存在/半成品清理/重解析点 |

> 生产政策相关项（生产 PKI/HSM、撤销分发、ACL、真实断电、站点离线宽限）不在 S1 完成范围，仍为 **BLOCKED / RG-4**，本轮未做任何“已冻结/已签发”声明。

---

## 2. 复跑方式

```powershell
$root = 'F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal'
pwsh -NoProfile -ExecutionPolicy Bypass -File "$root\tests\HIS.Portal.Tests.Packaging\run-s1-verification.ps1"
```

脚本行为：

1. 在 `F:\HIS.Portal-S1-S2-Lab\S1\run-<timestamp>-<random>` 创建**唯一**运行目录，已存在则拒绝复用。
2. 在该目录内生成独立 `NuGet.config`：官方 `nuget.org` 源 + 独立 `globalPackagesFolder`；`F:\nuget\.nuget\packages` 仅作只读 fallback。
3. `dotnet restore/build/test` 全部使用同一独立 `-p:ArtifactsPath=<run>\artifacts` 与 `-p:Platform=x64`，不与他会话输出碰撞。
4. 运行 `PackageTool vectors`，再逐一执行 `gen-pki/pack/sign/verify/import` 命令（含一个**预期拒绝**的 `verify`）。
5. 汇总 TRX 与向量 JSON，写 `<run>\summary.json`；任一步失败或测试失败 → 退出码 1。

本轮实际命令与退出码：

| 步骤 | 命令 | 退出码 | 期望 |
| --- | --- | --- | --- |
| restore | `dotnet restore tests\HIS.Portal.Tests.Packaging\…csproj --configfile <run>\nuget\NuGet.config -p:RestorePackagesPath=<run>\nuget\packages -p:ArtifactsPath=<run>\artifacts` | 0 | 0 |
| build | `dotnet build … --no-restore --configuration Debug -p:Platform=x64 -p:ArtifactsPath=<run>\artifacts` | 0 | 0 |
| test | `dotnet test … --no-build --no-restore --logger trx --results-directory <run>\trx` | 0 | 0 |
| vectors | `dotnet <run>\artifacts\bin\HIS.Portal.PackageTool\debug\HIS.Portal.PackageTool.dll vectors --out <run>\vectors` | 0 | 0 |
| cli-gen-pki | `PackageTool gen-pki --out <run>\cli\pki` | 0 | 0 |
| cli-pack | `PackageTool pack --manifest … --payload … --out …` | 0 | 0 |
| cli-sign | `PackageTool sign --in … --out … --pfx allowed.pfx --issuer-cer root.cer` | 0 | 0 |
| cli-verify-signed | `PackageTool verify --package signed.nupkg --pki … --allow sample.neutral` | 0 | 0（接受） |
| cli-verify-unsigned | 同一命令，包未签名 | **1** | 1（预期拒绝） |
| cli-import | `PackageTool import --package signed.nupkg --store … --allow sample.neutral` | 0 | 0 |

**唯一验收运行目录（原始输出全部在此）**

```text
F:\HIS.Portal-S1-S2-Lab\S1\run-20261110-181336-6d2dda\
  summary.json                              ← 汇总（测试数、向量数、步骤退出码、隔离路径）
  logs\restore.log build.log test.log vectors.log cli-*.log
  trx\s1-packaging.trx                      ← xunit TRX（144 结果）
  vectors\vectors.json                      ← 向量清单 + 测试 PKI 公钥信息
  vectors\vectors-results.json              ← 45 条逐向量决策/原因码/包哈希/证书链
  vectors\packages\*.nupkg                  ← 45 个向量包
  test-lab\suite\…                           ← 测试内共享 PKI 与 45 个向量包
  test-lab\cases\…                           ← 解包/导入用例的实际目录与清理结果
  artifacts\…                                ← 独立构建产物（含 PackageTool）
  cli\pki\… cli\verify-signed.json cli\verify-unsigned.json cli\store\…
  nuget\NuGet.config nuget\packages\…        ← 独立还原配置与缓存
```

无仓库内构建输出：所有 `bin/obj/artifacts/packages` 均落在上述隔离目录。

---

## 3. 测试与向量总览

```text
tests total=144 passed=144 failed=0 skipped=0
vectors total=45 pass=45 fail=0
```

| 测试类 | 数量 | 覆盖 |
| --- | ---: | --- |
| `ManifestValidatorTests` | 43 | P2-022 |
| `SdkContractTests` | 19 | P2-020 |
| `AvaloniaPageFactoryTests` | 4 | P2-021 |
| `PackageVectorTests` | 17 | P2-030/031/032/033（向量结果断言、包哈希、签名者、文件哈希） |
| `TrustPolicyTests` | 20 | P2-031/032（信任/撤销文档、detached CMS、SPKI/keyId、EKU、时钟/序列边界） |
| `SafeExtractionTests` | 28 | P2-033（路径/链接/配额/哈希/清理） |
| `PackageImporterTests` | 13 | P2-033（布局、目标已存在、半成品、TOCTOU、重解析点、事务 ID） |
| **合计** | **144** | |

依赖来源（可复核）：

- 新增包仅 `NuGet.Packaging 7.9.0`（PLAN-1 已验证的固定版本），按仓库 `NuGet.config` 的官方 `nuget.org` 源还原到**本轮独立缓存** `run-…\nuget\packages`。
- `System.Security.Cryptography.Pkcs 8.0.1`、`Avalonia 12.1.2`、`xunit 2.9.3`、`xunit.runner.visualstudio 3.1.5`、`Microsoft.NET.Test.Sdk 18.0.1` 取自只读归档 `F:\nuget\.nuget\packages`（未写入、未改动）。
- 未引入任何新包源、未修改 `F:\nuget`、未降低版本。

---

## 4. 变更清单（仅 S1 独占路径）

已存在文件（修改）：

- `src/HIS.Portal.SDK/HIS.Portal.SDK.csproj`（S1 版本号/说明；无新增引用）
- `src/HIS.Portal.UI.Avalonia/HIS.Portal.UI.Avalonia.csproj`
- `src/HIS.Portal.Packaging/HIS.Portal.Packaging.csproj`（`NuGet.Packaging 7.9.0` + `System.Security.Cryptography.Pkcs 8.0.1`）

删除的 S0 占位：

- `src/HIS.Portal.UI.Avalonia/AvaloniaLayer.cs`
- `src/HIS.Portal.Packaging/PackagingLayer.cs`

新增（全部在授权目录内）：

```text
src/HIS.Portal.SDK/
  Manifest/PluginManifest.cs PortalVersion.cs ManifestSyntax.cs ManifestJson.cs
           ManifestValidationResult.cs ManifestValidator.cs
  Plugins/PluginContracts.cs IPluginPage.cs
  Sessions/SessionContracts.cs
  Capabilities/CapabilityName.cs
  Errors/PluginError.cs
src/HIS.Portal.UI.Avalonia/IAvaloniaPluginPageFactory.cs
src/HIS.Portal.Packaging/
  PackageVerifier.cs
  Contracts/PackageContracts.cs PackagePolicy.cs
  Trust/TrustDocuments.cs DetachedCms.cs TrustMaterial.cs TimeProviders.cs
  Verification/NuGetSignatureReader.cs
  Extraction/PackageArchiveInspector.cs SafePackageExtractor.cs PackageImporter.cs
tools/HIS.Portal.PackageTool/
  HIS.Portal.PackageTool.csproj Program.cs TestPki.cs PackageFactory.cs VectorSuite.cs TrustJson.cs
tests/HIS.Portal.Tests.Packaging/
  HIS.Portal.Tests.Packaging.csproj xunit.runner.json GlobalUsings.cs TestLab.cs
  ManifestValidatorTests.cs SdkContractTests.cs AvaloniaPageFactoryTests.cs PackageVectorTests.cs
  TrustPolicyTests.cs SafeExtractionTests.cs PackageImporterTests.cs run-s1-verification.ps1
docs/verification/S1-EXECUTION-EVIDENCE.md
```

规模：41 个源文件、约 7,400 行（含测试与脚本）。

**未修改的公共/他人文件（已核对 `git status`）**：

- `HIS.Portal.slnx`、`Directory.Build.props`、`NuGet.config`、`NuGet.offline.config`、`tools/gates/**`
- `src/HIS.Portal.SDK.Packaging/**`（公共契约区，`PackageIdentity` 原样复用）
- `src/HIS.Portal.State/**`、`tests/HIS.Portal.TestDriver/**`、`docs/verification/S2-EXECUTION-EVIDENCE.md`（S2 会话并行产出）
- S0 壳/Host/Runtime/Updater 未接线

---

## 5. 公共边界提案（未自行改公共文件）

以下类型当前位于 S1 独占的 `HIS.Portal.Packaging`，语义稳定后建议由集成者提升到 `src/HIS.Portal.SDK.Packaging`（`docs/architecture/portal-platform-implementation-design.md` §4.5/§6.1.4 已把它们列为宿主/更新器端口）：

| 提案 | 内容 | 影响 |
| --- | --- | --- |
| **S1-PROP-01** | `PackageVerificationRequest/Result`、`SignerIdentity`、`VerifiedPackage`、`PackageImportResult`、`IPackageVerifier`、`IPackageImporter`、`PackagePolicy`、`IInstallPolicy`、`IDependencyCatalog`、`ITimeProvider`、`IVerificationClockHighWater` 及 trust/revocation DTO | Updater/Runtime 将来只依赖端口；本轮不修改公共程序集 |
| **S1-PROP-02** | `PackageIdentity.PackageHash` 规范形式定为 `sha256:<64 位小写 hex>`（对包字节整体做 SHA-256） | 现有三字段类型不变；`IsComplete` 仍是“非空”，不是安全证明 |
| **S1-PROP-03** | `TrustMaterial` 的 `TrustSequenceHighWater`/`RevocationSequenceHighWater` 与 `IVerificationClockHighWater` 需由 S2 权威 store（`store.meta.json`）提供 | S2/Updater 注入；S1 不自建状态 |
| **S1-PROP-04** | 真实宿主的 `HostCompatibility`（宿主版本/SDK apiVersion/framework/rid）与安装允许列表策略 | 当前测试值 `0.1.0 / 1.0 / net10.0 / win-x64` |
| **S1-PROP-05** | `IPluginTrial`/`ITrialPluginContext` 仅声明，按设计在 FG-5 前不冻结 | 不写入“已冻结 ABI” |

未决设计项仍按设计保持开放：D-CONF-02（证书指纹/SPKI）、D-CONF-03（Updater→SDK.Packaging 方向）、FG-4（包/信任格式冻结）、RG-4（生产 PKI/部署）。

---

## 6. 设计符合性：§6.1.4 固定顺序 → 代码入口

| # | 设计步骤 | 实现入口 | 通过/失败码 |
| --- | --- | --- | --- |
| 1 | 容器预检（长度/扩展名/结构，不解压） | `PackageArchiveInspector.Inspect` | `PackageInvalid` / `PackageTooLarge` |
| 2 | Author 签名存在性 | `NuGetSignatureReader` + `PrimarySignature.Type` | `Unsigned` / `RepositoryOnlySignature` |
| 3 | CMS 密码学校验 | `SignedCms.CheckSignature(verifySignatureOnly)` | `SignatureInvalid` |
| 4 | 内容完整性 + 全文件清单 | `ValidateIntegrityAsync` + `ComputePayloadHashes` | `IntegrityInvalid` |
| 5 | 内部链（`CustomRootTrust`，仅进程内锚） | `ChainTrustEvaluator.Evaluate` | `ChainUntrusted` |
| 6 | 发布者 pin（SPKI/keyId，Active/Next；Retired 仅保留版本） | `PackageVerifier.MatchPublisher` | `PinMismatch` / `KeyRetired` |
| 7 | 证书时间 | `signer.NotBefore/NotAfter` vs 注入时钟 | `CertificateTimeInvalid` |
| 8 | 撤销（keyId/serial/packageHash，签名、缺失、过期、序列回退） | `FindRevocationEntry` + `TrustMaterial.RevocationSignatureValid` | `RevocationKnown` / `RevocationMissing` / `RevocationStale` |
| 9 | 信任/撤销配置新鲜度与序列高水位 | `PackageVerifier` 步骤 9 + `MatchPublisher` | `TrustMissing` / `TrustStale` |
| 10 | Manifest schema（未知字段/路径/版本/路由/依赖） | `ManifestValidator.Validate` | `ManifestInvalid` |
| 11 | 宿主/SDK/RID | `IsHostCompatible` | `HostOrSdkIncompatible` |
| 12 | 依赖可解析、范围满足、无环 | `IDependencyCatalog` + `HasDependencyCycle` | `DependencyMissing` / `DependencyCycle` |
| 13 | 站点策略（安装允许、版本/降级） | `IInstallPolicy` | `PolicyDenied` |
| 14 | 安全解包 | `SafePackageExtractor`（仅 `PackageImporter` 调用） | `UnsafePath` / `PackageTooLarge` / `UnpackFailed` |
| 15 | 解包后复读（Manifest/哈希一致） | `PackageImporter.CompareExtracted` | `ManifestMismatch` / `IntegrityInvalid` |

关键不变量：

- **先验证后解包**：`PackageVerifier` 不写盘；`PackageImporter.ImportAsync` 只接受 `VerifiedPackage`，其构造函数为 `internal`，外部无法伪造“已验包”。
- **同一不可变字节**：验证时一次性读入 `byte[]` 并计算 `sha256:`；`VerifiedPackage.Bytes` 为只读视图，导入使用同一缓冲区（TOCTOU 用例：验证后替换磁盘上的包，导入仍按已验字节落盘）。
- **失败无半版本**：解包只在 `<version>.tmp-<txnId>`；失败清理；成功用同卷 `Directory.Move` 原子改名；目标版本目录已存在时 `TargetVersionExists` 且不改动既有目录。

---

## 7. 预置安全/故障用例 → 实际覆盖

| 预置用例 | 覆盖位置 | 结果 |
| --- | --- | --- |
| 绝对路径 / 盘符 / UNC | 向量 `absolute-entry`/`drive-entry`/`unc-entry`；`SafeExtractionTests` 同名 Theory | 拒绝 |
| 穿越路径（`..`） | 向量 `traversal-entry`；manifest `../escape`；extractor Theory | 拒绝 |
| 混合斜杠 | 向量 `mixed-slash-entry`；extractor `lib\net10.0\…` | 拒绝 |
| ADS 冒号 | 向量 `ads-entry`；extractor `lib/evil.dll:stream` | 拒绝 |
| Windows 保留名 | 向量 `reserved-name-entry`（`lib/CON`）；extractor `CON/NUL.dll/COM1` | 拒绝 |
| 尾随空格/点 | extractor `lib/trailing.`、`lib/trailing␠` | 拒绝 |
| 符号链接 | extractor：ZIP Unix 符号链接属性；Windows 重解析属性 | 拒绝 |
| 重解析点（目录联接） | extractor 目标为 junction；importer `plugins/<id>` 为 junction | 拒绝，未穿透写 |
| 大小写重复 | 向量 `duplicate-case-entry`；extractor 同名不同大小写 | 拒绝 |
| 超长路径 | extractor 250 字符段（>240 上限） | 拒绝 |
| 超深目录 | extractor 33 段（>32 上限） | 拒绝 |
| 超文件数 | extractor `MaxFiles=3` + 5 文件 | 拒绝（`PackageTooLarge`） |
| 超解压大小 | 向量 `zip-bomb`；extractor `MaxExpandedBytes=1MB` + 2MB | 拒绝（`PackageTooLarge`） |
| 超解压比 | extractor `MaxCompressionRatio=2` + 1MB 全零 | 拒绝（`PackageTooLarge`） |
| 可执行/安装脚本 | 向量 `install-script-entry`；extractor `tools/install.ps1` | 拒绝 |
| 宿主共享程序集 | 向量 `shared-assembly-entry`；extractor `HIS.Portal.SDK.dll` | 拒绝 |
| 无 Manifest | 向量 `no-manifest`；extractor 无 `manifest.json` | 拒绝 |
| Manifest/文件哈希不一致 | 向量 `content-tampered`（`IntegrityInvalid`）；`PackageVectorTests` Manifest 哈希一致；导入后复读比较 | 拒绝/一致 |
| 目标已有版本 | `PackageImporterTests` 二次导入 | `TargetVersionExists`，原目录哈希不变 |
| 半成品清理 | 失败解包后目录不存在；遗留 `.tmp-` 被替换而非改名 | 通过 |
| 验签前不解包 | 拒绝结果 `Package == null`；`VerifiedPackage` 内部构造 | 通过 |
| 撤销/时间注入 | 向量 12 条 + `TrustPolicyTests` 时钟容差/序列边界 | 通过 |

### 验签向量（45/45 PASS）

必须的九类：合法 `valid`；无签名 `unsigned`；坏签名 `bad-signature`；篡改 `content-tampered`；非允许 `other-publisher`；撤销 `revoked`（另含 `keyid-revoked`、`packagehash-revoked`）；过期 `expired`；撤销过期 `revocation-stale`（另含 `revocation-expired`）；伪根 `rogue-root`。

完整决策表（`Expected | Decision | Reason`）：

```text
valid                        ACCEPT ACCEPT -
x-extension                  ACCEPT ACCEPT -
unsigned                     REJECT REJECT Unsigned
bad-signature                REJECT REJECT SignatureInvalid
content-tampered             REJECT REJECT IntegrityInvalid
other-publisher              REJECT REJECT PinMismatch
revoked                      REJECT REJECT RevocationKnown
expired                      REJECT REJECT CertificateTimeInvalid
revocation-stale             REJECT REJECT RevocationStale
rogue-root                   REJECT REJECT ChainUntrusted
retired-key                  REJECT REJECT KeyRetired
retained-retired             ACCEPT ACCEPT -
manifest-invalid             REJECT REJECT ManifestInvalid
manifest-traversal           REJECT REJECT ManifestInvalid
host-incompatible            REJECT REJECT HostOrSdkIncompatible
dependency-missing           REJECT REJECT DependencyMissing
dependency-cycle             REJECT REJECT DependencyCycle
policy-denied                REJECT REJECT PolicyDenied
policy-missing               REJECT REJECT PolicyDenied
downgrade-denied             REJECT REJECT PolicyDenied
keyid-revoked                REJECT REJECT RevocationKnown
packagehash-revoked          REJECT REJECT RevocationKnown
revocation-missing           REJECT REJECT RevocationMissing
revocation-signature-invalid REJECT REJECT RevocationMissing
revocation-expired           REJECT REJECT RevocationStale
revocation-generated-future  REJECT REJECT RevocationStale
revocation-sequence-rollback REJECT REJECT RevocationStale
trust-sequence-rollback      REJECT REJECT TrustStale
trust-expired                REJECT REJECT TrustStale
trust-signature-invalid      REJECT REJECT TrustStale
trust-missing                REJECT REJECT TrustMissing
clock-rollback               REJECT REJECT ClockRollback
clock-invalid                REJECT REJECT ClockInvalid
traversal-entry              REJECT REJECT PackageInvalid
absolute-entry               REJECT REJECT PackageInvalid
drive-entry                  REJECT REJECT PackageInvalid
unc-entry                    REJECT REJECT PackageInvalid
mixed-slash-entry            REJECT REJECT PackageInvalid
ads-entry                    REJECT REJECT PackageInvalid
reserved-name-entry          REJECT REJECT PackageInvalid
duplicate-case-entry         REJECT REJECT PackageInvalid
install-script-entry         REJECT REJECT PackageInvalid
shared-assembly-entry        REJECT REJECT PackageInvalid
no-manifest                  REJECT REJECT PackageInvalid
zip-bomb                     REJECT REJECT PackageTooLarge
```

---

## 8. 限制与未验证项（必须随结论引用）

1. **测试 PKI 仅隔离目录**：根/发布者私钥、PFX、trust/revocation 文档都生成在 `F:\HIS.Portal-S1-S2-Lab\S1` 运行目录；未写 OS 证书库、未安装信任锚、未访问 CA/OCSP/CRL/TSA，测试材料不在客户端发布路径。
2. **不是生产 PKI**：没有生产根/中间/发布者证书、HSM、真实撤销分发（P2-102 仍 BLOCKED / RG-4）。
3. **无 RFC3161 时间戳**：过期/撤销过期/序列回退/时钟回拨全部通过注入时钟模拟；没有真实推进墙钟，也不代表“时间戳有效性”。
4. **无离线宽限策略**：`IOfflineGracePolicy` 属 S6/P2-080；本轮未实现“已激活版本在宽限期内继续”。
5. **撤销表是测试签名表**，不是生产 OCSP/CRL；`keyId/serial/packageHash` 三种条目已覆盖，但没有真实分发链路。
6. **无真实断电验收**：导入使用同卷原子改名与 `WriteThrough`，但不构成掉电一致性证明（P2-101 仍 BLOCKED）。
7. **仓库 countersignature 未做向量**：代码按 `PrimarySignature.Type` 区分 Author/Repository，`RepositoryOnlySignature` 路径存在；用官方 API 造“仅仓库签名”包需要仓库签名上下文，本轮未纳入前置九类，已在此登记。
8. **解包后哈希复读无法从外部对抗性触发**：`VerifiedPackage` 构造函数为 `internal`，外部无法伪造；该比较逻辑通过“提取文件哈希 == 已验证文件哈希”“Manifest 哈希一致”用例与代码审查覆盖，未单独构造伪造已验包（这是有意的封装边界）。
9. **ZIP 炸弹用例规模**：向量用 3 MB 载荷 + 1 MB 策略触发超限，解压比用例用 1 MB 全零 + 比例 2；默认测试配额仍为 100 MB/250 MB/5 000（生产值待评审）。
10. **仅 Windows x64 / 本地 NTFS**：本环境无文件符号链接权限，重解析点用 NTFS 目录联接（junction）验证；未验证网络文件系统、多会话、RDP、生产规模并发。
11. **内存占用**：为消除 TOCTOU，验证一次性把包读入内存（上限 100 MB）；更大包需改“锁定句柄 + 哈希复核”策略，属后续评审。
12. **未接线 Host**：S0 壳不加载插件、不创建业务窗口；S1 只交付 SDK/UI 契约、验证器、工具与导入，不做 S3/S5。
13. **未注册解决方案**：`HIS.Portal.slnx`、公共 Gates、公共配置由集成者统一修改；本轮只验证自有工程。

---

## 9. 实现期间发现（供集成者/评审复核）

1. **NuGet 7.9 `SigningUtility.SignAsync` 在 `await` 返回后仍持有输出文件句柄**，同进程立即读取失败（重试 30 s 仍被占用）。因此 `PackageTool` 用自身 `sign-worker` 子进程完成官方签名，子进程退出后再读包；签名格式仍是官方 NuGet Author CMS，不是手写 CMS。
2. **`.signature.p7s` 必须以“存储（不压缩）”方式写入**：重打包时若压缩该条目，`PackageArchiveReader` 报 “central directory header field 'compression method' has an invalid value (8)” 并把签名判为不可读。工具的 ZIP 重写器对该条目保留 `NoCompression`。
3. **`PrimarySignature.Type` 在签名不可读时为 `Unknown`**：已映射为 `SignatureInvalid`；只有“可读且明确为 Repository”才返回 `RepositoryOnlySignature`，避免把坏签名误报成仓库签名。
4. **`X509Chain.Build` 对过期证书返回 `false` + 仅 `NotTimeValid`**：链评估只把 `NotTimeValid` 以外的状态视为不可信，从而让稳定原因码 `CertificateTimeInvalid` 生效（与设计第 7 步分离一致）。
5. **trust.json/revocation.json 是 camelCase**：早期 DTO 用 PascalCase 导致文档绑定为空且“无根锚”，被 `valid` 向量立即暴露；已改为显式 `JsonPropertyName`（仍拒绝未知成员）。
6. **发布者 pin 的 Active/Next 有效期不与证书时间重复检查**：否则过期证书会先被报成 `KeyRetired`，遮蔽设计的 `CertificateTimeInvalid`；Retired 仍保留保留窗口检查。
7. **watch 到 S2 会话并行文件**（`src/HIS.Portal.State/**` 等）：本轮未读写其内容、未与其冲突；S1 只在自己路径内新增/修改文件。

---

## 10. 自查记录

- **设计顺序**：逐条核对 §6.1.4 的 1–15 步（见 §6 映射表）；1–13 全部失败关闭，14/15 只在 `VerifiedPackage` 上执行。
- **负例为“拒绝”而非“忽略”**：未知 Manifest 字段、`x-` 之外的字段、重复 JSON 属性、大小写路由重复、自依赖/依赖环、绝对/穿越/UNC/盘符/ADS/保留名/尾随点、超长/超深/超量/超比、脚本、共享程序集、链接/重解析点全部有独立断言或向量。
- **九类验签向量**逐个断言 PASS（`PackageVectorTests.Required_vector_class_passes` 覆盖 9 个 ID）。
- **格式冻结/生产发布分离**：文件与证据中未出现“已冻结”“已签发”“生产可用”；FG-4/RG-4 明确未达成。
- **G4 业务字符串规则自查**（未运行公共 Gate，由集成者统一执行）：对 `src/HIS.Portal.SDK|UI.Avalonia|SDK.Packaging|Packaging` 按 G4 模式（`Oracle`、`OraOLEDB`、`Data Source=`、`User Id=`、`Password=`、`VisitRecord`、`IVisitRepository`、`DemoModuleFactory`、`PageKind`、`VisitList`、`VisitDetail`、`WebDemo`、`HIS.Portal.App`、`HIS.Portal.Modules`、`HIS.Plugins` 及中文业务词）扫描，**0 命中**。
- **公共文件未改**：`git status` 确认 `HIS.Portal.slnx`、`Directory.Build.props`、`NuGet.config`、`NuGet.offline.config`、`tools/gates/**`、`src/HIS.Portal.SDK.Packaging/**` 均无变更。
- **未跟踪文件保留**：未删除/覆盖任何既有未跟踪文件；S0 证据、实验目录、S2 证据原样保留。
- **未执行禁止操作**：无 add/commit/push/stash/reset/clean/切分支；无 GitHub issue；无 S3/S5 实现。

---

## 11. 原始输出索引（本轮唯一运行）

| 证据 | 路径 |
| --- | --- |
| 汇总 JSON | `F:\HIS.Portal-S1-S2-Lab\S1\run-20261110-181336-6d2dda\summary.json` |
| 恢复日志 | `…\logs\restore.log` |
| 构建日志 | `…\logs\build.log` |
| 测试日志（144 例） | `…\logs\test.log` |
| TRX | `…\trx\s1-packaging.trx` |
| 向量清单 | `…\vectors\vectors.json` |
| 向量结果（45 条） | `…\vectors\vectors-results.json` |
| 向量日志 | `…\logs\vectors.log` |
| 向量包（45 个） | `…\vectors\packages\*.nupkg` |
| CLI 各步骤日志 | `…\logs\cli-gen-pki.log cli-pack.log cli-sign.log cli-verify-signed.log cli-verify-unsigned.log cli-import.log` |
| CLI 验证结果 | `…\cli\verify-signed.json`、`…\cli\verify-unsigned.json` |
| CLI 导入布局 | `…\cli\store\plugins\sample.neutral\versions\1.0.0\…` |
| 测试临时用例目录 | `…\test-lab\cases\…`（45 个目录，含成功/拒绝后的清理结果） |
| 构建产物 | `…\artifacts\bin\…` |
| 独立 NuGet 配置/缓存 | `…\nuget\NuGet.config`、`…\nuget\packages\` |

> 说明：`…` 均指 `F:\HIS.Portal-S1-S2-Lab\S1\run-20261110-181336-6d2dda`。该目录是本轮**唯一**验收运行；此前同名试验目录（`run-…-a3a289`、`run-…-57aa90` 等）为开发迭代过程，仅作历史，不作为证据。

---

## 12. 交接给集成者的待办

1. 评审 S1-PROP-01…05 后再决定是否提升端口到 `src/HIS.Portal.SDK.Packaging`（本轮未改公共文件）。
2. 在 `HIS.Portal.slnx` 注册 `src/HIS.Portal.Packaging`（已存在）、`tools/HIS.Portal.PackageTool`、`tests/HIS.Portal.Tests.Packaging`（本轮刻意未注册）。
3. 统一验收时重跑 `tests/HIS.Portal.Tests.Packaging/run-s1-verification.ps1`，并把 G1–G5/DG-1 与 S0 的 87/83 基线一起作为回归条件。
4. 生产 PKI、撤销分发、离线宽限、ACL/安装、真实断电仍按 RG-4/FG-7 另行审批；S1 未、也不能签发这些结论。
