# HIS.Portal S1/S2 ChatGPT 源码复审 R1

[原会话](https://chatgpt.com/c/6af2d8ab-7dec-83ea-8dfe-a63a235fef5f)

以下为网页可见回复文本。

```text
HIS.Portal｜S1/S2 集成源码独立复审 R1
一、连接器实读与基线核验

连接成功。本轮读取的是 AvaClient/HIS.Portal 当前工作树，而非上次上传的附件。

项目



实读结果




workspaceId



ff48f460d884




workspaceName



his-vue-nestjs




仓库相对路径



AvaClient/HIS.Portal




报告基线



13631aa37182ab5c1646d263ddfdf0ee111bf8eb




文件发现



已列出 Packaging、State、SDK.Packaging、tests、tools/gates 和验证文档目录




审查方式



只读源码、测试、执行证据及设计，无修改、无新执行

父工作区返回的 git.isRepo=false 不代表 HIS.Portal 子仓库无变更。基线提交号来自本轮读取的执行证据，不能视为已通过 Git 命令独立确认当前 HEAD。

归档执行证据

已读取：

docs/verification/S1-S2-INTEGRATION-EVIDENCE.md 第 1–367 行。

docs/verification/S1-EXECUTION-EVIDENCE.md 第 1–356 行。

docs/verification/S2-EXECUTION-EVIDENCE.md 第 1–201 行。

集成证据第 15–28、97–148、152–164、221–243 行记录：

验收项目



归档结果




全解决方案



315/315 PASS




S0 回归



87/87 PASS




S1 测试



144/144 PASS




S1 包向量



45/45 PASS




S2 测试



84/84 PASS




S2 crash



6 个真实进程终止切点




Windows smoke



100 项检查，83 项必需，0 FAIL




G1–G5 / DG-1



PASS




负向门禁



19 项按预期拒绝




生产 State 测试钩子隔离



归档检查 PASS

以上承认为已归档的执行证据，但不是本轮重新执行测试，也不能取代独立源码安全审查。

HIS.Portal.slnx 已集成新增测试、TestDriver、PackageTool；当前生产 Packaging 和 State 不再是此前仅包含 Layer 标记的空实现。

二、源码发现与可复现反例

以下严重度是独立代码审查判断。复现序列均为建议新增的回归测试，并非本轮已经执行成功的漏洞利用。 行号对应本轮读取的真实源文件。

R1-01｜高危：发布者 keyId/SPKI 绑定可被错误匹配绕过

位置：

src/HIS.Portal.Packaging/PackageVerifier.cs:524–565

src/HIS.Portal.Packaging/Trust/TrustDocuments.cs:158–194

MatchPublisher 当前使用：

C#
publisher.KeyId == signer.KeyId
    || publisher.SpkiSha256 == signer.SpkiSha256

但设计 §6.2.2 要求以 SPKI SHA-256 派生 keyId，形成一致的发布者身份。TrustDocumentReader 仅分别检查两者格式，没有检查它们表示同一公钥。

反例： 构造两个内部根认可的不同签名密钥 A/B；在已签名的测试信任文档中，将发布者条目的 keyId 设为 A、spkiSha256 设为 B，并指定 A 的插件前缀。随后用 A 签名包。现有 OR 判定能够按 keyId 命中，即使记录中的 SPKI 不属于 A。

这不是无内部根证书即可任意发布的漏洞，而是已签名信任配置中身份绑定错误时的错误放行。不能把格式合法等同于绑定正确。

修复： 解析信任文档时核对 keyId 与 SPKI 的派生关系；匹配时要求二者同时一致；中间 CA 记录也做一致性校验。

回归： 增加 PKG-R1-01：keyId 正确/SPKI 错误、SPKI 正确/keyId 错误、完全一致三组，前两组必须拒绝。

R1-02｜高危：State 的公开快速读取绕过双槽 fence、索引和墓碑

位置：

src/HIS.Portal.State/StateStore.cs:278–289

src/HIS.Portal.State/StoreReader.cs:7–26

src/HIS.Portal.State/StateStore.cs:413–479

公开的 ReadActiveSnapshot() 被注释为 lock-free route/read primitive，但实际仅读取 active.json 并检查快照结构及哈希，不验证双槽 fence、索引是否 Tombstoned，也不验证 active 与最高 fence 是否匹配。

完整权威读取 ReadAuthoritativeCore() 则具备这些检查。

两个反例：

已有合法 gen1；在 after-fence-written 停住提交，fence 已指向 gen2，active 仍是 gen1。调用 ReadActiveSnapshot() 仍可得到旧快照，而设计 §6.4.4 明确要求该现场 fail closed。

插件已有 serviceReady=true、Published；调用 TombstonePlugin() 后再读取 ReadActiveSnapshot()，仍可能取得旧的可用快照。

如果 S3 以后使用此接口直接决定路由，可能形成旧代际或已卸载插件的准入绕过。当前 Host 尚未接入，因此不能声称已经出现真实业务路由越权。

修复： 不向 Runtime 暴露只验证 active 的准入接口；改为完整权威读取，或设计带 fence/index 一致性复核的安全快速快照机制。最终路由还必须验证当前进程实例、租约、权限和 serviceReady。

回归： ST-R1-01 覆盖六个 crash 切点的公开读取；ST-R1-02 覆盖墓碑后的所有读取入口。任何不一致不得返回可供准入的快照。

R1-03｜高危：证书链验证可能接受过期中间 CA

位置：

src/HIS.Portal.Packaging/Verification/NuGetSignatureReader.cs:150–183

src/HIS.Portal.Packaging/PackageVerifier.cs:226–252

ChainTrustEvaluator.Evaluate() 调用了 chain.Build(signer)，但结果保存在 built 后没有用于最终判定。

代码排除了所有 NotTimeValid 错误，最终仅以 blocking.Length == 0 判定 Trusted。

反例：

构造内部根 → 已过期中间 CA → 当前有效发布者证书。

中间 CA 过期，叶证书 EKU 为 Code Signing，签名及 SPKI 均有效。

选择链状态仅包含 NotTimeValid 的场景。

ChainTrustEvaluator 可能返回 Trusted=true。

第七步仅检查叶证书时间，因叶证书未过期而继续接受。

现有 TrustPolicyTests.cs:346–354 覆盖了错误 EKU，但未见过期中间 CA 的对应负例。

修复： 链信任必须尊重 Build() 结果。为了保留叶证书过期时的 CertificateTimeInvalid 原因码，可单独识别叶证书时间错误，不能忽略根或中间 CA 的时间失败。

回归 PKG-R1-02： 分别测试过期叶证书、过期中间 CA、错误 EKU、无 EKU，以及有效链。过期 CA 必须拒绝。

R1-04｜高危：解包后的载荷完整性并未真正复读

位置：

src/HIS.Portal.Packaging/Extraction/PackageImporter.cs:116–125,156–192

src/HIS.Portal.Packaging/Extraction/SafePackageExtractor.cs:165–215

CompareExtracted() 比较的是解包阶段已经计算的 extraction.Files 哈希，而不是重新打开磁盘上的 DLL 计算哈希。

它真正从磁盘复读的只有 manifest.json（第 180–190 行）。

这不满足设计 §6.1.5 第 710 行要求的解包后重新计算文件哈希。

反例： 验签一个合法包，在第一个 DLL 写入完成后、其余文件解包期间，利用测试进程修改 staging 内该 DLL；随后执行 CompareExtracted()。预期检查应发现修改，但现有比较只使用此前缓存的文件哈希。

这是静态发现的完整性检查缺口。攻击需要具备 staging 写入能力；当前每用户 store 本来就不把同用户视为可信隔离边界。

修复： 解包后逐文件重新打开、计算 SHA-256、比较长度与已验证清单。发布之前确保 staging 不可被其他写者替换；S3 加载前仍须独立复验包与版本内容。

回归 PKG-R1-03： 增加解包后篡改 DLL、Manifest、额外文件以及 rename 前替换的对抗性测试；均须拒绝且不发布版本目录。

R1-05｜中高危：解包路径仍存在重解析点竞争窗口

位置：

SafePackageExtractor.cs:94–125

SafePackageExtractor.cs:218–244

PackageImporter.cs:69–105

SafePackageExtractor 仅在父目录不存在时调用 CreateDirectoryChain()，其内部才执行 EnsureNotReparsePoint()。

父目录已经存在时，第 105–109 行没有重新检查重解析点。 随后的 FileStream 通过路径名称打开目标，而非通过已验证的父目录句柄安全创建。

反例： 合法测试包包含两个不同子目录的文件；在首个文件解包期间，由另一测试进程预先建立后续目标子目录的 NTFS junction，指向 staging 外的可写目录。解包进程可能绕过父目录检查，将载荷写到预期目录之外。

修复： 优先采用受约束的目录/文件句柄进行逐级创建，并拒绝所有中间重解析点；如采用路径检查方案，必须明确残留竞争风险，并加入提交前完整目录树复核。

回归 PKG-R1-04： 加入目录在检查前、检查后、文件打开前被替换的竞争测试；验证 staging 外哨兵文件保持不变。

R1-06｜中危：Manifest 与 NuGet nuspec 的身份一致性缺少校验

位置：

PackageVerifier.cs:174–178,342–351

PackageArchiveInspector.cs:37–42

tools/HIS.Portal.PackageTool/PackageFactory.cs:121–150

PackageFactory 允许独立传入 Manifest JSON 和 NuGet 包 id/version。当前 PackageVerifier 以 Manifest 为插件身份来源；在 Packaging 生产源码中未找到 nuspec 身份提取及一致性比较。

反例： 制作有效签名包，其 nuspec 为 sample.other/2.0.0，Manifest 为 sample.neutral/1.0.0。使用允许发布 sample.neutral 的有效发布者签名，验证器可能接受 Manifest 身份。

这不一定单独绕过 Author 签名，但会制造包管理身份与插件安装身份不一致。

修复： 使用官方 NuGet API 读取 nuspec，确认唯一且合法，并比较规范化后的包 ID、版本与 Manifest。版本规范化规则必须先确定。

回归 PKG-R1-05： ID 错配、版本错配、非法 nuspec 和匹配正例。

R1-07｜中危：权威读取与恢复读取的 journal 判定不一致

位置：

StateStore.cs:364–479

RecoveryEngine.cs:175–183

JournalLog.cs:94–116

StateStore.cs:206–261

恢复流程验证 journal，而 ReadAuthoritativeCore() 未验证。

尤其 Commit() 直到 fence 和 active 完成替换之后，才调用 JournalLog.Append()；后者先读取完整 journal。

反例：

准备 gen1 的合法状态。

在 journal 中插入损坏的完整记录。

Recover() 返回 JOURNAL_CORRUPT。

ReadAuthoritativeState() 仍可能返回合法 active。

提交 gen2 时，active/fence 已更新，随后 JournalLog.Append() 因旧 journal 损坏而抛错。

结果可能是提交调用失败，但磁盘指针已发生变化。虽然恢复流程会失败关闭，接口结果与落盘效果仍存在不一致。

修复： 在提交推进 fence 之前预检 journal；规定日志追加失败后的确定状态。将权威读取、恢复和后续 Runtime 的可用性语义统一。

回归 ST-R1-03： journal 中间损坏、尾部半行、追加失败三组；检查提交前后 active/fence 指纹、返回状态及重复恢复结果。

R1-08｜中危：同卷验证未解析 junction 实际目标卷

位置：

- StateStoreLayout.cs:60–95,140–162

ValidateSameVolume() 使用 Path.GetPathRoot() 比较字符串，不能识别指向另一卷的目录联接。

S2 执行证据第 193 行也明确登记了此限制，因此不把它伪称为本轮首次发现。

反例： store 根位于 C 盘 NTFS，而插件命名空间经 junction 指向 D 盘。路径字符串仍显示 C 盘，检查可能通过。

修复： 通过最终路径/卷标识验证实际目标卷，并检查权威目录链中的重解析点。

回归 ST-R1-04： 跨卷 junction、同卷 junction、普通 NTFS 路径三组。生产部署前必须关闭这一边界。

三、阶段裁定
CHANGES REQUIRED

S1/S2 的归档测试均 PASS，但当前源码存在需要修复的信任、解包完整性及 State 可用性缺口。暂不认可无条件进入 S3。

项目



R1 独立裁定



理由




S0 历史基线



PASS（归档）



87 测试、83 必需 smoke；S0 壳保持不接线




S1 P2-020–033



CHANGES REQUIRED



R1-01、03–06




S2 P2-040–044



CHANGES REQUIRED



R1-02、07；R1-08 需解决或明确更严格的后续门槛




S1/S2 集成



CHANGES REQUIRED



已归档 315/315 不覆盖新增反例




S3 P2-050 准入



BLOCKED



需先关闭影响 P2-033、043/044 契约及安全性的缺口




FG-3 状态格式冻结



BLOCKED



S2 修复及 D-CONF-01 未确认




FG-4 包/信任格式冻结



BLOCKED



S1 修复及 D-CONF-02/03 未确认




RG-4 / FG-7 生产



BLOCKED



生产 PKI、D10、真实断电、ACL/部署与安全验收独立未完成

本次没有发现需要修改 S0 壳层才能修复上述问题的理由。应继续保持 Host 与业务插件解耦；真实业务属于插件，所有业务页面仍由宿主统一标签页承载。中性插件和测试 PKI 不进入正式发布。

四、交给 dsh-baton 的 R1 修复顺序

建议先修 S1 的信任链与身份绑定（R1-01/03），再修包身份和解包完整性（R1-04/05/06）；S2 并行修复公开读取一致性（R1-02）及 journal 提交前置校验（R1-07）。跨卷检查 R1-08 至少必须在相关恢复接口交付给 S3 使用前明确解决方案和验收边界。

修复后要求：

新增上述 PKG-R1-*、ST-R1-* 负例，保存失败前后的测试结果，证明原问题能够触发、修复后拒绝。

分别复跑仓库现有 tests/HIS.Portal.Tests.Packaging/run-s1-verification.ps1 和 tests/HIS.Portal.Tests.State/run-s2-tests.ps1。

唯一集成者串行重跑全解决方案测试、45 个包向量、S2 六切点 crash、87 项 S0 回归、83 必需 Windows smoke，以及 G1–G5/DG-1 和负向门禁。

审查 S1-PROP-01…05 公共端口提案，尤其 S1 信任高水位与 S2 store.meta.json 的交接，不允许将测试默认兼容信息直接接入生产 Host。

修复验收完成后重新申请独立源码 R2，不以测试计数不变替代安全反例关闭。

人工决策边界不变： D-CONF-01/02/03 是技术规格确认；D-CONF-06/12 属于后续 FG-5。D10 站点离线政策、生产 PKI/HSM、真实断电及部署 ACL 均归 RG-4，不因本次 R1 修复而自动获批。

最终判定：S1/S2 集成工程验收记录有效，独立源码复审 R1 为 CHANGES REQUIRED；S3 准入暂缓，格式冻结与生产批准均未授予。
```
