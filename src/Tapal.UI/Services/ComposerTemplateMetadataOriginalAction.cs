using Innvt.Framework.Core.Recovery;
using Tapal.App.ViewModels;

namespace Tapal.App.Services;

// Live App custody only. No Task/writer/service identity is serialized.
internal sealed class ComposerTemplateMetadataOriginalAction
{
    internal ComposerTemplateMetadataOriginalAction(long ordinal, long? parentOrdinal,
        ComposerTemplateMetadataActionKind kind, ComposerTemplateMetadataRaw raw,
        string? requestedId, string? requestedName, ComposerTemplateMetadataContentOrigin? content)
    {
        HistoricalOrdinal = ordinal; ParentActionOrdinal = parentOrdinal; Kind = kind; EntryRaw = raw;
        RequestedId = requestedId; RequestedName = requestedName; OriginalContent = content;
    }

    internal readonly long HistoricalOrdinal;
    internal readonly long? ParentActionOrdinal;
    internal readonly ComposerTemplateMetadataActionKind Kind;
    internal readonly ComposerTemplateMetadataRaw EntryRaw;
    internal readonly string? RequestedId, RequestedName;
    internal readonly ComposerTemplateMetadataContentOrigin? OriginalContent;
    internal long SelectionIntent, NameIntent, SelectionAssignment, NameAssignment, OriginalContext;
    internal object? OriginalPresentationActor;
    internal bool ProjectName;
    internal bool BodyEntered, RefusedBeforeProducer;
    internal ComposerPublicationStamp? ActualComposerStamp;
    internal ComposerTemplateViewModel? ActualSelectedSource;
    internal string? ActualSubmittedSubject, ActualSubmittedBody;
    internal FormRecoverySession<ComposerTemplateMetadataUnfinishedInput>? OriginalSession;
    internal FormRecoverySession<ComposerTemplateMetadataUnfinishedInput>.OriginalAction? OriginalSubmission;
    internal Task? ActualFullTask, ActualLowerTask, ActualCoreTask, ActualHostBodyTask, ActualProductActionTask, ActualUiInvocationTask, ActualFinalUiTask, ActualCompletionObserver;
    internal readonly ProfileDocumentMutationOwnership.MutationSettlement OriginalSettlement = new();
    internal ComposerTemplate? ActualReturnedTemplate;
    internal IReadOnlyList<ComposerTemplate>? ActualReturnedCatalog;
    internal ComposerTemplateMetadataReadbackKind Readback;
    internal bool OriginalLowerEntered, OriginalDomainReturnObserved, OriginalLowerReturned, FullReturnObserved;
    internal Exception? OriginalCoreFailure, OriginalLowerFailure, FullFailure, CallbackFailure, BookkeepingFailure;
    internal readonly List<Exception> OriginalFailures = new();
    internal Exception? FirstUnarchivedFailure;

    internal void RetainFailure(Exception error)
    {
        FirstUnarchivedFailure ??= error;
        try
        {
            if (!OriginalFailures.Any(value => ReferenceEquals(value, error))) OriginalFailures.Add(error);
            if (ReferenceEquals(FirstUnarchivedFailure, error)) FirstUnarchivedFailure = null;
        }
        catch (Exception reporting) { BookkeepingFailure ??= reporting; throw; }
    }

    internal bool HasUnsettledEffectOwner =>
        ActualFullTask is { IsCompleted: false } || ActualLowerTask is { IsCompleted: false } ||
        ActualCoreTask is { IsCompleted: false } || ActualProductActionTask is { IsCompleted: false } ||
        ActualHostBodyTask is { IsCompleted: false } || ActualUiInvocationTask is { IsCompleted: false } ||
        ActualFinalUiTask is { IsCompleted: false } ||
        OriginalSettlement.ActualWriter is not null && !OriginalSettlement.ManagedWriterRetirementConfirmed;

    // Close must also retain the original notification observer. That observer
    // can refresh effects after FullTask is settled without vetoing itself.
    internal bool HasUnsettledOriginalOwner => HasUnsettledEffectOwner || ActualCompletionObserver is { IsCompleted: false };

    internal ComposerTemplateMetadataActionObservation Describe() => new(
        HistoricalOrdinal, ParentActionOrdinal, Kind, EntryRaw, RequestedId, RequestedName, OriginalContent,
        BodyEntered, RefusedBeforeProducer,
        OriginalLowerEntered, OriginalDomainReturnObserved, OriginalLowerReturned,
        ActualReturnedTemplate is { } returned ? ComposerTemplateMetadataUnfinishedWorkContract.Describe(returned) : null,
        ActualReturnedCatalog is { } catalog ? ComposerTemplateMetadataUnfinishedWorkContract.CaptureReturnedCatalog(catalog) :
            new(ComposerTemplateMetadataCatalogKind.Unobserved, Array.Empty<ComposerTemplateMetadataRow>()),
        Readback, OriginalSettlement.ActualWriter is not null || OriginalDomainReturnObserved,
        OriginalSettlement.ActualWriter is not null && OriginalSettlement.ManagedWriterRetirementConfirmed,
        FullReturnObserved, OriginalCoreFailure is not null || OriginalLowerFailure is not null || FullFailure is not null ||
            CallbackFailure is not null || BookkeepingFailure is not null || FirstUnarchivedFailure is not null);
}

internal sealed class ComposerTemplateMetadataOriginalRawIngress(ComposerTemplateMetadataRawIngress original)
{
    internal bool OriginalIngressActive = true;
    internal ComposerTemplateMetadataRawIngress Current = original;
    internal Exception? OriginalCallbackFailure;
}
