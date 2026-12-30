using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Abstractions.Recovery;
using Tapal.App.Services;
using Tapal.Core.Contracts;

namespace Tapal.UiTests;

// Pure in-memory contract tests. These do not open a profile, decrypt a file,
// reconstruct a live recovery session, or grant permission to replay Mail.
public sealed class ReplyDeadlineUnfinishedPayloadTests
{
    private const string Identity = "11111111111111111111111111111111";
    private static readonly DateTimeOffset Now = new(2026, 10, 16, 10, 11, 12, TimeSpan.Zero);

    [Theory]
    [InlineData(null)]
    [InlineData(-1L)]
    [InlineData(long.MaxValue)]
    public void Roundtrip_preserves_invalid_raw_input_without_treating_history_as_a_live_action(long? ticks)
    {
        var raw = Input() with { DateText = " \t31/not-a-month/\n ", TimeTicks = ticks };
        var submitted = Input() with { DateText = "10/17/2026", Submitted = KnownWrite() };
        var payload = new FormRecoveryPayload<ReplyDeadlineUnfinishedInput>(raw, 8, 4,
            [new(submitted, 7, 4, FormSubmissionDescription.Returned)]);
        var wire = Wire(payload);
        var record = ReplyDeadlineUnfinishedWorkDocumentCodec.Codec.ToRecord(wire);
        var restored = Assert.IsType<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>>(record.ImmutablePayload);

        Assert.Equal(VersionedDocumentState.Active, record.State);
        Assert.Equal(Identity, record.RecordIdentity);
        Assert.Equal(9L, record.Revision);
        Assert.Equal(raw.DateText, restored.ImmutableRawInput.DateText);
        Assert.Equal(ticks, restored.ImmutableRawInput.TimeTicks);
        Assert.Equal(raw.ZoneId, restored.ImmutableRawInput.ZoneId);
        Assert.Equal(raw.CultureName, restored.ImmutableRawInput.CultureName);
        Assert.Equal(raw.ShortDatePattern, restored.ImmutableRawInput.ShortDatePattern);
        Assert.Equal(raw.DateSeparator, restored.ImmutableRawInput.DateSeparator);
        Assert.Equal(raw.CalendarType, restored.ImmutableRawInput.CalendarType);
        Assert.Equal(raw.TwoDigitYearMax, restored.ImmutableRawInput.TwoDigitYearMax);
        Assert.Equal(raw.OriginalWatch!.Source.Claim, restored.ImmutableRawInput.OriginalWatch!.Source.Claim);
        Assert.Equal(raw.OriginalWatch.DeadlineAtUtc, restored.ImmutableRawInput.OriginalWatch.DeadlineAtUtc);
        Assert.Null(restored.ImmutableRawInput.Submitted);
        var historical = Assert.Single(restored.Submissions);
        Assert.Equal(7, historical.HistoricalInputVersion);
        Assert.Equal(4, historical.HistoricalActionOrdinal);
        Assert.Equal(FormSubmissionDescription.Returned, historical.Description);
        Assert.Equal(submitted.Submitted!.RequestedDeadlineAtUtc, historical.ImmutableInput.Submitted!.RequestedDeadlineAtUtc);
        Assert.True(historical.ImmutableInput.Submitted.KnownWritten);
        Assert.True(historical.ImmutableInput.Submitted.ReadbackReturned);
        Assert.True(historical.ImmutableInput.Submitted.CleanupHeld);
        Assert.True(historical.ImmutableInput.Submitted.Native!.Reconciled);
        Assert.True(Assert.Single(historical.ImmutableInput.Submitted.Native.Attempts).NativeAccepted);
        Assert.True(ReplyDeadlineUnfinishedWorkDocumentCodec.EquivalentPayload(payload, restored));
        Assert.Equal(wire, Wire(restored));
        ReplyDeadlineUnfinishedWorkDocumentCodec.Codec.ValidatePayload(
            JsonSerializer.SerializeToUtf8Bytes(wire, ReplyDeadlineUnfinishedWorkDocumentCodec.Codec.Metadata));
    }

