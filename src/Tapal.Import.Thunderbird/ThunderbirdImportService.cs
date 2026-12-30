using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mime;

namespace Tapal.Import.Thunderbird;

public sealed partial class ThunderbirdImportService
{
    private readonly ThunderbirdAddressBookParser addressBookParser;
    private readonly ThunderbirdFilterRuleParser filterRuleParser;

    public ThunderbirdImportService()
        : this(new ThunderbirdMboxParser(), new ThunderbirdAddressBookParser(), new ThunderbirdFilterRuleParser()) { }
    public ThunderbirdImportService(ThunderbirdMboxParser parser)
        : this(parser, new ThunderbirdAddressBookParser(), new ThunderbirdFilterRuleParser()) { }
    public ThunderbirdImportService(ThunderbirdMboxParser parser, ThunderbirdAddressBookParser addressBookParser)
        : this(parser, addressBookParser, new ThunderbirdFilterRuleParser()) { }
    public ThunderbirdImportService(ThunderbirdMboxParser parser,
        ThunderbirdAddressBookParser addressBookParser, ThunderbirdFilterRuleParser filterRuleParser)
    {
        // Preserve the constructor contract; production messages now use byte
        // readers. The legacy text parser remains a standalone compatibility API.
        ArgumentNullException.ThrowIfNull(parser);
        this.addressBookParser = addressBookParser ?? throw new ArgumentNullException(nameof(addressBookParser));
        this.filterRuleParser = filterRuleParser ?? throw new ArgumentNullException(nameof(filterRuleParser));
    }

    public Task<ThunderbirdImportResult> ImportAsync(
        ThunderbirdImportOptions options, ILocalMailStore store, CancellationToken cancellationToken,
        Func<LocalImportProgress, CancellationToken, ValueTask>? progress = null,
        Func<ThunderbirdImportProgress, CancellationToken, ValueTask>? detailedProgress = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ProfileDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.AccountDisplayName);
        ArgumentNullException.ThrowIfNull(options.MessageOptions);
        ArgumentNullException.ThrowIfNull(options.MessageOptions.MimeLimits);
        options.MessageOptions.MimeLimits.RequireLocalStoreCompatibility();
        ArgumentNullException.ThrowIfNull(options.MessageOptions.WireLimits);
        ArgumentNullException.ThrowIfNull(options.DiscoveryLimits);
        ArgumentNullException.ThrowIfNull(options.SelectedExternalRoots);
        ArgumentNullException.ThrowIfNull(options.AncillaryTraversalLimits);
        cancellationToken.ThrowIfCancellationRequested();
        if (options.OwnershipRunFingerprint is not { Length: 24 } run ||
            run.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            options.SourceRunStartedAtUtc is not { } started || started == DateTimeOffset.MinValue || started.Offset != TimeSpan.Zero)
            throw new ArgumentException("A durable Thunderbird run fingerprint and UTC start time are required.", nameof(options));
        if (options.MaxMessages is < 0)
            throw new ArgumentOutOfRangeException(nameof(options.MaxMessages));
        var snapshot = options with
        {
            ProfileDirectory = Path.GetFullPath(options.ProfileDirectory),
            MessageOptions = options.MessageOptions with
            {
                MimeLimits = options.MessageOptions.MimeLimits with { },
                WireLimits = options.MessageOptions.WireLimits with { }
            },
            DiscoveryLimits = options.DiscoveryLimits with { },
            SelectedExternalRoots = Array.AsReadOnly(options.SelectedExternalRoots.ToArray()),
            AncillaryTraversalLimits = options.AncillaryTraversalLimits with { }
        };
        snapshot.DiscoveryLimits.Validate();
        snapshot.AncillaryTraversalLimits.Validate();
        var policy = SourcePolicy(snapshot.MessageOptions);
        policy.Validate();
        // Account identity retains the pre-byte import's exact caller path key;
        // normalization for file access must not silently relocate existing mail.
        var account = new MailAccount($"thunderbird-{StableId(options.ProfileDirectory)}",
            snapshot.AccountDisplayName, "thunderbird-import@local", MailProviderKind.ThunderbirdImport, false);
        return new ImportExecution(snapshot, options.ProfileDirectory, policy, account, store, addressBookParser,
            filterRuleParser, progress, detailedProgress, cancellationToken).RunAsync();
    }

    private static LocalImportSourcePolicy SourcePolicy(MboxImportOptions options) => new(
        1, (int)options.Policy, options.MimeLimits.MaximumRawBytes, options.MimeLimits.MaximumMimeDepth,
        options.MimeLimits.MaximumEntities, options.MimeLimits.MaximumDecodedAttachmentBytes,
        options.MimeLimits.MaximumAggregateDecodedBytes, options.MimeLimits.MaximumProjectedTextCharacters,
        options.WireLimits.MaximumRecordBytes, options.WireLimits.MaximumEnvelopeBytes,
        options.MaximumThunderbirdHeaderBytes);

    private static string StableId(string value) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)))[..16];
}
