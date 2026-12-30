using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

/// <summary>A detached observation, never authority to mutate mail.</summary>
public sealed class MailRuleDocumentSnapshot
{
    internal MailRuleDocumentSnapshot(MailRuleService issuer, string generation, string fingerprint,
        IReadOnlyList<MailRuleDefinition> rules)
    {
        Issuer = issuer;
        Generation = generation;
        Fingerprint = fingerprint;
        Rules = rules;
    }

    internal MailRuleService Issuer { get; }
    public string Generation { get; }
    public string Fingerprint { get; }
    public IReadOnlyList<MailRuleDefinition> Rules { get; }
}

/// <summary>Complete persisted rules, including hidden/blank and duplicate-ID rows, for conditional edits.</summary>
public sealed class MailRuleMutationSnapshot
{
    internal MailRuleMutationSnapshot(MailRuleService issuer, string generation, string fingerprint,
        IReadOnlyList<MailRuleDefinition> rules)
    {
        Issuer = issuer;
        Generation = generation;
        Fingerprint = fingerprint;
        Rules = rules;
    }

    internal MailRuleService Issuer { get; }
    public string Generation { get; }
    public string Fingerprint { get; }
    public IReadOnlyList<MailRuleDefinition> Rules { get; }
}

/// <summary>
/// Retained ownership of one unchanged rules document. The rule-only SQLite
/// action command additionally checks the current message/source/target state.
/// Dispose closes admission immediately and waits for an internally admitted
/// operation to settle before releasing the file ownership.
/// </summary>
public sealed class MailRuleDocumentAdmission : IRetainedMailRuleDocumentAdmission
{
    private readonly MailRuleService issuer;
    private readonly MailRuleDocumentLease ownership;
    private readonly object gate = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool active;
    private bool closing;
    private Task? disposal;

    internal MailRuleDocumentAdmission(MailRuleService issuer, MailRuleDocumentSnapshot snapshot,
        MailRuleDocumentLease ownership)
    {
        this.issuer = issuer;
        this.ownership = ownership;
        currentSnapshot = snapshot;
        RetainedEntrySnapshot = snapshot;
    }

    private MailRuleDocumentSnapshot currentSnapshot;
    public MailRuleDocumentSnapshot Snapshot => Volatile.Read(ref currentSnapshot);
    // Entry may be a later recovery file. Historical preparation BASE remains
    // the immutable ledger row/issuer facts; it is never relabelled as this CURRENT file.
    internal MailRuleDocumentSnapshot RetainedEntrySnapshot { get; }
    internal void AdvanceFutureCurrent(MailRuleService expectedIssuer,MailRuleDocumentSnapshot snapshot,
        Task actualSave,Task<MailRuleDocument?> actualReadback)
    {
        lock(gate)
        {
            if(closing || active || !ReferenceEquals(issuer,expectedIssuer) || !ReferenceEquals(snapshot.Issuer,issuer) ||
                !actualSave.IsCompletedSuccessfully || !actualReadback.IsCompletedSuccessfully || actualReadback.Result is null)
                throw new InvalidOperationException("The original rules owner has not physically settled its known publication.");
            Volatile.Write(ref currentSnapshot,snapshot); // Retained entry and historical ledger BASE remain unchanged.
        }
    }

    // The Data store must retain this operation through transaction settlement;
    // a detached bool/hash would not retain file ownership.
    internal IDisposable RetainOperation(MailRuleService expectedIssuer)
    {
        lock (gate)
        {
            if (closing || active || !ReferenceEquals(issuer, expectedIssuer))
                throw new InvalidOperationException("The rules-document admission is unavailable or belongs to another operation.");
            // Allocate the memory-only returned owner before entering the real
            // execution; afterwards adoption is only a direct field assignment.
            var operation = new Operation(this);
            operation.Execution = ownership.EnterProfileExecution();
            active = true;
            return operation;
        }
    }

