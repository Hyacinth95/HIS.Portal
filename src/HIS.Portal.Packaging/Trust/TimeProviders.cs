namespace HIS.Portal.Packaging.Trust;

/// <summary>
/// Injectable time source (design section 6.2.4). Production uses the system clock; tests and the
/// package tool inject a fixed clock. There is no RFC3161 evidence behind this seam.
/// </summary>
public interface ITimeProvider
{
    DateTimeOffset UtcNow { get; }
}

/// <summary>Production clock. It is not trusted beyond the rollback high-water check.</summary>
public sealed class SystemTimeProvider : ITimeProvider
{
    public static SystemTimeProvider Instance { get; } = new();

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

/// <summary>
/// Persisted "last seen UTC" high-water mark (design section 6.2.4). S2 owns the durable store;
/// S1 only depends on this port so a clock rollback is detectable without writing state itself.
/// </summary>
public interface IVerificationClockHighWater
{
    DateTimeOffset? LastSeenUtc { get; }

    void Observe(DateTimeOffset utcNow);
}

/// <summary>In-memory high-water mark for tests and the package tool.</summary>
public sealed class InMemoryClockHighWater : IVerificationClockHighWater
{
    private DateTimeOffset? _lastSeen;

    public InMemoryClockHighWater(DateTimeOffset? lastSeenUtc = null)
    {
        _lastSeen = lastSeenUtc;
    }

    public DateTimeOffset? LastSeenUtc => _lastSeen;

    public void Observe(DateTimeOffset utcNow)
    {
        if (_lastSeen is null || utcNow > _lastSeen)
        {
            _lastSeen = utcNow;
        }
    }
}
