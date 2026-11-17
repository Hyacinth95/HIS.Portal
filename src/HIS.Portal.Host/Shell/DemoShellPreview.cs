namespace HIS.Portal.Host.Shell;

public sealed record DemoPreviewFact(string Label, string Value);

public sealed record DemoPreviewCard(string Title, string Detail, string Meta = "");

/// <summary>
/// Independently owned, in-memory synthetic content for the S0 shell previews. Nothing in this
/// type is read from or written to a store, session, plugin directory, notification channel or
/// production system. The marker is part of every item so the UI cannot present it as real state.
/// </summary>
public sealed record DemoPreviewItem(
    string Key,
    string NavTitle,
    string Title,
    string Eyebrow,
    string Summary,
    string SearchKeywords,
    IReadOnlyList<DemoPreviewFact> Facts,
    IReadOnlyList<DemoPreviewCard> Cards,
    string Footer,
    string? FooterLarge = null)
{
    public const string Marker = "待开发 · 合成演示";

    public string Badge => Marker;

    public string SearchSummary => Key switch
    {
        "quick-actions" => "只读的快捷入口示例",
        "identity" => "示例身份、角色与权限来源",
        "notifications" => "通道、未读与投递状态示例",
        "plugins" => "示例插件卡片与验证状态",
        "favorites" => "收藏与最近记录示例",
        "business-search" => "未来业务检索的信息结构",
        _ => Summary,
    };
}

public static class DemoShellPreview
{
    public const string Marker = DemoPreviewItem.Marker;

    public const string Disclosure =
        "仅用于了解界面。不会保存真实数据，不会改变登录或权限，也不会安装插件、发送通知或创建业务页面。";

    public static IReadOnlyList<DemoPreviewItem> All { get; } = CreateItems();