    private sealed class Operation(MailRuleDocumentAdmission owner) : IDisposable
    {
        private MailRuleDocumentAdmission? current = owner;
        internal IProfileMutationExecution? Execution;
        public void Dispose()
        {
            var value = Interlocked.Exchange(ref current, null);
            if (value is null) return;
            Execution?.Dispose();
            lock (value.gate)
            {
                value.active = false;
                if (value.closing) value.drained.TrySetResult();
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        ownership.RequireNotCurrentExecution();
        lock (gate)
        {
            closing = true;
            if (!active) drained.TrySetResult();
            return new ValueTask(disposal ??= ReleaseAfterDrainAsync());
        }
    }

    private async Task ReleaseAfterDrainAsync()
    {
        await drained.Task;
        await ownership.DisposeAsync();
    }
}

public sealed partial class MailRuleService : IRetainedMailRuleDocumentIssuer
{
    // File bound includes the encrypted JSON envelope. These are not claimed
    // allocation/CPU deadlines: the existing JSON parser still materializes it.
    internal const int MaximumRulesFileBytes = 64 * 1024 * 1024;
    internal const int MaximumAdmissionRules = 4096;
    private const int MaximumAdmissionFingerprintBytes = 16 * 1024 * 1024;

    IRetainedMailRuleDocumentOperation IRetainedMailRuleDocumentIssuer.RetainOperation(
        IRetainedMailRuleDocumentAdmission admission)
    {
        ArgumentNullException.ThrowIfNull(admission);
        if (admission is not MailRuleDocumentAdmission owned)
            throw new InvalidOperationException("The rules-document admission belongs to another issuer.");

        // Retain before projecting the immutable Data-facing document. An
        // exception must release the operation while the outer admission still
        // owns the file gate; no detached snapshot grants action authority.
        var retained = owned.RetainOperation(this);
        try
        {
            var snapshot = owned.Snapshot;
            var rules = Array.AsReadOnly(snapshot.Rules.Select(ToAdmittedRule).ToArray());
            return new RetainedRuleOperation(this, owned, retained, snapshot.Generation, snapshot.Fingerprint,
                rules, snapshot.Rules);
        }
        catch
        {
            retained.Dispose();
            throw;
        }
    }

    private static AdmittedMailRule ToAdmittedRule(MailRuleDefinition rule) => new(
        rule.Id, rule.Name, rule.Order, rule.IsEnabled,
        rule.MatchField switch
        {
            MailRuleMatchField.From => AdmittedMailRuleMatchField.From,
            MailRuleMatchField.To => AdmittedMailRuleMatchField.To,
            MailRuleMatchField.Subject => AdmittedMailRuleMatchField.Subject,
            MailRuleMatchField.Preview => AdmittedMailRuleMatchField.Preview,
            MailRuleMatchField.AnyText => AdmittedMailRuleMatchField.AnyText,
            MailRuleMatchField.ExactFutureListId => AdmittedMailRuleMatchField.ExactFutureListId,
            _ => throw new InvalidDataException("The admitted rule has an unsupported match field.")
        },
        rule.Pattern,
        rule.ActionKind switch
        {
            MailRuleActionKind.MarkRead => AdmittedMailRuleActionKind.MarkRead,
            MailRuleActionKind.Flag => AdmittedMailRuleActionKind.Flag,
            MailRuleActionKind.MoveToFolder => AdmittedMailRuleActionKind.MoveToFolder,
            MailRuleActionKind.ApplyLabel => AdmittedMailRuleActionKind.ApplyLabel,
            _ => throw new InvalidDataException("The admitted rule has an unsupported action.")
        },
        rule.TargetId, rule.TargetName, rule.TargetProviderPath, rule.TargetAccountId,
        rule.StopProcessing, rule.MatchAccountId,
        rule.MatchFolderIds is null ? null : Array.AsReadOnly(rule.MatchFolderIds.ToArray()),
        rule.ThunderbirdImportRunFingerprint)
    {
        ThunderbirdImportCreationToken = rule.ThunderbirdImportCreationToken,
        ThunderbirdImportCustody = rule.ThunderbirdImportCustody,
        FutureListRoutingScope = rule.FutureListRoutingScope
    };

