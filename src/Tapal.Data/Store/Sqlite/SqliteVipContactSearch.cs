using Innvt.Framework.Core.Lifetime;
using Microsoft.Data.Sqlite;
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Selected Product admission for nonempty VIP filtering and Focus boosting.
    // Stored native bytes are not UTF-8/managed-allocation or funding receipts.
    private const int MaximumVipSenderNativeBytes = 64 * 1024;
    private const string VipSenderLimitParameterName = "$vipSenderMaximumNativeBytes";
    private const string VipContactMatchFunctionName = "tapal_is_vip_contact_sender";
    private static string VipContactMatchSql =>
        "CASE WHEN typeof(m.from_address) = 'text' AND " +
        "length(CAST(m.from_address AS BLOB)) <= " + VipSenderLimitParameterName +
        " THEN " + VipContactMatchFunctionName + "(m.from_address) ELSE 0 END";

    private readonly record struct MailSqlRelation(
        string FromClause, string WhereClause, IReadOnlyList<SqlParameter> Parameters);

    private enum FocusQueryRank { Flagged = 0, VipContact = 1, Unread = 2, Other = 3 }
    private static readonly InboxPresentationReason FocusFlagged = new(
        InboxFocusPlacement.Priority, InboxClassificationSource.ObservedFlag, null);
    private static readonly InboxPresentationReason FocusVipContact = new(
        InboxFocusPlacement.Priority, InboxClassificationSource.ObservedVipContact, null);
    private static readonly InboxPresentationReason FocusUnread = new(
        InboxFocusPlacement.Normal, InboxClassificationSource.ObservedUnread, null);
    private static readonly InboxPresentationReason FocusOther = new(
        InboxFocusPlacement.Normal, InboxClassificationSource.Unknown, null);

    private static InboxPresentationReason ReadFocusQueryReason(SqliteDataReader reader)
    {
        if (reader.GetValue(19) is not long code)
            throw new InvalidDataException("The Focus query reason is unavailable.");
        return code switch
        {
            (long)FocusQueryRank.Flagged => FocusFlagged,
            (long)FocusQueryRank.VipContact => FocusVipContact,
            (long)FocusQueryRank.Unread => FocusUnread,
            (long)FocusQueryRank.Other => FocusOther,
            _ => throw new InvalidDataException("The Focus query reason is unsupported.")
        };
    }

    private static IReadOnlyList<SqlParameter> WithVipSenderLimit(IReadOnlyList<SqlParameter> parameters)
    {
        if (parameters.Any(parameter => parameter.Name == VipSenderLimitParameterName)) return parameters;
        return parameters.Append(new SqlParameter(VipSenderLimitParameterName, MaximumVipSenderNativeBytes)).ToArray();
    }

    // This state belongs to the same original search Task and read connection.
    // Capture Product A before the provider turns it into a SQLite error B.
    private sealed class VipContactRead(HashSet<string> addresses, string? holdReason = null)
    {
        private readonly OperationLocalExceptionKeeper failureKeeper = new();
        internal string? HoldReason => holdReason;
        internal bool IsEmpty => addresses.Count == 0;

        internal void ThrowIfFailed()
        {
            if (failureKeeper.FirstFailure is { } original)
                ExceptionDispatchInfo.Capture(original).Throw();
        }

        internal void Register(SqliteConnection connection, CancellationToken cancellationToken)
        {
            // The actual non-pooled connection retains this immutable set through
            // every reader and its real retirement. No earlier unregister occurs.
            connection.CreateFunction<string?, bool>(VipContactMatchFunctionName, sender =>
            {
                try
                {
                    ThrowIfFailed();
                    cancellationToken.ThrowIfCancellationRequested();
                    var normalized = MailAddressIdentity.Normalize(sender);
                    return normalized.Length != 0 && addresses.Contains(normalized);
                }
                catch (Exception original)
                {
                    var first = failureKeeper.RetainFirst(original);
                    ProfileMutationDomain.RecordCurrentBodyFailure(first);
                    throw; // Abort promptly; enclosing catches recover the retained raw first.
                }
            }, isDeterministic: true);
        }
    }

    // One complete contact observation and, when nonempty, native sender admission
    // share the original query transaction with COUNT and every result page.
    private static async Task<VipContactRead> PrepareVipContactReadAsync(
        SqliteConnection connection, SqliteTransaction transaction, MailSqlRelation relation,
        CancellationToken cancellationToken)
    {
        // The original caller supplies its validated semantic base relation,
        // removing only an explicit VIP filter before contact/sender admission.
        var (fromClause, whereClause, parameters) = relation;
        var observation = await ReadCompleteContactScanCoreAsync(
            connection, transaction, ContactScanLimits.Default, cancellationToken);
        if (observation.Status != ContactScanStatus.Complete || observation.Contacts is null)
            return new([], "Local VIP contact matching could not read the complete contact list. No partial contact list was used.");

        var addresses = new HashSet<string>(StringComparer.Ordinal);
        foreach (var contact in observation.Contacts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!contact.IsFavorite) continue;
            foreach (var email in contact.EmailAddresses)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var normalized = MailAddressIdentity.Normalize(email);
                if (normalized.Length != 0) addresses.Add(normalized);
            }
        }
        var read = new VipContactRead(addresses);
        // Empty has no VIP callback, boost or new sender preflight. The original
        // consumer distinguishes filter-zero from ranking-all/no-boost.
        if (read.IsEmpty) return read;

        {
            var command = CreateCommand(connection,
                $"SELECT EXISTS(SELECT 1 {fromClause} {whereClause} " +
                "AND (typeof(m.from_address) <> 'text' OR " +
                "length(CAST(m.from_address AS BLOB)) > $vipSenderMaximumNativeBytes));", transaction);
            await using var physical = RetainProfileSqlResource(command);
            try
            {
                foreach (var parameter in parameters)
                    AddParameter(command, parameter.Name, parameter.Value);
                AddParameter(command, VipSenderLimitParameterName, MaximumVipSenderNativeBytes);
                var unsupported = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken),
                    System.Globalization.CultureInfo.InvariantCulture);
                if (unsupported is not (0 or 1))
                    throw new InvalidDataException("The local VIP sender admission result is invalid.");
                if (unsupported != 0)
                    return new([], "This local VIP view includes a sender outside its supported limit. Narrow the account or folder, use Classic, or turn off the VIP contacts filter. No partial result was used.");
            }
            catch (Exception bodyFailure)
            {
                physical.RecordBodyFailure(bodyFailure);
                ProfileMutationDomain.RecordCurrentBodyFailure(bodyFailure);
                throw;
            }
        }

        // Only the same admitted snapshot reaches managed sender conversion.
        // Pre-delegate provider/allocation failures remain genuine supplier errors;
        // no Product raw exception or physical-capacity certificate is fabricated.
        read.Register(connection, cancellationToken);
        return read;
    }
}
