using System.Runtime.ExceptionServices;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.Bootstrap;

/// <summary>Explicit desktop argument data. The default path is unchanged.</summary>
public sealed record RuleProfileStartupRequest(bool CreateNew, string? ExistingProfileId)
{
    public static RuleProfileStartupRequest? Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        bool create = false; string? existing = null;
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index] == "--create-new-profile")
            { if (create || existing is not null) throw Invalid(); create = true; }
            else if (args[index] == "--profile")
            {
                if (create || existing is not null || ++index >= args.Length) throw Invalid();
                existing = args[index];
                if (existing.Length != 64 || existing.AsSpan().IndexOfAnyExcept("0123456789abcdef") >= 0) throw Invalid();
            }
            else if (args[index].StartsWith("--create-new-profile", StringComparison.Ordinal) ||
                args[index].StartsWith("--profile", StringComparison.Ordinal)) throw Invalid();
        }
        return create || existing is not null ? new(create, existing) : null;
    }
    private static ArgumentException Invalid() => new("Use either --create-new-profile or --profile with the exact profile ID.");
}

/// <summary>
/// Production desktop pre-composition route. No TAPAL_HOME, development root,
/// existing fixed DB, missing-input recovery or restore selects fresh creation.
/// The caller awaits this actual task before starting services; cancellation
/// can refuse before admission but cannot detach actual SQL/native/file work.
/// Mobile accessible profile creation and supported restore remain separate.
/// </summary>
public static class RuleProfileStartup
{
    public static async Task<RuleDesktopProfileSelection> PrepareAsync(RuleProfileStartupRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request); cancellationToken.ThrowIfCancellationRequested();
        if (!(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()))
            throw new PlatformNotSupportedException("Explicit profile startup requires the supported desktop native route.");
        if (Environment.GetEnvironmentVariable("TAPAL_HOME") is not null)
            throw new InvalidOperationException("Explicit production profile selection cannot use TAPAL_HOME.");
        DesktopPlatformServices? platform = null; RuleDesktopProfileSelection? selected = null; Exception? first = null;
        try
        {
            platform = new();
            selected = request.CreateNew && request.ExistingProfileId is null
                ? await RuleDesktopProfileCatalog.CreateEnrolledDistinctAsync(platform.Paths.DataDirectory,
                    platform.SecretStore, cancellationToken).ConfigureAwait(false)
                : !request.CreateNew && request.ExistingProfileId is not null
                    ? await RuleDesktopProfileCatalog.SelectExistingAsync(platform.Paths.DataDirectory,
                        request.ExistingProfileId, cancellationToken).ConfigureAwait(false)
                    : throw new ArgumentException("The explicit profile request is invalid.");
            // Actual existing-only native/file observation after creator
            // retirement. This check supplies routing facts, no effect authority.
            await RuleDesktopProfileRoutingObservation.RequireExistingAsync(selected.PrivateRulesRoot,
                selected.Binding, selected.AuthorityGeneration, CancellationToken.None).ConfigureAwait(false);
            selected.RequireExistingRouting();
        }
        catch (Exception error) { first = error; }
        finally { if (platform is not null) try { platform.Dispose(); } catch (Exception error) { first ??= error; } }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return selected!;
    }
}
