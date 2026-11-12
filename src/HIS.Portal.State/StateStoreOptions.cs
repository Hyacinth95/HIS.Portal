namespace HIS.Portal.State;

public sealed class StateStoreOptions
{
    /// <summary>
    /// Cross-process store lock timeout. Zero (the default) means one attempt: the second writer
    /// gets <see cref="StateBusyException"/> immediately instead of waiting and committing later.
    /// </summary>
    public TimeSpan LockTimeout { get; init; } = TimeSpan.Zero;

    /// <summary>In-process <see cref="GlobalCommitGate"/> wait budget.</summary>
    public TimeSpan GateTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>When true (default) the root volume must report NTFS before any write.</summary>
    public bool RequireNtfs { get; init; } = true;

    /// <summary>How long a writer waits for the exclusive coordination handle. Zero = one attempt.</summary>
    public TimeSpan CoordinationTimeout { get; init; } = TimeSpan.FromSeconds(5);

#if STATE_TEST_HOOKS
    /// <summary>Test-only protocol step observer; compiled out of production assemblies.</summary>
    public ICommitStepObserver? Observer { get; init; }
#endif

    internal DateTime UtcNow() =>
        TimeProvider.GetUtcNow().UtcDateTime;
}

/// <summary>Stable protocol step names. These are diagnostic labels, not storage format.</summary>
public static class CommitSteps
{
    public const string AfterLockAcquired = "after-lock-acquired";
    public const string AfterNextWritten = "after-next-written";
    public const string AfterFenceWritten = "after-fence-written";
    public const string BeforeReplace = "before-replace";
    public const string AfterReplace = "after-replace";
    public const string BeforeJournalAppend = "before-journal-append";
    public const string AfterJournalAppended = "after-journal-appended";
}

#if STATE_TEST_HOOKS
/// <summary>
/// Test-only observation point. The TestDriver uses it to stop a real child process at an exact
/// protocol step and let the parent kill it; it never injects exceptions or writes state.
/// </summary>
public interface ICommitStepObserver
{
    void OnStep(string step, CommitStepContext context);
}

public sealed record CommitStepContext(
    string PluginId,
    string Step,
    int Generation,
    long Revision,
    string TransactionId,
    string FenceSlot,
    long FenceSequence,
    string SnapshotHash);
#endif
