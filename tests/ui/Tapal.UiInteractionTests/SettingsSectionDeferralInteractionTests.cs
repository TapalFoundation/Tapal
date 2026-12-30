using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Innvt.Framework.Avalonia.Controls;
using Tapal.App.Views;

namespace Tapal.UiInteractionTests;

public sealed partial class MessageUndoInteractionTests
{
    private static readonly (string Label, string Key, string Marker)[] DeferredSettingsSections =
    [
        ("Accounts", "accounts", "Email address"),
        ("General", "general", "System appearance"),
        ("Viewing", "viewing", "Viewing task guide"),
        ("Mail", "mail", "Mail task guide"),
        ("Writing", "composing", "Writing task guide"),
        ("Rules", "rules", "Rules task guide"),
        ("Safety", "safety", "Safety task guide"),
        ("Notifications", "notifications", "Notifications task guide"),
        ("Cleanup", "cleanup", "Cleanup task guide"),
        ("Privacy", "privacy", "Privacy task guide"),
        ("Helpers", "agents", "Helpers task guide"),
        ("Support", "diagnostics", "Support task guide"),
        ("About Tapal", "about", "About Tapal status guide")
    ];

    [AvaloniaTheory]
    [InlineData(420)]
    [InlineData(1440)]
    public async Task Settings_deferral_builds_only_visited_forms_and_keeps_visited_controls(int width)
    {
        await using var fixture = await Fixture.CreateAsync(true, width);
        fixture.ViewModel.OpenSettingsCompanionCommand.Execute(null);
        await SettleSettingsAsync(fixture);
        var workspace = SettingsWorkspace(fixture);
        Assert.Equal("accounts", fixture.ViewModel.SelectedSettingsSection);
        var visited = new Dictionary<string, Control>();

        // These are existing real form controls, not new wrapper names or visibility checks.
        // The eager baseline fails here because every unvisited form is already constructed.
        foreach (var section in DeferredSettingsSections.Skip(1))
            Assert.DoesNotContain(SettingsControls(workspace), control => AutomationProperties.GetName(control) == section.Marker);

        foreach (var section in DeferredSettingsSections)
        {
            await ActivateSettingsSectionAsync(fixture, section.Label);
            Assert.Equal(section.Key, fixture.ViewModel.SelectedSettingsSection);
            var marker = SettingsMarker(workspace, section.Marker);
            Assert.True(marker.IsEffectivelyVisible);
            Assert.Same(fixture.ViewModel, marker.DataContext);
            visited.Add(section.Key, marker);
            foreach (var other in DeferredSettingsSections)
            {
                if (visited.TryGetValue(other.Key, out var cached))
                {
                    Assert.Same(cached, SettingsMarker(workspace, other.Marker));
                    Assert.Equal(other.Key == section.Key, cached.IsEffectivelyVisible);
                }
                else
                    Assert.DoesNotContain(SettingsControls(workspace), control => AutomationProperties.GetName(control) == other.Marker);
            }
        }

        foreach (var section in DeferredSettingsSections.Reverse())
        {
            await ActivateSettingsSectionAsync(fixture, section.Label);
            Assert.Equal(section.Key, fixture.ViewModel.SelectedSettingsSection);
            Assert.Same(visited[section.Key], SettingsMarker(workspace, section.Marker));
            Assert.True(visited[section.Key].IsEffectivelyVisible);
        }
    }

    [AvaloniaFact]
    public async Task Settings_deferral_preserves_unsaved_writing_state_but_releases_controls_on_Mail()
    {
        await using var fixture = await Fixture.CreateAsync(true, 420);
        fixture.ViewModel.OpenSettingsCompanionCommand.Execute(null);
        await SettleSettingsAsync(fixture);
        await ActivateSettingsSectionAsync(fixture, "Writing");
        var workspace = SettingsWorkspace(fixture);
        var subject = Assert.IsType<TextBox>(SettingsMarker(workspace, "Vacation reply subject"));
        var body = Assert.IsType<TextBox>(SettingsMarker(workspace, "Vacation reply body"));
        subject.BringIntoView();
        await SettleSettingsAsync(fixture);
        Assert.True(subject.Focus());
        subject.SelectAll();
        fixture.Window.KeyTextInput("Unsaved subject survives section switch");
        body.BringIntoView();
        await SettleSettingsAsync(fixture);
        Assert.True(body.Focus());
        body.SelectAll();
        fixture.Window.KeyTextInput("Unsaved vacation body");
        body.SelectionStart = 2;
        body.SelectionEnd = 7;
        // Both eager and deferred forms clear the selection when focus leaves TextBox.
        // Capture the actual post-focus state before hiding the section.
        var general = Assert.Single(fixture.View.GetVisualDescendants().OfType<Button>(), control =>
            control.Classes.Contains("SettingsNavButton") && Equals(control.Content, "General"));
        general.BringIntoView();
        await SettleSettingsAsync(fixture);
        Assert.True(general.Focus());
        await SettleSettingsAsync(fixture);
        var selection = (body.SelectionStart, body.SelectionEnd);
        var caret = body.CaretIndex;
        await ActivateSettingsSectionAsync(fixture, "General");
        await ActivateSettingsSectionAsync(fixture, "Writing");
        Assert.Same(subject, SettingsMarker(workspace, "Vacation reply subject"));
        Assert.Same(body, SettingsMarker(workspace, "Vacation reply body"));
        Assert.Equal("Unsaved subject survives section switch", subject.Text);
        Assert.Equal("Unsaved vacation body", body.Text);
        Assert.Equal(selection, (body.SelectionStart, body.SelectionEnd));
        Assert.Equal(caret, body.CaretIndex);
        Assert.Equal(subject.Text, fixture.ViewModel.VacationReplySubject);
        Assert.Equal(body.Text, fixture.ViewModel.VacationReplyBody);

        var expectedSubject = subject.Text;
        var expectedBody = body.Text;
        var outerHost = workspace.GetVisualAncestors().OfType<DeferredContentControl>().First();
        var back = Assert.Single(fixture.View.GetVisualDescendants().OfType<Button>(),
            button => Equals(button.Content, "Back to Mail") && button.IsEffectivelyVisible);
        fixture.Click(back);
        await SettleSettingsAsync(fixture);
        Assert.False(fixture.ViewModel.IsSettingsSection);
        Assert.Null(outerHost.Content);
        Assert.Null(outerHost.ContentTemplate);
        Assert.Null(TopLevel.GetTopLevel(workspace));
        Assert.DoesNotContain(fixture.View.GetVisualDescendants(), control => control is Control { Name: "SettingsWorkspace" });

        fixture.ViewModel.OpenSettingsCompanionCommand.Execute(null);
        await SettleSettingsAsync(fixture);
        await ActivateSettingsSectionAsync(fixture, "Writing");
        var nextWorkspace = SettingsWorkspace(fixture);
        var nextSubject = Assert.IsType<TextBox>(SettingsMarker(nextWorkspace, "Vacation reply subject"));
        var nextBody = Assert.IsType<TextBox>(SettingsMarker(nextWorkspace, "Vacation reply body"));
        Assert.NotSame(workspace, nextWorkspace);
        Assert.NotSame(subject, nextSubject);
        Assert.NotSame(body, nextBody);
        Assert.Equal(expectedSubject, nextSubject.Text);
        Assert.Equal(expectedBody, nextBody.Text);
    }

