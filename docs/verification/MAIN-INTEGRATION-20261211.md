# 主线整合记录（2026-12-11）

目标：一个包含最新有效实现、可以从仓库构建的 `master`。用户已明确确认字体验收和风格主题样式通过，本次不再要求补采截图或重新进行视觉验收。

## 输入与取舍

| 输入 | 处理 |
| --- | --- |
| 主线 `eab026f` | 保留正式功能、字体维护文档和历史验收归档。 |
| 可变字体分支 `fcc10f4` | 保留提交历史及 App 标题、搜索框和导航行高改动；旧 nightly 依赖由 R35 固定框架替代。 |
| 栅格标题分支 `92e79f4` | 保留提交历史与实验源码；旧两标题栅格替换移至 `experiments/raster-title-preview`，不进入正式 Host。 |
| R35 最终源码快照 | 整合 Host/App、共享字体资源、平台兼容、DataGrid 引用、Fixture 属性求值修复与测试适配。 |
| R35 Avalonia / DataGrid | 固定依赖、补丁源码、许可证及哈希清单随仓库交付，不依赖 D 盘实验根。 |

两个原预览分支均已原样备份到远端，不删除、不重写。第三方 `Avalonia-Fluent-UI` 独立仓库不做升级；门户仍使用自己的 vendored 副本。

## 构建与产物身份

需要 Windows x64、.NET 10 SDK 和 PowerShell 7。在仓库根执行：

```powershell
pwsh -NoProfile -File scripts/build-main.ps1
```

脚本不启动应用窗口，生成 Host/App Release 发布目录和 `artifacts/main-build/provenance.json`。清单记录源码提交、源码树、依赖清单与实际输出哈希；与历史 `artifacts/preview-build` 二进制分开。可用 `-Dotnet <SDK 的 dotnet.exe>` 显式选择 SDK。

历史预览产物的内嵌提交落后于其分支 HEAD，不能直接当作最终主线产物。新的执行日志与工程测试结果放在本次独立构建目录；不把历史 584 项结果冒充本次实跑。

## 验收边界

- 字体、主题样式：按用户 2026-12-11 的明确决定接受。
- 编译与依赖：以本次实际 restore/build/publish 和输出清单为准。
- 工程回归：运行不需要原生窗口操作的既有测试；不操控桌面，不伪造 HWND。原生窗口相关检查未执行时仍如实记录，不影响用户已给出的视觉验收决定。
- 不改变 Windows DPI、ClearType、系统字体或用户应用配置；诊断采集器不作为正式产品运行依赖。

## 本轮工程验证

工程回归源码提交：`02bafd49ba16f663b7285b7784a508d103b5660c`。在整合工作树实际执行，未复用 R35 的测试计数。

| 检查 | 实际结果 |
| --- | --- |
| 解决方案 locked restore / Release build | exit 0 / exit 0，编译 0 error。 |
| Host / App win-x64 发布 | 均 exit 0；DLL ProductVersion 均包含上述源码提交。 |
| Host 架构门禁 | G1–G4 构建通过；G5 发布通过。 |
| Fixture V1 / V2 | 本轮隔离还原、构建均通过。 |
| 主程序测试 | 34/34。 |
| Unit | 64/64。 |
| State | 98/98。 |
| Packaging | 182/182。 |
| Runtime 非 UI | 196/196。 |
| Runtime 无原生窗口 UI | 10/10，使用真实控件与 Skia 的 headless 平台。 |
| 合计 | 584/584，通过数不包含 15 项原生 HWND 测试。 |

原始 TRX、各套件日志及 `summary.json` 位于本轮整合工作树的 `.tmp/integration-regression/`；构建发布日志与文件哈希位于 `artifacts/main-build/<UTC>/`。这些生成文件不提交 Git。

随后只补本文执行记录，并移除四个已导入文件末尾的空行；没有新的产品行为或测试断言修改。最终发布在整理提交后重新构建，其精确提交号与哈希以最终 `provenance.json` 为准。
