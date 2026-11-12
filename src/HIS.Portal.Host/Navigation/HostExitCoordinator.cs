namespace HIS.Portal.Host.Navigation;

/// <summary>
/// Exit policy for all open pages, including sealed drafts of another identity. It collects every
/// dirty-page decision before applying any save/discard, so a later cancel or save failure leaves
/// earlier drafts untouched. Sealed/blocked drafts are never silently discarded: an explicit abandon
/// requires the mandatory audit callback to confirm the write first; a failed audit keeps the draft
/// and cancels exit.
/// </summary>
public sealed class HostExitCoordinator(HostTabManager tabs)
{
    private readonly HostTabManager _tabs = tabs ?? throw new ArgumentNullException(nameof(tabs));

    /// <summary>Prompt with the page and whether the decision is for application exit.</summary>
    public Func<IHostPage, bool, Task<CloseDecision>>? ClosePrompt { get; set; }

    /// <summary>
    /// Mandatory audit for abandoning a sealed/expired draft. Returning false (failed/timeout/unknown)
    /// keeps the draft and cancels exit.
    /// </summary>
    public Func<IHostPage, string, ValueTask<bool>>? MandatoryAudit { get; set; }

    public async Task<bool> ConfirmAndReleaseAllPagesAsync(CancellationToken ct = default)
    {
        if (!_tabs.TryBeginExit())
            return false;

        var approved = false;
        IHostPage[]? initial = null;
        var changedDuringExit = new HashSet<IHostPage>();
        EventHandler stateChanged = (sender, _) =>
        {
            if (sender is IHostPage page)
                changedDuringExit.Add(page);
        };

        try
        {
            initial = _tabs.Documents.Concat(_tabs.SealedPages()).ToArray();
            foreach (var page in initial)
                page.StateChanged += stateChanged;

            var decisions = new Dictionary<IHostPage, CloseDecision>();
            var abandoned = new HashSet<IHostPage>();

            foreach (var page in initial)
            {
                if (!page.HasUnsavedChanges)
                    continue;

                var decision = ClosePrompt is null
                    ? CloseDecision.Cancel
                    : await ClosePrompt(page, true).ConfigureAwait(true);

                decisions[page] = decision;
                if (decision == CloseDecision.Cancel)
                    return false;

                if (decision == CloseDecision.Discard && IsProtected(page))
                {
                    // Explicit abandon of a sealed/frozen draft: audit must be confirmed first.
                    if (MandatoryAudit is null || !await MandatoryAudit(page, "exit-abandon-sealed-draft").ConfigureAwait(true))
                        return false;
                    abandoned.Add(page);
                }
            }

            foreach (var (page, decision) in decisions)
            {
                if (decision != CloseDecision.Save)
                    continue;

                // A sealed/frozen page cannot save; it must be explicitly discarded with audit.
                if (IsProtected(page))
                    return false;

                if (!await page.SaveAsync(ct).ConfigureAwait(true))
                    return false;
            }

            // Re-check after every await: a save may report success while leaving the page dirty,
            // or the page set may have changed while the prompt was open.
            var current = CurrentPages();
            if (!SamePageSet(initial, current))
                return false;
            if (current.Any(page =>
                    page.HasUnsavedChanges
                    && !(decisions.TryGetValue(page, out var decision) && decision == CloseDecision.Discard)))
                return false;

            foreach (var (page, decision) in decisions)
            {
                if (decision != CloseDecision.Discard || abandoned.Contains(page))
                    continue;

                // Check immediately before each discard. A previous async discard may have
                // yielded long enough for this page to be edited, and the old decision must not
                // silently swallow that new edit.
                if (changedDuringExit.Contains(page))
                    return false;

                await page.DiscardAsync(ct).ConfigureAwait(true);
            }

            current = CurrentPages();
            if (!SamePageSet(initial, current)
                || current.Any(page => page.HasUnsavedChanges && !abandoned.Contains(page)))
                return false;

            await _tabs.ReleaseAllAsync(ct).ConfigureAwait(true);

            // Sealed drafts are not in the visible collection; release them explicitly. They were
            // already audited above when they carried unsaved changes.
            foreach (var owner in _tabs.SealedPages().Select(page => page.OwnerSubjectDigest).Where(d => !string.IsNullOrWhiteSpace(d)).Distinct())
                await _tabs.ReleaseSealedAsync(owner!, ct).ConfigureAwait(true);

            approved = true;
            return true;
        }
        finally
        {
            if (initial is not null)
            {
                foreach (var page in initial)
                    page.StateChanged -= stateChanged;
            }

            if (!approved)
                _tabs.EndExit();
        }
    }

    private bool IsProtected(IHostPage page) =>
        page.IsInteractionBlocked || !_tabs.Documents.Contains(page);

    private IHostPage[] CurrentPages() => _tabs.Documents.Concat(_tabs.SealedPages()).ToArray();

    private static bool SamePageSet(IReadOnlyList<IHostPage> first, IReadOnlyList<IHostPage> second)
    {
        if (first.Count != second.Count)
            return false;

        return first.All(page => second.Any(candidate => ReferenceEquals(candidate, page)));
    }
}
