using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Core.Recovery;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

// Retain exact requested metadata before equality checks or callbacks.
public sealed partial class MainWindowViewModel
{
    private FormRecoverySession<ComposerTemplateMetadataUnfinishedInput>? composerTemplateMetadataRecovery;
    private readonly Dictionary<ComposerTemplateMetadataRawField, ComposerTemplateMetadataOriginalRawIngress> composerTemplateMetadataRawRequests = new();
    private IReadOnlyList<ComposerTemplateMetadataRawIngress> composerTemplateMetadataHistoricalRawIngress = Array.Empty<ComposerTemplateMetadataRawIngress>();
    private IReadOnlyList<ComposerTemplateMetadataRawIngress> composerTemplateMetadataHistoricalRetainedRawIngress = Array.Empty<ComposerTemplateMetadataRawIngress>();
    private readonly List<ComposerTemplateMetadataOriginalAction> composerTemplateMetadataOriginalActions = new();
    private IReadOnlyList<ComposerTemplateMetadataActionObservation> composerTemplateMetadataHistoricalActions = Array.Empty<ComposerTemplateMetadataActionObservation>();
    private int composerTemplateMetadataIncludedLiveActionsStart;
    private bool composerTemplateMetadataImportedBookkeepingHeld;
    private readonly List<object> composerTemplateMetadataOriginalFacts = new();
    private object? composerTemplateMetadataFirstUnarchivedFact;
    private Exception? composerTemplateMetadataBookkeepingFailure;
    private long composerTemplateMetadataContext, composerTemplateMetadataIngressOrdinal, composerTemplateMetadataActionOrdinal;
    private int composerTemplateMetadataRawIngressDepth;
    private bool composerTemplateMetadataRecoveryClosed, composerTemplateMetadataRecoveryBusy, composerTemplateMetadataRawDirty;
    private ComposerTemplateMetadataSelection? composerTemplateMetadataResumedSelection;
    private ComposerTemplateMetadataRaw? composerTemplateMetadataOriginalRaw;
    private ComposerTemplateViewModel? composerTemplateMetadataOriginalSelectedSource;
    private ComposerTemplateMetadataCatalog composerTemplateMetadataOriginalCatalog = new(ComposerTemplateMetadataCatalogKind.Unobserved, Array.Empty<ComposerTemplateMetadataRow>());
    private ComposerTemplateMetadataCatalog composerTemplateMetadataLatestCatalog = new(ComposerTemplateMetadataCatalogKind.Unobserved, Array.Empty<ComposerTemplateMetadataRow>());

    private void RetainComposerTemplateMetadataFact(object original)
    {
        composerTemplateMetadataFirstUnarchivedFact ??= original;
        try
        {
            composerTemplateMetadataOriginalFacts.Add(original);
            if (ReferenceEquals(composerTemplateMetadataFirstUnarchivedFact, original)) composerTemplateMetadataFirstUnarchivedFact = null;
        }
        catch (Exception error) { composerTemplateMetadataBookkeepingFailure ??= error; throw; }
    }

    private ComposerTemplateMetadataSelection DescribeOriginalTemplateMetadataSelection(ComposerTemplateViewModel? row) =>
        row is null ? new(ComposerTemplateMetadataSourceKind.None, null) :
        new(IsCurrentComposerTemplateRow(row) ? ComposerTemplateMetadataSourceKind.TrustedCurrent : ComposerTemplateMetadataSourceKind.DetachedForReview,
            new(row.Id, row.Name, row.UpdatedAtUtc, row.IsBuiltIn));

    private ComposerTemplateMetadataRaw CaptureComposerTemplateMetadataRaw() =>
        new(composerTemplateName, composerTemplateMetadataResumedSelection ?? DescribeOriginalTemplateMetadataSelection(selectedComposerTemplate));

