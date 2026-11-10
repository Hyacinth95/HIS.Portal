# PLAN-1｜隔离技术验证

状态：**技术验证完成，A/B/C 全部通过；正式 SDK / Runtime / Updater 与 D1–D12 政策仍未批准。**

本目录只包含隔离实验：中性插件、合成持久化数据、临时测试证书。它不是生产代码，不被任何生产项目引用，也没有修改 `src/`、`tests/`、四份 ADR、解决方案或生产配置。未执行任何 Git 提交或推送。

## 1. 最终结果（一次 `run-all` 串联执行）

| 工作流 | 检查 | 结果 | 退出码 | 原始证据 |
|---|---|---|---|---|
| A：Avalonia UI / ALC / 页面生命周期 | 8 | **8 PASS / 0 FAIL / 0 BLOCKED** | 0 | [`results/A.json`](results/A.json)、[`A/README.md`](A/README.md) |
| B：NuGet 作者签名与信任判定 | 9 | **9 PASS / 0 FAIL / 0 BLOCKED** | 0 | [`results/B.json`](results/B.json)、[`B/README.md`](B/README.md) |
| C：JSON + journal + 备份 / 故障恢复 / 并发 | 16 | **16 PASS / 0 FAIL / 0 BLOCKED** | 0 | [`results/C.json`](results/C.json)、[`C/README.md`](C/README.md) |

