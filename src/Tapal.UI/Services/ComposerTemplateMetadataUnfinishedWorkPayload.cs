using System.Text;
using System.Text.Json.Serialization;
using Innvt.Framework.Abstractions.Recovery;

namespace Tapal.App.Services;

// App-owned metadata only. Composer remains the sole content/attachment owner.
internal enum ComposerTemplateMetadataSourceKind { None = 0, TrustedCurrent = 1, DetachedForReview = 2 }
internal enum ComposerTemplateMetadataRawField { Name = 0, Selection = 1 }
internal enum ComposerTemplateMetadataActionKind { Reload = 0, Save = 1, Delete = 2 }
internal enum ComposerTemplateMetadataCatalogKind { Unobserved = 0, AuthenticatedReturned = 1, HeldForReview = 2 }
internal enum ComposerTemplateMetadataReadbackKind { Unobserved = 0, MatchingReturnedRecord = 1, KnownMissingOrDifferent = 2, KnownDeletedAbsent = 3, DeleteStillPresent = 4 }

internal sealed record ComposerTemplateMetadataRow(
    [property: JsonRequired] string Id,
    [property: JsonRequired] string Name,
    [property: JsonRequired] DateTimeOffset UpdatedAtUtc,
    [property: JsonRequired] bool IsBuiltIn);

internal sealed record ComposerTemplateMetadataSelection(
    [property: JsonRequired] ComposerTemplateMetadataSourceKind Kind,
    [property: JsonRequired] ComposerTemplateMetadataRow? Row);

internal sealed record ComposerTemplateMetadataRaw(
    [property: JsonRequired] string? Name,
    [property: JsonRequired] ComposerTemplateMetadataSelection Selection);

internal sealed record ComposerTemplateMetadataContentOrigin(
    [property: JsonRequired] string RecoveryId,
    [property: JsonRequired] long RecoveryEpoch,
    [property: JsonRequired] long ContentRevision,
    [property: JsonRequired] int SubjectCharacters,
    [property: JsonRequired] int BodyCharacters);

internal sealed record ComposerTemplateMetadataRawIngress(
    [property: JsonRequired] long HistoricalOrdinal,
    [property: JsonRequired] ComposerTemplateMetadataRawField Field,
    [property: JsonRequired] ComposerTemplateMetadataRaw Requested,
    [property: JsonRequired] ComposerTemplateMetadataRaw BackingBefore,
    [property: JsonRequired] ComposerTemplateMetadataRaw BackingAfter,
    [property: JsonRequired] bool FieldStored,
    [property: JsonRequired] bool ReturnObserved,
    [property: JsonRequired] bool FailedUnknown);

internal sealed record ComposerTemplateMetadataCatalog(
    [property: JsonRequired] ComposerTemplateMetadataCatalogKind Kind,
    [property: JsonRequired] IReadOnlyList<ComposerTemplateMetadataRow> Rows);

internal sealed record ComposerTemplateMetadataActionObservation(
    [property: JsonRequired] long HistoricalOrdinal,
    [property: JsonRequired] long? ParentActionOrdinal,
    [property: JsonRequired] ComposerTemplateMetadataActionKind Kind,
    [property: JsonRequired] ComposerTemplateMetadataRaw EntryRaw,
    [property: JsonRequired] string? RequestedId,
    [property: JsonRequired] string? RequestedName,
    [property: JsonRequired] ComposerTemplateMetadataContentOrigin? OriginalContent,
    [property: JsonRequired] bool BodyEntered,
    [property: JsonRequired] bool RefusedBeforeProducer,
    [property: JsonRequired] bool OriginalLowerEntered,
    [property: JsonRequired] bool OriginalDomainReturnObserved,
    [property: JsonRequired] bool OriginalLowerReturned,
    [property: JsonRequired] ComposerTemplateMetadataRow? ReturnedTemplate,
    [property: JsonRequired] ComposerTemplateMetadataCatalog ReturnedCatalog,
    [property: JsonRequired] ComposerTemplateMetadataReadbackKind Readback,
    [property: JsonRequired] bool ManagedWriterRetirementRequired,
    [property: JsonRequired] bool ManagedWriterRetirementObserved,
    [property: JsonRequired] bool ReturnObserved,
    [property: JsonRequired] bool FailedUnknown);

