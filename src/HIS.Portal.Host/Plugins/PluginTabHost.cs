using Avalonia.Controls;
using HIS.Portal.Host.Navigation;
using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;
using HIS.Portal.UI.Avalonia;

namespace HIS.Portal.Host.Plugins;

/// <summary>The shell-owned view registry the plugin tab host mounts through.</summary>
public interface IPluginViewHost
{
    /// <summary>Registers an unmounted view before the tab manager publishes the page.</summary>
    void PreparePluginView(IHostPage page, Control view);

    /// <summary>Removes and disposes a view that was never mounted.</summary>
    void AbandonPluginView(IHostPage page);

    /// <summary>Reports a failed open to the shell without inventing a page or status.</summary>
    void ReportPageOpenFailure(PluginTabOpenOutcome outcome) { }
}

public enum PluginTabOpenResult
{
    Opened,
    Activated,
    Busy,
    Failed,
}

public sealed record PluginTabOpenOutcome(
    PluginTabOpenResult Result,
    string? ReasonCode,
    string Detail,
    IHostPage? Page)
{
    public static PluginTabOpenOutcome OpenedPage(IHostPage page) => new(PluginTabOpenResult.Opened, null, string.Empty, page);

    public static PluginTabOpenOutcome ActivatedPage(IHostPage page) => new(PluginTabOpenResult.Activated, null, string.Empty, page);
}

/// <summary>
/// Opens plugin pages in the real host shell: reuses <see cref="HostTabManager"/> for identity /
/// activation / close decisions, mounts the real <see cref="Control"/> through the shell's page host,
/// and attaches the S3 page hold to the page so the close path returns it exactly once.
///
/// The page factory and the hold are acquired atomically from the same started instance. The
/// authoritative state/fingerprint is revalidated both when the hold is granted and immediately
/// before the new view is mounted; a failure at any step releases the raw page, view and hold with
/// an independent cleanup token (never the caller's possibly-cancelled token).
/// </summary>
public sealed class PluginTabHost
{
    private static readonly CancellationToken CleanupToken = CancellationToken.None;

    private readonly HostTabManager _tabs;
    private readonly IPluginViewHost _viewHost;
    private readonly PluginRuntime _runtime;
    private readonly PluginRuntimeDiagnostics _diagnostics;
    private readonly Runtime.Sessions.RuntimeSessionManager? _sessions;
    private readonly SemaphoreSlim _openGate = new(1, 1);

    public PluginTabHost(
        HostTabManager tabs,
        IPluginViewHost viewHost,
        PluginRuntime runtime,
        Runtime.Sessions.RuntimeSessionManager? sessions = null)
    {
        _tabs = tabs ?? throw new ArgumentNullException(nameof(tabs));
        _viewHost = viewHost ?? throw new ArgumentNullException(nameof(viewHost));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _sessions = sessions;
        _diagnostics = runtime.Diagnostics;
    }

