using Tapal.Core.Domain;

namespace Tapal.Data.Store;

/// <summary>Neutral persisted policy; provider adapters must map explicitly, not cast their own enum.</summary>
public enum Pop3ScopeTransportSecurity { Auto = 0, None = 1, StartTls = 2, SslTls = 3 }

/// <summary>Exact configured spelling, without secrets or a claim of remote server identity.</summary>
public sealed record Pop3MaildropDescriptor(string Host, int Port, Pop3ScopeTransportSecurity Security,
    MailAuthenticationKind AuthenticationKind, string Principal);

/// <summary>
/// Explicit enrollment only. Reuse this entire request and token after an uncertain
/// result; do not refresh its lifecycle/predecessor expectation or generate a new token.
/// A null predecessor means no scope has ever existed, not merely no active scope.
/// </summary>
public sealed record Pop3ScopeEnrollmentRequest(string AccountId, long ExpectedAccountLifecycleVersion,
    string? ExpectedPredecessorScopeToken, string NewScopeToken, Pop3MaildropDescriptor Descriptor);

public sealed record Pop3ScopeRetirementRequest(string AccountId, string ScopeToken,
    long ExpectedAccountLifecycleVersion);

public enum Pop3ScopeState { Active, Retired }
public enum Pop3ScopeRetirementReason { Explicit, AccountLifecycle }

public sealed record Pop3ScopeRecord(string AccountId, long AccountLifecycleVersion, string ScopeToken,
    string? PredecessorScopeToken, Pop3MaildropDescriptor Descriptor, DateTimeOffset EnrolledAtUtc,
    Pop3ScopeState State, DateTimeOffset? RetiredAtUtc, Pop3ScopeRetirementReason? RetirementReason);

public enum Pop3ScopeAccountState { Missing, Disabled, OtherProvider, Eligible }

/// <summary>A transaction-scoped observation, not a lease or permission to publish content.</summary>
public sealed record Pop3ScopeStateSnapshot(string AccountId, Pop3ScopeAccountState AccountState,
    long? AccountLifecycleVersion, Pop3ScopeRecord? LatestScope);

public enum Pop3ScopeEnrollmentKind
{
    Enrolled, RecordedActive, RecordedRetired, RequestMismatch,
    AccountUnavailable, LifecycleChanged, PredecessorChanged, ActiveScopePresent
}

public sealed record Pop3ScopeEnrollmentResult(Pop3ScopeEnrollmentKind Kind, Pop3ScopeRecord? Scope,
    Pop3ScopeStateSnapshot Current);

public enum Pop3ScopeRetirementKind { Retired, AlreadyRetired, Unknown, RequestMismatch, StateConflict }
public sealed record Pop3ScopeRetirementResult(Pop3ScopeRetirementKind Kind, Pop3ScopeRecord? Scope);

/// <summary>
/// Unselected explicit enrollment/irreversible retirement prerequisite. No account
/// configuration, UIDL reservation, network work, message write or deletion is exposed.
/// Recorded outcomes describe the original token, including after later retirement;
/// they never renew authority. Exceptions during commit leave the outcome unconfirmed.
/// </summary>
public interface IPop3MaildropScopeStore
{
    Task<Pop3ScopeStateSnapshot> ReadPop3ScopeStateAsync(string accountId, CancellationToken ct);
    Task<Pop3ScopeRecord?> ReadPop3ScopeAsync(string accountId, string scopeToken, CancellationToken ct);
    Task<Pop3ScopeEnrollmentResult> EnrollPop3ScopeAsync(Pop3ScopeEnrollmentRequest request, CancellationToken ct);
    Task<Pop3ScopeRetirementResult> RetirePop3ScopeAsync(Pop3ScopeRetirementRequest request, CancellationToken ct);
}