    private sealed class RetainedRuleOperation(
        MailRuleService owner,
        MailRuleDocumentAdmission admission,
        IDisposable ownership,
        string generation,
        string fingerprint,
        IReadOnlyList<AdmittedMailRule> rules,
        IReadOnlyList<MailRuleDefinition> sourceRules) : IRetainedMailRuleDocumentOperation
    {
        private IDisposable? current = ownership;
        internal MailRuleDocumentAdmission Admission => admission;
        internal bool IsAlive => Volatile.Read(ref current) is not null;

        public string Generation { get; } = generation;
        public string Fingerprint { get; } = fingerprint;
        public IReadOnlyList<AdmittedMailRule> Rules { get; } = rules;

        public IReadOnlyList<RuleApplyActionProposal> PreviewSafeActions(
            MailMessageSummary message,
            MailProviderKind providerKind,
            IReadOnlyDictionary<string, MailFolder> foldersById,
            IReadOnlyDictionary<string, MailLabel> labelsById,
            IReadOnlyDictionary<string, string?> activeThunderbirdRuns)
        {
            if (Volatile.Read(ref current) is null)
                throw new ObjectDisposedException(nameof(RetainedRuleOperation));
            // The exact existing preview engine remains the only rule-order,
            // match and StopProcessing implementation. The caller supplies only
            // metadata freshly read in its SQLite transaction.
            return owner.Preview(sourceRules, [message], foldersById, labelsById, activeThunderbirdRuns,
                    new Dictionary<string, MailProviderKind>(StringComparer.Ordinal)
                    {
                        [message.AccountId] = providerKind
                    })
                .Where(preview => !preview.HasConflict)
                .Select(preview => new RuleApplyActionProposal(
                    preview.RuleId, preview.RuleName, preview.RuleOrder,
                    preview.ActionKind switch
                    {
                        MailRuleActionKind.MarkRead => RuleApplyActionKind.MarkRead,
                        MailRuleActionKind.Flag => RuleApplyActionKind.Flag,
                        MailRuleActionKind.MoveToFolder => RuleApplyActionKind.MoveToFolder,
                        MailRuleActionKind.ApplyLabel => RuleApplyActionKind.ApplyLabel,
                        _ => throw new InvalidDataException("The admitted rule has an unsupported action.")
                    },
                    preview.TargetId, preview.TargetName, preview.TargetProviderPath,
                    preview.TargetFolderKind))
                .ToArray();
        }

        public IReadOnlyList<RuleApplyActionProposal> PreviewFutureListAction(MailMessageSummary message,
            MailProviderKind providerKind,IReadOnlyDictionary<string,MailFolder> folders,RuleOriginalFutureOrigin origin)
        {
            if(Volatile.Read(ref current) is null) throw new ObjectDisposedException(nameof(RetainedRuleOperation));
            return owner.PreviewFutureOriginalAction(sourceRules,message,providerKind,folders,origin);
        }

        public void Dispose() => Interlocked.Exchange(ref current, null)?.Dispose();
    }

    /// <summary>Reads a bounded complete-document observation under shared ownership.</summary>
    public Task<MailRuleDocumentSnapshot?> ReadAdmissionSnapshotAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => Task.Run(() => ReadAdmissionSnapshotAsyncProfileDocumentCore1(cancellationToken), cancellationToken), cancellationToken);

    private async Task<MailRuleDocumentSnapshot?> ReadAdmissionSnapshotAsyncProfileDocumentCore1(CancellationToken cancellationToken)
    {
        var ownership = await MailRuleDocumentLease.AcquireAsync(DefaultRulesPath, cancellationToken, this);
        Exception? primary = null;
        try
        {
            using var profileDocumentExecution = ownership.EnterProfileExecution();
            var document = await LoadDocumentUnderLeaseAsync(cancellationToken);
            return document is null ? null : CaptureRuleAdmissionSnapshot(document);
        }
        catch (Exception error) { primary = error; throw; }
        finally { await DisposeRuleOwnershipAsync(ownership, primary); }
    }

    /// <summary>Observe the complete persisted document, without action-admission identity restrictions.</summary>
    public Task<MailRuleMutationSnapshot?> ReadMutationSnapshotAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => Task.Run(() => ReadMutationSnapshotAsyncProfileDocumentCore2(cancellationToken), cancellationToken), cancellationToken);

