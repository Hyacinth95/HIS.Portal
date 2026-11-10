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
    string Footer)
{
    public const string Marker = "待开发 · 合成演示";

    public string Badge => Marker;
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
            "顶部快捷入口",
            "展示常用入口将来如何集中呈现。当前只打开本地说明。",
            "快捷 入口 快捷方式 快速",
            [
                new DemoPreviewFact("入口数量", "4（合成）"),
                new DemoPreviewFact("执行结果", "仅本地预览"),
                new DemoPreviewFact("状态修改", "无"),
                new DemoPreviewFact("真实系统连接", "无"),
            ],
            [
                new DemoPreviewCard("示例工作台", "合成快捷项；不会打开真实业务页。", "只读"),
                new DemoPreviewCard("示例通知中心", "合成入口；不会读取或产生通知。", "只读"),
                new DemoPreviewCard("示例插件目录", "合成入口；不会安装或更新插件。", "只读"),
                new DemoPreviewCard("示例业务搜索", "合成入口；不会查询真实数据。", "只读"),
            ],
            "仅用于了解入口形态，具体能力将在后续版本提供。"),

        new DemoPreviewItem(
            "identity",
            "身份与权限",
            "身份与权限 · 合成示例",
            "身份示例",
            "展示统一身份、角色和授权的呈现方式，不代表真实账号、登录状态或权限。",
            "身份 权限 登录 会话 角色 账号",
            [
                new DemoPreviewFact("显示名称", "示例身份 · 平台访客"),
                new DemoPreviewFact("角色", "示例角色 · 平台只读"),
                new DemoPreviewFact("登录状态", "未登录（合成示例）"),
                new DemoPreviewFact("权限来源", "演示数据"),
            ],
            [
                new DemoPreviewCard("工作区查看", "合成授权：允许。", "非真实权限"),
                new DemoPreviewCard("诊断查看", "合成授权：允许。", "非真实权限"),
                new DemoPreviewCard("插件管理", "待开发：属于后续版本。", "未实现"),
                new DemoPreviewCard("身份状态", "不创建真实会话。", "无副作用"),
            ],
            "仅用于了解身份与权限的展示方式。"),

        new DemoPreviewItem(
            "notifications",
            "通知中心",
            "通知中心 · 合成示例",
            "通知示例",
            "展示通知列表、未读状态和通知详情的呈现方式。下面的每一条都是合成样例。",
            "通知 消息 未读 提醒 站内信",
            [
                new DemoPreviewFact("通道", "站内通知（待开发）"),
                new DemoPreviewFact("未读", "3（合成）"),
                new DemoPreviewFact("投递状态", "未实现"),
                new DemoPreviewFact("保存记录", "不会保存"),
            ],
            [
                new DemoPreviewCard("平台构建提醒（示例）", "3 分钟前 · 合成内容，不会真的发送。", "合成"),
                new DemoPreviewCard("插件目录摘要（示例）", "今天 09:18 · 仅用于展示列表密度。", "合成"),
                new DemoPreviewCard("诊断摘要（示例）", "昨天 · 运行状态示意。", "合成"),
            ],
            "仅用于了解通知样式，不会产生真实通知。"),

        new DemoPreviewItem(
            "plugins",
            "插件目录",
            "插件目录 · 合成示例",
            "插件功能示例",
            "展示插件目录可能呈现的能力信息、状态和版本。所有插件卡片均为合成，未安装。",
            "插件 目录 安装 更新 版本 签名 扩展",
            [
                new DemoPreviewFact("当前插件", "0"),
                new DemoPreviewFact("加载器", "未实现"),
                new DemoPreviewFact("包验证", "未实现"),
                new DemoPreviewFact("目录来源", "合成预览"),
            ],
            [
                new DemoPreviewCard("示例插件 Alpha", "版本 0.0.0 · 合成条目 · 未安装。", "无包"),
                new DemoPreviewCard("示例插件 Beta", "版本 0.0.0 · 合成条目 · 无签名。", "无包"),
                new DemoPreviewCard("示例插件 Gamma", "版本 0.0.0 · 合成条目 · 无更新动作。", "无包"),
            ],
            "仅用于了解插件目录样式，不会安装或更新任何内容。"),

        new DemoPreviewItem(
            "favorites",
            "收藏与最近",
            "收藏与最近 · 合成示例",
            "工作台示例",
            "展示收藏和最近打开区域在真实页面出现后如何呈现。当前不会保存记录或建立收藏。",
            "收藏 最近 历史 常用",
            [
                new DemoPreviewFact("收藏", "0（未实现）"),
                new DemoPreviewFact("最近记录", "不会保存"),
                new DemoPreviewFact("标签影响", "无"),
                new DemoPreviewFact("保存记录", "无"),
            ],
            [
                new DemoPreviewCard("示例工作区页面", "合成收藏项；不会打开真实页面。", "合成"),
                new DemoPreviewCard("示例诊断面板", "合成最近项；不会切换当前标签。", "合成"),
                new DemoPreviewCard("示例插件页面", "未来插件页的合成占位；不会创建标签。", "合成"),
            ],
            "仅用于了解收藏与最近区域，不会改变真实页面。"),

        new DemoPreviewItem(
            "business-search",
            "业务搜索",
            "业务搜索 · 合成示例",
            "搜索能力示例",
            "展示真实页面搜索与未来业务搜索之间的边界。页面搜索是真实本地功能；业务搜索只是合成说明。",
            "业务 搜索 查询 结果 检索",
            [
                new DemoPreviewFact("真实搜索范围", "工作区、诊断"),
                new DemoPreviewFact("业务搜索", "未实现"),
                new DemoPreviewFact("真实系统连接", "无"),
                new DemoPreviewFact("结果保存", "无"),
            ],
            [
                new DemoPreviewCard("示例关键字 A", "合成业务查询示意；不会访问数据库。", "合成"),
                new DemoPreviewCard("示例结果 B", "合成结果卡片示意；不能打开业务页面。", "合成"),
                new DemoPreviewCard("示例空结果", "真实业务搜索尚未实现。", "未实现"),
            ],
            "仅用于了解业务搜索入口，不会产生业务结果。"),
    ];
}