串联入口（已验证，退出码 0）：

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File experiments/plan-1/scripts/run-all.ps1
# transcript: D:\HIS.Portal-Plan1-Lab\logs\run-all-20261109-190020.log
# summary:    experiments/plan-1/results/run-all-summary.json
```

单工作流：

```powershell
pwsh -NoProfile -File experiments/plan-1/A/run.ps1
pwsh -NoProfile -File experiments/plan-1/B/run.ps1
pwsh -NoProfile -File experiments/plan-1/C/run.ps1
```

`run-all.ps1` 真实记录每个子进程退出码；本次 A=0、B=0、C=0，整体退出码 0。

| 实际命令 | 退出码 | 说明 |
|---|---|---|
| `pwsh -File experiments/plan-1/A/run.ps1` | 0 | 主机 8/8；host 退出码 0 |
| `pwsh -File experiments/plan-1/B/run.ps1` | 0 | 验证器 9/9；`dotnet pack`/sign/verify 子步骤均 0 |
| `pwsh -File experiments/plan-1/B/cli-probe.ps1` | 0 | 预期内部结果：CA 签名 1、自签名 0、官方 verify 1；脚本本身校验该模式后返回 0 |
| `pwsh -File experiments/plan-1/C/run.ps1` | 0 | harness 16/16；子进程退出码见 `results/C.json` 的 `evidence.pids/exitCodes` |
| `pwsh -File experiments/plan-1/scripts/run-all.ps1` | 0 | A/B/C 三个子进程均 0 |

## 2. 环境、磁盘与路径边界

- Windows `10.0.22621`（x64），Windows 会话 `1`，交互式桌面可用。
- 用户级 .NET SDK `10.0.403`，运行时 `10.0.14`：`%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`。
- Avalonia `12.1.2`（与正式项目一致）。`Avalonia.Themes.Fluent` 12.1.2 不在只读归档中，首次从官方 nuget.org 还原并缓存在 D 盘实验缓存；没有使用非官方源。
- 持久化实验盘：`D:`，文件系统 **NTFS**，卷序列号 `3963537047`；store、staging、evidence 同卷。
- **磁盘更正**：任务开始时“F 盘约 273 MiB”已过时。建立实验目录前实测 D 盘可用 `9,241 MiB`；用户随后实测 **F 37.84 GiB、D 8.43 GiB**。本实验保留已建立的 `D:\HIS.Portal-Plan1-Lab`，未迁移、未因空间变化重跑。当前构建完成后 D 约 7.28 GiB、F 约 37.83 GiB（19:12）。
- 源码只在 `experiments/plan-1/` 新建；全部 obj/bin、NuGet 缓存、插件 bundle、证书、测试临时目录、日志、证据位于 `D:\HIS.Portal-Plan1-Lab\`。F 盘只新增实验源码、README/VERDICT、`results/*.json` 与很小的 A 证据副本。
- 未写 OS 信任库、未创建全局凭证、未访问真实服务/配置/日志/患者数据、未签发生产证书。
- **工作区原有改动**：本实验开始前工作区已存在其他未提交改动（`docs/`、`src/`、`tests/`、根 `README.md` 等，时间戳早于本实验）。本次未修改这些文件；`git status` 中除 `experiments/plan-1/` 外的条目均非本实验产生。未执行 Git 提交或推送。

## 3. A：Avalonia 实际桌面宿主、ALC 与页面生命周期

入口：`A/run.ps1`，最终 transcript `D:\HIS.Portal-Plan1-Lab\logs\A-20261109-190026.log`。

| 检查 | 状态 | 关键观测 |
|---|---|---|
| `DESKTOP-HOST` | PASS | 真实 Win32 窗口：`sessionId=1`，`hwnd=0x5F51B9C`，`IsWindowVisible=true`，`Avalonia.Win32.WindowImpl`；`Avalonia.Headless` 程序集未加载 |
| `TYPE-IDENTITY-DEFAULT` | PASS | 默认 ALC 中插件工厂与宿主共享同一个 `IPluginPageFactory` `Type`；v2 `LoadFrom` 出现 `FileLoadException`（同名程序集已加载），默认 ALC 单版本限制被记录而非隐藏 |
| `TWO-PLUGIN-VERSIONS` | PASS | Alpha 私有依赖 `Plan1.PrivateDep 1.0.0.0`，Beta `2.0.0.0`；两个独立可回收 ALC，程序集对象不同；`Avalonia.Controls 12.1.2.0` 来自 Default ALC |
| `TAB-MOUNT-REMOVE` | PASS | 两个插件控件真正进入 `TabControl` 可视树；选中时 `TopLevel.GetTopLevel(control) == window`，移除后为 `null` |
| `UNLOAD` | PASS | 页面/程序集/ALC 三个 `WeakReference` 全部死亡；故意保留宿主事件总线引用时保持存活，清除后再次全部死亡 |
| `PAGE-STATE-AND-SAVE` | PASS | 活动/隐藏脏页阻止切换与关闭；保存失败进入 `SaveFailed` 且 `IsDirty=true`、草稿哈希不变；重试成功转 `Saved`；用户取消关闭不丢状态 |
| `LEASES` | PASS | 后台任务、回调订阅、原生资源三类租约逐一阻止 `CanStop`；只有三者全部释放后才允许 |
| `ENTRY-POINTS` | PASS | 菜单、外部激活、会话恢复三个入口走同一策略，在脏页+租约期均被拒绝且来源不同；清理后允许 |

**A 的实现要点**：`Avalonia.Themes.Fluent` 是必需的；没有控件主题时 `TabControl` 不会实例化选中内容，会把“已挂载”误判为 `null`。Avalonia 12 已移除公开 `GetVisualRoot()`，本实验使用 `TopLevel.GetTopLevel(visual)`。

## 4. B：真实 NuGet 作者签名与独立信任判定

入口：`B/run.ps1`，最终 transcript `D:\HIS.Portal-Plan1-Lab\logs\B-run-20261109-190515.log`；官方 CLI 限制另见 `D:\HIS.Portal-Plan1-Lab\logs\B-nuget-cli-probe.log`。

| 向量 | 状态 | 决策 | 原因 |
|---|---|---|---|
| `valid` | PASS | ACCEPT | 官方 NuGet 作者签名有效；链到测试根；SPKI pin 命中；签名撤销策略新鲜 |
| `unsigned` | PASS | REJECT | `UNSIGNED` |
| `bad-signature` | PASS | REJECT | `.signature.p7s` 被篡改，CMS 校验失败 |
| `content-tampered` | PASS | REJECT | 签名后修改内容，`INTEGRITY_INVALID` |
| `other-publisher` | PASS | REJECT | 签名/链有效但不在发布者 pin 集合 |
| `revoked` | PASS | REJECT | 发布者 pin 命中，但序列号在已签名撤销策略中 |
| `offline-expired` | PASS | REJECT | 注入校验时钟越过证书 `NotAfter` |
| `revocation-stale` | PASS | REJECT | 注入时钟越过撤销策略 `NextUpdate`（按“新激活失败关闭”测试） |
| `untrusted-rogue-root` | PASS | REJECT | CMS 有效但链不能到达固定测试根，且 pin 不命中 |

**真实签名**：`B/Signer` 调用官方 `NuGet.Packaging.Signing` 的 `AuthorSignPackageRequest` + `SigningUtility.SignAsync`，`AllowUntrustedRoot=true`，通过 `AdditionalCertificates` 把测试根带入签名链；生成真实 `.signature.p7s`（Author、SHA256）。验证器再用官方 `PackageSignatureVerifier`（`AllowUntrusted=true`）核验签名/完整性，并独立完成 CMS 密码学校验、`CustomRootTrust` 链、SPKI SHA-256 pin、detached CMS 撤销策略验签和可注入时钟。

**官方 CLI 的实际阻塞**（可核验，未降级规则）：
- `dotnet nuget sign <pkg> --certificate-path allowed.pfx --allow-untrusted-root` → 退出码 1，`NU3018 PartialChain`：CLI 未把 PFX 中的测试根加入链构建；没有写 OS 信任库绕过。
- 同一命令改用自签名 PFX → 退出码 0，但只有自签名链，不能验证 CA 链。
- `dotnet nuget verify` → 退出码 1，`NU3018 信任提供程序不信任签名证书`：官方 verify 没有 allow-untrusted 开关，依赖机器信任库。

测试根：`CN=PLAN1 Test Root CA`，SHA-1 `4BB0EFA50DFBDA52513BEC2FD6145B5B388E3DDE`；撤销策略 `NextUpdate=2026-11-16T11:07:16Z`；证书/PFX/`certs.json` 在 `D:\HIS.Portal-Plan1-Lab\certs`，向量包在 `D:\HIS.Portal-Plan1-Lab\artifacts\vectors`。

## 5. C：同卷 NTFS JSON + 备份 + journal

入口：`C/run.ps1`，最终 transcript `D:\HIS.Portal-Plan1-Lab\logs\C-20261109-190854.log`；run id `20261109-190854`，证据 `D:\HIS.Portal-Plan1-Lab\C\evidence\20261109-190854`。

| 检查 | 状态 | 关键观测 |
|---|---|---|
| `C1` 环境 | PASS | D: NTFS 同卷；store/evidence 同卷；所有数据路径避开 F: |
| `C2` 正常升级提交 | PASS | 1.0.0 gen1 → 1.1.0 gen2；intent → trial → graph → promote → `File.Replace` → completed；5/5 能力拒绝 |
| `C3` Trial 能力门 | PASS | HostWrite、EventPublish、Notification、BackgroundTask、PublishRoute 全部拒绝；候选路由 Trial 期不可见、提交后可见 |
| `C4` intent 后终止 | PASS | 子进程 PID 193956，外部终止 exit `-1`；恢复 `recovered-abort`，权威仍 1.0.0 gen1；二次恢复 no-op |
| `C5` Trial 后终止 | PASS | 子进程外部终止；权威保持 1.0.0 gen1，staging 被清理 |
| `C6` 指针替换后、完成日志前终止 | PASS | 子进程外部终止；恢复 `recovered-commit`，权威 1.1.0 gen2，追加 `recovery-completed` |
| `C7` 回滚中终止 | PASS | 外部终止；恢复 `recovery-aborted`，权威 1.0.0 gen1 |
| `C8` 完成日志后、清理前终止 | PASS | 权威 1.1.0 gen2；恢复 no-op，只清理 staging |
| `C9` Trial 健康失败 | PASS | 子进程 exit 12；官方指针字节完全不变；无 staging |
| `C10` 权威快照损坏 | PASS | 恢复 `Disabled/SNAPSHOT_FILE_HASH_MISMATCH`；备份存在但不回退；后续 update exit 33 拒绝 |
| `C11` 权威指针损坏 | PASS | 哈希不匹配/格式损坏均 `Disabled`，无备份回退，恢复不篡改指针 |
| `C12` 同插件双进程 | PASS | 第一个 writer exit 0 提交；第二个 exit 21 `lock-busy`（mutex-wait-timeout）；单指针 |
| `C13` 反向依赖复验 | PASS | beta 不兼容/不健康时 alpha 升级 exit 31 被阻止；beta 升级后 alpha 2.0.0 才提交 |
| `C14` 跨插件并发 | PASS | 并发升级最终 alpha=2.0.0 gen2、beta=2.0.0 gen2，依赖图一致 |
| `C15` 写者持锁时恢复 | PASS | 恢复 exit 22 `RECOVERY_BUSY`，指针不变；写者退出后恢复 no-op |
| `C16` 重复恢复幂等 | PASS | 三次 no-op；三次报告同一指针哈希；intent/completed/snapshot 计数不变 |

**C 的边界**：`Process.Kill`（TerminateProcess）是真实子进程终止，但**不等于断电**；所有写入调用 `FlushFileBuffers`，未做掉电/磁盘缓存丢失测试。受限 Trial 是可信进程内的 SDK 能力门，**不是安全沙箱**，不能阻止插件直接访问文件系统/网络。互斥是会话内命名 Mutex + `FileShare.None` 锁文件；未验证跨会话/网络文件系统。

## 6. 不能由本实验得出的结论

- 不证明生产 SDK、Runtime、Updater、宿主或四份 ADR 已可实施；正式实现仍为 **BLOCKED**。
- 不批准 D1–D12；A/B/C 只是技术证据，不是正式选型。
- ALC 只解决加载/卸载/类型身份，不是安全边界。
- Trial 能力门只约束 SDK 表面，不提供 OS ACL/AppContainer/进程隔离。
- B 的撤销/离线策略是测试策略；没有 RFC3161 时间戳、真实 OCSP/CRL、真实发布者信任根或仓库 countersignature。
- C 未验证断电、跨卷、网络共享、多 Windows 会话、真实插件数据或生产规模并发。

## 7. 证据索引

- `results/A.json`、`results/B.json`、`results/C.json`、`results/run-all-summary.json`
- `D:\HIS.Portal-Plan1-Lab\logs\run-all-20261109-190020.log`
- `D:\HIS.Portal-Plan1-Lab\A\artifacts\A-host-evidence.json`（及 `A/artifacts/` 副本）
- `D:\HIS.Portal-Plan1-Lab\artifacts\vectors\`、`D:\HIS.Portal-Plan1-Lab\certs\`
- `D:\HIS.Portal-Plan1-Lab\C\evidence\20261109-190854\`（每个场景保留 store、子进程日志、报告、manifest）
- 各工作流 `README.md` 与 `VERDICT.md`
