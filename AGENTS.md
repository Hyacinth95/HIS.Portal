## Agent skills

### Issue tracker

工单和规格使用 `Hyacinth95/HIS.Portal` 的 GitHub Issues。见 `docs/agents/issue-tracker.md`。

### Triage labels

使用 Matt Pocock 技能的五个默认分诊标签。见 `docs/agents/triage-labels.md`。

### Domain docs

采用 single-context 布局。见 `docs/agents/domain.md`。

## 文件管理

- 测试/实验文件放到 `F:\ai-test\his-protal-test` 中，并创建目录标明任务名称，如空间不足则暂停让人工决策，禁止自行在其他目录创建测试/实验文件。

## 字体使用

本节记录 `master` 当前稳定实现的维护约定，不表示已通过原设计的字体观感验收。独立预览分支及仓外字体实验需按各自基线验证，不能直接套用本节的兼容结论。

Host 与 App 统一使用 `src/Shared/PortalResources.axaml` 的字体资源和 `src/Shared/PortalTheme.axaml` 的文字样式。新增页面优先复用现有资源与样式类，不在页面中另建字体栈，也不以全局加粗或放大字号代替字体修复。

| 用途 | 资源 / 样式 | 使用约定 |
| --- | --- | --- |
| 正文、普通控件 | `PortalFontFamily` | Segoe UI Variable Text → Segoe UI Variable → Segoe UI → Microsoft YaHei UI；正文默认 13、Normal。 |
| 展示标题 | `PortalDisplayFontFamily`；`H1`、`H1Large` | Display 字体栈；`H1` 为 18/24/600，欢迎页 `H1Large` 为 20/28/600。 |
| 普通等宽文字、快捷键 | `PortalMonoFontFamily`；`Mono`、`Keycap` | Cascadia Mono → Consolas → monospace；普通字重 400，Keycap 为 11/16，不使用加粗时钟字体。 |
| 强调等宽文字、时钟 | `PortalMonoStrongFontFamily`；`MonoStrong` | 使用随应用嵌入的官方 Cascadia Mono SemiBold 静态字面；时钟为 12、600，无模拟加粗。 |
| 字体图标 | `PortalIconFontFamily`；`Icon`、`Icon12` 等 | Segoe Fluent Icons → Segoe MDL2 Assets；保持图标专用字体，不能由正文样式覆盖。 |

以上尺寸均为 Avalonia 逻辑单位；`18/24/600` 表示字号 / 行高 / 字重。已有 `H2`、`Caption` 等层级按共享样式使用。正文全局 `13px/1.45` 行高尚未统一实现，不要为所有字号直接设置固定 18.85 行高；调整需按文字层级和固定高度控件验证。

### 接线与回退

- 普通 `TextBlock` 必须保留共享基础样式中的 `FontFamily="{DynamicResource PortalFontFamily}"`。第三方 Fluent `TextBlock` ControlTheme 显式设置了 `DefaultFontFamily`，仅设置 Window 字体不足以统一文字；不要通过修改第三方主题修复此问题。
- 保留 `H1` / `H1Large`、`Mono` / `MonoStrong`、`Keycap` 和 `Icon` 的专用字体覆盖。Button、TextBox 及其模板内文字也应使用对应门户字体。
- UI / Display 栈中命名实例后的 canonical `Segoe UI Variable` 是 Avalonia 12 字体匹配兼容项，不能因看似重复而删除。本机 Normal Latin 实际使用 Segoe UI Variable；600 请求可回退到 Segoe UI 家族的真实 DemiBold 字面。`Segoe UI Semibold` 是实际字面名称，不是设计 CSS 另列的字体族。
- 中文显式回退到 Microsoft YaHei UI。声明的字体栈不等于最终中文字形来源；不要仅凭截图认定宋体回退。
- 不使用 Fira Code 等设计栈之外的本机字体作为替代，也不让新增字体功能依赖开发者机器预先安装字体。
- WebView 内部 HTML / CSS 使用独立字体链路；修改 Avalonia 样式不会同步修改 WebView，需分别核对。

### MonoStrong 字体资产与部署

- 字体文件：`src/Shared/Assets/Fonts/CascadiaMono-SemiBold.ttf`，官方 `microsoft/cascadia-code` 的 `v2407.24` 静态字面，未经修改。
- SHA-256：`8e04c1b811913a20773a3761d8994f15efe3029509c8d0556d74ae989558146d`。来源、版本和内部元数据见 `third_party/fonts/CascadiaCode/SOURCE.md`；保留对应 SIL OFL 1.1 许可证，并随输出和发布交付。
- Host / App 两个 `.csproj` 都显式嵌入同一共享字体文件。两个入口的 `App.axaml` 分别定义 `PortalMonoStrongFontFamily`：
  - Host：`avares://HIS.Portal.Host/Assets/Fonts#Cascadia Mono SemiBold`
  - App：`avares://HIS.Portal.App/Assets/Fonts#Cascadia Mono SemiBold`
- 新增独立入口时需同时纳入字体资源、许可证和该入口自己的程序集 URI，不能直接复用另一个入口的 URI，也不能退回只写系统字体名称。
- 该官方静态文件的 nameID 2 / FaceName 为 `Regular`，但 Typographic Family 为 `Cascadia Mono`、Typographic Subfamily 为 `SemiBold`、OS/2 权重为 600；不能只看 `Regular` 字样判断为 400。

### 字体变更验证

- 修改共享字体或文字样式后，覆盖 Host 与 App 的真实窗口，复用 `PortalFontProbe`、Runtime 的 `S1_UI_FontWiringUsesPortalFamiliesForPlainTextAndKeepsDisplayMonoIcon` 和 App 的 `font-wiring-shared` 检查。
- 读取实际 `TextLayout` / `ShapedTextRun` / `GlyphRun.GlyphTypeface`，检查全部相关 run 的字体族、TypographicFamily、Weight 和 `Simulations`；不能只断言 `FontFamily` / `FontWeight` 属性或重建样本文本。TextBox 检查真实 TextPresenter，Button 检查内部实际文字。
- MonoStrong 应为 Cascadia Mono SemiBold / TypographicFamily Cascadia Mono / DemiBold（600）/ `Simulations=None`，并核对各入口嵌入字体字节的 SHA-256；普通 Mono / Keycap 应保持 Cascadia Mono / Normal（400）。仅 `SimulatedBold=false` 不足以证明没有其他字体模拟。
- 同一 DPI、RenderScaling 和窗口尺寸对照中英文字、数字、时钟、快捷键与图标。100% 下通过不能代替 125% DPI 验证，也不能据截图缩放宣称像素级一致。
