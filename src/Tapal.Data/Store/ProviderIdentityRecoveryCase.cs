using Tapal.Core.Domain;

namespace Tapal.Data.Store;

// A read-only description of unresolved local identity, not proof of a remote outcome.
public sealed record ProviderIdentityRecoveryCase(
    string AccountId,
    string AccountDisplayName,
    string MessageId,
    string Subject,
    RemoteMessageLocation? Source,
    string? PendingOperationId,
    string? PendingDestinationPath,
    string? PendingOperationStatus,
    int OutstandingOperationCount,
    bool HasProcessingOperation);
