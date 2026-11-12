# HIS.Portal S4 非生产验收

**2026-11-12，P2-060～P2-063 通过非生产验收。** 网页 ChatGPT 通过「Codex with ChatGPT · 门户程序」实读 R3 源码及回归，确认 State 写协调成为强制协议，四个真实标签激活入口共用导航准入，自动停用通过共享租约协调。复审同时核对会话与提交串行、所有权释放及审计后的能力句柄检查，未发现新的确定性阻断。[规划及 R1～R3 独立复审](https://chatgpt.com/c/6af4406e-8c70-83e9-847a-27b472194b8c)

| 范围 | Debug | Release | 证据来源 |
| --- | ---: | ---: | --- |
| Runtime 非 UI 及真实 Avalonia UI | 158/158 | 158/158 | R3 TRX，含 S3 与 S4 |
| State | 98/98 | 98/98 | R3 TRX，六个崩溃切点的过滤回归各 9/9 |
| S0 基线及 Unit | 87/87 | 87/87 | R3 基线 TRX 与 Codex 补跑 Unit TRX |
| Packaging | 182/182 | 182/182 | 复用 R2 TRX，R3 未修改其项目输入 |
| 每配置合计 | 525/525 | 525/525 | 其中 343 项为 R3 新跑 |

Codex 核对两配置原始 TRX、Windows smoke JSON 的 83 个必需项及源码清单中的全部 59 个文件。R3 工程记录包含 G1–G5、DG-1 和 19 个预期拒绝的门禁负例。报告保留修复前失败与最终结果的区别。[R1 工程证据](S4-EXECUTION-EVIDENCE.md) · [R2 工程证据](S4-R2-EXECUTION-EVIDENCE.md) · [R3 工程证据及复验路径](S4-R3-EXECUTION-EVIDENCE.md)

基线为 `23fb512c6f69e7bf8a59c3e56d1d18502d28ea59`。送审工作树含 27 个修改和 32 个新增源码、项目及测试文件。[59 文件指纹清单](S4-R3-SOURCE-MANIFEST.sha256) 的 SHA-256 为 `F949E5710D6DFE956F9BADA23C5753001C2A5AFAE6ED2BEB9BF8C82EA29B8613`。

验收范围采用签名中性插件和显式非生产配置。插件目录及身份切换按钮留给后续接入。S5 更新事务、生产身份与站点政策、ACL、断电、格式及 ABI 冻结遵循各自门禁。
