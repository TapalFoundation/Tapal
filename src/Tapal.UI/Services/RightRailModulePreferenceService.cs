using System.Text.Json;
using Tapal.Platform;

namespace Tapal.App.Services;

// A separate device preference leaves shell-layout v1 and its last-visible
// choice intact. An absent file restores that existing behavior; explicit
// startup modes are applied by the future rail presentation owner.
public sealed record RightRailModulePreferenceDocument(
    int SchemaVersion,
    string[] ModuleOrder,
    string[] HiddenModuleIds,
    string StartupMode);

public enum RightRailModulePreferenceWriteKind { Applied, Reset }

public sealed class RightRailModulePreferenceWriteReceipt
{
    private readonly RightRailModulePreferenceDocument snapshot;

    internal RightRailModulePreferenceWriteReceipt(
        RightRailModulePreferenceWriteKind kind,
        RightRailModulePreferenceDocument document)
    {
        Kind = kind;
        snapshot = RightRailModulePreferenceService.Copy(document);
    }

    public RightRailModulePreferenceWriteKind Kind { get; }

    // A caller cannot mutate the private committed snapshot through this receipt.
    public RightRailModulePreferenceDocument Document =>
        RightRailModulePreferenceService.Copy(snapshot);
}

public sealed class RightRailModulePreferenceService
{
    public const int CurrentSchemaVersion = 1;
    public const string RestoreLastStartupMode = "restore-last";
    public const string ExpandedStartupMode = "expanded";
    public const string CollapsedStartupMode = "collapsed";
    private const int MaximumTextCharacters = 8 * 1024;
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly PreferenceStateFileReader.RequiredField[] RequiredFields =
    [
        new("moduleOrder", JsonValueKind.Array, 1),
        new("hiddenModuleIds", JsonValueKind.Array, 1),
        new("startupMode", JsonValueKind.String, 1)
    ];
    private static readonly IReadOnlyDictionary<string, RightRailModuleDescriptor> KnownModules =
        RightRailModuleCatalog.All.ToDictionary(module => module.Id, StringComparer.Ordinal);

