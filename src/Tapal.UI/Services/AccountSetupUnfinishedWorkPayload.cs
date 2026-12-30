// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using System.Text.Json.Serialization;
using Innvt.Framework.Abstractions.Recovery;
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.App.Services;

// Non-secret descriptions only. No credential reference, token or saved-secret
// name is accepted here. The original password editor remains a separate owner.
internal sealed record AccountSetupRaw(
    [property: JsonRequired] ProviderProfile? Provider,
    [property: JsonRequired] ProviderSetupChoiceDescription? ProviderChoice,
    [property: JsonRequired] MailAuthenticationKind Authentication,
    [property: JsonRequired] string? DisplayName,
    [property: JsonRequired] string? EmailAddress,
    [property: JsonRequired] string? IdentityName,
    [property: JsonRequired] string? AliasList,
    [property: JsonRequired] string? CredentialUserName,
    [property: JsonRequired] bool CredentialUserNameWasEdited,
    [property: JsonRequired] string? IncomingHost,
    [property: JsonRequired] string? IncomingPort,
    [property: JsonRequired] MailTransportSecurity IncomingSecurity,
    [property: JsonRequired] string? OutgoingHost,
    [property: JsonRequired] string? OutgoingPort,
    [property: JsonRequired] MailTransportSecurity OutgoingSecurity,
    [property: JsonRequired] int MaxMessagesPerFolder,
    [property: JsonRequired] bool DownloadBodies);

internal sealed record ProviderSetupChoiceDescription(
    [property: JsonRequired] string? ProviderId,
    [property: JsonRequired] string? Title,
    [property: JsonRequired] string? Detail,
    [property: JsonRequired] string? Badge,
    [property: JsonRequired] bool IsManualSetup);

internal sealed record AccountSetupTransportBaseline(
    [property: JsonRequired] string? AccountId,
    [property: JsonRequired] string? AccountIncarnationId,
    [property: JsonRequired] string? ProviderProfileId,
    [property: JsonRequired] string? DisplayName,
    [property: JsonRequired] string? EmailAddress,
    [property: JsonRequired] string? CredentialUserName,
    [property: JsonRequired] MailServerEndpoint? Incoming,
    [property: JsonRequired] MailServerEndpoint? Outgoing);

internal sealed record AccountSetupTransportRaw(
    [property: JsonRequired] AccountSetupTransportBaseline? Baseline,
    [property: JsonRequired] MailTransportSecurity? IncomingChoice,
    [property: JsonRequired] MailTransportSecurity? OutgoingChoice);

internal sealed record AccountSetupRawIngressDescription(
    [property: JsonRequired] long Ordinal,
    [property: JsonRequired] string Field,
    [property: JsonRequired] AccountSetupRaw? RequestedSetup,
    [property: JsonRequired] AccountSetupRaw? SetupBefore,
    [property: JsonRequired] AccountSetupRaw? SetupAfter,
    [property: JsonRequired] AccountSetupTransportRaw? RequestedTransport,
    [property: JsonRequired] AccountSetupTransportRaw? TransportBefore,
    [property: JsonRequired] AccountSetupTransportRaw? TransportAfter,
    [property: JsonRequired] bool ReturnObserved,
    [property: JsonRequired] bool SourceCurrentReturnObserved,
    [property: JsonRequired] bool FailedUnknown);

internal sealed record AccountSetupSubmittedRequest(
    [property: JsonRequired] string Route,
    [property: JsonRequired] string? AccountId,
    [property: JsonRequired] string? AccountIncarnationId,
    [property: JsonRequired] string? DisplayName,
    [property: JsonRequired] string? EmailAddress,
    [property: JsonRequired] string? Provider,
    [property: JsonRequired] string? UserName,
    [property: JsonRequired] MailServerEndpoint? Incoming,
    [property: JsonRequired] MailServerEndpoint? Outgoing,
    [property: JsonRequired] MailAuthenticationKind? Authentication,
    [property: JsonRequired] MailTransportSecurity? RequestedIncomingSecurity,
    [property: JsonRequired] MailTransportSecurity? RequestedOutgoingSecurity,
    [property: JsonRequired] int? MaxMessagesPerFolder,
    [property: JsonRequired] bool? DownloadBodies);

