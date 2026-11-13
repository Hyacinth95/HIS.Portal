# S5 R8-B2 T12 依赖漂移证据

- 基线：`8be0d30`；未 commit / push；只运行 B2 两例，未跑全量/旧 E2E。
- 原始 TRX：`E:\HIS.Portal-S5-R8-Lab\trx\b2-final2.trx`（**2/2 通过**）；先前失败 `b2-forward*.trx` 保留。

## 实际测试

1. `B2_T12_forward_dependency_drift_is_rejected_by_the_real_precheck`（正向）
   - 真实 `PluginUpdater.ExecuteT12Async`、真实 `StateStore.CommitWithPrecheck`。
   - 目标 v2 真实签名包声明依赖 `sample.other [1.0.0,1.0.0]`；目标 v1 已提交、依赖 `sample.other` 已通过真实 `PackageImporter` + State CAS 安装为 1.0.0。
   - 真实 formal-start 故障触发 T10b/T12；internal `TestAfterT12Evidence` 在 fallback `BuildEvidenceAsync` 后、T12 CAS 前暂停（锁外异步）。
   - 屏障内用真实签名 dep2 包 importer 安装 2.0.0，CAS 同时把 `Versions[1.0.0]=Retained`、`Versions[2.0.0]=Active`、真实 package/manifest hash、`Trust` 沿用来源，committed pointer 2.0.0；这是合法 State 赢家，不是伪造 hash。
   - 放开 T12：precheck 拒绝，未把目标 pointer 恢复到旧 v1；目标为 disabled 失败关闭（`CommittedActiveVersion=null`），未启动旧版/P5；依赖赢家 txn `b2-dependency-winner`、generation、package hash 保留。

2. `B2_T12_reverse_new_installed_plugin_appearing_is_rejected`（反向/保守图变化）
   - 目标 v1→v2（无依赖声明），真实 T12 证据读取时已安装集合为空。
   - 屏障内通过真实 dep 包 importer + State CAS 新增已提交 `sample.other`（txn `b2-reverse-winner`）。
   - 放开 T12：`CommitWithPrecheck` 的 `CheckSnapshots` 检测到新出现的 installed plugin 并拒绝；目标未恢复 v1（disabled 或仍 v2），无 P5；新依赖赢家保留。

## 真实/fake 边界

- 真实：签名包、`PackageVerifier`、`PackageImporter`、`StateStore`、`DependencyRevalidator`、`ExecuteT12Async`、`CommitWithPrecheck`、CAS、审计的发布证据。
- fake：`S5FakeHost` 的 formal start/trial/stop/publication 端口仅用于确定性触发 T12；没有真实 ALC/P5 启动。因此“未启动旧版”指 fake publication 无发布、目标 State 未恢复旧 pointer，不是真实 ALC 未加载。

## 测试修复点

- `S3Lab.BuildPackageForPluginAsync` 支持真实 dependency manifest。
- `S3Lab.CreateVerifier` 注入真实 Store `IDependencyCatalog`，不绕过 verifier。
- `S5TestSupport.CreateUpdater` 接受 verifier。
- 依赖正确安装：Bootstrap → verified Import → read current → CAS pointer+Versions；dep2 使用真实签名包并同时切换 Retained/Active、真实 hash、同来源 Trust。
- 去除 `Fact.Skip`；两例均实际运行。

## 结果
- `b2-final2.trx`：2/2。
- 先前红：`b2-forward*.trx`（PolicyDenied、DependencyMissing、State 校验、barrier 未达、disabled 断言等），未删除。

## 未覆盖
- 未跑正常全量/其他故障；不影响本两例结论。
- 反向使用“新增已安装插件”的保守图变化，不是候选 manifest 的反向依赖声明；报告已区分。

## 清单
`docs/verification/S5-R8-B2-SOURCE-MANIFEST.sha256`（当前工作树变更输入，相对路径，不自包含）。
