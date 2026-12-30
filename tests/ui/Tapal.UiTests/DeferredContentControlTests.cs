using Avalonia.Controls;
using Avalonia.Controls.Templates;
using System.Xml.Linq;
using Innvt.Framework.Avalonia.Controls;

namespace Tapal.UiTests;

public sealed class DeferredContentControlTests
{
    [Fact]
    public void Deferred_content_activates_once_and_preserves_cached_content()
    {
        var firstContext = new object();
        var secondContext = new object();
        var template = new FuncDataTemplate<object>((_, _) => new Border());
        var control = new DeferredContentControl
        {
            DeferredTemplate = template,
            DataContext = firstContext
        };

        Assert.Null(control.Content);
        Assert.Null(control.ContentTemplate);

        control.IsActive = true;

        Assert.Same(firstContext, control.Content);
        Assert.Same(template, control.ContentTemplate);

        control.IsActive = false;

        Assert.Same(firstContext, control.Content);
        Assert.Same(template, control.ContentTemplate);

        control.DataContext = secondContext;

        Assert.Same(secondContext, control.Content);
        Assert.Same(template, control.ContentTemplate);
    }

    [Fact]
    public void Main_window_defers_the_daily_shell_until_onboarding_finishes()
    {
        var root = RepositoryRoot();
        var xaml = File.ReadAllText(Path.Combine(root, "src", "Tapal.UI", "Views", "MainWindow.axaml"));

        Assert.Contains(
            "<innvt:DeferredContentControl IsActive=\"{Binding IsMailWorkspaceVisible}\"",
            xaml,
            StringComparison.Ordinal);
        Assert.Contains(
            "<DataTemplate x:DataType=\"vm:MainWindowViewModel\">",
            xaml,
            StringComparison.Ordinal);
        Assert.Contains("Classes=\"MailWindow LiquidGlassShell\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void Deferred_content_waits_for_a_data_context_after_activation_is_requested()
    {
        var context = new object();
        var template = new FuncDataTemplate<object>((_, _) => new Border());
        var control = new DeferredContentControl
        {
            DeferredTemplate = template,
            IsActive = true
        };

        Assert.Null(control.Content);
        Assert.Null(control.ContentTemplate);

        control.DataContext = context;

        Assert.Same(context, control.Content);
        Assert.Same(template, control.ContentTemplate);
    }

    [Fact]
    public void Deferred_content_can_release_and_recreate_inactive_visual_content()
    {
        var context = new object();
        var template = new FuncDataTemplate<object>((_, _) => new Border());
        var control = new DeferredContentControl
        {
            DeferredTemplate = template,
            DataContext = context,
            ReleaseWhenInactive = true,
            IsActive = true
        };

        Assert.Same(context, control.Content);
        Assert.Same(template, control.ContentTemplate);

        control.IsActive = false;

        Assert.Null(control.Content);
        Assert.Null(control.ContentTemplate);

        control.IsActive = true;

        Assert.Same(context, control.Content);
        Assert.Same(template, control.ContentTemplate);
    }

    [Fact]
    public void Deferred_content_can_detach_and_reattach_the_same_built_control()
    {
        var buildCount = 0;
        var context = new object();
        var template = new FuncDataTemplate<object>((_, _) =>
        {
            buildCount++;
            return new Border();
        });
        var control = new DeferredContentControl
        {
            DeferredTemplate = template,
            DataContext = context,
            DetachWhenInactive = true,
            IsActive = true
        };

        var builtContent = Assert.IsType<Border>(control.Content);
        Assert.Equal(1, buildCount);
        Assert.Null(control.ContentTemplate);

        control.IsActive = false;
        Assert.Null(control.Content);

        control.IsActive = true;

        Assert.Same(builtContent, control.Content);
        Assert.Equal(1, buildCount);
    }

    [Fact]
    public void Main_window_defers_inactive_mail_workspaces_and_overlays()
    {
        var root = RepositoryRoot();
        var document = XDocument.Load(Path.Combine(root, "src", "Tapal.UI", "Views", "MainWindow.axaml"));
        var activationBindings = document
            .Descendants()
            .Where(element => element.Name.LocalName == nameof(DeferredContentControl))
            .Select(element => element.Attributes().SingleOrDefault(attribute => attribute.Name.LocalName == "IsActive")?.Value)
            .Where(value => value is not null)
            .ToHashSet(StringComparer.Ordinal);

        var expectedBindings = new[]
        {
            "{Binding IsMailWorkspaceVisible}",
            "{Binding IsExecutiveHomeVisible}",
            "{Binding IsInboxMailLayoutVisible}",
            "{Binding IsCompanionInspectorOpen}",
            "{Binding IsCalendarWorkspaceVisible}",
            "{Binding IsJournalWorkspaceVisible}",
            "{Binding IsTasksWorkspaceVisible}",
            "{Binding IsPeerChatWorkspaceVisible}",
            "{Binding IsContactsInspector}",
            "{Binding IsTasksCompanionVisible}",
            "{Binding IsFilesInspector}",
            "{Binding IsAiInspector}",
            "{Binding IsLocalTaskEditorSurfaceActive}",
            "{Binding IsCleanSection}",
            "{Binding IsProvidersSection}",
            "{Binding IsAuditSection}",
            "{Binding IsSettingsSection}",
            "{Binding IsComposerRecoveryBannerVisible}",
            "{Binding IsComposerOpen}",
            "{Binding DestructiveConfirmation.IsOpen}",
            "{Binding IsCommandPaletteOpen}",
            "{Binding IsShortcutOverlayOpen}"
        };

        Assert.All(expectedBindings, binding => Assert.Contains(binding, activationBindings));

        var releasableHosts = document
            .Descendants()
            .Where(element => element.Name.LocalName == nameof(DeferredContentControl))
            .Where(element => element.Attributes().Any(attribute =>
                attribute.Name.LocalName == nameof(DeferredContentControl.ReleaseWhenInactive) &&
                string.Equals(attribute.Value, "True", StringComparison.Ordinal)))
            .ToArray();
        Assert.Equal(expectedBindings.Length - 2, releasableHosts.Length);
        Assert.DoesNotContain(releasableHosts, host => host.Attributes().Any(attribute =>
            attribute.Name.LocalName == "IsActive" &&
            string.Equals(attribute.Value, "{Binding IsCompanionInspectorOpen}", StringComparison.Ordinal)));

        var releasableCompanionBindings = document
            .Descendants()
            .Where(element => element.Name.LocalName == nameof(DeferredContentControl))
            .Where(element => element.Attributes().Any(attribute =>
                attribute.Name.LocalName == "IsActive" &&
                (string.Equals(attribute.Value, "{Binding IsCalendarWorkspaceVisible}", StringComparison.Ordinal) ||
                 string.Equals(attribute.Value, "{Binding IsContactsInspector}", StringComparison.Ordinal) ||
                 string.Equals(attribute.Value, "{Binding IsTasksCompanionVisible}", StringComparison.Ordinal) ||
                 string.Equals(attribute.Value, "{Binding IsFilesInspector}", StringComparison.Ordinal) ||
                 string.Equals(attribute.Value, "{Binding IsAiInspector}", StringComparison.Ordinal))))
            .Where(element => element.Attributes().Any(attribute =>
                attribute.Name.LocalName == nameof(DeferredContentControl.ReleaseWhenInactive) &&
                string.Equals(attribute.Value, "True", StringComparison.Ordinal)))
            .Select(element => element.Attributes().Single(attribute => attribute.Name.LocalName == "IsActive").Value)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Equal(5, releasableCompanionBindings.Count);
        Assert.Contains("{Binding IsCalendarWorkspaceVisible}", releasableCompanionBindings);
        Assert.Contains("{Binding IsContactsInspector}", releasableCompanionBindings);
        Assert.Contains("{Binding IsTasksCompanionVisible}", releasableCompanionBindings);
        Assert.Contains("{Binding IsFilesInspector}", releasableCompanionBindings);
        Assert.Contains("{Binding IsAiInspector}", releasableCompanionBindings);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate Tapal.slnx.");
    }
}
