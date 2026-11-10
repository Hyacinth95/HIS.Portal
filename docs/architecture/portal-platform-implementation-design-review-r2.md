# PLAN-2 实施设计复审 R2

[ChatGPT 会话](https://chatgpt.com/c/6af1fc0e-2690-83e9-b785-7e68594a0fef)

结论：CHANGES REQUIRED（FG-0 未通过）

已通过门户连接器实读修订版，共 2041 行。R1 八项中 3 项 PASS、5 项仍需修正。以下为静态设计复审，未运行测试。

B01–B08 闭环判定

B01 PASS：§6.4.5 已拆分 R1 短锁、R2 锁外启动、R3 CAS；ST-060/061 覆盖重入死锁。

B02 FAIL：§6.4.4/6.4.7。最新 fence-B 损坏，旧 fence-A 与旧 active 恰好匹配，算法仍接受旧代际。修正：无法证明最高序号时拒绝自动恢复，或引入独立可信高水位。验收：新增最新槽损坏、旧槽与旧 active 匹配的负例。

B03 PASS：CAS 已覆盖 gen/rev/txnId/packageHash、空指针和旧回调；ST-056/057 对应。

B04 FAIL：§6.5.6。RT-005a/b 要求持导航租约时 T10 提交，但 drain 协议禁止该提交；测试时序自相矛盾。最终复验与 UI 挂载也未明确同一原子边界。修正：以 gate 关闭、drain、最终挂载线性化重写测试，并覆盖会话失效竞态。

B05 FAIL：§6.4.7/6.7.3。Prepared/RunningTrial 恢复旧版后，RouteGate 仍只接受 Committed/RolledBack。修正：CAS 恢复旧版事务、就绪及发布状态。验收：旧版冷启动后确实可导航。

B06 FAIL：§6.5.2/6.5.7。已成功发布的 serviceReady=true 插件，重启时未登录且启动依赖会话，仍可能被误判启动失败并 T10b。修正：该冷启动路径也支持等待会话。验收：已发布→重启未登录→登录恢复，不误回滚。

B07 PASS：§6.7.8 的 P1–P5 与 UP-120–124 已覆盖 true 持久化后发布失败、T10b 写入失败；P5 原子交换仍须实现时证明。

B08 FAIL（轻微）：任务表 43 个 ID、无缺失依赖；但 §5.3 图中 P2-040、P2-073 等连线与任务表不一致。修正：由任务表生成依赖图；D-TOPO 校验二者一致。

D-CONF 与开工门槛

冲突



技术取舍



冻结门禁




D-CONF-01



generation 管指针，revision 管写入



FG-3




D-CONF-06



T12a 复用就绪/公开序列



FG-5




D-CONF-12



允许 RolledBack + serviceReady



FG-5

三项均不直接阻塞 S0，但必须在对应冻结前完成规格确认。

最终判定： 修复 B02/B04/B05/B06/B08 后复审 FG-0。S0 本身没有政策或 ABI 前置阻塞，但按当前文档的 FG-0 规则，尚不能宣布正式开工。
