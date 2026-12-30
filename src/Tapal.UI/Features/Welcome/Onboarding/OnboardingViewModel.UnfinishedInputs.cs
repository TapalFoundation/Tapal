// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.App.ViewModels;

public sealed partial class OnboardingViewModel
{
    private int setupNonSecretIngressDepth;
    private readonly Dictionary<string, NonSecretSetupIngress> setupNonSecretLatest = new(StringComparer.Ordinal);
    private readonly List<NonSecretSetupIngress> setupNonSecretRetained = new();
    internal event Action<NonSecretSetupIngress>? NonSecretSetupRequestStarted;
    internal event Action<NonSecretSetupIngress>? NonSecretSetupRequestFinished;
    internal IReadOnlyCollection<NonSecretSetupIngress> NonSecretLatestRequests => setupNonSecretLatest.Values;
    internal IReadOnlyList<NonSecretSetupIngress> NonSecretRetainedRequests => setupNonSecretRetained;
    internal bool HasNonSecretSetupIngress => setupNonSecretIngressDepth != 0;

    internal sealed class NonSecretSetupIngress(string field, AccountSetupRaw requested, AccountSetupRaw before)
    {
        internal readonly string Field = field;
        internal readonly AccountSetupRaw Requested = requested, Before = before;
        internal AccountSetupRaw After = before;
        internal long Ordinal;
        internal bool Active = true, ReturnObserved, SourceCurrentReturnObserved;
        internal Exception? OriginalFailure, FinalFailure;
        internal AccountSetupRawIngressDescription Describe() => new(Ordinal, Field, Requested, Before, After,
            null, null, null, ReturnObserved, SourceCurrentReturnObserved, OriginalFailure is not null || FinalFailure is not null);
    }

    internal AccountSetupRaw CaptureNonSecretSetupBacking() => new(
        selectedProvider is null ? null : selectedProvider with
        { SupportedAuthentication = selectedProvider.SupportedAuthentication is null ? null! : (MailAuthenticationKind[])selectedProvider.SupportedAuthentication.Clone() },
        selectedProviderChoice is null ? null : new(selectedProviderChoice.ProviderId, selectedProviderChoice.Title,
            selectedProviderChoice.Detail, selectedProviderChoice.Badge, selectedProviderChoice.IsManualSetup),
        selectedAuthenticationKind, displayName, emailAddress, identityName, aliasList, credentialUserName,
        credentialUserNameWasEdited, incomingHost, incomingPort, incomingSecurity, outgoingHost, outgoingPort,
        outgoingSecurity, maxMessagesPerFolder, downloadBodies);

    private static AccountSetupRaw RequestNonSecretField<T>(AccountSetupRaw before, string field, T value) => field switch
    {
        nameof(SelectedProvider) => before with { Provider = value is ProviderProfile p ? p with
            { SupportedAuthentication = p.SupportedAuthentication is null ? null! : (MailAuthenticationKind[])p.SupportedAuthentication.Clone() } : null },
        nameof(SelectedProviderChoice) => before with { ProviderChoice = value is ProviderSetupChoiceViewModel c ?
            new(c.ProviderId, c.Title, c.Detail, c.Badge, c.IsManualSetup) : null },
        nameof(SelectedAuthenticationKind) => before with { Authentication = (MailAuthenticationKind)(object)value! },
        nameof(DisplayName) => before with { DisplayName = (string?)(object?)value },
        nameof(EmailAddress) => before with { EmailAddress = (string?)(object?)value },
        nameof(IdentityName) => before with { IdentityName = (string?)(object?)value },
        nameof(AliasList) => before with { AliasList = (string?)(object?)value },
        nameof(CredentialUserName) => before with { CredentialUserName = (string?)(object?)value },
        nameof(IncomingHost) => before with { IncomingHost = (string?)(object?)value },
        nameof(IncomingPort) => before with { IncomingPort = (string?)(object?)value },
        nameof(IncomingSecurity) => before with { IncomingSecurity = (MailTransportSecurity)(object)value! },
        nameof(OutgoingHost) => before with { OutgoingHost = (string?)(object?)value },
        nameof(OutgoingPort) => before with { OutgoingPort = (string?)(object?)value },
        nameof(OutgoingSecurity) => before with { OutgoingSecurity = (MailTransportSecurity)(object)value! },
        nameof(MaxMessagesPerFolder) => before with { MaxMessagesPerFolder = (int)(object)value! },
        nameof(DownloadBodies) => before with { DownloadBodies = (bool)(object)value! },
        _ => before
    };

    private static bool IsNonSecretSetupField(string name) => AccountSetupUnfinishedWorkContract.IsSetupField(name);

