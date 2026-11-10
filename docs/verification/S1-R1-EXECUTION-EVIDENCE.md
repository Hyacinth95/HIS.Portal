# HIS.Portal S1 R1｜信任、包身份与安全导入修复｜执行证据

- 日期：2026-11-10（Asia/Shanghai）
- 基线 HEAD：`13631aa37182ab5c1646d263ddfdf0ee111bf8eb`
- 工作区：`F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal`
- 环境：Windows 10.0.22621 / x64；用户级 .NET SDK **10.0.403**；PowerShell 7
- 官方复跑运行目录：`F:\HIS.Portal-S1-S2-Lab\S1-R1\run-r1-20261110-232555`
- 红测运行目录：`F:\HIS.Portal-S1-S2-Lab\S1-R1-red-20261110-220319`
- 结论：**R1-01/03/04/05/06 与 Codex S1 四项全部修复；182/182 测试通过，49/49 向量通过（原 45 + 新增 4），CLI 10 步全部符合预期，退出码 0。**
- 边界：只修 S1 所有权范围（`src/HIS.Portal.Packaging`、`src/HIS.Portal.SDK`、`src/HIS.Portal.UI.Avalonia`、`tools/HIS.Portal.PackageTool`、`tests/HIS.Portal.Tests.Packaging`，新增本证据）。未改 Host/App/`SDK.Packaging` 公共契约、设计/ADR、正式策略、S3/S5；未提交/暂存/推送/清理；未写只读归档。

---

## 1. 红绿证据（先复现，后修复）

修复前先在未改代码上运行新增反例：`S1R1RedTests` 8 个用例 **8/8 FAIL**，退出码 1，TRX：

`F:\HIS.Portal-S1-S2-Lab\S1-R1-red-20261110-220319\trx\r1-red.trx`

| 反例（修复前全部失败） | 复现的原问题 |
| --- | --- |
| `R1_01_trust_document_with_mismatched_keyid_and_spki_is_rejected` | keyId(A) + spki(B) 的已签 trust.json 被接受 |
| `R1_01_issuer_record_with_mismatched_certificate_is_rejected` | issuer 记录与所带证书公钥不一致仍被接受 |
| `R1_role_publisher_leaf_cannot_sign_trust_document` | 普通发布者叶证书（Code Signing EKU）可签 trust.json |
| `R1_role_publisher_leaf_cannot_sign_revocation_document` | 普通发布者叶证书可签 revocation.json |
| `R1_05_store_parent_junction_is_not_written_through` | store 根上级 junction 被写入（`Imported=True`，越界落盘） |
| `R1_06_nuspec_identity_mismatch_is_rejected` | nuspec id 与 manifest id 不一致仍被接受 |
| `R1_contract_verified_package_is_not_mutable_through_public_surface` | `Files`/manifest 集合可被转回 `List<T>` |
| `R1_contract_readonly_memory_exposes_no_backing_array` | `Bytes` 暴露 `ReadOnlyMemory<byte>`，可 `MemoryMarshal.TryGetArray` 取底层数组 |

修复后同一批用例在完整套件中全部通过；最终完整套件 **182/182**：

- 官方运行：`...\run-r1-20261110-232555\trx\s1-packaging.trx`（`total=182 failed=0`）
- 进程内中间绿跑（保留用于观察修复收敛）：`...\S1-R1-red-20261110-220319\trx\r1-green15.trx`（182/182）
- 原始日志：`...\S1-R1-red-20261110-220319\logs\test-green15.log`

---

## 2. R1-01｜发布者 keyId/SPKI 绑定

### 修复

| 位置 | 改动 |
| --- | --- |
| `src/HIS.Portal.Packaging/Trust/TrustDocuments.cs` | 新增 `TryDecodeKeyIdHash` / `KeyIdMatchesSpki`：`keyId` 的 base64url 32 字节必须等于 `spkiSha256` 的十六进制字节（固定时间比较）。trust.json 的 **publisher** 与 **issuer** 条目在解析期都必须满足该派生关系；issuer 还必须满足“记录 spki = 证书实际 SPKI”且证书为 CA（BasicConstraints CA=true，KeyUsage 含 KeyCertSign）。 |
| `src/HIS.Portal.Packaging/PackageVerifier.cs` | `MatchPublisher` 从 `keyId OR spki` 改为 **`keyId AND spki` 必须同时命中同一条目**。 |
| `src/HIS.Portal.Packaging/Trust/TrustMaterial.cs` | 锚点加载要求为 CA 证书；issuer 证书按记录 spki 精确比较。 |

