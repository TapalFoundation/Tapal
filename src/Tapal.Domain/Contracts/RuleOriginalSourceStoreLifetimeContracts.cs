namespace Tapal.Core.Contracts;

/// <summary>
/// Explicit selected-store lifetime barrier, separately awaited before its
/// configured provider/native dependencies may retire. It seals source and
/// selected-initialization admission, joins actual admitted producers/takes and
/// result consumers, and retires their owned buffers. Repeated calls join the
/// same actual close and first failure. No cancellation detaches admitted work.
/// This is not IDisposable, a synchronous bridge, or general DI ownership.
/// Never call from an enclosing retained source-result consumer.
/// </summary>
public interface IRuleOriginalSourceStoreLifetime
{
    Task CloseSourceStoreLifetimeAsync();
}
