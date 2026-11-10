# PLAN-1-C｜T10 / T10a / T10b 就绪增量报告

状态：**T10 增量 9/9 通过；原 C 回归 16/16 通过**。本报告只补 C 的 `serviceReady` / 实例双条件，不改变 A/B、正式代码、规格、ADR、OS 信任库或生产资源。

## 1. 本次补的是什么

最新 F6 要求 T10 提交时 `serviceReady=false`，T10a 正式启动成功后先把 `serviceReady=true` **持久化**，然后路由闸门才可发布；路由必须同时满足：

1. 权威快照的 `committedActiveVersion` / `generation` 与目标一致；
2. 持久化的 `serviceReady=true`；
3. **本进程**同版本实例已正式启动且就绪。

原 C 的 16 项只验证指针/快照/回滚，没有独立的 `serviceReady` 和“本进程实例”条件。本次用最小、明示非正式 ABI 的模型补齐：

- `readiness.json` 是独立、带 SHA-256 哈希的持久化就绪旁路记录；T10 写 `false`，T10a 写 `true`。这是对“权威快照内 serviceReady”的**最小模拟**，不是正式快照格式。
- `T10RouteGate` 同时校验：状态非禁用、指针/快照校验、readiness 的 generation/version/contentHash、`serviceReady=true`、当前 PID 的实例、同 generation/version、`Started && Ready`。
- 崩溃后没有原实例：恢复使用**中性冷启动实例**（candidate-A 风格），先启动并确认实例，再允许路由。**Candidate B（同实例上下文提升）没有建模、没有验证**；formal A/B ABI 仍未选择。

## 2. 场景与结果

运行入口：

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File experiments/plan-1/C/run-t10.ps1
# 最终结果：T10 9/9；原 C 回归 16/16；退出码 0
```

最终 transcript：`D:\HIS.Portal-Plan1-Lab\logs\C-T10-20261109-234207.log`
机器结果：`experiments/plan-1/results/C-T10.json`
回归结果：`experiments/plan-1/results/C-regression.json`
场景证据：`D:\HIS.Portal-Plan1-Lab\C\T10\20261109-234207\`
回归证据：`D:\HIS.Portal-Plan1-Lab\C\regression\20261109-234207\`

| ID | 真实故障/操作 | 结果 | 关键断言 |
|---|---|---|---|
| `T10-N1` | 正常 T10→T10a，无 kill | **PASS** | T10 先提交 `serviceReady=false`；实例启动后先落盘 true 再允许路由；原进程退出后无实例仍拒绝，冷启动实例后才允许；恢复无新提交 |
| `T10-C1` | T10 commit 后、启动前 `Process.Kill`（exit `-1`） | **PASS** | 指针 gen2、`serviceReady=false`、路由 `SERVICE_NOT_READY`；恢复 T10a 后落盘 true，只有冷启动实例就绪才允许新路由；二次恢复 no-op |
| `T10-C2` | 实例已启动、ready 落盘前 kill | **PASS** | 内存实例启动但 `serviceReady=false`，路由仍关闭；恢复完成 T10a，新路由仅在实例就绪后可见 |
| `T10-C3` | `serviceReady=true` 落盘后、实例 ready 前 kill | **PASS** | 进程终止后无原实例，`INSTANCE_NOT_RUNNING`；恢复冷启动并确认新实例后才允许路由 |
| `T10-B1` | T10b 启动失败（exit `40`） | **PASS** | 恢复 gen1/1.0.0，旧路由可用；候选新路由不可见；写 quarantine；重复恢复无新提交 |
| `T10-B2` | T10b 就绪持久化失败（exit `40`） | **PASS** | 旧版恢复、候选路由从不公开 |
| `T10-B3` | T10b 发布失败（exit `40`） | **PASS** | 发布前 route gate 可允许，发布失败后 T10b 关闭新入口并恢复旧版，仅旧路由 |
| `T10-B4` | T10b 回滚中 kill（exit `-1`） | **PASS** | 回滚期间路由关闭；新进程恢复完成旧版恢复；二次恢复 no-op、指针字节不变 |
| `T10-B5` | 无合格旧版（drop old） | **PASS** | 目标插件 `Disabled`、路由关闭；重复恢复 `disabled-noop`、无新提交（exit `41`） |

`T10-C1/C2/C3` 覆盖“T10 后未启动 / 启动后落盘前 / ready 已落盘但恢复实例未就绪”；`T10-B1/B2/B3` 覆盖 T10b 的启动失败、就绪持久化失败、发布失败三个分支；`T10-B4` 覆盖回滚中再次终止；`T10-B5` 覆盖无旧版禁用。

## 3. 原 C 回归

原 16 项全部 **PASS**，未因 T10 增量改变：

- `C1–C16`：16/16，0 FAIL/0 BLOCKED，`run-all` exit 0。
- 结果文件：`experiments/plan-1/results/C-regression.json`（本次新写，不覆盖旧的 `results/C.json`）。
- 旧证据：`results/C.json` 仍是上一轮 `run 20261109-190854` 的 16/16，mtime `2026-11-09 19:11:45`，未被本次修改。
- 本次回归包含原有 5 个真实 kill 点、双进程锁、反向依赖、损坏禁用和重复恢复；T10 没有降低这些断言。

## 4. 明确边界（不能由本增量得出）

- **不是断电测试**：全部是真实子进程 `Process.Kill`/TerminateProcess；没有掉电、磁盘缓存丢失、卷拔出。
- **T10b 三个分支中的启动/就绪持久化/发布失败是显式注入口**（`--t10b-start-fail` / `--t10b-ready-persist-fail` / `--t10b-publish-fail`），不是真实 OS I/O 或 ACL 故障；无旧版分支通过删除保留文件模拟，不是首次安装。
- **不是正式 ABI**：`readiness.json` 旁路、`T10Instance`、route gate 都是中性模拟；正式快照字段、serviceReady 位置、candidate A/B 生命周期尚未冻结。
- **Candidate B 未验证**：崩溃后没有原实例；本次只测冷启动模型，不能声称 candidate B 的同实例提升/上下文授权可用。
- **不是安全隔离**：route gate 是进程内策略；不提供 OS ACL/AppContainer/独立进程；Trial 的能力门仍不是安全沙箱。
- **范围**：合成 `synthetic.alpha`、合成路由；未接触生产服务、配置、日志、患者数据、生产 PKI 或 OS 信任库。

## 5. 复现与证据

```powershell
# 只跑 T10 + 原 C 回归；保留 results/C.json
pwsh -NoProfile -ExecutionPolicy Bypass -File experiments/plan-1/C/run-t10.ps1
```

`C-T10.json` 每项包含 `pids`、`exitCodes`、`reports`（update/recovery/status 报告）、`journalTail`、`hashes`、`authoritativeVersion`、`status`/`routeGate`；每个场景目录还保留完整 store、`active.json`、`readiness.json`、`journal.jsonl`、`quarantine-*.json`、子进程日志和 `manifest.json`。
