# PLAN-1-B｜NuGet 作者签名与信任验证

状态：**技术验证完成（9/9 向量符合预期）**，但包格式、发布者信任根、撤销/离线政策仍是**技术候选**，不构成 D5/D6/D10 的正式批准。所有证书均为临时测试证书，仅写入 `D:\HIS.Portal-Plan1-Lab\certs`，未写入 OS 信任库、未创建全局凭证、未访问真实业务包源或发布服务（仅 NuGet 还原使用官方 nuget.org），未使用时间戳服务。

## 结论摘要

| 向量 | 预期 | 实测决策 | 关键原因 |
|---|---|---|---|
| `valid` | 接受 | **ACCEPT** | 官方 NuGet 作者签名有效；自定义链到测试根；SPKI pin 命中；签名撤销策略新鲜 |
| `unsigned` | 拒绝 | REJECT | `UNSIGNED` |
| `bad-signature` | 拒绝 | REJECT | `.signature.p7s` 被篡改，CMS 校验失败 |
| `content-tampered` | 拒绝 | REJECT | 签名后修改 DLL，`INTEGRITY_INVALID`；官方验证器也判非法 |
| `other-publisher` | 拒绝 | REJECT | 签名/链均有效，但 SPKI 不在允许发布者集合 |
| `revoked` | 拒绝 | REJECT | 发布者 pin 命中，但其序列号在**已签名**的测试撤销策略中 |
| `offline-expired` | 拒绝 | REJECT | 注入校验时钟越过证书 `NotAfter`，`CERTIFICATE_TIME_INVALID` |
| `revocation-stale` | 拒绝 | REJECT | 注入时钟越过撤销策略 `NextUpdate`，按“新激活失败关闭”拒绝 |
| `untrusted-rogue-root` | 拒绝 | REJECT | CMS 有效，但链不能到达固定测试根；且 pin 不命中 |

证据：`../results/B.json`（每个向量的包 SHA-256、签名者、链状态、pin、撤销状态、官方 NuGet 结果均在文件内）。

## 可重跑命令

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File experiments/plan-1/B/run.ps1
```

脚本会依次：构建 `CertTool`/`Signer`/`Verify` → `dotnet pack` 中性包 → 在 D 盘生成测试 PKI → 用官方 `NuGet.Packaging` 作者签名 API 生成 9 个向量包 → 验证并写 `results/B.json`。全部 obj/bin/NuGet 缓存/证书/包/日志位于 `D:\HIS.Portal-Plan1-Lab`；源码只读 F: 工作区的实验目录。

可单独复核官方 CLI 的证书链限制：

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File experiments/plan-1/B/cli-probe.ps1
# 日志：D:\HIS.Portal-Plan1-Lab\logs\B-nuget-cli-probe.log
```

## 实现与信任判定

1. **真实作者签名**：`B/Signer` 调用官方 `NuGet.Packaging.Signing.AuthorSignPackageRequest` + `SigningUtility.SignAsync`，`AllowUntrustedRoot = true`，并通过 `AdditionalCertificates` 把测试根证书带入签名链。产物包含真实 `.signature.p7s`（CMS、Author、SHA256），不是手写伪造 CMS。
2. **独立验证**：`B/Verify` 先用官方 `PackageSignatureVerifier`（`AllowUntrusted = true`，Author 目标，Offline 撤销模式）核验作者签名/完整性；再独立完成：
   - `SignedCms.CheckSignature` 密码学校验；
   - `X509Chain` 的 `CustomRootTrust` 链构建（测试根仅存在于进程内，不写 OS 存储）；
   - 发布者 **SPKI SHA-256 pin**（比证书指纹更稳定，不因重签而漂移）；
   - 对 `revocation.json` 的 detached CMS 验签，确认撤销表由测试根签发后才采用；
   - 可注入 `VerificationTime`，用于过期/撤销数据过期场景；
   - `PackageArchiveReader.ValidateIntegrityAsync` 独立校验内容哈希。
3. **撤销/离线策略**：撤销表带 `generatedAt`/`nextUpdate`，超出 `nextUpdate` 即 `REVOCATION_STALE`；本次按“新激活失败关闭”验证，不表示正式 D10 政策已批准。

## 官方工具链的实际阻塞（可核验，不降级规则）

`D:\HIS.Portal-Plan1-Lab\logs\B-nuget-cli-probe.log` 记录了三组真实命令：

| 命令 | 实测 | 原因 |
|---|---|---|
| `dotnet nuget sign <pkg> --certificate-path allowed.pfx --allow-untrusted-root` | 退出码 **1**，`NU3018 PartialChain` | CLI 只把 PFX 叶子证书交给链构建，未把 PFX 中的测试根放入 `ExtraStore`；`--allow-untrusted-root` 只能把 `UntrustedRoot` 降级，无法补 `PartialChain`。没有通过写 `CurrentUser\Root` 绕过。 |
| 同一命令改用自签名 `rogue.pfx` | 退出码 **0**，`NU3018 UntrustedRoot` 警告 | 自签名链可构建，但没有 CA 链，不能用于“链 + 发布者 pin”验证。 |
| `dotnet nuget verify allowed.nupkg` | 退出码 **1**，`NU3018 信任提供程序不信任签名证书` | 官方 verify 没有 allow-untrusted 开关，必须依赖机器信任库。故不能把官方 verify 的拒绝当作测试包无效。 |

因此采用**官方签名 API + 自定义链/pin/撤销策略**的组合：签名格式与完整性仍由官方 NuGet 库产生和核验，信任决策由测试策略独立完成。该组合不修改 OS 信任库，也不需要联网。

## 测试 PKI 事实（最后一次运行；每次 `run.ps1` 会重新生成，精确值以 `results/B.json` 为准）

- 测试根：`CN=PLAN1 Test Root CA`，SHA-1 `4BB0EFA50DFBDA52513BEC2FD6145B5B388E3DDE`，仅进程内 `CustomRootTrust`。
- 允许 pin（SPKI SHA-256）：`allowed`、`revoked`、`shortlived` 三个测试发布者；`other` 与 `rogue` 不在集合。
- 撤销策略：`nextUpdate = 2026-11-16T11:07:16Z`，撤销序列号 `00C3F16FC4EC6CF3BB362D79D2AACDE82A`，detached CMS 由测试根签发并通过验签。
- 证书、PFX、`certs.json`：`D:\HIS.Portal-Plan1-Lab\certs`；向量包：`D:\HIS.Portal-Plan1-Lab\artifacts\vectors`。

## 限制与未验证项

- 未使用 RFC 3161 时间戳；“离线过期”通过注入校验时钟模拟，**没有**真实推进墙钟，也不等于“时间戳过期”验证。
- 撤销是本地签名测试策略，不是 OCSP/CRL/生产撤销基础设施；未验证真实网络撤销、缓存投毒、时钟回拨或密钥泄露响应。
- 未验证 NuGet 仓库 countersignature、仓库信任、包源映射或多签名包。
- 测试根未安装到 OS，故 Windows 原生链/`signtool`/其他消费方不会信任这些包；这是刻意的隔离边界。
- 本工作流只证明“签名包可被给定策略区分”，不证明 D5 包格式或 D6 发布者信任政策已获批准。
