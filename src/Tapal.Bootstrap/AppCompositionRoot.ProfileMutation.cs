using Microsoft.Extensions.DependencyInjection;
using System.Runtime.ExceptionServices;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.App.Composition;

public static partial class AppCompositionRoot
{
    private const int MaximumRetainedProfileConstructions = 16;
    private static readonly object profileConstructionGate = new();
    private static readonly HashSet<ConfiguredProfileComposition> profileConstructions = new();

    public static Task<ServiceProvider> BuildForSelectedProfileAsync(
        RuleDesktopProfileSelection selectedProfile, CancellationToken cancellationToken,
        bool liveUiPresentationActor = false, TapalApplicationExtent? applicationExtent = null) => BuildConfiguredSelectedProfileAsync(selectedProfile,
            null, null, liveUiPresentationActor, cancellationToken, applicationExtent: applicationExtent);

    public static Task<ServiceProvider> BuildForSelectedProfileAsync(
        RuleDesktopProfileSelection selectedProfile, IPlatformServices exactOwnedProfilePlatform,
        Func<IRuleFreshProfileCreationIssuer?, IRuleContinuityNativeBacking> actualHostNativeFactory,
        CancellationToken cancellationToken, bool liveUiPresentationActor = false,
        TapalApplicationExtent? applicationExtent = null) =>
        BuildConfiguredSelectedProfileAsync(selectedProfile,
            exactOwnedProfilePlatform ?? throw new ArgumentNullException(nameof(exactOwnedProfilePlatform)),
            actualHostNativeFactory ?? throw new ArgumentNullException(nameof(actualHostNativeFactory)),
            liveUiPresentationActor, cancellationToken, applicationExtent: applicationExtent);

    internal static Task<ServiceProvider> BuildForSelectedProfileAsync(
        RuleDesktopProfileSelection selectedProfile, IPlatformServices exactOwnedProfilePlatform,
        Func<IRuleFreshProfileCreationIssuer?, IRuleContinuityNativeBacking> actualHostNativeFactory,
        SelectedProfileConstructionCustody actualStartupCustody, CancellationToken cancellationToken,
        bool liveUiPresentationActor = false, TapalApplicationExtent? applicationExtent = null) => BuildConfiguredSelectedProfileAsync(selectedProfile,
            exactOwnedProfilePlatform ?? throw new ArgumentNullException(nameof(exactOwnedProfilePlatform)),
            actualHostNativeFactory ?? throw new ArgumentNullException(nameof(actualHostNativeFactory)),
            liveUiPresentationActor, cancellationToken,
            actualStartupCustody ?? throw new ArgumentNullException(nameof(actualStartupCustody)), applicationExtent);

    private static Task<ServiceProvider> BuildConfiguredSelectedProfileAsync(
        RuleDesktopProfileSelection selectedProfile, IPlatformServices? exactPlatform,
        Func<IRuleFreshProfileCreationIssuer?, IRuleContinuityNativeBacking>? nativeFactory,
        bool liveUi, CancellationToken token, SelectedProfileConstructionCustody? startupCustody = null,
        TapalApplicationExtent? applicationExtent = null) =>
        startupCustody is null ? BuildConfiguredSelectedProfileCoreAsync(selectedProfile, exactPlatform,
            nativeFactory, liveUi, token, null, applicationExtent) : startupCustody.RunConstructionAsync(() =>
            BuildConfiguredSelectedProfileCoreAsync(selectedProfile, exactPlatform, nativeFactory,
                liveUi, token, startupCustody, applicationExtent));

