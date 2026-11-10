# S1/S2 Codex 源码复核 R1

复核基线为 `13631aa37182ab5c1646d263ddfdf0ee111bf8eb`，覆盖 dsh-baton 集成后的已跟踪改动和本阶段新增源码。Codex 核对了四份 TRX 和发布产物，确认首轮测试共 315 项通过。以下发现来自代码和规格对照，反例由修复轮补充自动化验证。

## Standards

- S2 默认测试入口缺失崩溃握手。`tests/HIS.Portal.TestDriver/Program.cs:342` 仅在全局设置 `StateTestHooks=true` 时编入观察器，而 `P2_044_CrashHarnessTests.cs:37` 始终等待握手。测试专用构建应从普通解决方案测试路径可达，且与生产 State 产物隔离。`TestInfrastructure.cs:362` 的配置选择也应随本次构建，防止选中旧 Debug driver。
- S2 `StateStoreLayout.cs:140` 仅比较词法卷前缀，无法发现 junction 或挂载点。校验须覆盖写入前和恢复读取。S1 `PackageImporter.cs:72` 跳过 `store/plugins` 及根的祖先，也先创建后校验。两处均需真实 NTFS junction 负例，确认外部目标无读写副作用。
- S1 `PackageVerifier.cs:156` 在验签前打开 Manifest，`ReadBounded` 仅检查 ZIP 声明长度后无界复制。包文件读取也依赖打开前长度。须按实际读取字节执行限额，并把 Manifest 解压移到内容认证后。覆盖伪造解压长度和包流长度上限。
- S1 `Contracts/PackageContracts.cs:192` 公开的 `ReadOnlyMemory<byte>` 可经 `MemoryMarshal.TryGetArray` 取得底层数组，文件清单也保留可变容器。导入过程中多次消费这些值。须保护内部存储并验证调用方无法变更导入材料。

## Spec

- S1 实施设计 §6.2.1 区分签署者授权。`Trust/TrustMaterial.cs:108,144` 和 `Trust/DetachedCms.cs:99` 以通用 Code Signing 链验证两类文件，普通发布者叶证书也可签出伪造配置。应按文档角色授权，覆盖发布者签 trust/revocation 的负例，以及内部根与授权签发 CA 的正例。
- S1 `Verification/NuGetSignatureReader.cs:170` 从整条链排除 `NotTimeValid`，`PackageVerifier.cs:244` 只核对叶证书。应验证整链有效期，覆盖合法叶证书配过期中间证书。
- S1 §6.1.5 与 S2 §6.4.1 的重解析点及同卷约束同时命中 Standards 的目录越界发现。
- S2 `StateStore.cs:278` 的公开 `ReadActiveSnapshot` 跳过索引和双 fence 验证，导致领先 fence 或墓碑时仍能读到旧状态。另 `StateStore.cs:439` 和 `RecoveryEngine.cs:215` 对初始双槽但存在 `.bak` 或 journal 的判定不一致。公开读取、提交与恢复须共享权威证明条件。测试读取原始快照时可显式使用内部诊断入口。
- S2 `StateStore.cs:489` 允许省略期望指针与哈希，违反 §6.4.4 要求的完整 CAS。覆盖缺省值与显式 `null`，并验证冲突不修改权威状态。
- S2 `JournalLog.cs:24` 将只有首条撕裂记录的日志报告为损坏。按 §6.4.7 忽略未完成末行，保留完整坏行失败关闭。覆盖首次 active 替换成功后 journal 首行被截断。
