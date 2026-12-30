// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Innvt.Framework.AI.Ava;

namespace Tapal.Ai;

public sealed record AvaProviderCapabilityDescriptor(
    string ProviderName,
    AvaProviderCapabilities Capabilities,
    AvaProviderDescriptorKind DescriptorKind,
    AvaCapabilitiesBindingKind BindingKind,
    string? Fingerprint,
    string? SnapshotJson = null,
    string? ProviderKind = null,
    string? FixtureSha256 = null,
    string? RuntimeProfileRef = null,
    string? AdapterId = null,
    string? AdapterRevision = null,
    string? ModelId = null,
    string? ModelRevision = null,
    AvaDeclaredLimits? DeclaredLimits = null,
    AvaDeclaredLimitUnits? DeclaredLimitUnits = null)
{
    public bool HasVerifiedDescriptor =>
        DescriptorKind is AvaProviderDescriptorKind.Legacy or AvaProviderDescriptorKind.Native &&
        !string.IsNullOrWhiteSpace(Fingerprint);
}

public sealed record AvaCapabilitiesSnapshot(
    IReadOnlyList<AvaProtocolVersionPair> SupportedVersions,
    AvaProtocolVersionPair? DefaultVersion,
    bool SupportsV03,
    string? NegotiatedNativeSchema,
    IReadOnlyDictionary<string, AvaCapabilitiesProtocolProfile> Profiles,
    IReadOnlyDictionary<string, AvaProviderDescriptorSnapshotV1?> ProviderDescriptors,
    IReadOnlyDictionary<string, AvaProviderCapabilityDescriptor> Providers,
    IReadOnlyList<string> Tools,
    string? TaskDelegateScope,
    bool DesktopAutomation,
    bool ProcessExecution,
    string? Autonomy);

public sealed record AvaCapabilitiesDiscoveryResult(
    bool Succeeded,
    AvaCapabilitiesSnapshot? Snapshot,
    string? ErrorMessage,
    AvaStatus OpenStatus,
    AvaStatus ShutdownStatus,
    AvaStatus CloseStatus,
    bool IsOwnershipUnresolved,
    IReadOnlyList<ulong> UnresolvedBufferIds);

/// <summary>
/// Read-only Ava <c>capabilities_list</c> discovery for <c>0.3</c> (<c>EVA-048</c>/<c>EVA-049</c>)
/// provider descriptors and negotiated capabilities metadata. Discovery never enables
/// <see cref="AvaTextTransformConnector"/> or alters <c>Q2</c> fail-closed defaults.
/// </summary>
public static class AvaCapabilitiesDiscovery
{
    private static readonly IReadOnlyDictionary<string, AvaCapabilitiesProtocolProfile> EmptyProfiles =
        new ReadOnlyDictionary<string, AvaCapabilitiesProtocolProfile>(
            new Dictionary<string, AvaCapabilitiesProtocolProfile>(StringComparer.Ordinal));

    private static readonly IReadOnlyDictionary<string, AvaProviderDescriptorSnapshotV1?> EmptyDescriptors =
        new ReadOnlyDictionary<string, AvaProviderDescriptorSnapshotV1?>(
            new Dictionary<string, AvaProviderDescriptorSnapshotV1?>(StringComparer.Ordinal));

