using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.UnitTests;

// Exercises the real portable document/record codecs in memory. The carried
// checkpoint is inert; typed inner validation belongs to the UI codec tests.
public sealed class ReplyDeadlineRecoveryArchiveCompatibilityTests
{
    private const string ActiveRecord = """
        {"schemaVersion":1,"state":"active","recordIdentity":"11111111111111111111111111111111","revision":7,"payloadBase64":"aGlzdG9yaWNhbCBpbnB1dA=="}
        """;
    private const string RetiredRecord = """
        {"schemaVersion":1,"state":"retired","recordIdentity":"11111111111111111111111111111111","revision":8,"payloadBase64":null}
        """;

    [Theory]
    [InlineData(ActiveRecord)]
    [InlineData(RetiredRecord)]
    public async Task New_fixed_family_survives_portable_roundtrip_with_fresh_intent_required(string json)
    {
        await using var owner = NewOwner();
        var captured = Capture(owner, json, 49, "reply-deadline-unfinished-work.json");
        var wire = await EncodeAsync(owner, captured);
        await using var receiver = NewOwner();
        var restored = ProfileTransferDocumentArchiveCodec.Decode(receiver, wire, CancellationToken.None);

        Assert.Equal(new ProfileTransferDocumentSourceSlot(49, ProfileTransferDocumentRole.Current, 0), restored.SourceSlot);
        Assert.Equal("reply-deadline-unfinished-work.json", restored.FixedDocumentName);
        Assert.Equal(ProfileTransferDocumentPresence.Present, restored.Presence);
        Assert.Equal(1, restored.SourceSchemaVersion);
        Assert.Equal(ProfileTransferDocumentSourceForm.Plaintext, restored.SourceForm);
        Assert.Equal(ProfileTransferDocumentEncoding.Utf8, restored.SourceEncoding);
        Assert.Equal(Encoding.UTF8.GetByteCount(json), restored.SourceFileLength);
        Assert.True(restored.RequiresFreshUserIntentAndConsent);
        Assert.Equal(wire, await EncodeAsync(receiver, restored));
    }

    [Fact]
    public async Task Old_account_setup_portable_family_remains_distinct_from_the_new_family()
    {
        await using var owner = NewOwner();
        var old = Capture(owner, ActiveRecord, 48, "account-setup-unfinished-work.json");
        var newEntry = Capture(owner, ActiveRecord, 49, "reply-deadline-unfinished-work.json");
        var oldBytes = await EncodeAsync(owner, old);
        var newBytes = await EncodeAsync(owner, newEntry);
        Assert.False(oldBytes.AsSpan().SequenceEqual(newBytes));
        await using var receiver = NewOwner();
        var restored = ProfileTransferDocumentArchiveCodec.Decode(receiver, oldBytes, CancellationToken.None);
        Assert.Equal(48, restored.SourceSlot.DefinitionOrdinal);
        Assert.Equal("account-setup-unfinished-work.json", restored.FixedDocumentName);
        Assert.True(restored.RequiresFreshUserIntentAndConsent);
        Assert.Equal(oldBytes, await EncodeAsync(receiver, restored));
        Assert.Throws<InvalidDataException>(() => Capture(owner, ActiveRecord, 49, "account-setup-unfinished-work.json"));
    }

    [Theory]
    [InlineData("{\"schemaVersion\":1,\"state\":\"retired\",\"recordIdentity\":\"id\",\"revision\":1,\"payloadBase64\":null,\"futureAuthority\":true}", 1)]
    [InlineData("{\"schemaVersion\":2,\"state\":\"retired\",\"recordIdentity\":\"id\",\"revision\":1,\"payloadBase64\":null}", 2)]
    [InlineData("[]", 1)]
    [InlineData("{\"schemaVersion\":1,\"state\":\"retired\",\"recordIdentity\":\"id\",\"revision\":1}", 1)]
    public async Task Portable_family_rejects_unknown_shape_schema_and_missing_required_wire_member(string json, int schema)
    {
        await using var owner = NewOwner();
        Assert.Throws<InvalidDataException>(() => Capture(owner, json, 49, "reply-deadline-unfinished-work.json", schema));
    }

