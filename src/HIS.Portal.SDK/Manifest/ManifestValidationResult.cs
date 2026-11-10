namespace HIS.Portal.SDK.Manifest;

/// <summary>Stable manifest problem codes. They are asserted by tests and mapped to verifier reasons.</summary>
public enum ManifestIssueCode
{
    JsonInvalid,
    UnsupportedSchemaVersion,
    MissingField,
    UnknownField,
    InvalidValue,
    InvalidIdentifier,
    InvalidVersion,
    InvalidPath,
    DuplicateRoute,
    DuplicateCapability,
    DuplicateDependency,
    SelfDependency,
    DependencyCycle,
    SharedAssemblyForbidden,
    DependencyNotAllowed,
}

/// <summary>One manifest problem: a code, the JSON path and a human readable message.</summary>
public sealed record ManifestIssue(ManifestIssueCode Code, string Path, string Message);

/// <summary>
/// Result of manifest validation. <see cref="Manifest"/> is non-null only when parsing produced a
/// complete model; <see cref="IsValid"/> additionally requires every semantic rule to pass.
/// </summary>
public sealed record ManifestValidationResult(
    bool IsValid,
    PluginManifest? Manifest,
    IReadOnlyList<ManifestIssue> Issues,
    IReadOnlyList<string> Diagnostics)
{
    public static ManifestValidationResult Valid(PluginManifest manifest, IReadOnlyList<string>? diagnostics = null) =>
        new(true, manifest, Array.Empty<ManifestIssue>(), diagnostics ?? Array.Empty<string>());

    public static ManifestValidationResult Invalid(IReadOnlyList<ManifestIssue> issues) =>
        new(false, null, issues, Array.Empty<string>());

    public string? FirstCode => Issues.Count == 0 ? null : Issues[0].Code.ToString();

    public string Describe() =>
        Issues.Count == 0
            ? "valid"
            : string.Join("; ", Issues.Select(issue => $"{issue.Code}@{issue.Path}: {issue.Message}"));
}