internal enum AccountSetupOriginalActionKind { Connect = 0, Reconnect = 1, SaveTransport = 2, AuthorizeGmailVacation = 3, AuthorizeGraphVacationRead = 4, AuthorizeGraphVacationConfigure = 5 }
internal sealed record AccountSetupActionDescription(
    [property: JsonRequired] long Ordinal,
    [property: JsonRequired] AccountSetupOriginalActionKind Kind,
    [property: JsonRequired] AccountSetupRaw EntrySetup,
    [property: JsonRequired] AccountSetupTransportRaw EntryTransport,
    [property: JsonRequired] string? AccountId,
    [property: JsonRequired] string? AccountIncarnationId,
    [property: JsonRequired] string? Provider,
    [property: JsonRequired] AccountSetupSubmittedRequest? SubmittedRequest,
    [property: JsonRequired] bool LowerInvocationEntered,
    [property: JsonRequired] bool LowerReturnObserved,
    [property: JsonRequired] bool? Succeeded,
    [property: JsonRequired] bool? ConfigurationOrCredentialUpdated,
    [property: JsonRequired] string? ReturnedAccountId,
    [property: JsonRequired] bool LeaseAcquisitionEntered,
    [property: JsonRequired] bool LeaseAcquisitionReturned,
    [property: JsonRequired] bool BodyReturnObserved,
    [property: JsonRequired] bool LeaseRetirementObserved,
    [property: JsonRequired] bool RefusedBeforeLease,
    [property: JsonRequired] bool FullReturnObserved,
    [property: JsonRequired] bool FailedUnknown);

internal sealed record AccountSetupUnfinishedInput(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] AccountSetupRaw Backing,
    [property: JsonRequired] AccountSetupRaw OriginalBacking,
    [property: JsonRequired] AccountSetupTransportRaw Transport,
    [property: JsonRequired] bool BookkeepingHeld,
    [property: JsonRequired] IReadOnlyList<AccountSetupRawIngressDescription> RawIngress,
    [property: JsonRequired] IReadOnlyList<AccountSetupRawIngressDescription> RetainedRawIngress,
    [property: JsonRequired] IReadOnlyList<AccountSetupActionDescription> Actions);

internal static class AccountSetupUnfinishedWorkContract
{
    internal const int CurrentSchemaVersion = 1; // Legacy/default output remains literal.
    internal const int GmailVacationPurposeSchemaVersion = 2;
    internal const int GraphVacationPurposeSchemaVersion = 3;
    internal static NativeVacationPermissionPurpose? VacationPermissionPurpose(AccountSetupOriginalActionKind kind) => kind switch
    {
        AccountSetupOriginalActionKind.AuthorizeGmailVacation => NativeVacationPermissionPurpose.GmailConfigure,
        AccountSetupOriginalActionKind.AuthorizeGraphVacationRead => NativeVacationPermissionPurpose.GraphRead,
        AccountSetupOriginalActionKind.AuthorizeGraphVacationConfigure => NativeVacationPermissionPurpose.GraphConfigure,
        _ => null
    };
    internal static int MinimumSchema(AccountSetupOriginalActionKind kind) => kind switch
    {
        AccountSetupOriginalActionKind.AuthorizeGraphVacationRead or AccountSetupOriginalActionKind.AuthorizeGraphVacationConfigure => GraphVacationPurposeSchemaVersion,
        AccountSetupOriginalActionKind.AuthorizeGmailVacation => GmailVacationPurposeSchemaVersion,
        _ => CurrentSchemaVersion
    };
    internal const string FileName = "account-setup-unfinished-work.json";
    internal const string CanonicalKey = FileName;
    internal const string EncryptionKeyName = "tapal.account-setup-unfinished-work.key.v1";
    internal const string EncryptionContext = "Tapal.AccountSetupUnfinishedWork.v1";
    internal const int MaximumRawFields = 18, MaximumRetainedIngress = 128, MaximumActions = 128;
    internal const int MaximumTextCharacters = 65_536, MaximumAggregateUtf8Bytes = 524_288;
    internal const int MaximumPayloadBytes = 1_048_576, MaximumEncryptedBytes = 2_097_152;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal static bool IsSetupField(string? field) => field is "SelectedProvider" or "SelectedProviderChoice" or
        "SelectedAuthenticationKind" or "DisplayName" or "EmailAddress" or "IdentityName" or "AliasList" or
        "CredentialUserName" or "IncomingHost" or "IncomingPort" or "IncomingSecurity" or "OutgoingHost" or
        "OutgoingPort" or "OutgoingSecurity" or "MaxMessagesPerFolder" or "DownloadBodies";
    private static bool IsTransportField(string? field) => field is "SelectedAccountImapTransportSecurity" or "SelectedAccountSmtpTransportSecurity";

