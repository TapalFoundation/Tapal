// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.Core.Calendar;
using Tapal.Core.Contacts;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class Wave30BacklogAndCustodyUnitTests
{
    [Fact]
    public void Domain_parse_limits_and_mail_source_lifetime_contracts_fail_closed()
    {
        IcsParseLimits.LocalFileDefault.Validate();
        VCardParseLimits.LocalFileDefault.Validate();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            (IcsParseLimits.LocalFileDefault with { MaximumInputCharacters = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            (VCardParseLimits.LocalFileDefault with { MaximumWorkUnits = 0 }).Validate());

        var held = new MailSourceCaptureReceipt(null);
        Assert.Equal(MailSourceLifetimeVerificationStatus.Held, held.Status);

        var verified = new MailSourceCaptureReceipt(new MailSourceLifetimeClaim("acct-1", "inc-1", "m-1", "tok-1"));
        Assert.Equal(MailSourceLifetimeVerificationStatus.Verified, verified.Status);
    }

    [Fact]
    public async Task Local_development_platform_isolates_paths_and_rejects_registry_direct_writes()
    {
        var root = Path.Combine("/private/tmp", $"tapal-w30-unit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            Assert.StartsWith(Path.GetFullPath(root), Path.GetFullPath(platform.Paths.DataDirectory), StringComparison.Ordinal);
            Assert.StartsWith(Path.GetFullPath(root), Path.GetFullPath(platform.Paths.ConfigDirectory), StringComparison.Ordinal);
            Assert.StartsWith(Path.GetFullPath(root), Path.GetFullPath(platform.Paths.CacheDirectory), StringComparison.Ordinal);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                platform.SecretStore.SaveAsync(SecretRegistryStorage.Name, "invalid-direct-write", CancellationToken.None));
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
