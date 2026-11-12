using HIS.Portal.Runtime.Sessions;

namespace HIS.Portal.Runtime.Security;

/// <summary>
/// Stable S4 reason codes. They are diagnostics/audit values, not a frozen wire format, but tests
/// and the host UI depend on their exact spelling.
/// </summary>
public static class S4ReasonCodes
{
    // Publisher trust (layer 1).
    public const string PublisherUntrusted = "PUBLISHER_UNTRUSTED";
    public const string TrustEvidenceMissing = "TRUST_EVIDENCE_MISSING";
    public const string TrustEvidenceStale = "TRUST_EVIDENCE_STALE";
    public const string RevocationEvidenceMissing = "REVOCATION_EVIDENCE_MISSING";

    // Installation approval (layer 2).
    public const string PolicyMissing = "POLICY_MISSING";
    public const string PolicyExpired = "POLICY_EXPIRED";
    public const string PolicySequenceRegression = "POLICY_SEQUENCE_REGRESSION";
    public const string PolicyInvalid = "POLICY_INVALID";
    public const string InstallationNotApproved = "INSTALLATION_NOT_APPROVED";
    public const string VersionNotApproved = "VERSION_NOT_APPROVED";
    public const string DowngradeNotApproved = "DOWNGRADE_NOT_APPROVED";

    // Platform capability (layer 3).
    public const string CapabilityNotRequested = "CAPABILITY_NOT_REQUESTED";
    public const string CapabilityNotGranted = "CAPABILITY_NOT_GRANTED";
    public const string CapabilityRequestInvalid = "CAPABILITY_REQUEST_INVALID";
    public const string ConstraintWidening = "CONSTRAINT_WIDENING";
    public const string ExternalOpenNotDeclared = "EXTERNAL_OPEN_NOT_DECLARED";
    public const string ExternalOpenNotGranted = "EXTERNAL_OPEN_NOT_GRANTED";
    public const string ExternalSourceMissing = "EXTERNAL_SOURCE_MISSING";

    // User business permission (layer 4).
    public const string RouteRequirementMissing = "ROUTE_REQUIREMENT_MISSING";
    public const string PermissionDenied = "PERMISSION_DENIED";
    public const string JobTitleDenied = "JOB_TITLE_DENIED";
    public const string ResourceScopeDenied = "RESOURCE_SCOPE_DENIED";

    // Session.
    public const string SessionUnavailable = SessionReasonCodes.NotConnected;
    public const string SessionLocked = SessionReasonCodes.Locked;
    public const string SessionExpired = SessionReasonCodes.Expired;
    public const string SessionFrozen = SessionReasonCodes.Frozen;
    public const string AuthorizationStale = SessionReasonCodes.StaleBinding;
    public const string PolicyChanged = "POLICY_CHANGED";

    // Audit and approvals.
    public const string AuditUnavailable = "AUDIT_UNAVAILABLE";
    public const string AuditTimeout = "AUDIT_TIMEOUT";
    public const string AuditWriteFailed = "AUDIT_WRITE_FAILED";
    public const string ApprovalRequired = "APPROVAL_REQUIRED";
    public const string ApprovalNotFound = "APPROVAL_NOT_FOUND";
    public const string ApprovalExpired = "APPROVAL_EXPIRED";
    public const string ApprovalNotApproved = "APPROVAL_NOT_APPROVED";
    public const string ApprovalAlreadyConsumed = "APPROVAL_ALREADY_CONSUMED";
    public const string ApprovalBindingMismatch = "APPROVAL_BINDING_MISMATCH";
    public const string ApprovalTtlInvalid = "APPROVAL_TTL_INVALID";

    // Capability proxy binding.
    public const string StaleCapabilityHandle = "STALE_CAPABILITY_HANDLE";
    public const string GateClosed = "GATE_CLOSED";
    public const string CapabilityHandleDisposed = "CAPABILITY_HANDLE_DISPOSED";

    // Routing/admission.
    public const string RouteNotAllowed = "ROUTE_NOT_ALLOWED";
}

public static class S4AuditDecisions
{
    public const string Allow = "Allow";
    public const string Deny = "Deny";
}

public static class S4AuditActorTypes
{
    public const string User = "User";
    public const string Admin = "Admin";
    public const string System = "System";
}

/// <summary>The four independent permission layers; a denial names exactly one layer.</summary>
public enum SecurityLayer
{
    PublisherTrust,
    InstallationApproval,
    PlatformCapability,
    UserPermission,
    Session,
    Audit,
}
