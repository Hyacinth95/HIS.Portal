using HIS.Portal.SDK.Manifest;

namespace HIS.Portal.SDK.Capabilities;

/// <summary>
/// Capability identifier requested by a manifest. The identifier is only a name: whether it is
/// granted is decided by site policy in S4, never by the manifest itself.
/// </summary>
public readonly record struct CapabilityName(string Value)
{
    public bool IsEmpty => string.IsNullOrWhiteSpace(Value);

    public static bool TryCreate(string? value, out CapabilityName name)
    {
        if (!ManifestSyntax.TryValidatePermission(value, out _))
        {
            name = default;
            return false;
        }

        name = new CapabilityName(value!);
        return true;
    }

    public override string ToString() => Value ?? string.Empty;
}
