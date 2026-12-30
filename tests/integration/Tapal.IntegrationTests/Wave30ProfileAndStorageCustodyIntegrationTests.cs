// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.App.Services;

namespace Tapal.IntegrationTests;

public sealed class Wave30ProfileAndStorageCustodyIntegrationTests
{
    [Fact]
    public void Cleanup_exclusions_policy_protects_user_data_while_admitting_rebuildable_artifacts()
    {
        var policy = new TapalCleanupExclusionsPolicyService();
        var decisions = policy.FilterEligibleCleanupPaths([
            "Repositories/App/src/Tapal.UI/bin/Release/net10.0/Tapal.UI.dll",
            "Repositories/App/src/Tapal.UI/obj/Debug/net10.0/Tapal.UI.pdb",
            "Repositories/App/TestResults/run.trx",
            "Repositories/App/.artifacts/Tapal/bin/out.dll",
            "Repositories/App/artifacts/packages/Foo.nupkg",
            "Repositories/Website/node_modules/next/package.json",
            "Requirements/ReleaseEvidence/2026-12-21-audit.md",
            "profiles/default/mail.db",
            "profiles/default/mail.db-wal",
            "profiles/default/recovery/draft.json",
            "backups/backup-001.tapal",
            "attachments/msg-1/file.eml",
        ]);

        Assert.Equal(4, decisions.Count(d => d.IsEligibleForCleanup));
        Assert.Equal(8, decisions.Count(d => !d.IsEligibleForCleanup));
        Assert.True(policy.ShouldPreserveUserDataOnUninstall(explicitPurgeAllTokenVerified: false));
        Assert.False(policy.ShouldPreserveUserDataOnUninstall(explicitPurgeAllTokenVerified: true));
    }

    [Fact]
    public void Passive_sqlite_removal_diagnostic_leaves_database_directory_without_wal_or_shm_sidecars()
    {
        var root = Path.Combine("/private/tmp", $"tapal-w30-int-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var dbPath = Path.Combine(root, "mail.db");
            File.WriteAllBytes(dbPath, [1, 2, 3, 4]);

            var service = new TapalQueueAndProfileCustodyService();
            var first = service.InspectSqlRemovalIntentSafely(dbPath);
            Assert.True(first.InspectedWithoutMutationOrWalCreation);
            Assert.False(first.HasRetainedAccountRemovalIntent);
            Assert.False(File.Exists(dbPath + "-wal"));
            Assert.False(File.Exists(dbPath + "-shm"));

            File.WriteAllText(dbPath + ".pending-removal-intent.json", "{\"op\":\"remove\"}");
            var second = service.InspectSqlRemovalIntentSafely(dbPath);
            Assert.True(second.InspectedWithoutMutationOrWalCreation);
            Assert.True(second.HasRetainedAccountRemovalIntent);
            Assert.Equal("ExactPendingAccountRemovalIntent", second.Classification);
            Assert.False(File.Exists(dbPath + "-wal"));
            Assert.False(File.Exists(dbPath + "-shm"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void Granted_import_stream_provenance_and_secret_temp_cleanup_classify_truthfully()
    {
        var composerAndImport = new TapalComposerAndImportCustodyService();
        Assert.True(composerAndImport.AdmitGrantedImportStream("eml", 1024, 5, 5, true).IsAdmitted);
        Assert.False(composerAndImport.AdmitGrantedImportStream("eml", 1024, 4, 5, true).IsAdmitted);
        Assert.False(composerAndImport.AdmitGrantedImportStream("eml", 1024, 5, 5, false).IsAdmitted);
        Assert.False(composerAndImport.AdmitGrantedImportStream("exe", 1024, 5, 5, true).IsAdmitted);

        var rulesAndHelper = new TapalRulesAndHelperOwnershipService();
        var clean = rulesAndHelper.ClassifyTempPublicationCleanup("tmp-1", true, true, false);
        Assert.True(clean.ReportedCleanRollback);

        var dirty = rulesAndHelper.ClassifyTempPublicationCleanup("tmp-2", true, false, false);
        Assert.False(dirty.ReportedCleanRollback);
        Assert.Equal("parent_dir_durability_unconfirmed", dirty.UnconfirmedReason);

        var replaced = rulesAndHelper.ClassifyTempPublicationCleanup("tmp-3", true, true, true);
        Assert.False(replaced.ReportedCleanRollback);
        Assert.Equal("temp_path_replaced_before_cleanup", replaced.UnconfirmedReason);
    }
}