    [Fact]
    public void Capture_owns_watch_addresses_and_native_attempts_after_borrowed_arrays_change()
    {
        var to = new[] { "first@example.test" };
        var cc = new[] { "copy@example.test" };
        var bcc = new[] { "blind@example.test" };
        var attempts = new[] { Attempt() };
        var input = Input();
        input = input with
        {
            OriginalWatch = input.OriginalWatch! with
            {
                Source = input.OriginalWatch.Source with { To = to, Cc = cc, Bcc = bcc }
            },
            Submitted = KnownWrite() with { Native = KnownWrite().Native! with { Attempts = attempts } }
        };
        var captured = ReplyDeadlineUnfinishedWorkContract.Capture(Payload(input));
        to[0] = "changed@example.test";
        cc[0] = "changed@example.test";
        bcc[0] = "changed@example.test";
        attempts[0] = attempts[0] with { NativeAccepted = false };

        var retained = captured.ImmutableRawInput;
        Assert.Equal("first@example.test", Assert.Single(retained.OriginalWatch!.Source.To));
        Assert.Equal("copy@example.test", Assert.Single(retained.OriginalWatch.Source.Cc));
        Assert.Equal("blind@example.test", Assert.Single(retained.OriginalWatch.Source.Bcc));
        Assert.True(Assert.Single(retained.Submitted!.Native!.Attempts).NativeAccepted);
        _ = Wire(captured);
    }

    [Theory]
    [InlineData("missing-date")]
    [InlineData("unknown-root")]
    [InlineData("unknown-watch")]
    [InlineData("string-version")]
    [InlineData("missing-nullable-time")]
    public void Closed_generated_payload_rejects_missing_unknown_and_wrongly_typed_members(string damage)
    {
        var wire = Wire(Payload(Input()));
        var root = JsonNode.Parse(Convert.FromBase64String(wire.PayloadBase64!))!.AsObject();
        var raw = root["immutableRawInput"]!.AsObject();
        switch (damage)
        {
            case "missing-date": Assert.True(raw.Remove("dateText")); break;
            case "unknown-root": root["newAuthority"] = true; break;
            case "unknown-watch": raw["originalWatch"]!["newAuthority"] = true; break;
            case "string-version": root["historicalInputVersion"] = "1"; break;
            case "missing-nullable-time": Assert.True(raw.Remove("timeTicks")); break;
            default: throw new ArgumentOutOfRangeException(nameof(damage));
        }
        Assert.Throws<JsonException>(() => ReadInner(wire, Encoding.UTF8.GetBytes(root.ToJsonString())));
    }

    [Fact]
    public void Valid_json_with_noncanonical_spacing_and_malformed_utf8_are_rejected()
    {
        var wire = Wire(Payload(Input()));
        var canonical = Convert.FromBase64String(wire.PayloadBase64!);
        Assert.Throws<InvalidDataException>(() => ReadInner(wire,
            Encoding.UTF8.GetBytes(" " + Encoding.UTF8.GetString(canonical))));
        Assert.Throws<InvalidDataException>(() => ReadInner(wire, [0xc3, 0x28]));
        Assert.Throws<InvalidDataException>(() => ReadInner(wire, []));
        Assert.Throws<JsonException>(() => ReadInner(wire, "{"u8.ToArray()));
        var outer = JsonSerializer.SerializeToUtf8Bytes(wire, ReplyDeadlineUnfinishedWorkDocumentCodec.Codec.Metadata);
        Assert.Throws<InvalidDataException>(() => ReplyDeadlineUnfinishedWorkDocumentCodec.Codec.ValidatePayload(
            Encoding.UTF8.GetBytes(" " + Encoding.UTF8.GetString(outer))));
    }

