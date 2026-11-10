namespace HIS.Portal.Host.Navigation;

/// <summary>
/// Exit policy for all open pages. It collects every dirty-page decision before applying any
/// save/discard, so a later cancel or save failure leaves earlier drafts untouched. The tab
/// manager's exit gate prevents new pages/activations/individual closes while the decision or
/// save is in flight.
/// </summary>
public sealed class HostExitCoordinator(HostTabManager tabs)
{
    private readonly HostTabManager _tabs = tabs ?? throw new ArgumentNullException(nameof(tabs));

    /// <summary>Prompt with the page and whether the decision is for application exit.</summary>
    public Func<IHostPage, bool, Task<CloseDecision>>? ClosePrompt { get; set; }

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
            initial = _tabs.Documents.ToArray();
            foreach (var page in initial)
                page.StateChanged += stateChanged;

            var decisions = new Dictionary<IHostPage, CloseDecision>();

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
            }

            foreach (var (page, decision) in decisions)
            {
                if (decision != CloseDecision.Save)
                    continue;

                if (!await page.SaveAsync(ct).ConfigureAwait(true))
                    return false;
            }

            // Re-check after every await: a save may report success while leaving the page dirty,
            // or the page set may have changed while the prompt was open.
            var current = _tabs.Documents.ToArray();
            if (!SamePageSet(initial, current))
                return false;
            if (current.Any(page =>
                    page.HasUnsavedChanges
                    && !(decisions.TryGetValue(page, out var decision) && decision == CloseDecision.Discard)))
                return false;

            // A page that was edited after its discard decision must not be silently discarded.
            if (decisions.Any(pair => pair.Value == CloseDecision.Discard && changedDuringExit.Contains(pair.Key)))
                return false;

            foreach (var (page, decision) in decisions)
            {
                if (decision != CloseDecision.Discard)
                    continue;

                // Check immediately before each discard. A previous async discard may have
                // yielded long enough for this page to be edited, and the old decision must not
                // silently swallow that new edit. Earlier explicit discards are not undone; exit
                // is simply aborted before ReleaseAll.
                if (changedDuringExit.Contains(page))
                    return false;

                await page.DiscardAsync(ct).ConfigureAwait(true);
            }

            current = _tabs.Documents.ToArray();
            if (!SamePageSet(initial, current) || current.Any(page => page.HasUnsavedChanges))
                return false;

            await _tabs.ReleaseAllAsync(ct).ConfigureAwait(true);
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

    private static bool SamePageSet(IReadOnlyList<IHostPage> first, IReadOnlyList<IHostPage> second)
    {
        if (first.Count != second.Count)
            return false;

        return first.All(page => second.Any(candidate => ReferenceEquals(candidate, page)));
    }
}
