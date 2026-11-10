using HIS.Portal.PackageTool;
using HIS.Portal.SDK.Manifest;

namespace HIS.Portal.Tests.Packaging;

/// <summary>
/// P2-022: manifest validator positive and negative cases. Every negative case asserts the stable
/// issue code, not just "invalid", so a future relaxation is visible.
/// </summary>
public class ManifestValidatorTests
{
    private static string ValidJson() => PackageFactory.ManifestJson();

    private static bool Has(ManifestValidationResult result, ManifestIssueCode code) =>
        result.Issues.Any(issue => issue.Code == code);

    [Fact]
    public void Valid_manifest_is_accepted()
    {
        var result = ManifestValidator.Validate(ValidJson());

        Assert.True(result.IsValid, result.Describe());
        Assert.NotNull(result.Manifest);
        Assert.Equal("sample.neutral", result.Manifest!.Id);
        Assert.Equal("1.0.0", result.Manifest.Version);
        Assert.Single(result.Manifest.Routes);
    }

    [Fact]
    public void Unknown_root_field_is_rejected()
    {
        var result = ManifestValidator.Validate(
            PackageFactory.ManifestJson(extraRootFields: new Dictionary<string, string> { ["vendor"] = "acme" }));

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.UnknownField), result.Describe());
    }

    [Fact]
    public void X_prefixed_field_is_diagnostic_only()
    {
        var result = ManifestValidator.Validate(
            PackageFactory.ManifestJson(extraRootFields: new Dictionary<string, string> { ["x-lab-note"] = "ok" }));

        Assert.True(result.IsValid, result.Describe());
        Assert.Contains("$.x-lab-note", result.Diagnostics);
    }

    [Fact]
    public void Duplicate_json_property_is_rejected()
    {
        var json = ValidJson().Replace(
            "\"id\": \"sample.neutral\",",
            "\"id\": \"sample.neutral\",\n  \"id\": \"sample.other\",",
            StringComparison.Ordinal);

        var result = ManifestValidator.Validate(json);

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.JsonInvalid), result.Describe());
    }

    [Fact]
    public void Non_object_root_is_rejected()
    {
        var result = ManifestValidator.Validate("[]");

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.JsonInvalid), result.Describe());
    }

    [Fact]
    public void Unsupported_schema_version_is_rejected()
    {
        var result = ManifestValidator.Validate(PackageFactory.ManifestJson(schemaVersion: 2));

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.UnsupportedSchemaVersion), result.Describe());
    }

    [Theory]
    [InlineData("Sample.Neutral")]
    [InlineData("sample..neutral")]
    [InlineData("sample neutral")]
    [InlineData("")]
    public void Invalid_plugin_id_is_rejected(string id)
    {
        var result = ManifestValidator.Validate(PackageFactory.ManifestJson(id: id));

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.InvalidIdentifier), result.Describe());
    }

    [Theory]
    [InlineData("v1.0.0")]
    [InlineData("1.0.0.0.0")]
    [InlineData("1..0")]
    [InlineData("")]
    public void Invalid_version_is_rejected(string version)
    {
        var result = ManifestValidator.Validate(PackageFactory.ManifestJson(version: version));

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.InvalidVersion), result.Describe());
    }

    [Theory]
    [InlineData("/etc/passwd.dll")]
    [InlineData("../escape.dll")]
    [InlineData("lib\\net10.0\\x.dll")]
    [InlineData("C:/plugins/x.dll")]
    [InlineData("//server/share/x.dll")]
    [InlineData("lib/net10.0/../x.dll")]
    public void Unsafe_entry_assembly_path_is_rejected(string assembly)
    {
        var result = ManifestValidator.Validate(PackageFactory.ManifestJson(assembly: assembly));

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.InvalidPath), result.Describe());
    }

    [Fact]
    public void Entry_outside_lib_is_rejected()
    {
        var result = ManifestValidator.Validate(PackageFactory.ManifestJson(assembly: "assets/x.dll"));

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.InvalidPath), result.Describe());
    }

    [Fact]
    public void Entry_shared_assembly_is_rejected()
    {
        var result = ManifestValidator.Validate(PackageFactory.ManifestJson(assembly: "lib/net10.0/HIS.Portal.SDK.dll"));

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.SharedAssemblyForbidden), result.Describe());
    }

    [Theory]
    [InlineData("NeutralPlugin")]
    [InlineData("Sample..NeutralPlugin")]
    [InlineData("1Sample.Neutral")]
    public void Invalid_type_name_is_rejected(string type)
    {
        var result = ManifestValidator.Validate(PackageFactory.ManifestJson(type: type));

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.InvalidIdentifier), result.Describe());
    }

    [Fact]
    public void Max_host_below_min_host_is_rejected()
    {
        var result = ManifestValidator.Validate(
            PackageFactory.ManifestJson(minHostVersion: "0.5.0", maxHostVersion: "0.2.0"));

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.InvalidValue), result.Describe());
    }

    [Theory]
    [InlineData("net10", "win-x64")]
    [InlineData("net10.0", "winx64")]
    [InlineData("", "win-x64")]
    public void Invalid_runtime_target_is_rejected(string framework, string rid)
    {
        var result = ManifestValidator.Validate(PackageFactory.ManifestJson(framework: framework, rid: rid));

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.InvalidValue), result.Describe());
    }

    [Fact]
    public void Duplicate_route_id_is_rejected()
    {
        var result = ManifestValidator.Validate(
            PackageFactory.ManifestJson(routes: [("main", "One", "singleton", null), ("main", "Two", "keyed", null)]));

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.DuplicateRoute), result.Describe());
    }

    [Fact]
    public void Route_id_syntax_rejects_uppercase_so_case_collisions_cannot_enter()
    {
        var result = ManifestValidator.Validate(
            PackageFactory.ManifestJson(routes: [("main", "One", "singleton", null), ("Main", "Two", "keyed", null)]));

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.InvalidIdentifier), result.Describe());
        Assert.False(Has(result, ManifestIssueCode.DuplicateRoute), result.Describe());
    }

    [Fact]
    public void Unknown_route_instance_mode_is_rejected()
    {
        var result = ManifestValidator.Validate(
            PackageFactory.ManifestJson(routes: [("main", "One", "many", null)]));

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.InvalidValue), result.Describe());
    }

    [Fact]
    public void Invalid_requested_permission_is_rejected()
    {
        var result = ManifestValidator.Validate(
            PackageFactory.ManifestJson(routes: [("main", "One", "singleton", "Bad Permission")]));

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.InvalidValue), result.Describe());
    }

    [Fact]
    public void Empty_route_list_is_allowed()
    {
        var result = ManifestValidator.Validate(PackageFactory.ManifestJson(routes: []));

        Assert.True(result.IsValid, result.Describe());
        Assert.Empty(result.Manifest!.Routes);
    }

    [Fact]
    public void Duplicate_capability_is_rejected()
    {
        var result = ManifestValidator.Validate(
            PackageFactory.ManifestJson(capabilities: ["events.publish", "events.publish"]));

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.DuplicateCapability), result.Describe());
    }

    [Fact]
    public void Self_dependency_is_rejected()
    {
        var result = ManifestValidator.Validate(
            PackageFactory.ManifestJson(dependencies: [("sample.neutral", "1.0.0", "2.0.0")]));

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.SelfDependency), result.Describe());
    }

    [Fact]
    public void Duplicate_dependency_is_rejected()
    {
        var result = ManifestValidator.Validate(
            PackageFactory.ManifestJson(dependencies:
            [
                ("sample.dep", "1.0.0", "2.0.0"),
                ("sample.dep", "1.0.0", "2.0.0"),
            ]));

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.DuplicateDependency), result.Describe());
    }

    [Fact]
    public void Dependency_cycle_is_rejected_with_graph()
    {
        var options = new ManifestValidationOptions(
            DependencyGraph: new Dictionary<string, IReadOnlyList<PluginDependency>>
            {
                ["sample.cycle.a"] = [new PluginDependency("sample.neutral", "1.0.0", "2.0.0")],
            });
        var result = ManifestValidator.Validate(
            PackageFactory.ManifestJson(dependencies: [("sample.cycle.a", "1.0.0", "2.0.0")]),
            options);

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.DependencyCycle), result.Describe());
    }

    [Fact]
    public void Dependency_outside_allow_list_is_rejected()
    {
        var options = new ManifestValidationOptions(AllowedDependencyIds: Array.Empty<string>());
        var result = ManifestValidator.Validate(
            PackageFactory.ManifestJson(dependencies: [("sample.dep", "1.0.0", "2.0.0")]),
            options);

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.DependencyNotAllowed), result.Describe());
    }

    [Fact]
    public void Dependency_range_with_min_above_max_is_rejected()
    {
        var result = ManifestValidator.Validate(
            PackageFactory.ManifestJson(dependencies: [("sample.dep", "2.0.0", "1.0.0")]));

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.InvalidValue), result.Describe());
    }

    [Fact]
    public void Overlong_display_name_is_rejected()
    {
        var result = ManifestValidator.Validate(
            PackageFactory.ManifestJson(displayName: new string('a', ManifestValidator.MaxDisplayNameLength + 1)));

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.InvalidValue), result.Describe());
    }

    [Fact]
    public void Missing_required_field_is_rejected()
    {
        var json = ValidJson().Replace("\"displayName\": \"Neutral Test Plugin\",", string.Empty, StringComparison.Ordinal);
        var result = ManifestValidator.Validate(json);

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.MissingField), result.Describe());
    }

    [Fact]
    public void Manifest_larger_than_limit_is_rejected()
    {
        var huge = new string('x', ManifestJson.MaxManifestBytes + 1);
        var result = ManifestValidator.Validate(huge);

        Assert.False(result.IsValid);
        Assert.True(Has(result, ManifestIssueCode.JsonInvalid), result.Describe());
    }
}
