# S0 实施复审 R1

[ChatGPT 会话](https://chatgpt.com/c/6af1fc0e-2690-83e9-b785-7e68594a0fef)

结论：CHANGES REQUIRED｜FG-1 暂未通过

已通过指定门户连接器直接读取未跟踪源码、解决方案、门禁及 S0 证据。发现 2 项阻塞缺陷。

阻塞缺陷

B-S0-01｜诊断页关闭后事件订阅泄漏

位置：Navigation/PlatformPages.cs:130、HostPageHost.cs:47。

复现：反复打开/关闭诊断标签。DiagnosticsView 订阅 HostDiagnostics.Changed，关闭时没有退订；诊断对象持续引用旧视图。

修正：实现明确的事件解绑与视图释放协议。

验收：重复开关 100 次，弱引用可回收，事件订阅数不累积。

B-S0-02｜G2/G3 未严格失败关闭

位置：tools/HIS.Portal.Gates/MetadataGate.cs:86–101。

复现：向程序集扫描目录加入损坏的 .dll，读取异常仅记录 Skipped，门禁仍可能 PASS。

修正：明确区分合法 Native DLL 与元数据读取失败；未知或无法验证的 DLL 必须拒绝。

验收：新增损坏 PE、不可读 DLL 负样本，要求非零退出。

非阻塞验证缺口

仓库 S0-EVIDENCE.md 记录 60/60 测试通过、21 项 Windows smoke 检查、6 项负向门禁通过；但原始日志及截图位于 D:\HIS.Portal-S0-Lab，连接器无法直接读取。本轮这些结果仅来自仓库记录。

真实脏页退出确认按钮未实测；目前由单元测试覆盖协调逻辑。

单实例激活已有实测记录，但跨 RDP、不同权限会话尚未验证。

其余判断： S0 空宿主、零业务引用、单实例基本路径、G1/G4/G5/DG-1 逻辑未发现新的阻塞。

修复上述两项并补充负向验收后，可申请 FG-1 复审。本轮只读，未运行命令或修改文件。
