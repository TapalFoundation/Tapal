using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class ContactMergeResolutionStoreTests
{
    [Fact]
    public async Task Clear_forgets_keep_separate_learning_without_changing_source_contacts()
    {
        var root = Directory.CreateTempSubdirectory("tapal-contact-merge-reset-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var service = new ContactMergeResolutionStore(platform);
            var contacts = new[]
            {
                new Contact(
                    "contact-a",
                    "Alex Example",
                    ["alex@example.com"],
                    ExternalUid: "provider-a",
                    SourceAccountId: "account-a"),
                new Contact(
                    "contact-b",
                    "Alex Example",
                    ["alex@example.com"],
                    ExternalUid: "provider-b",
                    SourceAccountId: "account-b")
            };
            await service.KeepSeparateAsync(
                "merge-choice",
                contacts,
                "Different people",
                CancellationToken.None);

            await service.ClearAsync(CancellationToken.None);

            Assert.Empty(await service.ListAsync(CancellationToken.None));
            Assert.Empty(await new ContactMergeResolutionStore(platform).ListAsync(CancellationToken.None));
            Assert.Equal("contact-a", contacts[0].Id);
            Assert.Equal("contact-b", contacts[1].Id);
            Assert.Equal("account-a", contacts[0].SourceAccountId);
            Assert.Equal("account-b", contacts[1].SourceAccountId);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
