# HIS.Portal S1/S2 ChatGPT 源码复审 R2

[原会话](https://chatgpt.com/c/6af2d8ab-7dec-83ea-8dfe-a63a235fef5f)

以下为网页可见回复文本。

```text
HIS.Portal｜S1/S2 源码复审 R2

裁定：PASS（限 S1/S2 非生产工程源码验收）。

R1-01～R1-08 的原始缺陷已在当前工作树中找到对应修复，没有发现必须阻止本阶段工程验收的新反例。但 S1 最后发布窗口、S2 路径校验至打开的并发竞态尚未证明关闭，不能把静态 junction 测试等同于并发安全认证。

本轮实际调用所选门户连接器，读取了三份指定 R1 证据、当前源码、测试、项目文件、设计 §3.1 及 ADR-0001/0002。未执行命令或修改文件。

一、R1 八项逐项闭环

下表路径均相对 AvaClient/HIS.Portal/，行号来自本轮实读。

ID



裁定



关键源码及判断




R1-01



PASS



Packaging/Trust/TrustDocuments.cs:129–173,209–213,350–384 验证 keyId/SPKI 派生关系及 issuer 证书；PackageVerifier.cs:634–639 改为 AND 匹配




R1-02



PASS



State/StateStore.cs:295–320,413–541 公开读取统一检查索引、墓碑、双 fence、active、journal；原始读取降为 internal




R1-03



PASS



Packaging/Verification/NuGetSignatureReader.cs:150–224 校验 EKU、整链时间及中间 CA 来源；叶证书过期仍保留独立原因码




R1-04



PASS（有边界）



Packaging/Extraction/StagingInventory.cs:44–144,147–193 真实重开文件并计算哈希；PackageImporter.cs:146–179 两次检查，最后对象替换窗口未关闭




R1-05



PASS（有边界）



Packaging/Extraction/SecurePath.cs:56–145,234–313 检查祖先、句柄终路径；SafePackageExtractor.cs:154–222 写入期间持有目录防删除句柄；发布阶段未全程持有




R1-06



PASS



PackageVerifier.cs:132–139,338–365,494–611,812–855 先认证后读 Manifest，实际字节限额、nuspec ID/版本一致性；PackageArchiveInspector.cs:174–197 唯一 nuspec




R1-07



PASS



StateStore.cs:216–219,264–288,537–541 journal 前置检查与提交后失败分型；StateErrors.cs:67–103 明确 AuthorityCommitted；JournalLog.cs:11–53 处理首条撕裂




R1-08



PASS（有边界）



State/StatePathSecurity.cs:25–107 真实重解析点、卷序列号检查；StateStoreLayout.cs:102–157 覆盖权威路径；仍为检查后按路径打开

补充核验：TrustMaterial.cs:90–153,235–295 已将 trust 签署权限定于配置根，revocation 限定于根或经过认证授权的 CA；发布者叶证书不可签署策略文档。

PackageContracts.cs:190–236 的 VerifiedPackage 已收紧公开可变性。S2 CAS 在 StateStore.cs:551–609 强制四项期望显式指定；tests/HIS.Portal.State.TestBuild/HIS.Portal.State.TestBuild.csproj:13–25 将测试钩子与生产程序集隔离。

二、剩余 TOCTOU：必须修还是延期？
S1｜最后清单检查到 Directory.Move

当前情况：残留竞争风险，非本阶段阻断。

PackageImporter.cs:168–191 完成最后一次文件清单检查后，已经关闭所有文件读取句柄，再调用按路径执行的 Directory.Move()。外部同用户写者理论上可以趁此替换 staging 对象。

现有 S1R1SecurityTests.cs:388–412 的 junction 反例是在 beforeMove 测试钩子处执行，位置仍在最终清单复核之前，因此不能证明最终复核之后的并发替换也被拒绝。

可确定的进一步复现方式是新增内部测试钩子，放在 finalInventory 成功之后、Directory.Move 之前：将原 staging 改名，放入内容不同的真实目录，再触发发布；断言不能成功发布与已验字节不一致的内容。

这项硬化当前可延期，理由不是未来 ACL 一定能解决，而是设计 §3.1 第 275–277 行明确不把同 Windows 用户作为安全隔离边界，且当前 S3 尚未加载任何插件。若 S3 要将 PackageImportResult.Imported=true 作为无需复验的加载授权，则必须在接线前修复。

最小安全接入要求是：S3 加载前重新核验实际将加载的包与文件，不能仅信任 staging 清单或 Import 成功标志。 若进一步要求导入本身抵抗并发对象替换，则需要绑定已验证目录/文件对象的句柄，采用句柄约束的提交或重设计发布 API，而非再增加一次路径检查。

S2｜StatePathSecurity 校验到打开

当前情况：静态 junction 防护 PASS，并发替换未验收，可延期。

StatePathSecurity.cs:25–107 使用 GetFileAttributesW 和句柄卷序列号；但 StateStore.cs:174–180,247–258,295–308 后续仍按路径打开或替换文件。

P2_R1_08_PathSecurityTests.cs:21–115,140–166 证明了静态同卷、跨卷 junction 拒绝和哨兵不变，不是并发替换实验。

本阶段 S2 负责权威快照协议，已实证双槽、CAS、journal、恢复及跨进程互斥。按照现有同用户威胁模型，路径竞态不阻止 S2 工程 PASS，但不得宣称具有恶意同用户并发写者下的完整安全隔离。

如未来要求此保证，需把路径验证与 I/O 绑定到稳定目录句柄、卷身份及文件对象；新增检查后、打开前的双进程屏障测试，分别覆盖读取、写入、替换与恢复。单纯增加 ValidatePathSecurity() 调用不足以关闭竞态。

三、测试证据与统一验收

本轮读取的修复证据记录：

集合



归档结果




S1 独立测试



182/182




S1 签名及负向向量



49/49




S2 独立测试



96/96




全解决方案 Debug（默认测试构建）



365/365




全解决方案 Release（默认测试构建）



365/365




S2 子进程 crash



六个切点，归档 PASS

其中 365 = S0 87 + S1 182 + S2 96。证据分别见 S1-R1-EXECUTION-EVIDENCE.md:215–265 和 S2-R1-EXECUTION-EVIDENCE.md:110–138。此前 315 项结果不能替代这些新测试。

统一新证据条件： dsh-baton 应在修复后的同一工作树上，串行归档最终 Debug/Release 365 项、49 向量、S2 六切点、生产 DLL 测试钩子隔离、Windows 83 项必需 smoke，以及 G1–G5/DG-1 正负门禁。现有 R1 文档证明了两流构建与测试，未提供修复后整套 Windows smoke 和公共门禁的同轮最终集成记录。

四、最终阶段判断

门槛



裁定




S1/S2 源码复审 R2



PASS，限定非生产工程范围




S1/S2 统一最终集成记录



待补齐修复后 smoke 与正负门禁




S3 工程启动



可按依赖开始；不得省略加载前重新验签与准入




FG-3 / FG-4



BLOCKED，D-CONF-01/02/03 尚需确认




RG-4 / FG-7 / D10



BLOCKED，生产 PKI、ACL、断电及站点政策独立审批

交接结论： R1 八项在本阶段验收范围内闭环。允许进入受控 S3 工程实施准备，不要求为同用户非安全边界无限硬化当前 S1/S2；但必须把两个并发对象替换窗口列为明确的剩余风险，S3 不得依赖未经重新验证的版本目录进行加载，生产部署也不得借本次 PASS 宣称这些风险已经消除。
```
