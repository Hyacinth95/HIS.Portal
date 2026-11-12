using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Capabilities;

namespace HIS.Portal.Runtime.Security;

public enum ApprovalRecordState
{
    Pending,
    Approved,
    Denied,
    Consumed,
    Expired,
    Cancelled,
}

/// <summary>
/// One approval, bound to the requesting subject, operation, resource and policy version. The
/// binding is what makes a replayed or tampered approval useless: consumption checks all four and
/// the state machine allows exactly one successful consume.
/// </summary>
public sealed record ApprovalRecord(
    string ApprovalId,
    string SubjectDigest,
    string Operation,
    string Resource,
    string PolicyVersion,
    string Reason,
    IReadOnlyList<string> RequestedJobTitles,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    ApprovalRecordState State,
    string? ApproverUserId,
    string? AuditId);

public sealed record ApprovalConsumeResult(
    bool Allowed,
    string ReasonCode,
    ApprovalRecordState State,
    string? AuditId);

/// <summary>
/// Host-side approval service. Requesting and consuming an approval are mandatory-audit actions: the
/// audit record is confirmed before the state change, and an audit failure leaves the approval
/// untouched (no side effect) and denies the operation.
/// </summary>
public sealed class ApprovalService : IApprovalService
{
    private readonly object _sync = new();
    private readonly Dictionary<string, ApprovalRecord> _approvals = new(StringComparer.Ordinal);
    private readonly IAuditSink _audit;
    private readonly RuntimeSessionManager _sessions;
    private readonly TimeProvider _time;
    private readonly TimeSpan _auditTimeout;
    private readonly TimeSpan _maxTtl;

    public ApprovalService(
        IAuditSink audit,
        RuntimeSessionManager sessions,
        TimeProvider? time = null,
        TimeSpan? auditTimeout = null,
        TimeSpan? maxTtl = null)
    {
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _time = time ?? TimeProvider.System;
        _auditTimeout = auditTimeout ?? TimeSpan.FromSeconds(2);
        _maxTtl = maxTtl ?? TimeSpan.FromMinutes(5);
    }

    /// <summary>
    /// Creates a pending approval bound to the current subject/operation/resource/policy version.
    /// The request's TTL is a request only; it is clamped to the host maximum.
    /// </summary>
    public async ValueTask<ApprovalResult> RequestAsync(
        ApprovalRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var session = _sessions.Evaluate();
        if (!session.IsAuthenticated || session.Principal is null)
            return new ApprovalResult(ApprovalState.Denied, null, null, null);

        var operation = request.Scope;
        var resource = request.Reason;
        var ttl = request.TimeToLive <= TimeSpan.Zero ? _maxTtl : request.TimeToLive;
        if (ttl > _maxTtl)
            ttl = _maxTtl;

        var now = _time.GetUtcNow();
        var record = new ApprovalRecord(
            "approval-" + Guid.NewGuid().ToString("N"),
            session.Principal.SubjectDigest,
            operation,
            resource,
            session.Principal.PolicyVersion,
            request.Reason,
            request.RequiredJobTitles,
            now,
            now + ttl,
            ApprovalRecordState.Pending,
            null,
            null);

        var auditId = await WriteMandatoryAsync(record, S4AuditDecisions.Allow, S4ReasonCodes.ApprovalRequired, cancellationToken)
            .ConfigureAwait(false);
        if (auditId is null)
            return new ApprovalResult(ApprovalState.Denied, null, null, null);

        record = record with { AuditId = auditId };
        lock (_sync)
            _approvals[record.ApprovalId] = record;

        return new ApprovalResult(ApprovalState.Approved, null, auditId, record.ExpiresAt);
    }

    /// <summary>Host UI decision. Only a host-held approver identity may resolve a pending approval.</summary>
    public async ValueTask<bool> ResolveAsync(
        string approvalId,
        bool approved,
        string approverUserId,
        CancellationToken cancellationToken = default)
    {
        ApprovalRecord record;
        lock (_sync)
        {
            if (!_approvals.TryGetValue(approvalId, out record!))
                return false;
            if (record.State != ApprovalRecordState.Pending)
                return false;
            if (_time.GetUtcNow() >= record.ExpiresAt)
            {
                _approvals[approvalId] = record with { State = ApprovalRecordState.Expired };
                return false;
            }
        }

        var next = record with
        {
            State = approved ? ApprovalRecordState.Approved : ApprovalRecordState.Denied,
            ApproverUserId = approverUserId,
        };
        var auditId = await WriteMandatoryAsync(next, S4AuditDecisions.Allow, approved ? "ApprovalGranted" : "ApprovalDenied", cancellationToken)
            .ConfigureAwait(false);
        if (auditId is null)
            return false;

        lock (_sync)
        {
            if (!_approvals.TryGetValue(approvalId, out var current) || current.State != ApprovalRecordState.Pending)
                return false;
            _approvals[approvalId] = next with { AuditId = auditId };
        }

        return true;
    }

