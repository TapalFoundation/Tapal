using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Diagnostics;
using Tapal.Mcp;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    [RelayCommand]
    private Task CreateMcpClientAsync() => RunMcpConfigUiActionAsync(CreateMcpClientCoreAsync, allowHeadless: true);

    private Task CreateMcpClientCoreAsync()
    {
        var lease = TryAdmitMcpClientOperation(McpClientOperation.Register, out var ownershipHeld);
        if (lease is null)
        {
            if (ownershipHeld) ReportMcpRegistryAdmissionHeld();
            return Task.CompletedTask; // Refused command handled, no registry acknowledgment.
        }
        return TrackMcpClientOperation(lease, async () =>
        {
            var intent = BeginMcpClientIntent();
            bool startedInHelpers;
            long createGeneration;
            string name;
            McpClientPolicyPreset policy;
            McpPolicyOptionViewModel requestedPolicy;
            using (EnterMcpProjection(() => IsMcpClientIntentCurrent(intent)))
            {
                startedInHelpers = IsSettingsSection && IsSettingsAgentsSection;
                InvalidateMcpConfigApproval();
                AssertMcpClientMutation();
                createGeneration = HideMcpManualEntryCore();
                AssertMcpClientMutation();
                name = McpNewClientName;
                requestedPolicy = SelectedMcpPolicy;
                policy = requestedPolicy.Preset;
            }
            CaptureMcpHelperSubmission(lease, name, requestedPolicy);
            var projection = new McpOwnedProjection(this, lease, intent);
            await RunMcpRegistryResultAsync(lease, projection,
                () => McpClientRegistryEffectWitness.ConfirmRegistrationAsync(
                    mcpClientRegistry, name, policy, CancellationToken.None), registration =>
            {
                using var scope = EnterMcpProjection(() => projection.IsCurrent);
                AssertMcpClientMutation();
                McpClientRegistrationResult admitted;
                try { admitted = McpClientPresentationAdmission.AdmitRegistration(registration); }
                catch (InvalidDataException)
                {
                    // A foreign policy callback cannot attest to UI ownership.
                    AssertMcpClientMutation();
                    throw;
                }
                AssertMcpClientMutation();
                if (mcpOwnedClients.Count >= McpClientPresentationAdmission.MaximumClients)
                    throw new McpClientPresentationHeldException();
                // A registry write can have completed while this UI snapshot
                // was stale. Do not display a duplicate identity or pass hash.
                foreach (var existing in mcpOwnedClients)
                {
                    AssertMcpClientMutation();
                    if (existing is null || existing.McpRegistryTokenHash is null ||
                        string.Equals(existing.Id, admitted.Client.Id, StringComparison.Ordinal) ||
                        string.Equals(existing.McpRegistryTokenHash, admitted.Client.TokenHash,
                            StringComparison.OrdinalIgnoreCase))
                        throw new McpClientPresentationHeldException();
                }
                AssertMcpClientMutation();
                var client = new McpClientViewModel(admitted.Client, admitted.TokenPreview, string.Empty);
                var retainIssuedPass = false;
                try
                {
                    mcpOwnedClients.InsertOwned(0, client, admitted.Client.TokenHash);
                    AssertMcpClientMutation();
                    var stillVisible = IsMcpManualShowCurrent(createGeneration) &&
                        (!startedInHelpers || (IsSettingsSection && IsSettingsAgentsSection));
                    if (stillVisible)
                    {
                        projection.Select(client);
                        client.SetOneTimeTokenOwned(this, admitted.Token);
                        AssertMcpClientMutation();
                        SetMcpOwnedToken(admitted.Token);
                        AssertMcpClientMutation();
                        var noticeTimeUtc = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                        McpTokenHandoffStatus = $"At {noticeTimeUtc} UTC, a pass was issued for helper {DescribeMcpPassNoticeOwner(client)}. The pass field reflects only the currently selected helper; the registry retains the issued pass's hash.";
                        AssertMcpClientMutation();
                        McpManualEntryStatus = "Access pass created. If still retained, select its helper and a supported host, then explicitly Show Manual Entry.";
                    }
                    else
                        McpManualEntryStatus = "Access was created while this screen changed; its newly issued pass was not retained. Revoke it and create fresh access.";
                    AssertMcpClientMutation();
                    NotifyMcpCompanionChanged();
                    AssertMcpClientMutation();
                    AddAudit("TAPAL", "MCP registry readback found active helper access", "Current stored access was observed after registration.");
                    AssertMcpClientMutation();
                    StatusText = stillVisible ? "Helper access observed active" : "Helper access observed active; pass no longer visible";
                    AssertMcpClientMutation();
                    retainIssuedPass = stillVisible && ReferenceEquals(selectedMcpClient, client);
                }
                finally
                {
                    if (!retainIssuedPass && client.IsBoundToMcpOwner(this))
                        ForgetMcpIssuedToken(client, admitted.Token);
                }
            }).ConfigureAwait(false);
        });
    }

    [RelayCommand]
    private void ClearMcpOneTimeToken()
        => RunMcpClientIntent(ClearMcpOneTimeTokenCore);

    private void ClearMcpOneTimeTokenCore()
    {
        var clearedClient = SelectedMcpClient;
        var retirement = QuietRetireMcpPassPresentation(
            clearedClient is null ? [] : [clearedClient]);
        NotifyMcpCredentialRetirement(retirement);
        AssertMcpClientMutation();
        InvalidateMcpConfigApproval();
        AssertMcpClientMutation();
        var clearResult = clearedClient is null
            ? "the clear action ran without a selected helper and cleared the current pass field"
            : $"the clear action for helper {DescribeMcpPassNoticeOwner(clearedClient)} removed any pass retained for that helper in this Tapal window";
        var noticeTimeUtc = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        McpTokenHandoffStatus = $"At {noticeTimeUtc} UTC, {clearResult}. The registry keeps token hashes; clipboard copies and other passes are unaffected. Check the pass field for the current selection.";
        AssertMcpClientMutation();
        AddAudit("TAPAL", "MCP one-time token cleared", clearedClient?.DisplayName ?? "No selected client");
    }

    private static string DescribeMcpPassNoticeOwner(McpClientViewModel client)
    {
        // A registry can supply bounded but non-printing names/IDs. Keep the
        // event identity readable and unambiguous when selection changes.
        static string Quote(string value)
        {
            var text = new StringBuilder(value.Length + 2).Append('"');
            foreach (var character in value)
            {
                var category = CharUnicodeInfo.GetUnicodeCategory(character);
                if (character is '"' or '\\')
                    text.Append('\\').Append(character);
                else if (category is UnicodeCategory.Control or UnicodeCategory.Format or
                         UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                    text.Append("\\u").Append(((int)character).ToString("X4", CultureInfo.InvariantCulture));
                else
                    text.Append(character);
            }
            return text.Append('"').ToString();
        }

        return $"{Quote(client.DisplayName)} (ID {Quote(client.Id)})";
    }

    [RelayCommand]
    private Task RevokeMcpClientAsync()
    {
        AssertMcpClientMutation();
        var client = SelectedMcpClient;
        if (client is null || !mcpOwnedClients.Contains(client)) return Task.CompletedTask;
        var lease = TryAdmitMcpClientOperation(McpClientOperation.Revoke, out var ownershipHeld);
        if (lease is null)
        {
            if (ownershipHeld) ReportMcpRegistryAdmissionHeld();
            return Task.CompletedTask; // Refused command handled, no registry acknowledgment.
        }
        return TrackMcpClientOperation(lease, async () =>
        {
            var intent = BeginMcpClientIntent();
            var retiredToken = client.OneTimeToken;
            using (EnterMcpProjection(() => IsMcpClientIntentCurrent(intent)))
            {
                var retirement = QuietRetireMcpPassPresentation([client]);
                NotifyMcpCredentialRetirement(retirement);
                AssertMcpClientMutation();
                InvalidateMcpConfigApproval();
                AssertMcpClientMutation();
            }
            var clientId = client.Id;
            var tokenHash = client.McpRegistryTokenHash;
            var projection = new McpOwnedProjection(this, lease, intent);
            await RunMcpRegistryResultAsync(lease, projection,
                () => McpClientRegistryEffectWitness.ConfirmRevocationAsync(
                    mcpClientRegistry, clientId, tokenHash, CancellationToken.None), effect =>
            {
                using var scope = EnterMcpProjection(() => projection.IsCurrent);
                AssertMcpClientMutation();
                if (!mcpOwnedClients.Contains(client)) throw new McpClientPresentationHeldException();
                try
                {
                    client.MarkRevokedOwned(this);
                    AssertMcpClientMutation();
                    client.SetOneTimeTokenOwned(this, string.Empty);
                    AssertMcpClientMutation();
                    if (ReferenceEquals(selectedMcpClient, client)) SetMcpOwnedToken(string.Empty);
                    AssertMcpClientMutation();
                    HideMcpManualEntryCore();
                    AssertMcpClientMutation();
                    NotifyMcpCompanionChanged();
                    AssertMcpClientMutation();
                    AddAudit("TAPAL", effect == McpRevocationObservation.AlreadyRevoked
                        ? "MCP registry readback found access already revoked"
                        : "MCP registry readback observed access change to revoked",
                        "Current stored access was observed revoked.");
                    AssertMcpClientMutation();
                    StatusText = effect == McpRevocationObservation.AlreadyRevoked
                        ? "Helper access was already revoked at readback"
                        : "Helper access changed to revoked at readback";
                    AssertMcpClientMutation();
                }
                finally { ForgetMcpIssuedToken(client, retiredToken); }
            }).ConfigureAwait(false);
        });
    }

    [RelayCommand]
    private Task StartMcpLoopbackAsync() => UpdateHelperAccessAsync(true);

    [RelayCommand]
    private Task StopMcpLoopbackAsync() => UpdateHelperAccessAsync(false);

    private async Task UpdateHelperAccessAsync(
        bool? allowed,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (allowed != false) RequireAppEffect(TapalAppEffect.Helpers);
        // Include notifications in serialization: synchronous reentrancy queues behind this owner.
        await helperAccessUiGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            helperAccessStatus = allowed.HasValue
                ? await helperAccessCoordinator.SetAllowedAsync(allowed.Value, cancellationToken)
                : await helperAccessCoordinator.InitializeAsync(cancellationToken);
            if (disposed)
            {
                return;
            }

            void ApplyPresentation()
            {
                McpStatus.State = helperAccessStatus.Failure != HelperAccessFailure.None
                    ? "Needs attention"
                    : helperAccessStatus.Permission == HelperAccessPermission.Allowed ? "Started" : "Ready";
                McpStatus.Transport = helperAccessStatus.Endpoint is null
                    ? "stdio + loopback HTTP" : $"stdio + {helperAccessStatus.Endpoint}";
                NotifyMcpCompanionChanged();
                StatusText = HelperServiceTitle;
                if (allowed.HasValue)
                {
                    AddAudit("TAPAL", helperAccessStatus.Failure == HelperAccessFailure.None
                        ? allowed.Value ? "MCP loopback started" : "MCP loopback stopped"
                        : "MCP loopback failed", helperAccessStatus.Permission.ToString());
                }
            }

            if (statusPresentationActor is null || statusPresentationActor.IsCurrentActor)
                ApplyPresentation();
            else
                _ = await PublishMailContentRefreshProjectionAsync(() =>
                {
                    ApplyPresentation();
                    return true;
                }, cancellationToken);
        }
        finally
        {
            helperAccessUiGate.Release();
        }
    }

    [RelayCommand]
    private Task ShowMcpManualEntryAsync() => RunMcpConfigUiActionAsync(ShowMcpManualEntryCoreAsync);

    private async Task ShowMcpManualEntryCoreAsync()
    {
        var intent = BeginMcpClientIntent();
        long showGeneration;
        McpClientViewModel client;
        McpConfigTargetViewModel target;
        string token;
        long revision;
        // The scope is synchronous. It is never retained across an await or
        // restored by a worker continuation over another actor turn's scope.
        using (EnterMcpProjection(() => IsMcpClientIntentCurrent(intent)))
        {
            showGeneration = HideMcpManualEntryCore();
            AssertMcpClientMutation();
            var selectedClient = SelectedMcpClient;
            var selectedTarget = SelectedMcpConfigTarget;
            token = selectedClient?.OneTimeToken ?? string.Empty;
            revision = mcpConfigApprovalRevision;
            if (!IsSettingsSection || !IsSettingsAgentsSection ||
                selectedClient is null || !McpClients.Contains(selectedClient) || selectedClient.IsRevoked ||
                string.IsNullOrWhiteSpace(token) ||
                !string.Equals(McpOneTimeToken, token, StringComparison.Ordinal) ||
                selectedTarget is null || selectedTarget.Target is McpConfigTarget.AntigravityDesktop or McpConfigTarget.AntigravityCli or
                    McpConfigTarget.OllamaDesktop or McpConfigTarget.OllamaCli)
            {
                McpManualEntryStatus = "Select a supported host and an active helper with its visible access pass. Antigravity and Ollama manual entry are held.";
                AssertMcpClientMutation();
                return;
            }
            client = selectedClient;
            target = selectedTarget;
        }

        bool active;
        Exception? validationFailure = null;
        try
        {
            active = await IsSelectedMcpAccessActiveAsync(client, token, revision).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
        {
            active = false;
            validationFailure = error;
        }

        // Binding to the UI thread does not prove a captured SynchronizationContext.
        // All subsequent reads, generation, writes and failure presentation run
        // in this observed actor turn, joined by the actual config action task.
        await PublishMcpClientResultAsync(() =>
        {
            AssertMcpClientActor();
            if (!IsMcpClientIntentCurrent(intent) || !IsMcpManualShowCurrent(showGeneration)) return;
            var publicationGeneration = showGeneration;
            using var scope = EnterMcpProjection(() => IsMcpClientIntentCurrent(intent) &&
                IsMcpManualShowCurrent(publicationGeneration));
            AssertMcpClientMutation();
            try
            {
                if (validationFailure is not null) throw validationFailure;
                if (!active || !IsMcpInstallContextCurrent(client, token, revision) ||
                    !ReferenceEquals(SelectedMcpConfigTarget, target) ||
                    !IsSettingsSection || !IsSettingsAgentsSection)
                {
                    McpManualEntryStatus = "The helper pass or selection changed, or the pass is no longer active. Create fresh access and try again.";
                    AssertMcpClientMutation();
                    return;
                }
                // Capability discovery carries no credential. Neither a
                // complete ABI nor this string enables a native read/copy route.
                var hasCompleteNativeAbi = MacNativeAccessibilityBridge.HasCompleteNativeManualEntryAbi;
                AssertMcpClientMutation();
                var entry = McpConfigPresentationAdmission.AdmitManualEntry(
                    mcpConfigGenerator.Generate(target.Target, token));
                AssertMcpClientMutation();
                TryPublishMcpManualEntry(ref publicationGeneration, client, token, revision, target, entry, hasCompleteNativeAbi);
            }
            catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
            {
                if (!IsMcpClientIntentCurrent(intent) || !IsMcpManualShowCurrent(publicationGeneration)) return;
                var retirement = QuietHideMcpManualEntry();
                publicationGeneration = retirement.ManualGeneration;
                NotifyMcpCredentialRetirement(retirement);
                AssertMcpClientMutation();
                McpManualEntryStatus = "Could not show the manual entry. Recheck the active pass and host, then try again.";
                AssertMcpClientMutation();
                AddAudit("TAPAL", "MCP manual entry held", error.GetType().Name);
                AssertMcpClientMutation();
            }
        }).ConfigureAwait(false);
    }

    private bool IsMcpManualShowCurrent(long generation)
    {
        lock (mcpManualEntrySync)
            return generation == mcpManualShowGeneration;
    }

    private bool TryPublishMcpManualEntry(
        ref long generation, McpClientViewModel client, string token, long revision,
        McpConfigTargetViewModel target, string entry, bool hasCompleteNativeAbi)
    {
        AssertMcpClientMutation();
        lock (mcpManualEntrySync)
        {
            if (generation != mcpManualShowGeneration ||
                !IsMcpInstallContextCurrent(client, token, revision) ||
                !ReferenceEquals(SelectedMcpConfigTarget, target) ||
                !IsSettingsSection || !IsSettingsAgentsSection)
                return false;

            var presentation = new McpManualEntryPresentation(generation, client, token, revision, target, entry);
            var retained = false;
            mcpManualEntryPresentation = presentation;
            try
            {
                SetMcpOwnedGeneratedConfig(entry);
                AssertMcpClientMutation();
                if (!ReferenceEquals(mcpManualEntryPresentation, presentation)) return false;
                McpManualEntryStatus = OperatingSystem.IsMacOS()
                    ? hasCompleteNativeAbi
                        ? "Manual entry shown in the visual selectable field. Native VoiceOver read/copy remains held in this build. Hide the entry afterward."
                        : "Manual entry shown in the visual selectable field. This accessibility package has no native VoiceOver read/copy route. Hide the entry afterward."
                    : "Manual entry shown. Copy it only when ready to merge it into the selected host config; hide it afterward.";
                AssertMcpClientMutation();
                retained = ReferenceEquals(mcpManualEntryPresentation, presentation);
                return retained;
            }
            finally
            {
                if (!retained && QuietRetireMcpManualPublication(presentation) is { } retiredGeneration)
                    generation = retiredGeneration;
            }
        }
    }

    [RelayCommand]
    private void HideMcpManualEntry()
    {
        RunMcpClientIntent(() => HideMcpManualEntryCore());
    }

    // Hide invalidates even when no entry is visible: a suspended Show must
    // never republish after an explicit Hide or a Helpers navigation change.
    private long HideMcpManualEntryCore()
    {
        var retirement = QuietHideMcpManualEntry();
        NotifyMcpCredentialRetirement(retirement);
        return retirement.ManualGeneration;
    }

    // The visible commands and native accessibility route both enter these
    // methods. A second user intent is held instead of queued behind an older
    // preview, installation, or rollback.
    private Task RunMcpConfigUiActionAsync(Func<Task> action, bool allowHeadless = false)
    {
        RequireAppEffect(TapalAppEffect.Helpers);
        AssertMcpClientActor();
        McpConfigActionLease? lease = null;
        bool releaseEligibility = false;
        try
        {
            lock (mcpClientOperationGate)
            {
                if (mcpClientAdmissionClosed || disposed || mcpConfigAction is not null ||
                    statusPresentationActor is { IsHeadless: true } && !allowHeadless)
                    return Task.CompletedTask;
                // Pure result metadata precedes the original semaphore acquisition.
                var candidate = new McpConfigActionLease();
                if (!mcpConfigUiActionGate.Wait(0)) return Task.CompletedTask;
                releaseEligibility = true;
                if (mcpConfigurationOutcomeRelay is { IsCompleted: false } ||
                    !mcpConfigurationAdmission.TryReserve(out var reservation))
                {
                    mcpConfigurationAdmissionHeld = true;
                }
                else
                {
                    candidate.Reservation = reservation;
                    candidate.ClearedRefusal = mcpConfigurationAdmissionHeld;
                    mcpConfigurationAdmissionHeld = false;
                    mcpConfigurationRefusalAnnounced = false;
                    mcpConfigAction = lease = candidate;
                    releaseEligibility = false;
                }
            }
        }
        catch (Exception original)
        {
            // Before publication no producer or wrapper can own the semaphore.
            try { if (releaseEligibility) mcpConfigUiActionGate.Release(); }
            catch (Exception cleanup)
            {
                lock (mcpClientOperationGate) mcpOwnershipSetupFailure ??= cleanup;
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(original).Throw();
            throw;
        }
        if (lease is null)
        {
            if (releaseEligibility) mcpConfigUiActionGate.Release();
            ReportMcpConfigurationAdmissionHeld();
            return Task.CompletedTask; // Visible no-start policy, not an accepted action.
        }
        try
        {
            var relay = RelayMcpConfigurationOutcomeAsync(lease);
            lock (mcpClientOperationGate)
            {
                lease.OutcomeRelay = relay;
                mcpConfigurationOutcomeRelay = relay;
            }
            var actual = RunAdmittedMcpConfigUiActionAsync(action, lease.ClearedRefusal);
            lock (mcpClientOperationGate) lease.ActualTask = actual;
            try { lease.Reservation!.Bind(actual); }
            catch (Exception setup) { lock (mcpClientOperationGate) mcpOwnershipSetupFailure ??= setup; }
            lease.RelayStart.TrySetResult(true);
        }
        catch (Exception setup)
        {
            // The wrapper may already own the semaphore/queued children. Keep
            // its reservation held; never release or bind fabricated completion.
            lock (mcpClientOperationGate)
            {
                mcpOwnershipSetupFailure ??= setup;
                mcpConfigurationAdmissionHeld = true;
            }
            if (lease.ActualTask is null)
            {
                lease.Result.TrySetException(setup);
                _ = lease.Result.Task.Exception;
            }
            ReportMcpConfigurationAdmissionHeld();
        }
        return lease.Result.Task;
    }

    private void ReportMcpConfigurationAdmissionHeld()
    {
        AssertMcpClientActor();
        lock (mcpClientOperationGate)
        {
            if (!mcpConfigurationAdmissionHeld || mcpConfigurationRefusalAnnounced ||
                mcpClientAdmissionClosed || disposed) return;
            mcpConfigurationRefusalAnnounced = true;
        }
        try { if (IsMcpClientOwnerAvailable) OnPropertyChanged(nameof(McpInstallStatus)); }
        catch (Exception reporting)
        {
            lock (mcpClientOperationGate) mcpOwnershipSetupFailure ??= reporting;
            AppStartupTrace.WriteException("Helper app setup refusal could not be presented", reporting);
        }
    }

    private async Task RelayMcpConfigurationOutcomeAsync(McpConfigActionLease lease)
    {
        await lease.RelayStart.Task.ConfigureAwait(false);
        var actual = lease.ActualTask!;
        OperationCanceledException? canceled = null;
        bool failed = false;
        try { await actual.ConfigureAwait(false); }
        catch (OperationCanceledException error) when (actual.IsCanceled) { canceled = error; }
        catch (Exception) { failed = true; }
        lock (mcpClientOperationGate)
            if (ReferenceEquals(mcpConfigAction, lease)) mcpConfigAction = null;
        if (canceled is not null) lease.Result.TrySetCanceled(canceled.CancellationToken);
        else if (failed) lease.Result.TrySetException(actual.Exception!.InnerExceptions);
        else lease.Result.TrySetResult(true);
    }

    private async Task RunAdmittedMcpConfigUiActionAsync(Func<Task> action, bool clearedRefusal)
    {
        try
        {
            if (clearedRefusal && IsMcpClientOwnerAvailable) OnPropertyChanged(nameof(McpInstallStatus));
            await action();
        }
        finally
        {
            mcpConfigUiActionGate.Release();
        }
    }

    private void InvalidateMcpConfigApproval(bool clearPreview = true)
    {
        AssertMcpClientMutation();
        AdvanceMcpClientState();
        mcpConfigApprovalRevision++;
        mcpConfigTicketRevision = 0;
        mcpConfigApprovalTicket = null;
        mcpConfigApprovalClient = null;
        if (!disposed)
        {
            foreach (var target in McpConnectionTargets.Where(target => target.IsAutomatic &&
                         target.Status.StartsWith("Preview ready:", StringComparison.Ordinal)).ToArray())
            {
                AssertMcpClientMutation();
                target.Status = "Preview required again for the current access pass.";
                AssertMcpClientMutation();
            }
        }
        if (clearPreview && !disposed)
        {
            McpConfigPreview = string.Empty;
            AssertMcpClientMutation();
            McpInstallStatus = "Automatic app configuration is held pending external-file custody and recovery; use manual setup for supported hosts.";
            NotifyMcpCompanionChanged();
        }
    }

    private void HoldMcpConfigApproval(string detail)
    {
        InvalidateMcpConfigApproval(clearPreview: false);
        if (disposed) return;
        McpInstallStatus = detail;
        McpConfigPreview = detail;
        StatusText = "Helper app configuration held";
        AddAudit("TAPAL", "MCP app config held", "Approval or active access unavailable");
    }

    private bool TryGetSelectedMcpInstallAccess(out McpClientViewModel? client, out string token)
    {
        client = SelectedMcpClient;
        token = client?.OneTimeToken ?? string.Empty;
        if (client is null || !McpClients.Contains(client) || client.IsRevoked ||
            string.IsNullOrWhiteSpace(token) ||
            !string.Equals(McpOneTimeToken, token, StringComparison.Ordinal))
        {
            HoldMcpConfigApproval("Select a nonrevoked helper app with its visible access pass. Create a new pass if it was cleared, then Preview Changes; no app files changed.");
            return false;
        }

        return true;
    }

    private bool IsMcpInstallContextCurrent(McpClientViewModel client, string token, long revision) =>
        !disposed && revision == mcpConfigApprovalRevision &&
        ReferenceEquals(SelectedMcpClient, client) && McpClients.Contains(client) &&
        !client.IsRevoked &&
        string.Equals(client.OneTimeToken, token, StringComparison.Ordinal) &&
        string.Equals(McpOneTimeToken, token, StringComparison.Ordinal);

    private async Task<bool> IsSelectedMcpAccessActiveAsync(
        McpClientViewModel client, string token, long revision)
    {
        AssertMcpClientMutation();
        if (!IsMcpInstallContextCurrent(client, token, revision)) return false;
        var clientId = client.Id;
        var registered = await mcpClientRegistry.RevalidateAsync(token, CancellationToken.None).ConfigureAwait(false);
        var current = false;
        var presented = await PublishMcpClientResultAsync(() =>
        {
            AssertMcpClientMutation();
            current = registered is { RevokedAt: null } &&
                string.Equals(registered.Id, clientId, StringComparison.Ordinal) &&
                IsMcpInstallContextCurrent(client, token, revision);
        }).ConfigureAwait(false);
        return presented && current;
    }

    [RelayCommand]
    private Task PreviewMcpConnectionsAsync() =>
        RunMcpConfigUiActionAsync(PreviewMcpConnectionsCoreAsync);

    private async Task PreviewMcpConnectionsCoreAsync()
    {
        InvalidateMcpConfigApproval();
        if (McpConnectionTargets.Count == 0)
        {
            HoldMcpConfigApproval("Desktop helper app configuration is unavailable on this device. No app files changed.");
            return;
        }

        if (!TryGetSelectedMcpInstallAccess(out var client, out var token) || client is null)
            return;
        var revision = mcpConfigApprovalRevision;
        try
        {
            if (!await IsSelectedMcpAccessActiveAsync(client, token, revision))
            {
                HoldMcpConfigApproval("The selected access pass is no longer active or changed during preview. Create a fresh pass and Preview Changes again; no app files changed.");
                return;
            }

            var approval = McpConfigPresentationAdmission.Admit(
                await mcpConfigInstaller.PreviewForApprovalAsync(token, CancellationToken.None));
            if (!await IsSelectedMcpAccessActiveAsync(client, token, revision))
            {
                HoldMcpConfigApproval("The selected access pass or helper selection changed during preview. Preview Changes again; no app files changed.");
                return;
            }

            foreach (var preview in approval.Previews)
                McpConnectionTargets.FirstOrDefault(target => target.Target == preview.Target)?.Apply(preview);

            McpConfigPreview = FormatMcpConfigPreview(approval.Previews);
            var ready = approval.Previews.Count(preview => preview.CanInstall);
            var bridges = approval.Previews.Count(preview => !preview.CanInstall && string.IsNullOrWhiteSpace(preview.Path));
            var unavailable = approval.Previews.Count(preview => !preview.CanInstall && !string.IsNullOrWhiteSpace(preview.Path));
            if (string.IsNullOrWhiteSpace(approval.ApprovalTicket))
            {
                McpInstallStatus = $"{ready} app target(s) ready; {bridges} bridge target(s); {unavailable} held target(s). {approval.Detail} Configure Apps is held. No app files changed.";
                StatusText = "Automatic helper app setup held";
                AddAudit("TAPAL", "MCP app config preview held", "Exact plan unavailable");
                return;
            }

            mcpConfigApprovalTicket = approval.ApprovalTicket;
            mcpConfigApprovalClient = client;
            mcpConfigTicketRevision = revision;
            McpInstallStatus = $"{ready} app target(s) ready; {bridges} bridge target(s). Preview shows affected paths and redacted Tapal entries; existing JSON may be reformatted. Configure Apps applies only the plan derived from this preview. No app files changed.";
            StatusText = "Helper app config preview ready for approval";
            NotifyMcpCompanionChanged();
            AddAudit("TAPAL", "MCP app configs previewed", "Exact plan ready for approval; no app files changed");
        }
        catch (OperationCanceledException)
        {
            HoldMcpConfigApproval("Helper app configuration preview was cancelled. Preview Changes again; no app files changed.");
            throw;
        }
        catch (Exception exception)
        {
            HoldMcpConfigApproval("Helper app configuration preview could not be confirmed. Review local access and target files, then Preview Changes again; no app files changed.");
            AddAudit("TAPAL", "MCP app config preview failed", exception.GetType().Name);
        }
    }

    [RelayCommand]
    private Task InstallMcpConnectionsAsync() =>
        RunMcpConfigUiActionAsync(InstallMcpConnectionsCoreAsync);

    private async Task InstallMcpConnectionsCoreAsync()
    {
        // Consume the UI approval before even revalidating the selected pass.
        // An exception or partial publication can never reuse this ticket.
        var ticket = mcpConfigApprovalTicket;
        var approvedClient = mcpConfigApprovalClient;
        var approvedRevision = mcpConfigTicketRevision;
        mcpConfigApprovalTicket = null;
        mcpConfigApprovalClient = null;
        mcpConfigTicketRevision = 0;
        NotifyMcpCompanionChanged();

        if (string.IsNullOrWhiteSpace(ticket) || approvedClient is null ||
            approvedRevision != mcpConfigApprovalRevision)
        {
            HoldMcpConfigApproval("Automatic app configuration is held until external-file custody and recovery are verified. Preview Changes cannot issue an approval ticket; use manual setup for supported hosts. No app files changed.");
            return;
        }
        if (!TryGetSelectedMcpInstallAccess(out var client, out var token) ||
            !ReferenceEquals(client, approvedClient) || client is null)
        {
            HoldMcpConfigApproval("The selected helper access changed since preview. Preview Changes again; no app files changed.");
            return;
        }

        var installStarted = false;
        try
        {
            if (!await IsSelectedMcpAccessActiveAsync(client, token, approvedRevision))
            {
                HoldMcpConfigApproval("The selected access pass was revoked or changed since preview. Create a fresh pass and Preview Changes again; no app files changed.");
                return;
            }

            McpInstallStatus = "Applying the reviewed helper app changes. Review the result before relying on the connection.";
            StatusText = "Configuring approved helper app changes";
            installStarted = true;
            var results = McpConfigPresentationAdmission.Admit(
                await mcpConfigInstaller.InstallApprovedAsync(token, ticket, CancellationToken.None));
            if (disposed) return;
            foreach (var result in results)
                McpConnectionTargets.FirstOrDefault(target => target.Target == result.Target)?.Apply(result);

            var automaticTargets = McpConnectionTargets.Where(target => target.IsAutomatic)
                .Select(target => target.Target).ToHashSet();
            var installedTargets = results.Where(result => result.IsInstalled)
                .Select(result => result.Target).ToHashSet();
            var failed = results.Where(result => automaticTargets.Contains(result.Target) && !result.IsInstalled).ToArray();
            var targetsConfirmed = automaticTargets.Count > 0 && automaticTargets.IsSubsetOf(installedTargets) &&
                failed.Length == 0;
            var installed = results.Count(result => result.IsInstalled);
            var bridges = results.Count(result => !result.IsInstalled && string.IsNullOrWhiteSpace(result.Path));
            var accessConfirmed = false;
            string? accessCheckFailure = null;
            try
            {
                accessConfirmed = await IsSelectedMcpAccessActiveAsync(client, token, approvedRevision);
            }
            catch (Exception exception)
            {
                // Installer results remain a receipt even when the registry cannot be rechecked.
                accessCheckFailure = exception.GetType().Name;
            }
            if (disposed) return;
            McpConfigPreview = FormatMcpConfigPreview(results);
            McpInstallStatus = targetsConfirmed
                ? accessConfirmed
                    ? $"{installed} helper app target config(s) confirmed against the reviewed plan. {bridges} bridge target(s) need manual setup."
                    : $"{installed} helper app target config(s) reported confirmed against the reviewed plan, but the selected access changed or could not be revalidated. Review target files and the installed pass before relying on this connection. {bridges} bridge target(s) need manual setup."
                : failed.Length > 0
                    ? $"{failed.Length} helper app connection(s) need review. {failed[0].Detail} Follow the target-specific recovery instructions before another attempt."
                    : "Helper app configuration could not be confirmed for every automatic target. Review the target files and access before another attempt.";
            if (!targetsConfirmed && !accessConfirmed)
                McpInstallStatus += " The selected access changed or could not be revalidated; review or revoke the installed pass before relying on it.";
            StatusText = targetsConfirmed && accessConfirmed
                ? "Helper app target configs confirmed"
                : "Helper app connection install needs review";
            if (accessCheckFailure is not null)
                AddAudit("TAPAL", "MCP post-install access revalidation failed", accessCheckFailure);
            AddAudit("TAPAL", targetsConfirmed && accessConfirmed
                ? "MCP approved app config plan applied"
                : "MCP approved app config install needs review", McpInstallStatus);
        }
        catch (OperationCanceledException)
        {
            HoldMcpConfigApproval(installStarted
                ? "Helper app configuration was interrupted and its outcome is unconfirmed. Review target files and access before any retry."
                : "Helper access could not be confirmed. Preview Changes again; no app files changed.");
            throw;
        }
        catch (Exception exception)
        {
            HoldMcpConfigApproval(installStarted
                ? "Helper app configuration outcome is unconfirmed. Review target files and access before any further attempt."
                : "Helper access could not be confirmed. Preview Changes again; no app files changed.");
            AddAudit("TAPAL", installStarted
                ? "MCP approved app config outcome unconfirmed"
                : "MCP selected helper access unavailable", exception.GetType().Name);
        }
    }

    [RelayCommand]
    private Task RollbackMcpConnectionsAsync() =>
        RunMcpConfigUiActionAsync(RollbackMcpConnectionsCoreAsync);

    private async Task RollbackMcpConnectionsCoreAsync()
    {
        InvalidateMcpConfigApproval();
        McpConfigRollbackResult result;
        try
        {
            result = McpConfigPresentationAdmission.Admit(
                await mcpConfigInstaller.RollbackLastInstallAsync(CancellationToken.None));
        }
        catch (McpConfigPresentationHeldException)
        {
            McpInstallStatus = "The helper app rollback result could not be confirmed. Review target files before another attempt.";
            McpConfigPreview = McpInstallStatus;
            StatusText = "Helper app connection rollback needs review";
            AddAudit("TAPAL", "MCP app config rollback outcome unconfirmed", "Result could not be presented");
            return;
        }
        McpInstallStatus = result.Detail;
        McpConfigPreview = result.Succeeded
            ? FormatMcpRollbackPreview(result)
            : result.Detail;
        StatusText = result.Succeeded
            ? "Helper app connection rollback completed"
            : result.Detail.StartsWith("No applied MCP config install", StringComparison.Ordinal)
                ? "No helper app config install to roll back"
                : "Helper app connection rollback needs review";

        if (result.Paths.Count > 0)
        {
            var restoredPaths = result.Paths.ToHashSet(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var target in McpConnectionTargets.Where(target => target.IsAutomatic))
            {
                var configPath = Path.GetFullPath(target.InstallPath);
                var pluginPath = target.Target == McpConfigTarget.AntigravityCli
                    ? Path.Combine(Path.GetDirectoryName(configPath)!, "plugin.json")
                    : null;
                if (restoredPaths.Contains(configPath) ||
                    pluginPath is not null && restoredPaths.Contains(pluginPath))
                    target.MarkRollback();
            }
        }

        AddAudit("TAPAL", "MCP app config rollback", result.Succeeded ? "Helper configuration restored" : "Helper configuration not restored");
    }

    private static string FormatMcpConfigPreview(IReadOnlyList<McpConfigDryRunResult> previews)
    {
        var builder = new StringBuilder();
        foreach (var preview in previews)
        {
            AppendMcpConfigPreview(
                builder,
                preview.DisplayName,
                preview.CanInstall,
                preview.Detail,
                preview.Path,
                preview.Operations);
        }

        return builder.ToString().TrimEnd();
    }

    private static string FormatMcpConfigPreview(IReadOnlyList<McpConfigInstallResult> results)
    {
        var builder = new StringBuilder();
        foreach (var result in results)
        {
            AppendMcpConfigPreview(
                builder,
                result.DisplayName,
                result.IsInstalled,
                result.Detail,
                result.Path,
                result.Operations ?? []);
        }

        return builder.ToString().TrimEnd();
    }

    private static void AppendMcpConfigPreview(
        StringBuilder builder,
        string displayName,
        bool canApply,
        string detail,
        string? path,
        IReadOnlyList<McpConfigFileOperation> operations)
    {
        builder.AppendLine(displayName);
        builder.AppendLine(canApply
            ? $"Target: {path}"
            : $"Status: {detail}");

        foreach (var operation in operations)
        {
            builder.AppendLine($"- {(operation.ExistedBefore ? "Update" : "Create")}: {operation.Path}");
            builder.AppendLine(operation.SanitizedPreview.TrimEnd());
        }

        builder.AppendLine();
    }

    private static string FormatMcpRollbackPreview(McpConfigRollbackResult result)
    {
        var builder = new StringBuilder();
        builder.AppendLine(result.Detail);
        foreach (var path in result.Paths)
        {
            builder.AppendLine($"- Restored or removed: {path}");
        }

        return builder.ToString().TrimEnd();
    }

}
