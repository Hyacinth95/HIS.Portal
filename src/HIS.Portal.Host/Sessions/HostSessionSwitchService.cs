using HIS.Portal.Host.Navigation;
using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Plugins;

namespace HIS.Portal.Host.Sessions;

public enum SessionSwitchStatus
{
    Switched,
    Cancelled,
    SaveFailed,
    Busy,
}

public sealed record SessionSwitchOutcome(SessionSwitchStatus Status, string Detail = "")
{
    public bool Switched => Status == SessionSwitchStatus.Switched;
}

/// <summary>
/// Real active-identity switch flow. Before the session is sealed/switched it collects Save/Discard/
/// Cancel for every dirty visible page: Cancel aborts before anything is sealed, a failed save keeps
/// the draft and aborts, and only a fully clean page set is sealed and handed to the next identity.
/// Sealed drafts remain available to the original identity; they are never closed here.
/// </summary>
public sealed class HostSessionSwitchService(HostTabManager tabs, RuntimeSessionManager sessions)
{
    private readonly HostTabManager _tabs = tabs ?? throw new ArgumentNullException(nameof(tabs));
    private readonly RuntimeSessionManager _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));

    /// <summary>Prompt with the page and whether the decision is for application exit.</summary>
    public Func<IHostPage, bool, Task<CloseDecision>>? ClosePrompt { get; set; }

    public async Task<SessionSwitchOutcome> SwitchAsync(
        SessionPrincipal next,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(next);

        if (!_sessions.IsInteractive)
            return new SessionSwitchOutcome(SessionSwitchStatus.Cancelled, "no interactive session to switch from");

        var pages = _tabs.Documents.ToArray();

        // 1) Collect every decision before applying any of them.
        var decisions = new Dictionary<IHostPage, CloseDecision>();
        foreach (var page in pages)
        {
            if (!page.HasUnsavedChanges)
                continue;

            if (page.IsInteractionBlocked)
                return new SessionSwitchOutcome(SessionSwitchStatus.Busy, "a frozen page must be resolved before switching identity");

            var decision = ClosePrompt is null
                ? CloseDecision.Cancel
                : await ClosePrompt(page, false).ConfigureAwait(true);
            if (decision == CloseDecision.Cancel)
                return new SessionSwitchOutcome(SessionSwitchStatus.Cancelled, "the user cancelled the identity switch");
            decisions[page] = decision;
        }

        // 2) Save first; any failure aborts with the draft intact and no identity change.
        foreach (var (page, decision) in decisions)
        {
            if (decision != CloseDecision.Save)
                continue;

            if (!await page.SaveAsync(cancellationToken).ConfigureAwait(true))
                return new SessionSwitchOutcome(SessionSwitchStatus.SaveFailed, "a draft could not be saved; the identity did not change");
        }

        foreach (var (page, decision) in decisions)
        {
            if (decision != CloseDecision.Discard)
                continue;

            await page.DiscardAsync(cancellationToken).ConfigureAwait(true);
        }

        // 3) Re-check after the awaits: a page edited during the prompt must not be sealed with a
        // silent decision, and the page set must not have changed under us.
        var current = _tabs.Documents.ToArray();
        if (current.Length != pages.Length || current.Any(page => !pages.Contains(page)))
            return new SessionSwitchOutcome(SessionSwitchStatus.Busy, "the page set changed during the identity switch");
        if (current.Any(page => page.HasUnsavedChanges))
            return new SessionSwitchOutcome(SessionSwitchStatus.Busy, "a page became dirty during the identity switch");

        // 4) Seal current pages (they stay available to this identity) then start the next identity.
        if (!_sessions.Seal())
            return new SessionSwitchOutcome(SessionSwitchStatus.Busy, "the session could not be sealed");

        var begun = _sessions.Begin(next);
        return begun.Opened
            ? new SessionSwitchOutcome(SessionSwitchStatus.Switched)
            : new SessionSwitchOutcome(SessionSwitchStatus.Busy, begun.ReasonCode ?? "the next identity could not be started");
    }
}
