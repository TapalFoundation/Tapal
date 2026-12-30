// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store.Sqlite;

namespace Tapal.UnitTests;

public sealed class Wave42SchemaDowngradeCompatibilityTests
{
    [Fact]
    public void SqliteSchema_and_portable_domain_codecs_preserve_forward_compatibility_and_refuse_unknown_downgrade_versions()
    {
        // SQLite catalog stays strictly frozen, unique, and non-empty.
        Assert.True(SqliteSchema.CurrentVersion >= 119);
        Assert.Equal(SqliteSchema.CurrentVersion, SqliteSchema.Migrations.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, sql) in SqliteSchema.Migrations)
        {
            Assert.False(string.IsNullOrWhiteSpace(id));
            Assert.False(string.IsNullOrWhiteSpace(sql));
            Assert.True(ids.Add(id), $"Duplicate migration ID {id}");
        }

        // Composer preserved input & recipient defaults schemas reject unknown future versions without losing bounds.
        Assert.True(ComposerPreservedInputContract.IsSupportedDocumentSchemaVersion(1));
        Assert.True(ComposerPreservedInputContract.IsSupportedDocumentSchemaVersion(
            ComposerPreservedInputContract.MainDocumentSchemaVersion));
        Assert.False(ComposerPreservedInputContract.IsSupportedDocumentSchemaVersion(0));
        Assert.False(ComposerPreservedInputContract.IsSupportedDocumentSchemaVersion(
            ComposerPreservedInputContract.MainDocumentSchemaVersion + 10));
    }

    [Fact]
    public void MailRecipientInput_rejects_oversized_cohorts_and_malformed_addresses_fail_closed()
    {
        Assert.True(MailRecipientInput.AreValidDefaults(string.Empty, string.Empty));
        Assert.True(MailRecipientInput.AreValidDefaults("cc1@example.com, cc2@example.com", "bcc@example.com"));
        Assert.False(MailRecipientInput.AreValidDefaults("not-valid@@example.com", string.Empty));
        var overLimit = string.Join(",", Enumerable.Range(0, 1100).Select(i => $"u{i}@example.com"));
        Assert.False(MailRecipientInput.AreValidDefaults(overLimit, string.Empty));
    }
}