    private bool SetSetupInput<T>(ref T field, T value, string name,
        Func<T, SetupInputEdit, bool>? changed = null, SetupInputEdit? edit = null, bool changesInput = true)
    {
        if (edit is not null || !changesInput || !IsNonSecretSetupField(name))
            return SetSetupInputCore(ref field, value, name, changed, edit, changesInput);
        // The entire new ingress, including equality and before-store callbacks,
        // excludes Connect/recovery capture. It does not include Secret values.
        setupNonSecretIngressDepth++;
        NonSecretSetupIngress? original = null;
        Exception? primary = null;
        try
        {
            var before = CaptureNonSecretSetupBacking();
            original = new(name, RequestNonSecretField(before, name, value), before);
            if (setupNonSecretLatest.TryGetValue(name, out var prior) &&
                (prior.Active || !prior.ReturnObserved || prior.OriginalFailure is not null || prior.FinalFailure is not null))
                setupNonSecretRetained.Add(prior);
            setupNonSecretLatest[name] = original; // Original requested value before any callback.
            NonSecretSetupRequestStarted?.Invoke(original);
            var returned = SetSetupInputCore(ref field, value, name, changed, edit, changesInput);
            original.SourceCurrentReturnObserved = returned;
            original.ReturnObserved = true; // A false source-current return remains a real return.
            return returned;
        }
        catch (Exception failure)
        {
            primary = failure; if (original is not null) original.OriginalFailure ??= failure;
            throw;
        }
        finally
        {
            if (original is not null)
            {
                original.Active = false;
                try { original.After = CaptureNonSecretSetupBacking(); NonSecretSetupRequestFinished?.Invoke(original); }
                catch (Exception failure)
                { original.FinalFailure ??= failure; if (primary is null) primary = failure; }
            }
            setupNonSecretIngressDepth--;
            // Do not publish final enabled state from inside the original core's
            // earlier transition-exit callback while this ingress is still active.
            if (setupNonSecretIngressDepth == 0 && setupInputTransitionDepth == 0)
            {
                try { SetupInputTransitionExited?.Invoke(); }
                catch (Exception failure)
                { if (original is not null) original.FinalFailure ??= failure; if (primary is null) primary = failure; }
            }
            if (original is not null && original.ReturnObserved && original.OriginalFailure is null && original.FinalFailure is null &&
                setupNonSecretLatest.TryGetValue(name, out var latest) && !ReferenceEquals(latest, original))
                setupNonSecretRetained.Remove(original);
            if (primary is not null && original?.OriginalFailure is null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
        }
    }

    internal bool TryRestoreNonSecretSetupBacking(AccountSetupRaw source, Func<bool> owns)
    {
        if (IsSetupInputTransitionActive || !owns()) return false;
        var provider = source.Provider is null ? null : ProviderOptions.SingleOrDefault(candidate =>
            candidate.Id == source.Provider.Id && candidate.DisplayName == source.Provider.DisplayName &&
            candidate.Imap == source.Provider.Imap && candidate.Smtp == source.Provider.Smtp && candidate.Notes == source.Provider.Notes &&
            candidate.SupportedAuthentication.SequenceEqual(source.Provider.SupportedAuthentication ?? Array.Empty<MailAuthenticationKind>()));
        var choice = source.ProviderChoice is null ? null : ProviderChoiceCards.SingleOrDefault(candidate =>
            candidate.ProviderId == source.ProviderChoice.ProviderId && candidate.Title == source.ProviderChoice.Title &&
            candidate.Detail == source.ProviderChoice.Detail && candidate.Badge == source.ProviderChoice.Badge &&
            candidate.IsManualSetup == source.ProviderChoice.IsManualSetup);
        if (provider is null || source.ProviderChoice is not null && choice is null) return false;
        var nextInput = checked(SetupInputRevision + 1); var nextPresentation = checked(SetupPresentationRevision + 1);
        if (!owns()) return false;
        // One callback-free backing commit preserves imported raw ports, username
        // automation intent and the CURRENT secret; it invokes no provider/default setter.
        selectedProvider = provider; selectedProviderChoice = choice; selectedAuthenticationKind = source.Authentication;
        displayName = source.DisplayName!; emailAddress = source.EmailAddress!; identityName = source.IdentityName!;
        aliasList = source.AliasList!; credentialUserName = source.CredentialUserName!;
        credentialUserNameWasEdited = source.CredentialUserNameWasEdited;
        incomingHost = source.IncomingHost!; incomingPort = source.IncomingPort!; incomingSecurity = source.IncomingSecurity;
        outgoingHost = source.OutgoingHost!; outgoingPort = source.OutgoingPort!; outgoingSecurity = source.OutgoingSecurity;
        maxMessagesPerFolder = source.MaxMessagesPerFolder; downloadBodies = source.DownloadBodies;
        Interlocked.Exchange(ref setupInputRevision, nextInput); Interlocked.Exchange(ref setupPresentationRevision, nextPresentation);
        bool Current() => owns() && SetupInputRevision == nextInput && SetupPresentationRevision == nextPresentation;
        foreach (var property in new[] { nameof(SelectedProvider), nameof(SelectedProviderChoice), nameof(SelectedAuthenticationKind),
            nameof(DisplayName), nameof(EmailAddress), nameof(IdentityName), nameof(AliasList), nameof(CredentialUserName),
            nameof(IncomingHost), nameof(IncomingPort), nameof(IncomingSecurity), nameof(OutgoingHost), nameof(OutgoingPort),
            nameof(OutgoingSecurity), nameof(MaxMessagesPerFolder), nameof(DownloadBodies), nameof(HasUsableEmailAddress),
            nameof(IsProviderSelectionVisible), nameof(IsCredentialEntryVisible), nameof(IsSecretEntryVisible), nameof(ConnectAccountLabel) })
        { if (!Current()) return false; OnPropertyChanged(property); }
        if (!Current()) return false;
        return NotifySetupGuideChanged(CaptureSetupInputEdit(Current)) && Current();
    }

    internal void AcknowledgeNonSecretRecoveryDiscard()
    {
        if (HasNonSecretSetupIngress) throw AccountSetupUnfinishedWorkContract.Held();
        setupNonSecretLatest.Clear(); setupNonSecretRetained.Clear();
    }
}