    internal static bool RequestedSetupFieldMatchesBacking(AccountSetupRawIngressDescription row, AccountSetupRaw actual)
    {
        if (row.RequestedSetup is not { } requested) return false;
        return row.Field switch
        {
            "SelectedProvider" => SameProvider(requested.Provider, actual.Provider),
            "SelectedProviderChoice" => requested.ProviderChoice == actual.ProviderChoice,
            "SelectedAuthenticationKind" => requested.Authentication == actual.Authentication,
            "DisplayName" => requested.DisplayName == actual.DisplayName,
            "EmailAddress" => requested.EmailAddress == actual.EmailAddress,
            "IdentityName" => requested.IdentityName == actual.IdentityName,
            "AliasList" => requested.AliasList == actual.AliasList,
            "CredentialUserName" => requested.CredentialUserName == actual.CredentialUserName,
            "IncomingHost" => requested.IncomingHost == actual.IncomingHost,
            "IncomingPort" => requested.IncomingPort == actual.IncomingPort,
            "IncomingSecurity" => requested.IncomingSecurity == actual.IncomingSecurity,
            "OutgoingHost" => requested.OutgoingHost == actual.OutgoingHost,
            "OutgoingPort" => requested.OutgoingPort == actual.OutgoingPort,
            "OutgoingSecurity" => requested.OutgoingSecurity == actual.OutgoingSecurity,
            "MaxMessagesPerFolder" => requested.MaxMessagesPerFolder == actual.MaxMessagesPerFolder,
            "DownloadBodies" => requested.DownloadBodies == actual.DownloadBodies,
            _ => false
        };
    }
    private static bool SameProvider(ProviderProfile? expected, ProviderProfile? actual) =>
        expected is null ? actual is null : actual is not null && expected.Id == actual.Id && expected.DisplayName == actual.DisplayName &&
        expected.Imap == actual.Imap && expected.Smtp == actual.Smtp && expected.Notes == actual.Notes &&
        (expected.SupportedAuthentication is null ? actual.SupportedAuthentication is null :
            actual.SupportedAuthentication is not null && expected.SupportedAuthentication.SequenceEqual(actual.SupportedAuthentication));
    internal static bool RequestedTransportFieldMatchesBacking(AccountSetupRawIngressDescription row, AccountSetupTransportRaw actual) =>
        row.RequestedTransport is { } requested && (row.Field switch
        {
            "SelectedAccountImapTransportSecurity" => requested.IncomingChoice == actual.IncomingChoice,
            "SelectedAccountSmtpTransportSecurity" => requested.OutgoingChoice == actual.OutgoingChoice,
            _ => false
        });

    internal static AccountSetupTransportBaseline? Describe(StoredImapSmtpAccount? source) => source is null ? null :
        new(source.AccountId, source.AccountIncarnationId, source.ProviderProfileId, source.DisplayName,
            source.EmailAddress, source.CredentialUserName,
            new(source.ImapHost, source.ImapPort, source.ImapSecurity),
            new(source.SmtpHost, source.SmtpPort, source.SmtpSecurity));

    internal static bool HistoricalActionMayBeDiscarded(AccountSetupActionDescription source) =>
        source.FullReturnObserved && !source.FailedUnknown &&
        (!source.LowerInvocationEntered || source.LowerReturnObserved &&
         (source.RefusedBeforeLease || source.LeaseAcquisitionReturned && source.LeaseRetirementObserved));

