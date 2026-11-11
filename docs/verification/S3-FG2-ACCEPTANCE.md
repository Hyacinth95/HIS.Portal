# HIS.Portal S3 / FG-2 验收

**2026-11-11，S3 源码复审通过，非生产 FG-2 通过。** ChatGPT 通过重建后的门户连接器实读 Runtime、R3/R4 回归、实施设计 §8.1 及工程证据。复审确认转换等待者不再移除当前所有者的实例槽、旧 ALC 存活时保持待回收状态并保留身份，以及 Runtime 的实例槽锁顺序一致。[复审记录](S3-CHATGPT-REVIEW-R6.md) · [ChatGPT 会话](https://chatgpt.com/c/6af4406e-8c70-83e9-847a-27b472194b8c)

S3 的中性插件由独立项目编译，以测试证书签名，经过 State 权威快照核对和 S1 复验，在可回收 ALC 中启动。真实 Windows/Avalonia 标签测试覆盖 PageKey 去重、草稿保留、失败撤回、关闭释放和卸载。S0 Windows smoke 的 83 个必需项、G1–G5、DG-1 及 19 个门禁负例均通过。[S3 实施证据](S3-EXECUTION-EVIDENCE.md) · [最终执行证据](S3-R4-EXECUTION-EVIDENCE.md)

最终源码重新运行 S3 Debug/Release 各 80 项及 S0 各 87 项。S1 各 182 项和 49 个签名向量、S2 各 96 项和六个恢复切点复用 R2 执行记录，合计每套配置覆盖 445 项。ChatGPT 读取归档记录并独立复核指定源码。Codex 核对原始 TRX、Windows smoke 和最终 Runtime、回归文件的 SHA-256。[R2 工程证据](S3-R2-EXECUTION-EVIDENCE.md) · [R4 文件指纹](S3-R4-EXECUTION-EVIDENCE.md#5-source-fingerprint-与复用边界)

基线提交 `2d3b87398887d14d20ee8d460d4c888c28922aa3`。送审工作树包含 41 个 S3 源码、项目和测试文件。按仓库相对路径排序，以 UTF-8 记录文件 SHA-256 与路径并以 LF 分隔，清单 SHA-256 为 `553C4A6AB1DEC1ABB0EEF188D2551F54C707709EA148E5ADBF7D34787781F537`。

本次验收范围为 S3 非生产工程，S4 的会话、权限、租约与路由闸门以及 S5 更新流程各有独立验收。插件 ABI、State 和包格式冻结及生产发布沿用各自门禁。
