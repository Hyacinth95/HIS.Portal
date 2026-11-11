<!-- 门户连接器重建后独立复审。ChatGPT 会话：https://chatgpt.com/c/6af4406e-8c70-83e9-847a-27b472194b8c -->

# HIS.Portal｜S3 最终独立源码复审 / FG-2

非生产 FG-2：PASS

裁定日期： 2026-11-11
复审性质： 连接重建后的独立只读源码复审
执行方式： 实际调用本条选中的 Codex with ChatGPT · 门户程序连接器
源码裁定： PASS — 本次指定的三项生命周期与并发问题均已形成源码闭环，未发现新增的确定性硬阻断。

本次结论不沿用 R3–R5 失败回执作为源码证据，也不等同于生产验收、ABI 冻结或运行测试通过的独立复测。

## 一、实际连接和读取情况

| 项目 | 本次结果 |
| --- | --- |
| workspaceId | `ff48f460d884` |
| workspaceName | `his-vue-nestjs` |
| 目标子项目 | `AvaClient/HIS.Portal` |
| R4 执行证据 | 成功读取，126 行 |
| FG-2 设计条款 | 成功读取，1908 行 |
| PluginRuntime.cs | 成功分段读取 |
| ResolveKnownPending | 成功定位并读取 |
| S3R3RegressionTests.cs | 成功读取，232 行 |
| S3R4RegressionTests.cs | 成功读取，96 行 |
| R1/R2/R3 历史衔接材料 | 成功读取相关段落 |
| 修改文件 / 执行命令 | 均未进行 |

注意：连接器返回的父工作区 `isRepo=false`，不能据此断定 `HIS.Portal` 子目录不是 Git 仓库。本次也没有确认子仓库 HEAD、完整 diff 或独立计算当前文件 SHA256。

## 二、三项关键问题的源码裁定

### R3-01｜等待者不得移除 Transition 所有者的槽

**PASS** · `PluginRuntime.cs:165–190、360–390、1596–1640`

`LoadAndStartAsync` 在 `WaitTransitionAsync` 返回 `TimedOut` 或 `Cancelled` 时直接拒绝，未取得 Transition 所有权的等待者不会调用 `RemoveEmptySlot`。已取得所有权的失败路径才执行空槽清理，`RemoveSlot` 通过 `ReferenceEquals` 限定删除当前槽。R3 测试覆盖 cancel/timeout、槽仍存在、并发不得启动第二实例、启动和停止日志计数。

### R3-02｜活 ALC 重复卸载保持 Pending 和身份

**PASS** · `PluginRuntime.cs:637–703、1008–1076、1651–1702`

`StopAndUnloadAsync` 和 `UnloadAsync` 在无槽时均调用 `ResolveKnownPending`。其通过弱引用 `IsAlive` 判断存活状态；仍活时返回 `Pending=true`、`Unloaded=false`，并保留原 `AlcName`、`AlcId`。回收后才允许报告完成。`UnloadSlotAsync` 在正常卸载观察后，先将 PendingUnload 写入 `_pendingUnloads`，再执行 `RemoveSlot`。不同版本采用独立 key。R3 测试覆盖首次卸载、重复公开卸载、ALC 身份一致、回收后完成以及 V1/V2 独立回收。

### R4-01｜统一锁顺序，消除倒序嵌套

**PASS** · `PluginRuntime.cs:416–425、1557–1566、1595–1623`

本次实读确认：

- `GetState`：`_sync → slot.Gate`
- `IsCurrentIdentity`：`_sync → slot.Gate`
- `RemoveEmptySlot`：`_sync → slot.Gate`

`RemoveEmptySlot` 把槽身份核对、空条件判断及字典删除置于同一临界区，不再从 `slot.Gate` 内调用需要取得 `_sync` 的 `RemoveSlot`。同时检索了 Runtime 中的 `lock` 和清理调用位置，未发现这两把锁的反向嵌套路径。R4 回归使用 4 个并发读者与 200 次失败 Load，检查空槽清理与状态读取能够完成。

## 三、回归测试充分性与限制

R3 的 5 项测试与 R4 的 1 项测试，针对原缺陷提供了可区分旧行为的断言。

其中 R3 等待者测试通过延长卸载观察窗口，验证等待者不会提前删除当前槽；R3 Pending 测试通过保留强引用观察 ALC 未回收的状态。