    private static async Task<ServiceProvider> BuildConfiguredSelectedProfileCoreAsync(
        RuleDesktopProfileSelection selectedProfile, IPlatformServices? exactPlatform,
        Func<IRuleFreshProfileCreationIssuer?, IRuleContinuityNativeBacking>? nativeFactory,
        bool liveUi, CancellationToken token, SelectedProfileConstructionCustody? startupCustody,
        TapalApplicationExtent? applicationExtent)
    {
        ArgumentNullException.ThrowIfNull(selectedProfile);
        token.ThrowIfCancellationRequested();
        selectedProfile.RequireExistingRouting();
        // Selection was issued by the real catalog. These are its exact two
        // existing roots; routing data never authorizes creation or migration.
        var collection = Path.GetDirectoryName(Path.GetFullPath(selectedProfile.ProfileDirectory)) ??
            throw new InvalidOperationException("The selected profile collection is unavailable.");
        if (!string.Equals(Path.GetFileName(collection), "profiles-v1", StringComparison.Ordinal))
            throw new InvalidOperationException("The selected profile collection is unrecognized.");
        var applicationRoot = Path.GetDirectoryName(collection) ??
            throw new InvalidOperationException("The application ownership root is unavailable.");
        ConfiguredProfileComposition owner;
        lock (profileConstructionGate)
        {
            if (profileConstructions.Count >= MaximumRetainedProfileConstructions)
                throw new InvalidOperationException("Profile construction custody is held.");
            owner = new(ProfileMutationDomain.ConfigureSelected(applicationRoot, selectedProfile.ProfileDirectory));
            profileConstructions.Add(owner); // before any native/header provisioning
        }
        Exception? first = null;
        var previousConstruction = ConfiguredProfileComposition.EnterConstructionProducer(owner);
        try
        {
            // The session owns this exact composition before initialization or
            // any platform/DI callback, even if no provider is ever returned.
            startupCustody?.RetainActualComposition(owner);
            owner.ExportCoordinator = new ProfileExportCoordinator(owner.Domain); // Before BuildCore/DI factories.
            owner.DocumentBindings = ProfileDocumentMutationOwnership.CreateBindings(owner.Domain);
            var provider = BuildCore(null, null, null, exactPlatform, liveUi, null, null,
                selectedProfile, nativeFactory, owner, applicationExtent);
            // Preserve the caller's UI synchronization context. No blocking DI
            // bridge or GetAwaiter().GetResult drives asynchronous provisioning.
            await owner.Domain.InitializeAsync(token);
            token.ThrowIfCancellationRequested();
            var platform = provider.GetRequiredService<IPlatformServices>();
            RequireExactSelectedPlatformPaths(selectedProfile, platform);
            owner.ConfigureSoundCapture(platform);
            ProfileDocumentMutationOwnership.ConfigurePrivatePreferenceConstructors(
                platform, owner.Domain, owner.DocumentBindings);
            var owners = new List<ProfileDocumentOwnerBinding>(36);
            foreach (var type in ConfiguredDocumentOwnerTypes)
            {
                var actual = provider.GetRequiredService(type);
                var participant = owner.Domain.BindParticipant(actual, ProfileMutationFamily.PrivateDocument);
                owner.DocumentBindings.BindOwner(actual, participant);
                if (actual is JournalUnfinishedWorkService journalUnfinishedWork)
                    journalUnfinishedWork.ConfigureConditionalDocument(owner.Domain, participant);
                if (actual is TaskUnfinishedWorkService taskUnfinishedWork)
                    taskUnfinishedWork.ConfigureConditionalDocument(owner.Domain, participant);
                if (actual is CalendarUnfinishedWorkService calendarUnfinishedWork)
                    calendarUnfinishedWork.ConfigureConditionalDocument(owner.Domain, participant);
                if (actual is SettingsIdentityUnfinishedWorkService settingsIdentityUnfinishedWork)
                    settingsIdentityUnfinishedWork.ConfigureConditionalDocument(owner.Domain, participant);
                if (actual is SettingsSenderUnfinishedWorkService settingsSenderUnfinishedWork)
                    settingsSenderUnfinishedWork.ConfigureConditionalDocument(owner.Domain, participant);
                if (actual is UndoSendWindowUnfinishedWorkService undoSendUnfinishedWork)
                    undoSendUnfinishedWork.ConfigureConditionalDocument(owner.Domain, participant);
                if (actual is SettingsNotificationUnfinishedWorkService settingsNotificationUnfinishedWork)
                    settingsNotificationUnfinishedWork.ConfigureConditionalDocument(owner.Domain, participant);
                if (actual is MailReminderDefaultsUnfinishedWorkService mailReminderDefaultsUnfinishedWork)
                    mailReminderDefaultsUnfinishedWork.ConfigureConditionalDocument(owner.Domain, participant);
                if (actual is ReplyDeadlineUnfinishedWorkService replyDeadlineUnfinishedWork)
                    replyDeadlineUnfinishedWork.ConfigureConditionalDocument(owner.Domain, participant);
                if (actual is MailRulesEditorUnfinishedWorkService mailRulesEditorUnfinishedWork)
                    mailRulesEditorUnfinishedWork.ConfigureConditionalDocument(owner.Domain, participant);
                if (actual is ComposerTemplateMetadataUnfinishedWorkService composerTemplateMetadataUnfinishedWork)
                    composerTemplateMetadataUnfinishedWork.ConfigureConditionalDocument(owner.Domain, participant);
                if (actual is AccountSetupUnfinishedWorkService accountSetupUnfinishedWork)
                    accountSetupUnfinishedWork.ConfigureConditionalDocument(owner.Domain, participant);
                if (actual is ComposerRecoveryService composerRecovery)
                    owner.ComposerAttachments = composerRecovery.ConfigureAttachmentLifetime(owner.Domain, participant);
                if (actual is MailReminderService mailReminder)
                    provider.GetRequiredService<SqliteLocalMailStore>().BindGraphTrackedSendHistory(
                        owner.Domain, participant, mailReminder,
                        mailReminder.CreateGraphTrackedSendHistoryReceiver(owner.Domain, participant));
                owners.Add(new(actual, participant));
            }
            owners.Add(ProfileDocumentCapture.CreateActualLabelDraftOwner(platform, owner.Domain, owner.DocumentBindings));
            // The factory retains this actual mail object before continuity or
            // participant bindings, including a partial construction failure.
            _ = provider.GetRequiredService<SqliteLocalMailStore>();
            owner.PhotoService = provider.GetRequiredService<IContactProviderPhotoService>() as ContactProviderPhotoService ??
                throw new InvalidOperationException("The actual configured photo service is unavailable.");
            owner.PhotoService.BindProfileCapture(owner.Domain, owner.Domain.BindParticipant(owner.PhotoService,
                ProfileMutationFamily.ApplicationAssets));
            var tasks = provider.GetRequiredService<SqliteLocalTaskStore>();
            tasks.BindProfileMutationParticipant(owner.Domain.BindParticipant(tasks, ProfileMutationFamily.TaskDatabase));
            // Prepare the sole actual private preferences before handoff. Main
            // resolves these configured instances later through its registry
            // accessors; this factory invokes no Main constructor/native timer.
            _ = new InboxModePreferenceService(platform);
            _ = new UndoSendWindowPreferenceService(platform);
            owners.AddRange(ProfileDocumentMutationOwnership.GetActualPrivatePreferenceOwners(platform, owner.DocumentBindings));
            owner.DocumentCapture = ProfileDocumentCapture.CreateConfigured(platform, owner.Domain, owners);
            var actualWorker = provider.GetRequiredService<IBackgroundSyncRuntime>() as BackgroundSyncRuntime ??
                throw new InvalidOperationException("The actual configured background worker is unavailable.");
            owner.ExportCoordinator.BindConfiguredSources(provider.GetRequiredService<SqliteLocalMailStore>(), tasks,
                owner.DocumentCapture, owner.PhotoService, actualWorker, platform, owner.OptionalSoundCapture);
            token.ThrowIfCancellationRequested();
            // The actual provider owns this group; UI startup and selected MCP
            // retain and join their admitted handoff before lower disposal.
            lock (profileConstructionGate) profileConstructions.Remove(owner);
            return provider;
        }
        catch (Exception error) { first = error; owner.RecordFirstFailure(error); }
        finally { ConfiguredProfileComposition.LeaveConstructionProducer(owner, previousConstruction); }
        // Cleanup joins every real independent barrier and keeps the actual
        // provider in finite strong custody if any lower retirement is unknown.
        try
        {
            await owner.RetireFailedConstructionAsync();
            lock (profileConstructionGate) profileConstructions.Remove(owner);
        }
        catch (Exception retirement) { owner.RecordRetirementFailure(retirement); }

        ExceptionDispatchInfo.Capture(first!).Throw();
        throw new InvalidOperationException("Profile construction remains held.");
    }

