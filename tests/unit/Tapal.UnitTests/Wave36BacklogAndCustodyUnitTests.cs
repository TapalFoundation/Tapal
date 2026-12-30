// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.Core.Calendar;
using Tapal.Core.Contacts;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class Wave36BacklogAndCustodyUnitTests
{
    [Fact]
    public void Domain_subject_importance_and_draft_capture_limits_fail_closed()
    {
        Assert.True(MailSearchQuery.MaximumSubjectCharacters > 0);

        Assert.Null(MailSearchImportancePolicy.Resolve(MailSearchImportance.Any));
        Assert.Equal(MailImportance.High, MailSearchImportancePolicy.Resolve(MailSearchImportance.High));
        Assert.Equal(MailImportance.Normal, MailSearchImportancePolicy.Resolve(MailSearchImportance.Normal));
        Assert.Equal(MailImportance.Low, MailSearchImportancePolicy.Resolve(MailSearchImportance.Low));
        Assert.Throws<ArgumentOutOfRangeException>(() => MailSearchImportancePolicy.Resolve((MailSearchImportance)99));

        Assert.False(MailImportancePolicy.IsKnown(MailImportance.Unknown));
        Assert.True(MailImportancePolicy.IsKnown(MailImportance.High));
        Assert.True(MailImportancePolicy.IsKnown(MailImportance.Normal));
        Assert.True(MailImportancePolicy.IsKnown(MailImportance.Low));

        Assert.Equal(4096, DraftRequestCapture.MaximumReferenceCharacters);
        Assert.Equal(256, DraftRequestCapture.MaximumAttachments);
        Assert.Equal(25 * 1024 * 1024, DraftRequestCapture.MaximumAttachmentBytes);
        Assert.Equal(32 * 1024 * 1024, DraftRequestCapture.MaximumAggregateAttachmentBytes);
        Assert.Equal(4 * 1024 * 1024, DraftRequestCapture.MaximumTextCharacters);
    }

    [Fact]
    public async Task Source_capture_receipt_ics_vcard_limits_and_platform_sandbox_stay_strict()
    {
        var held = new MailSourceCaptureReceipt(null);
        Assert.Equal(MailSourceLifetimeVerificationStatus.Held, held.Status);

        var verified = new MailSourceCaptureReceipt(new MailSourceLifetimeClaim("acct-1", "inc-1", "m-1", "tok-1"));
        Assert.Equal(MailSourceLifetimeVerificationStatus.Verified, verified.Status);

        IcsParseLimits.LocalFileDefault.Validate();
        VCardParseLimits.LocalFileDefault.Validate();

        var root = Path.Combine("/private/tmp", $"tapal-w36-unit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            Assert.StartsWith(Path.GetFullPath(root), Path.GetFullPath(platform.Paths.DataDirectory), StringComparison.Ordinal);
            Assert.StartsWith(Path.GetFullPath(root), Path.GetFullPath(platform.Paths.ConfigDirectory), StringComparison.Ordinal);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                platform.SecretStore.SaveAsync(SecretRegistryStorage.Name, "refused-direct-write", CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
