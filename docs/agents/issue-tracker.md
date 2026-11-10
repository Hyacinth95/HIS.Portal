# Issue tracker

工单和规格存放在 `Hyacinth95/HIS.Portal` 的 GitHub Issues。使用 `gh` CLI，并从 Git 远程仓库确认目标。

## 工单操作

- 发布规格或工单用 `gh issue create --title "…" --body-file <file>`。
- 读取工单用 `gh issue view <number> --comments`，需要结构化字段时用 `--json` 读取正文、评论和标签。
- 列出工单用 `gh issue list`，按状态和标签筛选。
- 评论用 `gh issue comment <number> --body-file <file>`，标签用 `gh issue edit` 的 `--add-label` 和 `--remove-label`，关闭用 `gh issue close`。
- **PRs as a request surface: no.** Pull request 默认不进入工单分诊队列。若以后启用，用 `gh pr view` 和 `gh pr diff` 核对内容，并通过 `gh pr` 对外部贡献者的 PR 使用同一套标签。

## Wayfinding

- 用 `wayfinder:map` 标记路线图工单，并在正文维护 Notes、Decisions-so-far 和 Fog。
- 用 `wayfinder:<type>` 标记子工单，类型为 `research`、`prototype`、`grilling` 或 `task`。优先用 GitHub 子工单关联，无法使用时在路线图任务清单和子工单 `Part of #<map>` 中双向记录。
- 优先用 GitHub 原生工单依赖登记阻塞关系，API 使用工单数字数据库 ID。无法使用原生依赖时，在子工单顶部写 `Blocked by: #<number>`。
- 按路线图顺序选择首个未关闭、无人认领且所有阻塞项已关闭的子工单。开工前用 `gh issue edit <number> --add-assignee @me` 认领。
- 解决后在工单评论中记录结果并关闭，再把摘要和链接写回路线图的 Decisions-so-far。
