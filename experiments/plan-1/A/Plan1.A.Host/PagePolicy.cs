using Avalonia.Controls;
using Plan1.A.Contracts;

namespace Plan1.A.Host;

/// <summary>
/// Host-side stop policy. ALC isolation says nothing about lifecycle; these rules are the
/// host's own product policy and are deliberately independent of any plugin implementation.
/// </summary>
internal sealed class PageCoordinator
{
    public PageDecision EvaluateSwitch(IPluginPage page) =>
        Evaluate(page, "DIRTY_BLOCKS_SWITCH", "switching would discard an unsaved draft");

    public PageDecision EvaluateClose(IPluginPage page) =>
        Evaluate(page, "DIRTY_REQUIRES_SAVE", "close must save first");

    public Task<PageDecision> CanStopAsync(IPluginPage page, CancellationToken cancellationToken) =>
        Task.FromResult(EvaluateClose(page));

    /// <summary>
    /// Evaluates every blocker instead of short-circuiting on the first one, so a dirty page that
    /// also holds leases reports BOTH facts (dirty is never masked by a lease and vice versa).
    /// </summary>
    private static PageDecision Evaluate(IPluginPage page, string dirtyCode, string dirtyReason)
    {
        var dirty = page.State.IsDirty;
        var saving = page.State.EditState == PageEditState.Saving;
        var leases = page.Leases.HasBlockingLeases;
        var leaseSummary = leases ? page.Leases.DescribeBlockers() : "none";

        if (!dirty && !saving && !leases)
        {
            return new PageDecision(true, "ALLOWED", $"page {page.PageId} is clean and holds no blocking leases", "none", false);
        }

        if (saving)
        {
            return new PageDecision(false, "SAVE_IN_PROGRESS", $"page {page.PageId} is saving", leaseSummary, false);
        }

        if (dirty && leases)
        {
            return new PageDecision(
                false,
                "DIRTY_AND_LEASE_BLOCKED",
                $"page {page.PageId} is dirty (editState={page.State.EditState}) and {leaseSummary}",
                leaseSummary,
                true);
        }

        if (dirty)
        {
            return new PageDecision(
                false,
                dirtyCode,
                $"page {page.PageId} is dirty (editState={page.State.EditState}); {dirtyReason}",
                "none",
                true);
        }

        return new PageDecision(false, "LEASE_BLOCKED", $"page {page.PageId} still holds blocking leases", leaseSummary, false);
    }

    public async Task<PageSaveFlowResult> SaveAsync(IPluginPage page, CancellationToken cancellationToken)
    {
        var before = page.State.Snapshot();
        var draftBefore = page.SerializeDraft();
        page.State.BeginSave("host:save-request");

        var outcome = await page.SaveAsync(cancellationToken).ConfigureAwait(true);
        if (outcome.Success)
        {
            page.State.MarkSaved("host:save-result");
        }
        else
        {
            page.State.MarkSaveFailed("host:save-result", outcome.Detail);
        }

        var draftAfter = page.SerializeDraft();
        return new PageSaveFlowResult(
            outcome,
            before,
            page.State.Snapshot(),
            PageDraft.Hash(draftBefore),
            PageDraft.Hash(draftAfter));
    }

    public async Task<PageCloseResult> RequestCloseAsync(
        IPluginPage page,
        PageCloseReason reason,
        CancellationToken cancellationToken)
    {
        var draftBefore = PageDraft.Hash(page.SerializeDraft());
        var decision = EvaluateClose(page);

        if (!decision.Allowed && !decision.RequiresSave)
        {
            return new PageCloseResult(
                false,
                false,
                decision.Code,
                "close denied: " + decision.Reason,
                decision,
                draftBefore,
                draftBefore);
        }

        if (reason == PageCloseReason.UserCancel)
        {
            // A user cancel is not a state transition: dirty/edit state and draft stay untouched.
            return new PageCloseResult(
                false,
                true,
                "USER_CANCELLED",
                "user cancelled close; previous dirty/edit state and draft are preserved",
                decision,
                draftBefore,
                draftBefore);
        }

        if (page.State.IsDirty)
        {
            var flow = await SaveAsync(page, cancellationToken).ConfigureAwait(true);
            if (!flow.Outcome.Success)
            {
                return new PageCloseResult(
                    false,
                    false,
                    flow.Outcome.Code,
                    "save failed; the tab stays open and the in-memory draft is kept",
                    decision,
                    draftBefore,
                    flow.DraftHashAfter);
            }

            page.State.Close("host:close");
            return new PageCloseResult(true, false, "CLOSED", "saved then closed", decision, draftBefore, flow.DraftHashAfter);
        }

        page.State.Close("host:close");
        return new PageCloseResult(true, false, "CLOSED", "clean page closed without save", decision, draftBefore, draftBefore);
    }
}

/// <summary>
/// Every navigation entry point funnels through this single policy so the three sources cannot
/// diverge. Sources are recorded on both allow and deny.
/// </summary>
internal sealed class ActivationPolicy
{
    private readonly PageCoordinator _coordinator;
    private readonly TabControl _tabs;
    private readonly Dictionary<string, IPluginPage> _pages = new(StringComparer.OrdinalIgnoreCase);

    public ActivationPolicy(PageCoordinator coordinator, TabControl tabs)
    {
        _coordinator = coordinator;
        _tabs = tabs;
    }

    public void Register(string pluginId, IPluginPage page) => _pages[pluginId] = page;

    public void Clear() => _pages.Clear();

    public IReadOnlyList<string> MountedTabHeaders() => _tabs.Items
        .OfType<TabItem>()
        .Select(item => item.Header?.ToString() ?? "<null>")
        .ToArray();

    public ActivationDecision TryActivate(string pluginId, ActivationSource source)
    {
        if (!_pages.TryGetValue(pluginId, out var page))
        {
            return new ActivationDecision(
                false,
                pluginId,
                source.ToString(),
                "UNKNOWN_PLUGIN",
                $"DENIED[{source}] unknown plugin id '{pluginId}'",
                "<none>",
                "unknown",
                false,
                "none");
        }

        var decision = _coordinator.EvaluateSwitch(page);
        var leases = page.Leases.HasBlockingLeases ? page.Leases.DescribeBlockers() : "none";
        var reason = decision.Allowed
            ? $"ALLOWED[{source}] plugin={pluginId} page={page.PageId} code={decision.Code}"
            : $"DENIED[{source}] plugin={pluginId} page={page.PageId} code={decision.Code} dirty={page.State.IsDirty} heldLeases={leases}";

        return new ActivationDecision(
            decision.Allowed,
            pluginId,
            source.ToString(),
            decision.Code,
            reason,
            page.PageId,
            TabStateFor(page),
            page.State.IsDirty,
            leases);
    }

    private string TabStateFor(IPluginPage page)
    {
        var mounted = _tabs.Items
            .OfType<TabItem>()
            .Any(item => ReferenceEquals(item.Content, page.View));
        return mounted ? "mounted" : "not-mounted";
    }
}