    private IEnumerable<ComposerTemplateMetadataRawIngress> ComposerTemplateMetadataRawIngressDescriptions() =>
        composerTemplateMetadataHistoricalRawIngress.Where(item => !composerTemplateMetadataRawRequests.ContainsKey(item.Field))
            .Concat(composerTemplateMetadataRawRequests.Values.Select(item => item.Current)).OrderBy(item => item.HistoricalOrdinal);

    private IEnumerable<ComposerTemplateMetadataOriginalRawIngress> UnsettledSupersededComposerTemplateMetadataRawOwners() =>
        composerTemplateMetadataOriginalFacts.OfType<ComposerTemplateMetadataOriginalRawIngress>().Where(original =>
            (!composerTemplateMetadataRawRequests.TryGetValue(original.Current.Field, out var latest) || !ReferenceEquals(latest, original)) &&
            (original.OriginalIngressActive || original.OriginalCallbackFailure is not null || !original.Current.ReturnObserved || original.Current.FailedUnknown));

    private IEnumerable<ComposerTemplateMetadataRawIngress> RetainedComposerTemplateMetadataRawIngressDescriptions() =>
        composerTemplateMetadataHistoricalRetainedRawIngress.Concat(UnsettledSupersededComposerTemplateMetadataRawOwners().Select(original =>
            original.Current with { ReturnObserved = false, FailedUnknown = original.Current.FailedUnknown || original.OriginalCallbackFailure is not null }))
            .OrderBy(original => original.HistoricalOrdinal);

    private ComposerTemplateMetadataUnfinishedInput CaptureComposerTemplateMetadataUnfinishedInput() => new(
        1, CaptureComposerTemplateMetadataRaw(), composerTemplateMetadataOriginalRaw ?? CaptureComposerTemplateMetadataRaw(),
        composerTemplateNameIntentRevision, composerTemplateSelectionIntentRevision,
        composerTemplateNameAssignmentRevision, composerTemplateSelectionAssignmentRevision,
        composerTemplateMetadataImportedBookkeepingHeld || composerTemplateMetadataBookkeepingFailure is not null || composerTemplateMetadataFirstUnarchivedFact is not null ||
            composerTemplateMetadataHistoricalRetainedRawIngress.Count != 0 || UnsettledSupersededComposerTemplateMetadataRawOwners().Any() ||
            composerTemplateMetadataOriginalFacts.OfType<ComposerTemplateMetadataOriginalRawIngress>()
                .Any(original => original.OriginalCallbackFailure is not null || original.Current.FailedUnknown),
        Array.AsReadOnly(ComposerTemplateMetadataRawIngressDescriptions().ToArray()),
        Array.AsReadOnly(RetainedComposerTemplateMetadataRawIngressDescriptions().ToArray()),
        composerTemplateMetadataOriginalCatalog, composerTemplateMetadataLatestCatalog,
        Array.AsReadOnly(composerTemplateMetadataHistoricalActions.Concat(composerTemplateMetadataOriginalActions
            .Skip(composerTemplateMetadataIncludedLiveActionsStart).Select(action => action.Describe())).ToArray()));

    private void AcceptComposerTemplateMetadataInput()
    {
        var copied = ComposerTemplateMetadataUnfinishedWorkContract.CaptureInput(CaptureComposerTemplateMetadataUnfinishedInput());
        if (composerTemplateMetadataRecovery is null)
            composerTemplateMetadataRecovery = new(this, copied, composerTemplateMetadataUnfinishedWorkService?.Store);
        else composerTemplateMetadataRecovery.AcceptInput(copied);
    }

    private bool HasUnstoredComposerTemplateMetadataRequest
    {
        get
        {
            var backing = CaptureComposerTemplateMetadataRaw();
            return composerTemplateMetadataRawRequests.Values.Any(value => value.Current.Field switch
            {
                ComposerTemplateMetadataRawField.Name => value.Current.Requested.Name != backing.Name,
                ComposerTemplateMetadataRawField.Selection => value.Current.Requested.Selection.Row != backing.Selection.Row,
                _ => true
            });
        }
    }