    [AvaloniaFact]
    public async Task Settings_deferral_preserves_account_item_template_command_binding()
    {
        await using var fixture = await Fixture.CreateAsync(false, 1440);
        fixture.ViewModel.OpenSettingsCompanionCommand.Execute(null);
        await SettleSettingsAsync(fixture);
        var expected = Assert.Single(fixture.ViewModel.Accounts, account => account.Id == "work");
        var unified = Assert.Single(fixture.ViewModel.Accounts, account => account.IsUnified);
        Button? firstButton = null;
        foreach (var pass in new[] { 0, 1 })
        {
            if (pass == 1)
            {
                await ActivateSettingsSectionAsync(fixture, "General");
                await ActivateSettingsSectionAsync(fixture, "Accounts");
            }
            fixture.ViewModel.SelectedAccount = unified;
            await SettleSettingsAsync(fixture);
            var select = Assert.IsType<Button>(SettingsMarker(SettingsWorkspace(fixture),
                "Select Interaction Mail account for reconnect"));
            if (pass == 0) firstButton = select;
            else Assert.Same(firstButton, select);
            Assert.NotNull(select.Command);
            Assert.True(select.Command.CanExecute(select.CommandParameter));
            Assert.Same(expected, select.CommandParameter);
            await PressSettingsButtonAsync(fixture, select);
            Assert.Same(expected, fixture.ViewModel.SelectedAccount);
            Assert.Equal("Selected account: Interaction Mail", fixture.ViewModel.StatusText);
        }
    }

    private static Grid SettingsWorkspace(Fixture fixture) => Assert.Single(
        fixture.View.GetVisualDescendants().OfType<Grid>(), control => control.Name == "SettingsWorkspace");

    // Include logical and visual descendants: an invisible form is still constructed.
    private static IEnumerable<Control> SettingsControls(Control workspace) => workspace.GetVisualDescendants()
        .OfType<Control>().Concat(workspace.GetLogicalDescendants().OfType<Control>()).Distinct();

    private static Control SettingsMarker(Control workspace, string name) => Assert.Single(
        SettingsControls(workspace), control => AutomationProperties.GetName(control) == name);

    private static async Task ActivateSettingsSectionAsync(Fixture fixture, string label)
    {
        var button = Assert.Single(fixture.View.GetVisualDescendants().OfType<Button>(), control =>
            control.Classes.Contains("SettingsNavButton") && Equals(control.Content, label));
        await PressSettingsButtonAsync(fixture, button);
        await fixture.ViewModel.WaitForNativeAccessibilityActionAsync(CancellationToken.None);
        await SettleSettingsAsync(fixture);
    }

    private static async Task PressSettingsButtonAsync(Fixture fixture, Button button)
    {
        button.BringIntoView();
        await SettleSettingsAsync(fixture);
        Assert.True(button.IsEffectivelyVisible);
        Assert.True(button.IsEffectivelyEnabled);
        var clicks = 0;
        void OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs args) => clicks++;
        button.Click += OnClick;
        try
        {
            Assert.True(button.Focus());
            fixture.Window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            fixture.Window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            await SettleSettingsAsync(fixture);
            Assert.Equal(1, clicks);
        }
        finally { button.Click -= OnClick; }
    }

    private static async Task SettleSettingsAsync(Fixture fixture)
    {
        fixture.Layout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
        await Task.Delay(30);
        fixture.Layout();
    }
}
