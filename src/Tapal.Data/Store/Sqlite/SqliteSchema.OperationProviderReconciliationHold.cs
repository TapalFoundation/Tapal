namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string OperationProviderReconciliationHoldMigrationId = "0061_operation_provider_reconciliation_hold";

    // Schema 60 admitted reviewed -> completed without a provider-scoped
    // receipt. Keep that exit closed while no provider has durable principal,
    // exact item, and same-review-cycle proof. A later migration can replace
    // this hold with a receipt-backed transition.
    public const string OperationProviderReconciliationHoldMigrationSql = """
        CREATE TRIGGER operation_review_provider_completion_hold BEFORE UPDATE OF status ON operation_queue
        WHEN OLD.status = 'review_required' AND NEW.status = 'completed'
        BEGIN SELECT RAISE(ABORT,'Reviewed work requires durable provider reconciliation proof before completion.'); END;
        """;
}