    public static PreferenceContract<RightRailModulePreferenceDocument> Contract { get; } =
        new(
            "right-rail-modules",
            Defaults(),
            PreferenceScope.Device,
            PreferenceCommitMode.ExplicitApply,
            PreferencePersistenceKind.OwnerOnlyLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Preview |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Reset |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Context Rail modules reset");

    private readonly string path;

    public RightRailModulePreferenceService(IPlatformServices platformServices)
    {
        path = Path.Combine(
            platformServices.Paths.ConfigDirectory,
            "right-rail-module-preferences.json");
    }

    public static RightRailModulePreferenceDocument Defaults() =>
        new(
            CurrentSchemaVersion,
            RightRailModuleCatalog.All.Select(module => module.Id).ToArray(),
            [],
            RestoreLastStartupMode);

    public static RightRailModulePreferenceDocument Normalize(
        RightRailModulePreferenceDocument candidate) =>
        NormalizeCore(candidate, rejectDuplicates: false);

    internal static RightRailModulePreferenceDocument Copy(
        RightRailModulePreferenceDocument source) =>
        new(source.SchemaVersion, (string[])source.ModuleOrder.Clone(),
            (string[])source.HiddenModuleIds.Clone(), source.StartupMode);

    public Task<(RightRailModulePreferenceDocument Document, bool Held)> LoadWithStatusAsync(
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => LoadWithStatusAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<(RightRailModulePreferenceDocument Document, bool Held)> LoadWithStatusAsyncProfileDocumentCore1(
        CancellationToken cancellationToken)
    {
        await using var ownership = await MailRuleDocumentLease.AcquireAsync(path, cancellationToken, this);
        using var profileDocumentExecution = ownership.EnterProfileExecution();
        try
        {
            try
            {
                return (await ReadCoreAsync(cancellationToken), false);
            }
            catch (Exception exception) when (exception is InvalidDataException or JsonException)
            {
                // Keep damaged or unsupported bytes unchanged. A displayed default
                // is not an authorized replacement or a confirmed saved preference.
                return (Defaults(), true);
            }
        }
        catch (Exception documentBodyFailure)
        {
            ownership.RecordBodyFailure(documentBodyFailure);
            throw;
        }
    }

    public Task<RightRailModulePreferenceWriteReceipt> ApplyAsync(
        RightRailModulePreferenceDocument candidate,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ApplyAsyncProfileDocumentCore2(candidate, cancellationToken), cancellationToken);

    private async Task<RightRailModulePreferenceWriteReceipt> ApplyAsyncProfileDocumentCore2(
        RightRailModulePreferenceDocument candidate,
        CancellationToken cancellationToken)
    {
        var normalized = Normalize(candidate);
        await using var ownership = await MailRuleDocumentLease.AcquireAsync(path, cancellationToken, this);
        using var profileDocumentExecution = ownership.EnterProfileExecution();
        try
        {
            _ = await ReadCoreAsync(cancellationToken); // Hold damaged state before any write.
            // A returned receipt confirms publication. If writing or ownership
            // release faults, reload before claiming either success or no effect.
            await WriteCoreAsync(normalized, cancellationToken);
            return new(RightRailModulePreferenceWriteKind.Applied, normalized);
        }
        catch (Exception documentBodyFailure)
        {
            ownership.RecordBodyFailure(documentBodyFailure);
            throw;
        }
    }

    public Task<RightRailModulePreferenceWriteReceipt> ResetAsync(
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ResetAsyncProfileDocumentCore3(cancellationToken), cancellationToken);

    private async Task<RightRailModulePreferenceWriteReceipt> ResetAsyncProfileDocumentCore3(
        CancellationToken cancellationToken)
    {
        await using var ownership = await MailRuleDocumentLease.AcquireAsync(path, cancellationToken, this);
        using var profileDocumentExecution = ownership.EnterProfileExecution();
        try
        {
            _ = await ReadCoreAsync(cancellationToken); // Damaged state needs separate explicit repair.
            var defaults = Defaults();
            await WriteCoreAsync(defaults, cancellationToken);
            return new(RightRailModulePreferenceWriteKind.Reset, defaults);
        }
        catch (Exception documentBodyFailure)
        {
            ownership.RecordBodyFailure(documentBodyFailure);
            throw;
        }
    }

    private async Task<RightRailModulePreferenceDocument> ReadCoreAsync(
        CancellationToken cancellationToken)
    {
        var text = await PreferenceStateFileReader.ReadExistingTextAsync(path, cancellationToken);
        if (text is null) return Defaults();
        if (text.Length > MaximumTextCharacters)
            throw new InvalidDataException("Context Rail module settings are too large.");
        PreferenceStateFileReader.ValidateDocument(text, CurrentSchemaVersion, RequiredFields);
        var parsed = AppJsonSerializer.Deserialize<RightRailModulePreferenceDocument>(text, JsonOptions)
            ?? throw new JsonException("Context Rail module settings are incomplete.");
        return NormalizeCore(parsed, rejectDuplicates: true);
    }

    private Task WriteCoreAsync(RightRailModulePreferenceDocument document,
        CancellationToken cancellationToken) =>
        OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
            path,
            AppJsonSerializer.Serialize(document, JsonOptions) + Environment.NewLine,
            cancellationToken);

    private static RightRailModulePreferenceDocument NormalizeCore(
        RightRailModulePreferenceDocument candidate,
        bool rejectDuplicates)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (candidate.SchemaVersion != CurrentSchemaVersion ||
            candidate.ModuleOrder is null || candidate.HiddenModuleIds is null ||
            candidate.ModuleOrder.Length > KnownModules.Count ||
            candidate.HiddenModuleIds.Length > KnownModules.Count ||
            candidate.StartupMode is not
                (RestoreLastStartupMode or ExpandedStartupMode or CollapsedStartupMode))
            throw new InvalidDataException("Context Rail module settings have an unsupported shape.");

        var order = new List<string>(KnownModules.Count);
        var ordered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in candidate.ModuleOrder)
        {
            if (id is null || !KnownModules.ContainsKey(id))
                throw new InvalidDataException("Context Rail module order has an unknown ID.");
            if (!ordered.Add(id))
            {
                if (rejectDuplicates)
                    throw new InvalidDataException("Context Rail module order has a duplicate ID.");
                continue;
            }
            order.Add(id);
        }
        foreach (var module in RightRailModuleCatalog.All)
            if (ordered.Add(module.Id)) order.Add(module.Id);

        var hidden = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in candidate.HiddenModuleIds)
        {
            if (id is null || !KnownModules.TryGetValue(id, out var module))
                throw new InvalidDataException("Context Rail hidden modules have an unknown ID.");
            if (module.IsLockedCore)
                throw new InvalidDataException("A core Context Rail destination cannot be hidden.");
            if (!hidden.Add(id) && rejectDuplicates)
                throw new InvalidDataException("Context Rail hidden modules have a duplicate ID.");
        }
        var hiddenInCanonicalOrder = RightRailModuleCatalog.All
            .Where(module => hidden.Contains(module.Id))
            .Select(module => module.Id).ToArray();
        return new(CurrentSchemaVersion, order.ToArray(), hiddenInCanonicalOrder,
            candidate.StartupMode);
    }
}
