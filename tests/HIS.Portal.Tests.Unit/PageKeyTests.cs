using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Tests.Unit;

public class PageKeyTests
{
    [Fact]
    public void Create_TrimsValues_AndDefaultsToSingletonInstance()
    {
        var key = PageKey.Create(" sample.neutral ", " main ");

        Assert.Equal("sample.neutral", key.PluginId.Value);
        Assert.Equal("main", key.RouteId.Value);
        Assert.Equal("default", key.InstanceKey.Value);
        Assert.Equal("sample.neutral/main/default", key.ToString());
    }

    [Fact]
    public void InstanceKey_IsOrdinalIgnoreCase_ButDisplayKeepsOriginalValue()
    {
        var first = PageKey.Create("sample.neutral", "detail", "Visit-A");
        var second = PageKey.Create("sample.neutral", "detail", "visit-a");

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.Equal("Visit-A", first.InstanceKey.Value);
        Assert.Equal("visit-a", second.InstanceKey.Value);
    }

    [Fact]
    public void PluginAndRoute_AreOrdinal_SoCaseChangesAreDistinct()
    {
        var lower = PageKey.Create("sample.neutral", "main");
        var upperRoute = PageKey.Create("sample.neutral", "Main");
        var upperPlugin = PageKey.Create("Sample.Neutral", "main");

        Assert.NotEqual(lower, upperRoute);
        Assert.NotEqual(lower, upperPlugin);
    }

    [Fact]
    public void SamePluginAndRoute_DifferentInstance_AreDifferentPages()
    {
        var first = PageKey.Create("sample.neutral", "detail", "A");
        var second = PageKey.Create("sample.neutral", "detail", "B");

        Assert.NotEqual(first, second);
        Assert.Equal(2, new HashSet<PageKey> { first, second }.Count);
    }

    [Fact]
    public void Create_RejectsEmptyComponents()
    {
        Assert.Throws<ArgumentException>(() => PageKey.Create("", "main"));
        Assert.Throws<ArgumentException>(() => PageKey.Create("sample.neutral", " "));
        Assert.Throws<ArgumentException>(() => PageKey.Create("sample.neutral", "main", ""));
    }

    [Fact]
    public void HostKey_IsExplicitlyHostOwned()
    {
        var key = PageKey.ForHost("workspace");

        Assert.Equal("host", key.PluginId.Value);
        Assert.Equal("workspace", key.RouteId.Value);
        Assert.Equal("default", key.InstanceKey.Value);
    }
}
