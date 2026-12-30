using Microsoft.Extensions.DependencyInjection;
using Tapal.Platform;

namespace Tapal.App.Composition;

public sealed record ExplicitProfileStartupChoice(string ProfileId, string DisplayName)
{ public override string ToString() => DisplayName; }
public sealed record ExplicitProfileStartupChoices(IReadOnlyList<ExplicitProfileStartupChoice> Choices, string Detail, string? FailureType);
public enum ExplicitProfileStartupDisposition { Held = 0, PreparedRouting = 1, Unsupported = 2 }

/// <summary>
/// Completed private-routing data only. Session identity, retained actual
/// producer and provider handoff are mandatory; constructing these fields
/// grants no creator/native/SQL/Rules authority or right to open a provider.
/// </summary>
public sealed record ExplicitProfileStartupPreparation(
    ExplicitProfileStartupDisposition Disposition, string? ProfileId, string Detail, string? FailureType);

/// <summary>
/// Trusted platform composition creates one actual startup session before Main
/// or services. It owns the exact platform until one provider handoff, registers
/// every actual preparation/list promise before launch, refuses new admission
/// after close and joins actual producers before releasing platform ownership.
/// The concrete startup session admits at most sixteen unsettled actual flights
/// and serializes producers without promising request order. Full while open
/// throws InvalidOperationException before any new work or selection mutation.
/// Pre-canceled input refuses before admission; cancellation after acceptance
/// cannot detach the actual runner, its awaited children or cleanup.
/// A producer must not await its encompassing session close. Missing/foreign/
/// restored input is held; fresh creation is an explicit distinct operation.
/// </summary>
public interface IExplicitProfileStartupSession : IAsyncDisposable
{
    IPlatformServices PhysicalPlatformOwner { get; }
    bool IsOpen { get; }
    bool CanCreateNew { get; }
    string CreationAvailabilityDetail { get; }
    // Optional actual host-prepared routing data. CreateProvider still requires
    // the exact object retained by this session; this property grants no authority.
    ExplicitProfileStartupPreparation? InitialPreparation => null;
    Task<ExplicitProfileStartupChoices> ListExistingAsync(CancellationToken cancellationToken);
    Task<ExplicitProfileStartupPreparation> CreateDistinctAsync(CancellationToken cancellationToken);
    Task<ExplicitProfileStartupPreparation> SelectExistingAsync(string explicitProfileId, CancellationToken cancellationToken);

    /// <summary>
    /// UI-thread one-time handoff after no preparation remains active. Materialize
    /// the exact provider-owned platform before storing transfer; dispose/join a
    /// failed provider through the same actual platform release owner. The
    /// selected branch recognizes its exact retained latest preparation object,
    /// not a nominal data object. No live Main/provider is replaced.
    /// </summary>
    Task<ServiceProvider> CreateProviderAsync(ExplicitProfileStartupPreparation? exactPreparedSelection,
        CancellationToken cancellationToken);
    void PreventNewAdmissions();

    /// <summary>
    /// While open, join the actual flights captured at this call without closing
    /// admission or including later flights. After permanent close, join every
    /// admitted actual runner through terminal settlement before physical release.
    /// Preserve captured acceptance-order first errors, then the retained session
    /// first error. A current live producer cannot join its encompassing session.
    /// Settlement of faulted/canceled work is not a successful provider handoff.
    /// </summary>
    Task JoinAdmittedAsync();
}