    public static AvaCapabilitiesDiscoveryResult QueryCapabilities(
        IAvaNativeApi nativeApi,
        string statePath,
        bool strict = false,
        uint pollTimeoutMs = 250,
        int maxPolls = 64)
    {
        ArgumentNullException.ThrowIfNull(nativeApi);
        if (pollTimeoutMs == 0 || pollTimeoutMs > AvaAbiConstants.MaxPollTimeoutMs)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pollTimeoutMs),
                $"pollTimeoutMs must be within 1..{AvaAbiConstants.MaxPollTimeoutMs}.");
        }

        if (maxPolls <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxPolls), "maxPolls must be positive.");

        var open = AvaRuntimeClient.Open(nativeApi, statePath);
        if (open.Status != AvaStatus.Ok || open.Client is null)
        {
            return new AvaCapabilitiesDiscoveryResult(
                Succeeded: false,
                Snapshot: null,
                ErrorMessage: open.ErrorMessage ?? $"runtime_open returned {open.Status}.",
                OpenStatus: open.Status,
                ShutdownStatus: AvaStatus.InvalidHandle,
                CloseStatus: AvaStatus.InvalidHandle,
                IsOwnershipUnresolved: false,
                UnresolvedBufferIds: Array.Empty<ulong>());
        }

        var client = open.Client;
        AvaCapabilitiesSnapshot? candidate = null;
        string? errorMessage = null;
        AvaStatus shutdownStatus;
        AvaStatus closeStatus;

        try
        {
            var requestId = $"tapal-caps-{Guid.NewGuid():N}";
            var requestJson = AvaProtocolV1.BuildCapabilitiesListRequest(requestId);
            var unary = AvaRuntimeSmokeRunner.ExecuteUnaryProtocolCommand(
                client,
                "capabilities_list",
                requestId,
                requestJson,
                pollTimeoutMs,
                maxPolls);

            if (!unary.Succeeded || unary.ResponseEnvelope is null)
            {
                errorMessage = unary.ErrorReason ?? "capabilities_list unary command failed.";
            }
            else if (!AvaCapabilitiesProtocolParser.TryParseCapabilitiesListResult(
                         unary.ResponseEnvelope.ResultJson,
                         out var parsed,
                         out var parseError))
            {
                errorMessage = parseError ?? "Failed to parse capabilities_list result.";
            }
            else
            {
                var mapped = FromCapabilitiesListResult(parsed);
                if (!TryValidateSnapshot(mapped, out var validationError, strict))
                    errorMessage = validationError ?? "Ava 0.3 capabilities validation failed.";
                else
                    candidate = mapped;
            }
        }
        finally
        {
            shutdownStatus = client.Shutdown();
            closeStatus = client.Close();
        }

        var unresolved = client.IsOwnershipUnresolved;
        if (errorMessage is null)
        {
            if (shutdownStatus != AvaStatus.Ok)
                errorMessage = $"runtime_shutdown returned {shutdownStatus}.";
            else if (closeStatus != AvaStatus.Ok)
                errorMessage = $"runtime_close returned {closeStatus}.";
            else if (unresolved)
                errorMessage = "One or more Ava native event buffers failed buffer_release cleanly.";
        }

        var succeeded = errorMessage is null && candidate is not null;
        return new AvaCapabilitiesDiscoveryResult(
            Succeeded: succeeded,
            Snapshot: succeeded ? candidate : null,
            ErrorMessage: errorMessage,
            OpenStatus: open.Status,
            ShutdownStatus: shutdownStatus,
            CloseStatus: closeStatus,
            IsOwnershipUnresolved: unresolved,
            UnresolvedBufferIds: client.UnresolvedBufferIds);
    }

    public static AvaCapabilitiesSnapshot FromCapabilitiesListResult(AvaCapabilitiesListResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        var negotiation = result.EvaCapabilitiesProtocol;
        var profiles = negotiation?.Profiles ?? EmptyProfiles;
        var descriptors = result.ProviderDescriptors ?? EmptyDescriptors;
        var providers = new Dictionary<string, AvaProviderCapabilityDescriptor>(
            result.Providers.Count,
            StringComparer.Ordinal);

        foreach (var (providerName, capabilities) in result.Providers)
        {
            descriptors.TryGetValue(providerName, out var descriptorSnapshot);
            profiles.TryGetValue(providerName, out var profile);

            providers.Add(
                providerName,
                new AvaProviderCapabilityDescriptor(
                    ProviderName: providerName,
                    Capabilities: capabilities,
                    DescriptorKind: profile?.DescriptorKind ?? descriptorSnapshot?.Kind ?? AvaProviderDescriptorKind.Unknown,
                    BindingKind: profile?.BindingKind ?? AvaCapabilitiesBindingKind.Unknown,
                    Fingerprint: profile?.Fingerprint ?? descriptorSnapshot?.Fingerprint,
                    SnapshotJson: descriptorSnapshot?.SnapshotJson,
                    ProviderKind: profile?.ProviderKind,
                    FixtureSha256: profile?.FixtureSha256,
                    RuntimeProfileRef: profile?.RuntimeProfileRef,
                    AdapterId: profile?.AdapterId,
                    AdapterRevision: profile?.AdapterRevision,
                    ModelId: profile?.ModelId,
                    ModelRevision: profile?.ModelRevision,
                    DeclaredLimits: profile?.DeclaredLimits,
                    DeclaredLimitUnits: profile?.DeclaredLimitUnits));
        }

        return new AvaCapabilitiesSnapshot(
            SupportedVersions: negotiation?.SupportedVersions ?? Array.Empty<AvaProtocolVersionPair>(),
            DefaultVersion: negotiation?.DefaultVersion,
            SupportsV03: negotiation?.SupportsV03 ?? false,
            NegotiatedNativeSchema: negotiation?.NegotiatedNativeSchema,
            Profiles: profiles,
            ProviderDescriptors: descriptors,
            Providers: new ReadOnlyDictionary<string, AvaProviderCapabilityDescriptor>(providers),
            Tools: result.Tools,
            TaskDelegateScope: result.TaskDelegateScope,
            DesktopAutomation: result.DesktopAutomation,
            ProcessExecution: result.ProcessExecution,
            Autonomy: result.Autonomy);
    }

    public static bool TryValidateSnapshot(
        AvaCapabilitiesSnapshot? snapshot,
        out string? errorMessage,
        bool strict = true)
    {
        if (snapshot is null)
        {
            errorMessage = "Capabilities snapshot must not be null.";
            return false;
        }

        if (!snapshot.SupportsV03)
        {
            errorMessage = "Ava capabilities protocol 0.3 is not supported by this runtime.";
            return false;
        }

        if (!string.Equals(
                snapshot.NegotiatedNativeSchema,
                AvaCapabilitiesProtocolConstants.NegotiatedNativeSchemaId,
                StringComparison.Ordinal))
        {
            errorMessage =
                $"Ava capabilities negotiated native schema mismatch: expected '{AvaCapabilitiesProtocolConstants.NegotiatedNativeSchemaId}', found '{snapshot.NegotiatedNativeSchema ?? "<null>"}'.";
            return false;
        }

        if (snapshot.Providers.Count == 0)
        {
            errorMessage = "Ava capabilities snapshot did not advertise any providers.";
            return false;
        }

        foreach (var (providerName, providerDescriptor) in snapshot.Providers)
        {
            if (!snapshot.Profiles.TryGetValue(providerName, out var profile))
            {
                errorMessage = $"Ava 0.3 profile metadata is missing for provider '{providerName}'.";
                return false;
            }

            if (profile.Capabilities != providerDescriptor.Capabilities)
            {
                errorMessage = $"Ava 0.3 profile capabilities contradict provider '{providerName}'.";
                return false;
            }

            if (!snapshot.ProviderDescriptors.TryGetValue(providerName, out var rawDescriptor))
            {
                errorMessage = $"Ava 0.3 provider_descriptors entry is missing for provider '{providerName}'.";
                return false;
            }

            if (rawDescriptor is null)
            {
                if (strict)
                {
                    errorMessage = $"Provider '{providerName}' has an unknown or unverified descriptor.";
                    return false;
                }

                if (profile.DescriptorKind != AvaProviderDescriptorKind.Unknown ||
                    profile.BindingKind != AvaCapabilitiesBindingKind.Unknown ||
                    profile.Fingerprint is not null ||
                    providerDescriptor.DescriptorKind != AvaProviderDescriptorKind.Unknown ||
                    providerDescriptor.BindingKind != AvaCapabilitiesBindingKind.Unknown ||
                    providerDescriptor.Fingerprint is not null)
                {
                    errorMessage = $"Provider '{providerName}' has a null descriptor with conflicting metadata.";
                    return false;
                }

                continue;
            }

            if (rawDescriptor.Kind is not (AvaProviderDescriptorKind.Legacy or AvaProviderDescriptorKind.Native) ||
                string.IsNullOrWhiteSpace(rawDescriptor.Fingerprint))
            {
                errorMessage = $"Provider '{providerName}' descriptor is unverified or missing a fingerprint.";
                return false;
            }

            if (profile.DescriptorKind != rawDescriptor.Kind ||
                !string.Equals(profile.Fingerprint, rawDescriptor.Fingerprint, StringComparison.Ordinal) ||
                providerDescriptor.DescriptorKind != rawDescriptor.Kind ||
                !string.Equals(providerDescriptor.Fingerprint, rawDescriptor.Fingerprint, StringComparison.Ordinal))
            {
                errorMessage = $"Provider '{providerName}' descriptor metadata does not match its 0.3 profile.";
                return false;
            }
        }

        errorMessage = null;
        return true;
    }

    public static bool TryValidateProvider(
        AvaCapabilitiesSnapshot? snapshot,
        string providerName,
        [NotNullWhen(true)] out AvaProviderCapabilityDescriptor? providerDescriptor,
        out string? errorMessage)
    {
        providerDescriptor = null;
        if (!TryValidateSnapshot(snapshot, out errorMessage, strict: false))
            return false;

        if (string.IsNullOrWhiteSpace(providerName))
        {
            errorMessage = "Provider name must not be empty.";
            return false;
        }

        if (!snapshot!.Providers.TryGetValue(providerName, out var found) ||
            !snapshot.ProviderDescriptors.TryGetValue(providerName, out var raw) ||
            raw is null ||
            !found.HasVerifiedDescriptor)
        {
            errorMessage = $"Provider '{providerName}' is missing or has an unverified descriptor.";
            return false;
        }

        providerDescriptor = found;
        errorMessage = null;
        return true;
    }

    public static string SerializeToJson(AvaCapabilitiesSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return JsonSerializer.Serialize(snapshot, AvaCapabilitiesJsonContext.Default.AvaCapabilitiesSnapshot);
    }
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AvaCapabilitiesSnapshot))]
[JsonSerializable(typeof(AvaProviderCapabilityDescriptor))]
internal sealed partial class AvaCapabilitiesJsonContext : JsonSerializerContext;