    private bool CanEnterComposerTemplateMetadataAction => IsComposerTemplateMetadataActor &&
        !composerTemplateMetadataRecoveryClosed && !composerTemplateMetadataRecoveryBusy &&
        composerTemplateMetadataFullRecoveryTask is not { IsCompleted: false } &&
        composerTemplateMetadataRawIngressDepth == 0 && composerTemplateMetadataBookkeepingFailure is null &&
        !HasUnstoredComposerTemplateMetadataRequest &&
        composerTemplateMetadataOriginalActions.All(action => !action.HasUnsettledEffectOwner);

    private bool CanUseComposerTemplateMetadataCommands => CanEnterComposerTemplateMetadataAction &&
        composerTemplateMetadataResumedSelection?.Row is null;

    private bool NotifyComposerTemplateMetadataCommands(Func<bool>? continuation = null)
    {
        var context = composerTemplateMetadataContext;
        bool Current() => continuation?.Invoke() != false && IsComposerTemplateMetadataActor &&
            !composerTemplateMetadataRecoveryClosed && context == composerTemplateMetadataContext;
        foreach (IRelayCommand command in new IRelayCommand[]
            { SaveComposerTemplateCommand, InsertComposerTemplateCommand, DeleteComposerTemplateCommand }
            .Concat(composerTemplateChoices.Select(choice => choice.SelectCommand).OfType<IRelayCommand>())
            .Distinct<IRelayCommand>(ReferenceEqualityComparer.Instance))
        {
            if (!Current()) return false;
            command.NotifyCanExecuteChanged();
        }
        return Current();
    }

    private bool TrySetTrackedComposerTemplateMetadataName(string value, long intent, bool acceptRaw,
        Func<bool>? continuation = null)
    {
        bool Owns() => IsComposerTemplateMetadataActor && !composerTemplateMetadataRecoveryClosed &&
            intent == Volatile.Read(ref composerTemplateNameIntentRevision) && continuation?.Invoke() != false;
        if (!acceptRaw) return TrySetMailRefreshField(ref composerTemplateName, value, nameof(ComposerTemplateName),
            ref composerTemplateNameAssignmentRevision, () => Volatile.Read(ref composerTemplateNameAssignmentRevision), Owns);
        return CaptureComposerTemplateMetadataIngress(ComposerTemplateMetadataRawField.Name,
            CaptureComposerTemplateMetadataRaw() with { Name = value }, original =>
                TrySetMailRefreshField(ref composerTemplateName, value, nameof(ComposerTemplateName),
                    ref composerTemplateNameAssignmentRevision, () => Volatile.Read(ref composerTemplateNameAssignmentRevision),
                    Owns, current => MarkComposerTemplateMetadataFieldStored(ComposerTemplateMetadataRawField.Name, original, current)));
    }

