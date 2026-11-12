namespace HIS.Portal.Runtime.Lifecycle;

/// <summary>
/// Bounded lifecycle budgets for the S3 in-process runtime. Timeouts exist so one plugin callback
/// cannot block other plugins or the host forever; they are not an S4/S5 policy.
/// </summary>
public sealed class PluginRuntimeOptions
{
    public TimeSpan InitializeTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan CanStopTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Bound for the synchronous page-factory callback (run off the caller thread).</summary>
    public TimeSpan FactoryTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Test/diagnostic-only delay before an auto-stop request starts. Production default is zero.</summary>
    public TimeSpan AutoStopStartDelay { get; init; } = TimeSpan.Zero;

    /// <summary>How long a lifecycle request waits for another transition of the same plugin.</summary>
    public TimeSpan TransitionTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Budget for cleanup after cancellation/failure (uses an independent token).</summary>
    public TimeSpan CleanupTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public int UnloadGcAttempts { get; init; } = 20;

    /// <summary>
    /// S4 fail-closed default: a page may only be admitted while the session is authenticated and
    /// unlocked. With no session composition attached this denies every page open instead of
    /// pretending the runtime is available.
    /// </summary>
    public bool RequireInteractiveSessionForPages { get; init; } = true;
}

