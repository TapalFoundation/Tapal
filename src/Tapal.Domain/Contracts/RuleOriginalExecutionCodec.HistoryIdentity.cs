namespace Tapal.Core.Contracts;

public static partial class RuleOriginalExecutionCodec
{
    // Derive only historical roster data from the actual bounded observation.
    // No effect request or trusted issuer can be obtained by parsing these bytes.
    public static bool TryDecodeHistorical(RuleOriginalExecutionObservationRequest expected,
        RuleOriginalExecutionObservation observation, out RuleOriginalHistoricalFacts? facts)
    {
        facts = null;
        if (expected is null || observation is null || observation.RosterFormatVersion is not (null or 1 or 4)) return false;
        try
        {
            var bytes = CopyBoundedBytes(observation.RosterBytes);
            using var document = ParseBoundedDocument(bytes);
            var roster = ReadRoster(document.RootElement);
            return TryDecodeHistorical(expected, roster.Identity, observation, out facts);
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or InvalidDataException or
            ArgumentException or OverflowException) { return false; }
    }
}
