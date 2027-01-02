using System.Runtime.InteropServices;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Abstractions.Productivity;
using Innvt.Framework.Abstractions.Storage;
using Innvt.Framework.AI.Abstractions;
using Innvt.Framework.AI.Ava;
using Innvt.Framework.Contracts.Crypto;
using Innvt.Framework.Core.Layout;
using Innvt.Framework.Core.Lifecycle;
using Innvt.Framework.Core.Presentation;
using Innvt.Framework.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.Application.Features.Mail.SavedSearches;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Bootstrap;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Infrastructure.Features.Mail.SavedSearches;
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;
using Tapal.Providers.ImapSmtp.Sync;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Providers.OAuth;
using Tapal.Release;

namespace Tapal.App.Composition;

public static partial class AppCompositionRoot
{
    public static ServiceProvider Build(
        string? rootDirectory = null,
        bool? prefersReducedMotion = null,
        bool? prefersDarkTheme = null,
        IPlatformServices? platformServices = null,
        bool liveUiPresentationActor = false,
        StatusPresentationActorBinding? headlessPresentationActor = null,
        StatusPresentationHeadlessActor? mcpPresentationHost = null,
        TapalApplicationExtent? applicationExtent = null,
        IExistingPrivateDiagnosticRootFactory? existingDiagnosticRootFactory = null) =>
        BuildCore(rootDirectory, prefersReducedMotion, prefersDarkTheme, platformServices,
            liveUiPresentationActor, headlessPresentationActor, mcpPresentationHost, null, null, applicationExtent: applicationExtent,
            existingDiagnosticRootFactory: existingDiagnosticRootFactory);

    public static ServiceProvider BuildForSelectedProfile(RuleDesktopProfileSelection selectedProfile,
        bool liveUiPresentationActor = false, TapalApplicationExtent? applicationExtent = null,
        IExistingPrivateDiagnosticRootFactory? existingDiagnosticRootFactory = null) =>
        BuildCore(null, null, null, null, liveUiPresentationActor, null, null,
            selectedProfile ?? throw new ArgumentNullException(nameof(selectedProfile)), null, applicationExtent: applicationExtent,
            existingDiagnosticRootFactory: existingDiagnosticRootFactory);

    public static ServiceProvider BuildForSelectedProfile(RuleDesktopProfileSelection selectedProfile,
        IPlatformServices exactOwnedProfilePlatform,
        Func<IRuleFreshProfileCreationIssuer?, IRuleContinuityNativeBacking> actualHostNativeFactory,
        bool liveUiPresentationActor = false, TapalApplicationExtent? applicationExtent = null,
        IExistingPrivateDiagnosticRootFactory? existingDiagnosticRootFactory = null) =>
        BuildCore(null, null, null, exactOwnedProfilePlatform ?? throw new ArgumentNullException(nameof(exactOwnedProfilePlatform)),
            liveUiPresentationActor, null, null, selectedProfile ?? throw new ArgumentNullException(nameof(selectedProfile)),
            actualHostNativeFactory ?? throw new ArgumentNullException(nameof(actualHostNativeFactory)), applicationExtent: applicationExtent,
            existingDiagnosticRootFactory: existingDiagnosticRootFactory);

