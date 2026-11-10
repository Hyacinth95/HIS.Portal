# PLAN-2 实施设计复审 R3

[ChatGPT 会话](https://chatgpt.com/c/6af1fc0e-2690-83e9-b785-7e68594a0fef)

结论：CHANGES REQUIRED｜FG-0 未通过

已实读门户连接器中的 2093 行修订版。R2 五项复审：B06、B08 PASS；B02、B04、B05 未完全关闭。

B02 FAIL（§6.4.1/4/7）：ST-062–064 已补齐，但 §6.4.4 末尾仍写“一个槽损坏用另一个有效槽”，与 fail closed 冲突。且插件 A 已安装后，首次安装 B 时 store 根非空，bootstrap 条件无法满足。删除旧规则，明确按插件初始化；增加第二插件首装测试。

B04 CHANGES REQUIRED（§6.5.6）：原子挂载及 RT-005a–g 时序已修正，但“CreatePage/CreateView 在租约之外执行”与 drain 计数语义冲突。明确准入租约从判定持续到挂载/放弃，测试创建过程中 GateClose 不得提前完成 drain。

B05 FAIL（§6.4.7/6.7.3）：RunningTrial 覆盖当前事务后，旧 Committed/RolledBack marker 未明确持久保存。复现：Prepared→RunningTrial→崩溃，无法确定性恢复旧事务身份。增加权威快照内旧状态证据，RT-041 验证实际导航。

B06 PASS：UP-114–117 已覆盖历史 Published、等待登录及权限变化。

B08 PASS：§5.3 已改为任务表唯一权威。

T12 先 CAS 指针、后冷启动；预 T10 不增代际：PASS。

修复上述三处后可重审 FG-0。FG-3/FG-5 与生产门禁独立，不阻塞 S0。未修改文件、未运行测试。