internal sealed record ComposerTemplateMetadataUnfinishedInput(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] ComposerTemplateMetadataRaw Raw,
    [property: JsonRequired] ComposerTemplateMetadataRaw OriginalRaw,
    [property: JsonRequired] long NameIntent,
    [property: JsonRequired] long SelectionIntent,
    [property: JsonRequired] long NameAssignment,
    [property: JsonRequired] long SelectionAssignment,
    [property: JsonRequired] bool BookkeepingHeld,
    [property: JsonRequired] IReadOnlyList<ComposerTemplateMetadataRawIngress> RawIngress,
    [property: JsonRequired] IReadOnlyList<ComposerTemplateMetadataRawIngress> RetainedRawIngress,
    [property: JsonRequired] ComposerTemplateMetadataCatalog OriginalCatalog,
    [property: JsonRequired] ComposerTemplateMetadataCatalog LatestCatalog,
    [property: JsonRequired] IReadOnlyList<ComposerTemplateMetadataActionObservation> Actions);

internal static class ComposerTemplateMetadataUnfinishedWorkContract
{
    internal const string FileName = "composer-template-metadata-unfinished-work.json";
    internal const string CanonicalKey = FileName;
    internal const string EncryptionKeyName = "tapal.composer-template-metadata-unfinished-work.key.v1";
    internal const string EncryptionContext = "Tapal.ComposerTemplateMetadataUnfinishedWork.v1";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal const int CurrentSchemaVersion = 1;
    internal const int MaximumRawNameCharacters = 65_536;
    internal const int MaximumHistoricalActions = 128;
    internal const int MaximumRawFields = 2;
    internal const int MaximumRetainedRawIngress = 128;
    internal const int MaximumCatalogRows = ComposerTemplateService.MaxCustomTemplates + 3;
    internal const int MaximumReferenceCharacters = 128;
    internal const int MaximumAggregateUtf8Bytes = 524_288;
    internal const int MaximumPayloadBytes = 1_048_576;
    internal const int MaximumEncryptedBytes = 2_097_152;

    internal static ComposerTemplateMetadataRow Describe(ComposerTemplate source) =>
        new(source.Id, source.Name, source.UpdatedAtUtc, source.IsBuiltIn);

    internal static ComposerTemplateMetadataCatalog CaptureReturnedCatalog(IReadOnlyList<ComposerTemplate> actual) =>
        new(ComposerTemplateMetadataCatalogKind.AuthenticatedReturned,
            Array.AsReadOnly(actual.Select(Describe).ToArray()));

