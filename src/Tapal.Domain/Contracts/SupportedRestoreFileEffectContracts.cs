namespace Tapal.Core.Contracts;

// Closed observation data only; original trusted creators retain its genuine
// owner. No constructed observation supplies admission or retirement rights.
public enum SupportedRestoreFileEffectFamily { Appearance = 1, TaskOutcome = 2, MailAssetOutcome = 3 }
[Flags]
public enum SupportedRestoreFileEffectUncertainty
{ None = 0, ConstructorEffectUnconfirmed = 1, TemporaryPathEffectUnconfirmed = 2 }
public sealed class SupportedRestoreFileEffectObservation
{
    private int flags;
    public SupportedRestoreFileEffectObservation(Exception refusal)
    { ArgumentNullException.ThrowIfNull(refusal); Refusal = refusal; }
    public Exception Refusal { get; }
    public SupportedRestoreFileEffectUncertainty Actual =>
        (SupportedRestoreFileEffectUncertainty)Volatile.Read(ref flags);
    public void RetainUnconfirmedOriginalEffect(SupportedRestoreFileEffectUncertainty actual) =>
        Interlocked.Or(ref flags, (int)actual);
}
