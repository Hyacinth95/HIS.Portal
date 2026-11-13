using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Runtime.Routing;

/// <summary>
/// S4 host ownership over one canonical store root. It wraps the State-layer shared coordination
/// handle: while it is held, every authoritative writer (bootstrap/commit/tombstone) is excluded by
/// the OS at the same coordination file, so a validated route candidate cannot change underneath the
/// open routes. A named mutex or a documentation statement is deliberately not accepted as proof.
/// Non-cooperating writers outside the protocol require S8 ACL/service separation and are out of S4.
/// </summary>
public sealed class StoreAuthorityLease : IDisposable
{
    public const string LockFileName = StoreCoordinationLease.FileName;

    private readonly StoreCoordinationLease _lease;

    private StoreAuthorityLease(StoreCoordinationLease lease)
    {
        _lease = lease;
        StoreRoot = lease.StoreRoot;
        LockPath = lease.LockPath;
    }

    public string StoreRoot { get; }

    public string LockPath { get; }

    public StoreCoordinationMode Mode => _lease.Mode;

    public bool IsHeld => _lease.IsHeld;

    public static bool TryAcquire(string storeRoot, out StoreAuthorityLease? lease, out string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeRoot);
        lease = null;
        reason = string.Empty;

        string root;
        try
        {
            root = StateStoreLayout.NormalizeRoot(storeRoot);
        }
        catch (Exception ex)
        {
            reason = "AUTHORITY_PATH_INVALID: " + ex.GetBaseException().Message;
            return false;
        }

        if (root.StartsWith(@"\\", StringComparison.Ordinal))
        {
            reason = "AUTHORITY_STORE_NOT_LOCAL: UNC store roots cannot prove writer ownership in S4";
            return false;
        }

        if (!Directory.Exists(root))
        {
            reason = "AUTHORITY_STORE_MISSING";
            return false;
        }

        try
        {
            var drive = new DriveInfo(root);
            if (drive.DriveType != DriveType.Fixed)
            {
                reason = $"AUTHORITY_STORE_NOT_FIXED: {drive.DriveType}";
                return false;
            }
        }
        catch (Exception ex)
        {
            reason = "AUTHORITY_VOLUME_UNVERIFIED: " + ex.GetBaseException().Message;
            return false;
        }

        // The host must also prove local NTFS and path security exactly like a writer.
        try
        {
            var store = new StateStore(root);
            var stateLease = store.AcquireSharedOwnership(TimeSpan.FromSeconds(1));
            lease = new StoreAuthorityLease(stateLease);
            return true;
        }
        catch (StateBusyException ex)
        {
            reason = "AUTHORITY_ALREADY_OWNED: " + ex.Message;
            return false;
        }
        catch (Exception ex) when (ex is StateValidationException or IOException or UnauthorizedAccessException)
        {
            reason = "AUTHORITY_UNPROVEN: " + ex.GetBaseException().Message;
            return false;
        }
    }

    public static StoreAuthorityLease ForOwnershipTest(StoreCoordinationLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        return new StoreAuthorityLease(lease);
    }

    public void Dispose() => _lease.Dispose();
}

/// <summary>One authoritative snapshot verified under S2's store.lock, with its invalidation stamp.</summary>
public sealed record VerifiedRouteState(
    PluginStateSnapshot Snapshot,
    long InvalidationVersion,
    long FenceSequence,
    DateTimeOffset ReadAt,
    int ProcessId);

public sealed record AuthorityReadResult(
    bool Proven,
    VerifiedRouteState? State,
    string ReasonCode,
    string Detail)
{
    public static AuthorityReadResult Ok(VerifiedRouteState state) => new(true, state, string.Empty, string.Empty);

    public static AuthorityReadResult Deny(string reasonCode, string detail) => new(false, null, reasonCode, detail);
}

/// <summary>
/// S4 authoritative state reader. Every route decision re-reads the full authoritative snapshot
/// through <see cref="StateStore.ReadAuthoritativeState"/> (which takes the S2 global gate and
/// cross-process <c>store.lock</c> for the short read only) and publishes a candidate stamped with
/// the current invalidation version.
///
/// The protocol is invalidate-before / verify-after: any external change (gate close, session or
/// permission invalidation, and any future S4 write) calls <see cref="Invalidate"/> first; a
/// candidate is committable only while its stamp is still current and it is the latest verified
/// snapshot for that plugin. No store lock is held while a plugin is called or while the UI commits.
/// </summary>
public sealed class AuthorityStateReader
{
    private readonly object _sync = new();
    private readonly Dictionary<string, VerifiedRouteState> _latest = new(StringComparer.Ordinal);
    private readonly StateStore _store;
    private readonly TimeProvider _time;
    private readonly bool _ownershipValid;
    private readonly string _ownershipError;
    private StoreAuthorityLease? _lease;
    private long _invalidationVersion;

    public AuthorityStateReader(string storeRoot, StoreAuthorityLease lease, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(lease);
        _lease = lease;
        _time = time ?? TimeProvider.System;
        _store = new StateStore(storeRoot);

        // A lease for a different root, a writer-mode handle or a non-canonical path can never prove
        // the snapshot this reader serves. Such a reader stays denied instead of silently trusting
        // whatever root happened to be leased.
        var expected = StateStoreLayout.NormalizeRoot(storeRoot);
        _ownershipValid = lease.Mode == StoreCoordinationMode.SharedReader
                          && string.Equals(lease.StoreRoot, expected, StringComparison.OrdinalIgnoreCase)
                          && string.Equals(lease.LockPath, Path.Combine(expected, StoreCoordinationLease.FileName), StringComparison.OrdinalIgnoreCase);
        _ownershipError = _ownershipValid
            ? string.Empty
            : "AUTHORITY_ROOT_MISMATCH: the lease does not describe this canonical store root in shared-read mode";
        StoreRoot = expected;
    }

