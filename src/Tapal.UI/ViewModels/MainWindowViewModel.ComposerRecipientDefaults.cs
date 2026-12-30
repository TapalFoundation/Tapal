// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Core.Localization;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed record ComposerRecipientReviewItem(string Field, string Address, string Origin, bool IsInvalid, string Validation);

public sealed partial class MainWindowViewModel
{
    private int composerRecipientDefaultsMutationDepth;
    private bool composerRecipientReviewPublishing;
    private long composerRecipientReviewPublicationRevision;
    private bool composerRecipientReviewNoticeDebt;
    private (long Epoch, string RecoveryId, long EditRevision, long IdentityIntent,
        ComposerIdentityViewModel? Identity, object Locale, long Language)? composerRecipientReviewReceipt;
    private delegate bool ComposerDefaultsFieldSetter(string property, string value, Func<string, Func<bool>, bool> setter);

    private static bool SameRecipientDefaultsSource(ComposerRecipientDefaultsState state, ComposerIdentityViewModel identity) =>
        state.AccountId == identity.AccountId && state.AccountIncarnationId == identity.AccountIncarnationId &&
        state.IdentityId == identity.Id && state.IdentityIncarnationId == identity.RecipientDefaults?.IdentityIncarnationId &&
        state.DefaultsRevision == identity.RecipientDefaults?.Revision;

    public bool IsComposerRecipientDefaultsHeld => Volatile.Read(ref composerRecipientDefaultsMutationDepth) != 0 ||
        Composer.CaptureRecipientDefaults() is not { } state || state.RequiresReview ||
        SelectedComposerIdentity is not { } identity || !SameRecipientDefaultsSource(state, identity) ||
        identity.RecipientDefaultsUnavailable && !state.DefaultsSuppressed;

    private ComposerRecipientDefaultsState RecipientDefaultsState(ComposerIdentityViewModel? identity,
        string ccBase, string ccApplied, string bccBase, string bccApplied, bool held, bool suppressed = false) =>
        new(1, identity?.AccountId, identity?.AccountIncarnationId, identity?.Id,
            identity?.RecipientDefaults?.IdentityIncarnationId, identity?.RecipientDefaults?.Revision,
            ccBase, ccApplied, bccBase, bccApplied, false, false, held, suppressed);

    private ComposerRecipientDefaultsState CaptureComposerRecipientDefaults() => Composer.CaptureRecipientDefaults() ??
        ComposerRecipientDefaultsState.Unproven(Composer.Cc, Composer.Bcc);

    private bool TryAppendRecipientDefaults(string raw, string defaults, HashSet<string> seen,
        ref int characters, ref int count, out string result)
    {
        // Raw manual spelling, delimiters and malformed input survive. Reserve
        // from the SAME original recipient bounds before concatenating once.
        var added = new List<string>();
        foreach (var value in SplitAdmittedComposerAddresses(defaults))
        {
            if (!IsValidComposerRecipient(value)) { result = raw; return false; }
            if (!seen.Add(new System.Net.Mail.MailAddress(value).Address)) continue;
            var separator = raw.Length != 0 || added.Count != 0 ? 1 : 0;
            if (count >= DraftRequestCapture.MaximumRecipients ||
                value.Length > DraftRequestCapture.MaximumTextCharacters - characters - separator)
            { result = raw; return false; }
            characters += separator + value.Length; count++;
            added.Add(value);
        }
        result = added.Count == 0 ? raw : raw + (raw.Length == 0 ? string.Empty : "\n") + string.Join("\n", added);
        return true;
    }

