// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;
namespace Tapal.App.Services;

internal enum NativeVacationAccountOutcome { Held, Observed, Changed, ReturnedNeedsReview, UnknownAfterWrite }
internal enum NativeVacationPermissionPurpose { GmailConfigure, GraphRead, GraphConfigure }
internal abstract record NativeVacationSettings
{
    internal abstract MailProviderKind Provider { get; }
    internal sealed record Gmail(GmailVacationReplySettings Value) : NativeVacationSettings
    { internal override MailProviderKind Provider => MailProviderKind.Gmail; }
    internal sealed record Graph(GraphAutomaticReplySettings Value) : NativeVacationSettings
    { internal override MailProviderKind Provider => MailProviderKind.MicrosoftGraph; }
}
internal sealed record NativeVacationObservation(StoredImapSmtpAccount Account,
    NativeVacationSettings Settings, bool HasChangePermission);
// Inert returned configuration. Task completion/scope descriptions do not grant permission.
internal sealed record NativeVacationAccountResult(MailProviderKind Provider, NativeVacationAccountOutcome Outcome,
    string Message, NativeVacationObservation? Observation = null, NativeVacationSettings? ReturnedSettings = null,
    bool CleanupNeedsAttention = false, Exception? Failure = null, string DetailKey = "held");

internal abstract record NativeVacationChange
{
    internal abstract MailProviderKind Provider { get; }
    internal abstract bool IsDisable { get; }
    internal sealed record Gmail(GmailVacationReplySettings Settings) : NativeVacationChange
    {
        internal override MailProviderKind Provider => MailProviderKind.Gmail;
        internal override bool IsDisable => !Settings.IsEnabled;
    }
    internal sealed record Graph(GraphAutomaticReplyUpdate Update) : NativeVacationChange
    {
        internal override MailProviderKind Provider => MailProviderKind.MicrosoftGraph;
        internal override bool IsDisable => Update.DisableOnly;
    }
}
