# PLAN-1 VERDICT

**技术验证：PASS（A 8/8、B 9/9、C 16/16，串联运行退出码 0）。**
**正式选型：未批准；正式 SDK / Runtime / Updater 编码仍为 BLOCKED。**

| 工作流 | 结论 | 关键证据 |
|---|---|---|
| A Avalonia UI / ALC / 生命周期 | **PASS** | 真实 Win32 窗口 `hwnd=0x5F51B9C`、`IsWindowVisible=true`；两个插件分别解析私有依赖 1.0.0.0 / 2.0.0.0；控件真实挂载/移除；页面/程序集/ALC 弱引用可回收，故意持有引用时不可回收；脏页/保存失败/三类租约/三入口拒绝均被记录 |
| B NuGet 作者签名 / 信任 | **PASS** | 官方 `NuGet.Packaging` 生成真实作者签名；合法包接受；无签名、坏签名、内容篡改、非允许发布者、撤销、证书过期、撤销数据过期、伪根全部拒绝；测试根仅在进程内 `CustomRootTrust` |
| C JSON + journal + 备份 | **PASS** | 5 个提交点真实子进程 `Process.Kill`；旧/新/禁用结果可解释；`File.Replace` 指针 + 备份；C12 双进程一提交一 exit 21；C15 恢复 exit 22；C16 三次 no-op 同指针；损坏快照/指针禁用而不回退 |

复现（已验证，退出码 0）：

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File experiments/plan-1/scripts/run-all.ps1
```

## 关键发现

1. Avalonia 12 的实际桌面 `TabControl` 需要控件主题；缺主题时内容不会进入可视树，必须用 `Avalonia.Themes.Fluent`，并以 `TopLevel.GetTopLevel(control)` 判定挂载，否则会误判。
2. 默认 ALC 能共享 UI 契约/`Control` 类型身份，但**不能**卸载，也不能同时承载同一简单名的两个版本；私有依赖隔离和卸载必须用可回收 ALC，并显式共享 `Avalonia*`、契约与 BCL。
3. 一个残留静态引用/事件订阅/定时器/缓存委托就足以阻止整个 ALC 回收；本实验用反例证明了这一点。
4. NuGet 作者签名可以离线用官方 API 生成；但官方 `dotnet nuget sign` 的 PFX 路径不带额外根证书，`--allow-untrusted-root` 也无法补 `PartialChain`；`dotnet nuget verify` 则强制依赖 OS 信任库。未写信任库，改用官方签名 API + 独立链/pin/撤销判定。
5. 发布者身份用 **SPKI SHA-256 pin**，而不是仅证书指纹；撤销表使用 detached CMS 由测试根签名后才采用，并带 `NextUpdate`，可表达“离线撤销数据过期”。
6. JSON 快照 + journal + `File.Replace` 的提交点在“意图、Trial、替换前、替换后、完成日志、回滚”均可判定权威版本；损坏时禁用而非静默回退；同插件并发只能有一个提交者。
7. 独立进程终止不等于断电。本实验没有、也不能声称验证掉电一致性。

## 必须随结果引用的限制

- **ALC 不是安全沙箱**：插件仍在可信进程内全权限运行，可直接访问文件系统/网络/Win32。
- **Trial 能力门不是安全沙箱**：只约束本实验中合成的 SDK 能力（宿主写、事件、通知、后台任务、候选路由），不提供 OS ACL、AppContainer 或进程隔离。
- **进程终止 ≠ 断电**：使用真实 `Process.Kill`/TerminateProcess，写入调用 `FlushFileBuffers`；没有掉电、磁盘缓存丢失或卷拔出测试。
- **测试证书只在进程内**：未写 OS 信任库、未建全局凭证、未访问真实服务；没有 RFC3161 时间戳，过期/撤销过期用可注入时钟模拟；撤销是测试策略，不是生产 OCSP/CRL。
- **范围受限**：仅 Windows x64、同卷 NTFS、合成插件与合成数据；未验证网络文件系统、多 Windows 会话、生产规模并发或真实患者数据。

## 技术候选 vs 正式选型

| 项目 | 本次证明 | 仍待正式决定 |
|---|---|---|
| UI 契约 / ALC 加载器 | 共享类型身份、私有依赖双版本、可回收卸载、Tab 挂载/移除的**技术可行性** | D1、D3、D4 的正式 ABI、共享清单、页面状态契约 |
| 包格式 / 发布者信任 | 作者签名 NuGet 可区分合法/恶意向量；自定义链+pin+撤销策略可执行 | D5、D6、D10：包格式、信任根、发布者映射、离线撤销政策 |
| 持久化 / 回滚 | JSON+journal+备份+原子指针在终止/并发/损坏下可解释 | D7–D9、D11：正式介质、提交闸门、恢复失败范围、依赖策略 |
| Trial / 健康 | 候选不接管公开路由，健康通过且持久化完成才提交 | D8、D12：正式激活状态机、无副作用健康 ABI |

**没有**把上述任何一项写成正式选型；A/B/C 只提供 PLAN-1 技术证据，不批准 D1–D12。

## 阻塞与下一步

- 正式宿主、SDK、Runtime、Updater：**BLOCKED**，直到 B/C 规格统一、关键验证被评审、D1–D12 中影响实现的决定获批。
- 需要用户/授权评审方明确：D5 包格式、D6 发布者信任根与 keyId/SPKI 绑定、D10 离线撤销窗口与时钟可信度、D7/D8/D9 的持久化/试运行/回滚政策。
- 建议仅将本目录作为证据输入；不要据“测试通过”直接冻结 ABI 或启动正式实现。

## 磁盘说明

任务开始时“F 约 273 MiB”已过时；用户随后实测 **F 37.84 GiB、D 8.43 GiB**。已保留既有 `D:\HIS.Portal-Plan1-Lab`，未迁移、未因空间变化重跑；最终构建后 D 约 7.28 GiB、F 约 37.83 GiB。全部构建/证书/缓存/日志/证据在 D 盘实验目录；F 盘仅实验源码、文档和结果 JSON。
