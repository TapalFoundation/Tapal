// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Reflection;
using Avalonia;
using Avalonia.Controls.Platform;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Innvt.Framework.Avalonia.Controls;
using Tapal.App.Services;
using Tapal.App.Views;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.UiTests;

public sealed class Wave52FrameworkAdoptionAndThemeCustodyUiTests
{
    private static readonly string Digest1 = new('1', 64);
    private static readonly string Digest2 = new('2', 64);
    private static readonly string Digest3 = new('3', 64);
    private static readonly string Digest4 = new('4', 64);
    private static readonly string Digest5 = new('5', 64);

    [Fact]
    public void KeyboardAwareComposerHost_adopts_Framework_KeyboardViewportReflowHelper_and_preserves_docked_semantics()
    {
        var host = new KeyboardAwareComposerHost();
        Assert.Equal(0d, host.ReflowHelperBottomInset);
        Assert.False(host.IsInputPaneSubscribed);
        Assert.Equal(650d, host.AvailableComposerHeight);

        Assert.Equal(248d, KeyboardAwareComposerHost.CalculateBottomInset(
            new Rect(0, 100, 393, 700),
            new Size(393, 852),
            InputPaneState.Open,
            new Rect(0, 552, 393, 300)));

        // Floating/narrow keyboard remains excluded cleanly.
        Assert.Equal(0d, KeyboardAwareComposerHost.CalculateBottomInset(
            new Rect(0, 100, 393, 700),
            new Size(393, 852),
            InputPaneState.Open,
            new Rect(40, 552, 300, 300)));

        Assert.Equal(300d, KeyboardAwareComposerHost.CalculateComposerHeight(620, 302, 18));
    }

    [Fact]
    public async Task TapalAccessibleFieldFactory_configures_Framework_LabeledTextField_a11y_and_verbatim_text_L3924()
    {
        _ = await TestLiveUiDispatcher.InvokeAsync(() =>
        {
            using var appScope = EnterScopedThemeApplication();
            var field = TapalAccessibleFieldFactory.CreateField(
                label: "IMAP Port",
                text: "0",
                placeholderText: "993",
                hintText: "Use standard TLS port 993 or explicit override.",
                errorText: null);

            Assert.Equal("0", field.Text);
            Assert.True(field.MinHeight >= TapalAccessibleFieldFactory.MinimumTouchTargetHeight);

            Assert.True(TapalAccessibleFieldFactory.TryReadAccessibilityState(
                field,
                out var resolvedName,
                out var helpText,
                out var isInvalid,
                out var inputMinHeight));

            Assert.Equal("IMAP Port", resolvedName);
            Assert.NotEqual("993", resolvedName);
            Assert.Contains("993", helpText, StringComparison.Ordinal);
            Assert.False(isInvalid);
            Assert.True(inputMinHeight >= TapalAccessibleFieldFactory.MinimumTouchTargetHeight);

            // Setting invalid/whitespace text preserves verbatim text without implicit trimming or placeholder fallback.
            field.Text = "  custom-raw  ";
            field.ErrorText = "Port must be numeric.";
            Assert.Equal("  custom-raw  ", field.Text);

            Assert.True(TapalAccessibleFieldFactory.TryReadAccessibilityState(
                field,
                out var nameAfterError,
                out var helpAfterError,
                out var isInvalidAfterError,
                out _));
            Assert.Equal("IMAP Port", nameAfterError);
            Assert.True(isInvalidAfterError);
            Assert.Contains("Port must be numeric.", helpAfterError, StringComparison.Ordinal);
            Assert.Contains("Use standard TLS port 993", helpAfterError, StringComparison.Ordinal);
            return true;
        });

        await TestLiveUiDispatcher.InvokeAsync(() =>
        {
            Assert.Null(global::Avalonia.Application.Current);
            return true;
        });
    }