    [Fact]
    public void Record_shape_base64_and_size_are_not_reinterpreted_as_absence()
    {
        var wire = Wire(Payload(Input()));
        foreach (var malformed in new[]
        {
            wire with { SchemaVersion = 2 }, wire with { State = "absent" },
            wire with { RecordIdentity = "Not-an-original-record" }, wire with { Revision = 0 },
            wire with { PayloadBase64 = null }, wire with { PayloadBase64 = "not base64" },
            wire with { PayloadBase64 = " " + wire.PayloadBase64 },
            wire with { PayloadBase64 = new string('A', 4 * ((1_048_576 + 2) / 3) + 4) }
        })
            Assert.Throws<InvalidDataException>(() => ReplyDeadlineUnfinishedWorkDocumentCodec.Codec.ToRecord(malformed));

        var retired = new DocumentRecord<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>>(
            VersionedDocumentState.Retired, Identity, 10, null);
        var tombstone = ReplyDeadlineUnfinishedWorkDocumentCodec.Codec.FromRecord(retired);
        Assert.Null(tombstone.PayloadBase64);
        var restored = ReplyDeadlineUnfinishedWorkDocumentCodec.Codec.ToRecord(tombstone);
        Assert.Equal(VersionedDocumentState.Retired, restored.State);
        Assert.Null(restored.ImmutablePayload);
        Assert.Throws<InvalidDataException>(() => ReplyDeadlineUnfinishedWorkDocumentCodec.Codec.ToRecord(
            tombstone with { PayloadBase64 = wire.PayloadBase64 }));
        Assert.Throws<InvalidDataException>(() => ReplyDeadlineUnfinishedWorkDocumentCodec.Codec.FromRecord(
            new DocumentRecord<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>>(
                VersionedDocumentState.Absent, null, null, null)));
    }

    [Fact]
    public void Unpaired_utf16_surrogates_are_rejected_before_checkpoint_encoding()
    {
        foreach (var invalid in new[] { new string((char)0xd800, 1), new string((char)0xdc00, 1) })
            Assert.Throws<InvalidDataException>(() => Wire(Payload(Input() with { DateText = invalid })));
    }

    [Fact]
    public void Raw_character_and_shared_utf8_budgets_cover_raw_and_all_submissions()
    {
        _ = Wire(Payload(Input() with { DateText = new string('x', 65_536) }));
        Assert.Throws<InvalidDataException>(() => Wire(Payload(Input() with { DateText = new string('x', 65_537) })));

        var large = Input() with { DateText = new string('\u00e9', 65_536) };
        _ = ReplyDeadlineUnfinishedWorkContract.Capture(Repeated(large, 2)); // Three copies fit the shared UTF8 budget.
        Assert.Throws<InvalidDataException>(() => ReplyDeadlineUnfinishedWorkContract.Capture(
            Repeated(large, 3))); // Four copies exceed it with metadata, before JSON escaping is considered.
    }

    [Fact]
    public void Escaped_raw_text_can_fit_capture_but_exceed_the_complete_encoded_payload_limit()
    {
        var payload = Repeated(Input() with { DateText = new string('\0', 65_536) }, 2);
        _ = ReplyDeadlineUnfinishedWorkContract.Capture(payload);
        Assert.Throws<InvalidDataException>(() => Wire(payload));
    }

    [Fact]
    public void Submission_capacity_and_historical_order_are_checked_as_one_payload()
    {
        _ = Wire(Repeated(Input(), 32));
        Assert.Throws<InvalidDataException>(() => Wire(Repeated(Input(), 33)));
        var input = Input();
        foreach (var payload in new[]
        {
            new FormRecoveryPayload<ReplyDeadlineUnfinishedInput>(input, 2, 2,
                [new(input, 1, 1, FormSubmissionDescription.Unknown), new(input, 2, 1, FormSubmissionDescription.Returned)]),
            new FormRecoveryPayload<ReplyDeadlineUnfinishedInput>(input, 2, 1,
                [new(input, 2, 2, FormSubmissionDescription.Returned)]),
            new FormRecoveryPayload<ReplyDeadlineUnfinishedInput>(input, 1, 1,
                [new(input, 2, 1, FormSubmissionDescription.FailedUnknown)])
        })
            Assert.Throws<InvalidDataException>(() => Wire(payload));
    }