    internal static FormRecoveryPayload<ComposerTemplateMetadataUnfinishedInput> Capture(
        FormRecoveryPayload<ComposerTemplateMetadataUnfinishedInput> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Submissions is null || source.Submissions.Count > MaximumHistoricalActions) throw Held();
        long aggregate = 0;
        var raw = CaptureInput(source.ImmutableRawInput, ref aggregate);
        var submissions = new FormSubmittedInput<ComposerTemplateMetadataUnfinishedInput>[source.Submissions.Count];
        for (var index = 0; index < submissions.Length; index++)
        {
            var original = source.Submissions[index];
            if (original is null || !Enum.IsDefined(original.Description)) throw Held();
            submissions[index] = new(CaptureInput(original.ImmutableInput, ref aggregate),
                original.HistoricalInputVersion, original.HistoricalActionOrdinal, original.Description);
        }
        return new(raw, source.HistoricalInputVersion, source.HistoricalSubmissionVersion,
            Array.AsReadOnly(submissions));
    }

    internal static ComposerTemplateMetadataUnfinishedInput CaptureInput(ComposerTemplateMetadataUnfinishedInput source)
    {
        long aggregate = 0;
        return CaptureInput(source, ref aggregate);
    }

    private static ComposerTemplateMetadataUnfinishedInput CaptureInput(
        ComposerTemplateMetadataUnfinishedInput source, ref long aggregate)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.SchemaVersion != CurrentSchemaVersion || source.NameIntent < 0 || source.SelectionIntent < 0 ||
            source.NameAssignment < 0 || source.SelectionAssignment < 0 || source.RawIngress is null ||
            source.Actions is null || source.RetainedRawIngress is null || source.RawIngress.Count > MaximumRawFields ||
            source.RetainedRawIngress.Count > MaximumRetainedRawIngress ||
            source.Actions.Count > MaximumHistoricalActions) throw Held();
        Raw(source.Raw, ref aggregate);
        Raw(source.OriginalRaw, ref aggregate);
        Catalog(source.OriginalCatalog, ref aggregate); Catalog(source.LatestCatalog, ref aggregate);
        var fields = new HashSet<ComposerTemplateMetadataRawField>();
        var ingressOrdinals = new HashSet<long>(); long previousIngress = 0;
        foreach (var ingress in source.RawIngress)
        {
            if (ingress is null || !Enum.IsDefined(ingress.Field) || !fields.Add(ingress.Field) ||
                ingress.HistoricalOrdinal <= previousIngress || !ingressOrdinals.Add(ingress.HistoricalOrdinal) ||
                ingress.ReturnObserved && ingress.FailedUnknown) throw Held();
            previousIngress = ingress.HistoricalOrdinal;
            Raw(ingress.Requested, ref aggregate); Raw(ingress.BackingBefore, ref aggregate); Raw(ingress.BackingAfter, ref aggregate);
        }
        previousIngress = 0;
        foreach (var original in source.RetainedRawIngress)
        {
            if (original is null || !Enum.IsDefined(original.Field) || original.HistoricalOrdinal <= previousIngress ||
                !ingressOrdinals.Add(original.HistoricalOrdinal) || original.ReturnObserved || !source.BookkeepingHeld) throw Held();
            previousIngress = original.HistoricalOrdinal;
            Raw(original.Requested, ref aggregate); Raw(original.BackingBefore, ref aggregate); Raw(original.BackingAfter, ref aggregate);
        }
        long previousAction = 0; var actionOrdinals = new HashSet<long>();
        foreach (var action in source.Actions)
        {
            if (action is null || !Enum.IsDefined(action.Kind) || !Enum.IsDefined(action.Readback) ||
                action.HistoricalOrdinal <= previousAction || action.ParentActionOrdinal is { } parent &&
                (action.Kind != ComposerTemplateMetadataActionKind.Reload || !actionOrdinals.Contains(parent)) ||
                action.OriginalLowerEntered && (!action.BodyEntered || action.RefusedBeforeProducer) ||
                action.ManagedWriterRetirementRequired && !action.OriginalLowerEntered ||
                action.OriginalLowerReturned && !action.OriginalLowerEntered ||
                action.OriginalDomainReturnObserved && !action.OriginalLowerEntered ||
                action.OriginalDomainReturnObserved && !action.ManagedWriterRetirementRequired ||
                action.OriginalLowerReturned && !action.OriginalDomainReturnObserved ||
                action.ManagedWriterRetirementObserved && !action.ManagedWriterRetirementRequired) throw Held();
            previousAction = action.HistoricalOrdinal;
            actionOrdinals.Add(action.HistoricalOrdinal);
            Raw(action.EntryRaw, ref aggregate);
            Text(action.RequestedId, MaximumReferenceCharacters, ref aggregate);
            Text(action.RequestedName, MaximumRawNameCharacters, ref aggregate);
            Catalog(action.ReturnedCatalog, ref aggregate);
            if (action.ReturnedTemplate is { } returned)
            {
                if (action.Kind != ComposerTemplateMetadataActionKind.Save || !action.OriginalDomainReturnObserved) throw Held();
                Row(returned, ref aggregate);
            }
            if (action.Kind == ComposerTemplateMetadataActionKind.Save &&
                action.OriginalDomainReturnObserved != (action.ReturnedTemplate is not null)) throw Held();
            if (action.OriginalContent is { } content)
            {
                if (action.Kind != ComposerTemplateMetadataActionKind.Save || content.RecoveryEpoch < 0 ||
                    content.ContentRevision < 0 || content.SubjectCharacters < 0 || content.BodyCharacters < 0 ||
                    string.IsNullOrWhiteSpace(content.RecoveryId)) throw Held();
                Text(content.RecoveryId, MaximumReferenceCharacters, ref aggregate);
            }
            if (action.Kind == ComposerTemplateMetadataActionKind.Save && action.OriginalContent is null ||
                action.Kind != ComposerTemplateMetadataActionKind.Reload &&
                action.ReturnedCatalog.Kind == ComposerTemplateMetadataCatalogKind.AuthenticatedReturned) throw Held();
            if (action.ReturnedCatalog.Kind == ComposerTemplateMetadataCatalogKind.AuthenticatedReturned &&
                !action.OriginalDomainReturnObserved) throw Held();
            if (action.Kind == ComposerTemplateMetadataActionKind.Reload && action.OriginalDomainReturnObserved &&
                action.ReturnedCatalog.Kind != ComposerTemplateMetadataCatalogKind.AuthenticatedReturned) throw Held();
            if (action.Readback is ComposerTemplateMetadataReadbackKind.MatchingReturnedRecord or ComposerTemplateMetadataReadbackKind.KnownMissingOrDifferent &&
                (action.Kind != ComposerTemplateMetadataActionKind.Save || !action.OriginalLowerReturned) ||
                action.Readback is ComposerTemplateMetadataReadbackKind.KnownDeletedAbsent or ComposerTemplateMetadataReadbackKind.DeleteStillPresent &&
                (action.Kind != ComposerTemplateMetadataActionKind.Delete || !action.OriginalLowerReturned)) throw Held();
        }
        return source with
        {
            RawIngress = Array.AsReadOnly(source.RawIngress.ToArray()),
            RetainedRawIngress = Array.AsReadOnly(source.RetainedRawIngress.ToArray()),
            OriginalCatalog = source.OriginalCatalog with { Rows = Array.AsReadOnly(source.OriginalCatalog.Rows.ToArray()) },
            LatestCatalog = source.LatestCatalog with { Rows = Array.AsReadOnly(source.LatestCatalog.Rows.ToArray()) },
            Actions = Array.AsReadOnly(source.Actions.Select(action => action with
            {
                ReturnedCatalog = action.ReturnedCatalog with { Rows = Array.AsReadOnly(action.ReturnedCatalog.Rows.ToArray()) }
            }).ToArray())
        };
    }

    // An encompassing return and a caught lower unknown outcome are separate facts.
    // Historical descriptors never recreate row trust, Tasks or effect permission.
    internal static bool HistoricalActionMayBeDiscarded(ComposerTemplateMetadataActionObservation action) =>
        action.ReturnObserved && !action.FailedUnknown &&
        (!action.ManagedWriterRetirementRequired || action.ManagedWriterRetirementObserved);

    private static void Raw(ComposerTemplateMetadataRaw raw, ref long aggregate)
    {
        if (raw is null || raw.Selection is null || !Enum.IsDefined(raw.Selection.Kind) ||
            (raw.Selection.Kind == ComposerTemplateMetadataSourceKind.None) != (raw.Selection.Row is null)) throw Held();
        Text(raw.Name, MaximumRawNameCharacters, ref aggregate);
        if (raw.Selection.Row is { } row) Row(row, ref aggregate);
    }

    private static void Catalog(ComposerTemplateMetadataCatalog catalog, ref long aggregate)
    {
        if (catalog is null || !Enum.IsDefined(catalog.Kind) || catalog.Rows is null ||
            catalog.Rows.Count > MaximumCatalogRows ||
            catalog.Kind != ComposerTemplateMetadataCatalogKind.AuthenticatedReturned && catalog.Rows.Count != 0) throw Held();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in catalog.Rows)
        {
            Row(row, ref aggregate);
            if (!ids.Add(row.Id)) throw Held();
        }
    }

    private static void Row(ComposerTemplateMetadataRow row, ref long aggregate)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.Id) || row.Name is null ||
            row.IsBuiltIn != row.Id.StartsWith("builtin-", StringComparison.OrdinalIgnoreCase)) throw Held();
        Text(row.Id, MaximumReferenceCharacters, ref aggregate);
        if (StrictUtf8.GetByteCount(row.Name) > ComposerTemplateService.MaxNameBytes) throw Held();
        Text(row.Name, ComposerTemplateService.MaxNameBytes, ref aggregate);
    }

    private static void Text(string? value, int maximumCharacters, ref long aggregate)
    {
        if (value is null) return;
        if (value.Length > maximumCharacters) throw Held();
        aggregate = checked(aggregate + StrictUtf8.GetByteCount(value));
        if (aggregate > MaximumAggregateUtf8Bytes) throw Held();
    }

    internal static InvalidDataException Held() => new("The exact template metadata remains held for review. Preserve the original input and checkpoint unchanged.");
}
