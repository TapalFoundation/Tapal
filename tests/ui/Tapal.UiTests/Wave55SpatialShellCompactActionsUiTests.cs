// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.UiTests;

public sealed class Wave55SpatialShellCompactActionsUiTests
{
    [Fact]
    public void MainWindow_axaml_wires_SpatialShell_AskAva_and_Settings_commands_for_compact_portrait_triggers()
    {
        var xamlPath = Path.Combine(RepositoryRoot(), "src", "Tapal.UI", "Views", "MainWindow.axaml");
        var xaml = File.ReadAllText(xamlPath);

        Assert.Contains("<innvt:InnvtSpatialShell Name=\"SpatialShell\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AskAvaLabel=\"Ask Ava\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AskAvaBadge=\"50/50\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AskAvaCommand=\"{Binding OpenAiCompanionCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsAskAvaActive=\"{Binding IsAiInspector, Mode=OneWay}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("SettingsLabel=\"Settings\"", xaml, StringComparison.Ordinal);
        Assert.Contains("SettingsCommand=\"{Binding OpenSettingsCompanionCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsSettingsActive=\"{Binding IsSettingsSection, Mode=OneWay}\"", xaml, StringComparison.Ordinal);
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Tapal.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Tapal.slnx from test base directory.");
    }
}