### 测试

- `S1R1RedTests.R1_01_trust_document_with_mismatched_keyid_and_spki_is_rejected`
- `S1R1RedTests.R1_01_issuer_record_with_mismatched_certificate_is_rejected`
- `S1R1TrustTests.Anchor_that_is_not_a_ca_is_rejected`
- 既有 `other-publisher` 向量（不同密钥 → `PinMismatch`）与 `valid` 向量（完全一致 → 接受）继续通过。

**结果：PASS。** 不一致的文档在解析期即被拒绝（`TrustStale`），匹配期要求双值一致。

---

## 3. 文档角色授权（Codex Spec：trust/revocation 签发者）

### 修复

`src/HIS.Portal.Packaging/Trust/TrustMaterial.cs` 重写加载顺序：

1. 先解析锚点并验证其为 CA。
2. **trust.json 只允许 current/next 锚定根签署**；验证时不再把 trust 文档内的 issuer 作为中间证书传给 trust 签名链（消除“自签自证”循环）。角色不符（例如普通发布者叶证书、授权签发 CA）即 `TrustSignatureValid=false`。
3. **只有已认证的 trust.json** 才能授权 revocation 签发者：
   - 锚定根，或
   - trust.json 中 `issuers[]` 明确标记 `canSignRevocation: true`，且 CMS 中的签名证书与 trust 记录证书 **DER 完全相等**、在有效期内、链到锚点。
4. `src/HIS.Portal.Packaging/Trust/DetachedCms.cs` 不再对文档签名链附加 Code Signing ApplicationPolicy；授权完全由角色检查决定，且要求整条链在验证时刻有效。

`src/HIS.Portal.PackageTool/TrustJson.cs` 输出 `issuers[].canSignRevocation`（布尔，默认 false）；这是 S1 trust 文档的可加字段，FG-4 未冻结，**字段名/语义仍需 D-CONF-02 确认**。

### 测试/向量

| 用例 | 结果 |
| --- | --- |
| `Trust_signed_by_an_authorized_issuing_ca_is_rejected` | 拒绝（CA 不能签 trust） |
| `Revocation_signed_by_an_authorized_issuing_ca_is_accepted` | 接受（`canSignRevocation=true`） |
| `Revocation_signed_by_an_unauthorized_issuing_ca_is_rejected` | 拒绝 |
| `Revocation_signed_by_an_issuer_not_in_trust_is_rejected` | 拒绝（外来 CA） |
| `Trust_signed_by_a_foreign_root_is_rejected` | 拒绝 |
| `R1_role_publisher_leaf_cannot_sign_trust_document` / `..._revocation_...` | 拒绝 |
| 向量 `trust-publisher-signed` | `TrustStale` PASS |
| 向量 `revocation-publisher-signed` | `RevocationMissing` PASS |
| 向量 `valid`（根签 trust + 根签 revocation） | 接受 PASS |

**结果：PASS。** 普通发布者叶证书即使有 Code Signing EKU、即使链到根，也不能签 trust/revocation；外来中间 CA 不能；有效根与显式授权签发 CA 可以。

---

## 4. R1-03｜完整链有效期、链失败与 EKU

### 修复

| 位置 | 改动 |
| --- | --- |
| `src/HIS.Portal.Packaging/Verification/NuGetSignatureReader.cs` | `ChainTrustEvaluator.Evaluate` 现在：要求发布者叶证书显式带 Code Signing EKU（无 EKU 或错误 EKU 拒绝）；计算整条链每个元素的有效期；只有“叶证书过期、其余链元素有效”才允许进入 `CertificateTimeInvalid`（保留稳定原因码）；中间/根过期、任何非时间链失败均 `ChainUntrusted`。 |
| 同上 | 设置 `DisableCertificateDownloads=true`；对 Build 出来的每个中间证书做“必须来自 trust.json issuers”的 SPKI 比对，机器缓存或包内 CMS 补出的中间证书不能成为授权链。 |
| `src/HIS.Portal.Packaging/Trust/DetachedCms.cs` | 文档签名链要求整条链时间有效；过期中间/根/叶均拒绝。 |

