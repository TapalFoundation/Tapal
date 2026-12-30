// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Reflection;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Documents;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Tests.Shared;

namespace Tapal.IntegrationTests;

[Collection("TapalIntegrationHeavySequential")]
public sealed class Wave19DesktopRouteAndCustodyTests
{
    // Requirement L3371 (PROFILE-EXPORT-P2C-DESKTOP-ROUTE):
    // Verifies explicit --profile / --create-new-profile CLI parsing, Program.ConfigureDesktopLaunchFactories
    // enforcing asynchronous ExplicitProfileStartupSession with zero synchronous ServiceProviderFactory fallback,
    // strict rejection of TAPAL_HOME + selected profile, and preserved unselected launch route.
    [Fact]
    public async Task DesktopSelectedProfileRoute_EnforcesAsyncSession_BlocksSyncFallbackAndDevHome_L3371()
    {
        var desktopDll = TestHostArtifacts.Require(TestHostArtifact.DesktopApp);
        var desktopAssembly = Assembly.LoadFrom(desktopDll);
        var bootstrapAssembly = Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName(desktopDll)!, "Tapal.Bootstrap.dll"));
        var startupRequestType = bootstrapAssembly.GetType("Tapal.Bootstrap.RuleProfileStartupRequest", throwOnError: true)!;
        var parseMethod = startupRequestType.GetMethod("Parse", BindingFlags.Public | BindingFlags.Static)!;
        var profileStartupType = bootstrapAssembly.GetType("Tapal.Bootstrap.RuleProfileStartup", throwOnError: true)!;
        var prepareMethod = profileStartupType.GetMethod("PrepareAsync", BindingFlags.Public | BindingFlags.Static)!;

        object? ParseArgs(params string[] args)
        {
            try
            {
                return parseMethod.Invoke(null, [args]);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        var validId = new string('a', 64);
        Assert.Null(ParseArgs());
        var createReq = ParseArgs("--create-new-profile");
        Assert.NotNull(createReq);
        Assert.True((bool)startupRequestType.GetProperty("CreateNew")!.GetValue(createReq)!);
        Assert.Null(startupRequestType.GetProperty("ExistingProfileId")!.GetValue(createReq));

        var existingReq = ParseArgs("--profile", validId);
        Assert.NotNull(existingReq);
        Assert.False((bool)startupRequestType.GetProperty("CreateNew")!.GetValue(existingReq)!);
        Assert.Equal(validId, (string?)startupRequestType.GetProperty("ExistingProfileId")!.GetValue(existingReq));

        Assert.Throws<ArgumentException>(() => ParseArgs("--create-new-profile", "--profile", validId));
        Assert.Throws<ArgumentException>(() => ParseArgs("--profile", "not-hex"));
        Assert.Throws<ArgumentException>(() => ParseArgs("--profile"));

        var root = ResolveCanonicalDirectory(Directory.CreateTempSubdirectory("tapal-w19-p2c-").FullName);
        var prevService = Tapal.App.App.ServiceProviderFactory;
        var prevStartup = Tapal.App.App.ProfileStartupFactory;
        var prevHome = Environment.GetEnvironmentVariable("TAPAL_HOME");

        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var selected = await RuleDesktopProfileCatalog.CreateEnrolledDistinctOnConfiguredPlatformAsync(
                platform.Paths.DataDirectory,
                platform.SecretStore,
                static creator => new DesktopRuleContinuityNativeBacking(creator),
                CancellationToken.None);

            var programType = desktopAssembly.GetType("Tapal.Platform.Desktop.Program", throwOnError: true)!;
            var configureFactories = programType.GetMethod("ConfigureDesktopLaunchFactories", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

            // 1. Selected profile with launchRootDirectory == null must refuse synchronous ServiceProviderFactory
            //    and supply an ExplicitProfileStartupSession when mcpStdioRequested == false.
            configureFactories.Invoke(null, [null, TapalApplicationExtent.Full, selected, false]);
            var syncFallbackErr = Assert.Throws<InvalidOperationException>(() =>
                Tapal.App.App.ServiceProviderFactory!(null));
            Assert.Contains("owned asynchronous startup route", syncFallbackErr.Message, StringComparison.Ordinal);

            if (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows())
            {
                Assert.NotNull(Tapal.App.App.ProfileStartupFactory);
                await using var asyncSession = Tapal.App.App.ProfileStartupFactory!(null);
                Assert.NotNull(asyncSession);
            }

            // 2. Selected profile combined with a TAPAL_HOME dev root refuses both factories immediately.
            configureFactories.Invoke(null, [root, TapalApplicationExtent.Full, selected, false]);
            var devServiceErr = Assert.Throws<InvalidOperationException>(() => Tapal.App.App.ServiceProviderFactory!(root));
            Assert.Contains("cannot use a development home", devServiceErr.Message, StringComparison.Ordinal);
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows())
            {
                var devStartupErr = Assert.Throws<InvalidOperationException>(() => Tapal.App.App.ProfileStartupFactory!(root));
                Assert.Contains("cannot use a development home", devStartupErr.Message, StringComparison.Ordinal);
            }

            // 3. mcpStdioRequested == true disables ProfileStartupFactory even for selected profile.
            configureFactories.Invoke(null, [null, TapalApplicationExtent.Full, selected, true]);
            Assert.Null(Tapal.App.App.ProfileStartupFactory);

            // 4. Real TAPAL_HOME + --create-new-profile CLI invocation refuses cleanly before opening storage.
            Environment.SetEnvironmentVariable("TAPAL_HOME", root);
            var prepareTask = (Task)prepareMethod.Invoke(null, [createReq, CancellationToken.None])!;
            var envErr = await Assert.ThrowsAsync<InvalidOperationException>(() => prepareTask);
            Assert.Contains("cannot use TAPAL_HOME", envErr.Message, StringComparison.Ordinal);
        }
        finally
        {
            Tapal.App.App.ServiceProviderFactory = prevService;
            Tapal.App.App.ProfileStartupFactory = prevStartup;
            Environment.SetEnvironmentVariable("TAPAL_HOME", prevHome);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    // Requirement L1787 (ProfileDocumentCapture end-to-end compatibility with Step 3 lock & damaged backup):
    // Verifies that after ShellLayoutPreferenceService.ResetAsync backs up damaged state and holds .lock,
    // full ProfileDocumentCapture.CaptureAsync succeeds and includes config/shell-layout-preferences.json.
    [Fact]
    public async Task WholeProfileDocumentCapture_Succeeds_WithShellLayoutDamagedBackupAndLockFiles_L1787()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w19-capture-").FullName;
        try
        {
            var appRoot = Path.Combine(root, "capture-app");
            var profileRoot = Path.Combine(appRoot, "profiles-v1", "default");
            Directory.CreateDirectory(appRoot);
            Directory.CreateDirectory(profileRoot);
            var capturePlatform = new LocalDevelopmentPlatformServices(profileRoot, false, false);
            var domain = await ProfileMutationDomain.CreateAsync(appRoot, profileRoot, CancellationToken.None);
            var bindings = ProfileDocumentMutationOwnership.CreateBindings(domain);
            ProfileDocumentCapture? documentCapture = null;
            SqliteLocalMailStore? captureMailStore = null;

            try
            {
                ProfileDocumentMutationOwnership.ConfigurePrivatePreferenceConstructors(capturePlatform, domain, bindings);
                captureMailStore = new SqliteLocalMailStore(
                    new TapalStoreOptions(
                        Path.Combine(capturePlatform.Paths.DataDirectory, "tapal.db"),
                        Path.Combine(capturePlatform.Paths.DataDirectory, "blobs"),
                        EncryptAtRest: false,
                        EnableFullTextSearch: false));
                captureMailStore.BindProfileMutationDomain(domain);

                var owners = new List<ProfileDocumentOwnerBinding>(48);
                ProfileDocumentOwnerBinding BindOwner(object instance)
                {
                    var participant = domain.BindParticipant(instance, ProfileMutationFamily.PrivateDocument);
                    bindings.BindOwner(instance, participant);
                    return new ProfileDocumentOwnerBinding(instance, participant);
                }

                owners.Add(BindOwner(new AccountConfigurationStore(capturePlatform)));
                owners.Add(BindOwner(new AccountHealthNotificationStateStore(capturePlatform)));
                owners.Add(BindOwner(new AppearancePreferenceService(capturePlatform)));
                owners.Add(BindOwner(new CalendarReminderNotificationService(capturePlatform)));
                owners.Add(BindOwner(new CleaningAssistantRunStore(capturePlatform)));
                owners.Add(BindOwner(new CleaningOperationBatchStore(capturePlatform)));
                owners.Add(BindOwner(new CleaningPreferenceService(capturePlatform)));
                owners.Add(BindOwner(new CleaningUnsubscribeHistoryStore(capturePlatform)));
                owners.Add(BindOwner(new CleanupOutcomeNotificationStateStore(capturePlatform)));

                var composerRecovery = new ComposerRecoveryService(capturePlatform);
                var composerBinding = BindOwner(composerRecovery);
                composerRecovery.ConfigureAttachmentLifetime(domain, composerBinding.Participant);
                owners.Add(composerBinding);

                owners.Add(BindOwner(new ComposerTemplateService(capturePlatform)));

                void AddConditional<T>(T service, Action<T, ProfileMutationDomain, IProfileMutationParticipant> wire)
                    where T : class
                {
                    var b = BindOwner(service);
                    wire(service, domain, b.Participant);
                    owners.Add(b);
                }

                AddConditional(new JournalUnfinishedWorkService(capturePlatform), (s, d, p) => s.ConfigureConditionalDocument(d, p));
                AddConditional(new TaskUnfinishedWorkService(capturePlatform), (s, d, p) => s.ConfigureConditionalDocument(d, p));
                AddConditional(new CalendarUnfinishedWorkService(capturePlatform), (s, d, p) => s.ConfigureConditionalDocument(d, p));
                AddConditional(new SettingsIdentityUnfinishedWorkService(capturePlatform), (s, d, p) => s.ConfigureConditionalDocument(d, p));
                AddConditional(new SettingsSenderUnfinishedWorkService(capturePlatform), (s, d, p) => s.ConfigureConditionalDocument(d, p));
                AddConditional(new UndoSendWindowUnfinishedWorkService(capturePlatform), (s, d, p) => s.ConfigureConditionalDocument(d, p));
                AddConditional(new SettingsNotificationUnfinishedWorkService(capturePlatform), (s, d, p) => s.ConfigureConditionalDocument(d, p));
                AddConditional(new MailReminderDefaultsUnfinishedWorkService(capturePlatform), (s, d, p) => s.ConfigureConditionalDocument(d, p));
                AddConditional(new ReplyDeadlineUnfinishedWorkService(capturePlatform), (s, d, p) => s.ConfigureConditionalDocument(d, p));
                AddConditional(new MailRulesEditorUnfinishedWorkService(capturePlatform), (s, d, p) => s.ConfigureConditionalDocument(d, p));
                AddConditional(new ComposerTemplateMetadataUnfinishedWorkService(capturePlatform), (s, d, p) => s.ConfigureConditionalDocument(d, p));
                AddConditional(new AccountSetupUnfinishedWorkService(capturePlatform), (s, d, p) => s.ConfigureConditionalDocument(d, p));

                owners.Add(BindOwner(new ContactMergeResolutionStore(capturePlatform)));
                owners.Add(BindOwner(new DailyBriefNotificationStateStore(capturePlatform)));
                owners.Add(BindOwner(new DailyBriefPreferenceService(capturePlatform)));
                owners.Add(BindOwner(new HelperAccessPreferenceService(capturePlatform)));
                owners.Add(BindOwner(new ImportRunOutcomeStore(capturePlatform)));
                owners.Add(BindOwner(new LocalIdentityStore(capturePlatform)));
                owners.Add(BindOwner(new LocalModelRuntimeService(capturePlatform)));
                owners.Add(BindOwner(new LocalTaskStore(capturePlatform)));
                owners.Add(BindOwner(new MailReminderPreferenceService(capturePlatform)));

                var mailReminder = new MailReminderService(capturePlatform);
                var mailReminderBinding = BindOwner(mailReminder);
                captureMailStore.BindGraphTrackedSendHistory(
                    domain, mailReminderBinding.Participant, mailReminder,
                    mailReminder.CreateGraphTrackedSendHistoryReceiver(domain, mailReminderBinding.Participant));
                owners.Add(mailReminderBinding);

                owners.Add(BindOwner(new MailRuleService(capturePlatform)));
                owners.Add(BindOwner(new MailViewingPreferenceService(capturePlatform)));
                owners.Add(BindOwner(new NotificationPreferenceService(capturePlatform)));
                owners.Add(BindOwner(new NotificationReceiptStore(capturePlatform)));
                owners.Add(BindOwner(new OnboardingStateStore(capturePlatform)));
                owners.Add(BindOwner(new PriorityPersonNotificationStateStore(capturePlatform)));
                owners.Add(BindOwner(new RightRailModulePreferenceService(capturePlatform)));
                owners.Add(BindOwner(new SavedSearchStore(capturePlatform)));
                owners.Add(BindOwner(new SecurityAttentionNotificationStateStore(capturePlatform)));
                owners.Add(BindOwner(new SendDraftAttentionNotificationStateStore(capturePlatform)));
                owners.Add(BindOwner(new SenderPreferenceService(capturePlatform)));

                var shellLayout = new ShellLayoutPreferenceService(capturePlatform);
                owners.Add(BindOwner(shellLayout));
                owners.Add(ProfileDocumentCapture.CreateActualLabelDraftOwner(capturePlatform, domain, bindings));
                _ = new InboxModePreferenceService(capturePlatform);
                _ = new UndoSendWindowPreferenceService(capturePlatform);
                owners.AddRange(ProfileDocumentMutationOwnership.GetActualPrivatePreferenceOwners(capturePlatform, bindings));

                documentCapture = ProfileDocumentCapture.CreateConfigured(capturePlatform, domain, owners);
                await captureMailStore.InitializeAsync(CancellationToken.None);

                // Write damaged shell layout bytes, then explicitly ResetAsync (producing .lock + -damaged-*.bak).
                Directory.CreateDirectory(capturePlatform.Paths.ConfigDirectory);
                var layoutPath = Path.Combine(capturePlatform.Paths.ConfigDirectory, "shell-layout-preferences.json");
                await File.WriteAllTextAsync(layoutPath, "{damaged-for-capture-check");
                _ = await shellLayout.ResetAsync(CancellationToken.None);
                Assert.Single(Directory.GetFiles(capturePlatform.Paths.ConfigDirectory, "shell-layout-preferences-damaged-*.bak"));
                Assert.True(File.Exists(layoutPath + ".lock"));

                string? capturedLayoutJson = null;
                await using (var pause = await domain.PauseWritersAsync(CancellationToken.None))
                {
                    await documentCapture.CaptureAsync(
                        pause,
                        (snapshot, _) =>
                        {
                            var fact = Assert.Single(snapshot.Documents, d => d.RelativeName == "config/shell-layout-preferences.json");
                            capturedLayoutJson = Encoding.UTF8.GetString(fact.LogicalPayload.Span);
                            return Task.CompletedTask;
                        },
                        CancellationToken.None);
                }

                Assert.NotNull(capturedLayoutJson);
                Assert.Contains("accountRailWidth", capturedLayoutJson!, StringComparison.Ordinal);
            }
            finally
            {
                if (documentCapture is not null)
                {
                    await documentCapture.CloseProfileDocumentCaptureAsync();
                }

                await bindings.CloseProfileDocumentBindingsAsync();
                await domain.CloseProfileMutationDomainAsync();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static string ResolveCanonicalDirectory(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        if (string.IsNullOrEmpty(full) || !full.StartsWith('/'))
            return full;

        var current = "/";
        foreach (var segment in full[1..].Split('/'))
        {
            if (string.IsNullOrEmpty(segment))
                continue;

            var candidate = Path.Combine(current, segment);
            var target = new DirectoryInfo(candidate).ResolveLinkTarget(returnFinalTarget: true);
            current = target is not null
                ? (Path.IsPathFullyQualified(target.FullName)
                    ? Path.GetFullPath(target.FullName)
                    : Path.GetFullPath(Path.Combine(current, target.FullName)))
                : candidate;
        }

        return current;
    }
}