    [Theory]
    [InlineData(71)]
    [InlineData(72)]
    [InlineData(73)]
    public void New_capture_record_roundtrips_only_in_new_frames(int schema)
    {
        var fact = Fact(49);
        var wire = EncodeRecord(fact, schema);
        Assert.Equal(fact, ProfileTransferCaptureArchiveCodec.DecodeRecord(wire, schema));
        // The same literal record bytes cannot become an old frame's new member.
        for (var old = 1; old <= 70; ++old)
        {
            Assert.Throws<InvalidDataException>(() => EncodeRecord(fact, old));
            Assert.Throws<InvalidDataException>(() => ProfileTransferCaptureArchiveCodec.DecodeRecord(wire, old));
        }
    }

    [Fact]
    public void Earlier_account_setup_capture_bytes_keep_their_meaning_in_all_successors()
    {
        var old = Fact(48);
        var historical = EncodeRecord(old, 44);
        Assert.Equal(old, ProfileTransferCaptureArchiveCodec.DecodeRecord(historical, 44));
        for (var schema = 44; schema <= 73; ++schema)
        {
            Assert.Equal(historical, EncodeRecord(old, schema));
            Assert.Equal(old, ProfileTransferCaptureArchiveCodec.DecodeRecord(historical, schema));
        }
        for (var earlier = 1; earlier <= 43; ++earlier)
            Assert.Throws<InvalidDataException>(() => ProfileTransferCaptureArchiveCodec.DecodeRecord(historical, earlier));
    }

    private static ProfileTransferDocumentProjection NewOwner() => new(_ => { }, _ => { }, _ => { });

    private static ProfileTransferDocumentArchiveEntry Capture(ProfileTransferDocumentProjection owner,
        string json, int ordinal, string leaf, int schema = 1)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        return owner.RunCapture(() => ProfileTransferDocumentArchiveCodec.ProjectCapturedUtf8(owner,
            new ProfileTransferDocumentSourceSlot(ordinal, ProfileTransferDocumentRole.Current, 0),
            "config/" + leaf, schema, ProfileTransferDocumentSourceForm.Plaintext,
            ProfileTransferDocumentEncoding.Utf8, bytes.Length, bytes, CancellationToken.None));
    }

    private static async Task<byte[]> EncodeAsync(ProfileTransferDocumentProjection owner,
        ProfileTransferDocumentArchiveEntry entry)
    {
        using var output = new MemoryStream();
        await ProfileTransferDocumentArchiveCodec.WriteStreamingAsync(owner, entry,
            (copied, token) => output.WriteAsync(copied, token).AsTask(), CancellationToken.None);
        var wire = output.ToArray();
        Assert.Equal(ProfileTransferDocumentArchiveCodec.Measure(entry, CancellationToken.None), wire.LongLength);
        return wire;
    }

    private static byte[] EncodeRecord(ProfileTransferCaptureRecord fact, int schema)
    {
        var wire = new byte[ProfileTransferCaptureArchiveCodec.MeasureRecord(fact, schema)];
        Assert.Equal(wire.Length, ProfileTransferCaptureArchiveCodec.EncodeRecord(fact, wire, schema));
        return wire;
    }

    private static ProfileTransferCaptureDocumentFact Fact(byte ordinal) => new(
        SourceId: 0, DefinitionOrdinal: ordinal, Role: ProfileTransferDocumentRole.Current,
        SourceOccurrence: 0, FactOrdinal: 0, Presence: ProfileTransferDocumentPresence.Present,
        SourceSchema: 1, SourceForm: ProfileTransferDocumentSourceForm.Plaintext,
        Encoding: ProfileTransferDocumentEncoding.Utf8, SourceFileLength: 128,
        PortableLogicalLength: 128, PortableLogicalSha256: new string('a', 64),
        PayloadGroup: 1, RepairHeld: null, Disposition: ProfileTransferCaptureDisposition.Included);
}