    public static DemoPreviewItem? Find(string? key) =>
        string.IsNullOrWhiteSpace(key)
            ? null
            : All.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.Ordinal));

    /// <summary>
    /// Narrow search: title/navigation label and item-specific synonyms only. Generic shell words
    /// and long explanatory copy deliberately do not participate, so "平台" cannot hit every demo.
    /// </summary>
    public static IReadOnlyList<DemoPreviewItem> Match(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return All;

        var text = query.Trim();
        return All
            .Where(item => Contains(item.NavTitle, text)
                           || Contains(item.Title, text)
                           || Contains(item.SearchKeywords, text))
            .ToArray();
    }

    private static bool Contains(string source, string query) =>
        source.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<DemoPreviewItem> CreateItems() =>
    [
        new DemoPreviewItem(
            "quick-actions",
            "快捷入口",
            "快捷入口 · 合成预览",
            "顶部入口",
            "演示未来快捷入口面板的信息结构。条目只读，不会继续导航或执行动作。",
            "快捷 入口 快捷方式 快速",
            [
                new DemoPreviewFact("入口数量", "4 项"),
                new DemoPreviewFact("执行结果", "仅展示，不执行"),
                new DemoPreviewFact("状态修改", "无"),
                new DemoPreviewFact("系统连接", "未连接"),
            ],
            [
                new DemoPreviewCard("示例工作台", string.Empty, "只读条目"),
                new DemoPreviewCard("通知中心", string.Empty, "只读条目"),
                new DemoPreviewCard("插件目录", string.Empty, "只读条目"),
                new DemoPreviewCard("业务搜索", string.Empty, "只读条目"),
            ],
            "仅预览 · 条目不会继续执行导航或动作。"),

        new DemoPreviewItem(
            "identity",
            "身份与权限",
            "身份与权限 · 合成示例",
            "能力示例",
            "演示未来身份与权限信息的呈现方式。不登录、不切换真实角色、不授权。",
            "身份 权限 登录 会话 角色 账号",
            [
                new DemoPreviewFact("示例显示名称", "示例用户"),
                new DemoPreviewFact("角色", "平台访客（示例）"),
                new DemoPreviewFact("登录状态", "未登录 · 合成"),
                new DemoPreviewFact("权限来源", "本地样例"),
            ],
            [
                new DemoPreviewCard("工作区查看", string.Empty, "示例：允许"),
                new DemoPreviewCard("诊断查看", string.Empty, "示例：允许"),
                new DemoPreviewCard("插件管理", string.Empty, "示例：未开放"),
                new DemoPreviewCard("身份状态", string.Empty, "示例：不可切换"),
            ],
            "仅预览 · 不登录、不切换真实角色、不授权。"),

        new DemoPreviewItem(
            "notifications",
            "通知中心",
            "通知中心 · 合成示例",
            "能力示例",
            "演示未来通知中心的信息结构：通道、未读数量与投递状态。",
            "通知 消息 未读 提醒 站内信",
            [
                new DemoPreviewFact("通道", "应用内（示例）"),
                new DemoPreviewFact("未读", "3"),
                new DemoPreviewFact("投递状态", "未连接投递服务"),
                new DemoPreviewFact("保存状态", "不保存已读记录"),
            ],
            [
                new DemoPreviewCard("诊断快照已生成（示例）", string.Empty, "当前 · 09:40"),
                new DemoPreviewCard("宿主已完成空启动（示例）", string.Empty, "当天 · 08:31"),
                new DemoPreviewCard("插件目录示例数据已更新（示例）", string.Empty, "昨天 · 17:05"),
            ],
            "仅预览 · 不发送通知，不建立真实已读记录。",
            "仅用于预览，不会改变真实状态。不发送通知，不建立真实已读记录。"),

        new DemoPreviewItem(
            "plugins",
            "插件目录",
            "插件目录 · 合成示例",
            "能力示例",
            "演示未来插件目录的卡片结构。仅可查看，不安装、不更新、不启用。",
            "插件 目录 安装 更新 版本 签名 扩展",
            [
                new DemoPreviewFact("当前插件数", "0"),
                new DemoPreviewFact("加载状态", "空启动"),
                new DemoPreviewFact("包验证状态", "未执行"),
                new DemoPreviewFact("数据来源", "合成样例"),
            ],
            [
                new DemoPreviewCard("门急诊插件（示例）", string.Empty, "演示版本 0.1.0 · 未安装"),
                new DemoPreviewCard("检查申请插件（示例）", string.Empty, "演示版本 0.2.0 · 未安装"),
                new DemoPreviewCard("报表中心插件（示例）", string.Empty, "演示版本 0.1.3 · 未安装"),
            ],
            "仅预览 · 不安装、不更新、不启用任何插件。"),

        new DemoPreviewItem(
            "favorites",
            "收藏与最近",
            "收藏与最近 · 合成示例",
            "工作台示例",
            "演示未来收藏与最近使用列表。不新增收藏，不建立真实历史，不创建标签。",
            "收藏 最近 历史 常用",
            [
                new DemoPreviewFact("收藏数", "2（合成）"),
                new DemoPreviewFact("最近记录保存", "不保存"),
                new DemoPreviewFact("标签影响", "不创建标签"),
                new DemoPreviewFact("保存记录", "无"),
            ],
            [
                new DemoPreviewCard("平台工作区（示例收藏）", string.Empty, "合成条目"),
                new DemoPreviewCard("运行诊断（示例收藏）", string.Empty, "合成条目"),
                new DemoPreviewCard("插件目录（示例最近）", string.Empty, "合成条目"),
            ],
            "仅预览 · 不新增收藏，不建立真实历史。"),

        new DemoPreviewItem(
            "business-search",
            "业务搜索",
            "业务搜索 · 合成示例",
            "工作台示例",
            "演示未来业务检索的信息结构。不查询病人或任何业务数据。",
            "业务 搜索 查询 结果 检索",
            [
                new DemoPreviewFact("真实搜索范围", "仅页面与演示"),
                new DemoPreviewFact("业务搜索可用性", "未开放"),
                new DemoPreviewFact("系统连接", "未连接"),
                new DemoPreviewFact("结果保存", "不保存"),
            ],
            [
                new DemoPreviewCard("关键词示例：“门急诊 看诊”", string.Empty, "关键词"),
                new DemoPreviewCard("结果示例：门急诊看诊（示例功能）", string.Empty, "结果"),
                new DemoPreviewCard("空结果示例：没有匹配的业务结果", string.Empty, "空结果"),
            ],
            "仅预览 · 不查询病人或业务数据。"),
    ];
}