    private bool TrySetTrackedComposerTemplateMetadataSelection(ComposerTemplateViewModel? value,
        ComposerTemplateMetadataInput input, bool acceptRaw, Func<bool>? continuation = null)
    {
        bool Owns() => IsComposerTemplateMetadataActor && !composerTemplateMetadataRecoveryClosed &&
            input.Selection == Volatile.Read(ref composerTemplateSelectionIntentRevision) && continuation?.Invoke() != false;
        bool Project(ComposerTemplateMetadataOriginalRawIngress? original)
        {
            if (!acceptRaw && composerTemplateMetadataResumedSelection is not null) return false;
            if (acceptRaw && composerTemplateMetadataResumedSelection is not null && ReferenceEquals(selectedComposerTemplate, value))
                return TrySetMailRefreshField(ref composerTemplateMetadataResumedSelection, null, nameof(SelectedComposerTemplate),
                    ref composerTemplateSelectionAssignmentRevision, () => Volatile.Read(ref composerTemplateSelectionAssignmentRevision),
                    Owns, current =>
                    {
                        if (original is not null) MarkComposerTemplateMetadataFieldStored(ComposerTemplateMetadataRawField.Selection, original, current);
                        if (current()) OnPropertyChanged(nameof(ComposerTemplatePickerLabel));
                    });
            return TrySetMailRefreshField(ref selectedComposerTemplate, value, nameof(SelectedComposerTemplate),
            ref composerTemplateSelectionAssignmentRevision, () => Volatile.Read(ref composerTemplateSelectionAssignmentRevision),
            Owns, current =>
            {
                if (acceptRaw) composerTemplateMetadataResumedSelection = null;
                if (original is not null) MarkComposerTemplateMetadataFieldStored(ComposerTemplateMetadataRawField.Selection, original, current);
                if (value is not null && input.ProjectName && current())
                    TrySetTrackedComposerTemplateMetadataName(value.Name, input.Name, acceptRaw, current);
                if (current()) OnPropertyChanged(nameof(ComposerTemplatePickerLabel));
            });
        }
        return !acceptRaw ? Project(null) : CaptureComposerTemplateMetadataIngress(ComposerTemplateMetadataRawField.Selection,
            CaptureComposerTemplateMetadataRaw() with { Selection = DescribeOriginalTemplateMetadataSelection(value) }, Project);
    }

    private bool CaptureComposerTemplateMetadataIngress(ComposerTemplateMetadataRawField field,
        ComposerTemplateMetadataRaw requested, Func<ComposerTemplateMetadataOriginalRawIngress, bool> originalProjection)
    {
        if (!IsComposerTemplateMetadataActor || composerTemplateMetadataRecoveryClosed) return false;
        composerTemplateMetadataRawIngressDepth = checked(composerTemplateMetadataRawIngressDepth + 1);
        ComposerTemplateMetadataOriginalRawIngress? original = null; Exception? first = null;
        try
        {
            var before = CaptureComposerTemplateMetadataRaw();
            var ordinal = checked(composerTemplateMetadataIngressOrdinal + 1);
            original = new(new(ordinal, field, requested, before, before, false, false, false));
            RetainComposerTemplateMetadataFact(original); // Exact request retained before equality/property callbacks/store.
            var previousImported = composerTemplateMetadataRawRequests.ContainsKey(field)
                ? Array.Empty<ComposerTemplateMetadataRawIngress>() : composerTemplateMetadataHistoricalRawIngress
                    .Where(prior => prior.Field == field && (!prior.ReturnObserved || prior.FailedUnknown))
                    .Select(prior => prior with { ReturnObserved = false }).ToArray();
            var retainedImported = previousImported.Length == 0 ? composerTemplateMetadataHistoricalRetainedRawIngress :
                Array.AsReadOnly(composerTemplateMetadataHistoricalRetainedRawIngress.Concat(previousImported)
                    .OrderBy(prior => prior.HistoricalOrdinal).ToArray());
            composerTemplateMetadataRawRequests[field] = original;
            composerTemplateMetadataHistoricalRetainedRawIngress = retainedImported;
            RetireSupersededComposerTemplateMetadataRawOwners(field);
            composerTemplateMetadataIngressOrdinal = ordinal;
            composerTemplateMetadataContext = checked(composerTemplateMetadataContext + 1);
            if (!composerTemplateMetadataRawDirty)
            {
                composerTemplateMetadataOriginalRaw = before;
                composerTemplateMetadataOriginalSelectedSource = selectedComposerTemplate;
                composerTemplateMetadataOriginalCatalog = composerTemplateMetadataLatestCatalog;
            }
            composerTemplateMetadataRawDirty = true;
            AcceptComposerTemplateMetadataInput();
            _ = NotifyComposerTemplateMetadataRecovery();
            return originalProjection(original);
        }
        catch (Exception error)
        {
            first = error;
            if (original is not null) original.OriginalCallbackFailure ??= error;
            throw;
        }
        finally
        {
            try
            {
                try
                {
                    if (original is not null)
                    {
                        original.Current = original.Current with
                        { BackingAfter = CaptureComposerTemplateMetadataRaw(), ReturnObserved = first is null, FailedUnknown = first is not null };
                        if (!composerTemplateMetadataRecoveryClosed && composerTemplateMetadataRawRequests.TryGetValue(field, out var current) &&
                            ReferenceEquals(current, original)) AcceptComposerTemplateMetadataInput();
                    }
                }
                catch (Exception reporting)
                {
                    composerTemplateMetadataBookkeepingFailure ??= reporting;
                    if (original is not null)
                    {
                        original.OriginalCallbackFailure ??= reporting;
                        original.Current = original.Current with { ReturnObserved = false, FailedUnknown = true };
                    }
                    if (first is null) throw;
                }
                finally { composerTemplateMetadataRawIngressDepth--; }
                try { _ = NotifyComposerTemplateMetadataRecovery(); }
                catch (Exception reporting)
                {
                    composerTemplateMetadataBookkeepingFailure ??= reporting;
                    if (original is not null)
                    {
                        original.OriginalCallbackFailure ??= reporting;
                        original.Current = original.Current with { ReturnObserved = false, FailedUnknown = true };
                    }
                    if (first is null) throw;
                }
            }
            finally
            {
                if (original is not null)
                {
                    original.OriginalIngressActive = false;
                    var retainedFirst = first ?? original.OriginalCallbackFailure;
                    try
                    {
                        if (!composerTemplateMetadataRecoveryClosed && composerTemplateMetadataRawIngressDepth == 0)
                            AcceptComposerTemplateMetadataInput(); // Retired active descriptors must not leave a stale unknown snapshot.
                    }
                    catch (Exception reporting)
                    {
                        composerTemplateMetadataBookkeepingFailure ??= reporting;
                        original.OriginalCallbackFailure ??= reporting;
                        original.Current = original.Current with { ReturnObserved = false, FailedUnknown = true };
                        if (retainedFirst is null) throw;
                    }
                    finally { RetireSupersededComposerTemplateMetadataRawOwners(field); }
                }
            }
        }
    }

