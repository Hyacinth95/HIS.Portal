using Avalonia.Controls;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;
using HIS.Portal.UI.Avalonia;

namespace HIS.Portal.Tests.Packaging;

/// <summary>
/// P2-021: the Avalonia page factory returns an unmounted <see cref="Control"/> and never creates a
/// window or top level. Mounting is the host's job (S3), so the contract test only asserts the
/// boundary, not any tab behaviour.
/// </summary>
public class AvaloniaPageFactoryTests
{
    [Fact]
    public void Create_view_returns_unmounted_control()
    {
        var factory = new TestPageFactory();
        var control = factory.CreateView(new TestPluginPage());

        Assert.NotNull(control);
        Assert.Null(control.Parent);
        Assert.Null(TopLevel.GetTopLevel(control));
        Assert.True(AvaloniaPageView.IsUnmounted(control));
        Assert.False(AvaloniaPageView.IsMounted(control));
    }

    [Fact]
    public void Create_view_does_not_create_a_window()
    {
        var factory = new TestPageFactory();
        var control = factory.CreateView(new TestPluginPage());

        Assert.IsNotType<Window>(control);
        Assert.IsType<Border>(control);
        Assert.Null(TopLevel.GetTopLevel(control));
    }

    [Fact]
    public void Factory_is_an_avalon_plugin_page_factory()
    {
        IAvaloniaPluginPageFactory factory = new TestPageFactory();

        Assert.IsAssignableFrom<IPluginPageFactory>(factory);
        var page = factory.CreatePage(new PluginPageRequest(PageKey.Create("sample.neutral", "main")));
        Assert.Equal("sample.neutral", page.Key.PluginId.Value);
        Assert.NotNull(factory.CreateView(page));
    }

    [Fact]
    public void Unmounted_check_rejects_null()
    {
        Assert.Throws<ArgumentNullException>(() => AvaloniaPageView.IsUnmounted(null!));
    }

    private sealed class TestPageFactory : IAvaloniaPluginPageFactory
    {
        public IPluginPage CreatePage(PluginPageRequest request) => new TestPluginPage(request.Key);

        public Control CreateView(IPluginPage page)
        {
            Assert.NotNull(page);
            return new Border { Name = "NeutralPageView" };
        }
    }

    private sealed class TestPluginPage : IPluginPage
    {
        public TestPluginPage(PageKey? key = null)
        {
            Key = key ?? PageKey.Create("sample.neutral", "main");
        }

        public PageKey Key { get; }

        public string Title => "Neutral Test";

        public bool CanClose => true;

        public PageEditState EditState => PageEditState.Clean;

        public bool HasUnsavedChanges => false;

        public event EventHandler? EditStateChanged
        {
            add { }
            remove { }
        }

        public event EventHandler<PageCloseRequestedEventArgs>? CloseRequested
        {
            add { }
            remove { }
        }

        public ValueTask OnActivatedAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask OnDeactivatedAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask<bool> SaveAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);

        public ValueTask DiscardAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask ReleaseAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
