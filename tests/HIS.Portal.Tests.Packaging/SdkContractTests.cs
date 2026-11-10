using System.Reflection;
using HIS.Portal.SDK.Capabilities;
using HIS.Portal.SDK.Errors;
using HIS.Portal.SDK.Manifest;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Tests.Packaging;

/// <summary>
/// P2-020: the plugin-facing SDK is pure BCL, the page identity is reused rather than re-invented,
/// and the lifecycle contract has the exact shape the design freezes for S1.
/// </summary>
public class SdkContractTests
{
    [Fact]
    public void Sdk_references_no_ui_host_runtime_or_packaging_assembly()
    {
        var referenced = typeof(IPlugin).Assembly.GetReferencedAssemblies()
            .Select(name => name.Name ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain(referenced, name => name.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referenced, name => name.StartsWith("HIS.Portal.", StringComparison.Ordinal));
        Assert.DoesNotContain("System.Management", referenced);
    }

    [Fact]
    public void Plugin_lifecycle_contract_matches_the_design()
    {
        var methods = typeof(IPlugin).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .ToDictionary(method => method.Name, StringComparer.Ordinal);

        Assert.Equal(
            new[] { "CanStopAsync", "CreatePageFactory", "InitializeAsync", "StartAsync", "StopAsync" },
            methods.Keys.OrderBy(name => name, StringComparer.Ordinal).ToArray());
        Assert.Equal(typeof(ValueTask<StopReadiness>), methods["CanStopAsync"].ReturnType);
        Assert.Equal(typeof(IPluginPageFactory), methods["CreatePageFactory"].ReturnType);
    }

    [Fact]
    public void Trial_contract_is_a_separate_interface()
    {
        Assert.True(typeof(IPluginTrial).IsInterface);
        Assert.False(typeof(IPluginTrial).IsAssignableFrom(typeof(IPlugin)));
        Assert.Contains(
            typeof(IPluginTrial).GetMethods(),
            method => method.Name == "CheckHealthAsync" && method.ReturnType == typeof(ValueTask<PluginHealthResult>));
    }

    [Fact]
    public void Page_key_reuses_plugin_route_instance_identity()
    {
        var key = PageKey.Create("sample.neutral", "main", "Visit-A");
        var sameInstanceDifferentCase = PageKey.Create("sample.neutral", "main", "visit-a");

        Assert.Equal(key, sameInstanceDifferentCase);
        Assert.Equal("Visit-A", key.InstanceKey.Value);
        Assert.Equal("sample.neutral/main/Visit-A", key.ToString());
    }

    [Theory]
    [InlineData("sample.neutral", true)]
    [InlineData("sample.neutral-v2", true)]
    [InlineData("Sample.Neutral", false)]
    [InlineData("sample..neutral", false)]
    [InlineData("sample/neutral", false)]
    [InlineData("", false)]
    public void Plugin_id_syntax_is_enforced(string value, bool expected)
    {
        Assert.Equal(expected, ManifestSyntax.TryValidatePluginId(value, out _));
    }

    [Theory]
    [InlineData("1.0.0", "1.0.1", -1)]
    [InlineData("1.0.0", "1.0.0", 0)]
    [InlineData("1.2", "1.2.0", 0)]
    [InlineData("2.0.0-beta.1", "2.0.0", -1)]
    public void Portal_version_ordering_is_numeric_and_release_after_prerelease(
        string left,
        string right,
        int expectedSign)
    {
        Assert.True(PortalVersion.TryParse(left, out var parsedLeft), left);
        Assert.True(PortalVersion.TryParse(right, out var parsedRight), right);
        Assert.Equal(expectedSign, Math.Sign(parsedLeft.CompareTo(parsedRight)));
    }

    [Fact]
    public void Capability_name_validates_and_rejects_free_text()
    {
        Assert.True(CapabilityName.TryCreate("notifications.publish", out var name));
        Assert.Equal("notifications.publish", name.Value);
        Assert.False(CapabilityName.TryCreate("Notifications Publish", out _));
        Assert.False(CapabilityName.TryCreate("", out _));
    }

    [Fact]
    public void Plugin_error_codes_are_stable_strings()
    {
        Assert.Equal("TrialContractMissing", PluginErrorCodes.TrialContractMissing);
        Assert.Equal("ManifestInvalid", PluginErrorCodes.ManifestInvalid);
        var error = new PluginError(PluginErrorCodes.SaveFailed, "draft not persisted", "sample.neutral/main");
        Assert.Contains("SaveFailed", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Package_identity_only_checks_non_empty_fields()
    {
        var identity = new PackageIdentity(new PluginId("sample.neutral"), "1.0.0", "not-a-hash");

        Assert.True(identity.IsComplete);
        Assert.False(new PackageIdentity(default, "1.0.0", "sha256:abc").IsComplete);
        Assert.False(new PackageIdentity(new PluginId("sample.neutral"), " ", "sha256:abc").IsComplete);
    }

    [Fact]
    public void Session_contract_exposes_no_identity_or_token()
    {
        var properties = typeof(SDK.Sessions.ISessionContext).GetProperties().Select(property => property.Name).ToArray();

        Assert.Equal(2, properties.Length);
        Assert.Contains("State", properties);
        Assert.Contains("Epoch", properties);
        Assert.DoesNotContain(properties, name =>
            name.Contains("User", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Token", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Password", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Page_edit_state_keeps_save_failed()
    {
        Assert.True(Enum.IsDefined(PageEditState.SaveFailed));
        Assert.Equal(4, Enum.GetValues<PageEditState>().Length);
    }
}
