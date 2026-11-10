using System.Globalization;

namespace HIS.Portal.SDK.Manifest;

/// <summary>
/// Small numeric version used by the manifest (<c>version</c>, <c>sdk.*</c>, dependency ranges).
/// It is intentionally not <see cref="System.Version"/>: a missing component is zero, an optional
/// prerelease suffix is preserved for display, and comparison never depends on culture.
/// This is a manifest-format type, not a general-purpose SemVer implementation.
/// </summary>
public readonly record struct PortalVersion : IComparable<PortalVersion>
{
    private readonly string? _prerelease;

    private PortalVersion(int major, int minor, int build, int revision, string? prerelease, string raw)
    {
        Major = major;
        Minor = minor;
        Build = build;
        Revision = revision;
        _prerelease = prerelease;
        Raw = raw;
    }

    public int Major { get; }

    public int Minor { get; }

    public int Build { get; }

    public int Revision { get; }

    /// <summary>Original text, so diagnostics show exactly what the manifest contained.</summary>
    public string Raw { get; }

    public bool HasPrerelease => !string.IsNullOrEmpty(_prerelease);

    public static bool TryParse(string? value, out PortalVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var text = value.Trim();
        if (text.Length > 64)
        {
            return false;
        }

        var prerelease = (string?)null;
        var plus = text.IndexOf('+');
        if (plus >= 0)
        {
            // Build metadata is accepted and ignored for ordering, but it still has to be sane.
            var metadata = text[(plus + 1)..];
            if (!IsDotSeparatedIdentifier(metadata))
            {
                return false;
            }

            text = text[..plus];
        }

        var dash = text.IndexOf('-');
        if (dash >= 0)
        {
            prerelease = text[(dash + 1)..];
            if (!IsDotSeparatedIdentifier(prerelease))
            {
                return false;
            }

            text = text[..dash];
        }

        var parts = text.Split('.');
        if (parts.Length is < 2 or > 4)
        {
            return false;
        }

        Span<int> numbers = stackalloc int[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0 || parts[i].Length > 9)
            {
                return false;
            }

            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                return false;
            }

            numbers[i] = parsed;
        }

        version = new PortalVersion(numbers[0], numbers[1], numbers[2], numbers[3], prerelease, value.Trim());
        return true;
    }

    public int CompareTo(PortalVersion other)
    {
        var result = Major.CompareTo(other.Major);
        if (result != 0)
        {
            return result;
        }

        result = Minor.CompareTo(other.Minor);
        if (result != 0)
        {
            return result;
        }

        result = Build.CompareTo(other.Build);
        if (result != 0)
        {
            return result;
        }

        result = Revision.CompareTo(other.Revision);
        if (result != 0)
        {
            return result;
        }

        // A release sorts after any of its prereleases; two prereleases compare ordinally.
        if (!HasPrerelease && !other.HasPrerelease)
        {
            return 0;
        }

        if (!HasPrerelease)
        {
            return 1;
        }

        if (!other.HasPrerelease)
        {
            return -1;
        }

        return string.Compare(_prerelease, other._prerelease, StringComparison.OrdinalIgnoreCase);
    }

    public static bool operator <(PortalVersion left, PortalVersion right) => left.CompareTo(right) < 0;

    public static bool operator >(PortalVersion left, PortalVersion right) => left.CompareTo(right) > 0;

    public static bool operator <=(PortalVersion left, PortalVersion right) => left.CompareTo(right) <= 0;

    public static bool operator >=(PortalVersion left, PortalVersion right) => left.CompareTo(right) >= 0;

    public override string ToString() => Raw ?? string.Empty;

    private static bool IsDotSeparatedIdentifier(string value)
    {
        if (value.Length == 0 || value.Length > 64)
        {
            return false;
        }

        foreach (var segment in value.Split('.'))
        {
            if (segment.Length == 0)
            {
                return false;
            }

            foreach (var c in segment)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c != '-')
                {
                    return false;
                }
            }
        }

        return true;
    }
}
