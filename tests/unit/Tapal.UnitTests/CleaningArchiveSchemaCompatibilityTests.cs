using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.UnitTests;

public sealed class CleaningArchiveSchemaCompatibilityTests
{
    private static async Task<ProfileTransferDocumentArchiveEntry> CaptureAsync(
        string json, int schema, int ordinal = 6)
    {
        await using var owner = new ProfileTransferDocumentProjection(_ => { }, _ => { }, _ => { });
        var utf8 = Encoding.UTF8.GetBytes(json);
        return owner.RunCapture(() => ProfileTransferDocumentArchiveCodec.ProjectCapturedUtf8(
            owner, new ProfileTransferDocumentSourceSlot(ordinal, ProfileTransferDocumentRole.Current, 0),
            ordinal == 6 ? "config/cleaning-operation-batch-intents.json" :
                "config/cleaning-operation-batches.json", schema,
            ProfileTransferDocumentSourceForm.Plaintext, ProfileTransferDocumentEncoding.Utf8,
            utf8.Length, utf8, CancellationToken.None));
    }

    [Fact]
    public async Task Cleaning_archive_keeps_schema_one_closed_and_carries_schema_two_skip_history()
    {
        var old = await CaptureAsync("""{"schemaVersion":1,"intents":[]}""", 1);
        Assert.Equal(1, old.SourceSchemaVersion);

        const string schemaTwo = """
            {"schemaVersion":2,"intents":[{"id":"11111111111111111111111111111111",
              "admittedAtUtc":"2026-10-16T00:00:00+00:00","groupId":"g","groupTitle":"Group",
              "actionKey":"move","actionLabel":"Move","senderAddresses":[],
              "approvedAccountIds":["account-a","account-b"],
              "items":[{"accountId":"account-a","messageId":"m","operationKind":"Move",
                "targetFolderId":null,"targetLabelId":null,"targetProviderPath":null,
                "targetDisplayName":null,"exactMoveScopeVersion":3,"plannedSkipReason":4}]}]}
            """;
        var current = await CaptureAsync(schemaTwo, 2);
        Assert.Equal(2, current.SourceSchemaVersion);
        await Assert.ThrowsAsync<InvalidDataException>(() => CaptureAsync(
            schemaTwo.Replace("\"schemaVersion\":2", "\"schemaVersion\":1", StringComparison.Ordinal), 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => CaptureAsync(
            schemaTwo.Replace("\"plannedSkipReason\":4", "\"plannedSkipReason\":9", StringComparison.Ordinal), 2));
        await Assert.ThrowsAsync<InvalidDataException>(() => CaptureAsync(
            schemaTwo.Replace("\"approvedAccountIds\":[\"account-a\",\"account-b\"],", string.Empty,
                StringComparison.Ordinal), 2));

        const string final = """
            {"schemaVersion":2,"batches":[{"id":"11111111111111111111111111111111",
              "startedAtUtc":"2026-10-16T00:00:00+00:00",
              "completedAtUtc":"2026-10-16T00:01:00+00:00",
              "groupId":"g","groupTitle":"Group","actionKey":"move","actionLabel":"Move",
              "state":"Partial","requestedCount":1,"completedCount":0,"skippedCount":1,
              "failedCount":0,"unconfirmedCount":0,"sourceAccountIds":["account-a","account-b"],
              "items":[{"messageId":"m","accountId":"account-a","operationKind":"Move",
                "state":"Skipped","detail":"Original cleanup needs review.","queueOperationId":null}],
              "cleanupHeld":true}]}
            """;
        Assert.Equal(1, (await CaptureAsync("""{"schemaVersion":1,"batches":[]}""", 1, 7)).SourceSchemaVersion);
        Assert.Equal(2, (await CaptureAsync(final, 2, 7)).SourceSchemaVersion);
        await Assert.ThrowsAsync<InvalidDataException>(() => CaptureAsync(
            final.Replace("\"schemaVersion\":2", "\"schemaVersion\":1", StringComparison.Ordinal), 1, 7));
    }

    [Fact]
    public void Earlier_capture_frames_cannot_carry_schema_two_cleaning_payload()
    {
        var carried = new ProfileTransferCaptureDocumentFact(
            SourceId: 0, DefinitionOrdinal: 6, Role: ProfileTransferDocumentRole.Current,
            SourceOccurrence: 0, FactOrdinal: 0, Presence: ProfileTransferDocumentPresence.Present,
            SourceSchema: 2, SourceForm: ProfileTransferDocumentSourceForm.Plaintext,
            Encoding: ProfileTransferDocumentEncoding.Utf8, SourceFileLength: 128,
            PortableLogicalLength: 128, PortableLogicalSha256: new string('a', 64),
            PayloadGroup: 1, RepairHeld: null, Disposition: ProfileTransferCaptureDisposition.Included);
        Assert.Throws<InvalidDataException>(() => ProfileTransferCaptureArchiveCodec.MeasureRecord(carried, 67));
        Assert.True(ProfileTransferCaptureArchiveCodec.MeasureRecord(carried, 68) > 0);

        var unsupported = carried with
        {
            PayloadGroup = 0,
            PortableLogicalLength = 0,
            PortableLogicalSha256 = null,
            Disposition = ProfileTransferCaptureDisposition.Unsupported
        };
        Assert.True(ProfileTransferCaptureArchiveCodec.MeasureRecord(unsupported, 67) > 0);
    }
}
