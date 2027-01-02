using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;
using Tapal.Ai;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Calendar;
using Tapal.Core.Domain;
using Tapal.Core.Security;
using Tapal.Data.Store;
using Tapal.Mcp;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Release;

namespace Tapal.App.ViewModels;

public sealed partial class OnboardingViewModel : ViewModelBase
{
    private static readonly ProviderProfile GmailOAuthProviderProfile = new(
        "gmail",
        "Gmail",
        new MailServerEndpoint(string.Empty, 0, MailTransportSecurity.SslTls),
        new MailServerEndpoint(string.Empty, 0, MailTransportSecurity.SslTls),
        [MailAuthenticationKind.OAuth2Bearer],
        "Secure Google sign-in. Tapal never asks you to paste an OAuth token.");

    private static readonly ProviderProfile MicrosoftOAuthProviderProfile = new(
        "microsoft-graph",
        "Outlook / Microsoft 365",
        new MailServerEndpoint(string.Empty, 0, MailTransportSecurity.SslTls),
        new MailServerEndpoint(string.Empty, 0, MailTransportSecurity.SslTls),
        [MailAuthenticationKind.OAuth2Bearer],
        "Secure Microsoft sign-in for Outlook.com, Hotmail, and Microsoft 365.");

    private static readonly ProviderProfile CustomProviderProfile = new(
        "custom-imap-smtp",
        "Custom IMAP/SMTP",
        new MailServerEndpoint(string.Empty, 993, MailTransportSecurity.SslTls),
        new MailServerEndpoint(string.Empty, 587, MailTransportSecurity.StartTls),
        [MailAuthenticationKind.BasicPassword, MailAuthenticationKind.AppPassword, MailAuthenticationKind.OAuth2Bearer],
        "Enter the IMAP and SMTP settings from your mail host.");

    private static readonly IReadOnlyList<ProviderProfile> ProviderChoices =
        new[] { GmailOAuthProviderProfile, MicrosoftOAuthProviderProfile }
            .Concat(WellKnownProviderProfiles.All.Where(profile => profile.Id != "outlook-imap"))
            .Concat(new[] { CustomProviderProfile })
            .ToArray();

    private static readonly ProviderProfile DefaultProviderProfile = CustomProviderProfile;

    // This is the setup editor's intent, not a second provider/store owner.
    // A settled snapshot cannot be captured from inside an unfinished edit.
    private long setupInputRevision;
    private long setupPresentationRevision;
    private int setupInputTransitionDepth;
    internal long SetupInputRevision => Interlocked.Read(ref setupInputRevision);
    internal long SetupPresentationRevision => Interlocked.Read(ref setupPresentationRevision);
    internal bool IsSetupInputTransitionActive => setupInputTransitionDepth != 0 || setupNonSecretIngressDepth != 0;
    internal event Action? SetupInputTransitionExited;

    private sealed class SetupInputEdit
    {
        internal required Func<bool> Continuation;
        internal Action<long, long>? RecordOwnWrite;
        internal long InputRevision, PresentationRevision;
    }

    private SetupInputEdit CaptureSetupInputEdit(Func<bool>? continuation = null,
        Action<long, long>? recordOwnWrite = null) => new()
    {
        Continuation = continuation ?? (static () => true), RecordOwnWrite = recordOwnWrite,
        InputRevision = SetupInputRevision, PresentationRevision = SetupPresentationRevision
    };

    private bool OwnsSetupInputEdit(SetupInputEdit edit) =>
        edit.InputRevision == SetupInputRevision &&
        edit.PresentationRevision == SetupPresentationRevision && edit.Continuation();

    private bool SetSetupInputCore<T>(ref T field, T value, string name,
        Func<T, SetupInputEdit, bool>? changed = null, SetupInputEdit? edit = null, bool changesInput = true)
    {
        // Public writes always capture a NEW intent. Only explicit private
        // derived writes share this receipt; callback edits never inherit it.
        edit ??= CaptureSetupInputEdit();
        if (!OwnsSetupInputEdit(edit)) return false;
        if (changesInput) edit.InputRevision = Interlocked.Increment(ref setupInputRevision);
        edit.PresentationRevision = Interlocked.Increment(ref setupPresentationRevision);
        edit.RecordOwnWrite?.Invoke(edit.InputRevision, edit.PresentationRevision);
        if (!OwnsSetupInputEdit(edit)) return false;
        if (EqualityComparer<T>.Default.Equals(field, value)) return true;
        setupInputTransitionDepth++;
        try
        {
            OnPropertyChanging(name);
            if (!OwnsSetupInputEdit(edit)) return false;
            field = value;
            if (changed?.Invoke(value, edit) == false || !OwnsSetupInputEdit(edit)) return false;
            OnPropertyChanged(name);
            return OwnsSetupInputEdit(edit);
        }
        finally
        {
            setupInputTransitionDepth--;
            if (setupInputTransitionDepth == 0 && setupNonSecretIngressDepth == 0) SetupInputTransitionExited?.Invoke();
        }
    }

    internal bool TrySelectProviderOwned(ProviderProfile provider, ProviderSetupChoiceViewModel? choice,
        Func<bool> continuation, Action<long, long> recordOwnWrite, bool preserveProvider = false)
    {
        var edit = CaptureSetupInputEdit(continuation, recordOwnWrite);
        preserveExplicitProviderSelection = preserveProvider;
        if (choice is not null && !SetSetupInput(ref selectedProviderChoice, choice,
                nameof(SelectedProviderChoice), OnSelectedProviderChoiceChanged, edit)) return false;
        return OwnsSetupInputEdit(edit) && (ReferenceEquals(selectedProvider, provider) ||
            SetSetupInput(ref selectedProvider, provider, nameof(SelectedProvider), OnSelectedProviderChanged, edit));
    }