    internal Task<MailRuleMutationSnapshot?> ReadMutationSnapshotAsync(CancellationToken cancellationToken,
        ProfileDocumentMutationOwnership.MutationSettlement actualOriginalSettlement)
        => ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this,
            () => Task.Run(() => ReadMutationSnapshotAsyncProfileDocumentCore2(cancellationToken), cancellationToken), cancellationToken, actualOriginalSettlement);

    private async Task<MailRuleMutationSnapshot?> ReadMutationSnapshotAsyncProfileDocumentCore2(CancellationToken cancellationToken)
    {
        var ownership = await MailRuleDocumentLease.AcquireAsync(DefaultRulesPath, cancellationToken, this);
        Exception? primary = null;
        try
        {
            using var profileDocumentExecution = ownership.EnterProfileExecution();
            var document = await LoadDocumentUnderLeaseAsync(cancellationToken);
            return document is null ? null : CaptureMutationSnapshot(document);
        }
        catch (Exception error) { primary = error; throw; }
        finally { await DisposeRuleOwnershipAsync(ownership, primary); }
    }

    /// <summary>
    /// Compare the complete persisted document and publish a captured replacement
    /// while holding the same cross-process file lease. A null expected snapshot
    /// permits creation only when the document is absent. False means a definite
    /// mismatch and no proposed mutation published; the private loader may
    /// independently migrate an older document. A save exception leaves the
    /// proposed publication uncertain to callers.
    /// </summary>
    public Task<bool> TrySaveMutationAsync(MailRuleMutationSnapshot? expected,
        IReadOnlyList<MailRuleDefinition> proposedRules, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => TrySaveMutationAsyncProfileDocumentCore3(expected, proposedRules, cancellationToken), cancellationToken);

    private Task<bool> TrySaveMutationAsyncProfileDocumentCore3(MailRuleMutationSnapshot? expected,
        IReadOnlyList<MailRuleDefinition> proposedRules, CancellationToken cancellationToken) =>
        TrySaveMutationCoreAsync(expected, proposedRules, false, null, null, cancellationToken);

    /// <summary>Preserve custody only on byte-semantically untouched existing rows.</summary>
    internal Task<bool> TrySavePreservingUntouchedAsync(MailRuleMutationSnapshot? expected,
        IReadOnlyList<MailRuleDefinition> proposedRules, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => TrySavePreservingUntouchedAsyncProfileDocumentCore4(expected, proposedRules, cancellationToken), cancellationToken);

    private Task<bool> TrySavePreservingUntouchedAsyncProfileDocumentCore4(MailRuleMutationSnapshot? expected,
        IReadOnlyList<MailRuleDefinition> proposedRules, CancellationToken cancellationToken) =>
        TrySaveMutationCoreAsync(expected, proposedRules, true, null, null, cancellationToken);

    /// <summary>A selected user command revokes custody even if it saves identical fields.</summary>
    internal Task<bool> TrySaveUserMutationAsync(MailRuleMutationSnapshot? expected,
        IReadOnlyList<MailRuleDefinition> proposedRules, IReadOnlyList<string> touchedIds,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => TrySaveUserMutationAsyncProfileDocumentCore5(expected, proposedRules, touchedIds, cancellationToken), cancellationToken);

    // The original caller retains this settlement before invocation. This
    // observes the existing producer once; it does not bypass any file, profile,
    // expected-document, custody or touched-ID checks and does not retry a save.
    internal Task<bool> TrySaveUserMutationObservedAsync(MailRuleMutationSnapshot? expected,
        IReadOnlyList<MailRuleDefinition> proposedRules, IReadOnlyList<string> touchedIds,
        CancellationToken cancellationToken, ProfileDocumentMutationOwnership.MutationSettlement originalSettlement)
        => ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this,
            () => TrySaveUserMutationAsyncProfileDocumentCore5(expected, proposedRules, touchedIds, cancellationToken),
            cancellationToken, originalSettlement);

    private Task<bool> TrySaveUserMutationAsyncProfileDocumentCore5(MailRuleMutationSnapshot? expected,
        IReadOnlyList<MailRuleDefinition> proposedRules, IReadOnlyList<string> touchedIds,
        CancellationToken cancellationToken) =>
        TrySaveMutationCoreAsync(expected, proposedRules, true,
            touchedIds.ToHashSet(StringComparer.Ordinal), null, cancellationToken);

    /// <summary>Only a dedicated Thunderbird importer can introduce future custody.</summary>
    internal Task<bool> TryAppendThunderbirdImportRulesAsync(MailRuleMutationSnapshot? expected,
        IReadOnlyList<MailRuleDefinition> proposedRules, IReadOnlyList<string> newIds,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => TryAppendThunderbirdImportRulesAsyncProfileDocumentCore6(expected, proposedRules, newIds, cancellationToken), cancellationToken);

    private Task<bool> TryAppendThunderbirdImportRulesAsyncProfileDocumentCore6(MailRuleMutationSnapshot? expected,
        IReadOnlyList<MailRuleDefinition> proposedRules, IReadOnlyList<string> newIds,
        CancellationToken cancellationToken) =>
        TrySaveMutationCoreAsync(expected, proposedRules, true, null,
            newIds.ToHashSet(StringComparer.Ordinal), cancellationToken);

    private async Task<bool> TrySaveMutationCoreAsync(MailRuleMutationSnapshot? expected,
        IReadOnlyList<MailRuleDefinition> proposedRules, bool preserveUntouched,
        IReadOnlySet<string>? touchedIds, IReadOnlySet<string>? importedIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(proposedRules);
        if (expected is not null && !ReferenceEquals(expected.Issuer, this))
            throw new InvalidOperationException("The rules snapshot belongs to another service.");
        var captured = CaptureRuleDescriptions(proposedRules);
        // Capture mutable collection/folder backing before scheduling. The
        // SAME original retained operation awaits the full worker transaction,
        // including lease, validation, fingerprint, publication and retirement.
        // Every non-null ID set is freshly owned by the original private
        // user/import adapter above; no caller retains a mutable alias.
        return await Task.Run(() => TrySaveCapturedMutationCoreAsync(expected, captured, preserveUntouched,
            touchedIds, importedIds, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TrySaveCapturedMutationCoreAsync(MailRuleMutationSnapshot? expected,
        IReadOnlyList<MailRuleDefinition> captured, bool preserveUntouched,
        IReadOnlySet<string>? touchedIds, IReadOnlySet<string>? importedIds,
        CancellationToken cancellationToken)
    {
        if (captured.Any(rule => !IsValidRule(rule)))
            throw new InvalidDataException("The proposed rules contain an invalid rule or scope.");
        var ownership = await MailRuleDocumentLease.AcquireAsync(DefaultRulesPath, cancellationToken, this);
        Exception? primary = null;
        var acknowledged = false;
        try
        {
            using var profileDocumentExecution = ownership.EnterProfileExecution();
            var document = await LoadDocumentUnderLeaseAsync(cancellationToken);
            if (document is null ? expected is not null : expected is null)
                return false;
            if (document is not null)
            {
                var current = CaptureMutationSnapshot(document);
                if (!string.Equals(current.Generation, expected!.Generation, StringComparison.Ordinal) ||
                    !string.Equals(current.Fingerprint, expected.Fingerprint, StringComparison.Ordinal))
                    return false;
            }
            var replacementRules = ApplyRuleCustody(document?.Rules ?? [], captured,
                preserveUntouched, touchedIds, importedIds);
            cancellationToken.ThrowIfCancellationRequested();
            var replacement = new MailRuleDocument(CurrentSchemaVersion, DateTimeOffset.UtcNow, replacementRules)
            { Generation = Guid.NewGuid().ToString("N") };
            _ = FingerprintRuleDocument(replacement, MaximumRulesFileBytes);
            await rulesFileStore.SaveAsync(replacement, AppJsonSerializer.TypeInfo<MailRuleDocument>(JsonOptions),
                cancellationToken, MaximumRulesFileBytes);
            acknowledged = true;
            return true;
        }
        catch (Exception error) { primary = error; throw; }
        finally { await DisposeRuleOwnershipAsync(ownership, primary, acknowledged); }
    }

    private static IReadOnlyList<MailRuleDefinition> ApplyRuleCustody(
        IReadOnlyList<MailRuleDefinition> current, IReadOnlyList<MailRuleDefinition> proposed,
        bool preserveUntouched, IReadOnlySet<string>? touchedIds, IReadOnlySet<string>? importedIds)
    {
        var oldById = current.GroupBy(rule => rule.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var proposedIds = new HashSet<string>(StringComparer.Ordinal);
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        if (importedIds is not null)
        {
            // Import is append-only. It cannot silently rewrite or replace an
            // existing rule in the same publication that grants new custody.
            if (importedIds.Count == 0 || proposed.Count != current.Count + importedIds.Count)
                throw new InvalidDataException("The Thunderbird rule append has an invalid candidate set.");
            for (var i = 0; i < current.Count; i++)
                if (!SameRawRuleFields(current[i], proposed[i]) ||
                    current[i].ThunderbirdImportCreationToken != proposed[i].ThunderbirdImportCreationToken ||
                    current[i].ThunderbirdImportCustody != proposed[i].ThunderbirdImportCustody)
                    throw new InvalidDataException("The Thunderbird rule append changed an existing row.");
            if (current.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count() != current.Count)
                throw new InvalidDataException("The Thunderbird rule append has ambiguous existing identities.");
        }
        var result = new MailRuleDefinition[proposed.Count];
        for (var i = 0; i < proposed.Count; i++)
        {
            var candidate = proposed[i];
            if (candidate.MatchField == MailRuleMatchField.ExactFutureListId && candidate.IsEnabled &&
                (!oldById.TryGetValue(candidate.Id, out var futureRows) || futureRows.Length != 1 ||
                 !futureRows[0].IsEnabled || !SameFutureOperationalDefinition(futureRows[0], candidate)))
                throw new InvalidDataException("Future-list activation requires its original reviewed publication owner.");
            if (!proposedIds.Add(candidate.Id) &&
                (candidate.ThunderbirdImportCreationToken is not null || importedIds is not null))
                throw new InvalidDataException("The rule publication has duplicate custody identities.");
            if (oldById.TryGetValue(candidate.Id, out var oldRows))
            {
                // Ambiguous existing IDs can never preserve custody. The old
                // token remains for audit but the bit is permanently revoked.
                var old = oldRows.Length == 1 ? oldRows[0] : null;
                var keep = old is { ThunderbirdImportCustody: true } && preserveUntouched &&
                    (touchedIds is null || !touchedIds.Contains(candidate.Id)) &&
                    SameRawRuleFields(old, candidate) &&
                    old.ThunderbirdImportCreationToken == candidate.ThunderbirdImportCreationToken;
                result[i] = candidate with
                {
                    ThunderbirdImportCreationToken = old?.ThunderbirdImportCreationToken,
                    ThunderbirdImportCustody = keep
                };
            }
            else if (importedIds is not null && importedIds.Contains(candidate.Id))
            {
                if (i < current.Count || !candidate.ThunderbirdImportCustody ||
                    candidate.ThunderbirdImportCreationToken is null ||
                    candidate.ThunderbirdImportRunFingerprint is null ||
                    candidate.MatchAccountId is null || candidate.MatchFolderIds is null)
                    throw new InvalidDataException("The new Thunderbird rule lacks its creation custody.");
                result[i] = candidate;
            }
            else
            {
                result[i] = candidate with
                {
                    ThunderbirdImportCreationToken = null,
                    ThunderbirdImportCustody = false
                };
            }
            if (result[i].ThunderbirdImportCreationToken is { } token && !tokens.Add(token))
                throw new InvalidDataException("The rule publication reused a Thunderbird creation token.");
        }
        if (importedIds is not null && !importedIds.SetEquals(result.Skip(current.Count).Select(rule => rule.Id)))
            throw new InvalidDataException("The Thunderbird rule append candidate IDs changed.");
        return Array.AsReadOnly(result);
    }

    private static bool SameRawRuleFields(MailRuleDefinition left, MailRuleDefinition right) =>
        MailRuleRawDescriptions.SameRawFields(left, right);

    /// <summary>
    /// Returns null for a changed/absent document. A caller must dispose the
    /// returned lease; do not hold it across user interaction or call Load/Save
    /// reentrantly. The rule Apply path selects this for one message plan.
    /// </summary>
    public async Task<MailRuleDocumentAdmission?> AcquireDocumentAdmissionAsync(
        MailRuleDocumentSnapshot expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (!ReferenceEquals(expected.Issuer, this))
            throw new InvalidOperationException("The rules snapshot belongs to another service.");
        return await Task.Run(() => AcquireDocumentAdmissionCoreAsync(expected, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private async Task<MailRuleDocumentAdmission?> AcquireDocumentAdmissionCoreAsync(
        MailRuleDocumentSnapshot expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (!ReferenceEquals(expected.Issuer, this))
            throw new InvalidOperationException("The rules snapshot belongs to another service.");
        MailRuleDocumentLease? ownership = await MailRuleDocumentLease.AcquireAsync(DefaultRulesPath, cancellationToken, this);
        Exception? primary = null;
        try
        {
            var exactOwnership = ownership;
            return await exactOwnership.RunRetainedAsync<MailRuleDocumentAdmission?>(async () =>
            {
                var document = await LoadDocumentUnderLeaseAsync(cancellationToken);
                if (document is null) return null;
                var current = CaptureRuleAdmissionSnapshot(document);
                if (current.Generation != expected.Generation || current.Fingerprint != expected.Fingerprint)
                    return null;
                cancellationToken.ThrowIfCancellationRequested();
                var admission = new MailRuleDocumentAdmission(this, current, exactOwnership);
                ownership = null; // Transfer only after construction succeeded.
                return admission;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) { primary = error; throw; }
        finally { if (ownership is not null) await DisposeRuleOwnershipAsync(ownership, primary); }
    }

    private async Task<MailRuleDocument?> LoadDocumentUnderLeaseAsync(CancellationToken ct,bool publishUpgrade=true)
    {
        var needsEncryption = false;
        var rawSchema = new RuleDocumentRawSchema();
        var document = await rulesFileStore.LoadAsync(
            AppJsonSerializer.TypeInfo<MailRuleDocument>(JsonOptions),
            value => IsSupportedDocument(value) && rawSchema.Supports(value.SchemaVersion),
            legacyMigration: (_, _) => { needsEncryption = true; return Task.CompletedTask; },
            cancellationToken: ct, maximumFileBytes: MaximumRulesFileBytes,
            rawJsonValidator: rawSchema.Observe);
        if (document is null) return null;
        if(!publishUpgrade) return document; // Explicit future REVIEW is read-only; original default remains true.
        if (document.SchemaVersion < CurrentSchemaVersion)
        {
            // Preserve every stored rule value/order, including blank names/IDs
            // and null versus empty scopes. Normalization remains presentation or
            // explicit Save behavior, not an implicit migration rewrite policy.
            document = document with
            {
                SchemaVersion = CurrentSchemaVersion,
                Generation = Guid.NewGuid().ToString("N"),
                Rules = Array.AsReadOnly(document.Rules.Select(rule => rule with
                {
                    MatchFolderIds = rule.MatchFolderIds is null ? null : Array.AsReadOnly(rule.MatchFolderIds.ToArray())
                }).ToArray())
            };
            needsEncryption = true;
        }
        if (needsEncryption)
            await rulesFileStore.SaveAsync(document, AppJsonSerializer.TypeInfo<MailRuleDocument>(JsonOptions),
                ct, MaximumRulesFileBytes);
        return document;
    }

    private MailRuleDocumentSnapshot CaptureRuleAdmissionSnapshot(MailRuleDocument document)
    {
        if (!IsSupportedDocument(document) || document.SchemaVersion != CurrentSchemaVersion ||
            document.Rules.Count > MaximumAdmissionRules)
            throw new InvalidDataException("The rules document cannot be admitted under the supported policy.");
        if(!HasUniqueRuleAdmissionIdentities(document.Rules))
            throw new InvalidDataException("Rules admission requires unique existing rule identities.");
        var fingerprint = FingerprintRuleDocument(document);
        var rules = Array.AsReadOnly(Normalize(document.Rules).ToArray());
        return new(this, document.Generation!, fingerprint, rules);
    }

    private static bool HasUniqueRuleAdmissionIdentities(IReadOnlyList<MailRuleDefinition> rules)
    {
        // The SAME original predicate serves live admission and readonly future
        // review. No hidden ID generation, rewriting or second normalization.
        var ids=new HashSet<string>(StringComparer.Ordinal);
        foreach(var rule in rules)
            if(string.IsNullOrWhiteSpace(rule.Id) || !ids.Add(rule.Id))return false;
        return true;
    }

    private MailRuleMutationSnapshot CaptureMutationSnapshot(MailRuleDocument document)
    {
        if (!IsSupportedDocument(document) || document.SchemaVersion != CurrentSchemaVersion ||
            !IsRuleGeneration(document.Generation))
            throw new InvalidDataException("The rules document cannot be conditionally edited.");
        var rules = Array.AsReadOnly(document.Rules.Select(rule => rule with
        {
            MatchFolderIds = rule.MatchFolderIds is null ? null : Array.AsReadOnly(rule.MatchFolderIds.ToArray())
        }).ToArray());
        return new(this, document.Generation!, FingerprintRuleDocument(document, MaximumRulesFileBytes), rules);
    }

    private static bool IsRuleGeneration(string? value) =>
        Guid.TryParseExact(value, "N", out var generation) && generation != Guid.Empty && generation.ToString("N") == value;

    // Canonical, bounded whole-document encoding, not the historical per-rule
    // import fingerprint. Covers raw order, disabled/hidden rules, every known
    // semantic field, null/empty distinctions, schema, generation and export time.
    // No delimiter concatenation, culture-dependent sorting or replacement UTF-8.
    private static string FingerprintRuleDocument(MailRuleDocument document,
        int maximumBytes = MaximumAdmissionFingerprintBytes)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                return FingerprintRuleDocumentWithOwnedBuffers(document, maximumBytes, buffers);
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var utf8 = new UTF8Encoding(false, true);
        var remaining = maximumBytes;
        void Integer(int value)
        {
            if (remaining < 4) throw new InvalidDataException("The rules fingerprint exceeds its supported size.");
            remaining -= 4;
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            hash.AppendData(bytes);
        }
        void Text(string? value)
        {
            if (value is null) { Integer(-1); return; }
            var count = utf8.GetByteCount(value);
            Integer(count);
            if (count > remaining) throw new InvalidDataException("The rules fingerprint exceeds its supported size.");
            remaining -= count;
            var bytes = utf8.GetBytes(value);
            try { hash.AppendData(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        AppendRuleDocumentFingerprint(document, Integer, Text);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static async Task DisposeRuleOwnershipAsync(MailRuleDocumentLease ownership, Exception? primary,
        bool acknowledgedWrite = false)
    {
        if (primary is not null) ownership.RecordBodyFailure(primary);
        try { await ownership.DisposeAsync(); }
        catch (Exception error)
        {
            // Never mask a primary read/write failure or turn an acknowledged
            // encrypted publication into a false no-write result. A thrown Save
            // before acknowledgement remains uncertain and must be re-read.
            if (primary is null && !acknowledgedWrite) ExceptionDispatchInfo.Capture(error).Throw();
        }
    }
    private static string FingerprintRuleDocumentWithOwnedBuffers(
        MailRuleDocument document, int maximumBytes, ProfileDocumentBufferScope buffers)
    {
        using var hashOwner = ProfileDocumentPhysicalScope<IncrementalHash>.Acquire(() => IncrementalHash.CreateHash(HashAlgorithmName.SHA256));
        var hash = hashOwner.Actual;
        try
        {
            var utf8 = new UTF8Encoding(false, true);
            var remaining = maximumBytes;
            void Integer(int value)
            {
                if (remaining < 4) throw new InvalidDataException("The rules fingerprint exceeds its supported size.");
                remaining -= 4;
                Span<byte> bytes = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
                hash.AppendData(bytes);
            }
            void Text(string? value)
            {
                if (value is null) { Integer(-1); return; }
                var count = utf8.GetByteCount(value);
                Integer(count);
                if (count > remaining) throw new InvalidDataException("The rules fingerprint exceeds its supported size.");
                remaining -= count;
                var bytes = buffers.Produce(() => utf8.GetBytes(value));
                try { hash.AppendData(bytes); }
                catch (Exception error) { buffers.RecordBodyFailure(error); throw; }
                finally { buffers.Clear(bytes); }
            }
            AppendRuleDocumentFingerprint(document, Integer, Text);
            return Convert.ToHexStringLower(buffers.Produce(() => hash.GetHashAndReset()));
        }
        catch (Exception error) { hashOwner.RecordBodyFailure(error); buffers.RecordBodyFailure(error); throw; }
    }

}
