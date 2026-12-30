using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    internal async Task<(ProfileOwnedDatabaseLease Lifecycle, SqliteConnection Connection)> AcquireSupportedRestoreTargetAdmissionAsync(
        RuleDesktopProfileSelection privateSelection)
    {
        if (privateSelection.Options != options || options.RequiredExistingProfile != privateSelection.Binding || !initialized)
            throw RuleFreshProfileCreator.Held();
        privateSelection.RequireExistingRouting();
        Tapal.Core.Contracts.IProfileMutationExecution? lifecycleExecution = null; ProfileOwnedDatabaseLease? lifecycle = null; SqliteConnection? connection = null; Exception? first = null;
        try
        {
            // Public selected Initialize has already completed through all its
            // owners. Retain actual Data ownership before acquiring native.
            lifecycle = await AcquireOperationLeaseAsync(CancellationToken.None).ConfigureAwait(false);
            lifecycleExecution = lifecycle.EnterExecution();
            connection = await OpenConnectionAsync(CancellationToken.None).ConfigureAwait(false);
            var actual = await ReadClaimedFreshProfileJournalAsync(connection).ConfigureAwait(false);
            if (actual.DatabaseEpoch != privateSelection.Binding.DatabaseEpoch || actual.JournalHead != 0 ||
                actual.CompleteOriginalCount != 0 || !actual.AccountsEmpty) throw RuleFreshProfileCreator.Held();
            lifecycleExecution?.Dispose(); lifecycleExecution = null;
            var result = (lifecycle, connection); lifecycle = null; connection = null; return result;
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally
        {
            if (connection is not null) try { await RetireProfileSqlResourceAsync(connection).ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (lifecycle is not null) try { lifecycleExecution?.Dispose(); lifecycleExecution = null; await lifecycle.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        }
        ExceptionDispatchInfo.Capture(first!).Throw(); throw RuleFreshProfileCreator.Held();
    }
    internal Task<RuleFreshProfileJournalObservation> ReadSupportedRestorePristineTargetAsync(SqliteConnection actualConnection) =>
        ReadClaimedFreshProfileJournalAsync(actualConnection);
    internal void RetireSupportedRestoreTargetSecrets() => derivedKeyCache.Clear();
}