    // Explicitly discard only the exact current editor input. This does not
    // cancel or undo a provider request and never touches the saved credential.
    internal bool TryClearSecretAtRevision(long expectedInputRevision, Func<bool> continuation,
        Action<long, long> recordOwnWrite)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        ArgumentNullException.ThrowIfNull(recordOwnWrite);
        if (IsSetupInputTransitionActive || SetupInputRevision != expectedInputRevision) return false;
        var edit = CaptureSetupInputEdit(continuation, recordOwnWrite);
        var cleared = SetSetupInput(ref secret, string.Empty, nameof(Secret), OnSecretChanged, edit);
        // An exit observer may have accepted a newer input after the setter.
        return cleared && OwnsSetupInputEdit(edit) && string.IsNullOrEmpty(secret);
    }

    private readonly IOAuthProviderAvailability? oauthAvailability;
    private bool credentialUserNameWasEdited;
    private bool preserveExplicitProviderSelection;

    public OnboardingViewModel()
        : this(null)
    {
    }

    public OnboardingViewModel(IOAuthProviderAvailability? oauthAvailability)
    {
        this.oauthAvailability = oauthAvailability;
        SyncSelectedProviderChoice(SelectedProvider.Id);
        RefreshProviderDiagnostics();
    }

    internal void SetQuickStartProviderLock(bool locked) => preserveExplicitProviderSelection = locked;

    public IReadOnlyList<ProviderProfile> ProviderOptions { get; } = ProviderChoices;

    public IReadOnlyList<ProviderSetupChoiceViewModel> ProviderChoiceCards { get; } =
    [
        new("gmail", "Gmail", "Sign in with Google. No server settings or pasted tokens.", "Secure sign-in"),
        new("microsoft-graph", "Outlook / Microsoft", "Sign in with Microsoft for Outlook.com, Hotmail, and Microsoft 365.", "Secure sign-in"),
        new("icloud", "iCloud", "Apple Mail accounts can use an app-specific password when required.", "App password"),
        new("yahoo", "Yahoo", "Yahoo Mail can use app password or guided sign-in where available.", "App password"),
        new("fastmail", "Fastmail", "Fastmail accounts can use the provider's app-password flow.", "App password"),
        new("zoho", "Zoho", "Zoho Mail uses its documented server path and an app-specific password when required.", "App password"),
        new("gmx-com", "GMX.com", "Enable IMAP in GMX settings; use an app password when two-factor authentication is on.", "IMAP access"),
        new("mailbox-org", "mailbox.org", "Use your main mailbox email address; two-factor authentication requires an email app password.", "Mail credentials"),
        new("godaddy-professional", "GoDaddy", "GoDaddy Professional Email and hosted business mail.", "Hosted mail"),
        new("custom-imap-smtp", "Other mail host", "Use this only when Tapal cannot detect your provider.", "More options", IsManualSetup: true)
    ];

    public string ProviderSupportSummary => HasUsableEmailAddress
        ? "Tapal offers guided setup for Gmail, Outlook, Microsoft 365, iCloud, Yahoo, Fastmail, Zoho, GoDaddy, GMX.com, mailbox.org, and custom IMAP; available actions depend on your provider."
        : "Use the email address people already send to. Tapal will choose the simplest setup path after the address looks valid.";

    public string SetupGuideStageLabel
    {
        get
        {
            if (IsProviderDiagnosticsPanelVisible)
            {
                return "Check";
            }

            if (IsManualServerSettingsVisible)
            {
                return "Advanced";
            }

            if (HasUsableEmailAddress && IsManualServerEntry)
            {
                return "Details";
            }

            if (IsAdvancedServerSettingsOpen)
            {
                return "Options";
            }

            if (HasUsableEmailAddress)
            {
                return "Sign in";
            }

            return "Email";
        }
    }

    public string SetupGuideTitle => SetupGuideStageLabel switch
    {
        "Check" => "Review the setup check only if you asked for it",
        "Advanced" => "Use mail-host details only for custom providers",
        "Details" => "Use mail-host details only if needed",
        "Options" => "Service options are open",
        "Sign in" => "Use the recommended sign-in path",
        _ => "Start with one email address"
    };

    public string SetupGuideDetail
    {
        get
        {
            if (IsProviderDiagnosticsPanelVisible)
            {
                return "Setup checks summarize the current path without exposing message content. They stay hidden during normal setup.";
            }

            if (IsManualServerSettingsVisible)
            {
                return "Incoming and outgoing servers are for custom mail hosts. Gmail, Outlook, iCloud, Yahoo, Fastmail, Zoho, and other known providers should not require this screen first.";
            }

            if (IsAdvancedServerSettingsOpen)
            {
                return "You can choose a provider or authentication method here, then return to the simpler sign-in view when you are done.";
            }

            if (!HasUsableEmailAddress)
            {
                return "Tapal needs only the address first. Mail-service choices, sign-in guidance, and setup checks wait until they are useful.";
            }

            return IsManualServerEntry
                ? "Tapal did not find a simple hosted path yet. Continue only if you have setup details from your mail provider, or choose another mail service."
                : $"{SelectedMailServiceLabel} is recognized. Tapal keeps advanced details hidden and asks for the smallest sign-in detail needed.";
        }
    }

    public string SetupGuideNextStep
    {
        get
        {
            if (IsProviderDiagnosticsPanelVisible)
            {
                return "Next: review any warning, then test again or connect when the path is clear.";
            }

            if (IsManualServerSettingsVisible)
            {
                return "Next: enter the incoming and outgoing mail details exactly as your mail host provides them.";
            }

            if (IsAdvancedServerSettingsOpen)
            {
                return "Next: choose a mail service. Use Other mail host only when Tapal cannot recognize the provider.";
            }

            if (!HasUsableEmailAddress)
            {
                return "Next: type the address you already use.";
            }

            return IsManualServerEntry
                ? "Next: open service options if you have mail-host details."
                : IsNativeOAuthProvider
                    ? $"Next: continue to {SelectedMailServiceLabel} in your browser."
                : "Next: add the sign-in detail for this provider.";
        }
    }

    public string SetupGuideSafetyNote => !HasUsableEmailAddress && !IsAdvancedServerSettingsOpen
        ? "Tapal will not ask for passwords or mail-service details before the address looks valid."
        : IsNativeOAuthProvider
            ? "Your provider handles the password in its browser page. Tapal stores the resulting session securely on this device."
            : "Sign-in secrets and mail-service details stay on this device; setup checks and audit summaries avoid message bodies.";

    public string SetupGuideAccessibilityLabel =>
        $"Account setup guide. Stage: {SetupGuideStageLabel}. {SetupGuideTitle}. {SetupGuideNextStep}";

    public IReadOnlyList<OnboardingSetupGuideStepViewModel> SetupGuideSteps
    {
        get
        {
            var hasEmail = HasUsableEmailAddress;
            var hasRecommendation = hasEmail && !IsAdvancedServerSettingsOpen && !IsManualServerEntry;
            var signInVisible = IsCredentialEntryVisible;
            var advancedVisible = IsAdvancedServerSettingsOpen || IsProviderDiagnosticsPanelVisible;
            var customDetailsNeeded = hasEmail && IsManualServerEntry;

            return
            [
                BuildSetupGuideStep("01", "Email", hasEmail, !hasEmail, "One address starts detection."),
                BuildSetupGuideStep("02", "Recommendation", hasEmail, false, "Tapal picks the calmest mail-service path."),
                BuildSetupGuideStep("03", "Sign in", signInVisible && !hasRecommendation && !IsManualServerSettingsVisible, hasRecommendation, "Only the needed credential is shown."),
                BuildSetupGuideStep("04", "Advanced", advancedVisible || customDetailsNeeded, IsAdvancedServerSettingsOpen || customDetailsNeeded, "Mail-service details and setup checks stay optional.")
            ];
        }
    }

    public bool IsSetupGuideTimelineVisible =>
        HasUsableEmailAddress || IsAdvancedServerSettingsOpen || IsProviderDiagnosticsPanelVisible;

    public IReadOnlyList<MailAuthenticationKind> AuthenticationOptions { get; } =
        Enum.GetValues<MailAuthenticationKind>();

    public IReadOnlyList<MailTransportSecurity> SecurityOptions { get; } =
        [MailTransportSecurity.StartTls, MailTransportSecurity.SslTls];

    private ProviderProfile selectedProvider = DefaultProviderProfile;

    public ProviderProfile SelectedProvider
    {
        get => selectedProvider;
        set => SetSetupInput(ref selectedProvider, value, nameof(SelectedProvider), OnSelectedProviderChanged);
    }

    private MailAuthenticationKind selectedAuthenticationKind = DefaultProviderProfile.SupportedAuthentication[0];

    public MailAuthenticationKind SelectedAuthenticationKind
    {
        get => selectedAuthenticationKind;
        set => SetSetupInput(ref selectedAuthenticationKind, value, nameof(SelectedAuthenticationKind), OnSelectedAuthenticationKindChanged);
    }

    private string displayName = string.Empty;

    public string DisplayName
    {
        get => displayName;
        set => SetSetupInput(ref displayName, value, nameof(DisplayName));
    }

    private string emailAddress = string.Empty;

    public string EmailAddress
    {
        get => emailAddress;
        set => SetSetupInput(ref emailAddress, value, nameof(EmailAddress), OnEmailAddressChanged);
    }

    private string identityName = string.Empty;

    public string IdentityName
    {
        get => identityName;
        set => SetSetupInput(ref identityName, value, nameof(IdentityName));
    }

    private string aliasList = string.Empty;

    public string AliasList
    {
        get => aliasList;
        set => SetSetupInput(ref aliasList, value, nameof(AliasList));
    }

    private string credentialUserName = string.Empty;

    public string CredentialUserName
    {
        get => credentialUserName;
        set => SetSetupInput(ref credentialUserName, value, nameof(CredentialUserName), OnCredentialUserNameChanged);
    }

    private string secret = string.Empty;

    public string Secret
    {
        get => secret;
        set => SetSetupInput(ref secret, value, nameof(Secret), OnSecretChanged);
    }

    private string incomingHost = DefaultProviderProfile.Imap.Host;

    public string IncomingHost
    {
        get => incomingHost;
        set => SetSetupInput(ref incomingHost, value, nameof(IncomingHost), OnIncomingHostChanged);
    }

    private string incomingPort = DefaultProviderProfile.Imap.Port.ToString();

    public string IncomingPort
    {
        get => incomingPort;
        set => SetSetupInput(ref incomingPort, value, nameof(IncomingPort), OnIncomingPortChanged);
    }

    private MailTransportSecurity incomingSecurity = DefaultProviderProfile.Imap.Security;

    public MailTransportSecurity IncomingSecurity
    {
        get => incomingSecurity;
        set => SetSetupInput(ref incomingSecurity, value, nameof(IncomingSecurity), OnIncomingSecurityChanged);
    }

    private string outgoingHost = DefaultProviderProfile.Smtp.Host;

    public string OutgoingHost
    {
        get => outgoingHost;
        set => SetSetupInput(ref outgoingHost, value, nameof(OutgoingHost), OnOutgoingHostChanged);
    }

    private string outgoingPort = DefaultProviderProfile.Smtp.Port.ToString();

    public string OutgoingPort
    {
        get => outgoingPort;
        set => SetSetupInput(ref outgoingPort, value, nameof(OutgoingPort), OnOutgoingPortChanged);
    }

    private MailTransportSecurity outgoingSecurity = DefaultProviderProfile.Smtp.Security;

    public MailTransportSecurity OutgoingSecurity
    {
        get => outgoingSecurity;
        set => SetSetupInput(ref outgoingSecurity, value, nameof(OutgoingSecurity), OnOutgoingSecurityChanged);
    }

    private int maxMessagesPerFolder = 250;

    public int MaxMessagesPerFolder
    {
        get => maxMessagesPerFolder;
        set => SetSetupInput(ref maxMessagesPerFolder, value, nameof(MaxMessagesPerFolder));
    }

    private bool downloadBodies = true;

    public bool DownloadBodies
    {
        get => downloadBodies;
        set => SetSetupInput(ref downloadBodies, value, nameof(DownloadBodies));
    }

    private bool isAdvancedServerSettingsOpen;
    public bool IsAdvancedServerSettingsOpen
    {
        get => isAdvancedServerSettingsOpen;
        set => _ = SetSetupInput(ref isAdvancedServerSettingsOpen, value, nameof(IsAdvancedServerSettingsOpen),
            OnIsAdvancedServerSettingsOpenChanged, changesInput: false);
    }
    private bool isProviderDiagnosticsVisible;
    public bool IsProviderDiagnosticsVisible
    {
        get => isProviderDiagnosticsVisible;
        set => _ = SetSetupInput(ref isProviderDiagnosticsVisible, value, nameof(IsProviderDiagnosticsVisible),
            OnIsProviderDiagnosticsVisibleChanged, changesInput: false);
    }
    private string providerRecommendation = "Enter your email and Tapal will suggest the calmest setup path.";
    public string ProviderRecommendation
    {
        get => providerRecommendation;
        set => _ = SetSetupInput(ref providerRecommendation, value, nameof(ProviderRecommendation), changesInput: false);
    }
    private string providerDiagnosticsSummary = string.Empty;
    public string ProviderDiagnosticsSummary
    {
        get => providerDiagnosticsSummary;
        set => _ = SetSetupInput(ref providerDiagnosticsSummary, value, nameof(ProviderDiagnosticsSummary), changesInput: false);
    }

    private ProviderSetupChoiceViewModel? selectedProviderChoice;

    public ProviderSetupChoiceViewModel? SelectedProviderChoice
    {
        get => selectedProviderChoice;
        set => SetSetupInput(ref selectedProviderChoice, value, nameof(SelectedProviderChoice), OnSelectedProviderChoiceChanged);
    }

    public ObservableCollection<ProviderDiagnosticItemViewModel> ProviderDiagnostics { get; } = [];

    public string ProviderNotes => SelectedProvider.Notes;

    public bool HasUsableEmailAddress =>
        !string.IsNullOrWhiteSpace(EmailAddress) &&
        EmailAddress.Contains('@', StringComparison.Ordinal);

    public bool IsProviderSelectionVisible => HasUsableEmailAddress || IsAdvancedServerSettingsOpen;

    public bool IsProviderChoiceCardsVisible => IsProviderSelectionVisible && IsAdvancedServerSettingsOpen;

    public bool IsCredentialEntryVisible => HasUsableEmailAddress || IsAdvancedServerSettingsOpen;

    public bool IsGmailOAuthConfigured =>
        oauthAvailability?.IsProviderConfigured("gmail") ?? false;

    public bool IsMicrosoftOAuthConfigured =>
        oauthAvailability?.IsProviderConfigured("microsoft-graph") ?? false;

    public bool IsNativeOAuthProvider =>
        SelectedProvider.Id is "gmail" or "microsoft-graph";

    public bool IsSelectedProviderNativeOAuthConfigured => SelectedProvider.Id switch
    {
        "gmail" => IsGmailOAuthConfigured,
        "microsoft-graph" => IsMicrosoftOAuthConfigured,
        _ => false
    };

    public bool IsSelectedProviderUnconfiguredOAuthNoticeVisible =>
        IsNativeOAuthProvider && !IsSelectedProviderNativeOAuthConfigured;

    public bool IsGmailProviderSelected => SelectedProvider.Id is "gmail" or "gmail-imap";

    public bool IsIcloudProviderSelected =>
        string.Equals(SelectedProvider.Id, "icloud", StringComparison.OrdinalIgnoreCase);

    public bool CanSwitchGmailToAppPassword =>
        IsGmailOAuthConfigured && string.Equals(SelectedProvider.Id, "gmail", StringComparison.OrdinalIgnoreCase);

    public bool HasExternalAppPasswordGuide =>
        (string.Equals(SelectedProvider.Id, "gmail-imap", StringComparison.OrdinalIgnoreCase) &&
         SelectedAuthenticationKind == MailAuthenticationKind.AppPassword) ||
        IsIcloudProviderSelected;

    public string ExternalAppPasswordButtonLabel =>
        string.Equals(SelectedProvider.Id, "gmail-imap", StringComparison.OrdinalIgnoreCase)
            ? "Create Google App Password"
            : IsIcloudProviderSelected
                ? "Create App-Specific Password"
                : string.Empty;

    public string ExternalAppPasswordButtonText =>
        string.IsNullOrEmpty(ExternalAppPasswordButtonLabel)
            ? string.Empty
            : $"{ExternalAppPasswordButtonLabel} ↗";

    public string? ExternalAppPasswordUrl =>
        string.Equals(SelectedProvider.Id, "gmail-imap", StringComparison.OrdinalIgnoreCase)
            ? "https://myaccount.google.com/apppasswords"
            : IsIcloudProviderSelected
                ? "https://account.apple.com"
                : null;

    public string UnconfiguredOAuthNoticeText => SelectedProvider.Id switch
    {
        "microsoft-graph" =>
            "Microsoft sign-in will be enabled once Microsoft app credentials are configured for this build.",
        "gmail" =>
            "Google browser sign-in isn't enabled in this build. Use a Google App Password instead.",
        _ => "Secure browser sign-in isn't enabled for this service in this build."
    };

    public string QuickStartPasswordPlaceholder => SelectedProvider.Id switch
    {
        "gmail-imap" => "16-character Google App Password",
        "icloud" => "App-Specific Password",
        _ => SecretWatermark
    };

    public string DetectedMailServiceBadge => !HasUsableEmailAddress
        ? string.Empty
        : IsManualServerEntry
            ? "Custom IMAP / SMTP"
            : SelectedProvider.DisplayName;

    public bool IsRecommendedOAuthActionVisible =>
        HasUsableEmailAddress && IsNativeOAuthProvider && IsSelectedProviderNativeOAuthConfigured && !IsAdvancedServerSettingsOpen;

    public bool IsManualCredentialEntryVisible =>
        IsCredentialEntryVisible && !IsRecommendedOAuthActionVisible && !IsSelectedProviderUnconfiguredOAuthNoticeVisible;

    public bool IsManualConnectActionVisible => IsManualCredentialEntryVisible;

    public bool IsSecretEntryVisible => IsCredentialEntryVisible && !IsNativeOAuthProvider;

    public string ConnectAccountLabel => SelectedProvider.Id switch
    {
        "gmail" => "Continue with Google",
        "gmail-imap" => "Connect Gmail",
        "microsoft-graph" => "Continue with Microsoft",
        "icloud" => "Connect iCloud",
        _ => "Connect Account"
    };

    public bool IsSetupRecommendationVisible => HasUsableEmailAddress && !IsAdvancedServerSettingsOpen;

    public bool IsAuthenticationSummaryVisible => IsCredentialEntryVisible && !IsAdvancedServerSettingsOpen;

    public bool IsAuthenticationOptionsVisible => IsCredentialEntryVisible && IsAdvancedServerSettingsOpen;

    public bool IsManualServerEntry =>
        string.Equals(SelectedProvider.Id, CustomProviderProfile.Id, StringComparison.OrdinalIgnoreCase);

    public bool IsManualServerSettingsVisible => IsAdvancedServerSettingsOpen && IsManualServerEntry;

    public string ManualServerCardTitle => "Other mail host details";

    public string ManualServerCardDetail =>
        "Use this only when your mail provider gives you incoming and outgoing server settings. Recognized domains should stay on their suggested setup path; use your mail host's exact details for other addresses.";

    public string ManualServerIncomingSummary => string.IsNullOrWhiteSpace(IncomingHost)
        ? "Incoming mail host not entered yet"
        : $"Incoming mail: {IncomingHost.Trim()}:{IncomingPort.Trim()}";

    public string ManualServerOutgoingSummary => string.IsNullOrWhiteSpace(OutgoingHost)
        ? "Outgoing mail host not entered yet"
        : $"Outgoing mail: {OutgoingHost.Trim()}:{OutgoingPort.Trim()}";

    public string ManualServerSecuritySummary =>
        $"Security: incoming {FriendlySecurityLabel(IncomingSecurity)}, outgoing {FriendlySecurityLabel(OutgoingSecurity)}";

    public string ManualServerReadinessLabel =>
        string.IsNullOrWhiteSpace(IncomingHost) || string.IsNullOrWhiteSpace(OutgoingHost)
            ? "Waiting for host details"
            : "Ready for setup check";

    public string ManualServerAccessibilityLabel =>
        $"{ManualServerCardTitle}. {ManualServerReadinessLabel}. {ManualServerIncomingSummary}. {ManualServerOutgoingSummary}. {ManualServerSecuritySummary}";

    public string ProviderSummaryTitle => IsManualServerEntry
        ? "Details needed from your mail host"
        : "Recommended setup path";

    private string SelectedMailServiceLabel => SelectedProviderChoice?.Title ?? SelectedProvider.DisplayName;

    public string ProviderPathSummary => !HasUsableEmailAddress
        ? "Start with the address you already use."
        : IsManualServerEntry
            ? "Tapal can still connect this mailbox. Open service options only if your mail host gives you incoming and outgoing details."
            : SelectedAuthenticationKind == MailAuthenticationKind.OAuth2Bearer
                ? "Tapal found a secure sign-in path. Advanced mail-service details stay hidden unless sign-in needs attention."
                : "Tapal found the mail service. Use the password type shown below; advanced details stay hidden unless setup needs attention.";

    public string AuthenticationChoiceLabel => SelectedAuthenticationKind switch
    {
        MailAuthenticationKind.OAuth2Bearer => "Secure sign-in",
        MailAuthenticationKind.AppPassword => "App password",
        MailAuthenticationKind.BasicPassword => "Password",
        _ => SelectedAuthenticationKind.ToString()
    };

    public string CredentialHelpText => SelectedAuthenticationKind switch
    {
        MailAuthenticationKind.OAuth2Bearer when IsNativeOAuthProvider =>
            "Tapal will open your provider's secure sign-in page. Your password is entered only with Google or Microsoft, never into Tapal.",
        MailAuthenticationKind.OAuth2Bearer =>
            "Use the secure sign-in method supported by your mail host. Manual OAuth configuration is available only in service options.",
        MailAuthenticationKind.AppPassword =>
            "Use the app password from your mail service. Tapal stores it locally and uses it only to sync this account.",
        MailAuthenticationKind.BasicPassword =>
            "Use the password your mail host allows for mail apps. Tapal stores it locally and uses it only to sync this account.",
        _ =>
            "Use the sign-in detail required by your mail service. Tapal stores it locally and uses it only to sync this account."
    };

    public bool IsProviderRecoveryGuidanceVisible => IsManualCredentialEntryVisible;

    public string ProviderRecoveryTitle => SelectedProvider.Id switch
    {
        "gmail" => "Continue securely with Google",
        "microsoft-graph" => "Continue securely with Microsoft",
        "gmail-imap" => "Use Google sign-in first",
        "outlook-imap" or "godaddy-microsoft-365" => "Use Microsoft sign-in first",
        "icloud" => "Use an Apple app-specific password",
        "yahoo" => "Use a Yahoo app password",
        "fastmail" => "Use a Fastmail app password",
        "zoho" => "Use a Zoho app-specific password",
        "gmx-com" => "Enable GMX IMAP and check your password type",
        "mailbox-org" => "Use your mailbox.org email credentials",
        "godaddy-professional" => "Use GoDaddy's sign-in method",
        "custom-imap-smtp" => "Use your mail host's setup details",
        _ => SelectedAuthenticationKind switch
        {
            MailAuthenticationKind.AppPassword => "Use a provider app password",
            MailAuthenticationKind.OAuth2Bearer => "Use secure sign-in first",
            _ => "Use your provider's mail password"
        }
    };

    public string ProviderRecoveryPrimaryText => SelectedProvider.Id switch
    {
        "gmail" =>
            "Tapal opens Google in your browser and receives only the permission result. It stores refreshable access securely on this device.",
        "microsoft-graph" =>
            "Tapal opens Microsoft in your browser and receives only the permission result. Your organization may ask an administrator to approve mail access.",
        "gmail-imap" =>
            "Tapal's production path is Sign in with Google. App passwords stay as a fallback only when secure sign-in is not available.",
        "outlook-imap" or "godaddy-microsoft-365" =>
            "Tapal's production path is Microsoft sign-in for Outlook.com and Microsoft 365. Some organizations may ask an admin to approve mail access.",
        "icloud" =>
            "Create an app-specific password at account.apple.com under Sign-In and Security, then paste it into Tapal.",
        "yahoo" =>
            "Create an app password from Yahoo Account Security, then paste the generated one-time password into Tapal.",
        "fastmail" =>
            "Create a Fastmail app password in Settings, Privacy & Security, Connected apps & API tokens, then choose mail access.",
        "zoho" =>
            "Open Zoho Accounts, choose Security and App Passwords, then create a password for Tapal. Use the complete email address as the username.",
        "gmx-com" =>
            "In GMX Email > Settings > POP3 & IMAP, enable mail-app access and save. GMX disables this access by default.",
        "mailbox-org" =>
            "Use your main mailbox email address as the username. With two-factor authentication, open All settings > Security > Email app-passwords, create one for Tapal, and allow both IMAP and SMTP.",
        "godaddy-professional" =>
            "Use the password or app password your GoDaddy mailbox allows. If sending fails, confirm authenticated SMTP is enabled for the mailbox.",
        "custom-imap-smtp" =>
            "Keep your provider's help page nearby for incoming server, outgoing server, ports, security, and password type.",
        _ => SelectedAuthenticationKind switch
        {
            MailAuthenticationKind.AppPassword =>
                "Create the app password in your mail provider's security settings, then paste it into Tapal.",
            MailAuthenticationKind.OAuth2Bearer =>
                "Use the provider's secure sign-in path first. Tapal will keep advanced mail-service details hidden unless sign-in needs attention.",
            _ =>
                "Use the password your mail host allows for desktop mail apps."
        }
    };

    public string ProviderRecoverySecondaryText => SelectedProvider.Id switch
    {
        "gmail" =>
            "You can cancel before approval. Tapal does not create the account until Google completes secure sign-in.",
        "microsoft-graph" =>
            "You can cancel before approval. Tapal does not create the account until Microsoft completes secure sign-in.",
        "gmail-imap" =>
            "If you must use an app password, Google requires 2-Step Verification and may hide the option for work, school, security-key-only, or Advanced Protection accounts.",
        "outlook-imap" or "godaddy-microsoft-365" =>
            "If IMAP is disabled by policy, Tapal should guide a Microsoft reconnect instead of asking you to debug server settings.",
        "icloud" =>
            "Changing your Apple Account password revokes app-specific passwords, so Tapal should ask for a new one if sync stops.",
        "yahoo" =>
            "If Yahoo does not show the option, try a browser you normally use without private browsing; Yahoo controls eligibility.",
        "fastmail" =>
            "Fastmail uses one password per third-party app, so you can revoke Tapal without changing your main password.",
        "zoho" =>
            "Zoho's Server Configuration page is authoritative. Choose Other mail host if the account shows regional or organization-specific server names.",
        "gmx-com" =>
            SelectedAuthenticationKind == MailAuthenticationKind.AppPassword
                ? "For two-factor authentication, create a GMX application-specific password in Security Options for Tapal. GMX may turn IMAP access off after long inactivity."
                : "Without two-factor authentication, check your GMX email address and mail password. With two-factor authentication, choose App password in service options. IMAP may turn off after long inactivity.",
        "mailbox-org" =>
            "Without two-factor authentication, mailbox.org allows a mailbox password or a dedicated app password. For a custom domain, confirm the main login address and server details with mailbox.org.",
        "godaddy-professional" =>
            "Microsoft 365 hosted accounts should use the Microsoft sign-in path when it is available.",
        "custom-imap-smtp" =>
            "Tapal will hide these details again after setup so the mailbox feels simple day to day.",
        _ => SelectedAuthenticationKind switch
        {
            MailAuthenticationKind.AppPassword =>
                "If the provider rejects the password, create a fresh app password and paste it once.",
            MailAuthenticationKind.OAuth2Bearer =>
                "If sign-in expires later, Tapal should show a reconnect prompt instead of a technical error.",
            _ =>
                "If the provider rejects the password, check whether it requires an app password for third-party mail apps."
        }
    };

    public bool IsProviderDiagnosticsPromptVisible => HasUsableEmailAddress && !IsNativeOAuthProvider;

    public bool IsProviderDiagnosticsPanelVisible => IsProviderDiagnosticsVisible && HasUsableEmailAddress;

    public string ProviderSelectionStatus =>
        !HasUsableEmailAddress
            ? "Type your email to get the simplest setup path."
            : IsManualServerEntry
                ? "Other mail host selected. Tapal will guide mail-service details only when they are needed."
                : $"{SelectedMailServiceLabel} selected. Tapal will ask only for the details needed to connect.";

    public string SecretWatermark => SelectedAuthenticationKind switch
    {
        MailAuthenticationKind.OAuth2Bearer => "Secure sign-in token",
        MailAuthenticationKind.AppPassword => "App password",
        MailAuthenticationKind.BasicPassword => "Mail password",
        _ => "Sign-in secret"
    };

    private static OnboardingSetupGuideStepViewModel BuildSetupGuideStep(
        string number,
        string label,
        bool isReady,
        bool isCurrent,
        string detail)
    {
        var state = isCurrent
            ? "Now"
            : isReady
                ? "Ready"
                : "Later";

        return new OnboardingSetupGuideStepViewModel(
            number,
            label,
            state,
            detail,
            isCurrent,
            isReady);
    }

    private static string FriendlySecurityLabel(MailTransportSecurity security) => security switch
    {
        MailTransportSecurity.SslTls => "SSL/TLS",
        MailTransportSecurity.StartTls => "STARTTLS",
        MailTransportSecurity.None => "none",
        _ => security.ToString()
    };

    private bool NotifySetupProperties(SetupInputEdit edit, params string[] properties)
    {
        foreach (var property in properties)
        {
            if (!OwnsSetupInputEdit(edit)) return false;
            OnPropertyChanged(property);
        }
        return OwnsSetupInputEdit(edit);
    }

    private bool NotifySetupGuideChanged(SetupInputEdit edit) => NotifySetupProperties(edit,
        nameof(SetupGuideStageLabel), nameof(SetupGuideTitle), nameof(SetupGuideDetail),
        nameof(SetupGuideNextStep), nameof(SetupGuideSafetyNote), nameof(SetupGuideAccessibilityLabel),
        nameof(SetupGuideSteps), nameof(IsSetupGuideTimelineVisible));

    private bool NotifyManualServerCardChanged(SetupInputEdit edit) => NotifySetupProperties(edit,
        nameof(ManualServerCardTitle), nameof(ManualServerCardDetail), nameof(ManualServerIncomingSummary),
        nameof(ManualServerOutgoingSummary), nameof(ManualServerSecuritySummary),
        nameof(ManualServerReadinessLabel), nameof(ManualServerAccessibilityLabel));

    private bool NotifySetupDerivedPresentationChanged(SetupInputEdit edit) => NotifySetupProperties(edit,
        nameof(ProviderNotes), nameof(IsManualServerEntry), nameof(IsManualServerSettingsVisible),
        nameof(ProviderSelectionStatus), nameof(ProviderSummaryTitle), nameof(ProviderPathSummary),
        nameof(IsNativeOAuthProvider), nameof(IsSelectedProviderNativeOAuthConfigured),
        nameof(IsSelectedProviderUnconfiguredOAuthNoticeVisible), nameof(IsGmailProviderSelected),
        nameof(IsIcloudProviderSelected), nameof(CanSwitchGmailToAppPassword),
        nameof(HasExternalAppPasswordGuide), nameof(ExternalAppPasswordButtonLabel), nameof(ExternalAppPasswordButtonText),
        nameof(ExternalAppPasswordUrl), nameof(UnconfiguredOAuthNoticeText),
        nameof(QuickStartPasswordPlaceholder), nameof(DetectedMailServiceBadge),
        nameof(IsRecommendedOAuthActionVisible), nameof(IsManualCredentialEntryVisible),
        nameof(IsManualConnectActionVisible), nameof(IsSecretEntryVisible), nameof(ConnectAccountLabel));

    private bool OnSelectedProviderChanged(ProviderProfile value, SetupInputEdit edit)
    {
        if (!SetSetupInput(ref incomingHost, value.Imap.Host, nameof(IncomingHost), OnIncomingHostChanged, edit) ||
            !SetSetupInput(ref incomingPort, value.Imap.Port.ToString(), nameof(IncomingPort), OnIncomingPortChanged, edit) ||
            !SetSetupInput(ref incomingSecurity, value.Imap.Security, nameof(IncomingSecurity), OnIncomingSecurityChanged, edit) ||
            !SetSetupInput(ref outgoingHost, value.Smtp.Host, nameof(OutgoingHost), OnOutgoingHostChanged, edit) ||
            !SetSetupInput(ref outgoingPort, value.Smtp.Port.ToString(), nameof(OutgoingPort), OnOutgoingPortChanged, edit) ||
            !SetSetupInput(ref outgoingSecurity, value.Smtp.Security, nameof(OutgoingSecurity), OnOutgoingSecurityChanged, edit) ||
            !SetSetupInput(ref selectedAuthenticationKind, value.SupportedAuthentication[0],
                nameof(SelectedAuthenticationKind), OnSelectedAuthenticationKindChanged, edit)) return false;
        return NotifySetupDerivedPresentationChanged(edit) &&
            NotifyManualServerCardChanged(edit) && NotifyProviderRecoveryGuidanceChanged(edit) &&
            NotifySetupGuideChanged(edit) && SyncSelectedProviderChoice(value.Id, edit) && RefreshProviderDiagnostics(edit);
    }

    private bool OnSelectedProviderChoiceChanged(ProviderSetupChoiceViewModel? value, SetupInputEdit edit)
    {
        if (value is null) return OwnsSetupInputEdit(edit);
        var targetId = string.Equals(value.ProviderId, "gmail", StringComparison.OrdinalIgnoreCase) && !IsGmailOAuthConfigured
            ? "gmail-imap"
            : value.ProviderId;
        var provider = ProviderOptions.FirstOrDefault(
            item => string.Equals(item.Id, targetId, StringComparison.OrdinalIgnoreCase));
        if (provider is null) return OwnsSetupInputEdit(edit);
        if (!SetSetupInput(ref selectedProvider, provider, nameof(SelectedProvider), OnSelectedProviderChanged, edit)) return false;
        return !value.IsManualSetup || SetSetupInput(ref isAdvancedServerSettingsOpen, true,
            nameof(IsAdvancedServerSettingsOpen), OnIsAdvancedServerSettingsOpenChanged, edit, changesInput: false);
    }

    private bool OnSelectedAuthenticationKindChanged(MailAuthenticationKind value, SetupInputEdit edit) =>
        NotifySetupProperties(edit, nameof(SecretWatermark), nameof(QuickStartPasswordPlaceholder),
            nameof(AuthenticationChoiceLabel), nameof(CredentialHelpText), nameof(ProviderPathSummary),
            nameof(HasExternalAppPasswordGuide), nameof(ExternalAppPasswordButtonLabel), nameof(ExternalAppPasswordButtonText),
            nameof(ExternalAppPasswordUrl), nameof(DetectedMailServiceBadge)) &&
        NotifyProviderRecoveryGuidanceChanged(edit) && NotifySetupGuideChanged(edit) && RefreshProviderDiagnostics(edit);

    private bool OnEmailAddressChanged(string value, SetupInputEdit edit)
    {
        if (!SyncCredentialUserName(value, edit) ||
            !NotifySetupProperties(edit, nameof(HasUsableEmailAddress), nameof(IsProviderSelectionVisible),
                nameof(IsProviderChoiceCardsVisible), nameof(IsCredentialEntryVisible),
                nameof(IsRecommendedOAuthActionVisible), nameof(IsSelectedProviderUnconfiguredOAuthNoticeVisible),
                nameof(IsManualCredentialEntryVisible), nameof(IsManualConnectActionVisible),
                nameof(IsSecretEntryVisible), nameof(IsSetupRecommendationVisible),
                nameof(IsAuthenticationSummaryVisible), nameof(IsAuthenticationOptionsVisible),
                nameof(ProviderSupportSummary), nameof(ProviderSelectionStatus),
                nameof(ProviderSummaryTitle), nameof(ProviderPathSummary), nameof(DetectedMailServiceBadge)) ||
            !NotifyProviderRecoveryGuidanceChanged(edit) || !NotifySetupGuideChanged(edit)) return false;
        if (string.IsNullOrWhiteSpace(value) || !value.Contains('@', StringComparison.Ordinal))
        {
            return SetSetupInput(ref providerRecommendation,
                    "Enter your email and Tapal will suggest the calmest setup path.", nameof(ProviderRecommendation),
                    edit: edit, changesInput: false) &&
                SetSetupInput(ref isProviderDiagnosticsVisible, false, nameof(IsProviderDiagnosticsVisible),
                    OnIsProviderDiagnosticsVisibleChanged, edit, changesInput: false) &&
                NotifySetupProperties(edit, nameof(IsProviderDiagnosticsPromptVisible), nameof(IsProviderDiagnosticsPanelVisible),
                    nameof(DetectedMailServiceBadge)) &&
                NotifySetupGuideChanged(edit) && RefreshProviderDiagnostics(edit);
        }
        var discovery = ProviderProfileResolver.Discover(value, oauthAvailability);
        var setup = ProviderProfileResolver.Resolve(value);
        var provider = ResolveSetupProvider(discovery, setup);
        if (!SetSetupInput(ref providerRecommendation, BuildProviderRecommendation(discovery, setup, provider),
                nameof(ProviderRecommendation), edit: edit, changesInput: false)) return false;
        if (!preserveExplicitProviderSelection && provider is not null && provider != selectedProvider &&
            !SetSetupInput(ref selectedProvider, provider, nameof(SelectedProvider), OnSelectedProviderChanged, edit)) return false;
        return NotifySetupProperties(edit, nameof(ProviderSelectionStatus), nameof(IsProviderDiagnosticsPromptVisible),
                nameof(IsProviderDiagnosticsPanelVisible), nameof(DetectedMailServiceBadge)) &&
            NotifySetupGuideChanged(edit) && RefreshProviderDiagnostics(edit);
    }

    private bool OnIsAdvancedServerSettingsOpenChanged(bool value, SetupInputEdit edit) =>
        NotifySetupProperties(edit, nameof(IsProviderSelectionVisible), nameof(IsProviderChoiceCardsVisible),
            nameof(IsCredentialEntryVisible), nameof(IsRecommendedOAuthActionVisible),
            nameof(IsSelectedProviderUnconfiguredOAuthNoticeVisible), nameof(IsManualCredentialEntryVisible),
            nameof(IsManualConnectActionVisible), nameof(IsSecretEntryVisible),
            nameof(IsSetupRecommendationVisible), nameof(IsAuthenticationSummaryVisible),
            nameof(IsAuthenticationOptionsVisible), nameof(IsManualServerSettingsVisible), nameof(ProviderPathSummary)) &&
        NotifyManualServerCardChanged(edit) && NotifyProviderRecoveryGuidanceChanged(edit) && NotifySetupGuideChanged(edit);

    private bool OnIsProviderDiagnosticsVisibleChanged(bool value, SetupInputEdit edit) =>
        NotifySetupProperties(edit, nameof(IsProviderDiagnosticsPanelVisible)) && NotifySetupGuideChanged(edit);

    private bool OnIncomingHostChanged(string value, SetupInputEdit edit) =>
        NotifyManualServerCardChanged(edit) && RefreshProviderDiagnostics(edit);
    private bool OnIncomingPortChanged(string value, SetupInputEdit edit) =>
        NotifyManualServerCardChanged(edit) && RefreshProviderDiagnostics(edit);
    private bool OnIncomingSecurityChanged(MailTransportSecurity value, SetupInputEdit edit) =>
        NotifyManualServerCardChanged(edit) && RefreshProviderDiagnostics(edit);
    private bool OnOutgoingHostChanged(string value, SetupInputEdit edit) =>
        NotifyManualServerCardChanged(edit) && RefreshProviderDiagnostics(edit);
    private bool OnOutgoingPortChanged(string value, SetupInputEdit edit) =>
        NotifyManualServerCardChanged(edit) && RefreshProviderDiagnostics(edit);
    private bool OnOutgoingSecurityChanged(MailTransportSecurity value, SetupInputEdit edit) =>
        NotifyManualServerCardChanged(edit) && RefreshProviderDiagnostics(edit);

    private bool RefreshProviderDiagnostics(SetupInputEdit? edit = null)
    {
        edit ??= CaptureSetupInputEdit();
        if (!OwnsSetupInputEdit(edit)) return false;
        var report = ProviderSetupDiagnostics.Analyze(CreateProviderDiagnosticsRequest());
        return ApplyProviderDiagnosticsReportOwned(report, edit);
    }

    public ProviderDiagnosticsRequest CreateProviderDiagnosticsRequest() =>
        new(
            EmailAddress,
            SelectedProvider,
            new MailServerEndpoint(
                IncomingHost,
                TryParsePort(IncomingPort),
                IncomingSecurity),
            new MailServerEndpoint(
                OutgoingHost,
                TryParsePort(OutgoingPort),
                OutgoingSecurity),
            SelectedAuthenticationKind,
            CredentialUserName,
            Secret);

    public void ApplyProviderDiagnosticsReport(ProviderDiagnosticsReport report)
    {
        var edit = CaptureSetupInputEdit();
        edit.PresentationRevision = Interlocked.Increment(ref setupPresentationRevision);
        _ = ApplyProviderDiagnosticsReportOwned(report, edit);
    }

    private bool ApplyProviderDiagnosticsReportOwned(ProviderDiagnosticsReport report, SetupInputEdit edit)
    {
        if (!OwnsSetupInputEdit(edit)) return false;
        ProviderDiagnostics.Clear();
        foreach (var item in report.Items)
        {
            if (!OwnsSetupInputEdit(edit)) return false;
            ProviderDiagnostics.Add(new ProviderDiagnosticItemViewModel(item));
        }
        return SetSetupInput(ref providerDiagnosticsSummary, report.Summary,
            nameof(ProviderDiagnosticsSummary), edit: edit, changesInput: false);
    }

    private bool OnCredentialUserNameChanged(string value, SetupInputEdit edit) =>
        OnCredentialUserNameChanged(value, edit, automatic: false);

    private bool OnCredentialUserNameChanged(string value, SetupInputEdit edit, bool automatic)
    {
        // A callback's public edit is never mislabeled as the original
        // automatic email-to-username derivation.
        if (!RefreshProviderDiagnostics(edit)) return false;
        if (!automatic) credentialUserNameWasEdited = !string.IsNullOrWhiteSpace(value);
        return OwnsSetupInputEdit(edit);
    }

    private bool OnSecretChanged(string value, SetupInputEdit edit) => RefreshProviderDiagnostics(edit);

    private static int TryParsePort(string value) =>
        int.TryParse(value, out var port) ? port : 0;

    private bool NotifyProviderRecoveryGuidanceChanged(SetupInputEdit edit) => NotifySetupProperties(edit,
        nameof(IsProviderRecoveryGuidanceVisible), nameof(ProviderRecoveryTitle),
        nameof(ProviderRecoveryPrimaryText), nameof(ProviderRecoverySecondaryText));

    private ProviderProfile? ResolveSetupProvider(
        ProviderDiscoveryResult discovery,
        ProviderSetupRecommendation setup)
    {
        var discoveryProvider = ProviderOptions.FirstOrDefault(
            item => string.Equals(item.Id, discovery.Id, StringComparison.OrdinalIgnoreCase));
        if (discoveryProvider is not null)
        {
            return discoveryProvider;
        }

        if (setup.Profile is not null)
        {
            return ProviderOptions.FirstOrDefault(
                item => string.Equals(item.Id, setup.Profile.Id, StringComparison.OrdinalIgnoreCase));
        }

        return ProviderOptions.FirstOrDefault(
            item => string.Equals(item.Id, setup.Id, StringComparison.OrdinalIgnoreCase));
    }

    private bool SyncSelectedProviderChoice(string providerId, SetupInputEdit? edit = null)
    {
        edit ??= CaptureSetupInputEdit();
        var mappedId = string.Equals(providerId, "gmail-imap", StringComparison.OrdinalIgnoreCase) && !IsGmailOAuthConfigured
            ? "gmail"
            : providerId;
        var choice = ProviderChoiceCards.FirstOrDefault(
            item => string.Equals(item.ProviderId, mappedId, StringComparison.OrdinalIgnoreCase));
        if (choice == selectedProviderChoice) return OwnsSetupInputEdit(edit);
        // The original automatic card synchronization does not select the
        // provider again. Public card edits still run their normal hook.
        return SetSetupInput(ref selectedProviderChoice, choice, nameof(SelectedProviderChoice), edit: edit);
    }

    private static string BuildProviderRecommendation(
        ProviderDiscoveryResult discovery,
        ProviderSetupRecommendation setup,
        ProviderProfile? selectedProvider)
    {
        if (setup.RequiresManualServerEntry)
        {
            return "Other mail host: use the details from your mail provider. Tapal keeps advanced details closed so common accounts stay simple.";
        }

        return discovery.SetupFlow == AccountSetupFlow.OAuth
            ? $"{discovery.DisplayName}: secure provider sign-in is ready. {discovery.UserAction}"
            : $"{discovery.DisplayName}: {discovery.UserAction}";
    }

    private bool SyncCredentialUserName(string value, SetupInputEdit edit)
    {
        if (credentialUserNameWasEdited) return OwnsSetupInputEdit(edit);
        return SetSetupInput(ref credentialUserName, value, nameof(CredentialUserName),
            (accepted, current) => OnCredentialUserNameChanged(accepted, current, automatic: true), edit);
    }
}
