namespace HIS.Portal.SDK.Routing;

/// <summary>
/// Canonical manifest plugin identifier. Validation is performed by the S1 manifest validator;
/// S0 only carries the value and never invents a normalized form.
/// </summary>
public readonly record struct PluginId(string Value)
{
    public bool IsEmpty => string.IsNullOrWhiteSpace(Value);

    public override string ToString() => Value ?? string.Empty;
}

/// <summary>Manifest route identifier, unique within a plugin.</summary>
public readonly record struct RouteId(string Value)
{
    public bool IsEmpty => string.IsNullOrWhiteSpace(Value);

    public override string ToString() => Value ?? string.Empty;
}

/// <summary>
/// Instance key of a keyed route. Display keeps the original value; identity comparison is
/// ordinal-ignore-case per the implementation design (section 6.6.1).
/// </summary>
public readonly record struct InstanceKey(string Value)
{
    public bool IsEmpty => string.IsNullOrWhiteSpace(Value);

    public override string ToString() => Value ?? string.Empty;
}