    private static ServiceProvider BuildCore(string? rootDirectory, bool? prefersReducedMotion,
        bool? prefersDarkTheme, IPlatformServices? platformServices, bool liveUiPresentationActor,
        StatusPresentationActorBinding? headlessPresentationActor,
        StatusPresentationHeadlessActor? mcpPresentationHost, RuleDesktopProfileSelection? selectedProfile,
        Func<IRuleFreshProfileCreationIssuer?, IRuleContinuityNativeBacking>? configuredNativeFactory,
        ConfiguredProfileComposition? configuredProfile = null, TapalApplicationExtent? applicationExtent = null,
        IExistingPrivateDiagnosticRootFactory? existingDiagnosticRootFactory = null)
    {
        if (applicationExtent?.IsTaskJournalPreview == true)
        {
            if (rootDirectory is null || platformServices is not null || selectedProfile is not null ||
                configuredNativeFactory is not null || configuredProfile is not null || mcpPresentationHost is not null)
                throw new ArgumentException("The synthetic Task/Journal preview requires its isolated development composition.");
            LocalDevelopmentPlatformServices.RequireExistingIsolatedRootDirectory(rootDirectory);
        }
        if (liveUiPresentationActor && headlessPresentationActor is not null)
            throw new ArgumentException("Live UI and headless presentation actor bindings are mutually exclusive.");
        if (headlessPresentationActor is not null && !headlessPresentationActor.IsHeadless)
            throw new ArgumentException("The explicit headless presentation actor must be a headless binding.",
                nameof(headlessPresentationActor));
        if (mcpPresentationHost is not null &&
            !ReferenceEquals(mcpPresentationHost.Binding, headlessPresentationActor))
            throw new ArgumentException("The MCP result host must own the exact headless presentation binding.",
                nameof(mcpPresentationHost));

        if (selectedProfile is not null)
        {
            if (rootDirectory is not null ||
                (configuredNativeFactory is null && (platformServices is not null ||
                    !(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()))) ||
                (configuredNativeFactory is not null && (platformServices is null ||
                    !(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() || OperatingSystem.IsIOS() || OperatingSystem.IsAndroid()))))
                throw new ArgumentException("Selected production profiles require the exact configured native platform or supported desktop route.");
            selectedProfile.RequireExistingRouting();
        }

        var services = new ServiceCollection();
        var capturedApplicationExtent = applicationExtent ?? TapalApplicationExtent.Full;
        services.AddSingleton(capturedApplicationExtent);

        if (configuredProfile is not null)
        {
            services.AddSingleton(configuredProfile.Domain);
            services.AddSingleton(configuredProfile.DocumentBindings);
            services.AddSingleton<IProfileMutationDomainLifetime>(configuredProfile);
            services.AddSingleton<IProfileDocumentMutationBindingLifetime>(configuredProfile);
            services.AddSingleton<IProfileDocumentCaptureLifetime>(configuredProfile);
            services.AddSingleton<ProfileDocumentCapture>(_ => configuredProfile.RequireDocumentCapture());
            services.AddSingleton<ProfileExportCoordinator>(_ => configuredProfile.RequireExportCoordinator());
            // The selected constructor preholds the sole actual physical source
            // and adapter. This deferred factory never constructs a second owner.
            services.AddSingleton<ProfileSoundAssetCapture>(_ => configuredProfile.RequireSoundCapture());
        }

        // The rail preference owner and external-link preference owner have no
        // separate runtime instance to replace across configured or ordinary startup.
        services.AddSingleton<RightRailModulePreferenceService>();
        services.AddSingleton<ExternalLinkPreferenceService>();
        services.AddSingleton<IAppUninstallPlanner, AppUninstallPlanner>();
        services.AddSingleton<TapalUninstallPlanService>();
        services.AddSingleton<IAppUpdateManifestEvaluator, AppUpdateManifestEvaluator>();
        services.AddSingleton<TapalUpdateManifestEvaluationService>();
        services.AddSingleton<IAdaptivePostureNavigationPlanner, AdaptivePostureNavigationPlanner>();
        services.AddSingleton<ICrossDeviceContinuityHandoffCoordinator>(_ => new CrossDeviceContinuityHandoffCoordinator());
        services.AddSingleton<IGlanceProjectionEvaluator, GlanceProjectionEvaluator>();
        services.AddSingleton<IMultimodalInputMaterialResolver, MultimodalInputMaterialResolver>();
        services.AddSingleton<TapalMultiDeviceSurfaceCoordinator>();
        if (existingDiagnosticRootFactory is not null)
        {
            services.AddSingleton(existingDiagnosticRootFactory);
        }
        services.AddSingleton<IRetainedFileHandoffCoordinator>(_ =>
            new RetainedFileHandoffCoordinator(new RetainedFilePlatformCapabilities(
                SupportsReadOnlyOpen: true,
                SupportsStagingCopy: true,
                SupportsExternalLaunch: true,
                SupportsUriGrant: false,
                SupportsQuarantineMetadata: false)));
        services.AddSingleton<TapalRetainedAttachmentHandoffAdapter>();

        if (liveUiPresentationActor)
            services.AddSingleton(StatusPresentationActorBinding.ForCurrentUiThread());
        else if (headlessPresentationActor is not null)
            services.AddSingleton(headlessPresentationActor);
        if (mcpPresentationHost is not null)
            services.AddSingleton(mcpPresentationHost);

        services.AddSingleton<IPlatformServices>(_ =>
            selectedProfile is not null ? platformServices ?? new RuleProfilePlatformServices(selectedProfile) :
            platformServices ??
            (rootDirectory is null
                ? new DesktopPlatformServices()
                : new LocalDevelopmentPlatformServices(rootDirectory, prefersReducedMotion, prefersDarkTheme)));
        services.AddSingleton<ISecretStore>(serviceProvider =>
            serviceProvider.GetRequiredService<IPlatformServices>().SecretStore);
        services.AddSingleton(serviceProvider =>
        {
            var paths = serviceProvider.GetRequiredService<IPlatformServices>().Paths;
            if (selectedProfile is not null) { selectedProfile.RequireExistingRouting(); return selectedProfile.Options; }
            return new TapalStoreOptions(
                DatabasePath: Path.Combine(paths.DataDirectory, "tapal.db"),
                BlobRoot: Path.Combine(paths.DataDirectory, "blobs"),
                EncryptAtRest: true,
                EnableFullTextSearch: true);
        });
        if (selectedProfile is not null)
            RuleOriginalProfileComposition.RegisterSelectedProfile(services, selectedProfile,
                configuredNativeFactory ?? (_ => new DesktopRuleContinuityNativeBacking(null)));
        services.AddSingleton<Tapal.Mime.SelectedOriginalFutureProtectionObserver>();
        services.AddSingleton(serviceProvider =>
        {
            var store = new SqliteLocalMailStore(
                serviceProvider.GetRequiredService<TapalStoreOptions>(),
                serviceProvider.GetRequiredService<IPlatformServices>().SecretStore,
                serviceProvider.GetRequiredService<IRetainedMailRuleDocumentIssuer>());
            store.BindFutureExecutionSecurityObserver(serviceProvider.GetRequiredService<Tapal.Mime.SelectedOriginalFutureProtectionObserver>());
            var cleaningPublisher=serviceProvider.GetRequiredService<CleaningOperationBatchStore>();
            store.BindOriginalCleaningBatchPublicationIssuer(cleaningPublisher);
            cleaningPublisher.BindOriginalMailingListFrozenCohortStore(store);
            configuredProfile?.RetainConstructedMailStore(store);
            if (selectedProfile is not null)
            {
                store.BindRuleOriginalContinuityIssuer(serviceProvider.GetRequiredService<IRuleOriginalContinuityStoreIssuer>());
                store.BindRuleOriginalSourceInspector(serviceProvider.GetRequiredService<IRuleOriginalSourceContinuityInspector>());
            }
            if (configuredProfile is not null) store.BindProfileMutationDomain(configuredProfile.Domain);
            return store;
        });
        services.AddSingleton<ILocalMailStore>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        if (selectedProfile is not null)
        {
            services.AddSingleton<IRuleOriginalSourceSnapshotStore>(serviceProvider =>
                serviceProvider.GetRequiredService<SqliteLocalMailStore>());
            services.AddSingleton<IRuleOriginalSourceStoreLifetime>(serviceProvider =>
                serviceProvider.GetRequiredService<SqliteLocalMailStore>());
            services.AddSingleton<IClaimedProviderCompletionStore>(serviceProvider =>
                serviceProvider.GetRequiredService<SqliteLocalMailStore>());
            services.AddSingleton<IClaimedProviderCompletionLifetime>(serviceProvider =>
                serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        }
        services.AddSingleton<Innvt.Framework.Chat.Abstractions.IPeerChatHistoryStore>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<IGraphSelectedContactFolderStore>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<INotificationBadgeStore>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<LocalStoreRecoveryService>();
        services.AddSingleton<IMailQueryService>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<IProviderObservedGmailSentStore>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<IMailQueryWindowService>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<IMailSubscriptionCatalogueStore>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<IMailFutureRoutingLedgerStore>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<IAttachmentMemoryService>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<IAttachmentSourceVerificationService>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<IMailCommandService>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<IAccountSpecialFolderPolicyStore>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<IPersonalInformationService>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<IAgentAuditStore>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<IMcpAuditSink, PersistentMcpAuditSink>();
        services.AddSingleton<IMcpClientRegistry>(serviceProvider =>
            new SecretStoreMcpClientRegistry(
                serviceProvider.GetRequiredService<IPlatformServices>().SecretStore));
        services.AddSingleton<HelperAccessPreferenceService>();
        services.AddSingleton<IHelperAccessPreferences>(provider => provider.GetRequiredService<HelperAccessPreferenceService>());
        services.AddSingleton<IMcpRequestAdmission>(provider => provider.GetRequiredService<HelperAccessPreferenceService>());
        services.AddSingleton<HelperAccessCoordinator>();
        services.AddSingleton<IMcpRateLimiter, InMemoryMcpRateLimiter>();
        services.AddSingleton<IMcpToolExecutor, McpToolExecutor>();
        services.AddSingleton<McpJsonRpcEndpoint>();
        services.AddSingleton<McpStdioServer>();
        services.AddSingleton<McpSdkStdioServer>();
        services.AddSingleton<IMcpLoopbackServer, McpLoopbackHttpServer>();
        services.AddSingleton(_ =>
            new McpConfigGenerator(
                new McpConfigGeneratorOptions(
                    Command: Environment.ProcessPath ?? "Tapal",
                    Arguments: [.. (selectedProfile is null ? new[] { "--mcp-stdio" } :
                        new[] { "--mcp-stdio", "--profile", selectedProfile.Binding.ProfileFingerprint }),
                        .. (capturedApplicationExtent.IsTaskJournalPreview ? new[] { "--task-journal-preview" } :
                            capturedApplicationExtent.IsMailReceivePreview ? new[] { "--mail-receive-preview" } : Array.Empty<string>())],
                    LoopbackEndpoint: new Uri("http://127.0.0.1:17873/mcp/"))
                {
                    DevelopmentRootDirectory = platformServices is null ? rootDirectory : null
                }));
        services.AddSingleton(serviceProvider =>
        {
            var homeDirectory = rootDirectory is null
                ? null
                : serviceProvider.GetRequiredService<IPlatformServices>().Paths.DataDirectory;
            return new McpConfigInstaller(
                serviceProvider.GetRequiredService<McpConfigGenerator>(),
                homeDirectory);
        });
        services.AddSingleton<IImapGateway, MailKitImapGateway>();
        services.AddSingleton<ISmtpGateway, MailKitSmtpGateway>();
        services.AddSingleton<IPop3Gateway, MailKitPop3Gateway>();
        // Gmail, Calendar and People use bearer tokens across account requests.
        // Reject provider redirects and do not retain HTTP cookies.
        services.AddSingleton<ProviderTransportLease>(_ => new ProviderTransportLease());
        services.AddSingleton<IGmailApiClient>(serviceProvider => new GmailHttpApiClient(
            serviceProvider.GetRequiredService<ProviderTransportLease>().Gmail,
            hostAccessAdmission: HostOAuthInteractiveCapability.RequireProviderAccess));
        // Graph mail, contact and identity requests share this client. Keep the bearer
        // on the fixed Graph origin and observe a provider 3xx as a failure.
        services.AddSingleton<IGraphMailClient>(serviceProvider => new GraphHttpMailClient(
            serviceProvider.GetRequiredService<ProviderTransportLease>().Graph,
            hostAccessAdmission: HostOAuthInteractiveCapability.RequireProviderAccess));
        services.AddSingleton<IGraphSelectedMessageWebRouteClient>(serviceProvider =>
            (IGraphSelectedMessageWebRouteClient)serviceProvider.GetRequiredService<IGraphMailClient>());
        services.AddSingleton<ITapalDavCapabilityPolicy, TapalDavCapabilityRoutePolicy>();
        services.AddSingleton<IGmailVacationReplyClient>(serviceProvider =>
            (IGmailVacationReplyClient)serviceProvider.GetRequiredService<IGmailApiClient>());
        services.AddSingleton<IGraphAutomaticReplyClient>(serviceProvider =>
            (IGraphAutomaticReplyClient)serviceProvider.GetRequiredService<IGraphMailClient>());
        services.AddSingleton<IOAuthMailboxPrincipalAdmission, OAuthMailboxPrincipalAdmissionService>();
        // OAuth token and revocation POST bodies contain credentials. A provider
        // redirect must not forward those bodies to another origin.
        services.AddSingleton(_ => new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        }));
        services.AddSingleton<IOAuthInteractiveCapability>(HostOAuthInteractiveCapability.Instance);
        services.AddSingleton<IOAuthProviderRegistrationSource, EnvironmentOAuthProviderRegistrationSource>();
        services.AddSingleton<IOAuthProviderAvailability>(serviceProvider =>
            serviceProvider.GetRequiredService<IOAuthProviderRegistrationSource>());
        services.AddSingleton<IOAuthBrowserLauncher, SystemOAuthBrowserLauncher>();
        services.AddSingleton<IOAuthLoopbackReceiver, TcpOAuthLoopbackReceiver>();
        services.AddSingleton<OAuthAccessTokenProvider>(serviceProvider =>
            new OAuthAccessTokenProvider(
                serviceProvider.GetRequiredService<HttpClient>(),
                serviceProvider.GetRequiredService<ISecretStore>(),
                serviceProvider.GetRequiredService<IOAuthProviderRegistrationSource>()));
        services.AddSingleton<IOAuthAccessTokenProvider>(serviceProvider =>
            serviceProvider.GetRequiredService<OAuthAccessTokenProvider>());
        services.AddSingleton<IOAuthCredentialRevocationService>(serviceProvider =>
            serviceProvider.GetRequiredService<OAuthAccessTokenProvider>());
        services.AddSingleton<IOAuthAuthorizationService>(serviceProvider =>
            new OAuthAuthorizationService(
                serviceProvider.GetRequiredService<HttpClient>(),
                serviceProvider.GetRequiredService<IOAuthProviderRegistrationSource>(),
                serviceProvider.GetRequiredService<IOAuthBrowserLauncher>(),
                serviceProvider.GetRequiredService<IOAuthLoopbackReceiver>(),
                serviceProvider.GetRequiredService<OAuthAccessTokenProvider>()));
        services.AddSingleton<IProviderDiscoveryService, WellKnownProviderDiscoveryService>();
        services.AddSingleton<IProviderSetupDiagnosticsService, LiveProviderSetupDiagnosticsService>();
        services.AddSingleton<MailReplyWatchPositiveAlertService>();
        services.AddSingleton<MailReplyWatchReceiveService>();
        services.AddSingleton<MailReplyWatchSentActivationService>();
        services.AddSingleton<IGraphTrackedSentConsumer>(serviceProvider =>
            serviceProvider.GetRequiredService<MailReplyWatchSentActivationService>());
        services.AddSingleton<IProviderReceivedOriginalConsumer>(serviceProvider =>
            serviceProvider.GetRequiredService<MailReplyWatchReceiveService>());
        services.AddSingleton<IProviderGmailSendResponseObserver>(serviceProvider =>
            serviceProvider.GetRequiredService<MailReminderService>());
        services.AddSingleton<ImapSmtpSyncService>();
        services.AddSingleton<GmailSyncService>();
        services.AddSingleton<GraphMailSyncService>();
        services.AddSingleton<IGmailPersonalInformationClient>(serviceProvider =>
            (IGmailPersonalInformationClient)serviceProvider.GetRequiredService<IGmailApiClient>());
        services.AddSingleton<IGraphPersonalInformationClient>(serviceProvider =>
            (IGraphPersonalInformationClient)serviceProvider.GetRequiredService<IGraphMailClient>());
        services.AddSingleton<IGraphSelectedContactFolderIssuer>(serviceProvider =>
            (IGraphSelectedContactFolderIssuer)serviceProvider.GetRequiredService<IGraphMailClient>());
        services.AddSingleton<GraphSelectedContactFolderSyncService>();
        services.AddSingleton<GmailPersonalInformationSyncService>();
        services.AddSingleton<GmailSelectedPersonalInformationSyncService>();
        services.AddSingleton<GraphPersonalInformationSyncService>();
        services.AddSingleton<IContactProviderWritebackService, ContactProviderWritebackService>();
        services.AddSingleton<IGmailContactPhotoClient>(serviceProvider =>
            (IGmailContactPhotoClient)serviceProvider.GetRequiredService<IGmailApiClient>());
        services.AddSingleton<IGraphContactPhotoClient>(serviceProvider =>
            (IGraphContactPhotoClient)serviceProvider.GetRequiredService<IGraphMailClient>());
        services.AddSingleton<IContactProviderPhotoService>(serviceProvider =>
            new ContactProviderPhotoService(
                serviceProvider.GetRequiredService<IGmailContactPhotoClient>(),
                serviceProvider.GetRequiredService<IGraphContactPhotoClient>(),
                serviceProvider.GetRequiredService<ISecretStore>(),
                serviceProvider.GetRequiredService<IPlatformServices>(),
                serviceProvider.GetRequiredService<IOAuthAccessTokenProvider>(),
                serviceProvider.GetRequiredService<ILocalMailStore>(),
                serviceProvider.GetRequiredService<AccountConfigurationStore>()));
        services.AddSingleton<IGraphContactFolderClient>(serviceProvider =>
            (IGraphContactFolderClient)serviceProvider.GetRequiredService<IGraphMailClient>());
        services.AddSingleton<IContactProviderFolderService, ContactProviderFolderService>();
        services.AddSingleton(provider => new AccountConfigurationStore(
            provider.GetRequiredService<IPlatformServices>(), provider.GetRequiredService<ILocalMailStore>(),
            () => provider.GetRequiredService<ImapSmtpSyncService>()));
        services.AddSingleton<IGmailSelectedContactWriteIssuer>(provider =>
            provider.GetRequiredService<AccountConfigurationStore>());
        services.AddSingleton<IGmailSelectedPimSyncIssuer>(provider =>
            provider.GetRequiredService<AccountConfigurationStore>());
        services.AddSingleton<IImapAccountWriterAdmission>(provider => provider.GetRequiredService<AccountConfigurationStore>());
        services.AddSingleton<IQueueCreationIdentityIssuer>(provider => provider.GetRequiredService<AccountConfigurationStore>());
        services.AddSingleton<LocalIdentityStore>();
        services.AddInnvtPqcCrypto();
        services.AddSingleton<TapalPqcBackupEnvelopeService>(provider =>
            new TapalPqcBackupEnvelopeService(provider.GetRequiredService<IPqcCryptoProvider>()));
        services.AddSingleton<AccountSettingsBackupService>(provider =>
            new AccountSettingsBackupService(
                provider.GetRequiredService<IPlatformServices>(),
                provider.GetRequiredService<AccountConfigurationStore>(),
                provider.GetRequiredService<TapalPqcBackupEnvelopeService>()));
        services.AddSingleton<DiagnosticsBundleService>(provider =>
            new DiagnosticsBundleService(
                provider.GetRequiredService<IPlatformServices>(),
                provider.GetRequiredService<AccountConfigurationStore>(),
                provider.GetRequiredService<IAgentAuditStore>(),
                provider.GetRequiredService<ICrashDiagnosticsSink>(),
                provider.GetService<NotificationReceiptStore>(),
                provider.GetService<ImportRunOutcomeStore>(),
                provider.GetService<IExistingPrivateDiagnosticRootFactory>()));
        services.AddSingleton<TapalDataAndAccessInventoryService>(provider =>
            new TapalDataAndAccessInventoryService(
                provider.GetRequiredService<AccountConfigurationStore>(),
                provider.GetRequiredService<NotificationPreferenceService>(),
                provider.GetRequiredService<IAgentAuditStore>(),
                provider.GetRequiredService<ImportRunOutcomeStore>(),
                provider.GetRequiredService<DiagnosticsBundleService>()));
        services.AddSingleton(provider => new MailRuleService(provider.GetRequiredService<IPlatformServices>(),
            () => provider.GetRequiredService<IMailFutureRoutingLedgerStore>(),
            () => provider.GetRequiredService<AccountConfigurationStore>()));
        services.AddSingleton<IRetainedMailRuleDocumentIssuer>(serviceProvider =>
            serviceProvider.GetRequiredService<MailRuleService>());
        services.AddSingleton<SavedSearchStore>(provider =>
            new SavedSearchStore(
                provider.GetRequiredService<IPlatformServices>(),
                static (storage, jsonTypeInfo) => new SavedSearchDocumentStore(storage, jsonTypeInfo)));
        services.AddSingleton<ISavedSearchService>(provider => provider.GetRequiredService<SavedSearchStore>());
        services.AddSingleton<AppearancePreferenceService>();
        services.AddSingleton<ShellLayoutPreferenceService>();
        services.AddSingleton<ComposerTemplateService>();
        services.AddSingleton<ComposerRecoveryService>();
        services.AddSingleton<JournalUnfinishedWorkService>();
        services.AddSingleton<TaskUnfinishedWorkService>();
        services.AddSingleton<CalendarUnfinishedWorkService>();
        services.AddSingleton<SettingsIdentityUnfinishedWorkService>();
        services.AddSingleton<SettingsSenderUnfinishedWorkService>();
        services.AddSingleton<UndoSendWindowUnfinishedWorkService>();
        services.AddSingleton<SettingsNotificationUnfinishedWorkService>();
        services.AddSingleton<MailReminderDefaultsUnfinishedWorkService>();
        services.AddSingleton<ReplyDeadlineUnfinishedWorkService>();
        services.AddSingleton<MailRulesEditorUnfinishedWorkService>();
        services.AddSingleton<ComposerTemplateMetadataUnfinishedWorkService>();
        services.AddSingleton<AccountSetupUnfinishedWorkService>();
        services.AddSingleton<MailReminderService>();
        services.AddSingleton<MailReminderPreferenceService>();
        services.AddSingleton<CalendarReminderNotificationService>();
        services.AddSingleton<MailViewingPreferenceService>();
        services.AddSingleton<NotificationPreferenceService>();
        services.AddSingleton<MailReminderNotificationScheduler>();
        services.AddSingleton<NotificationBadgeService>();
        services.AddSingleton<NotificationReceiptStore>();
        services.AddSingleton<TaskReminderNotificationScheduler>();
        services.AddSingleton<AccountHealthNotificationStateStore>();
        services.AddSingleton<SendDraftAttentionNotificationStateStore>();
        services.AddSingleton<PriorityPersonNotificationStateStore>();
        services.AddSingleton<CleanupOutcomeNotificationStateStore>();
        services.AddSingleton<ImportRunOutcomeStore>();
        services.AddSingleton<LocalImportRollbackService>();
        services.AddSingleton<SecurityAttentionNotificationStateStore>();
        services.AddSingleton<DailyBriefNotificationStateStore>();
        services.AddSingleton<DailyBriefPreferenceService>();
        services.AddSingleton<SenderPreferenceService>();
        services.AddSingleton<IRemoteMessageContentService, RemoteMessageContentService>();
        services.AddSingleton<ContactMergeResolutionStore>();
        services.AddSingleton<LocalTaskStore>();
        services.AddSingleton(serviceProvider =>
            new SqliteLocalTaskStore(
                serviceProvider.GetRequiredService<IPlatformServices>(),
                serviceProvider.GetRequiredService<LocalTaskStore>(),
                encryptAtRest: rootDirectory is null));
        services.AddSingleton<ILocalTaskStore>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalTaskStore>());
        services.AddSingleton<ILocalJournalStore>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<IReadOnlyProductivityStore>(serviceProvider =>
            new TapalReadOnlyProductivityStoreAdapter(
                serviceProvider.GetRequiredService<ILocalTaskStore>(),
                serviceProvider.GetRequiredService<ILocalJournalStore>()));
        services.AddSingleton<IcsCalendarService>();
        services.AddSingleton<AccountSetupService>();
        services.AddSingleton<IAccountProvisioningService>(serviceProvider =>
            serviceProvider.GetRequiredService<AccountSetupService>());
        services.AddSingleton(provider => new BackgroundSyncCoordinator(
            provider.GetRequiredService<AccountConfigurationStore>(),
            provider.GetRequiredService<ImapSmtpSyncService>(),
            provider.GetRequiredService<GmailSyncService>(),
            provider.GetRequiredService<GraphMailSyncService>(),
            provider.GetRequiredService<TapalApplicationExtent>(),
            () => provider.GetRequiredService<MailRuleService>()));
        services.AddSingleton<IBackgroundSyncCoordinator>(provider => provider.GetRequiredService<BackgroundSyncCoordinator>());
        services.AddSingleton<IBackgroundFutureRoutingIntake>(provider => provider.GetRequiredService<BackgroundSyncCoordinator>());
        services.AddSingleton<IBackgroundSyncRuntime, BackgroundSyncRuntime>();
        services.AddSingleton<StartupDataCleaner>();
        services.AddSingleton<OnboardingStateStore>();
        services.AddSingleton<TapalOnboardingGateService>(provider =>
            new TapalOnboardingGateService(
                provider.GetRequiredService<IPlatformServices>(),
                pqcEnvelopeService: provider.GetRequiredService<TapalPqcBackupEnvelopeService>()));
        services.AddSingleton<IAiTextConnector, LocalHeuristicTextConnector>();
        services.AddSingleton<IAiEmbeddingGenerator, HashingEmbeddingGenerator>();
        services.AddSingleton<IAiAnalysisPolicy>(serviceProvider =>
            serviceProvider.GetRequiredService<OnboardingStateStore>());
        services.AddSingleton(_ => new UnifiedAiServiceOptions
        {
            DefaultRoutingPolicy = AiRoutingPolicy.OfflineOnlyDefault,
            AllowCloudEgress = false,
            RequireSystem1PiiGuard = true,
            AllowStagedNativeRuntimeOpen = false,
            DefaultSessionId = "tapal-default",
            TargetRid = OperatingSystem.IsMacOS() &&
                RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? "osx-arm64"
                : null
        });
        services.AddSingleton(serviceProvider =>
        {
            var paths = serviceProvider.GetRequiredService<IPlatformServices>().Paths;
            var hostKind = OperatingSystem.IsIOS() || OperatingSystem.IsAndroid()
                ? LocalInstanceHostKind.Mobile
                : LocalInstanceHostKind.Desktop;
            var role = rootDirectory is null
                ? LocalInstanceRole.Installed
                : LocalInstanceRole.Development;
            return new CanonicalLocalInstanceRoleBinding(
                role,
                hostKind,
                "tapal-app",
                Path.GetFullPath(paths.DataDirectory),
                ".tapal-ai-instance.lock");
        });
        services.AddSingleton<IAiLocalModelCachePathResolver>(_ => AvaLocalModelCachePathResolver.Instance);
        services.AddSingleton(serviceProvider =>
            serviceProvider.GetRequiredService<IAiLocalModelCachePathResolver>().Resolve(
                serviceProvider.GetRequiredService<CanonicalLocalInstanceRoleBinding>()));
        services.AddSingleton<IAiCloudCredentialProvider>(serviceProvider =>
            new TapalCloudAiCredentialProvider(
                serviceProvider.GetRequiredService<IAiAnalysisPolicy>(),
                serviceProvider.GetRequiredService<ISecretStore>().ReadAsync));
        services.AddSingleton<IAiSystem1SafetyGuard>(_ => TapalSystem1SafetyGuard.Instance);
        services.AddSingleton<IMemKernelStore>(_ =>
            TapalMailboxMemKernelService.CreateInMemoryDisposableStore(
                new MemKernelStoreConfig(
                    CapacityBytes: MemKernelStoreConfig.DefaultCapacityBytes,
                    EnforceStrictTrustPrecedence: true,
                    Namespace: TapalMailboxMemKernelService.DefaultNamespace)));
        services.AddSingleton(serviceProvider =>
            new TapalMailboxMemKernelService(
                serviceProvider.GetRequiredService<IMemKernelStore>(),
                ownsStore: false));
        services.AddSingleton<TapalMailFirecrawlSanitizerService>(_ =>
            TapalMailFirecrawlSanitizerService.CreateManagedOfflineFallback());
        services.AddSingleton<IFirecrawlEngine>(serviceProvider =>
            serviceProvider.GetRequiredService<TapalMailFirecrawlSanitizerService>().Engine);
        services.AddSingleton(serviceProvider =>
        {
            var localGenerator = serviceProvider.GetRequiredService<IAiEmbeddingGenerator>() as ILocalAiEmbeddingGenerator;
            return TapalUnifiedAiClient.CreateGoverned(
                serviceProvider.GetRequiredService<IAiAnalysisPolicy>(),
                options: serviceProvider.GetRequiredService<UnifiedAiServiceOptions>(),
                roleBinding: serviceProvider.GetRequiredService<CanonicalLocalInstanceRoleBinding>(),
                cloudCredentialProvider: serviceProvider.GetRequiredService<IAiCloudCredentialProvider>(),
                safetyGuard: serviceProvider.GetRequiredService<IAiSystem1SafetyGuard>(),
                localEmbeddingClient: localGenerator is null ? null : new TapalLocalUnifiedEmbeddingBridge(localGenerator),
                cachePathResolver: serviceProvider.GetRequiredService<IAiLocalModelCachePathResolver>(),
                memKernelStore: serviceProvider.GetRequiredService<IMemKernelStore>(),
                firecrawlEngine: serviceProvider.GetRequiredService<IFirecrawlEngine>());
        });
        services.AddSingleton<IUnifiedAiClient>(serviceProvider =>
            serviceProvider.GetRequiredService<TapalUnifiedAiClient>());
        services.AddSingleton<IUnifiedAiChatClient>(serviceProvider =>
            serviceProvider.GetRequiredService<TapalUnifiedAiClient>());
        services.AddSingleton<IUnifiedAiEmbeddingClient>(serviceProvider =>
            serviceProvider.GetRequiredService<TapalUnifiedAiClient>());
        services.AddSingleton<IAiRuntimeAvailabilitySource>(serviceProvider =>
            serviceProvider.GetRequiredService<TapalUnifiedAiClient>());
        services.AddSingleton<IUnifiedAiTextTransformClient>(serviceProvider =>
            new TapalUnifiedAiTextTransformClient(
                serviceProvider.GetRequiredService<IUnifiedAiClient>(),
                serviceProvider.GetRequiredService<IAiAnalysisPolicy>()));
        services.AddSingleton(_ => ResolveGatewayClientOptions());
        services.AddSingleton<ITapalGatewayTokenProvider>(NullTapalGatewayTokenProvider.Instance);
        services.AddSingleton<ITapalGatewayClient>(serviceProvider =>
            new TapalServerGatewayClient(
                serviceProvider.GetRequiredService<TapalGatewayClientOptions>(),
                serviceProvider.GetRequiredService<ITapalGatewayTokenProvider>()));
        services.AddSingleton<ITapalCommunicationsAiService>(serviceProvider =>
            new TapalCommunicationsAiService(
                serviceProvider.GetRequiredService<IUnifiedAiClient>(),
                serviceProvider.GetRequiredService<ITapalGatewayClient>(),
                serviceProvider.GetRequiredService<IAiAnalysisPolicy>(),
                serviceProvider.GetRequiredService<IUnifiedAiTextTransformClient>()));
        services.AddSingleton<IAiMailboxIntelligenceService>(serviceProvider =>
            new AiMailboxIntelligenceService(
                serviceProvider.GetRequiredService<IMailQueryService>(),
                serviceProvider.GetRequiredService<IAiTextConnector>(),
                serviceProvider.GetRequiredService<IAiEmbeddingGenerator>(),
                serviceProvider.GetRequiredService<IPersonalInformationService>(),
                analysisPolicy: serviceProvider.GetRequiredService<IAiAnalysisPolicy>()));
        services.AddSingleton<CleaningAssistantRunStore>();
        services.AddSingleton<CleaningOperationBatchStore>();
        services.AddSingleton<CleaningPreferenceService>();
        services.AddSingleton<CleaningUnsubscribeHistoryStore>();
        services.AddSingleton<ICleaningUnsubscribeService>(_ => new CleaningUnsubscribeService());
        services.AddSingleton<ICleaningAssistantService, CleaningAssistantService>();
        services.AddSingleton<LocalModelRuntimeService>();
        services.AddSingleton<ICrashDiagnosticsSink, InMemoryCrashDiagnosticsSink>();
        services.AddSingleton<IShellNavigationService, ShellNavigationService>();
        services.AddSingleton(provider => new PeerMatrixAccountSessions(
            provider.GetRequiredService<ISecretStore>(), ProviderTransportLease.CreateClient));
        services.AddSingleton<TapalBoundedStreamReconciliationService>();
        services.AddSingleton<TapalSyncCursorConflictService>();
        services.AddSingleton<TapalNotificationPolicyLifecycleService>();
        services.AddSingleton<TapalNotificationDeliveryTruthService>();
        services.AddSingleton<TapalMailActionDescriptorCatalog>();
        services.AddSingleton<TapalAdaptiveActionBudgetService>();
        services.AddSingleton(provider => new TapalQuickActionMacroService(
            provider.GetRequiredService<TapalMailActionDescriptorCatalog>()));
        services.AddSingleton<TapalNewSenderControlService>();
        services.AddSingleton<TapalOutboundAttachmentMetadataSanitizer>();
        services.AddSingleton<TapalAccountRailPersonalizationService>();
        services.AddSingleton<TapalRemoteContentDisclosureCatalog>();
        services.AddSingleton<TapalBoundedRasterPreviewService>();
        services.AddSingleton<TapalFormRecoveryNoMainService>();
        services.AddSingleton<TapalPeerChatAdvisoryGuardService>();
        services.AddSingleton<TapalChatEnterprisePolicyService>();
        services.AddSingleton<TapalSovereignFoundationService>();
        services.AddSingleton<TapalShellAdaptiveBudgetService>();
        services.AddSingleton<TapalShortcutProfileService>();
        services.AddSingleton<TapalConnectedDailyBriefHierarchyService>();
        services.AddSingleton<TapalConversationAndBulkScopeService>();
        services.AddSingleton<TapalPersonFocusedMailProjectionService>();
        services.AddSingleton<TapalFilesTypedOriginProjectionService>();
        services.AddSingleton<TapalAlternativeAccountRouteService>();
        services.AddSingleton<TapalLinkReputationReviewService>();
        services.AddSingleton<TapalReadReceiptPolicyService>();
        services.AddSingleton<TapalLargeFileCloudHandoffService>();
        services.AddSingleton<TapalSenderEnrichmentPolicyService>();
        services.AddSingleton<TapalOutboundWebhookPolicyService>();
        services.AddSingleton<TapalDesignTokenBrandBridgeService>();
        services.AddSingleton<TapalProductivityWorkflowService>();
        services.AddSingleton<TapalPeerChatPolicyEngineService>();
        services.AddSingleton<TapalPeerChatPollsAndLocationPolicyService>();
        services.AddSingleton<TapalPeerChatKeyBackupPolicyService>();
        services.AddSingleton<TapalOptionalModuleCompositionService>();
        services.AddSingleton<TapalSovereignPortabilityAndOperationsService>();
        services.AddSingleton<TapalQueryPagingDraftService>();
        services.AddSingleton<TapalModalOverlayInputService>();
        services.AddSingleton<TapalWorkspacePrincipalLinearizationService>();
        services.AddSingleton<TapalBoundedExecutionAndDiagnosticsService>();
        services.AddSingleton(provider => new TapalOfflineMergeConflictService(
            provider.GetRequiredService<TapalSyncCursorConflictService>()));
        services.AddSingleton<TapalMultiAccountCleaningBatchService>();
        services.AddSingleton<TapalRawMimeProjectionGuardService>();
        services.AddSingleton<TapalMailExportPolicyGuardService>();
        services.AddSingleton<TapalPickedImportBudgetAndProvenanceService>();
        services.AddSingleton<TapalDirectComposerExtensionsPolicyService>();
        services.AddSingleton<TapalClientDirectAppConnectionsService>();
        services.AddSingleton<TapalSharedWorkspacePolicyService>();
        services.AddSingleton<TapalUnicodeMailAndTemporalSemanticsService>();
        services.AddSingleton<TapalReleaseLifecycleStatusService>();
        services.AddSingleton<TapalSchemaCompatibilityRegistryService>();
        services.AddSingleton<TapalSelectedOriginalEmlRecoveryService>();
        services.AddSingleton<TapalAppWideStateMatrixService>();
        services.AddSingleton<TapalAutoAdvancePreferenceService>();
        services.AddSingleton<TapalFolderLabelOrganizationService>();
        services.AddSingleton<TapalMessageTrustBandService>();
        services.AddSingleton<TapalMessageToLocalNoteService>();
        services.AddSingleton<TapalInboxCorrectionAndBatchFreezeService>();
        services.AddSingleton<TapalCleaningSavedChoiceLifecycleService>();
        services.AddSingleton<TapalCleanupExclusionsPolicyService>();
        services.AddSingleton<TapalLegacyModelRetirementPolicyService>();
        services.AddSingleton<TapalOsLocalEnrichmentDisclosureService>();
        services.AddSingleton<TapalDomainStrictnessBoundaryService>();
        services.AddSingleton<TapalAccountContentAndImportOwnershipService>();
        services.AddSingleton<TapalReaderActionsOwnershipService>();
        services.AddSingleton<TapalLabelSaveAndMoveOwnershipService>();
        services.AddSingleton<TapalRulesAndHelperOwnershipService>();
        services.AddSingleton<TapalFocusAndCorrectionOwnershipService>();
        services.AddSingleton<TapalRuntimeGuardsAndTransportService>();
        services.AddSingleton<TapalComposerAndImportCustodyService>();
        services.AddSingleton<TapalQueueAndProfileCustodyService>();
        services.AddSingleton<TapalSearchAndReturnTransitionCustodyService>();
        services.AddSingleton<TapalLifetimeAndStopRosterCustodyService>();
        services.AddSingleton<TapalFilesIncarnationAndPayloadCustodyService>();
        services.AddSingleton<TapalMoveRulesAndNotificationOwnershipService>();
        services.AddSingleton<TapalAttachmentExportAndSoundCustodyService>();
        services.AddSingleton(serviceProvider => new TapalAssistantCapabilityBackboneService(
            serviceProvider.GetRequiredService<IUnifiedAiClient>(),
            serviceProvider.GetRequiredService<TapalMailFirecrawlSanitizerService>()));
        services.AddSingleton<TapalUnfinishedWorkAndRecoveryCustodyService>();
        services.AddSingleton<TapalDailyMailAndCoreCustodyService>();
        services.AddSingleton<AccountRegistryAndCredentialCustodyService>();
        services.AddSingleton<MailProviderPimAndQueueCustodyService>();
        services.AddSingleton<SubscriptionsImapAndProfileP3CustodyService>();
        services.AddSingleton<TapalPresentationAndHelperCustodyService>();
        services.AddSingleton<TapalFrameworkWave30AdoptionService>();
        services.AddSingleton<TapalBackupSnapshotTransferAdapter>();
        services.AddSingleton(serviceProvider => new TapalBackupMigrationService(
            serviceProvider.GetRequiredService<IPlatformServices>(),
            serviceProvider.GetRequiredService<SqliteLocalMailStore>(),
            serviceProvider.GetRequiredService<TapalOnboardingGateService>(),
            serviceProvider.GetRequiredService<AccountSettingsBackupService>(),
            serviceProvider.GetRequiredService<TapalBackupSnapshotTransferAdapter>()));
        services.AddSingleton<MainWindowViewModel>();

        var provider = services.BuildServiceProvider(validateScopes: true);
        configuredProfile?.RetainConstructedProvider(provider);
        return provider;
    }

    private static TapalGatewayClientOptions ResolveGatewayClientOptions()
    {
        var configuredUrl = Environment.GetEnvironmentVariable("TAPAL_GATEWAY_URL");
        if (string.IsNullOrWhiteSpace(configuredUrl) ||
            !Uri.TryCreate(configuredUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return new TapalGatewayClientOptions();
        }

        var candidate = new TapalGatewayClientOptions(BaseAddress: uri);
        try
        {
            candidate.Validate();
            return candidate;
        }
        catch (ArgumentException)
        {
            return new TapalGatewayClientOptions();
        }
    }

    // The public provider constructors accept caller-owned transports. This
    // DI-created lease owns only the two clients built by this composition root.
    private sealed class ProviderTransportLease : IDisposable
    {
        public ProviderTransportLease()
        {
            Gmail = CreateClient();
            try
            {
                Graph = CreateClient();
            }
            catch
            {
                Gmail.Dispose();
                throw;
            }
        }

        public HttpClient Gmail { get; }

        public HttpClient Graph { get; }

        public void Dispose()
        {
            try { Graph.Dispose(); }
            finally { Gmail.Dispose(); }
        }

        internal static HttpClient CreateClient() => new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        }, disposeHandler: true);
    }
}