    internal static FormRecoveryPayload<AccountSetupUnfinishedInput> Capture(FormRecoveryPayload<AccountSetupUnfinishedInput> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Submissions is null || source.Submissions.Count > MaximumActions) throw Held();
        // Graph format is selected by ANY valid new-purpose history, including
        // retained submissions with current legacy/Gmail input. No counters move.
        var minimumSchema = source.ImmutableRawInput?.SchemaVersion == GraphVacationPurposeSchemaVersion
            ? GraphVacationPurposeSchemaVersion : CurrentSchemaVersion;
        for (var i = 0; i < source.Submissions.Count; i++)
            if (source.Submissions[i]?.ImmutableInput?.SchemaVersion == GraphVacationPurposeSchemaVersion)
                minimumSchema = GraphVacationPurposeSchemaVersion;
        var budget = new CaptureBudget();
        var input = CopyInput(source.ImmutableRawInput, budget, minimumSchema);
        var history = new FormSubmittedInput<AccountSetupUnfinishedInput>[source.Submissions.Count];
        for (var i = 0; i < history.Length; i++)
        {
            var original = source.Submissions[i];
            history[i] = new(CopyInput(original.ImmutableInput, budget), original.HistoricalInputVersion,
                original.HistoricalActionOrdinal, original.Description);
        }
        return new(input, source.HistoricalInputVersion, source.HistoricalSubmissionVersion, Array.AsReadOnly(history));
    }

    internal static AccountSetupRaw CopyRaw(AccountSetupRaw source)
    {
        var budget = new CaptureBudget(); return CopyRaw(source, budget);
    }

    private static AccountSetupUnfinishedInput CopyInput(AccountSetupUnfinishedInput source, CaptureBudget budget, int minimumSchema = CurrentSchemaVersion)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (minimumSchema is not (CurrentSchemaVersion or GraphVacationPurposeSchemaVersion) ||
            source.SchemaVersion is not (CurrentSchemaVersion or GmailVacationPurposeSchemaVersion or GraphVacationPurposeSchemaVersion) || source.RawIngress is null || source.RetainedRawIngress is null ||
            source.Actions is null || source.RawIngress.Count > MaximumRawFields ||
            source.RetainedRawIngress.Count > MaximumRetainedIngress || source.Actions.Count > MaximumActions) throw Held();
        var input = CopyRaw(source.Backing, budget); var original = CopyRaw(source.OriginalBacking, budget);
        Transport(source.Transport, budget);
        var ids = new HashSet<long>(); var fields = new HashSet<string>(StringComparer.Ordinal);
        AccountSetupRawIngressDescription[] CopyIngress(IReadOnlyList<AccountSetupRawIngressDescription> records, bool latest)
        {
            var result = new AccountSetupRawIngressDescription[records.Count]; long prior = 0;
            for (var i = 0; i < result.Length; i++)
            {
                var row = records[i];
                if (row is null || row.SourceCurrentReturnObserved && !row.ReturnObserved || !IsSetupField(row.Field) && !IsTransportField(row.Field) || row.Ordinal <= prior || !ids.Add(row.Ordinal) || latest && !fields.Add(row.Field) ||
                    !latest && row.ReturnObserved && !row.FailedUnknown) throw Held();
                prior = row.Ordinal; Text(row.Field, budget);
                var setup = row.RequestedSetup is not null;
                if (setup != IsSetupField(row.Field) || setup != (row.SetupBefore is not null) || setup != (row.SetupAfter is not null) ||
                    setup == (row.RequestedTransport is not null) || !setup && (row.TransportBefore is null || row.TransportAfter is null)) throw Held();
                result[i] = row with { RequestedSetup = row.RequestedSetup is null ? null : CopyRaw(row.RequestedSetup, budget),
                    SetupBefore = row.SetupBefore is null ? null : CopyRaw(row.SetupBefore, budget),
                    SetupAfter = row.SetupAfter is null ? null : CopyRaw(row.SetupAfter, budget) };
                if (!setup) { Transport(row.RequestedTransport!, budget); Transport(row.TransportBefore!, budget); Transport(row.TransportAfter!, budget); }
            }
            return result;
        }
        var raw = CopyIngress(source.RawIngress, true); var retained = CopyIngress(source.RetainedRawIngress, false);
        var actions = new AccountSetupActionDescription[source.Actions.Count]; long previous = 0;
        for (var i = 0; i < actions.Length; i++)
        {
            var row = source.Actions[i];
            if (row is null || row.Ordinal <= previous || !Enum.IsDefined(row.Kind) ||
                source.SchemaVersion < MinimumSchema(row.Kind) ||
                row.LowerReturnObserved && !row.LowerInvocationEntered ||
                row.LeaseAcquisitionEntered && !row.LowerInvocationEntered ||
                row.LeaseAcquisitionReturned && !row.LeaseAcquisitionEntered ||
                row.BodyReturnObserved && !row.LeaseAcquisitionReturned ||
                row.LeaseRetirementObserved && !row.LeaseAcquisitionReturned ||
                row.RefusedBeforeLease && row.LeaseAcquisitionEntered) throw Held();
            previous = row.Ordinal;
            Text(row.AccountId, budget); Text(row.AccountIncarnationId, budget); Text(row.Provider, budget);
            Text(row.ReturnedAccountId, budget); Transport(row.EntryTransport, budget);
            if (row.LowerInvocationEntered && row.SubmittedRequest is null) throw Held();
            if (row.SubmittedRequest is { } request)
            {
                if (VacationPermissionPurpose(row.Kind) is { } purpose &&
                    (request.Route != row.Kind.ToString() || request.Provider != (purpose == NativeVacationPermissionPurpose.GmailConfigure ? "gmail" : "microsoft-graph") ||
                     string.IsNullOrWhiteSpace(request.AccountId) || string.IsNullOrWhiteSpace(request.AccountIncarnationId))) throw Held();
                Text(request.Route, budget); Text(request.AccountId, budget); Text(request.AccountIncarnationId, budget);
                Text(request.DisplayName, budget); Text(request.EmailAddress, budget); Text(request.Provider, budget);
                Text(request.UserName, budget); Endpoint(request.Incoming, budget); Endpoint(request.Outgoing, budget);
            }
            actions[i] = row with { EntrySetup = CopyRaw(row.EntrySetup, budget) };
        }
        return source with { SchemaVersion = Math.Max(source.SchemaVersion, minimumSchema), Backing = input, OriginalBacking = original, RawIngress = Array.AsReadOnly(raw),
            RetainedRawIngress = Array.AsReadOnly(retained), Actions = Array.AsReadOnly(actions) };
    }

    private static AccountSetupRaw CopyRaw(AccountSetupRaw source, CaptureBudget budget)
    {
        ArgumentNullException.ThrowIfNull(source);
        foreach (var text in new[] { source.DisplayName, source.EmailAddress, source.IdentityName, source.AliasList,
            source.CredentialUserName, source.IncomingHost, source.IncomingPort, source.OutgoingHost, source.OutgoingPort }) Text(text, budget);
        ProviderProfile? provider = null;
        if (source.Provider is { } p)
        {
            Text(p.Id, budget); Text(p.DisplayName, budget); Text(p.Notes, budget);
            Endpoint(p.Imap, budget); Endpoint(p.Smtp, budget);
            if (p.SupportedAuthentication is { Length: > 64 }) throw Held();
            provider = p with { SupportedAuthentication = p.SupportedAuthentication is null ? null! : (MailAuthenticationKind[])p.SupportedAuthentication.Clone() };
        }
        if (source.ProviderChoice is { } choice)
        { Text(choice.ProviderId, budget); Text(choice.Title, budget); Text(choice.Detail, budget); Text(choice.Badge, budget); }
        // Invalid enum values, null/whitespace spelling and raw string ports are
        // descriptive input. Only the original explicit operation validates them.
        return source with { Provider = provider };
    }
    private static void Endpoint(MailServerEndpoint? source, CaptureBudget budget) { if (source is not null) Text(source.Host, budget); }
    private static void Transport(AccountSetupTransportRaw source, CaptureBudget budget)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Baseline is { } b)
        { Text(b.AccountId, budget); Text(b.AccountIncarnationId, budget); Text(b.ProviderProfileId, budget);
          Text(b.DisplayName, budget); Text(b.EmailAddress, budget); Text(b.CredentialUserName, budget);
          Endpoint(b.Incoming, budget); Endpoint(b.Outgoing, budget); }
    }
    private static void Text(string? value, CaptureBudget budget)
    {
        if (value is null) return;
        if (value.Length > MaximumTextCharacters) throw Held();
        budget.Bytes = checked(budget.Bytes + StrictUtf8.GetByteCount(value));
        if (budget.Bytes > MaximumAggregateUtf8Bytes) throw Held();
    }
    private sealed class CaptureBudget { internal long Bytes; }
    internal static InvalidDataException Held() => new("The exact non-secret setup input remains held. Preserve the input and previous checkpoint.");
}
