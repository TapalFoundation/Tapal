namespace Tapal.Core.Contracts;

// These are actual ownership interfaces, not serializable export facts. Only a
// configured issuer may create their implementations. Exclusion does not prove
// that a complete profile was read or that any imported action may run.
public enum ProfileMutationFamily
{
    MailDatabase, AccountConfiguration, Provider, TaskDatabase, PrivateDocument,
    Blob, RulesNative, NativeSecrets, ApplicationAssets, ProfileCatalog, RootIo
}

public interface IProfileMutationParticipant
{
    bool IsBoundTo(object actualOwner);
    IProfileMutationWriter ReserveWriter();
}

public interface IProfileMutationExecution : IDisposable { }

/// <summary>A finite admitted intent. An inactive intent must be abandoned or activated.</summary>
public interface IProfileMutationWriter : IAsyncDisposable
{
    Task Settlement { get; }
    Exception? FirstFailure { get; }
    IReadOnlyList<Exception> RetirementFailures { get; }
    bool IsPhysicallyActive { get; }
    Task ActivateAsync(CancellationToken cancellationToken);
    bool TryActivate();
    // The synchronous scope permits existing synchronous intent APIs to carry
    // ownership into their real producer. Its Dispose never waits for that producer.
    IProfileMutationExecution EnterExecution();
    Task<T> RunRetainedAsync<T>(Func<Task<T>> actualProducer, CancellationToken cancellationToken);
    void RecordBodyFailure(Exception error);
    void RecordRetirementFailure(Exception error);
    // Strong custody only; this method cannot admit work or issue authority.
    void RetainPhysicalOwner(object actualOwner);
    // Seal this intent's execution entry and join admitted children without
    // releasing its physical protocol. Lower physical owners retire afterwards.
    Task DrainAsync();
    Task AbandonAsync();
    // Synchronous intent APIs may retire only with no running execution/child.
    // Native retirement runs synchronously; it never blocks an async producer.
    void AbandonSynchronous();
}

public interface IProfileMutationPause : IAsyncDisposable
{
    // True only while the actual two physical exclusive leases remain held.
    // This is deliberately not a snapshot-completeness or restore receipt.
    bool IsExclusive { get; }
    Exception? FirstFailure { get; }
}

public interface IProfileMutationDomainLifetime
{
    Task CloseProfileMutationDomainAsync();
}