    [Fact]
    public void Invalid_watch_or_contradictory_write_native_facts_are_rejected()
    {
        var input = Input();
        var known = KnownWrite();
        foreach (var damaged in new[]
        {
            input with { SchemaVersion = 2 }, input with { OriginalWatch = null },
            input with { OriginalWatch = input.OriginalWatch! with { State = MailReplyWatchState.Completed } },
            input with { OriginalWatch = input.OriginalWatch! with { Mode = MailReplyWatchMode.ReplyArrival, DeadlineAtUtc = null } },
            input with { TwoDigitYearMax = 0 },
            input with { Submitted = known with { BodyEntered = false } },
            input with { Submitted = known with { WriteReturned = false } },
            input with { Submitted = known with { ReadbackReturned = false } },
            input with { Submitted = known with { KnownWritten = false } },
            input with { Submitted = known with { RequestedDeadlineAtUtc = Now.ToOffset(TimeSpan.FromHours(1)) } },
            input with { Submitted = known with { Native = known.Native! with { ReconciliationEntered = false } } },
            input with { Submitted = known with { Native = known.Native! with { WaitingCount = null } } },
            input with { Submitted = known with { Native = known.Native! with { ScheduledCount = 49 } } },
            input with { Submitted = known with { Native = known.Native! with { Attempts = [Attempt() with { NativeReturned = false }] } } },
            input with { Submitted = known with { Native = known.Native! with { Attempts = [Attempt() with { Identifier = "unrelated" }] } } },
            input with { Submitted = known with { Native = known.Native! with { Attempts = Enumerable.Repeat(Attempt(), 49).ToArray() } } }
        })
            Assert.Throws<InvalidDataException>(() => Wire(Payload(damaged)));
        _ = Wire(Payload(input with { Submitted = known with
            { Native = known.Native! with { Attempts = Enumerable.Repeat(Attempt(), 48).ToArray() } } }));
    }

    private static ConditionalPrivateJsonDocument Wire(FormRecoveryPayload<ReplyDeadlineUnfinishedInput> payload) =>
        ReplyDeadlineUnfinishedWorkDocumentCodec.Codec.FromRecord(
            new DocumentRecord<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>>(
                VersionedDocumentState.Active, Identity, 9, payload));

    private static void ReadInner(ConditionalPrivateJsonDocument wire, byte[] payload) =>
        _ = ReplyDeadlineUnfinishedWorkDocumentCodec.Codec.ToRecord(wire with
            { PayloadBase64 = Convert.ToBase64String(payload) });

    private static FormRecoveryPayload<ReplyDeadlineUnfinishedInput> Payload(ReplyDeadlineUnfinishedInput input) =>
        new(input, 1, 0, []);

    private static FormRecoveryPayload<ReplyDeadlineUnfinishedInput> Repeated(ReplyDeadlineUnfinishedInput input, int count) =>
        new(input, Math.Max(1, count), count, Enumerable.Range(1, count)
            .Select(i => new FormSubmittedInput<ReplyDeadlineUnfinishedInput>(input, i, i, FormSubmissionDescription.Returned))
            .ToArray());

    private static ReplyDeadlineUnfinishedInput Input() => new(
        1, "10/17/2026", TimeSpan.FromHours(12).Ticks + 1234,
        new MailReplyWatch("22222222222222222222222222222222", "33333333333333333333333333333333",
            MailReplyWatchMode.NoReplyDeadline, MailReplyWatchState.Waiting,
            Now.AddDays(1).AddTicks(1234), Now, Now, "Example", "Original subject",
            new MailReplyWatchSource(new MailSourceLifetimeClaim("account-a",
                "44444444444444444444444444444444", "message-a", "55555555555555555555555555555555"),
                "raw/original", new string('a', 64), "<original@example.test>", "sender@example.test",
                ["to@example.test"], [], [], false, Now, Now), null),
        "Asia/Kolkata", "en-US", "M/d/yyyy", "/", "System.Globalization.GregorianCalendar", 2049, null);

    private static ReplyDeadlineNativeAttemptFact Attempt() => new(
        "tapal.reply-deadline.22222222222222222222222222222222." + new string('a', 64),
        "33333333333333333333333333333333", true, true, true, true, null, false, true);

    private static ReplyDeadlineSubmittedObservation KnownWrite() => new(
        Now.AddDays(1).AddTicks(1234), true, true, true, true, true,
        new(true, true, true, 1, 1, 0, [Attempt()]));
}
