// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Services;

public enum ExternalLinkBrowserChoice
{
    SystemDefault = 0,
    SafariOrPlatformPrimary = 1,
    ChromeOrChromium = 2,
    Firefox = 3
}

public enum ExternalLinkPostActionNavigation
{
    StayInMessage = 0,
    ReturnToList = 1,
    ArchiveAndReturn = 2
}

public sealed record ExternalLinkPreferenceDocument(
    int SchemaVersion,
    ExternalLinkBrowserChoice BrowserChoice,
    ExternalLinkPostActionNavigation PostActionNavigation);

public sealed record ExternalLinkBrowserDispatchPlan(
    ExternalLinkBrowserChoice RequestedChoice,
    ExternalLinkBrowserChoice EffectiveChoice,
    bool FellBackToSystemDefault,
    string Disclosure);

/// <summary>
/// Device-local external-link browser choice and post-action navigation preference (`L3554`).
/// Stored only in local owner-restricted device config (`external-link-preferences.json`),
/// never synced across devices, and fails closed on damaged files.
/// </summary>
public sealed class ExternalLinkPreferenceService
{
    public const int CurrentSchemaVersion = 1;
    private const int MaximumTextCharacters = 8 * 1024;
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            Converters =
            {
                new JsonStringEnumConverter<ExternalLinkBrowserChoice>(),
                new JsonStringEnumConverter<ExternalLinkPostActionNavigation>()
            }
        };
    private static readonly PreferenceStateFileReader.RequiredField[] RequiredFields =
    [
        new("browserChoice", JsonValueKind.String, 1),
        new("postActionNavigation", JsonValueKind.String, 1)
    ];

    public static PreferenceContract<ExternalLinkPreferenceDocument> Contract { get; } =
        new(
            "external-links",
            Defaults(),
            PreferenceScope.Device,
            PreferenceCommitMode.ExplicitApply,
            PreferencePersistenceKind.OwnerOnlyLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Reset |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit,
            "External link preferences reset");

    private readonly SemaphoreSlim mutationGate = new(1, 1);
    private readonly string path;
    private readonly Func<ExternalLinkBrowserChoice, bool> isBrowserChoiceSupported;

    public ExternalLinkPreferenceService(IPlatformServices platformServices)
        : this(platformServices, DefaultBrowserSupportCheck)
    {
    }

    internal ExternalLinkPreferenceService(
        IPlatformServices platformServices,
        Func<ExternalLinkBrowserChoice, bool> isBrowserChoiceSupported)
    {
        ArgumentNullException.ThrowIfNull(platformServices);
        ArgumentNullException.ThrowIfNull(isBrowserChoiceSupported);
        path = Path.Combine(
            platformServices.Paths.ConfigDirectory,
            "external-link-preferences.json");
        this.isBrowserChoiceSupported = isBrowserChoiceSupported;
    }

    public static ExternalLinkPreferenceDocument Defaults() =>
        new(
            CurrentSchemaVersion,
            ExternalLinkBrowserChoice.SystemDefault,
            ExternalLinkPostActionNavigation.StayInMessage);

    public ExternalLinkBrowserDispatchPlan ResolveDispatchPlan(ExternalLinkPreferenceDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.BrowserChoice == ExternalLinkBrowserChoice.SystemDefault)
        {
            return new ExternalLinkBrowserDispatchPlan(
                ExternalLinkBrowserChoice.SystemDefault,
                ExternalLinkBrowserChoice.SystemDefault,
                FellBackToSystemDefault: false,
                "Operating-system default browser will be requested.");
        }

        if (isBrowserChoiceSupported(document.BrowserChoice))
        {
            return new ExternalLinkBrowserDispatchPlan(
                document.BrowserChoice,
                document.BrowserChoice,
                FellBackToSystemDefault: false,
                $"Operating-system handoff requested with {FormatBrowserChoice(document.BrowserChoice)} preference; the operating system decides which handler opens the link.");
        }

        return new ExternalLinkBrowserDispatchPlan(
            document.BrowserChoice,
            ExternalLinkBrowserChoice.SystemDefault,
            FellBackToSystemDefault: true,
            $"{FormatBrowserChoice(document.BrowserChoice)} is not available via direct launcher on this platform; falling back to the operating-system default browser.");
    }

    public static string FormatBrowserChoice(ExternalLinkBrowserChoice choice) => choice switch
    {
        ExternalLinkBrowserChoice.SystemDefault => "Operating-system default",
        ExternalLinkBrowserChoice.SafariOrPlatformPrimary => "Platform primary browser",
        ExternalLinkBrowserChoice.ChromeOrChromium => "Chrome / Chromium",
        ExternalLinkBrowserChoice.Firefox => "Firefox",
        _ => "Operating-system default"
    };

    public static string FormatPostActionNavigation(ExternalLinkPostActionNavigation navigation) => navigation switch
    {
        ExternalLinkPostActionNavigation.StayInMessage => "Stay in reviewed message",
        ExternalLinkPostActionNavigation.ReturnToList => "Return to message list after open",
        ExternalLinkPostActionNavigation.ArchiveAndReturn => "Archive message and return to list after open",
        _ => "Stay in reviewed message"
    };

    public async Task<(ExternalLinkPreferenceDocument Document, bool Held)> LoadWithStatusAsync(
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(path, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                var text = await PreferenceStateFileReader.ReadExistingTextAsync(path, cancellationToken)
                    .ConfigureAwait(false);
                if (text is null)
                    return (Defaults(), false);
                return (DeserializeValidated(text), false);
            }
            catch (Exception exception) when (exception is InvalidDataException or JsonException)
            {
                return (Defaults(), true);
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<ExternalLinkPreferenceDocument> ApplyAsync(
        ExternalLinkPreferenceDocument candidate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var normalized = Normalize(candidate);
        await mutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(path, cancellationToken)
                .ConfigureAwait(false);
            // Hold damaged existing preferences rather than silently overwriting them on ordinary apply.
            var existing = await PreferenceStateFileReader.ReadExistingTextAsync(path, cancellationToken)
                .ConfigureAwait(false);
            if (existing is not null)
            {
                _ = DeserializeValidated(existing);
            }

            var serialized = AppJsonSerializer.Serialize(normalized, JsonOptions) + Environment.NewLine;
            await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(path, serialized, cancellationToken)
                .ConfigureAwait(false);
            return normalized;
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<ExternalLinkPreferenceDocument> ResetAsync(CancellationToken cancellationToken)
    {
        var defaults = Defaults();
        await mutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(path, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                var existing = await PreferenceStateFileReader.ReadExistingTextAsync(path, cancellationToken)
                    .ConfigureAwait(false);
                if (existing is not null)
                {
                    _ = DeserializeValidated(existing);
                }
            }
            catch (Exception exception) when (exception is InvalidDataException or JsonException)
            {
                await OwnerOnlyFileWriter.BackupDamagedFileBeforeResetAsync(path, cancellationToken)
                    .ConfigureAwait(false);
            }

            var serialized = AppJsonSerializer.Serialize(defaults, JsonOptions) + Environment.NewLine;
            await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(path, serialized, cancellationToken)
                .ConfigureAwait(false);
            return defaults;
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private static ExternalLinkPreferenceDocument Normalize(ExternalLinkPreferenceDocument candidate)
    {
        var browser = Enum.IsDefined(candidate.BrowserChoice)
            ? candidate.BrowserChoice
            : ExternalLinkBrowserChoice.SystemDefault;
        var postAction = Enum.IsDefined(candidate.PostActionNavigation)
            ? candidate.PostActionNavigation
            : ExternalLinkPostActionNavigation.StayInMessage;
        return new ExternalLinkPreferenceDocument(CurrentSchemaVersion, browser, postAction);
    }

    private static ExternalLinkPreferenceDocument DeserializeValidated(string text)
    {
        if (text.Length > MaximumTextCharacters)
            throw new InvalidDataException("External link preferences exceed maximum document size.");
        PreferenceStateFileReader.ValidateDocument(text, CurrentSchemaVersion, RequiredFields);
        var parsed = AppJsonSerializer.Deserialize<ExternalLinkPreferenceDocument>(text, JsonOptions)
            ?? throw new JsonException("External link preferences are empty.");
        if (!Enum.IsDefined(parsed.BrowserChoice) || !Enum.IsDefined(parsed.PostActionNavigation))
            throw new InvalidDataException("External link preference values are invalid.");
        return parsed with { SchemaVersion = CurrentSchemaVersion };
    }

    private static bool DefaultBrowserSupportCheck(ExternalLinkBrowserChoice choice) =>
        choice == ExternalLinkBrowserChoice.SystemDefault;
}
