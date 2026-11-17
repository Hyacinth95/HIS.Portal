namespace HIS.Portal.Modules.WebDemo;

/// <summary>
/// The pinned Avalonia.Controls.WebView 12.0.1 contract only exposes a boolean
/// <c>WebViewNavigationCompletedEventArgs.IsSuccess</c> and the request <see cref="Uri"/>; it does
/// not expose a WebView2 error status on the cross-platform event args. This coordinator therefore
/// keeps the navigation attempt identity locally so a completion from an older attempt, a late
/// completion after a timeout, or a completion after disposal cannot turn the form Ready.
/// </summary>
internal enum WebNavigationPhase
{
    Idle,
    Loading,
    Ready,
    Failed,
    TimedOut,
    Disposed,
}

internal enum WebNavigationCompletion
{
    Ignored,
    Ready,
    Failed,
}

internal sealed class WebNavigationCoordinator
{
    private long _attempt;
    private Uri? _expectedRequest;
    private bool _disposed;

    public WebNavigationPhase Phase { get; private set; } = WebNavigationPhase.Idle;

    public long Attempt => _attempt;

    public int StartedCount { get; private set; }

    public int CompletionCount { get; private set; }

    public string? FailureDetail { get; private set; }

    public bool Begin(Uri? expectedRequest)
    {
        if (_disposed)
            return false;

        _attempt++;
        _expectedRequest = expectedRequest;
        Phase = WebNavigationPhase.Loading;
        FailureDetail = null;
        StartedCount++;
        return true;
    }

    public WebNavigationCompletion Complete(long attempt, bool isSuccess, Uri? request)
    {
        if (_disposed || Phase != WebNavigationPhase.Loading || attempt != _attempt)
            return WebNavigationCompletion.Ignored;

        CompletionCount++;

        // A foreign request is rejected before either success or failure can mutate state. An
        // empty request is likewise not proof that this generation completed the local file.
        if (request is null
            || _expectedRequest is null
            || !SameRequest(_expectedRequest, request))
        {
            return WebNavigationCompletion.Ignored;
        }

        if (!isSuccess)
        {
            Phase = WebNavigationPhase.Failed;
            FailureDetail = "WebViewNavigationCompletedEventArgs.IsSuccess == false";
            return WebNavigationCompletion.Failed;
        }

        Phase = WebNavigationPhase.Ready;
        FailureDetail = null;
        return WebNavigationCompletion.Ready;
    }

    public bool Timeout(long attempt)
    {
        if (_disposed
            || Phase is WebNavigationPhase.Ready or WebNavigationPhase.Failed
                or WebNavigationPhase.TimedOut or WebNavigationPhase.Disposed)
            return false;
        if (Phase == WebNavigationPhase.Loading && attempt != _attempt)
            return false;

        Phase = WebNavigationPhase.TimedOut;
        FailureDetail = "bounded navigation timeout";
        return true;
    }

    public void Fail(string detail)
    {
        if (_disposed || Phase is WebNavigationPhase.TimedOut or WebNavigationPhase.Disposed)
            return;

        Phase = WebNavigationPhase.Failed;
        FailureDetail = detail;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Phase = WebNavigationPhase.Disposed;
    }

    private static bool SameRequest(Uri expected, Uri actual)
    {
        if (!string.Equals(expected.Scheme, actual.Scheme, StringComparison.OrdinalIgnoreCase))
            return false;

        if (expected.IsFile && actual.IsFile)
        {
            return string.Equals(
                Path.GetFullPath(expected.LocalPath),
                Path.GetFullPath(actual.LocalPath),
                StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(expected.AbsoluteUri, actual.AbsoluteUri, StringComparison.OrdinalIgnoreCase);
    }
}