### 测试

- `S1R1TrustTests.Expired_intermediate_certificate_is_rejected`（过期中间 CA → `Trusted=false`）
- `S1R1TrustTests.Expired_root_certificate_is_rejected`
- `S1R1TrustTests.Publisher_certificate_without_eku_is_rejected`（状态含 `NotValidForUsage`）
- 既有 `Certificate_purpose_is_enforced_by_the_chain_evaluator`（ServerAuth EKU → 拒绝）继续通过
- 向量 `expired`（叶证书过期）仍返回 **`CertificateTimeInvalid`**，未被链失败吞掉
- `S1R1TrustTests.Intermediate_embedded_in_the_package_does_not_complete_the_chain`（CMS 带中间证书但 trust 未授权 → `ChainUntrusted`）
- `S1R1TrustTests.Trust_issuer_completes_the_intermediate_chain_end_to_end`（trust 明确列出签发 CA → 接受）
- 向量 `intermediate-not-in-trust` → `ChainUntrusted` PASS

**结果：PASS。** 限制：NuGet 官方签名 API 拒绝用已过期证书签名，因此“过期中间 CA 的完整包”只能做链评估器级负例（已覆盖）；端到端覆盖了“包内自带中间证书但 trust 未授权”和“trust 授权后接受”。

---

## 5. R1-04｜staging 磁盘实物复读与精确清单

### 修复

| 位置 | 改动 |
| --- | --- |
| `src/HIS.Portal.Packaging/Extraction/StagingInventory.cs`（新增） | 发布前从磁盘重新遍历 staging：逐文件重开、按实际读取字节计长并计算 SHA-256；与 `VerifiedPackage.Files` 做精确集合比对（缺失、额外文件、额外目录、大小写重复）；拒绝 reparse point、硬链接（`GetFileInformationByHandle.NumberOfLinks>1`）；单独复核 `manifest.json` 哈希。不再使用提取流/提取期哈希作为复读证据。 |
| `src/HIS.Portal.Packaging/Extraction/PackageImporter.cs` | 提取成功后先跑一次清单；测试钩子之后、`Directory.Move` 之前 **再次** 跑清单与句柄终路径校验；两次都不通过即拒绝并安全清理 staging。staging 名带随机后缀，并发导入互不覆盖。 |

### 测试

| 用例 | 结果 |
| --- | --- |
| `Tampered_staged_payload_is_rejected_before_publication` | `IntegrityInvalid`，无最终版本目录 |
| `Extra_file_in_staging_is_rejected` | `IntegrityInvalid` |
| `Missing_staged_file_is_rejected` | `IntegrityInvalid` |
| `Manifest_tamper_in_staging_is_rejected` | `IntegrityInvalid` |
| `Hard_link_in_staging_is_rejected` | `UnsafePath`，外部文件内容不变 |
| `Staging_replaced_with_a_junction_before_move_is_rejected_and_target_untouched` | 拒绝，外部 sentinel 保留，无最终目录 |
| 既有 `Import_uses_the_verified_bytes_even_if_the_package_file_changes` | 继续通过（TOCTOU 仍由不可变字节阻断） |

**结果：PASS。** 复读在发布前发生，且不再以写入流缓存为证据。

---

## 6. R1-05｜祖先/重解析点、staging 独占与安全删除

### 修复

| 位置 | 改动 |
| --- | --- |
| `src/HIS.Portal.Packaging/Extraction/SecurePath.cs`（新增） | 从卷根逐段校验已存在祖先（任何 junction/symlink 立即失败）；目录逐段创建并复查；`EnsureChain` 校验目标在可信根内且每段为真实目录；`DeleteTree` 遇到 reparse point 只删链接、不递归；`GetFinalPath`（`CreateFileW` + `GetFinalPathNameByHandleW`，`FILE_FLAG_BACKUP_SEMANTICS`）在关键点校验句柄解析出的最终路径等于预期路径。 |
| `src/HIS.Portal.Packaging/Extraction/SafePackageExtractor.cs` | 目标父目录必须真实存在；每个文件写入前先校验父链，测试钩子之后再校验一次并确认目标不存在；写入该文件期间对 staging 根及整条父目录链持有 **不共享 delete 的目录句柄**，阻止组件在检查与写入之间被替换；写入后确认实际字节数等于声明长度；结束前整树拒绝 reparse point，并做句柄终路径校验；失败只删除自己创建的 staging。 |
| `src/HIS.Portal.Packaging/Extraction/PackageImporter.cs` | store 根、`plugins`、插件目录、`versions` 逐段创建并校验；staging 必须是 versions 根下的新路径（随机后缀）；清理陈旧 `.tmp-*` 使用 `DeleteTree`（不跟随链接）；提交前做句柄终路径 + 二次清单 + 最终目录不存在检查。 |