    private static void RequireExactSelectedPlatformPaths(RuleDesktopProfileSelection selected, IPlatformServices platform)
    {
        static bool Same(string actual, string expected) =>
            string.Equals(Path.GetFullPath(actual), Path.GetFullPath(expected), StringComparison.Ordinal);
        if (!Same(platform.Paths.ConfigDirectory, Path.Combine(selected.ProfileDirectory, "config")) ||
            !Same(platform.Paths.DataDirectory, Path.GetDirectoryName(selected.Options.DatabasePath)!) ||
            !Same(platform.Paths.CacheDirectory, Path.Combine(selected.ProfileDirectory, "cache")) ||
            !Same(platform.Paths.LogsDirectory, Path.Combine(selected.ProfileDirectory, "logs")))
            throw new InvalidOperationException("The actual platform does not route the selected profile.");
    }

    // Actual service types, independent of file counts or backup DTOs. A later
    // complete-profile assembler still requires reviewed provider/native/root/
    // task/blob coverage and the real referenced assets; this roster grants none.
    private static readonly Type[] ConfiguredDocumentOwnerTypes =
    [
        typeof(AccountConfigurationStore), typeof(AccountHealthNotificationStateStore),
        typeof(AppearancePreferenceService), typeof(CalendarReminderNotificationService),
        typeof(CleaningAssistantRunStore), typeof(CleaningOperationBatchStore),
        typeof(CleaningPreferenceService), typeof(CleaningUnsubscribeHistoryStore),
        typeof(CleanupOutcomeNotificationStateStore), typeof(ComposerRecoveryService),
        typeof(ComposerTemplateService), typeof(JournalUnfinishedWorkService), typeof(TaskUnfinishedWorkService),
        typeof(CalendarUnfinishedWorkService), typeof(SettingsIdentityUnfinishedWorkService),
        typeof(SettingsSenderUnfinishedWorkService), typeof(UndoSendWindowUnfinishedWorkService), typeof(SettingsNotificationUnfinishedWorkService), typeof(MailReminderDefaultsUnfinishedWorkService), typeof(ReplyDeadlineUnfinishedWorkService), typeof(MailRulesEditorUnfinishedWorkService), typeof(ComposerTemplateMetadataUnfinishedWorkService), typeof(AccountSetupUnfinishedWorkService), typeof(ContactMergeResolutionStore),
        typeof(DailyBriefNotificationStateStore), typeof(DailyBriefPreferenceService),
        typeof(HelperAccessPreferenceService), typeof(ImportRunOutcomeStore),
        typeof(LocalIdentityStore), typeof(LocalModelRuntimeService), typeof(LocalTaskStore),
        typeof(MailReminderPreferenceService), typeof(MailReminderService), typeof(MailRuleService),
        typeof(MailViewingPreferenceService), typeof(NotificationPreferenceService),
        typeof(NotificationReceiptStore), typeof(OnboardingStateStore),
        typeof(PriorityPersonNotificationStateStore), typeof(RightRailModulePreferenceService),
        typeof(SavedSearchStore), typeof(SecurityAttentionNotificationStateStore),
        typeof(SendDraftAttentionNotificationStateStore), typeof(SenderPreferenceService),
        typeof(ShellLayoutPreferenceService)
    ];

