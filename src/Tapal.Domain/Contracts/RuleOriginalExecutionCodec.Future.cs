// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text.Json;
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

public static partial class RuleOriginalExecutionCodec
{
    private static readonly string[] FutureOriginFields = ["ActivationId", "ActivationRevision", "ObservedUid", "WorkRevision",
        "OriginalPageId", "OriginalPageRevision", "SourceUidValidity", "ActivationUidnextFloor", "Scope",
        "OperationalFingerprint", "StopProcessing", "ContentWitness", "RawPointerWitness", "RawMimeSha256", "ObservedListId"];
    private static readonly string[] FutureScopeFields = ["AccountId", "AccountIncarnationId", "ObservedListId",
        "SourceFolderId", "SourceFolderProviderPath", "DestinationFolderId", "DestinationFolderProviderPath"];

    public static RuleOriginalEncodedRoster EncodeFutureRoster(string generation, string fingerprint,
        string accountIncarnation, IReadOnlyList<RuleApplyMessagePlan> plans, RuleOriginalFutureOrigin origin) =>
        EncodeRosterCore(generation, fingerprint, accountIncarnation, plans, Array.Empty<RuleOriginalApplyHeldSource>(),
            origin ?? throw new ArgumentNullException(nameof(origin)));

    private static void CaptureFutureOrigin(RuleOriginalFutureOrigin origin, TextBudget budget)
    {
        if (!MailFutureRoutingLedgerStorageFormat.Identity(origin.ActivationId) ||
            !MailFutureRoutingLedgerStorageFormat.Identity(origin.OriginalPageId) ||
            origin.ActivationRevision is < 1 or >= long.MaxValue || origin.WorkRevision is < 1 or >= long.MaxValue ||
            origin.OriginalPageRevision is < 1 or >= long.MaxValue || origin.SourceUidValidity == 0 ||
            origin.ActivationUidnextFloor == 0 || origin.ObservedUid < origin.ActivationUidnextFloor ||
            !MailFutureRoutingLedgerStorageFormat.IsSupportedScope(origin.Scope) ||
            !MailFutureRoutingLedgerStorageFormat.Hash(origin.OperationalFingerprint) ||
            !MailFutureRoutingLedgerStorageFormat.Hash(origin.ContentWitness) ||
            !MailFutureRoutingLedgerStorageFormat.Hash(origin.RawPointerWitness) ||
            !MailFutureRoutingLedgerStorageFormat.Hash(origin.RawMimeSha256) ||
            !ObservedMailingListIdentity.IsSupported(origin.ObservedListId) ||
            !ObservedMailingListIdentity.Comparer.Equals(origin.ObservedListId, origin.Scope.ObservedListId)) throw Invalid();
        foreach (var value in new[] { origin.ActivationId, origin.OriginalPageId, origin.Scope.AccountId,
            origin.Scope.AccountIncarnationId, origin.Scope.ObservedListId, origin.Scope.SourceFolderId,
            origin.Scope.SourceFolderProviderPath, origin.Scope.DestinationFolderId, origin.Scope.DestinationFolderProviderPath,
            origin.OperationalFingerprint, origin.ContentWitness, origin.RawPointerWitness, origin.RawMimeSha256, origin.ObservedListId })
            budget.Reference(value);
    }

    private static void RequireFuturePlan(RuleOriginalFutureOrigin origin, RuleOriginalRosterGroupWire group)
    {
        var actions = group.Actions;
        if (group.ExpectedProviderKind != MailProviderKind.ImapSmtp || actions.Count != 1 ||
            actions[0].Kind != RuleApplyActionKind.MoveToFolder || actions[0].TargetId != origin.Scope.DestinationFolderId ||
            actions[0].TargetProviderPath != origin.Scope.DestinationFolderProviderPath ||
            group.ExpectedMessage.AccountId != origin.Scope.AccountId ||
            group.ExpectedMessage.FolderId != origin.Scope.SourceFolderId ||
            group.CreationIdentity?.AccountIncarnationId != origin.Scope.AccountIncarnationId ||
            MailFutureRoutingLedgerStorageFormat.CreateOperationalFingerprint(actions[0].RuleId, origin.Scope,
                origin.StopProcessing) != origin.OperationalFingerprint) throw Invalid();
    }

    private static RuleOriginalFutureOrigin ReadFutureOrigin(JsonElement value)
    {
        var f = Fields(value, FutureOriginFields); var s = Fields(f[8], FutureScopeFields);
        static uint U(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetUInt32(out var result)) throw Invalid();
            return result;
        }
        return new(Text(f[0]), Long(f[1]), U(f[2]), Long(f[3]), Text(f[4]), Long(f[5]), U(f[6]), U(f[7]),
            new(Text(s[0]), Text(s[1]), Text(s[2]), Text(s[3]), Text(s[4]), Text(s[5]), Text(s[6])),
            Text(f[9]), Boolean(f[10]), Text(f[11]), Text(f[12]), Text(f[13]), Text(f[14]));
    }
    public static bool TryDecodeFutureOrigin(IReadOnlyList<byte> source,string sha256,out RuleOriginalFutureOrigin? origin)
    {
        origin=null;byte[]? bytes=null;
        try
        {
            bytes=CopyBoundedBytes(source);
            if(Hash(bytes)!=sha256)return false;
            using var document=ParseBoundedDocument(bytes);
            var roster=ReadRoster(document.RootElement);
            if(roster.FormatVersion!=4 || roster.FutureOrigin is null)return false;
            var canonical=roster.CopyBytes();
            try{if(!bytes.AsSpan().SequenceEqual(canonical))return false;}
            finally{System.Security.Cryptography.CryptographicOperations.ZeroMemory(canonical);}
            origin=roster.FutureOrigin;return true;
        }
        catch(Exception error) when(error is System.Text.Json.JsonException or InvalidDataException or ArgumentException or OverflowException)
        {return false;}
        finally{if(bytes is not null)System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);}
    }

}