### 测试

| 用例 | 结果 |
| --- | --- |
| `R1_05_store_parent_junction_is_not_written_through`（红→绿） | 拒绝，外部目录为空 |
| `Store_root_itself_as_a_junction_is_rejected_without_writing_through` | 拒绝，外部目录为空 |
| `Nested_parent_junction_created_between_check_and_open_is_rejected` | 拒绝，sentinel 未改，staging 清理 |
| `Staging_replaced_with_a_junction_before_move_is_rejected_and_target_untouched` | 拒绝，sentinel 未改 |
| `Stale_staging_junction_is_removed_without_deleting_its_target` | 链接被删、目标 sentinel 保留、导入成功 |
| 既有 `Reparse_point_in_the_store_is_never_written_through`（plugins junction） | 继续通过 |

**结果：PASS（含明确残余风险）。** 写入阶段使用“逐段路径校验 + 不共享 delete 的目录句柄（staging 根与父链）+ 句柄终路径校验”；提交阶段使用“二次清单 + 句柄终路径 + 最终目录不存在检查”。`staging` 根在最后一次检查与 `Directory.Move` 之间仍有外部写入者窗口，依赖 store 根 ACL（RG-4）与同卷 rename 语义；该未证明点保留，不以事后检查掩盖。

---

## 7. R1-06｜官方 NuGet 身份一致性、Manifest 时序与实际字节限额

### 修复

| 位置 | 改动 |
| --- | --- |
| `src/HIS.Portal.Packaging/Extraction/PackageArchiveInspector.cs` | 容器预检要求 **恰好一个根级 `.nuspec`**（不解压内容）。 |
| `src/HIS.Portal.Packaging/PackageVerifier.cs` | ① Manifest **不再在验签前读取/解析**；先验签、CMS、内容完整性，通过后才读 Manifest；② 用官方 `PackageArchiveReader.GetIdentity()` 读取唯一 nuspec，id 大小写不敏感比较、版本按 `NuGetVersion.ToNormalizedString()` 规范化比较；③ 发布者 `allowedPluginIdPrefixes` 授权移到 Manifest/nuspec 之后；④ 包体按“打开后实际读取字节”限制（读到上限即 `PackageTooLarge`），Manifest 按实际解压字节限制（>64 KiB → `ManifestInvalid`）；⑤ 载荷哈希按实际字节计数，声明长度与实际不一致即拒绝，累计超限即 `PackageTooLarge`。 |

错误映射保持稳定：缺/多 nuspec → `PackageInvalid`；id/版本不一致 → `ManifestMismatch`；Manifest 结构/超限 → `ManifestInvalid`；包体超限 → `PackageTooLarge`。

### 测试

| 用例 | 结果 |
| --- | --- |
| `Nuspec_id_mismatch`（`R1_06_nuspec_identity_mismatch_is_rejected`） | `ManifestMismatch` |
| `Nuspec_version_mismatch_is_rejected` | `ManifestMismatch` |
| `Nuspec_version_is_compared_after_nuget_normalization`（`1.0` vs `1.0.0`） | 接受 |
| `Package_with_multiple_root_nuspecs_is_rejected` | `PackageInvalid` |
| `Manifest_actual_size_over_the_limit_is_rejected_after_authentication` | `ManifestInvalid`（修复前在验签前就报 `PackageInvalid`） |
| `Package_is_rejected_when_actual_read_exceeds_the_limit` | `PackageTooLarge` |
| `Manifest_is_read_only_after_content_integrity_and_before_nuspec` | 步骤轨迹顺序断言通过 |
| 向量 `nuspec-id-mismatch` | `ManifestMismatch` PASS |

