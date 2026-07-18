using System.Windows.Input;
using Avalonia.Threading;
using Tapal.App.Diagnostics;
using Tapal.App.ViewModels;

namespace Tapal.App.Services;

public static class SmokeWorkspaceSequenceRunner
{
    public const string EnvironmentVariableName = "TAPAL_SMOKE_WORKSPACE_SEQUENCE";
    public const int MaxStepCount = 64;

    private static readonly HashSet<string> SupportedRoutes =
    [
        "mail",
        "clean",
        "providers",
        "audit",
        "settings",
        "calendar",
        "contacts",
        "tasks",
        "files",
        "assistant",
        "composer",
        "commands",
        "shortcuts"
    ];

    public static IReadOnlyList<string> Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        var routes = value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(route => route.ToLowerInvariant())
            .ToArray();
        if (routes.Length > MaxStepCount)
        {
            throw new InvalidOperationException(
                $"Smoke workspace sequence supports at most {MaxStepCount} steps.");
        }

        var unsupported = routes.FirstOrDefault(route => !SupportedRoutes.Contains(route));
        if (unsupported is not null)
        {
            throw new InvalidOperationException(
                $"Unsupported smoke workspace route '{unsupported}'. " +
                $"Supported routes: {string.Join(", ", SupportedRoutes.Order())}.");
        }

        return routes;
    }

    public static async Task ApplyIfRequestedAsync(MainWindowViewModel viewModel)
    {
        var routes = Parse(Environment.GetEnvironmentVariable(EnvironmentVariableName));
        if (routes.Count == 0)
        {
            return;
        }

        if (!string.Equals(
                Environment.GetEnvironmentVariable(SmokeMailboxSeeder.EnvironmentVariableName),
                "1",
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"{EnvironmentVariableName} requires {SmokeMailboxSeeder.EnvironmentVariableName}=1.");
        }

        for (var index = 0; index < routes.Count; index++)
        {
            var route = routes[index];
            CloseTransientSurfaces(viewModel);
            ApplyRoute(viewModel, route);
            await viewModel.WaitForCompanionLoadAsync();
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
            await Task.Delay(TimeSpan.FromMilliseconds(125));
            AppResourceDiagnostics.WriteSnapshot(
                $"smoke-workspace-{index + 1:D2}-{route}-after-full-gc",
                forceFullCollection: true);
            AppStartupTrace.Write(
                $"Smoke workspace sequence: step={index + 1}; route={route}; completed.");
        }

        AppStartupTrace.Write($"Smoke workspace sequence: completed; steps={routes.Count}.");
    }

    private static void ApplyRoute(MainWindowViewModel viewModel, string route)
    {
        switch (route)
        {
            case "mail":
                Execute(viewModel.OpenMailWorkspaceCommand);
                break;
            case "clean":
                Execute(viewModel.OpenCleaningWorkspaceCommand);
                break;
            case "providers":
                Execute(viewModel.OpenProvidersWorkspaceCommand);
                break;
            case "audit":
                Execute(viewModel.OpenAuditWorkspaceCommand);
                break;
            case "settings":
                Execute(viewModel.OpenSettingsWorkspaceCommand);
                break;
            case "calendar":
                Execute(viewModel.OpenMailWorkspaceCommand);
                Execute(viewModel.OpenCalendarCompanionCommand);
                break;
            case "contacts":
                Execute(viewModel.OpenMailWorkspaceCommand);
                Execute(viewModel.OpenContactsCompanionCommand);
                break;
            case "tasks":
                Execute(viewModel.OpenMailWorkspaceCommand);
                Execute(viewModel.OpenTasksCompanionCommand);
                break;
            case "files":
                Execute(viewModel.OpenMailWorkspaceCommand);
                Execute(viewModel.OpenFilesCompanionCommand);
                break;
            case "assistant":
                Execute(viewModel.OpenMailWorkspaceCommand);
                Execute(viewModel.OpenAiCompanionCommand);
                break;
            case "composer":
                Execute(viewModel.OpenMailWorkspaceCommand);
                Execute(viewModel.ComposeNewCommand);
                break;
            case "commands":
                Execute(viewModel.OpenMailWorkspaceCommand);
                Execute(viewModel.OpenCommandPaletteCommand);
                break;
            case "shortcuts":
                Execute(viewModel.OpenMailWorkspaceCommand);
                Execute(viewModel.ToggleShortcutOverlayCommand);
                break;
            default:
                throw new InvalidOperationException($"Unsupported smoke workspace route '{route}'.");
        }
    }

    private static void CloseTransientSurfaces(MainWindowViewModel viewModel)
    {
        Execute(viewModel.CloseOverlaysCommand);
        Execute(viewModel.CloseCompanionCommand);
        if (viewModel.IsComposerOpen)
        {
            Execute(viewModel.CloseComposerCommand);
        }
    }

    private static void Execute(ICommand command)
    {
        if (!command.CanExecute(null))
        {
            throw new InvalidOperationException("Smoke workspace command was not executable.");
        }

        command.Execute(null);
    }
}