    private void RetireSupersededComposerTemplateMetadataRawOwners(ComposerTemplateMetadataRawField field)
    {
        // The current field owner and any active/reentrant/failed/unknown
        // original remain retained. A completed superseded raw-only receiver
        // owns no Tasks or writer; immutable action snapshots retain any raw
        // value they actually submitted. Removal is callback-free and allocates
        // neither a new archive nor a replacement failure/permission record.
        for (var index = composerTemplateMetadataOriginalFacts.Count - 1; index >= 0; index--)
        {
            if (composerTemplateMetadataOriginalFacts[index] is not ComposerTemplateMetadataOriginalRawIngress prior ||
                prior.Current.Field != field || prior.OriginalIngressActive || !prior.Current.ReturnObserved ||
                prior.Current.FailedUnknown || prior.OriginalCallbackFailure is not null ||
                ReferenceEquals(composerTemplateMetadataFirstUnarchivedFact, prior) ||
                composerTemplateMetadataRawRequests.TryGetValue(field, out var current) && ReferenceEquals(current, prior)) continue;
            composerTemplateMetadataOriginalFacts.RemoveAt(index);
        }
    }

    private void MarkComposerTemplateMetadataFieldStored(ComposerTemplateMetadataRawField field,
        ComposerTemplateMetadataOriginalRawIngress original, Func<bool> current)
    {
        original.Current = original.Current with { BackingAfter = CaptureComposerTemplateMetadataRaw(), FieldStored = true };
        if (current() && composerTemplateMetadataRawRequests.TryGetValue(field, out var latest) &&
            ReferenceEquals(latest, original)) AcceptComposerTemplateMetadataInput();
    }
}