    public bool Withdraw(string approvalId)
    {
        lock (_sync)
        {
            if (!_approvals.TryGetValue(approvalId, out var record) || record.State is not (ApprovalRecordState.Pending or ApprovalRecordState.Approved))
                return false;
            _approvals[approvalId] = record with { State = ApprovalRecordState.Cancelled };
            return true;
        }
    }

    public ApprovalRecordState? GetState(string approvalId)
    {
        lock (_sync)
            return _approvals.TryGetValue(approvalId, out var record) ? record.State : null;
    }

    public ApprovalRecord? Get(string approvalId)
    {
        lock (_sync)
            return _approvals.TryGetValue(approvalId, out var record) ? record : null;
    }

    /// <summary>Diagnostics/test view of every approval in id order.</summary>
    public IReadOnlyList<ApprovalRecord> Records
    {
        get
        {
            lock (_sync)
                return _approvals.Values.OrderBy(record => record.CreatedAt).ThenBy(record => record.ApprovalId, StringComparer.Ordinal).ToArray();
        }
    }

    /// <summary>
    /// Single-use consumption. The caller must supply the same subject/operation/resource/policy
    /// version that was bound at request time. Expired, withdrawn, tampered and replayed approvals
    /// are denied; a failed audit reverts the claim so the caller can retry.
    /// </summary>
    public async ValueTask<ApprovalConsumeResult> ConsumeAsync(
        string approvalId,
        SessionPrincipal subject,
        string operation,
        string resource,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ApprovalRecord record;
        lock (_sync)
        {
            if (!_approvals.TryGetValue(approvalId, out record!))
                return new ApprovalConsumeResult(false, S4ReasonCodes.ApprovalNotFound, ApprovalRecordState.Expired, null);

            if (record.State == ApprovalRecordState.Consumed)
                return new ApprovalConsumeResult(false, S4ReasonCodes.ApprovalAlreadyConsumed, record.State, null);

            if (record.State == ApprovalRecordState.Expired || _time.GetUtcNow() >= record.ExpiresAt)
            {
                _approvals[approvalId] = record with { State = ApprovalRecordState.Expired };
                return new ApprovalConsumeResult(false, S4ReasonCodes.ApprovalExpired, ApprovalRecordState.Expired, null);
            }

            if (record.State is ApprovalRecordState.Cancelled)
                return new ApprovalConsumeResult(false, S4ReasonCodes.ApprovalNotApproved, record.State, null);

            if (record.State is not ApprovalRecordState.Approved)
                return new ApprovalConsumeResult(false, S4ReasonCodes.ApprovalNotApproved, record.State, null);

            if (!string.Equals(record.SubjectDigest, subject.SubjectDigest, StringComparison.Ordinal)
                || !string.Equals(record.Operation, operation, StringComparison.Ordinal)
                || !string.Equals(record.Resource, resource, StringComparison.Ordinal)
                || !string.Equals(record.PolicyVersion, subject.PolicyVersion, StringComparison.Ordinal))
            {
                return new ApprovalConsumeResult(false, S4ReasonCodes.ApprovalBindingMismatch, record.State, null);
            }

            // Claim the single consume; a concurrent consumer sees Consumed and is rejected.
            _approvals[approvalId] = record with { State = ApprovalRecordState.Consumed };
        }

        var auditId = await WriteMandatoryAsync(
            record with { State = ApprovalRecordState.Consumed },
            S4AuditDecisions.Allow,
            "ApprovalConsumed",
            cancellationToken).ConfigureAwait(false);

        if (auditId is null)
        {
            lock (_sync)
            {
                // Revert only if nobody else finalized it; this restore makes the retry safe.
                if (_approvals.TryGetValue(approvalId, out var current) && current.State == ApprovalRecordState.Consumed)
                    _approvals[approvalId] = record;
            }

            return new ApprovalConsumeResult(false, S4ReasonCodes.AuditUnavailable, ApprovalRecordState.Approved, null);
        }

        return new ApprovalConsumeResult(true, string.Empty, ApprovalRecordState.Consumed, auditId);
    }

    private async ValueTask<string?> WriteMandatoryAsync(
        ApprovalRecord record,
        string decision,
        string reasonCode,
        CancellationToken cancellationToken)
    {
        var session = _sessions.Current;
        var audit = new AuditRecord
        {
            AuditId = "audit-" + Guid.NewGuid().ToString("N"),
            TimestampUtc = _time.GetUtcNow(),
            CorrelationId = record.ApprovalId,
            SessionIdHash = SessionDigest.Of(session.SessionId),
            UserIdHash = record.SubjectDigest,
            PluginId = "host",
            Capability = "approval.request",
            Resource = AuditHash.OpaqueResource(record.Operation),
            Decision = decision,
            ReasonCode = reasonCode,
            ActorType = record.ApproverUserId is null ? S4AuditActorTypes.User : S4AuditActorTypes.Admin,
            ApproverUserId = AuditHash.SafeField(record.ApproverUserId, "approver"),
            PolicyId = record.PolicyVersion,
        };

        using var timeout = new CancellationTokenSource(_auditTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            var result = await _audit.AppendAsync(audit, linked.Token).ConfigureAwait(false);
            return result.Written ? audit.AuditId : null;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
