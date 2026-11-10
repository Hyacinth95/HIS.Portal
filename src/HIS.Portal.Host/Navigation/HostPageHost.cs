using Avalonia.Controls;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Host.Navigation;

/// <summary>
/// Long-lived view host. Tab headers are owned by the tab strip; page views stay mounted here
/// and a switch only changes visibility, so drafts and control state are not rebuilt.
/// </summary>
public sealed class HostPageHost : Grid
{
    private readonly Dictionary<PageKey, Control> _views = [];

    public int ViewCount => _views.Count;

    public int ChildCount => Children.Count;

    public PageKey? ActiveKey { get; private set; }

    public IReadOnlyCollection<PageKey> MountedKeys => _views.Keys.ToArray();

    public void Add(IHostPage page, Control view)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(view);

        if (_views.ContainsKey(page.Key))
            throw new InvalidOperationException($"A view for '{page.Key}' is already mounted.");
        if (!Children.Contains(view))
        {
            view.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            view.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
            view.IsVisible = false;
            Children.Add(view);
        }

        _views.Add(page.Key, view);
    }

    public bool Remove(IHostPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (!_views.Remove(page.Key, out var view))
            return false;

        Children.Remove(view);
        if (ActiveKey == page.Key)
            ActiveKey = null;
        (view as IDisposable)?.Dispose();
        return true;
    }

    public void SetActive(IHostPage? page)
    {
        ActiveKey = page?.Key;
        foreach (var (key, view) in _views)
            view.IsVisible = page is not null && key == page.Key;
    }

    public Control? GetView(PageKey key) => _views.GetValueOrDefault(key);

    public void Clear()
    {
        foreach (var view in _views.Values)
        {
            Children.Remove(view);
            (view as IDisposable)?.Dispose();
        }

        _views.Clear();
        ActiveKey = null;
    }
}
