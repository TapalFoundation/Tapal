namespace Tapal.App.Services;

public sealed partial class MailRuleService
{
    // Unlike the mutation snapshot loader, this read never migrates a legacy
    // envelope or upgrades a schema-5 document. A retention preview must not
    // itself publish a new private document or grant historical custody.
    internal Task<IReadOnlyList<MailRuleDefinition>> ReadRetentionPreviewRulesAsync(
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ReadRetentionPreviewRulesAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<MailRuleDefinition>> ReadRetentionPreviewRulesAsyncProfileDocumentCore1(
        CancellationToken cancellationToken)
    {
        var ownership = await MailRuleDocumentLease.AcquireAsync(DefaultRulesPath, cancellationToken, this);
        Exception? primary = null;
        try
        {
            using var profileDocumentExecution = ownership.EnterProfileExecution();
            var document = await rulesFileStore.LoadAsync(
                AppJsonSerializer.TypeInfo<MailRuleDocument>(JsonOptions), IsSupportedDocument,
                legacyMigration: static (_, _) => Task.CompletedTask,
                cancellationToken: cancellationToken,
                maximumFileBytes: MaximumRulesFileBytes);
            if (document is null) return [];
            if (document.Rules.Count > ThunderbirdRuleRetentionPreviewService.MaximumDocumentRules)
                throw new InvalidDataException("The rule document exceeds the bounded retention-preview limit.");
            return Array.AsReadOnly(document.Rules.Select(rule => rule with
            {
                MatchFolderIds = rule.MatchFolderIds is null
                    ? null : Array.AsReadOnly(rule.MatchFolderIds.ToArray())
            }).ToArray());
        }
        catch (Exception error) { primary = error; throw; }
        finally { await DisposeRuleOwnershipAsync(ownership, primary); }
    }
}