    private static IDisposable EnterScopedThemeApplication()
    {
        var locatorType = typeof(Dispatcher).Assembly.GetType("Avalonia.AvaloniaLocator", throwOnError: true)!;
        var enterScope = locatorType.GetMethod("EnterScope", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingMethodException("Avalonia.AvaloniaLocator", "EnterScope");
        var scope = (IDisposable)enterScope.Invoke(null, null)!;
        try
        {
            var currentMutable = locatorType
                .GetProperty("CurrentMutable", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                ?.GetValue(null)
                ?? throw new InvalidOperationException("AvaloniaLocator.CurrentMutable unavailable.");

            var app = new global::Avalonia.Application();
            var baseUri = new Uri("avares://Tapal.UiTests/");
            app.Resources.MergedDictionaries.Add(new ResourceInclude(baseUri)
            {
                Source = new Uri("avares://Innvt.Framework.Design/Themes/DesignTokens.axaml")
            });
            app.Styles.Add(new FluentTheme());
            app.Styles.Add(new StyleInclude(baseUri)
            {
                Source = new Uri("avares://Innvt.Framework.Design/Themes/InnvtTheme.axaml")
            });

            var bindMethod = currentMutable.GetType()
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Single(m => m.Name == "Bind" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
            var registration = bindMethod.MakeGenericMethod(typeof(global::Avalonia.Application)).Invoke(currentMutable, null)!;
            var toConstantMethod = registration.GetType()
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Single(m => m.Name == "ToConstant" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1);
            toConstantMethod.MakeGenericMethod(typeof(global::Avalonia.Application)).Invoke(registration, [app]);

            return scope;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    [Fact]
    public void TapalLifetimeAndStopRosterCustodyService_exposes_runtime_facades_for_Wave51_policies()
    {
        var custody = new TapalLifetimeAndStopRosterCustodyService();
        var inc = Guid.NewGuid().ToString("N");
        var gen = Guid.NewGuid().ToString("N");

        // 1. Cleanup notification identity admission (L2199)
        var notify = custody.EvaluateCleanupNotificationAdmission(new CleanupNotificationAdmissionInput(
            BatchId: "w52-batch-1",
            AccountId: "acct-w52",
            AccountIncarnationId: inc,
            SourceScopeFingerprint: Digest1,
            HasSourceScope: true,
            IsQuietOrFocusSuppressed: false,
            AccountConfiguredInCurrentProfile: true,
            CurrentProfileAccountIncarnationId: inc,
            SenderGroupKey: "news@vendor.example",
            IsHistoricalImportOrUnscopedBatch: false,
            RequestedCount: 4,
            ResolvedCount: 4,
            AttentionCount: 0));
        Assert.True(notify.ShouldEmitNativeNotification);
        Assert.DoesNotContain("news@vendor.example", notify.RedactedSummaryTitle, StringComparison.OrdinalIgnoreCase);

        // 2. Prepared send provenance continuity (L2605)
        var origSend = new PreparedSendCredentialProvenance(
            OperationId: "w52-send-1",
            AccountId: "acct-w52",
            AccountIncarnationId: inc,
            WriterGeneration: gen,
            ProviderProfileId: "imap-smtp",
            AuthenticationKind: MailAuthenticationKind.BasicPassword,
            CredentialUserName: "user@example.test",
            BaseSecretName: "mail.account.acct-w52.credential",
            PrincipalFingerprint: Digest2);
        var sendDigest = PreparedSendCredentialProvenancePolicy.ComputeProvenanceDigest(origSend);
        var sendOk = custody.EvaluatePreparedSendRecoveryProvenance(origSend, sendDigest, origSend);
        Assert.Equal(PreparedSendContinuationDisposition.AllowExactContinuation, sendOk.Disposition);

        var sendDrifted = custody.EvaluatePreparedSendRecoveryProvenance(
            origSend, sendDigest, origSend with { WriterGeneration = Guid.NewGuid().ToString("N") });
        Assert.Equal(PreparedSendContinuationDisposition.HoldRequireReviewAndCopy, sendDrifted.Disposition);

        // 3. Account removal terminal receipt publication & verification (L1796 / L1859)
        var candidate = new AccountRemovalTerminalCandidate(
            AccountId: "acct-w52",
            OperationId: Guid.NewGuid(),
            LocalGeneration: gen,
            Mode: AccountRemovalTerminalMode.DeleteLocalData,
            AccountIncarnationId: inc,
            ReviewedProviderProfileId: "gmail",
            ReviewedPrimaryAddress: "user@example.test",
            ReviewedProviderKind: MailProviderKind.Gmail,
            ReviewedWriterGeneration: gen,
            RemovalWriterGeneration: gen,
            WitnessProviderProfileId: "gmail",
            AuthenticationKind: MailAuthenticationKind.OAuth2Bearer,
            CredentialUserName: "user@example.test",
            SecretName: "mail.account.acct-w52.credential",
            HasPrincipalSnapshot: true,
            MicrosoftPrincipal: null,
            GooglePrincipal: new GoogleOAuthPrincipal(GoogleOAuthPrincipal.CanonicalIssuer, "sub-w52"),
            CompletedAtUtc: new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero));
        var receipts = new AccountRemovalComponentReceipts(
            AccountRemovalComponentStatus.VerifiedComplete, Digest1,
            AccountRemovalComponentStatus.VerifiedComplete, Digest2,
            AccountRemovalComponentStatus.VerifiedComplete, Digest3,
            AccountRemovalComponentStatus.VerifiedComplete, Digest4,
            AccountRemovalComponentStatus.VerifiedComplete, Digest5);
        var pub = custody.EvaluateAccountRemovalTerminalReceiptPublication(candidate, receipts);
        Assert.True(pub.CanPublishTerminalReceipt);
        var verified = custody.VerifyAccountRemovalTerminalReceipt(candidate, candidate, receipts, pub.SealedCompletionDigest);
        Assert.True(verified.IsCompletionVerified);

        // 4. Registry-v1 observer + credential selection transition facade (L1826 / L1833)
        var regMissing = custody.EvaluateCredentialRegistryV1Observation(
            null,
            new AccountConfigurationExactSchema2Observation(AccountConfigurationExactSchema2ObservationStatus.MissingUnproven));
        Assert.Equal(CredentialRegistryV1ObservationStatus.AbsentExactKey, regMissing.Status);
        Assert.False(regMissing.MutatedStorage);

        var transitionHeld = custody.EvaluateCredentialSelectionTransition(
            CredentialSelectionTransitionKind.UsernameOrPrincipalChange,
            "acct-w52", inc, inc, "gmail", "gmail", "oauth2Bearer", "oauth2Bearer", "sub-1", "sub-2");
        Assert.False(transitionHeld.IsAllowedWithoutExplicitReset);
        Assert.True(transitionHeld.RequiresReviewedReselection);
    }
}