**结果：PASS。** 规范化语义明确为“NuGet 规范化版本字符串相等”；`1.0`/`1.0.0` 视为同一版本，`1.0.1`/`1.0.0` 拒绝。

---

## 8. Codex Contracts｜VerifiedPackage 不可变公开面

### 修复

| 位置 | 改动 |
| --- | --- |
| `src/HIS.Portal.Packaging/Contracts/PackageContracts.cs` | `VerifiedPackage.Bytes` 改为 `ReadOnlySpan<byte>`（不再暴露可取底层数组的 `ReadOnlyMemory`）；新增 `Length` 与内部 `BytesMemory` 供导入/解包使用；`Files` 改为 `ReadOnlyCollection<VerifiedFile>`（构造时复制）。 |
| `src/HIS.Portal.SDK/Manifest/ManifestJson.cs` | Manifest 模型的 `Routes/Capabilities/Dependencies/DiagnosticExtensionFields` 由可变 `List<T>` 包装改为 `Array.AsReadOnly(...)`，调用方无法转回 `List<T>`/数组。 |

### 测试

- `Verified_package_public_surface_cannot_be_mutated`：反射断言 `Bytes` 类型为 `ReadOnlySpan<byte>`；`Files` 不是 `List<>`/数组；manifest 四个集合不是 `List<>`；对 `IList<VerifiedFile>.Add` 断言 `NotSupportedException`。
- `R1_contract_readonly_memory_exposes_no_backing_array`（红→绿）。
- 既有 `Accepted_package_hash_is_the_hash_of_the_verified_bytes`、`Verified_files_match_the_extracted_payload_hashes` 继续通过，证明导入与验证使用同一份不可变字节。

**结果：PASS。**

---

## 9. 测试与向量结果

### 9.1 官方 S1 复跑

命令（仓库脚本，未修改）：

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File tests\HIS.Portal.Tests.Packaging\run-s1-verification.ps1 `
  -Root F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal `
  -LabRoot F:\HIS.Portal-S1-S2-Lab\S1-R1 -RunId r1-20261110-232555