R4 回归在 `PluginLoader` 接收材料后、赋值 `slot.Plugin` 前触发失败，以覆盖空槽清理路径。它使用有界等待和正常完成条件，结合源码锁顺序审计提供证据。

限制： R4 是并发压力回归，不是证明所有线程交错均安全的形式化验证；它也没有在旧的倒序锁实现上实际运行死锁复现。因此本次 PASS 是针对指定设计不变量的源码裁定，不是对全部潜在并发行为的绝对保证。

## 四、归档工程证据与复用边界

本次实际读取 `S3-R4-EXECUTION-EVIDENCE.md`，确认归档记录如下：

| 验证项目 | 归档结果 | 本轮独立重跑 |
| --- | --- | --- |
| S3 Debug | 80/80 | 否 |
| S3 Release | 80/80 | 否 |
| S0 baseline Debug/Release | 各 23/23 | 否 |
| S0 Unit Debug/Release | 各 64/64 | 否 |
| S1 Packaging Debug/Release | 各 182/182，复用 R2 | 否 |
| S2 State Debug/Release | 各 96/96，复用 R2 | 否 |
| S1 向量 | 各 49/49，复用 R2 | 否 |
| Windows smoke | 83/83 必需项 | 否 |
| 正向门禁 | G1–G5、DG-1 | 否 |
| 负向门禁 | 19/19 拒绝 | 否 |
| 全量逐项目装配 | 各 445/445 | 否 |

445 项的准确性质： `23 + 64 + 182 + 96 + 80 = 445`，是 Debug/Release 分别按项目汇总的覆盖计数，并非 R4 在相同时间重新执行了全部 445 项。

R4 新执行了 Runtime、S0 相关测试及发布、smoke、门禁；S1 Packaging、S2 State、49 项向量和 TestBuild 采用历史归档复用。

复用的依据是 R3/R4 所述 Runtime 局部修改未涉及这些项目的源码和配置。这个理由在变更范围确实成立时合理，但本轮未独立核对完整 Git diff、归档 TRX 原件和 SHA256，故不能将其提升为已经独立验证的构建来源一致性证明。

归档还明确记录未运行 `run-s3-verification.ps1 -Full` 单脚本，采用逐项目命令组合；R4 文件中列出的 Git、构建环境及文件指纹也属于归档陈述。

## 五、FG-2 设计条件与阶段边界

实读设计文档第 1908 行，FG-2 要求：

- S3 通过。
- S2 P2-043/044 恢复验收完成。
- 中性插件独立编译。
- PageKey、租约及页面状态测试。
- 不冻结插件 ABI。

本次源码检查对 S3 生命周期闭环作出独立 PASS 裁定；其他条件依赖已读取的 R2/R4 工程归档和相关测试记录，并未在本轮重新执行。

R1/R2 历史材料说明此前的可信加载、PageHold 归还、PageKeyMismatch 清理、Host 打开失败撤回及异常释放等问题已建立修复与回归证据。本次没有逐行重审这些 Host、Packaging、State 的全部实现，所以其结论属于有明确来源的历史证据沿用，而非此次新增的独立源码审计覆盖。

## 六、硬阻断与最终裁定

| 裁定对象 | 结果 |
| --- | --- |
| R3-01 等待者槽所有权 | PASS |
| R3-02 PendingUnload 和 ALC 身份 | PASS |
| R4-01 锁顺序统一 | PASS |
| 指定 Runtime 回归断言 | PASS（源码审查） |
| R4 工程验证记录 | 已读取，非独立重跑 |
| 非生产 FG-2 | PASS |
| 插件 ABI 冻结 | 未授权 |
| 生产发布 / RG-4 | 未授权 |

本轮没有发现需要列出源码行号和最小防御测试的新增确定性硬阻断。 这不表示整个 Runtime 已完成穷尽式审计。

最终结论：基于本次真实源码读取、R3/R4 回归测试实现及明确标注复用范围的工程证据，HIS.Portal S3 可以获得非生产 FG-2 PASS，可作为后续阶段评审的输入。

但这不是生产批准，也不解除后续 S4/S5、正式 PKI/ACL、断电一致性、ABI 与格式冻结等独立门槛。将本次裁定正式归档时，应保留“独立源码 PASS、工程运行证据采用归档、部分验证沿用 R2、未复核构建原件及完整 Git 状态”的限定，避免扩大结论范围。