    private ComposerRecipientDefaultsState BuildAppliedRecipientDefaults(ComposerIdentityViewModel identity,
        string ccBase, string bccBase)
    {
        var held = RecipientDefaultsState(identity, ccBase, ccBase, bccBase, bccBase, held: true);
        if (identity.RecipientDefaultsUnavailable) return held;
        var characters = 0; var count = 0;
        if (!AdmitComposerRecipientField(Composer.To, ref characters, ref count) ||
            !AdmitComposerRecipientField(ccBase, ref characters, ref count) ||
            !AdmitComposerRecipientField(bccBase, ref characters, ref count)) return held;
        var defaults = identity.RecipientDefaults;
        if (defaults is not null && !MailRecipientInput.AreValidDefaults(defaults.Cc, defaults.Bcc)) return held;
        if (defaults is null) return held with { RequiresReview = false };
        var seen = SplitAdmittedComposerAddresses(Composer.To)
            .Concat(SplitAdmittedComposerAddresses(ccBase)).Concat(SplitAdmittedComposerAddresses(bccBase))
            .Where(IsValidComposerRecipient).Select(value => new System.Net.Mail.MailAddress(value).Address)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!TryAppendRecipientDefaults(ccBase, defaults.Cc, seen, ref characters, ref count, out var cc) ||
            !TryAppendRecipientDefaults(bccBase, defaults.Bcc, seen, ref characters, ref count, out var bcc)) return held;
        return RecipientDefaultsState(identity, ccBase, cc, bccBase, bcc, held: false);
    }

    private bool SetRecipientDefaultsField(string property, string value, Func<string, Func<bool>, bool> setter,
        Func<bool> owns, Action reserveEdit)
    {
        if (!owns() || forwardComposerMutationExpectation is not null) return false;
        reserveEdit();
        var expectation = ForwardComposerMutationExpectation.Field(property, value);
        forwardComposerMutationExpectation = expectation;
        try { return setter(value, owns) && owns(); }
        finally { if (ReferenceEquals(forwardComposerMutationExpectation, expectation)) forwardComposerMutationExpectation = null; }
    }

    private bool SetPreparedRecipientDefaults(ComposerRecipientDefaultsState? state,
        Func<bool> owns, Action reserveEdit, bool observedSource = true)
    {
        if (!owns() || forwardComposerMutationExpectation is not null) return false;
        reserveEdit();
        var expectation = ForwardComposerMutationExpectation.RecipientDefaults(state);
        forwardComposerMutationExpectation = expectation;
        try { return Composer.TrySetRecipientDefaultsOwned(state, owns, observedSource) && owns(); }
        finally { if (ReferenceEquals(forwardComposerMutationExpectation, expectation)) forwardComposerMutationExpectation = null; }
    }

    private bool ApplyPreparedComposerRecipientDefaults(ComposerIdentityViewModel identity, Func<bool> owns,
        ComposerDefaultsFieldSetter setField, Action reserveEdit)
    {
        if (!owns()) return false;
        var proposed = BuildAppliedRecipientDefaults(identity, Composer.Cc, Composer.Bcc);
        return PublishPreparedRecipientDefaults(proposed, owns, setField, reserveEdit);
    }

    private bool PublishPreparedRecipientDefaults(ComposerRecipientDefaultsState proposed, Func<bool> owns,
        ComposerDefaultsFieldSetter setField, Action reserveEdit)
    {
        Interlocked.Increment(ref composerRecipientDefaultsMutationDepth);
        try
        {
            // Refusal keeps the real current fields and useful prior lineage.
            // An unfittable preview must never publish a raw-only replacement.
            if (proposed.RequiresReview)
            {
                var previous = Composer.CaptureRecipientDefaults();
                if (!SetPreparedRecipientDefaults((previous ?? proposed) with { RequiresReview = true }, owns, reserveEdit,
                        previous is null || Composer.HasObservedRecipientDefaultsSource)) return false;
            }
            else
            {
                // A partial publication is retained as held before field callbacks.
                if (!SetPreparedRecipientDefaults(proposed with { RequiresReview = true }, owns, reserveEdit) ||
                    !setField(nameof(ComposeDraftViewModel.Cc), proposed.CcApplied, Composer.TrySetCcOwned) ||
                    !setField(nameof(ComposeDraftViewModel.Bcc), proposed.BccApplied,
                        (value, current) => Composer.TrySetRecoveryField(nameof(ComposeDraftViewModel.Bcc), value, current)) ||
                    !SetPreparedRecipientDefaults(proposed, owns, reserveEdit)) return false;
            }
        }
        finally { Interlocked.Decrement(ref composerRecipientDefaultsMutationDepth); }
        if (!owns()) return false;
        NotifyComposerReadinessChanged(owns);
        return owns();
    }

    private bool ApplyComposerRecipientDefaultsSelection(ComposerIdentityViewModel identity, Func<bool> continuation)
    {
        var previous = Composer.CaptureRecipientDefaults();
        if (previous is not null && SameRecipientDefaultsSource(previous, identity) && !previous.RequiresReview) return continuation();
        var epoch = composerRecoveryEpoch; var recoveryId = composerRecoveryId;
        var identityIntent = Interlocked.Read(ref selectedComposerIdentityIntentRevision);
        var expectedEdit = Composer.EditRevision;
        bool Owns() => continuation() && IsComposerEditable && epoch == composerRecoveryEpoch && recoveryId == composerRecoveryId &&
            ReferenceEquals(SelectedComposerIdentity, identity) &&
            Interlocked.Read(ref selectedComposerIdentityIntentRevision) == identityIntent && Composer.EditRevision == expectedEdit;
        bool SetField(string property, string value, Func<string, Func<bool>, bool> setter) =>
            SetRecipientDefaultsField(property, value, setter, Owns, () => expectedEdit = checked(expectedEdit + 1));
        if (previous is not null)
        {
            // An explicit switch and a background fallback both keep the old
            // raw tuple. Only the visible Keep/Replace decision changes its
            // sender-bound defaults; a removed alias cannot silently retarget it.
            return SetPreparedRecipientDefaults(previous with { RequiresReview = true }, Owns,
                () => expectedEdit = checked(expectedEdit + 1), Composer.HasObservedRecipientDefaultsSource);
        }
        var proposed = BuildAppliedRecipientDefaults(identity, Composer.Cc, Composer.Bcc);
        return PublishPreparedRecipientDefaults(proposed, Owns, SetField, () => expectedEdit = checked(expectedEdit + 1));
    }

    private ComposerRecipientDefaultsState BuildExplicitRecipientDefaults(ComposerIdentityViewModel identity)
    {
        var previous = Composer.CaptureRecipientDefaults();
        var observed = Composer.HasObservedRecipientDefaultsSource;
        // Only this editor's observed, untouched contribution can be replaced.
        // Copied claims and edited raw fields are retained exactly as manual data.
        return BuildAppliedRecipientDefaults(identity,
            observed && previous is { CcEdited: false } && Composer.Cc == previous.CcApplied ? previous.CcBase : Composer.Cc,
            observed && previous is { BccEdited: false } && Composer.Bcc == previous.BccApplied ? previous.BccBase : Composer.Bcc);
    }
    public string ComposerRecipientDefaultsApplyLabel => RecipientDefaultsText(
        Composer.HasObservedRecipientDefaultsSource && Composer.CaptureRecipientDefaults() is { } state &&
        (!state.CcEdited && state.CcBase != state.CcApplied || !state.BccEdited && state.BccBase != state.BccApplied)
            ? "replace-to-draft" : "apply-to-draft");

    public bool CanResolveComposerRecipientDefaults => IsComposerEditable &&
        Volatile.Read(ref replyPreparationMutationDepth) == 0 &&
        Volatile.Read(ref composerRecipientDefaultsMutationDepth) == 0 &&
        SelectedComposerIdentity is { CanSend: true } &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor);
    public bool CanApplyComposerRecipientDefaults => CanResolveComposerRecipientDefaults &&
        SelectedComposerIdentity is { RecipientDefaultsUnavailable: false } && ComposerRecipientDefaultsPreview is { RequiresReview: false };

    [RelayCommand(CanExecute = nameof(CanResolveComposerRecipientDefaults))]
    private Task KeepComposerRecipientsAsync() => StartCalendarEditMutationOwned(() => ResolveComposerRecipientDefaultsAsync(apply: false));
    [RelayCommand(CanExecute = nameof(CanApplyComposerRecipientDefaults))]
    private Task ApplyComposerRecipientDefaultsAsync() => StartCalendarEditMutationOwned(() => ResolveComposerRecipientDefaultsAsync(apply: true));

    private async Task ResolveComposerRecipientDefaultsAsync(bool apply)
    {
        if (!CanResolveComposerRecipientDefaults || apply && !CanApplyComposerRecipientDefaults) return;
        // A changed/equal/ABA input or failed notice revokes the old preview.
        // Refresh it without applying; only a subsequent current decision acts.
        if (!IsComposerRecipientReviewCurrent())
        {
            _ = RefreshComposerRecipientReview();
            return;
        }
        var identity = SelectedComposerIdentity!; var identityIntent = Interlocked.Read(ref selectedComposerIdentityIntentRevision);
        var epoch = composerRecoveryEpoch; var recoveryId = composerRecoveryId;
        var expectedEdit = Composer.EditRevision;
        bool SameDraft() => !disposed && epoch == composerRecoveryEpoch && recoveryId == composerRecoveryId;
        bool Owns() => SameDraft() && IsComposerEditable && ReferenceEquals(SelectedComposerIdentity, identity) &&
            Interlocked.Read(ref selectedComposerIdentityIntentRevision) == identityIntent && Composer.EditRevision == expectedEdit;
        bool SetField(string property, string value, Func<string, Func<bool>, bool> setter) =>
            SetRecipientDefaultsField(property, value, setter, Owns, () => expectedEdit = checked(expectedEdit + 1));
        // Keep is explicit manual ownership. Apply keeps every edited/raw byte
        // and appends selected defaults; untouched old owned fields may be replaced.
        var proposed = apply ? BuildExplicitRecipientDefaults(identity)
            : RecipientDefaultsState(identity, Composer.Cc, Composer.Cc, Composer.Bcc, Composer.Bcc, held: false, suppressed: true);
        Exception? first = null;
        var suppression = BeginComposerRecoverySaveSuppression();
        try
        {
            _ = PublishPreparedRecipientDefaults(proposed, Owns, SetField, () => expectedEdit = checked(expectedEdit + 1));
        }
        catch (Exception error) { first = error; }
        finally
        {
            EndComposerRecoverySaveSuppression(suppression);
            if (SameDraft())
            {
                try { await PersistComposerRecoveryAsync(CancellationToken.None); }
                catch (Exception cleanup) { first ??= cleanup; }
            }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private IReadOnlyList<ComposerRecipientReviewItem> composerRecipientReviewItems = [];
    private IReadOnlyList<LocalizedText> composerRecipientReviewSummary = [];
    private string composerRecipientReviewSummaryName = string.Empty;
    private string? recipientReviewTo, recipientReviewCc, recipientReviewBcc;
    private ComposerRecipientDefaultsState? recipientReviewState;
    private ComposerIdentityViewModel? recipientReviewIdentity;
    private object? recipientReviewLocale;
    private long recipientReviewCcRevision = -1, recipientReviewBccRevision = -1, recipientReviewLanguage = -1;
    private bool recipientReviewObserved, recipientReviewCached;
    private ComposerRecipientDefaultsState? recipientReviewProposed;

    public IReadOnlyList<LocalizedText> ComposerRecipientReviewSummary
    {
        get { _ = ComposerRecipientReviewItems; return composerRecipientReviewSummary; }
    }
    public string ComposerRecipientReviewSummaryName
    {
        get { _ = ComposerRecipientReviewItems; return composerRecipientReviewSummaryName; }
    }

    public IReadOnlyList<ComposerRecipientReviewItem> ComposerRecipientReviewItems
    {
        get
        {
            var original = Composer.RecipientDefaults; var observed = Composer.HasObservedRecipientDefaultsSource;
            var to = Composer.To; var cc = Composer.Cc; var bcc = Composer.Bcc;
            var ccRevision = Composer.CcEditRevision; var bccRevision = Composer.BccEditRevision;
            var language = LocalizationCaptionRevision; var locale = ShellLocalization; var identity = SelectedComposerIdentity;
            // Body/subject typing does not parse or rebuild an unchanged recipient
            // projection. Equal/ABA Cc/Bcc attempts still change the real revisions.
            if (recipientReviewCached && to == recipientReviewTo && cc == recipientReviewCc && bcc == recipientReviewBcc &&
                ccRevision == recipientReviewCcRevision && bccRevision == recipientReviewBccRevision &&
                ReferenceEquals(original, recipientReviewState) && observed == recipientReviewObserved &&
                ReferenceEquals(identity, recipientReviewIdentity) && ReferenceEquals(locale, recipientReviewLocale) &&
                language == recipientReviewLanguage) return composerRecipientReviewItems;
            recipientReviewCached = false;
            void Retain(IReadOnlyList<ComposerRecipientReviewItem> items, ComposerRecipientDefaultsState? proposed, int? admittedCount)
            {
                // Derive this bounded display once from the SAME current row cohort.
                // The nullable count distinguishes unavailable input from an admitted zero.
                var summary = new List<LocalizedText>();
                var available = admittedCount is not null;
                static bool CanShow(LocalizedText value) => value.IsAvailable &&
                    (value.Fallback & LocalizationFallback.InvalidTemplate) == 0;
                LocalizedText EntryCount(int count) => locale.Composition.ResolvePlural(
                    locale.ApplicationNamespaceId, "mail.recipient-defaults.entry-count", count).Value;
                if (admittedCount is { } count)
                {
                    var entries = EntryCount(count);
                    var title = locale.Format("mail.recipient-defaults.summary-count", [entries.Text]);
                    available = CanShow(entries) && CanShow(title);
                    if (available) summary.Add(title);
                    if (available)
                    {
                        foreach (var origin in items.GroupBy(item => item.Origin, StringComparer.Ordinal))
                        {
                            var originEntries = EntryCount(origin.Count());
                            var caption = locale.Format("mail.recipient-defaults.summary-origin", [origin.Key, originEntries.Text]);
                            if (!CanShow(originEntries) || !CanShow(caption)) { available = false; break; }
                            summary.Add(caption);
                        }
                    }
                }
                if (!available)
                {
                    summary.Clear();
                    summary.Add(locale["mail.recipient-defaults.summary-unavailable"]);
                }
                var retainedSummary = summary.AsReadOnly();
                var summaryName = string.Join(" · ", retainedSummary.Select(part => part.Text));
                composerRecipientReviewItems = items; recipientReviewProposed = proposed;
                composerRecipientReviewSummary = retainedSummary; composerRecipientReviewSummaryName = summaryName;
                recipientReviewTo = to; recipientReviewCc = cc; recipientReviewBcc = bcc;
                recipientReviewCcRevision = ccRevision; recipientReviewBccRevision = bccRevision;
                recipientReviewState = original; recipientReviewObserved = observed; recipientReviewIdentity = identity;
                recipientReviewLocale = locale; recipientReviewLanguage = language;
                recipientReviewCached = true;
            }
            if (!TryAdmitComposerRecipientInput(out var admittedCount)) { Retain([], null, null); return composerRecipientReviewItems; }
            var state = Composer.CaptureRecipientDefaults();
            var result = new List<ComposerRecipientReviewItem>();
            var previousAutomatic = state is not null && (state.RequiresReview || identity is null || !SameRecipientDefaultsSource(state, identity));
            void Add(string fieldName, string raw, string? capturedBase, bool edited)
            {
                // Unreviewed restored claims describe saved data, never current
                // ownership. Address equality after edits grants no provenance.
                var manualCount = capturedBase is null ? int.MaxValue : SplitAdmittedComposerAddresses(capturedBase).Count;
                var index = 0;
                foreach (var address in SplitAdmittedComposerAddresses(raw))
                {
                    var automatic = index++ >= manualCount;
                    var origin = !observed ? "saved-origin" : edited ? "edited-origin" : automatic
                        ? previousAutomatic ? "previous-automatic-origin" : "automatic-origin" : "draft-origin";
                    result.Add(new(RecipientDefaultsText(fieldName), address, RecipientDefaultsText(origin), !IsValidComposerRecipient(address),
                        IsValidComposerRecipient(address) ? string.Empty : RecipientDefaultsText("invalid-recipient")));
                }
            }
            Add("to", Composer.To, null, false);
            Add("cc", Composer.Cc, observed && state is { CcEdited: false, DefaultsSuppressed: false } && Composer.Cc == state.CcApplied ? state.CcBase : null,
                state?.CcEdited == true);
            Add("bcc", Composer.Bcc, observed && state is { BccEdited: false, DefaultsSuppressed: false } && Composer.Bcc == state.BccApplied ? state.BccBase : null,
                state?.BccEdited == true);
            Retain(result.AsReadOnly(), identity is null ? null : BuildExplicitRecipientDefaults(identity), admittedCount);
            return composerRecipientReviewItems;
        }
    }
    public string ComposerRecipientDefaultsPreviewIdentity => SelectedComposerIdentity?.EmailAddress ?? string.Empty;
    private ComposerRecipientDefaultsState? ComposerRecipientDefaultsPreview
    {
        get { _ = ComposerRecipientReviewItems; return recipientReviewProposed; }
    }
    public string ComposerRecipientDefaultsPreviewCc => ComposerRecipientDefaultsPreview is { RequiresReview: false } proposed ? proposed.CcApplied : Composer.Cc;
    public string ComposerRecipientDefaultsPreviewBcc => ComposerRecipientDefaultsPreview is { RequiresReview: false } proposed ? proposed.BccApplied : Composer.Bcc;
    public bool IsComposerRecipientDefaultsUnavailable => ComposerRecipientDefaultsPreview is { RequiresReview: true };
    public string ComposerRecipientDefaultsUnavailableReason => !IsComposerRecipientDefaultsUnavailable ? string.Empty :
        RecipientDefaultsText(SelectedComposerIdentity?.RecipientDefaultsUnavailable == true ? "defaults-unavailable" : "recipient-capacity");
    public string ComposerRecipientDefaultsPreviewLabel => RecipientDefaultsText(ComposerRecipientDefaultsPreview is { RequiresReview: false } ? "preview-result" : "current-recipients");
    private bool IsComposerRecipientReviewCurrent() => !composerRecipientReviewNoticeDebt &&
        composerRecipientReviewReceipt is { } receipt && receipt.Epoch == composerRecoveryEpoch &&
        receipt.RecoveryId == composerRecoveryId && receipt.EditRevision == Composer.EditRevision &&
        receipt.IdentityIntent == Interlocked.Read(ref selectedComposerIdentityIntentRevision) &&
        ReferenceEquals(receipt.Identity, SelectedComposerIdentity) && ReferenceEquals(receipt.Locale, ShellLocalization) &&
        receipt.Language == LocalizationCaptionRevision;

    private bool RefreshComposerRecipientReview()
    {
        if (composerRecipientReviewPublishing || statusPresentationActor is { IsCurrentActor: false }) return false;
        composerRecipientReviewPublishing = true;
        try { return NotifyComposerRecipientDefaults(null); }
        finally { composerRecipientReviewPublishing = false; }
    }

    private bool NotifyComposerRecipientDefaults(Func<bool>? continuation)
    {
        var publication = Interlocked.Increment(ref composerRecipientReviewPublicationRevision);
        composerRecipientReviewNoticeDebt = true;
        var epoch = composerRecoveryEpoch; var recoveryId = composerRecoveryId;
        var edit = Composer.EditRevision; var identity = SelectedComposerIdentity;
        var identityIntent = Interlocked.Read(ref selectedComposerIdentityIntentRevision);
        var language = LocalizationCaptionRevision; var locale = ShellLocalization;
        bool Owns() => !disposed && publication == Interlocked.Read(ref composerRecipientReviewPublicationRevision) && continuation?.Invoke() != false &&
            epoch == composerRecoveryEpoch && recoveryId == composerRecoveryId && edit == Composer.EditRevision &&
            ReferenceEquals(identity, SelectedComposerIdentity) &&
            identityIntent == Interlocked.Read(ref selectedComposerIdentityIntentRevision) && language == LocalizationCaptionRevision && ReferenceEquals(locale, ShellLocalization);
        foreach (var property in new[] { nameof(IsComposerRecipientDefaultsHeld), nameof(ComposerRecipientReviewItems),
            nameof(ComposerRecipientReviewSummary), nameof(ComposerRecipientReviewSummaryName),
            nameof(ComposerRecipientDefaultsPreviewIdentity), nameof(ComposerRecipientDefaultsPreviewCc), nameof(ComposerRecipientDefaultsPreviewBcc),
            nameof(CanResolveComposerRecipientDefaults), nameof(CanApplyComposerRecipientDefaults), nameof(ComposerRecipientDefaultsApplyLabel),
            nameof(IsComposerRecipientDefaultsUnavailable), nameof(ComposerRecipientDefaultsUnavailableReason), nameof(ComposerRecipientDefaultsPreviewLabel) })
        {
            if (!Owns()) return false;
            OnPropertyChanged(property);
        }
        if (!Owns()) return false;
        KeepComposerRecipientsCommand.NotifyCanExecuteChanged();
        if (!Owns()) return false;
        ApplyComposerRecipientDefaultsCommand.NotifyCanExecuteChanged();
        if (!Owns()) return false;
        composerRecipientReviewReceipt = (epoch, recoveryId, edit, identityIntent, identity, locale, language);
        composerRecipientReviewNoticeDebt = false;
        return true;
    }
}
