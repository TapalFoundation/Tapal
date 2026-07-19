using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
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

public static class AppCompositionRoot
{
    public static ServiceProvider Build(
        string? rootDirectory = null,
        bool? prefersReducedMotion = null,
        bool? prefersDarkTheme = null,
        IPlatformServices? platformServices = null)
    {
        var services = new ServiceCollection();

        services.AddSingleton<IPlatformServices>(_ =>
            platformServices ??
            (rootDirectory is null
                ? new DesktopPlatformServices()
                : new LocalDevelopmentPlatformServices(rootDirectory, prefersReducedMotion, prefersDarkTheme)));
        services.AddSingleton<ISecretStore>(serviceProvider =>
            serviceProvider.GetRequiredService<IPlatformServices>().SecretStore);
        services.AddSingleton(serviceProvider =>
        {
            var paths = serviceProvider.GetRequiredService<IPlatformServices>().Paths;
            return new TapalStoreOptions(
                DatabasePath: Path.Combine(paths.DataDirectory, "tapal.db"),
                BlobRoot: Path.Combine(paths.DataDirectory, "blobs"),
                EncryptAtRest: true,
                EnableFullTextSearch: true);
        });
        services.AddSingleton(serviceProvider =>
            new SqliteLocalMailStore(
                serviceProvider.GetRequiredService<TapalStoreOptions>(),
                serviceProvider.GetRequiredService<IPlatformServices>().SecretStore));
        services.AddSingleton<ILocalMailStore>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<INotificationBadgeStore>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<LocalStoreRecoveryService>();
        services.AddSingleton<IMailQueryService>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<IAttachmentMemoryService>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<IMailCommandService>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<IPersonalInformationService>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<IAgentAuditStore>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteLocalMailStore>());
        services.AddSingleton<IMcpAuditSink, PersistentMcpAuditSink>();
        services.AddSingleton<IMcpClientRegistry>(serviceProvider =>
            new SecretStoreMcpClientRegistry(
                serviceProvider.GetRequiredService<IPlatformServices>().SecretStore));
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
                    Arguments: ["--mcp-stdio"],
                    LoopbackEndpoint: new Uri("http://127.0.0.1:17873/mcp/"))));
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
        services.AddSingleton<IGmailApiClient>(_ => new GmailHttpApiClient(new HttpClient()));
        services.AddSingleton<IGraphMailClient>(_ => new GraphHttpMailClient(new HttpClient()));
        services.AddSingleton(_ => new HttpClient());
        services.AddSingleton<IOAuthProviderRegistrationSource, EnvironmentOAuthProviderRegistrationSource>();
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
        services.AddSingleton<ImapSmtpSyncService>();
        services.AddSingleton<GmailSyncService>();
        services.AddSingleton<GraphMailSyncService>();
        services.AddSingleton<IGmailPersonalInformationClient>(serviceProvider =>
            (IGmailPersonalInformationClient)serviceProvider.GetRequiredService<IGmailApiClient>());
        services.AddSingleton<IGraphPersonalInformationClient>(serviceProvider =>
            (IGraphPersonalInformationClient)serviceProvider.GetRequiredService<IGraphMailClient>());
        services.AddSingleton<GmailPersonalInformationSyncService>();
        services.AddSingleton<GraphPersonalInformationSyncService>();
        services.AddSingleton<IContactProviderWritebackService, ContactProviderWritebackService>();
        services.AddSingleton<IGmailContactPhotoClient>(serviceProvider =>
            (IGmailContactPhotoClient)serviceProvider.GetRequiredService<IGmailApiClient>());
        services.AddSingleton<IGraphContactPhotoClient>(serviceProvider =>
            (IGraphContactPhotoClient)serviceProvider.GetRequiredService<IGraphMailClient>());
        services.AddSingleton<IContactProviderPhotoService, ContactProviderPhotoService>();
        services.AddSingleton<IGraphContactFolderClient>(serviceProvider =>
            (IGraphContactFolderClient)serviceProvider.GetRequiredService<IGraphMailClient>());
        services.AddSingleton<IContactProviderFolderService, ContactProviderFolderService>();
        services.AddSingleton<AccountConfigurationStore>();
        services.AddSingleton<LocalIdentityStore>();
        services.AddSingleton<AccountSettingsBackupService>();
        services.AddSingleton<DiagnosticsBundleService>();
        services.AddSingleton<MailRuleService>();
        services.AddSingleton<SavedSearchStore>();
        services.AddSingleton<AppearancePreferenceService>();
        services.AddSingleton<ComposerTemplateService>();
        services.AddSingleton<ComposerRecoveryService>();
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
        services.AddSingleton<IcsCalendarService>();
        services.AddSingleton<AccountSetupService>();
        services.AddSingleton<IAccountProvisioningService>(serviceProvider =>
            serviceProvider.GetRequiredService<AccountSetupService>());
        services.AddSingleton<IBackgroundSyncCoordinator, BackgroundSyncCoordinator>();
        services.AddSingleton<IBackgroundSyncRuntime, BackgroundSyncRuntime>();
        services.AddSingleton<StartupDataCleaner>();
        services.AddSingleton<OnboardingStateStore>();
        services.AddSingleton<IAiTextConnector, LocalHeuristicTextConnector>();
        services.AddSingleton<IAiEmbeddingGenerator, HashingEmbeddingGenerator>();
        services.AddSingleton<IAiMailboxIntelligenceService, AiMailboxIntelligenceService>();
        services.AddSingleton<CleaningAssistantRunStore>();
        services.AddSingleton<CleaningOperationBatchStore>();
        services.AddSingleton<CleaningPreferenceService>();
        services.AddSingleton<CleaningUnsubscribeHistoryStore>();
        services.AddSingleton<ICleaningUnsubscribeService>(_ => new CleaningUnsubscribeService(new HttpClient()));
        services.AddSingleton<ICleaningAssistantService, CleaningAssistantService>();
        services.AddSingleton<LocalModelRuntimeService>();
        services.AddSingleton<ICrashDiagnosticsSink, InMemoryCrashDiagnosticsSink>();
        services.AddSingleton<IShellNavigationService, ShellNavigationService>();
        services.AddSingleton<MainWindowViewModel>();

        return services.BuildServiceProvider(validateScopes: true);
    }
}
