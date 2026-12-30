using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls.Platform;
using Tapal.App.Views;

namespace Tapal.UiTests;

public sealed class ComposerKeyboardLayoutTests
{
    [Theory]
    [InlineData(0, 0, 393, 852, 0, 552, 393, 300, 300)]
    // Safe-area and status-bar space already removed from the composer host.
    [InlineData(0, 100, 393, 700, 0, 552, 393, 300, 248)]
    // Android/native host already resized above the keyboard: no second inset.
    [InlineData(0, 100, 393, 452, 0, 552, 393, 300, 0)]
    // Floating, narrower and off-screen keyboards don't reserve a full-width strip.
    [InlineData(0, 100, 393, 700, 100, 600, 250, 252, 0)]
    [InlineData(0, 100, 393, 700, 0, 400, 393, 200, 0)]
    [InlineData(0, 100, 393, 700, 0, 900, 393, 300, 0)]
    // A keyboard above a short composer clamps to the available area.
    [InlineData(0, 700, 393, 100, 0, 552, 393, 300, 100)]
    public void Docked_keyboard_reserves_only_the_actual_remaining_overlap(
        double x, double y, double width, double height,
        double keyboardX, double keyboardY, double keyboardWidth, double keyboardHeight, double expected)
    {
        var viewport = new Rect(x, y, width, height);
        var keyboard = new Rect(keyboardX, keyboardY, keyboardWidth, keyboardHeight);
        Assert.Equal(expected, KeyboardAwareComposerHost.CalculateBottomInset(
            viewport, new Size(393, 852), InputPaneState.Open, keyboard));
        Assert.Equal(0, KeyboardAwareComposerHost.CalculateBottomInset(
            viewport, new Size(393, 852), InputPaneState.Closed, keyboard));
    }

    [Fact]
    public void Rotation_recomputes_overlap_and_minimized_viewports_remain_empty()
    {
        Assert.Equal(210, KeyboardAwareComposerHost.CalculateBottomInset(
            new Rect(0, 0, 852, 393), new Size(852, 393), InputPaneState.Open, new Rect(0, 183, 852, 210)));
        Assert.Equal(0, KeyboardAwareComposerHost.CalculateBottomInset(
            default, default, InputPaneState.Open, new Rect(0, 552, 393, 300)));
    }

    [Fact]
    public void Tablet_explicit_height_is_capped_above_docked_keyboard_including_styled_margin()
    {
        var inset = KeyboardAwareComposerHost.CalculateBottomInset(
            new Rect(0, 100, 1024, 620), new Size(1024, 768), InputPaneState.Open, new Rect(0, 418, 1024, 350));
        Assert.Equal(302, inset);
        Assert.Equal(300, KeyboardAwareComposerHost.CalculateComposerHeight(620, inset, 18));
        Assert.Equal(650, KeyboardAwareComposerHost.CalculateComposerHeight(900, 0, 18));
        Assert.Equal(0, KeyboardAwareComposerHost.CalculateComposerHeight(10, 0, 18));
    }

    [Fact]
    public void Safety_review_and_secondary_actions_scroll_with_fields_while_primary_actions_remain_accessible()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
        {
            directory = directory.Parent;
        }

        var root = directory?.FullName ?? throw new DirectoryNotFoundException("Tapal repository root was not found.");
        var xaml = XDocument.Load(Path.Combine(root, "src/Tapal.UI/Views/MainWindow.axaml"));
        var composer = Assert.Single(xaml.Descendants(), e => (string?)e.Attribute("Classes") == "FloatingComposer");
        var host = Assert.Single(composer.Ancestors(), e => e.Name.LocalName == "KeyboardAwareComposerHost");
        Assert.Contains("AvailableComposerHeight", (string?)composer.Attribute("MaxHeight"));
        var scroller = Assert.Single(host.Descendants(), e => (string?)e.Attribute("Name") == "ComposerFieldsScroller");
        var grid = scroller.Parent!;
        Assert.Equal("Auto,*,Auto", (string?)grid.Attribute("RowDefinitions"));
        Assert.Equal("1", (string?)scroller.Attribute("Grid.Row"));

        var keepEditing = Assert.Single(scroller.Descendants(),
            e => (string?)e.Attribute("AutomationProperties.Name") == "Keep editing composer");
        var reviewFocus = Assert.Single(keepEditing.Attributes(), a => a.Name.LocalName == "MainWindow.FocusWhenTrue");
        Assert.Equal("{Binding IsComposerSendReviewOpen}", reviewFocus.Value);
        Assert.Equal("{Binding CancelComposerSendReviewCommand}", (string?)keepEditing.Attribute("Command"));
        var confirmSend = Assert.Single(scroller.Descendants(),
            e => (string?)e.Attribute("AutomationProperties.Name") == "Confirm reviewed composer send");
        Assert.DoesNotContain(confirmSend.Attributes(), a => a.Name.LocalName == "MainWindow.FocusWhenTrue");

        foreach (var name in new[] { "Composer readiness summary", "Composer send safety review", "Composer To",
                     "Composer Subject", "Composer Body", "Send later", "Schedule draft reminder",
                     "Restore inline recovered draft", "Confirm reviewed composer send" })
        {
            Assert.Contains(scroller.Descendants(), e => (string?)e.Attribute("AutomationProperties.Name") == name);
        }

        Assert.Contains(scroller.Descendants(),
            e => (string?)e.Attribute("ContentTemplate") == "{StaticResource ComposerTemplatePicker}");
        var templatePicker = Assert.Single(xaml.Descendants(),
            e => e.Name.LocalName == "DataTemplate" &&
                 e.Attributes().Any(a => a.Name.LocalName == "Key" && a.Value == "ComposerTemplatePicker"));
        Assert.Contains(templatePicker.Descendants(),
            e => (string?)e.Attribute("AutomationProperties.Name") == "Composer template");

        foreach (var name in new[] { "Close composer", "Save composer draft", "Send composer message", "Undo latest scheduled send" })
        {
            var action = Assert.Single(host.Descendants(), e => (string?)e.Attribute("AutomationProperties.Name") == name);
            Assert.DoesNotContain(scroller, action.Ancestors());
            Assert.NotNull(action.Attribute("Command"));
        }
    }
}
