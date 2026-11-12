using System.Text.RegularExpressions;

namespace HIS.Portal.SDK.Manifest;

/// <summary>
/// Syntax rules shared by the manifest validator and the packaging verifier. They are deliberately
/// small, culture-invariant and closed: anything not matched here is rejected instead of repaired.
/// </summary>
public static partial class ManifestSyntax
{
    public static int MaxPluginIdLength => 64;

    public static int MaxRouteIdLength => 64;

    public static int MaxPermissionLength => 128;

    public static int MaxPackagePathLength => 240;

    /// <summary>Canonical plugin id: lowercase, dot separated, no empty segment.</summary>
    public static bool TryValidatePluginId(string? value, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            reason = "plugin id is empty";
            return false;
        }

        if (value.Length > MaxPluginIdLength)
        {
            reason = "plugin id is longer than 64 characters";
            return false;
        }

        if (!PluginIdPattern().IsMatch(value))
        {
            reason = "plugin id must be lowercase dot separated segments of [a-z0-9-]";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>Route id inside one plugin: lowercase, unique per plugin, no path characters.</summary>
    public static bool TryValidateRouteId(string? value, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            reason = "route id is empty";
            return false;
        }

        if (value.Length > MaxRouteIdLength)
        {
            reason = "route id is longer than 64 characters";
            return false;
        }

        if (!RouteIdPattern().IsMatch(value))
        {
            reason = "route id must start with a lowercase letter and contain [a-z0-9._-]";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>Capability / requested-permission identifier: a lowercase dot separated name.</summary>
    public static bool TryValidatePermission(string? value, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            reason = "permission is empty";
            return false;
        }

        if (value.Length > MaxPermissionLength)
        {
            reason = "permission is longer than 128 characters";
            return false;
        }

        if (!PermissionPattern().IsMatch(value))
        {
            // The cross-plugin capability name is specified with a capital E
            // (navigation.openExternal:<pluginId>). It is the only documented exception; the suffix
            // must still be a valid plugin id, so this does not open the namespace to free text.
            if (value.StartsWith("navigation.openExternal:", StringComparison.Ordinal))
            {
                var target = value["navigation.openExternal:".Length..];
                if (TryValidatePluginId(target, out var pluginReason))
                {
                    reason = string.Empty;
                    return true;
                }

                reason = "navigation.openExternal requires a valid plugin id: " + pluginReason;
                return false;
            }

            reason = "permission must be a lowercase dot separated name";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>Namespace-qualified CLR type name (no assembly, generic arity or nested markers).</summary>
    public static bool TryValidateTypeName(string? value, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256)
        {
            reason = "type name is empty or longer than 256 characters";
            return false;
        }

        if (!TypeNamePattern().IsMatch(value))
        {
            reason = "type name must be a namespace qualified CLR type name";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>Manifest runtime framework token, for example <c>net10.0</c>.</summary>
    public static bool TryValidateFramework(string? value, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(value) || !FrameworkPattern().IsMatch(value))
        {
            reason = "framework must look like net10.0";
            return false;
        }

        return true;
    }

    /// <summary>Manifest runtime identifier token, for example <c>win-x64</c>.</summary>
    public static bool TryValidateRid(string? value, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 32 || !RidPattern().IsMatch(value))
        {
            reason = "rid must look like win-x64";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Package-relative path rule used by the manifest (entry assembly) and by safe extraction.
    /// Rejects absolute paths, UNC, drive letters, traversal, mixed separators, empty segments,
    /// alternate data streams, trailing dots/spaces and Windows reserved device names.
    /// </summary>
    public static bool IsSafeRelativePackagePath(string? path, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            reason = "path is empty";
            return false;
        }

        if (path.Length > MaxPackagePathLength)
        {
            reason = "path is longer than 240 characters";
            return false;
        }

        if (path.Contains('\\', StringComparison.Ordinal))
        {
            reason = "path uses a backslash; package paths must use '/'";
            return false;
        }

        if (path.StartsWith('/') || path.StartsWith('\\'))
        {
            reason = "path is rooted";
            return false;
        }

        if (path.StartsWith("//", StringComparison.Ordinal) || path.StartsWith("\\\\", StringComparison.Ordinal))
        {
            reason = "path is a UNC path";
            return false;
        }

        if (path.Length >= 2 && path[1] == ':')
        {
            reason = "path carries a drive letter";
            return false;
        }

        if (path.Contains(':', StringComparison.Ordinal))
        {
            reason = "path contains an alternate data stream or extra colon";
            return false;
        }

        if (path.Contains('\0', StringComparison.Ordinal))
        {
            reason = "path contains a NUL character";
            return false;
        }

        if (path.EndsWith('/'))
        {
            path = path[..^1];
        }

        var segments = path.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0)
            {
                reason = "path contains an empty segment";
                return false;
            }

            if (segment is "." or "..")
            {
                reason = "path contains a traversal segment";
                return false;
            }

            if (segment.EndsWith('.') || segment.EndsWith(' '))
            {
                reason = "path segment ends with a dot or a space";
                return false;
            }

            if (IsReservedDeviceName(segment))
            {
                reason = "path segment is a Windows reserved device name";
                return false;
            }
        }

        return true;
    }

    /// <summary>True when the segment is a Win32 reserved device name, with or without an extension.</summary>
    public static bool IsReservedDeviceName(string segment)
    {
        var name = segment;
        var dot = name.IndexOf('.');
        if (dot >= 0)
        {
            name = name[..dot];
        }

        if (name.Equals("CON", StringComparison.OrdinalIgnoreCase)
            || name.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || name.Equals("AUX", StringComparison.OrdinalIgnoreCase)
            || name.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            || name.Equals("CONIN$", StringComparison.OrdinalIgnoreCase)
            || name.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (name.Length == 4
            && (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
            && name[3] is >= '0' and <= '9')
        {
            return true;
        }

        return false;
    }

    /// <summary>Assembly file name (no directory) that must not be shipped inside a plugin package.</summary>
    public static bool IsForbiddenSharedAssembly(string fileName)
    {
        var name = fileName;
        var slash = name.LastIndexOf('/');
        if (slash >= 0)
        {
            name = name[(slash + 1)..];
        }

        if (name.Equals("HIS.Portal.SDK.dll", StringComparison.OrdinalIgnoreCase)
            || name.Equals("HIS.Portal.SDK.Packaging.dll", StringComparison.OrdinalIgnoreCase)
            || name.Equals("HIS.Portal.UI.Avalonia.dll", StringComparison.OrdinalIgnoreCase)
            || name.Equals("HIS.Portal.Packaging.dll", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return name.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase)
               && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,30})(?:\\.[a-z0-9](?:[a-z0-9-]{0,30}))*$", RegexOptions.CultureInvariant)]
    private static partial Regex PluginIdPattern();

    [GeneratedRegex("^[a-z][a-z0-9]*(?:[._-][a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex RouteIdPattern();

    [GeneratedRegex("^[a-z][a-z0-9]*(?:\\.[a-z][a-z0-9]*)+$", RegexOptions.CultureInvariant)]
    private static partial Regex PermissionPattern();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*(?:\\.[A-Za-z_][A-Za-z0-9_]*)+$", RegexOptions.CultureInvariant)]
    private static partial Regex TypeNamePattern();

    [GeneratedRegex("^net[0-9]{1,2}\\.[0-9]$", RegexOptions.CultureInvariant)]
    private static partial Regex FrameworkPattern();

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)+$", RegexOptions.CultureInvariant)]
    private static partial Regex RidPattern();
}