    internal sealed class ConfiguredProfileComposition(ProfileMutationDomain domain) :
        IProfileMutationDomainLifetime, IProfileDocumentMutationBindingLifetime, IProfileDocumentCaptureLifetime,
        IComposerRecoveryAttachmentOutputLifetime
    {
        internal ProfileMutationDomain Domain => domain;
        internal ProfileDocumentMutationBindings DocumentBindings = null!;
        internal ProfileDocumentCapture? DocumentCapture;
        internal ProfileExportCoordinator? ExportCoordinator;
        internal ProfileSoundAssetCapture? OptionalSoundCapture => soundCapture;
        internal ComposerRecoveryAttachmentLifetime? ComposerAttachments;
        private NotificationSoundAssets.ProfileSoundSource? soundSource;
        private ProfileSoundAssetCapture? soundCapture;
        internal ContactProviderPhotoService? PhotoService;
        private ServiceProvider? provider;
        private SqliteLocalMailStore? mailStore;
        private readonly object closeGate = new();
        private Task? actualClose;
        private Task? actualCaptureClose, actualDomainClose, actualBindingsClose;
        private Task? actualExportCoordinatorClose;
        private Task? actualSoundClose;
        private Task? actualPhotoClose;
        private Task? actualAttachmentClose, actualAttachmentRunner;
        private Task? actualSourceClose, actualCompletionClose;
        private Exception? firstFailure;
        private bool constructionProducerLive;
        private static readonly AsyncLocal<ConfiguredProfileComposition?> currentConstruction = new();

        internal static ConfiguredProfileComposition? EnterConstructionProducer(ConfiguredProfileComposition actual)
        {
            var previous = currentConstruction.Value;
            lock (actual.closeGate) actual.constructionProducerLive = true;
            currentConstruction.Value = actual;
            return previous;
        }
        internal static void LeaveConstructionProducer(ConfiguredProfileComposition actual,
            ConfiguredProfileComposition? previous)
        {
            lock (actual.closeGate) actual.constructionProducerLive = false;
            currentConstruction.Value = previous;
        }
        private void RequireNotCurrentConstructionProducer()
        {
            lock (closeGate)
                if (constructionProducerLive && ReferenceEquals(currentConstruction.Value, this))
                    throw new InvalidOperationException("A profile constructor cannot join its encompassing construction close.");
        }

        internal void RetainConstructedProvider(ServiceProvider actual) => provider = actual;
        internal void RetainConstructedMailStore(SqliteLocalMailStore actual) => mailStore = actual;
        internal ProfileExportCoordinator RequireExportCoordinator() => ExportCoordinator ??
            throw new InvalidOperationException("The actual configured export coordinator is unavailable.");
        internal ProfileDocumentCapture RequireDocumentCapture() => DocumentCapture ??
            throw new InvalidOperationException("The actual document capture registry is not configured.");
        // Resolve only the existing host behind the exact routing wrapper.
        // The source is pure memory and is retained before adapter/binding work.
        internal void ConfigureSoundCapture(IPlatformServices routedPlatform)
        {
            var physical = routedPlatform is IPlatformPhysicalOwnership routed
                ? routed.PhysicalPlatformOwner : routedPlatform;
            if (!OperatingSystem.IsIOS() || IntPtr.Size != 8 ||
                physical is not IProfileSoundAssetSourcePlatform actualSoundPlatform)
                return; // Ordinary startup remains available; capture is unsupported.
            soundSource = actualSoundPlatform.ProfileSoundSource ??
                throw new InvalidOperationException("The actual sound source owner is unavailable.");
            var actual = new ProfileSoundAssetCapture(Domain, soundSource);
            soundCapture = actual; // Before privately issued participant binding can fail.
            actual.BindProfileMutationParticipant(Domain.BindParticipant(actual,
                ProfileMutationFamily.ApplicationAssets));
        }

        internal ProfileSoundAssetCapture RequireSoundCapture()
        {
            if (soundCapture is { } actual) return actual;
            if (soundSource is not null)
                throw new InvalidOperationException("The actual sound capture adapter is not configured.");
            throw new PlatformNotSupportedException("Imported sound capture is unavailable on this actual platform.");
        }

        internal void RecordFirstFailure(Exception error) { lock (closeGate) firstFailure ??= error; }

        public Task CloseProfileMutationDomainAsync() => CloseOwnedProfileGroupAsync();
        public Task CloseProfileDocumentBindingsAsync() => CloseOwnedProfileGroupAsync();
        public Task CloseProfileDocumentCaptureAsync() => CloseOwnedProfileGroupAsync();

        private Task CloseOwnedProfileGroupAsync()
        {
            RequireNotCurrentConstructionProducer();
            Domain.RequireNotCurrentDomainProducer();
            soundSource?.RequireNotCurrentSelectionProducer();
            PhotoService?.RequireNotCurrentProfilePhotoProducer();
            DocumentCapture?.RequireNotCurrentCaptureProducer();
            ExportCoordinator?.RequireNotCurrentCaptureProducer();
            ComposerAttachments?.RequireNotCurrentProducerOrReader();
            TaskCompletionSource admitted;
            lock (closeGate)
            {
                if (actualClose is not null) return actualClose;
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actualClose = admitted.Task;
            }
            _ = CloseGroupCoreAsync(admitted);
            return admitted.Task;
        }

        private async Task CloseGroupCoreAsync(TaskCompletionSource completion)
        {
            Exception? first = null;
            try
            {
                // New encompassing capture source/output owner must finish its
                // exact admitted children before the existing lower group closes.
                // Preserve every original lower close body and field unchanged.
                try
                {
                    actualExportCoordinatorClose = ExportCoordinator?.DisposeAsync().AsTask() ?? Task.CompletedTask;
                    await actualExportCoordinatorClose.ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    RecordFirstFailure(error); completion.TrySetException(error); return;
                }
                // Start independent admission seals before joining any one of them.
                try { actualCaptureClose = DocumentCapture?.CloseProfileDocumentCaptureAsync() ?? Task.CompletedTask; }
                catch (Exception error) { first ??= error; RecordFirstFailure(error); }
                // The same source is available even if adapter construction or
                // participant binding failed. Its own cached join retains B.
                try { actualSoundClose = soundSource is { } actualSound
                    ? actualSound.DisposeAsync().AsTask() : Task.CompletedTask; }
                catch (Exception error) { first ??= error; RecordFirstFailure(error); }
                try { actualPhotoClose = PhotoService is { } actualPhoto
                    ? actualPhoto.DisposeAsync().AsTask() : Task.CompletedTask; }
                catch (Exception error) { first ??= error; RecordFirstFailure(error); }
                try { actualDomainClose = Domain.CloseProfileMutationDomainAsync(); }
                catch (Exception error) { first ??= error; RecordFirstFailure(error); }
                try { actualBindingsClose = DocumentBindings?.CloseProfileDocumentBindingsAsync() ?? Task.CompletedTask; }
                catch (Exception error) { first ??= error; RecordFirstFailure(error); }
                foreach (var actual in new[] { actualCaptureClose, actualDomainClose, actualBindingsClose, actualSoundClose, actualPhotoClose })
                    if (actual is not null)
                        try { await actual.ConfigureAwait(false); }
                        catch (Exception error) { first ??= error; RecordFirstFailure(error); }
                if (first is null && actualCaptureClose is not null && actualDomainClose is not null && actualBindingsClose is not null && actualSoundClose is not null && actualPhotoClose is not null)
                    completion.TrySetResult();
                else completion.TrySetException(first ?? new InvalidOperationException("Actual profile group close is unconfirmed."));
            }
            catch (Exception error)
            {
                // A fallible join/snapshot must settle the already reserved
                // close promise. Exact fields retain all started barriers/debt.
                first ??= error;
                RecordFirstFailure(error);
                completion.TrySetException(first);
            }
        }

        // App invokes this only at its genuine post-Main join. MCP has no
        // Main and invokes it after the server producer has returned. The early
        // mutation-group seal must never start Main disposal or clear UI slots.
        public Task CloseComposerRecoveryAttachmentOutputsAsync()
        {
            RequireNotCurrentConstructionProducer();
            Domain.RequireNotCurrentDomainProducer();
            soundSource?.RequireNotCurrentSelectionProducer();
            PhotoService?.RequireNotCurrentProfilePhotoProducer();
            DocumentCapture?.RequireNotCurrentCaptureProducer();
            ExportCoordinator?.RequireNotCurrentCaptureProducer();
            ComposerAttachments?.RequireNotCurrentProducerOrReader();
            lock (closeGate)
            {
                if (actualAttachmentClose is not null) return actualAttachmentClose;
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                actualAttachmentClose = completion.Task;
                try { actualAttachmentRunner = CloseAttachmentOutputsCoreAsync(completion, start.Task); start.TrySetResult(); }
                catch (Exception error) { start.TrySetException(error); completion.TrySetException(error); RecordFirstFailure(error); throw; }
                return actualAttachmentClose;
            }
        }
        private async Task CloseAttachmentOutputsCoreAsync(TaskCompletionSource completion, Task start)
        {
            Exception? first = null;
            try
            {
                await start.ConfigureAwait(false);
                // Join lower document producers before output-only retirement.
                // These results own fresh arrays, with no native/key loan.
                try { await CloseOwnedProfileGroupAsync().ConfigureAwait(false); }
                catch (Exception error) { first = error; RecordFirstFailure(error); }
                try
                {
                    if (ComposerAttachments is { } actual)
                        await actual.CloseAfterActualUiAndDocumentDrainAsync().ConfigureAwait(false);
                }
                catch (Exception error) { first ??= error; RecordFirstFailure(error); }
                if (first is null) completion.TrySetResult(); else completion.TrySetException(first);
            }
            catch (Exception error) { RecordFirstFailure(error); completion.TrySetException(first ?? error); }
        }

        private Task? actualFailedRetirement;
        private Task? actualFailedRetirementRunner;
        private Task? actualProviderClose;
        private Exception? firstRetirementFailure;
        private static readonly AsyncLocal<ConfiguredProfileComposition?> currentRetirement = new();
        private bool retirementProducerLive;

        internal void RecordRetirementFailure(Exception error)
        { lock (closeGate) { firstRetirementFailure ??= error; firstFailure ??= error; } }
        internal bool OwnsProvider(ServiceProvider actual) => ReferenceEquals(provider, actual);

        internal Task RetireFailedConstructionAsync() => JoinFailedRetirementAsync(StartFailedRetirement());

        private Task StartFailedRetirement()
        {
            RequireNotCurrentConstructionProducer();
            Domain.RequireNotCurrentDomainProducer();
            soundSource?.RequireNotCurrentSelectionProducer();
            PhotoService?.RequireNotCurrentProfilePhotoProducer();
            DocumentCapture?.RequireNotCurrentCaptureProducer();
            ExportCoordinator?.RequireNotCurrentCaptureProducer();
            ComposerAttachments?.RequireNotCurrentProducerOrReader();
            TaskCompletionSource admitted;
            lock (closeGate)
            {
                if (retirementProducerLive && ReferenceEquals(currentRetirement.Value, this))
                    throw new InvalidOperationException("A construction retirement callback cannot join its own close.");
                if (actualFailedRetirement is not null) return actualFailedRetirement;
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actualFailedRetirement = admitted.Task;
                actualFailedRetirementRunner = RetireFailedConstructionCoreAsync(admitted);
            }
            return admitted.Task;
        }

        private async Task JoinFailedRetirementAsync(Task actualCompletion)
        {
            Exception? first = null;
            try { await actualCompletion.ConfigureAwait(false); }
            catch (Exception error) { first = error; }
            Task? actualRunner; lock (closeGate) actualRunner = actualFailedRetirementRunner;
            if (actualRunner is not null)
                try { await actualRunner.ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }

        private async Task RetireFailedConstructionCoreAsync(TaskCompletionSource completion)
        {
            await Task.Yield(); // Retain the actual runner before close/native callbacks.
            var previous = currentRetirement.Value; currentRetirement.Value = this;
            lock (closeGate) retirementProducerLive = true;
            Exception? retirement = null;
            try
            {
                Task? group = null;
                try { group = CloseOwnedProfileGroupAsync(); }
                catch (Exception error) { retirement ??= error; RecordRetirementFailure(error); }
                if (mailStore is not null)
                {
                    try { actualSourceClose = ((IRuleOriginalSourceStoreLifetime)mailStore).CloseSourceStoreLifetimeAsync(); }
                    catch (Exception error) { retirement ??= error; RecordRetirementFailure(error); }
                    try { actualCompletionClose = ((IClaimedProviderCompletionLifetime)mailStore).CloseClaimedProviderCompletionsAsync(); }
                    catch (Exception error) { retirement ??= error; RecordRetirementFailure(error); }
                }
                else { actualSourceClose = Task.CompletedTask; actualCompletionClose = Task.CompletedTask; }
                foreach (var actual in new[] { group, actualSourceClose, actualCompletionClose })
                    if (actual is not null)
                        try { await actual.ConfigureAwait(false); }
                        catch (Exception error) { retirement ??= error; RecordRetirementFailure(error); }
                // No provider was handed to UI/MCP. The constructor producer
                // has finished, and the same lifetime rejoins any real partially
                // constructed Main before releasing an actual attachment slot.
                try { await CloseComposerRecoveryAttachmentOutputsAsync().ConfigureAwait(false); }
                catch (Exception error) { retirement ??= error; RecordRetirementFailure(error); }
                if (group is null || actualSourceClose is null || actualCompletionClose is null)
                    retirement ??= new InvalidOperationException("Actual construction retirement admission is unconfirmed.");
                // The physical provider is downstream of all actual independent
                // joins. No failed task or nominal flag authorizes its release.
                if (retirement is null && provider is { } actualProvider)
                {
                    var providerCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    actualProviderClose = providerCompletion.Task; // before DI/native DisposeAsync callbacks
                    try
                    {
                        await actualProvider.DisposeAsync().ConfigureAwait(false);
                        providerCompletion.TrySetResult();
                    }
                    catch (Exception error)
                    {
                        retirement = error; RecordRetirementFailure(error);
                        providerCompletion.TrySetException(error); _ = providerCompletion.Task.Exception;
                    }
                }
                if (retirement is null) completion.TrySetResult();
                else completion.TrySetException(retirement);
            }
            catch (Exception error)
            { RecordRetirementFailure(error); completion.TrySetException(error); }
            finally
            {
                lock (closeGate) retirementProducerLive = false;
                currentRetirement.Value = previous;
            }
        }
    }

    // One concrete startup slot owns the genuine construction and its actual
    // producer/retirement tasks. It grants no profile data or capture authority.
    internal sealed class SelectedProfileConstructionCustody : IAsyncDisposable
    {
        private readonly object gate = new();
        private readonly TaskCompletionSource producerSettled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ConfiguredProfileComposition? composition;
        private ServiceProvider? actualResult;
        private Task? producerRunner;
        private Task? close;
        private Task? retirementRunner;
        private bool started, producerLive, retirementLive, handedOff;
        private static readonly AsyncLocal<SelectedProfileConstructionCustody?> currentProducer = new();
        private static readonly AsyncLocal<SelectedProfileConstructionCustody?> currentClose = new();

        internal void RetainActualComposition(ConfiguredProfileComposition actual)
        {
            lock (gate)
            {
                if (!started || !producerLive || !ReferenceEquals(currentProducer.Value, this) || composition is not null)
                    throw new InvalidOperationException("The actual startup construction slot is unavailable.");
                composition = actual; // strong exact owner before header/native/DI I/O
            }
        }

        internal Task<ServiceProvider> RunConstructionAsync(Func<Task<ServiceProvider>> actualProducer)
        {
            var completion = new TaskCompletionSource<ServiceProvider>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                if (started || close is not null) throw new InvalidOperationException("Startup construction admission is closed.");
                started = true;
                producerRunner = RunProducerAsync(actualProducer, completion);
            }
            return completion.Task;
        }

        private async Task RunProducerAsync(Func<Task<ServiceProvider>> actualProducer, TaskCompletionSource<ServiceProvider> completion)
        {
            await Task.Yield(); // Actual runner is retained before factory callbacks.
            var previous = currentProducer.Value; currentProducer.Value = this;
            try
            {
                lock (gate)
                {
                    if (close is not null) throw new InvalidOperationException("Queued startup construction was closed before producer start.");
                    producerLive = true;
                }
                var actual = await actualProducer();
                lock (gate) actualResult = actual;
                completion.TrySetResult(actual);
            }
            catch (Exception error) { completion.TrySetException(error); }
            finally
            {
                lock (gate) producerLive = false;
                currentProducer.Value = previous;
                producerSettled.TrySetResult();
            }
        }

        internal void TransferActualProvider(ServiceProvider actual)
        {
            lock (gate)
            {
                if (close is not null || handedOff || !ReferenceEquals(actualResult, actual) ||
                    composition is null || !composition.OwnsProvider(actual))
                    throw new InvalidOperationException("Only the exact prepared provider can transfer startup custody.");
                handedOff = true;
            }
        }

        public ValueTask DisposeAsync()
        {
            TaskCompletionSource admitted;
            lock (gate)
            {
                if ((producerLive && ReferenceEquals(currentProducer.Value, this)) || (retirementLive && ReferenceEquals(currentClose.Value, this)))
                    throw new InvalidOperationException("A startup producer or retirement callback cannot close its own custody.");
                if (handedOff) throw new InvalidOperationException("The prepared provider is owned by the application handoff.");
                if (close is not null) return new(JoinRetirementAsync(close));
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); close = admitted.Task;
                if (!started) producerSettled.TrySetResult();
                retirementRunner = RetireAsync(admitted);
            }
            return new(JoinRetirementAsync(admitted.Task));
        }

        private async Task JoinRetirementAsync(Task actualCompletion)
        {
            Exception? first = null;
            try { await actualCompletion.ConfigureAwait(false); }
            catch (Exception error) { first = error; }
            Task? actualRunner; lock (gate) actualRunner = retirementRunner;
            if (actualRunner is not null)
                try { await actualRunner.ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }

        private async Task RetireAsync(TaskCompletionSource completion)
        {
            await Task.Yield(); // Store the actual retirement task before lower callbacks.
            var previous = currentClose.Value; currentClose.Value = this;
            lock (gate) retirementLive = true;
            try
            {
                await producerSettled.Task.ConfigureAwait(false);
                Task? actualRunner; ConfiguredProfileComposition? actual;
                lock (gate) { actualRunner = producerRunner; actual = composition; }
                if (actualRunner is not null) await actualRunner.ConfigureAwait(false);
                if (actual is not null) await actual.RetireFailedConstructionAsync().ConfigureAwait(false);
                completion.TrySetResult();
            }
            catch (Exception error) { completion.TrySetException(error); }
            finally
            {
                lock (gate) retirementLive = false;
                currentClose.Value = previous;
            }
        }
    }
}
