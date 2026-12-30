namespace Tapal.Core.Contracts;

public enum PreferenceOriginalRestorePolicy { Unavailable, CurrentAppearanceFreshTargetPrerequisite }
public enum SupportedRestoreAppearancePublicationState { NotAttempted, Unknown, Published }
[Flags]
public enum SupportedRestoreAppearancePhysicalUncertainty
{ None = 0, LockConstructorEffectUnconfirmed = 1, TemporaryPathEffectUnconfirmed = 2 }
// Closed observation only. It cannot issue ownership, clear a hold or confirm
// retirement. The original target retains this before all effect factories.
public sealed class SupportedRestoreAppearanceUncertaintyObservation
{
    public SupportedRestoreFileEffectObservation OriginalFileEffect { get; } =
        new(new IOException("The original appearance filesystem effects remain unconfirmed."));
    public Exception Refusal => OriginalFileEffect.Refusal;
    public SupportedRestoreAppearancePhysicalUncertainty Actual =>
        (SupportedRestoreAppearancePhysicalUncertainty)OriginalFileEffect.Actual;
    public void RetainUnconfirmedOriginalEffect(SupportedRestoreAppearancePhysicalUncertainty actual) =>
        OriginalFileEffect.RetainUnconfirmedOriginalEffect((SupportedRestoreFileEffectUncertainty)actual);
}
public sealed record SupportedRestoreAppearanceValues(int SchemaVersion, string ThemeMode,
    string Density, bool? ReducedMotionOverride, bool HighContrastEnabled, string? UiLanguageTag);
public sealed record SupportedRestoreAppearanceCarrier(int ManifestOrdinal, ushort SourceId,
    int FactOrdinal, string ItemId, string PlaintextSha256, long SourcePeakBytes, long ReceiverBytes);
public sealed record SupportedRestoreAppearancePublicationObservation(SupportedRestoreAppearanceCarrier Carrier,
    SupportedRestoreAppearancePublicationState State, SupportedRestoreAppearanceValues Intended)
{
    public bool WholeRestorePrepared => false;
    public bool TargetSelected => false;
    public bool HasRestartableDurableOutcome => false;
}
public interface ISupportedRestoreAppearanceTarget : IAsyncDisposable
{
    SupportedRestoreAppearancePublicationObservation? ActualPublication { get; }
    SupportedRestoreAppearanceValues? ExactVerifiedValues { get; }
    Task? ActualPhysicalSettlement { get; }
    SupportedRestoreAppearanceUncertaintyObservation PhysicalUncertainty { get; }
    Task ImportOnceAsync(SupportedRestoreAppearanceCarrier carrier,
        Func<Func<SupportedRestoreAppearanceValues, CancellationToken, Task>, CancellationToken, Task> consumeOriginal,
        CancellationToken cancellationToken);
}