    public async Task<PluginTabOpenOutcome> OpenAsync(
        PageKey key,
        IReadOnlyDictionary<string, string>? parameters = null,
        CancellationToken ct = default)
    {
        if (key.IsEmpty)
            return Failed("PageKeyEmpty", "page key is empty");

        await _openGate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            // Dedupe under the open gate: an already open tab is activated, never duplicated.
            var existing = _tabs.Find(key);
            if (existing is not null)
            {
                var activated = await _tabs.ActivateAsync(existing, ct).ConfigureAwait(true);
                return activated
                    ? PluginTabOpenOutcome.ActivatedPage(existing)
                    : new PluginTabOpenOutcome(PluginTabOpenResult.Busy, "TabBusy", "the existing tab could not be activated", existing);
            }

            PluginPageHold? hold = null;
            IPluginPage? rawPage = null;
            PluginHostPageAdapter? adapter = null;
            Control? createdView = null;
            var viewPrepared = false;
            var opened = false;
            var rawPageReleased = false;
            try
            {
                // One atomic admission: the factory and hold describe the same started instance, and
                // the hold already revalidated the complete authoritative fingerprint.
                hold = await _runtime.AcquirePageHoldAsync(key.PluginId, ct).ConfigureAwait(true);

                if (hold.Factory is not IAvaloniaPluginPageFactory avaloniaFactory)
                    return Failed("PageFactoryMissing", $"page factory for '{key.PluginId}' does not implement IAvaloniaPluginPageFactory");

                rawPage = hold.Factory.CreatePage(new PluginPageRequest(key, parameters));
                if (rawPage is null)
                    return Failed("PageCreationFailed", $"'{key}' returned a null IPluginPage");

                if (!rawPage.Key.Equals(key))
                {
                    // The raw page is not wrapped in an adapter yet: release it explicitly exactly once.
                    await ReleaseRawPageAsync(rawPage).ConfigureAwait(true);
                    rawPageReleased = true;
                    rawPage = null;
                    return Failed("PageKeyMismatch", $"plugin returned key '{key}' for an expected different key");
                }

                // From here the adapter owns the page, the hold and the event subscriptions.
                adapter = new PluginHostPageAdapter(rawPage, hold.Version, _diagnostics, hold, _sessions);
                hold = null;
                rawPage = null;

                createdView = avaloniaFactory.CreateView(adapter.PageForView);
                if (createdView is null)
                    return Failed("ViewCreationFailed", $"'{key}' returned a null Control");

                if (createdView is Window || createdView is TopLevel)
                    return Failed("ViewIsTopLevel", $"'{key}' returned a window/top-level control");

                if (!AvaloniaPageView.IsUnmounted(createdView))
                    return Failed("ViewAlreadyMounted", $"'{key}' returned a control that is already attached");

                // Final admission before the mount: generation/revision/fingerprint and the exact
                // factory must still belong to the same started instance.
                if (!await _runtime.RevalidatePageHoldAsync(adapter.HoldForAdmission!, ct).ConfigureAwait(true))
                    return Failed("AdmissionStale", $"'{key}' changed while the page was being created");

                _viewHost.PreparePluginView(adapter, createdView);
                viewPrepared = true;
                adapter.CloseRequested += OnAdapterCloseRequested;

                var result = await _tabs.OpenAsync(adapter, ct).ConfigureAwait(true);
                if (result == HostPageOpenResult.Opened)
                {
                    opened = true;
                    _diagnostics.Record(key.PluginId.Value, adapter.Version, "tab-opened", key.ToString());
                    return PluginTabOpenOutcome.OpenedPage(adapter);
                }

                if (result == HostPageOpenResult.Busy)
                    return new PluginTabOpenOutcome(PluginTabOpenResult.Busy, "TabBusy", "the tab is busy (closing or exiting)", null);

                // Raced with another open that won; the temporary page/view must not survive.
                return PluginTabOpenOutcome.ActivatedPage(_tabs.Find(key)!);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _diagnostics.Record(key.PluginId.Value, null, "tab-open-failed", ex.GetBaseException().Message);
                return Failed("PageOpenFailed", ex.GetBaseException().Message);
            }
            catch (OperationCanceledException)
            {
                // Cancellation is not a page-open failure: keep the caller-visible result contract
                // (Failed + PageOpenCancelled) but do not publish a failure banner over the current
                // page. Busy results are likewise never reported by this host.
                return Failed("PageOpenCancelled", "the caller cancelled the page open", report: false);
            }
            finally
            {
                if (!opened)
                {
                    await RollbackAsync(
                        adapter,
                        rawPage,
                        rawPageReleased,
                        createdView,
                        viewPrepared,
                        hold,
                        key).ConfigureAwait(true);
                }
            }
        }
        finally
        {
            _openGate.Release();
        }
    }

    public async Task<bool> CloseAsync(IHostPage page, CloseDecision? decision = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(page);
        return await _tabs.TryCloseAsync(page, decision, ct).ConfigureAwait(true);
    }

    private async ValueTask RollbackAsync(
        PluginHostPageAdapter? adapter,
        IPluginPage? rawPage,
        bool rawPageReleased,
        Control? createdView,
        bool viewPrepared,
        PluginPageHold? hold,
        PageKey key)
    {
        if (adapter is not null)
        {
            adapter.CloseRequested -= OnAdapterCloseRequested;

            // Withdraw the failed provisional page through the manager's explicit rollback, not the
            // normal close path: CanClose=false, an exit in progress or a plugin close callback must
            // not be able to veto cleanup of a page that was never successfully activated.
            try
            {
                if (await _tabs.RollbackOpenAsync(adapter).ConfigureAwait(true))
                    _diagnostics.Record(key.PluginId.Value, adapter.Version, "tab-rollback", key.ToString());
            }
            catch (Exception ex)
            {
                _diagnostics.Record(key.PluginId.Value, adapter.Version, "tab-rollback-failed", ex.GetBaseException().Message);
            }

            if (viewPrepared)
                _viewHost.AbandonPluginView(adapter);

            try
            {
                await adapter.ReleaseAsync(CleanupToken).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _diagnostics.Record(key.PluginId.Value, adapter.Version, "tab-release-failed", ex.GetBaseException().Message);
            }

            adapter.Dispose();
        }
        else if (rawPage is not null && !rawPageReleased)
        {
            await ReleaseRawPageAsync(rawPage).ConfigureAwait(true);
        }

        // A view that never reached the shell registry (invalid control, failed creation path) is
        // disposed here; a mounted view is owned by the page host.
        if (!viewPrepared && createdView is IDisposable disposable && AvaloniaPageView.IsUnmounted(createdView))
        {
            try
            {
                disposable.Dispose();
            }
            catch
            {
                // View disposal cannot fail the rollback.
            }
        }

        if (hold is not null)
        {
            try
            {
                await hold.DisposeAsync().ConfigureAwait(true);
            }
            catch
            {
                // Nothing else can be done; diagnostics keeps the failure trail.
            }
        }
    }

    private static async ValueTask ReleaseRawPageAsync(IPluginPage? page)
    {
        if (page is null)
            return;

        try
        {
            await page.ReleaseAsync(CleanupToken).ConfigureAwait(false);
        }
        catch
        {
            // The failed open must not leak the page; release is best effort and idempotent.
        }
    }

    private void OnAdapterCloseRequested(object? sender, EventArgs e)
    {
        if (sender is PluginHostPageAdapter adapter)
            _ = CloseAsync(adapter);
    }

    private PluginTabOpenOutcome Failed(string reasonCode, string detail, bool report = true)
    {
        var outcome = new PluginTabOpenOutcome(PluginTabOpenResult.Failed, reasonCode, detail, null);
        if (report)
            _viewHost.ReportPageOpenFailure(outcome);
        return outcome;
    }
}