```

退出码 **0**；`summary.json` 结果 **PASS**。

| 步骤 | 退出码 | 结果 |
| --- | ---: | --- |
| restore | 0 | PASS |
| build | 0 | PASS（0 warning / 0 error） |
| test | 0 | **182/182** |
| vectors | 0 | **49/49** |
| cli-gen-pki | 0 | PASS |
| cli-pack | 0 | PASS |
| cli-sign | 0 | PASS |
| cli-verify-signed | 0 | PASS |
| cli-verify-unsigned | 1（预期） | PASS |
| cli-import | 0 | PASS |

测试分类（TRX）：原有 144 全部保留并通过；新增 `S1R1TrustTests` 13、`S1R1ImportTests` 17、`S1R1RedTests` 8，共 38，总计 **182**。

### 9.2 向量

- 原 45 个全部保留并通过；新增 4 个：
  - `trust-publisher-signed` → `TrustStale`
  - `revocation-publisher-signed` → `RevocationMissing`
  - `nuspec-id-mismatch` → `ManifestMismatch`
  - `intermediate-not-in-trust` → `ChainUntrusted`
- 总计 **49/49 PASS**，JSON：`...\run-r1-20261110-232555\vectors\vectors-results.json`。

### 9.3 全解决方案回归

使用独立 `solution-artifacts` 与 `-p:StateTestHooks=true` 串行执行（`restore=0 / build=0 / test=0`）：

| 程序集 | 数量 | 失败 |
| --- | ---: | ---: |
| `HIS.Portal.Tests.Packaging.dll` | 182 | 0 |
| `HIS.Portal.Tests.State.dll` | 96 | 0 |
| `HIS.Portal.Tests.Unit.dll` | 64 | 0 |
| `HIS.Portal.Tests.dll` | 23 | 0 |
| **合计** | **365** | **0** |

说明：S2 的 96 项来自并行 S2 会话的当前工作树（本轮集成前为 84）；S0 仍为 87（64+23）。日志：`...\run-r1-20261110-232555\solution-logs\`，TRX：`...\solution-results\`。该运行只用于证明 S1 改动未破坏其他程序集，最终以集成者串行复跑为准。

---

## 10. 逐 ID 验收与剩余限制

| ID | 结论 | 关键证据 | 剩余限制 |
| --- | --- | --- | --- |
| R1-01 keyId/SPKI 派生一致、pin 双值匹配、issuer 记录/证书一致 | **PASS** | `TrustDocuments.cs`、`PackageVerifier.MatchPublisher`；3 个反例 + 既有向量 | 无（格式层已拒绝不一致文档） |
| R1-03 完整链有效期、链失败、叶证书原因码、EKU、中间证书来源 | **PASS** | `NuGetSignatureReader.cs`、`DetachedCms.cs`；过期中间/根、无 EKU、CMS 中间证书、trust 授权后接受 | 过期中间 CA 的“完整签名包”无法由 NuGet 官方 API 生成，端到端只用链评估器覆盖；`Process`/时钟仍是注入式，无 RFC3161 时间戳 |
| R1-04 staging 磁盘复读、精确清单、发布前检测 | **PASS** | `StagingInventory.cs`、`PackageImporter.cs`；篡改/额外/缺失/manifest/硬链接/换 junction 全部拒绝 | 清单遍历与 rename 之间仍有外部写入窗口（由句柄终路径 + 二次清单 + ACL 缓解） |
| R1-05 祖先/junction、staging 独占、安全删除、哨兵 | **PASS** | `SecurePath.cs`、`SafePackageExtractor.cs`、`PackageImporter.cs`；store 根/上级/嵌套 junction、换链接、陈旧 staging junction、sentinel | 临界区不是全程目录句柄（`NtCreateFile` 相对句柄）；依赖 store 根 ACL（RG-4）关闭最后窗口；随机后缀 + 新路径降低并发碰撞但非原子 mkdir |
| R1-06 唯一 nuspec / ID 版本一致性 / Manifest 时序 / 实际字节限额 | **PASS** | `PackageVerifier.cs`、`PackageArchiveInspector.cs`；id/版本错配、规范化、多 nuspec、Manifest 超限、包体超限、步骤顺序 | 规范化采用 NuGet 语义（`1.0`=`1.0.0`）；若 D-CONF-02 要求更严格字符串相等需再确认 |
| Codex trust/revocation 角色 | **PASS** | `TrustMaterial.cs`；发布者叶签 trust/revocation、外来 CA、授权 CA、根签全部覆盖 | `issuers[].canSignRevocation` 为新增字段，需 D-CONF-02 确认 |
| Codex VerifiedPackage 不可变 | **PASS** | `PackageContracts.cs`、`ManifestJson.cs`；反射/变异测试 | `ReadOnlySpan` 仍可在 `unsafe` 下取地址，不在本威胁模型内 |
| Codex nuspec/Manifest/读取限额 | **PASS** | 同上 R1-06 | 声明长度伪造以“实际字节 > 声明即拒绝”覆盖，未构造特制 ZIP 头部补丁用例 |

**未采纳/未做**：S1 提案 01–05 未采纳；未改 Host/App/`SDK.Packaging` 契约；未冻结 FG-3/FG-4；未批准 D10/生产/RG-4；未实现 S3/S5。S2 的 R1-02/07/08 与 `tests/HIS.Portal.State.TestBuild` 等属于并行 S2 会话，本轮未触碰。

---

## 11. 变更清单（本轮 S1 R1）

**修改（S1 生产/工具/测试）**

- `src/HIS.Portal.Packaging/PackageVerifier.cs`（重构步骤顺序、实际字节限额、nuspec、pin AND、步骤观察器）
- `src/HIS.Portal.Packaging/Contracts/PackageContracts.cs`（不可变公开面）
- `src/HIS.Portal.Packaging/Trust/TrustDocuments.cs`（keyId/SPKI、issuer 证书/CA、`canSignRevocation`）
- `src/HIS.Portal.Packaging/Trust/TrustMaterial.cs`（角色授权、锚点 CA）
- `src/HIS.Portal.Packaging/Trust/DetachedCms.cs`（整链有效期）
- `src/HIS.Portal.Packaging/Verification/NuGetSignatureReader.cs`（EKU、整链、中间证书来源）
- `src/HIS.Portal.Packaging/Extraction/PackageArchiveInspector.cs`（唯一 nuspec）
- `src/HIS.Portal.Packaging/Extraction/SafePackageExtractor.cs`（祖先/句柄/实际字节）
- `src/HIS.Portal.Packaging/Extraction/PackageImporter.cs`（安全路径、二次清单、随机 staging）
- `src/HIS.Portal.SDK/Manifest/ManifestJson.cs`（只读集合）
- `tools/HIS.Portal.PackageTool/TestPki.cs`（中间 CA、过期中间、外来 CA、无 EKU、签发者记录）
- `tools/HIS.Portal.PackageTool/PackageFactory.cs`（raw zip 自动 nuspec、多证书签名）
- `tools/HIS.Portal.PackageTool/TrustJson.cs`（`canSignRevocation`）
- `tools/HIS.Portal.PackageTool/Program.cs`（`--extra-cert`）
- `tools/HIS.Portal.PackageTool/VectorSuite.cs`（4 个 R1 向量）
- `tests/HIS.Portal.Tests.Packaging/PackageVectorTests.cs`（span API）
- `tests/HIS.Portal.Tests.Packaging/SafeExtractionTests.cs`（nuspec 计入文件数）

**新增**

- `src/HIS.Portal.Packaging/Extraction/SecurePath.cs`
- `src/HIS.Portal.Packaging/Extraction/StagingInventory.cs`
- `src/HIS.Portal.Packaging/Properties/AssemblyInfo.cs`（仅 `InternalsVisibleTo` 测试程序集）
- `tests/HIS.Portal.Tests.Packaging/S1R1RedTests.cs`（8 个红→绿反例）
- `tests/HIS.Portal.Tests.Packaging/S1R1SecurityTests.cs`（28 个 R1 用例）
- `docs/verification/S1-R1-EXECUTION-EVIDENCE.md`（本文件）

未改动：`HIS.Portal.slnx`、`src/HIS.Portal.Host/**`、`src/HIS.Portal.App/**`、`src/HIS.Portal.SDK.Packaging/**`、`third_party/**`、`tools/gates/**`、`Directory.Build.props`、NuGet 配置、设计/ADR、`docs/verification/S1-EXECUTION-EVIDENCE.md`、`S2-EXECUTION-EVIDENCE.md`、`S1-S2-INTEGRATION-EVIDENCE.md`。未执行任何 git 写操作；`F:\nuget\.nuget\packages` 只读使用。

---

## 12. 复跑

```powershell
$root='F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal'
pwsh -NoProfile -ExecutionPolicy Bypass -File "$root\tests\HIS.Portal.Tests.Packaging\run-s1-verification.ps1" `
  -Root $root -LabRoot 'F:\HIS.Portal-S1-S2-Lab\S1-R1' -RunId ('r1-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
```

期望：脚本退出 0；`summary.json` 中 `tests.total=182`、`tests.failed=0`、`vectors.total=49`、`vectors.fail=0`、`result=PASS`。

红测复跑（需要未修复源码；仅用于复核反例有效）：

```powershell
dotnet test tests\HIS.Portal.Tests.Packaging\HIS.Portal.Tests.Packaging.csproj `
  --filter "FullyQualifiedName~S1R1RedTests"
```

---

## 13. 原始证据索引

`<run>` = `F:\HIS.Portal-S1-S2-Lab\S1-R1\run-r1-20261110-232555`

| 内容 | 路径 |
| --- | --- |
| 官方汇总 | `<run>\summary.json` |
| 日志（restore/build/test/vectors/CLI） | `<run>\logs\*.log` |
| TRX | `<run>\trx\s1-packaging.trx`（182/182） |
| 向量 JSON/包 | `<run>\vectors\vectors-results.json`、`<run>\vectors\packages\*` |
| 测试隔离 lab | `<run>\test-lab\` |
| NuGet 配置/缓存 | `<run>\nuget\NuGet.config`、`<run>\nuget\packages\` |
| CLI 工作区 | `<run>\cli\` |
| 红测 TRX | `F:\HIS.Portal-S1-S2-Lab\S1-R1-red-20261110-220319\trx\r1-red.trx`（8 FAIL） |
| 终绿 TRX（进程内） | `F:\HIS.Portal-S1-S2-Lab\S1-R1-red-20261110-220319\trx\r1-green15.trx`（182 PASS） |
| 全解决方案回归 | `<run>\solution-logs\`、`<run>\solution-results\` |

> 本证据的所有计数来自上述实际运行；历史 S1/S2 证据只用于范围与实现背景，不作为本轮结果。