    public string StoreRoot { get; }

    public bool Proven
    {
        get
        {
            var lease = Volatile.Read(ref _lease);
            return _ownershipValid && lease is not null && lease.IsHeld;
        }
    }

    /// <summary>
    /// Rebinds the reader to a freshly acquired shared read lease after the updater's exclusive write
    /// window. Every previous candidate is invalidated and must be re-read; the caller must also
    /// revalidate the current instance/policy before opening a gate.
    /// </summary>
    public void Rebind(StoreAuthorityLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var expected = StoreRoot;
        if (lease.Mode != StoreCoordinationMode.SharedReader
            || !string.Equals(lease.StoreRoot, expected, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(lease.LockPath, Path.Combine(expected, StoreCoordinationLease.FileName), StringComparison.OrdinalIgnoreCase))
        {
            throw new StateValidationException(
                "AUTHORITY_REBIND_MISMATCH",
                "the replacement lease does not describe this canonical store root in shared-read mode");
        }

        lock (_sync)
        {
            Interlocked.Exchange(ref _lease, lease);
            _latest.Clear();
            Interlocked.Increment(ref _invalidationVersion);
        }
    }

    /// <summary>Drops shared ownership; every subsequent admission is denied until <see cref="Rebind"/>.</summary>
    public void ReleaseOwnership()
    {
        lock (_sync)
        {
            Interlocked.Exchange(ref _lease, null);
            _latest.Clear();
            Interlocked.Increment(ref _invalidationVersion);
        }
    }

    /// <summary>Why this reader is not proven (empty when it is).</summary>
    public string OwnershipError => _ownershipError;

    public long InvalidationVersion => Volatile.Read(ref _invalidationVersion);

    /// <summary>Marks every previously verified candidate unusable. Call before any write or gate close.</summary>
    public long Invalidate() => Interlocked.Increment(ref _invalidationVersion);

    public async ValueTask<AuthorityReadResult> ReadAsync(
        PluginId pluginId,
        CancellationToken cancellationToken = default)
    {
        if (!Proven)
            return AuthorityReadResult.Deny("AUTHORITY_UNPROVEN", _ownershipError.Length == 0
                ? "this process does not hold shared read ownership of the store"
                : _ownershipError);

        var version = InvalidationVersion;
        try
        {
            var read = await Task.Run(() => _store.ReadAuthoritativeState(pluginId), cancellationToken).ConfigureAwait(false);
            if (read.IsInitializedEmpty)
                return AuthorityReadResult.Deny("PLUGIN_NOT_INSTALLED", "the plugin has no committed version");

            if (InvalidationVersion != version)
                return AuthorityReadResult.Deny("AUTHORITY_INVALIDATED", "an invalidation happened while the snapshot was read");

            var candidate = new VerifiedRouteState(
                read.Current,
                version,
                read.HighestFence.Sequence,
                _time.GetUtcNow(),
                Environment.ProcessId);

            TestAfterReadBeforeRegister?.Invoke();

            // Registration is linearized with Release/Rebind/Invalidate on the same lock. The lease
            // identity and stamp must still be the ones observed before the I/O; an expired candidate
            // must never re-enter _latest or be reported Proven.
            lock (_sync)
            {
                if (!Proven || InvalidationVersion != version)
                    return AuthorityReadResult.Deny("AUTHORITY_INVALIDATED", "ownership or invalidation changed before candidate registration");
                _latest[pluginId.Value] = candidate;
            }
            return AuthorityReadResult.Ok(candidate);
        }
        catch (StateException ex)
        {
            return AuthorityReadResult.Deny("AUTHORITY_READ_FAILED", $"{ex.GetType().Name}: {ex.Message}");
        }
        catch (IOException ex)
        {
            return AuthorityReadResult.Deny("AUTHORITY_READ_FAILED", ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return AuthorityReadResult.Deny("AUTHORITY_READ_FAILED", ex.Message);
        }
    }

    /// <summary>Test-only deterministic barrier immediately before candidate registration.</summary>
    internal Action? TestAfterReadBeforeRegister { get; set; }

    /// <summary>
    /// The synchronous commit-boundary test. It performs no I/O and never takes a store lock: it only
    /// compares the candidate against the last verified state and the invalidation stamp.
    /// </summary>
    public bool IsCandidateCurrent(VerifiedRouteState candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (!Proven)
            return false;
        if (InvalidationVersion != candidate.InvalidationVersion)
            return false;

        lock (_sync)
        {
            if (!_latest.TryGetValue(candidate.Snapshot.PluginId, out var latest))
                return false;
            return latest.InvalidationVersion == candidate.InvalidationVersion
                   && string.Equals(latest.Snapshot.SnapshotHash, candidate.Snapshot.SnapshotHash, StringComparison.Ordinal)
                   && latest.Snapshot.Generation == candidate.Snapshot.Generation
                   && latest.Snapshot.Revision == candidate.Snapshot.Revision;
        }
    }
}
