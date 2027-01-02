// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal Foundation contributors.
using Avalonia;
using Avalonia.Automation;
using Innvt.Framework.Avalonia.Presentation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Innvt.Framework.Abstractions.Onboarding;
using Innvt.Framework.Avalonia.Controls;
using Innvt.Framework.Avalonia.Controls.Onboarding;
using Innvt.Framework.Core.Lifetime;
using System.ComponentModel;
using System.Windows.Input;
using Tapal.App.Diagnostics;
using Tapal.App.Localization;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Domain;

namespace Tapal.App.Views;

public partial class MainWindow : UserControl
{
    internal sealed record NativeLanguageChoiceCapture(
        WeakReference<RadioButton>? Control, bool Visible, bool Enabled, bool Selected, Rect Bounds);
    internal sealed record NativeInterfaceLanguageCapture(
        long AttachmentGeneration, long LayoutRevision, IntPtr WindowHandle, Size ClientSize,
        bool SearchVisible, bool GeneralVisible, NativeLanguageChoiceCapture System, NativeLanguageChoiceCapture English,
        IReadOnlyList<NativeRightRailActionCapture> Rail)
    {
        internal bool HasSamePresentation(NativeInterfaceLanguageCapture other) =>
            (this with { Rail = other.Rail }) == other && Rail.SequenceEqual(other.Rail);
        internal bool HasSameGeometry(NativeInterfaceLanguageCapture other) =>
            (this with { LayoutRevision = 0, Rail = other.Rail }) == (other with { LayoutRevision = 0 }) &&
            Rail.SequenceEqual(other.Rail);
    }
    internal sealed record NativeRightRailActionCapture(string Id, WeakReference<Button>? Control,
        ICommand? Command, string Name, string Help, bool Visible, bool Enabled, Rect Bounds);
    private static readonly string[] NativeRightRailControlNames =
    [
        "ContextRailMailAction", "ContextRailCleanupAction", "ContextRailCalendarAction", "ContextRailJournalAction",
        "ContextRailContactsAction", "ContextRailTasksAction", "ContextRailFilesAction",
        "ContextRailAssistantAction", "ContextRailMailSetupAction", "ContextRailHelpersAction",
        "ContextRailActivityAction", "ContextRailSettingsAction", "ContextRailCommandsAction",
        "ContextRailShortcutsAction"
    ];
    private readonly Button?[] nativeRightRailControls = new Button?[NativeRightRailControlNames.Length];
    private readonly WeakReference<Button>?[] nativeRightRailReferences = new WeakReference<Button>?[NativeRightRailControlNames.Length];
    private readonly Rect?[] nativeRightRailViewports = new Rect?[NativeRightRailControlNames.Length];
    private Rect? mailPrimaryViewport;

    private MainWindowViewModel? mcpHelperDraftInputOwner;
    private object? mcpHelperDraftInputBinding;
    private long mcpHelperDraftInputAttachment;
    private AttachmentEnvelope? mcpHelperDraftInputEnvelope;
    private InnvtBackupDestinationSettingsView? attachedBackupDestinationSettingsView;
    private InnvtBackupTargetConflictResolution? lastBackupConflictResolutionChoice;

    private void RetireMcpHelperDraftInputBinding(AttachmentEnvelope? expectedEnvelope = null)
    {
        if (expectedEnvelope is not null &&
            (!ReferenceEquals(expectedEnvelope, mcpHelperDraftInputEnvelope) ||
             expectedEnvelope.Generation != mcpHelperDraftInputAttachment)) return;
        var owner = mcpHelperDraftInputOwner;
        var binding = mcpHelperDraftInputBinding;
        mcpHelperDraftInputOwner = null;
        mcpHelperDraftInputBinding = null;
        mcpHelperDraftInputEnvelope = null;
        if (owner is not null && binding is not null) owner.UnbindMcpHelperDraftInputView(binding);
    }

    private void BindMcpHelperDraftInputs(MainWindowViewModel owner, long attachment, long context)
    {
        var envelope = currentAttachment;
        if (envelope is null) return;
        bool OwnsSource() => isAttached && ReferenceEquals(currentAttachment, envelope) &&
            !envelope.DeferredUiClosed && envelope.Generation == attachment &&
            attachment == startupAttachmentGeneration &&
            context == originalMoveHostContextRevision && ReferenceEquals(DataContext, owner);
        if (!OwnsSource()) return; // never select a newest owner in an older tail
        RetireMcpHelperDraftInputBinding(); // pure field-only revocation, no callback
        var binding = owner.BindMcpHelperDraftInputView(this,
            current => RefreshMcpHelperDraftInputs(owner, envelope, attachment, context, current));
        if (!OwnsSource()) { owner.UnbindMcpHelperDraftInputView(binding); return; }
        mcpHelperDraftInputOwner = owner;
        mcpHelperDraftInputAttachment = attachment;
        mcpHelperDraftInputEnvelope = envelope;
        mcpHelperDraftInputBinding = binding;
    }

    private bool RefreshMcpHelperDraftInputs(MainWindowViewModel owner, AttachmentEnvelope envelope,
        long attachment, long context, Func<bool> current)
    {
        bool OwnsView() => Dispatcher.UIThread.CheckAccess() && current() && isAttached &&
            attachment == startupAttachmentGeneration && context == originalMoveHostContextRevision &&
            ReferenceEquals(currentAttachment, envelope) && !envelope.DeferredUiClosed &&
            envelope.Generation == attachment && ReferenceEquals(DataContext, owner);
        if (!OwnsView()) return false;
        // These are the two actual currently materialized Helpers inputs, never
        // cached detached controls or a new visual/native presentation claim.
        var names = this.GetVisualDescendants().OfType<TextBox>()
            .Where(control => control.Name == "McpHelperDraftNameInput").Take(2).ToArray();
        var policies = this.GetVisualDescendants().OfType<ComboBox>()
            .Where(control => control.Name == "McpHelperDraftPolicyInput").Take(2).ToArray();
        if (names.Length != 1 || policies.Length != 1) return false;
        var name = names[0];
        var policy = policies[0];
        var nameBinding = Avalonia.Data.BindingOperations.GetBindingExpressionBase(name, TextBox.TextProperty);
        var policyBinding = Avalonia.Data.BindingOperations.GetBindingExpressionBase(policy, SelectingItemsControl.SelectedItemProperty);
        if (nameBinding is null || policyBinding is null) return false;
        var expectedName = owner.McpNewClientName;
        var expectedPolicy = owner.SelectedMcpPolicy;
        bool OwnsInputs() => OwnsView() && ReferenceEquals(name.DataContext, owner) &&
            ReferenceEquals(policy.DataContext, owner) &&
            this.GetVisualDescendants().OfType<TextBox>()
                .Where(control => control.Name == "McpHelperDraftNameInput").Take(2).SequenceEqual(names) &&
            this.GetVisualDescendants().OfType<ComboBox>()
                .Where(control => control.Name == "McpHelperDraftPolicyInput").Take(2).SequenceEqual(policies) &&
            ReferenceEquals(Avalonia.Data.BindingOperations.GetBindingExpressionBase(name, TextBox.TextProperty), nameBinding) &&
            ReferenceEquals(Avalonia.Data.BindingOperations.GetBindingExpressionBase(policy, SelectingItemsControl.SelectedItemProperty), policyBinding);
        if (!OwnsInputs()) return false;
        nameBinding.UpdateTarget(); // actual public force-republish; equal INPC alone is insufficient
        if (!OwnsInputs()) return false;
        policyBinding.UpdateTarget();
        return OwnsInputs() && string.Equals(name.Text, expectedName, StringComparison.Ordinal) &&
            policy.SelectedItem is McpPolicyOptionViewModel presentedPolicy &&
            EqualityComparer<McpPolicyOptionViewModel>.Default.Equals(presentedPolicy, expectedPolicy);
    }

    private RadioButton? nativeSystemLanguageControl;
    private RadioButton? nativeEnglishLanguageControl;
    private WeakReference<RadioButton>? nativeSystemLanguageReference;
    private WeakReference<RadioButton>? nativeEnglishLanguageReference;
    private Rect? nativeSystemLanguageViewport;
    private Rect? nativeEnglishLanguageViewport;
    private NativeInterfaceLanguageCapture? lastNativeLanguageGeometry;
    private long nativeLanguageLayoutRevision;
    private bool nativeLanguageHostClosing;

    internal bool IsNativeLocalizationHost(MainWindowViewModel owner, long attachmentGeneration) =>
        OperatingSystem.IsMacOS() && Dispatcher.UIThread.CheckAccess() && isAttached && !nativeLanguageHostClosing &&
        attachmentGeneration == startupAttachmentGeneration && ReferenceEquals(DataContext, owner) &&
        hostVisibilityAcquired && hostVisibilityAttachment == attachmentGeneration &&
        ReferenceEquals(hostVisibilityOwner, owner) && hostVisibilityTopLevel is { IsVisible: true } host &&
        ReferenceEquals(TopLevel.GetTopLevel(this), host) && IsVisible;

    private void RetireNativeLanguageControls(long? retiringGeneration = null)
    {
        MacNativeAccessibilityBridge.RetireLocalizationHost(this, retiringGeneration ?? startupAttachmentGeneration);
        if (nativeSystemLanguageControl is not null)
            nativeSystemLanguageControl.EffectiveViewportChanged -= OnNativeSystemLanguageViewportChanged;
        if (nativeEnglishLanguageControl is not null)
            nativeEnglishLanguageControl.EffectiveViewportChanged -= OnNativeEnglishLanguageViewportChanged;
        nativeSystemLanguageControl = nativeEnglishLanguageControl = null;
        nativeSystemLanguageReference = nativeEnglishLanguageReference = null;
        nativeSystemLanguageViewport = nativeEnglishLanguageViewport = null;
        for (var index = 0; index < nativeRightRailControls.Length; index++)
        {
            if (nativeRightRailControls[index] is { } control)
            {
                control.EffectiveViewportChanged -= OnNativeRightRailViewportChanged;
                control.PropertyChanged -= OnNativeRightRailControlPropertyChanged;
            }
            nativeRightRailControls[index] = null;
            nativeRightRailReferences[index] = null;
            nativeRightRailViewports[index] = null;
        }
        lastNativeLanguageGeometry = null;
        nativeLanguageLayoutRevision++;

    }

    private void OnNativeSystemLanguageViewportChanged(object? sender, EffectiveViewportChangedEventArgs args)
    {
        if (!ReferenceEquals(sender, nativeSystemLanguageControl) || !isAttached) return;
        nativeSystemLanguageViewport = args.EffectiveViewport;
        MacNativeAccessibilityBridge.QueueLocalizationHostRefresh(this, startupAttachmentGeneration);
    }
    private void OnNativeEnglishLanguageViewportChanged(object? sender, EffectiveViewportChangedEventArgs args)
    {
        if (!ReferenceEquals(sender, nativeEnglishLanguageControl) || !isAttached) return;
        nativeEnglishLanguageViewport = args.EffectiveViewport;
        MacNativeAccessibilityBridge.QueueLocalizationHostRefresh(this, startupAttachmentGeneration);
    }

    private void ObserveNativeLanguageControls(MainWindowViewModel owner)
    {
        if (!OperatingSystem.IsMacOS() || !IsNativeLocalizationHost(owner, startupAttachmentGeneration) ||
            !owner.IsSettingsSection || !owner.IsSettingsGeneralSection) return;
        var host = FindVisualControl<DeferredContentControl>("SettingsGeneralDeferredHost");
        if (host is null) return;
        var system = host.GetVisualDescendants().OfType<RadioButton>()
            .Where(control => control.Name == "SystemInterfaceLanguageChoice").Take(2).ToArray();
        var english = host.GetVisualDescendants().OfType<RadioButton>()
            .Where(control => control.Name == "OriginalEnglishInterfaceLanguageChoice").Take(2).ToArray();
        var nextSystem = system.Length == 1 ? system[0] : null;
        var nextEnglish = english.Length == 1 ? english[0] : null;
        if (!ReferenceEquals(nextSystem, nativeSystemLanguageControl))
        {
            if (nativeSystemLanguageControl is not null)
                nativeSystemLanguageControl.EffectiveViewportChanged -= OnNativeSystemLanguageViewportChanged;
            nativeSystemLanguageControl = nextSystem;
            nativeSystemLanguageReference = nextSystem is null ? null : new(nextSystem);
            nativeSystemLanguageViewport = null;
            if (nextSystem is not null)
            {
                nextSystem.EffectiveViewportChanged += OnNativeSystemLanguageViewportChanged;
                // 12.1.3 registration creates a listener with a null initial viewport,
                // but does not queue a pass. Arrange invalidation supplies that pass.
                nextSystem.InvalidateArrange();
            }
        }
        if (!ReferenceEquals(nextEnglish, nativeEnglishLanguageControl))
        {
            if (nativeEnglishLanguageControl is not null)
                nativeEnglishLanguageControl.EffectiveViewportChanged -= OnNativeEnglishLanguageViewportChanged;
            nativeEnglishLanguageControl = nextEnglish;
            nativeEnglishLanguageReference = nextEnglish is null ? null : new(nextEnglish);
            nativeEnglishLanguageViewport = null;
            if (nextEnglish is not null)
            {
                nextEnglish.EffectiveViewportChanged += OnNativeEnglishLanguageViewportChanged;
                nextEnglish.InvalidateArrange();
            }
        }
    }

    private void OnNativeRightRailViewportChanged(object? sender, EffectiveViewportChangedEventArgs args)
    {
        if (!isAttached || nativeLanguageHostClosing) return;
        for (var index = 0; index < nativeRightRailControls.Length; index++)
        {
            if (!ReferenceEquals(sender, nativeRightRailControls[index])) continue;
            nativeRightRailViewports[index] = args.EffectiveViewport;
            MacNativeAccessibilityBridge.QueueLocalizationHostRefresh(this, startupAttachmentGeneration);
            return;
        }
    }

    private void OnNativeRightRailControlPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (!isAttached || nativeLanguageHostClosing ||
            !nativeRightRailControls.Any(control => ReferenceEquals(control, sender))) return;
        MacNativeAccessibilityBridge.QueueLocalizationHostRefresh(this, startupAttachmentGeneration);
    }

    private ICommand[] NativeRightRailCommands(MainWindowViewModel owner) =>
    [
        owner.OpenMailWorkspaceCommand, owner.OpenCleaningWorkspaceCommand, owner.OpenCalendarCompanionCommand, owner.OpenJournalWorkspaceCommand,
        owner.OpenContactsCompanionCommand, owner.OpenTasksCompanionCommand, owner.OpenFilesCompanionCommand,
        owner.OpenAiCompanionCommand, owner.OpenProvidersWorkspaceCommand, owner.OpenMcpCompanionCommand,
        owner.OpenAuditWorkspaceCommand, owner.OpenSettingsCompanionCommand, owner.OpenCommandPaletteCommand,
        owner.ToggleShortcutOverlayCommand
    ];

    private void ObserveNativeRightRailControls(MainWindowViewModel owner)
    {
        if (!IsNativeLocalizationHost(owner, startupAttachmentGeneration)) return;
        var rail = responsiveMailWorkspaceRoot is { } primary ? FindVisualControl<Border>(primary, "ContextRailPane") : null;
        for (var index = 0; index < nativeRightRailControls.Length; index++)
        {
            var expectedName = NativeRightRailControlNames[index];
            var expectedActionId = RightRailModuleCatalog.All[index].NativeActionId;
            var matches = rail?.GetVisualDescendants().OfType<Button>()
                .Where(control => control.Name == expectedName ||
                                  control.Tag is string tag && tag == expectedActionId)
                .Take(2).ToArray();
            var next = matches is { Length: 1 } ? matches[0] : null;
            if (ReferenceEquals(next, nativeRightRailControls[index])) continue;
            if (nativeRightRailControls[index] is { } previous)
            {
                previous.EffectiveViewportChanged -= OnNativeRightRailViewportChanged;
                previous.PropertyChanged -= OnNativeRightRailControlPropertyChanged;
            }
            nativeRightRailControls[index] = next;
            nativeRightRailReferences[index] = next is null ? null : new(next);
            nativeRightRailViewports[index] = null;
            if (next is not null)
            {
                next.EffectiveViewportChanged += OnNativeRightRailViewportChanged;
                next.PropertyChanged += OnNativeRightRailControlPropertyChanged;
                next.InvalidateArrange(); // A newly acquired effective viewport is unknown until its real pass.
            }
        }
    }

    internal bool TryCaptureNativeInterfaceLanguageControls(MainWindowViewModel owner,
        long attachmentGeneration, TapalShellLocalizationState localization, bool searchVisible,
        out NativeInterfaceLanguageCapture? capture)
    {
        capture = null;
        if (!IsNativeLocalizationHost(owner, attachmentGeneration) ||
            !ReferenceEquals(owner.ShellLocalization, localization) || !IsEffectivelyVisible) return false;
        var topLevel = TopLevel.GetTopLevel(this);
        var platform = topLevel?.TryGetPlatformHandle();
        if (topLevel is not Window { IsVisible: true } || platform is null ||
            platform.HandleDescriptor != "NSWindow" || platform.Handle == IntPtr.Zero ||
            !double.IsFinite(topLevel.ClientSize.Width) || !double.IsFinite(topLevel.ClientSize.Height) ||
            topLevel.ClientSize.Width <= 0 || topLevel.ClientSize.Height <= 0) return false;
        ObserveNativeLanguageControls(owner);
        NativeLanguageChoiceCapture ReadChoice(RadioButton? control,
            WeakReference<RadioButton>? reference, Rect? viewport, ICommand command, bool expectedSelected)
        {
            var hidden = new NativeLanguageChoiceCapture(reference, false, false, false, default);
            if (control is null || !control.IsAttachedToVisualTree() || !control.IsEffectivelyVisible ||
                !ReferenceEquals(control.DataContext, owner) || !ReferenceEquals(control.Command, command) ||
                !ReferenceEquals(TopLevel.GetTopLevel(control), topLevel) ||
                !owner.IsSettingsSection || !owner.IsSettingsGeneralSection || owner.IsFirstRunOnboardingActive ||
                viewport is null || control.IsChecked != expectedSelected) return hidden;
            if (!PresentationGeometry.TryGetFullyVisibleClientBounds(control, viewport, topLevel, out var bounds))
                return hidden;
            return new(reference, true, IsEffectivelyEnabled && control.IsEffectivelyEnabled &&
                owner.CanChangeInterfaceLanguage && command.CanExecute(null), control.IsChecked == true, bounds);
        }
        var system = ReadChoice(nativeSystemLanguageControl, nativeSystemLanguageReference,
            nativeSystemLanguageViewport, owner.UseSystemInterfaceLanguageCommand, localization.UsesSystem);
        var english = ReadChoice(nativeEnglishLanguageControl, nativeEnglishLanguageReference,
            nativeEnglishLanguageViewport, owner.UseEnglishInterfaceLanguageCommand, localization.UsesEnglish);
        ObserveNativeRightRailControls(owner);
        var commands = NativeRightRailCommands(owner);
        var records = new NativeRightRailActionCapture[NativeRightRailControlNames.Length];
        var primaryBounds = default(Rect);
        var primaryKnown = responsiveMailWorkspaceRoot is { } primary &&
            ReferenceEquals(primary.DataContext, owner) &&
            PresentationGeometry.TryGetFullyVisibleClientBounds(primary, mailPrimaryViewport, topLevel, out primaryBounds);
        for (var index = 0; index < records.Length; index++)
        {
            var control = nativeRightRailControls[index];
            var command = commands[index];
            var name = control is null ? string.Empty : AutomationProperties.GetName(control) ?? string.Empty;
            var help = control is null ? string.Empty : AutomationProperties.GetHelpText(control) ?? string.Empty;
            var hidden = new NativeRightRailActionCapture(RightRailModuleCatalog.All[index].NativeActionId,
                nativeRightRailReferences[index], command, name, help, false, false, default);
            records[index] = hidden;
            var hasValidDataContext = ReferenceEquals(control.DataContext, owner) ||
                (control.DataContext is RightRailDisplayItemViewModel railItem && ReferenceEquals(railItem.Owner, owner));
            if (!primaryKnown || control is null || !control.IsEffectivelyVisible ||
                !hasValidDataContext || !ReferenceEquals(control.Command, command) ||
                !owner.IsMailWorkspaceVisible || !owner.IsRightRailVisible || owner.IsFirstRunOnboardingActive ||
                string.IsNullOrWhiteSpace(name) ||
                !PresentationGeometry.TryGetFullyVisibleClientBounds(control, nativeRightRailViewports[index], topLevel,
                    out var bounds) || !primaryBounds.Contains(bounds)) continue;
            records[index] = hidden with { Visible = true,
                Enabled = IsEffectivelyEnabled && control.IsEffectivelyEnabled && command.CanExecute(null), Bounds = bounds };
        }
        var next = new NativeInterfaceLanguageCapture(attachmentGeneration, 0, platform.Handle,
            topLevel.ClientSize, searchVisible, owner.IsSettingsSection && owner.IsSettingsGeneralSection &&
            !owner.IsFirstRunOnboardingActive, system, english, Array.AsReadOnly(records));
        if (lastNativeLanguageGeometry is null || !lastNativeLanguageGeometry.HasSameGeometry(next))
            nativeLanguageLayoutRevision++;
        capture = next with { LayoutRevision = nativeLanguageLayoutRevision };
        lastNativeLanguageGeometry = capture;
        return ReferenceEquals(owner.ShellLocalization, localization) &&
            IsNativeLocalizationHost(owner, attachmentGeneration);
    }

    private long mailPresentationGeneration;
    private bool mailPresentationRefreshQueued;
    private NavigationBar? communicationNavigation;
    private CommunicationModeNavigationCommand? communicationNavigationCommand;
    private MainWindowViewModel? communicationNavigationOwner;
    private TapalShellLocalizationState? communicationNavigationLocalization;
    private long communicationNavigationAttachment;
    private bool communicationNavigationCalendarEligible;
    private bool communicationNavigationPeerChatEligible;
    private bool communicationNavigationTasksEligible;
    private bool communicationNavigationJournalEligible;

    // Product route adapter only. Shared NavigationBar owns widgets, focus and selection presentation.
    private sealed class CommunicationModeNavigationCommand(
        MainWindow host, MainWindowViewModel owner, long attachment, long presentationGeneration,
        AdaptiveShell shell, NavigationBar navigation) : ICommand
    {
        // NavigationBar owns this exact subscription through its presentation cleanup. Each
        // original route command can independently change availability while the bar is visible.
        public event EventHandler? CanExecuteChanged
        {
            add
            {
                owner.OpenMailWorkspaceCommand.CanExecuteChanged += value;
                owner.OpenCalendarCompanionCommand.CanExecuteChanged += value;
                owner.OpenPeerChatWorkspaceCommand.CanExecuteChanged += value;
                owner.OpenTasksCompanionCommand.CanExecuteChanged += value;
                owner.OpenJournalWorkspaceCommand.CanExecuteChanged += value;
            }
            remove
            {
                owner.OpenMailWorkspaceCommand.CanExecuteChanged -= value;
                owner.OpenCalendarCompanionCommand.CanExecuteChanged -= value;
                owner.OpenPeerChatWorkspaceCommand.CanExecuteChanged -= value;
                owner.OpenTasksCompanionCommand.CanExecuteChanged -= value;
                owner.OpenJournalWorkspaceCommand.CanExecuteChanged -= value;
            }
        }

        private ICommand? RouteCommand(ShellSection section) => section switch
        {
            ShellSection.Inbox => owner.OpenMailWorkspaceCommand,
            ShellSection.Calendar when owner.CanOpenCalendarWorkspace => owner.OpenCalendarCompanionCommand,
            ShellSection.Chat when owner.CanOpenPeerChatWorkspace => owner.OpenPeerChatWorkspaceCommand,
            ShellSection.Tasks when owner.CanOpenTasksWorkspace => owner.OpenTasksCompanionCommand,
            ShellSection.Journal when owner.CanOpenJournalWorkspace => owner.OpenJournalWorkspaceCommand,
            _ => null
        };

        // CanExecute is also queried while NavigationBar rebuilds, before its own
        // IsPresentationCurrent bit is true. Pin identity here; Execute requires the
        // settled shared presentation and current shell layout before the original route.
        private bool OwnsHost() =>
            Dispatcher.UIThread.CheckAccess() && host.isAttached && !host.nativeLanguageHostClosing &&
            host.startupAttachmentGeneration == attachment && host.mailPresentationGeneration == presentationGeneration &&
            ReferenceEquals(host.DataContext, owner) && owner.IsMailWorkspaceVisible && !owner.IsFirstRunOnboardingActive &&
            ReferenceEquals(shell.DataContext, owner) && ReferenceEquals(navigation.DataContext, owner) &&
            ReferenceEquals(host.responsiveMailWorkspaceRoot, shell.PrimaryContent) &&
            ReferenceEquals(shell.Navigation, navigation) && ReferenceEquals(navigation.ActivateCommand, this) &&
            shell.GetVisualAncestors().Any(ancestor => ReferenceEquals(ancestor, host)) &&
            navigation.GetVisualAncestors().Any(ancestor => ReferenceEquals(ancestor, shell));

        private readonly record struct RouteInput(
            long Navigation, long Companion, object SelectedNavigation, object? SelectedCompanion);

        private RouteInput CaptureInput()
        {
            var revisions = owner.CaptureCommunicationNavigationInputIntents();
            return new(revisions.Navigation, revisions.Companion,
                owner.SelectedNavigationItem, owner.SelectedCompanionItem);
        }

        private bool SameInput(RouteInput input)
        {
            var revisions = owner.CaptureCommunicationNavigationInputIntents();
            return revisions.Navigation == input.Navigation && revisions.Companion == input.Companion &&
                ReferenceEquals(owner.SelectedNavigationItem, input.SelectedNavigation) &&
                ReferenceEquals(owner.SelectedCompanionItem, input.SelectedCompanion);
        }

        private bool TryRoute(object? parameter, out ShellSection section, out ICommand? command, out RouteInput input)
        {
            section = default;
            command = null;
            input = default;
            if (parameter is not string id || ShellModuleCatalog.FindCommunicationModule(id)?.Section is not { } route ||
                !OwnsHost()) return false;
            input = CaptureInput();
            section = route;
            command = RouteCommand(route);
            return command is not null && SameInput(input);
        }

        public bool CanExecute(object? parameter)
        {
            if (!TryRoute(parameter, out var section, out var command, out var input)) return false;
            var allowed = command!.CanExecute(null);
            return allowed && OwnsHost() && SameInput(input) &&
                ReferenceEquals(RouteCommand(section), command) && SameInput(input);
        }

        public void Execute(object? parameter)
        {
            if (!TryRoute(parameter, out var section, out var command, out var input) ||
                !IsSettledPresentation()) return;
            if (!command!.CanExecute(null)) return;
            if (!OwnsHost() || !SameInput(input) || !IsSettledPresentation() ||
                !ReferenceEquals(RouteCommand(section), command) || !SameInput(input)) return;
            command.Execute(null); // The original void command retains its domain guards and owned follow-on work.
        }

        private bool IsSettledPresentation() =>
            shell.IsLayoutCurrent && !shell.IsCleanupHeld && shell.IsEffectivelyVisible && shell.IsEffectivelyEnabled &&
            navigation.IsPresentationCurrent && !navigation.IsCleanupHeld &&
            navigation.IsEffectivelyVisible && navigation.IsEffectivelyEnabled;
    }

    private void RefreshCommunicationNavigation(Grid primary)
    {
        if (!isAttached || DataContext is not MainWindowViewModel owner ||
            FindVisualControl<AdaptiveShell>("MailCommunicationShell") is not { } shell ||
            FindVisualControl<NavigationBar>("CommunicationNavigation") is not { } navigation ||
            !ReferenceEquals(shell.Navigation, navigation) || !ReferenceEquals(shell.PrimaryContent, primary) ||
            !ReferenceEquals(shell.DataContext, owner) || !ReferenceEquals(primary.DataContext, owner) ||
            !ReferenceEquals(navigation.DataContext, owner)) return;
        var attachment = startupAttachmentGeneration;
        var presentation = mailPresentationGeneration;
        var localization = owner.ShellLocalization;
        var calendarEligible = owner.CanOpenCalendarWorkspace;
        var chatEligible = owner.CanOpenPeerChatWorkspace;
        var tasksEligible = owner.CanOpenTasksWorkspace;
        var journalEligible = owner.CanOpenJournalWorkspace;
        bool SameHost() => isAttached && !nativeLanguageHostClosing &&
            attachment == startupAttachmentGeneration && presentation == mailPresentationGeneration &&
            ReferenceEquals(DataContext, owner) && ReferenceEquals(owner.ShellLocalization, localization) &&
            ReferenceEquals(primary.DataContext, owner) && ReferenceEquals(shell.DataContext, owner) &&
            ReferenceEquals(navigation.DataContext, owner) && ReferenceEquals(shell.Navigation, navigation) &&
            ReferenceEquals(shell.PrimaryContent, primary) &&
            ReferenceEquals(FindVisualControl<AdaptiveShell>("MailCommunicationShell"), shell) &&
            ReferenceEquals(FindVisualControl<NavigationBar>("CommunicationNavigation"), navigation);
        bool SameAvailability() => calendarEligible == owner.CanOpenCalendarWorkspace &&
            chatEligible == owner.CanOpenPeerChatWorkspace && tasksEligible == owner.CanOpenTasksWorkspace &&
            journalEligible == owner.CanOpenJournalWorkspace;
        if (ReferenceEquals(communicationNavigation, navigation) &&
            ReferenceEquals(navigation.ActivateCommand, communicationNavigationCommand) &&
            ReferenceEquals(communicationNavigationOwner, owner) &&
            ReferenceEquals(communicationNavigationLocalization, localization) &&
            communicationNavigationAttachment == attachment &&
            communicationNavigationCalendarEligible == calendarEligible &&
            communicationNavigationPeerChatEligible == chatEligible &&
            communicationNavigationTasksEligible == tasksEligible &&
            communicationNavigationJournalEligible == journalEligible)
        {
            var retainedSelectedId = ShellModuleCatalog.CommunicationIdForSection(owner.SelectedNavigationItem.Section);
            navigation.SelectedId = retainedSelectedId;
            if (SameHost() && !string.Equals(retainedSelectedId,
                    ShellModuleCatalog.CommunicationIdForSection(owner.SelectedNavigationItem.Section),
                    StringComparison.Ordinal)) QueueMailPrimaryRefresh();
            return;
        }
        var items = ShellModuleCatalog.CommunicationModules.Select(module =>
            new Innvt.Framework.Avalonia.Controls.NavigationItem(module.Id, localization[module.CommunicationLabelKey!].Text)
            {
                IsVisible = module.Section is ShellSection.Inbox
                    or ShellSection.Calendar
                    or ShellSection.Chat
                    or ShellSection.Tasks
                    or ShellSection.Journal,
                IsEnabled = module.Section switch
                {
                    ShellSection.Inbox => true,
                    ShellSection.Calendar => calendarEligible,
                    ShellSection.Chat => chatEligible,
                    ShellSection.Tasks => tasksEligible,
                    ShellSection.Journal => journalEligible,
                    _ => false
                }
            }).ToArray();
        var command = new CommunicationModeNavigationCommand(this, owner, attachment, presentation, shell, navigation);
        navigation.ActivateCommand = command;
        if (!ReferenceEquals(navigation.ActivateCommand, command)) return; // A newer adapter owns the bar.
        if (!SameHost() || !SameAvailability())
        {
            QueueMailPrimaryRefresh(); return;
        }
        navigation.ItemsSource = Array.AsReadOnly(items);
        if (!ReferenceEquals(navigation.ActivateCommand, command)) return; // A newer adapter owns the bar.
        if (!SameHost() || !SameAvailability())
        {
            QueueMailPrimaryRefresh(); return;
        }
        var selected = ShellModuleCatalog.CommunicationIdForSection(owner.SelectedNavigationItem.Section);
        navigation.SelectedId = selected;
        if (!ReferenceEquals(navigation.ActivateCommand, command)) return;
        if (!SameHost() || !SameAvailability() ||
            !string.Equals(selected, ShellModuleCatalog.CommunicationIdForSection(owner.SelectedNavigationItem.Section),
                StringComparison.Ordinal))
        {
            QueueMailPrimaryRefresh(); return;
        }
        communicationNavigation = navigation;
        communicationNavigationCommand = command;
        communicationNavigationOwner = owner;
        communicationNavigationLocalization = localization;
        communicationNavigationAttachment = attachment;
        communicationNavigationCalendarEligible = calendarEligible;
        communicationNavigationPeerChatEligible = chatEligible;
        communicationNavigationTasksEligible = tasksEligible;
        communicationNavigationJournalEligible = journalEligible;
    }

    // The feature view forwards to the unchanged captured-document/native-grant owner.
    internal void ForwardCalendarWorkspaceSave(Button sender, RoutedEventArgs e)
    {
        if (!isAttached || nativeLanguageHostClosing || DataContext is not MainWindowViewModel owner ||
            !ReferenceEquals(sender.DataContext, owner) || !owner.IsCalendarWorkspaceVisible) return;
        switch (sender.Tag)
        {
            case "Publish": OnSaveCalendarEventCopyClicked(sender, e); break;
            case "Accept": OnSaveCalendarAcceptReplyClicked(sender, e); break;
            case "Tentative": OnSaveCalendarTentativeReplyClicked(sender, e); break;
            case "Decline": OnSaveCalendarDeclineReplyClicked(sender, e); break;
        }
    }

    private void RetireMailPrimaryObservation()
    {
        mailPresentationGeneration++;
        mailPresentationRefreshQueued = false;
        if (responsiveMailWorkspaceRoot is { } previous)
        {
            previous.SizeChanged -= OnMailPrimarySizeChanged;
            previous.EffectiveViewportChanged -= OnMailPrimaryViewportChanged;
        }
        responsiveMailWorkspaceRoot = null;
        mailPrimaryViewport = null;
        var navigation = communicationNavigation;
        communicationNavigation = null;
        communicationNavigationCommand = null;
        communicationNavigationOwner = null;
        communicationNavigationLocalization = null;
        communicationNavigationAttachment = 0;
        MacNativeAccessibilityBridge.QueueLocalizationHostRefresh(this, startupAttachmentGeneration);
        if (navigation is not null)
        {
            var cleanup = new PresentationCleanup();
            cleanup.Attempt(() => navigation.ActivateCommand = null);
            try { cleanup.ThrowIfFailed(); }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                AppStartupTrace.WriteException("MainWindow: retired navigation command removal unconfirmed", failure);
            }
        }
    }

    private void ObserveMailPrimary(Grid primary)
    {
        if (ReferenceEquals(responsiveMailWorkspaceRoot, primary)) return;
        RetireMailPrimaryObservation();
        responsiveMailWorkspaceRoot = primary;
        primary.SizeChanged += OnMailPrimarySizeChanged;
        primary.EffectiveViewportChanged += OnMailPrimaryViewportChanged;
        primary.InvalidateArrange();
    }

    private void OnMailPrimaryViewportChanged(object? sender, EffectiveViewportChangedEventArgs args)
    {
        if (!isAttached || !ReferenceEquals(sender, responsiveMailWorkspaceRoot)) return;
        mailPrimaryViewport = args.EffectiveViewport;
        MacNativeAccessibilityBridge.QueueLocalizationHostRefresh(this, startupAttachmentGeneration);
    }

    private void OnMailPrimarySizeChanged(object? sender, SizeChangedEventArgs args)
    {
        if (!isAttached || !ReferenceEquals(sender, responsiveMailWorkspaceRoot)) return;
        QueueMailPrimaryRefresh();
        MacNativeAccessibilityBridge.QueueLocalizationHostRefresh(this, startupAttachmentGeneration);
    }

    private void QueueMailPrimaryRefresh()
    {
        if (!isAttached || nativeLanguageHostClosing || mailPresentationRefreshQueued ||
            DataContext is not MainWindowViewModel owner) return;
        mailPresentationRefreshQueued = true;
        var generation = mailPresentationGeneration;
        var attachment = startupAttachmentGeneration;
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != mailPresentationGeneration) return;
            mailPresentationRefreshQueued = false;
            if (!isAttached || nativeLanguageHostClosing || attachment != startupAttachmentGeneration ||
                !ReferenceEquals(DataContext, owner)) return;
            RefreshMailboxResponsiveLayout();
            MacNativeAccessibilityBridge.QueueLocalizationHostRefresh(this, attachment);
        }, DispatcherPriority.Loaded);
    }

    private const double CompactOnboardingBreakpoint = 720;
    private const double CompactMailboxWidthBreakpoint = 680;
    private const double CompactMailboxHeightBreakpoint = 520;
    private const double TabletMailboxWidthBreakpoint = 960;
    private const double NarrowTabletReaderBreakpoint = 860;
    private const double CompactCommandBarHorizontalInset = 16;
    private const string WindowDragBackgroundTag = "WindowDragBackground";
    private const string AccountRailResizeTag = "AccountRail";
    private const string ConversationListResizeTag = "ConversationList";
    private const string ContextRailResizeTag = "ContextRail";
    private readonly IBackgroundSyncRuntime? backgroundSyncRuntime;
    private MainWindowViewModel? backgroundRuntimeViewModel;
    private volatile bool backgroundSyncRestartBlocked;
    private readonly object backgroundRefreshGate = new();
    private readonly OperationAdmission backgroundRefreshAdmission = new(1);
    private readonly OperationAdmission attachmentAdmission = new(2);
    private static readonly AsyncLocal<InvocationMarker<MainWindow>?> currentAttachmentMember = new();
    private readonly List<Exception> shutdownBackgroundRefreshFailures = [];
    private AttachmentEnvelope? currentAttachment;
    private AttachmentEnvelope? retiringAttachment;
    private Exception? attachmentFailure;

    private sealed class AttachmentEnvelope(long generation, MainWindowViewModel? owner)
    {
        internal readonly long Generation = generation;
        internal readonly MainWindowViewModel? Owner = owner;
        internal readonly CancellationTokenSource Cancellation = new();
        internal readonly TaskCompletionSource Begin = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Retire = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? Actual;
        internal Task Startup = Task.CompletedTask;
        internal Task LoadedLayout = Task.CompletedTask;
        internal Task NativeRebind = Task.CompletedTask;
        internal WindowClosingEventArgs? PendingCancelledClose;
        internal bool DeferredUiClosed;
        internal Exception? DeferredUiFailure;
        internal Exception? DeferredUiReportingFailure;
        internal Window? HostWindow;
        internal bool Bound;
        internal bool OriginalCompletionConsumerBound;
        internal bool NativeAttached;
    }
    private bool backgroundRefreshAdmissionClosed;
    private Window? undoSendHostWindow;
    private readonly PresentationSubscriptions hostVisibilitySubscriptions = new();
    private TopLevel? hostVisibilityTopLevel;
    private MainWindowViewModel? hostVisibilityOwner;
    private long hostVisibilityAttachment;
    private object hostVisibilityGeneration = new();
    private bool hostVisibilityAcquired;
    private bool hostVisibilityRefreshQueued;
    private long filesViewTemplateIntent;
    private bool filesViewTemplateChangeUnobserved;

    private bool IsCurrentFilesHostPresentation(TopLevel host, MainWindowViewModel owner,
        long attachment, object generation, object? viewTemplate, object? hostTemplate) =>
        IsCurrentVisibilityHost(host, owner, attachment, generation) &&
        !filesViewTemplateChangeUnobserved && ReferenceEquals(Template, viewTemplate) &&
        ReferenceEquals((host as TemplatedControl)?.Template, hostTemplate) &&
        IsVisible && IsEffectivelyVisible && host.IsVisible &&
        host is not Window { WindowState: WindowState.Minimized };

    private void RefreshCurrentFilesHostPresentation()
    {
        var host = hostVisibilityTopLevel; var owner = hostVisibilityOwner;
        var attachment = hostVisibilityAttachment; var generation = hostVisibilityGeneration;
        if (host is not null && owner is not null && IsCurrentVisibilityHost(host, owner, attachment, generation))
            owner.RefreshFilesHostPresentation(generation);
    }

    protected override void OnTemplateChanged(AvaloniaPropertyChangedEventArgs args)
    {
        filesViewTemplateChangeUnobserved = true;
        checked { filesViewTemplateIntent++; }
        var cleanup = new PresentationCleanup();
        cleanup.Attempt(RefreshCurrentFilesHostPresentation);
        cleanup.Attempt(() => base.OnTemplateChanged(args));
        cleanup.ThrowIfFailed();
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs args)
    {
        var intent = filesViewTemplateIntent; var template = Template;
        var cleanup = new PresentationCleanup();
        cleanup.Attempt(() => base.OnApplyTemplate(args));
        // This observes the currently built view, not a full ApplyTemplate
        // return/native retirement receipt. Only a fresh exact Files page can
        // rearm actions; the old interval and all its tokens remain revoked.
        if (cleanup.FailureCount == 0 && intent == filesViewTemplateIntent && ReferenceEquals(template, Template))
        {
            filesViewTemplateChangeUnobserved = false;
            cleanup.Attempt(ObserveHostVisibility);
        }
        cleanup.ThrowIfFailed();
    }

    private void RetireHostVisibilityObservation(object generation)
    {
        var filesOwner = hostVisibilityOwner; var filesGeneration = hostVisibilityGeneration;
        hostVisibilityGeneration = generation;
        hostVisibilityAcquired = false;
        hostVisibilityRefreshQueued = false;
        hostVisibilityTopLevel = null;
        hostVisibilityOwner = null;
        hostVisibilityAttachment = 0;
        var cleanup = new PresentationCleanup();
        // Cut the original roster before either callback-capable notification.
        // Reentrant observation may then own a new generation and new roster.
        hostVisibilitySubscriptions.Clear(cleanup);
        cleanup.Attempt(() =>
        {
            if (ReferenceEquals(generation, hostVisibilityGeneration))
                MacNativeAccessibilityBridge.QueueLocalizationHostRefresh(this, startupAttachmentGeneration);
        });
        cleanup.Attempt(() => filesOwner?.RetireFilesHostPresentation(filesGeneration));
        try { cleanup.ThrowIfFailed(); }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            AppStartupTrace.WriteException("MainWindow: host visibility removal remains held", failure);
        }
    }

    private void ObserveHostVisibility()
    {
        // This exact receipt belongs to this attempt before any old-owner callback.
        var generation = new object();
        try
        {
            RetireHostVisibilityObservation(generation);
            if (!ReferenceEquals(generation, hostVisibilityGeneration) ||
                !isAttached || DataContext is not MainWindowViewModel owner ||
                TopLevel.GetTopLevel(this) is not { } host) return;
            var attachment = startupAttachmentGeneration;
            hostVisibilityTopLevel = host;
            hostVisibilityOwner = owner;
            hostVisibilityAttachment = attachment;
            EventHandler<AvaloniaPropertyChangedEventArgs> changed = (sender, args) =>
            {
                if (!ReferenceEquals(sender, host) ||
                    !IsCurrentVisibilityHost(host, owner, attachment, generation)) return;
                if (args.Property == IsVisibleProperty || args.Property == Window.WindowStateProperty ||
                    args.Property == TemplatedControl.TemplateProperty)
                    RefreshCurrentFilesHostPresentation();
                if (args.Property == IsVisibleProperty)
                {
                    OnUndoSendHostVisibilityChanged(this, EventArgs.Empty);
                    QueueHostVisibilityRefresh(host, owner, attachment, generation);
                }
            };
            hostVisibilitySubscriptions.Begin();
            if (!hostVisibilitySubscriptions.TryAdd(() => host.PropertyChanged += changed,
                () => host.PropertyChanged -= changed) ||
                !ReferenceEquals(generation, hostVisibilityGeneration)) return;
            if (host is TemplatedControl templatedHost)
            {
                EventHandler<TemplateAppliedEventArgs> applied = (sender, _) =>
                {
                    if (ReferenceEquals(sender, host) && IsCurrentVisibilityHost(host, owner, attachment, generation))
                        ObserveHostVisibility();
                };
                if (!hostVisibilitySubscriptions.TryAdd(() => templatedHost.TemplateApplied += applied,
                    () => templatedHost.TemplateApplied -= applied) ||
                    !ReferenceEquals(generation, hostVisibilityGeneration)) return;
            }
            hostVisibilityAcquired = true;
            var viewTemplate = Template; var hostTemplate = (host as TemplatedControl)?.Template;
            owner.ObserveFilesHostPresentation(generation, () =>
                IsCurrentFilesHostPresentation(host, owner, attachment, generation, viewTemplate, hostTemplate));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            var cleanup = new PresentationCleanup(error);
            // Preserve this attempt's failure even if a callback installed B.
            // Only this still-current generation may reset fields or cut a roster.
            if (ReferenceEquals(generation, hostVisibilityGeneration))
            {
                var filesOwner = hostVisibilityOwner; var filesGeneration = generation;
                var retiredGeneration = new object();
                hostVisibilityAcquired = false;
                hostVisibilityGeneration = retiredGeneration;
                hostVisibilityRefreshQueued = false;
                hostVisibilityTopLevel = null;
                hostVisibilityOwner = null;
                hostVisibilityAttachment = 0;
                hostVisibilitySubscriptions.Clear(cleanup);
                cleanup.Attempt(() =>
                {
                    if (ReferenceEquals(retiredGeneration, hostVisibilityGeneration))
                        MacNativeAccessibilityBridge.QueueLocalizationHostRefresh(this, startupAttachmentGeneration);
                });
                cleanup.Attempt(() => filesOwner?.RetireFilesHostPresentation(filesGeneration));
            }
            try { cleanup.ThrowIfFailed(); }
            catch (Exception failure) { AppStartupTrace.WriteException("MainWindow: host visibility observation unavailable", failure); }
        }
    }

    private bool IsCurrentVisibilityHost(TopLevel host, MainWindowViewModel owner, long attachment, object generation) =>
        Dispatcher.UIThread.CheckAccess() && isAttached && !nativeLanguageHostClosing && hostVisibilityAcquired &&
        ReferenceEquals(generation, hostVisibilityGeneration) && attachment == startupAttachmentGeneration &&
        ReferenceEquals(hostVisibilityTopLevel, host) && ReferenceEquals(hostVisibilityOwner, owner) &&
        ReferenceEquals(DataContext, owner) && ReferenceEquals(TopLevel.GetTopLevel(this), host);

    private void QueueHostVisibilityRefresh(TopLevel host, MainWindowViewModel owner, long attachment, object generation)
    {
        if (hostVisibilityRefreshQueued || !IsCurrentVisibilityHost(host, owner, attachment, generation)) return;
        hostVisibilityRefreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(generation, hostVisibilityGeneration)) return;
            hostVisibilityRefreshQueued = false;
            if (IsCurrentVisibilityHost(host, owner, attachment, generation))
                OnUndoSendHostVisibilityChanged(this, EventArgs.Empty);
        }, DispatcherPriority.Loaded);
    }
    private bool isSavingComposerRecoveryCopy;
    private bool isSavingCalendarCopy;
    private bool isAttached;
    private long startupAttachmentGeneration;
    private bool hasAppliedSmokeSequence;
    private CancellationTokenSource? startupCompletionCancellation;
    private Control? activePaneResizeHandle;
    private IPointer? activePaneResizePointer;
    private string? activePaneResizeTarget;
    private object? activePaneResizeLayoutInput;
    private double activePaneResizeStartX;
    private double activePaneResizeStartWidth;
    private bool? usesCompactOnboardingLayout;
    private MailboxLayoutMode? mailboxLayoutMode;
    private bool? usesNarrowTabletReaderLayout;
    private Grid? responsiveMailWorkspaceRoot;
    private Grid? responsiveMailboxWorkspace;
    private Grid? responsiveExecutiveHomeLayout;
    private Grid? responsiveCleaningWorkspace;
    private Grid? responsiveProvidersWorkspace;
    private Grid? responsiveSettingsWorkspace;
    private Grid? responsiveAuditWorkspace;
    private bool isResponsiveLayoutRefreshArmed;
    private WeakReference<InputElement>? overlayReturnFocus;

    public static readonly AttachedProperty<bool> FocusWhenTrueProperty =
        AvaloniaProperty.RegisterAttached<MainWindow, InputElement, bool>("FocusWhenTrue");

    static MainWindow()
    {
        FocusWhenTrueProperty.Changed.AddClassHandler<InputElement>((element, args) =>
        {
            if (args.NewValue is true)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!element.GetValue(FocusWhenTrueProperty) ||
                        !element.IsEffectivelyVisible ||
                        !element.IsEffectivelyEnabled)
                    {
                        return;
                    }

                    element.Focus(NavigationMethod.Tab);
                    if (element is TextBox textBox)
                    {
                        textBox.SelectAll();
                    }
                }, DispatcherPriority.Input);
            }
        });
    }

    public MainWindow()
        : this(null)
    {
    }

    public MainWindow(IBackgroundSyncRuntime? backgroundSyncRuntime)
    {
        this.backgroundSyncRuntime = backgroundSyncRuntime;
        AppStartupTrace.Write("MainWindow: constructor entered.");
        AppResourceDiagnostics.WriteSnapshot("main-window-constructor-entered");
        InitializeComponent();
        AppStartupTrace.Write("MainWindow: XAML initialized.");
        AppResourceDiagnostics.WriteSnapshot("main-window-xaml-initialized");
        AddHandler(InputElement.KeyDownEvent, OnGlobalShortcutKeyDown, RoutingStrategies.Tunnel);
        AddHandler(InputElement.KeyDownEvent, OnFirstRunOnboardingShortcutKeyDown, RoutingStrategies.Tunnel);
        AddHandler(InputElement.PointerPressedEvent, OnOriginalMoveHostPointerIntent,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(InputElement.KeyDownEvent, OnOriginalMoveHostKeyIntent,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(InputElement.GotFocusEvent, OnOriginalMoveHostFocusIntent,
            RoutingStrategies.Bubble, handledEventsToo: true);
        SizeChanged += OnMainWindowSizeChanged;
        ArmResponsiveLayoutRefresh();
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
        PropertyChanged += OnUndoSendHostPropertyChanged;
        if (this.FindControl<ScrollViewer>("UndoSendNoticeScroll") is { } undoNotices)
            undoNotices.LayoutUpdated += OnUndoSendNoticeLayoutUpdated;
        if (Design.IsDesignMode)
        {
            // Avalonia's design-time code-behind seam lets the factory retain
            // construction ownership until the ViewModel is fully created.
            var designViewModel = MainWindowViewModel.CreateDesignViewModel();
            try { Design.SetDataContext(this, designViewModel); }
            catch (Exception designError)
            {
                try { designViewModel.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                catch (Exception disposalError) { throw new AggregateException(designError, disposalError); }
                throw;
            }
        }
    }

    internal void PreventBackgroundSyncRestart()
    {
        RefuseAttachmentSelfJoin();
        backgroundSyncRestartBlocked = true;
        _ = attachmentAdmission.CloseAdmission();
        // Stop new attachment/start work now. Keep the accepted worker's actual
        // consumer bound until its final partial batch and health receipt settle.
        var current = currentAttachment;
        var retiring = retiringAttachment;
        current?.Retire.TrySetResult();
        retiring?.Retire.TrySetResult();
        Exception? first = null;
        void RequestCancellation(AttachmentEnvelope? envelope)
        {
            if (envelope is null || envelope.Actual is { IsCompleted: true } || envelope.Cancellation.IsCancellationRequested) return;
            try { envelope.Cancellation.Cancel(); } catch (Exception error) { first ??= error; }
        }
        RequestCancellation(current);
        if (!ReferenceEquals(current, retiring)) RequestCancellation(retiring);
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    internal void RequireIndependentShutdown() => RefuseAttachmentSelfJoin();

    private void RefuseAttachmentSelfJoin()
    {
        if (currentAttachmentMember.Value?.IsActiveFor(this) == true)
            throw new InvalidOperationException("An attachment cannot close the generation that includes itself.");
    }

    internal Task DrainStartupCompletionAsync(CancellationToken cancellationToken)
    {
        RefuseAttachmentSelfJoin();
        if (!backgroundSyncRestartBlocked)
            throw new InvalidOperationException("Attachment admission must close before its actual drain.");
        return JoinAttachmentEnvelopesAsync().WaitAsync(cancellationToken);
    }

    private async Task JoinAttachmentEnvelopesAsync()
    {
        await attachmentAdmission.CloseAdmission().ConfigureAwait(false);
        if (attachmentFailure is { } error)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    internal void CloseBackgroundResultAdmission()
    {
        RefuseAttachmentSelfJoin();
        lock (backgroundRefreshGate) backgroundRefreshAdmissionClosed = true;
        _ = backgroundRefreshAdmission.CloseAdmission();
    }

    internal async Task<IReadOnlyList<Exception>> DrainBackgroundSyncRefreshesAsync(CancellationToken cancellationToken)
    {
        lock (backgroundRefreshGate)
            if (!backgroundRefreshAdmissionClosed)
                throw new InvalidOperationException("Background result admission must close after its actual worker.");
        await backgroundRefreshAdmission.CloseAdmission().WaitAsync(cancellationToken);
        lock (backgroundRefreshGate) return shutdownBackgroundRefreshFailures.ToArray();
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs args)
    {
        if (currentAttachment is not null || backgroundSyncRestartBlocked || attachmentFailure is not null) return;
        if (!attachmentAdmission.TryReserve(out var reservation))
        {
            AppStartupTrace.Write("MainWindow attachment held: the current and retiring generation slots are occupied.");
            return;
        }
        var envelope = new AttachmentEnvelope(++startupAttachmentGeneration, DataContext as MainWindowViewModel);
        var prior = retiringAttachment;
        currentAttachment = envelope;
        var actual = RunAttachmentEnvelopeAsync(envelope, prior);
        envelope.Actual = actual;
        reservation.Bind(actual);
        envelope.Begin.TrySetResult();
        _ = ObserveAttachmentEnvelopeAsync(envelope, actual);
    }

    private async Task ObserveAttachmentEnvelopeAsync(AttachmentEnvelope envelope, Task actual)
    {
        try { await actual; }
        catch (Exception error)
        {
            AppStartupTrace.WriteException("MainWindow attachment/retirement remains held", error);
        }
    }

    private async Task RunAttachmentEnvelopeAsync(AttachmentEnvelope envelope, AttachmentEnvelope? priorEnvelope)
    {
        await envelope.Begin.Task;
        Exception? first = null;
        try
        {
            if (priorEnvelope?.Actual is { } prior) await prior;
            if (!backgroundSyncRestartBlocked && !envelope.Retire.Task.IsCompleted)
                await MainWindowViewModel.InvokeTapalLiveUiTaskAsync(Dispatcher.UIThread,
                    () => RunAttachmentBodyAsync(envelope));
        }
        catch (Exception error) { first = error; }
        finally
        {
            // Mandatory retirement remains a child of this already admitted
            // generation, even after ordinary/new attachment admission closes.
            try
            {
                await MainWindowViewModel.InvokeTapalLiveUiTaskAsync(Dispatcher.UIThread,
                    () => RetireAttachmentAsync(envelope));
            }
            catch (Exception error) { first ??= error; }
            if (first is not null) attachmentFailure ??= first;
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    private async Task RunAttachmentBodyAsync(AttachmentEnvelope envelope)
    {
        var prior = currentAttachmentMember.Value;
        var invocation = new InvocationMarker<MainWindow>(this);
        currentAttachmentMember.Value = invocation;
        try
        {
            await AttachGenerationAsync(envelope);
            await envelope.Retire.Task;
            await envelope.Startup;
        }
        finally { invocation.End(); currentAttachmentMember.Value = prior; }
    }

    private async Task AttachGenerationAsync(AttachmentEnvelope envelope)
    {
        if (backgroundSyncRestartBlocked || !ReferenceEquals(currentAttachment, envelope)) return;
        // This admitted generation may have awaited a prior generation's full
        // retirement. Capture the actual current helper receiver before callouts;
        // the original startup/background owner below remains envelope.Owner.
        var inputOwner = DataContext as MainWindowViewModel;
        var inputContext = originalMoveHostContextRevision;
        isAttached = true;
        if (inputOwner is not null)
            BindMcpHelperDraftInputs(inputOwner, envelope.Generation, inputContext);
        var attachmentGeneration = envelope.Generation;
        nativeLanguageHostClosing = false;
        envelope.NativeAttached = true;
        undoSendHostWindow = TopLevel.GetTopLevel(this) as Window;
        envelope.HostWindow = undoSendHostWindow;
        if (undoSendHostWindow is not null)
        {
            undoSendHostWindow.Activated += OnSystemPreferencesHostActivated;
            undoSendHostWindow.Deactivated += OnUndoSendHostDeactivated;
            undoSendHostWindow.Closing += OnUndoSendHostClosing;
        }
        ObserveHostVisibility();
        AttachSystemPresentationPreferencesHost();
        // Retain the genuine synchronous Loaded Action receipt as a child of
        // this generation. Failed scheduler setup is unknown, never Completed.
        envelope.LoadedLayout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        try
        {
            envelope.LoadedLayout = Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (envelope.DeferredUiClosed || backgroundSyncRestartBlocked || !isAttached ||
                    !ReferenceEquals(currentAttachment, envelope) || envelope.Generation != startupAttachmentGeneration ||
                    !ReferenceEquals(DataContext, envelope.Owner)) return;
                RefreshResponsiveLayouts(Bounds.Size);
            }, DispatcherPriority.Loaded).GetTask();
        }
        catch (Exception error) { envelope.DeferredUiFailure = error; throw; }
        AppStartupTrace.Write("MainWindow.Opened: entered.");
        if (envelope.Owner is { } viewModel)
        {
            try
            {
                // Keep the view attached to status changes even when the first
                // foundation attempt fails. Its Retry command can then finish
                // startup without requiring a detach/reattach cycle.
                backgroundRuntimeViewModel = viewModel;
                envelope.Bound = true; // Includes partial subscription acquisition.
                MacNativeAccessibilityBridge.TryBindLocalizationHost(this, viewModel, attachmentGeneration);
                viewModel.PropertyChanged += OnViewModelPropertyChanged;
                viewModel.MailListTransitionStarting += OnMailListTransitionStarting;
                viewModel.MailListTransitionCompleted += OnMailListTransitionCompleted;
                viewModel.OriginalMoveReturnToListCapture += OnOriginalMoveReturnToListCapture;
                viewModel.MailImportSourcePickerRequested += OnMailImportSourcePickerRequested;
                viewModel.LocalModelFilePickerRequested += OnLocalModelFilePickerRequested;
                viewModel.PreparedDraftPrivateCopyRequested += OnPreparedDraftPrivateCopyRequested;
                viewModel.BackupFolderPickerRequested += OnBackupFolderPickerRequested;
                viewModel.QuitApplicationRequested += OnQuitApplicationRequested;
                if (backgroundSyncRuntime is BackgroundSyncRuntime actualRuntime)
                    actualRuntime.BindCycleConsumer(envelope, values => ReceiveBackgroundCycleAsync(envelope, values));
                else if (backgroundSyncRuntime is not null)
                    throw new InvalidOperationException("This background runtime has no qualified awaitable result consumer.");

                if (!viewModel.IsInitialized)
                {
                    await viewModel.InitializeStartupFoundationAsync();
                }

                if (backgroundSyncRestartBlocked || !isAttached ||
                    attachmentGeneration != startupAttachmentGeneration ||
                    !ReferenceEquals(DataContext, viewModel))
                {
                    // The retained generation performs mandatory cleanup after
                    // its actual worker/result join; it cannot clear a newer bind.
                    return;
                }

                if (!viewModel.IsStartupFoundationReady)
                    return;

                AppStartupTrace.Write("MainWindow.Opened: first-frame foundation initialized.");
                if (backgroundSyncRuntime is not null)
                {
                    StartBackgroundRuntimeWhenReady(viewModel);
                }

                startupCompletionCancellation = envelope.Cancellation;
                envelope.Startup = ScheduleStartupCompletion(viewModel, envelope.Cancellation);
            }
            catch (OperationCanceledException) when (backgroundSyncRestartBlocked)
            {
                AppStartupTrace.Write("MainWindow.Opened: first-frame startup stopped for application shutdown.");
            }
            catch (Exception exception)
            {
                AppStartupTrace.WriteException("MainWindow.Opened: view model initialization failed", exception);
                if (isAttached && attachmentGeneration == startupAttachmentGeneration &&
                    ReferenceEquals(DataContext, viewModel))
                {
                    try
                    {
                        viewModel.ReportFirstFrameStartupFailure(exception);
                    }
                    catch (Exception reportFailure)
                    {
                        // The retained async generation includes reporting;
                        // even a failed status update must stay in its receipt.
                        AppStartupTrace.WriteException("MainWindow.Opened: startup failure reporting failed", reportFailure);
                    }
                }
            }
        }

        AppResourceDiagnostics.WriteSnapshot("main-window-opened");
        AppResourceDiagnostics.WriteSnapshot("main-window-opened-after-full-gc", forceFullCollection: true);
        AppStartupTrace.Write("MainWindow.Opened: completed.");
    }

    private async Task CompleteStartupAfterFirstFrameAsync(
        MainWindowViewModel viewModel,
        CancellationToken cancellationToken)
    {
        try
        {
            await viewModel.CompleteStartupAsync(cancellationToken);
            if (!viewModel.IsStartupComplete || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            AppStartupTrace.Write("MainWindow.Opened: deferred view model initialization completed.");

            if (!hasAppliedSmokeSequence)
            {
                await SmokeWorkspaceSequenceRunner.ApplyIfRequestedAsync(viewModel);
                hasAppliedSmokeSequence = true;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            AppStartupTrace.Write("MainWindow.Opened: deferred view model initialization paused after detach.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException("MainWindow.Opened: deferred view model initialization failed", exception);
        }
    }

    private Task ScheduleStartupCompletion(MainWindowViewModel viewModel, CancellationTokenSource cancellation) =>
        MainWindowViewModel.InvokeTapalLiveUiTaskAsync(Dispatcher.UIThread, async () =>
        {
            try { await CompleteStartupAfterFirstFrameAsync(viewModel, cancellation.Token); }
            finally
            {
                if (ReferenceEquals(startupCompletionCancellation, cancellation)) startupCompletionCancellation = null;
            }
        });

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs args)
    {
        RetireMcpHelperDraftInputBinding();
        var envelope = currentAttachment;
        if (envelope is null) return;
        // A second generation can be reserved while this one retires, but its
        // startup waits for this entire native/worker/receipt cleanup task.
        // Never overwrite a still-owned retiring envelope. The reserved newer
        // envelope can retire while waiting for the old one, with both actual
        // tasks still in the two-slot Core owner and their exact parent chain.
        if (retiringAttachment is null || retiringAttachment.Actual is { IsCompleted: true })
        {
            currentAttachment = null;
            retiringAttachment = envelope;
        }
        isAttached = false;
        startupAttachmentGeneration++;
        envelope.Retire.TrySetResult();
        envelope.Cancellation.Cancel();
    }

    private async Task RetireAttachmentAsync(AttachmentEnvelope envelope)
    {
        var prior = currentAttachmentMember.Value;
        var invocation = new InvocationMarker<MainWindow>(this);
        currentAttachmentMember.Value = invocation;
        Exception? first = null;
        void Attempt(Action action) { try { action(); } catch (Exception error) { first ??= error; } }
        try
        {
            // Refuse further deferred visual children before joining the exact
            // Loaded/layout and bounded native-rebind flights. Neither is an
            // Action-shaped proxy for an async producer.
            envelope.DeferredUiClosed = true;
            Attempt(() => RetireMcpHelperDraftInputBinding(envelope));
            envelope.PendingCancelledClose = null;
            try { await envelope.LoadedLayout; } catch (Exception error) { first ??= error; }
            try { await envelope.NativeRebind; } catch (Exception error) { first ??= error; }
            first ??= envelope.DeferredUiFailure;
            // This envelope owns the actual detach cleanup. A never-started
            // newer generation cannot clear the old generation's native state.
            if (envelope.NativeAttached)
            {
                nativeLanguageHostClosing = true;
                Attempt(() => RetireNativeLanguageControls(envelope.Generation));
                Attempt(RetireMailPrimaryObservation);
                Attempt(() => RetireHostVisibilityObservation(new object()));
                Attempt(() => envelope.Owner?.SuspendUndoSendPresentations());
                Attempt(DetachSystemPresentationPreferencesHost);
                if (envelope.HostWindow is { } host)
                {
                    Attempt(() => host.Activated -= OnSystemPreferencesHostActivated);
                    Attempt(() => host.Deactivated -= OnUndoSendHostDeactivated);
                    Attempt(() => host.Closing -= OnUndoSendHostClosing);
                    if (ReferenceEquals(undoSendHostWindow, host)) undoSendHostWindow = null;
                }
                Attempt(InvalidateMailListViewport);
                overlayReturnFocus = null;
            }
            Attempt(envelope.Cancellation.Cancel);
            try { await envelope.Startup; } catch (Exception error) { first ??= error; }
            // Keep the exact VM and sink alive through partial-result finally.
            if (envelope.Bound && backgroundSyncRuntime is not null)
                try { await backgroundSyncRuntime.StopAsync(CancellationToken.None); }
                catch (Exception error) { first ??= error; }
            if (envelope.Bound && envelope.Owner is { } owner)
            {
                Attempt(RetireSettingsBackupDestinationView);
                Attempt(() => owner.PropertyChanged -= OnViewModelPropertyChanged);
                Attempt(() => owner.MailListTransitionStarting -= OnMailListTransitionStarting);
                Attempt(() => owner.MailListTransitionCompleted -= OnMailListTransitionCompleted);
                Attempt(() => owner.OriginalMoveReturnToListCapture -= OnOriginalMoveReturnToListCapture);
                Attempt(() => owner.MailImportSourcePickerRequested -= OnMailImportSourcePickerRequested);
                Attempt(() => owner.LocalModelFilePickerRequested -= OnLocalModelFilePickerRequested);
                Attempt(() => owner.PreparedDraftPrivateCopyRequested -= OnPreparedDraftPrivateCopyRequested);
                Attempt(() => owner.BackupFolderPickerRequested -= OnBackupFolderPickerRequested);
                Attempt(() => owner.QuitApplicationRequested -= OnQuitApplicationRequested);
                if (ReferenceEquals(backgroundRuntimeViewModel, owner)) backgroundRuntimeViewModel = null;
                if (backgroundSyncRuntime is BackgroundSyncRuntime actualRuntime)
                    Attempt(() => actualRuntime.ReleaseCycleConsumer(envelope));
            }
            Attempt(envelope.Cancellation.Dispose);
            if (ReferenceEquals(currentAttachment, envelope))
            {
                currentAttachment = null;
                isAttached = false;
            }
            if (first is null && ReferenceEquals(retiringAttachment, envelope)) retiringAttachment = null;
        }
        finally { invocation.End(); currentAttachmentMember.Value = prior; }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    private void SuspendUndoSendPresentations() =>
        (DataContext as MainWindowViewModel)?.SuspendUndoSendPresentations();

    private void OnUndoSendHostDeactivated(object? sender, EventArgs args)
    {
        SuspendUndoSendPresentations();
        if (ReferenceEquals(sender, undoSendHostWindow)) RefreshSystemPresentationPreferencesHost();
    }

    private void OnUndoSendHostClosing(object? sender, WindowClosingEventArgs args)
    {
        var envelope = currentAttachment;
        if (envelope?.Owner is not { } owner || envelope.DeferredUiClosed ||
            sender is not Window host || !ReferenceEquals(envelope.HostWindow, host) ||
            !ReferenceEquals(DataContext, owner)) return;
        var prior = currentAttachmentMember.Value;
        var invocation = new InvocationMarker<MainWindow>(this);
        currentAttachmentMember.Value = invocation;
        try
        {
            owner.SuspendUndoSendPresentations();
            if (!OperatingSystem.IsMacOS()) return;
            nativeLanguageHostClosing = true;
            RetireNativeLanguageControls(envelope.Generation);
            RetireMailPrimaryObservation();
            // One bounded visual-rebind flight per retained generation. Repeated
            // close signals update its visual intent; no health/result facts are
            // coalesced. The real Loaded Action Task remains an awaited child.
            envelope.PendingCancelledClose = args;
            if (!envelope.NativeRebind.IsCompleted) return;
            var begin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            envelope.NativeRebind = RunCancelledCloseRebindAsync(begin.Task, envelope, owner, host);
            begin.TrySetResult();
            _ = ObserveNativeRebindAsync(envelope.NativeRebind);
        }
        catch (Exception error)
        {
            envelope.DeferredUiFailure ??= error;
            AppStartupTrace.WriteException("Window-close native work remains held", error);
        }
        finally { invocation.End(); currentAttachmentMember.Value = prior; }
    }

    private static async Task ObserveNativeRebindAsync(Task actual)
    {
        try { await actual; }
        catch (Exception error) { AppStartupTrace.WriteException("Cancelled-close native rebind remains held", error); }
    }

    private async Task RunCancelledCloseRebindAsync(Task begin, AttachmentEnvelope envelope,
        MainWindowViewModel owner, Window host)
    {
        await begin.ConfigureAwait(false);
        await MainWindowViewModel.InvokeTapalLiveUiTaskAsync(Dispatcher.UIThread,
            () => RunCancelledCloseRebindOnUiAsync(envelope, owner, host)).ConfigureAwait(false);
    }

    private async Task RunCancelledCloseRebindOnUiAsync(AttachmentEnvelope envelope,
        MainWindowViewModel owner, Window host)
    {
        var prior = currentAttachmentMember.Value;
        var invocation = new InvocationMarker<MainWindow>(this);
        currentAttachmentMember.Value = invocation;
        try
        {
            while (!envelope.DeferredUiClosed && envelope.PendingCancelledClose is not null)
            {
                Task receipt;
                var unknown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    receipt = Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var args = envelope.PendingCancelledClose;
                        envelope.PendingCancelledClose = null;
                        if (args is null || !args.Cancel || envelope.DeferredUiClosed || backgroundSyncRestartBlocked ||
                            !isAttached || !ReferenceEquals(currentAttachment, envelope) ||
                            envelope.Generation != startupAttachmentGeneration || !ReferenceEquals(envelope.Owner, owner) ||
                            !ReferenceEquals(DataContext, owner) || !ReferenceEquals(envelope.HostWindow, host) ||
                            !ReferenceEquals(TopLevel.GetTopLevel(this), host)) return;
                        nativeLanguageHostClosing = false;
                        MacNativeAccessibilityBridge.TryBindLocalizationHost(this, owner, envelope.Generation);
                        ArmResponsiveLayoutRefresh();
                        InvalidateArrange();
                    }, DispatcherPriority.Loaded).GetTask();
                }
                catch (Exception error)
                {
                    envelope.DeferredUiFailure ??= error;
                    try { AppStartupTrace.WriteException("Native rebind scheduling receipt is unconfirmed", error); }
                    catch (Exception reporting) { envelope.DeferredUiReportingFailure ??= reporting; }
                    // Insertion can precede scheduler failure. The generation
                    // stays held; this promise never claims unknown work ended.
                    await unknown.Task;
                    throw;
                }
                await receipt;
            }
        }
        catch (Exception error) { envelope.DeferredUiFailure ??= error; throw; }
        finally { invocation.End(); currentAttachmentMember.Value = prior; }
    }

    private void OnUndoSendHostVisibilityChanged(object? sender, EventArgs args)
    {
        if (!IsVisible || !IsEffectivelyVisible || hostVisibilityTopLevel is { IsVisible: false }) SuspendUndoSendPresentations();
        RefreshSystemPresentationPreferencesHost();
        MacNativeAccessibilityBridge.QueueLocalizationHostRefresh(this, startupAttachmentGeneration);
    }

    private void OnUndoSendHostPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == IsVisibleProperty)
        {
            RefreshCurrentFilesHostPresentation();
            OnUndoSendHostVisibilityChanged(this, EventArgs.Empty);
            if (hostVisibilityTopLevel is { } host && hostVisibilityOwner is { } owner)
                QueueHostVisibilityRefresh(host, owner, hostVisibilityAttachment, hostVisibilityGeneration);
        }

        if (args.Property == IsEffectivelyEnabledProperty && !IsEffectivelyEnabled)
            SuspendUndoSendPresentations();
        if (args.Property == DataContextProperty)
        {
            // Revoke a selected-row action's host witness even if DataContext
            // changes A→B→A without detaching this visual tree.
            var inputContext = ++originalMoveHostContextRevision;
            var inputOwner = DataContext as MainWindowViewModel;
            var inputAttachment = startupAttachmentGeneration;
            RetireMcpHelperDraftInputBinding(); // pure revocation before any original callback
            inputOwner?.ObserveMcpHelperDraftInputView(); // pure DATA, never no-view after a failed tail
            RetireNativeLanguageControls();
            RetireMailPrimaryObservation();
            ArmResponsiveLayoutRefresh();
            ObserveHostVisibility();
            RefreshSystemPresentationPreferencesHost();
            if (isAttached && DataContext is MainWindowViewModel owner)
                MacNativeAccessibilityBridge.TryBindLocalizationHost(this, owner, startupAttachmentGeneration);
            // All original retirement/reporting returned. A failure above keeps
            // the helper view observed/unbound and propagates its original FIRST.
            if (inputOwner is not null)
                BindMcpHelperDraftInputs(inputOwner, inputAttachment, inputContext);
        }
        if (args.Property == IsEffectivelyEnabledProperty)
            MacNativeAccessibilityBridge.QueueLocalizationHostRefresh(this, startupAttachmentGeneration);
    }

    private void OnUndoSendNoticeLayoutUpdated(object? sender, EventArgs args)
    {
        RefreshCurrentFilesHostPresentation();
        if (sender is not ScrollViewer notices || !notices.IsEffectivelyVisible ||
            !double.IsFinite(Bounds.Height) || Bounds.Height <= 0) return;

        // A fixed toast-height cap can strand an otherwise usable notice when
        // accessibility fonts or narrow wrapping make one item taller. Grow to
        // that item's measured height, not to the combined height of all sends.
        // The workspace therefore keeps the usual compact footer for normal
        // items; the list still scrolls when several sends are waiting.
        var tallest = notices.GetVisualDescendants().OfType<UndoSendNotice>()
            .Select(notice => notice.DesiredSize.Height)
            .Where(height => double.IsFinite(height) && height > 0)
            .DefaultIfEmpty(0)
            .Max();
        var recoveryHeight = this.FindControl<Border>("ComposerRecoveryExportFooter") is
            { IsEffectivelyVisible: true } recoveryFooter ? recoveryFooter.DesiredSize.Height : 0;
        var available = Math.Max(0, Bounds.Height - recoveryHeight);
        var desired = Math.Min(available, Math.Max(220, tallest + 2));
        if (Math.Abs(notices.MaxHeight - desired) > 0.5)
            notices.MaxHeight = desired;
        // If even one complete notice is larger than the actual window, keep
        // it scrollable and held. Do not count a clipped Undo/countdown as shown.
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (Dispatcher.UIThread.CheckAccess() && isAttached && ReferenceEquals(sender, DataContext) &&
            args.PropertyName == nameof(MainWindowViewModel.ShellLocalization)) QueueMailPrimaryRefresh();

        if (OperatingSystem.IsMacOS() && Dispatcher.UIThread.CheckAccess() && isAttached && ReferenceEquals(sender, DataContext) &&
            args.PropertyName is nameof(MainWindowViewModel.IsSettingsSection) or
                nameof(MainWindowViewModel.IsSettingsGeneralSection) or nameof(MainWindowViewModel.ShellLocalization) or
                nameof(MainWindowViewModel.CanChangeInterfaceLanguage))
        {
            ArmResponsiveLayoutRefresh();
            MacNativeAccessibilityBridge.QueueLocalizationHostRefresh(this, startupAttachmentGeneration);
        }
        if (Dispatcher.UIThread.CheckAccess() && isAttached &&
            args.PropertyName == nameof(MainWindowViewModel.IsAllMailScopeSelected) &&
            sender is MainWindowViewModel { IsAllMailScopeSelected: false } mailViewModel &&
            ReferenceEquals(DataContext, mailViewModel) && pendingMailListSource is null)
            ClearViewportBeforeAllMail();

        if (args.PropertyName is nameof(MainWindowViewModel.IsCommandPaletteOpen) or
            nameof(MainWindowViewModel.IsShortcutOverlayOpen) or
            nameof(MainWindowViewModel.IsSampleWalkthroughVisible) &&
            sender is MainWindowViewModel overlayViewModel)
        {
            UpdateOverlayReturnFocus(
                overlayViewModel,
                sampleWalkthroughClosed: args.PropertyName == nameof(MainWindowViewModel.IsSampleWalkthroughVisible) &&
                    !overlayViewModel.IsSampleWalkthroughVisible);
        }

        if (args.PropertyName == nameof(MainWindowViewModel.IsStartupComplete) &&
            sender is MainWindowViewModel viewModel)
        {
            StartBackgroundRuntimeWhenReady(viewModel);
        }

        if (args.PropertyName is nameof(MainWindowViewModel.IsMailWorkspaceVisible) or
            nameof(MainWindowViewModel.IsPeerChatSection) or
            nameof(MainWindowViewModel.IsPeerChatWorkspaceVisible) or
            nameof(MainWindowViewModel.CanOpenPeerChatWorkspace) or
            nameof(MainWindowViewModel.IsCalendarSection) or
            nameof(MainWindowViewModel.IsCalendarWorkspaceVisible) or
            nameof(MainWindowViewModel.CanOpenCalendarWorkspace) or
            nameof(MainWindowViewModel.IsTasksSection) or
            nameof(MainWindowViewModel.IsTasksWorkspaceVisible) or
            nameof(MainWindowViewModel.CanOpenTasksWorkspace) or
            nameof(MainWindowViewModel.IsJournalSection) or
            nameof(MainWindowViewModel.IsJournalWorkspaceVisible) or
            nameof(MainWindowViewModel.CanOpenJournalWorkspace) or
            nameof(MainWindowViewModel.IsInboxMailLayoutVisible) or
            nameof(MainWindowViewModel.IsExecutiveHomeVisible) or
            nameof(MainWindowViewModel.IsCleanSection) or
            nameof(MainWindowViewModel.IsProvidersSection) or
            nameof(MainWindowViewModel.IsSettingsSection) or
            nameof(MainWindowViewModel.IsSettingsAccountsSection) or
            nameof(MainWindowViewModel.IsCompanionInspectorOpen) or
            nameof(MainWindowViewModel.IsAiInspector))
        {
            if (sender is MainWindowViewModel settingsOwner)
            {
                ObserveSettingsBackupDestinationView(settingsOwner);
            }

            ArmResponsiveLayoutRefresh();
        }
    }

    private void UpdateOverlayReturnFocus(
        MainWindowViewModel viewModel,
        bool sampleWalkthroughClosed = false)
    {
        if (viewModel.IsCommandPaletteOpen || viewModel.IsShortcutOverlayOpen ||
            viewModel.IsSampleWalkthroughVisible)
        {
            if (overlayReturnFocus is null &&
                TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is InputElement focused)
            {
                overlayReturnFocus = new WeakReference<InputElement>(focused);
            }

            return;
        }

        var previousFocus = overlayReturnFocus;
        overlayReturnFocus = null;
        // Deferred overlays detach the focused child. Let destination controls focus first.
        Dispatcher.UIThread.Post(() =>
        {
            if (!isAttached || !ReferenceEquals(DataContext, viewModel) ||
                viewModel.IsCommandPaletteOpen || viewModel.IsShortcutOverlayOpen ||
                viewModel.IsSampleWalkthroughVisible)
            {
                return;
            }

            if (!sampleWalkthroughClosed &&
                TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is InputElement current &&
                CanRestoreWorkspaceFocus(current))
            {
                return;
            }

            if (previousFocus?.TryGetTarget(out var previous) is true &&
                CanRestoreWorkspaceFocus(previous))
            {
                previous.Focus(NavigationMethod.Tab);
            }
            else if (sampleWalkthroughClosed &&
                     FindVisualControl<Button>("SampleWalkthroughReplayButton") is { } replay &&
                     CanRestoreWorkspaceFocus(replay))
            {
                replay.Focus(NavigationMethod.Tab);
            }
            else if (sampleWalkthroughClosed &&
                     FindVisualControl<ListBox>("ConversationMessageList") is { } messageList &&
                     CanRestoreWorkspaceFocus(messageList))
            {
                messageList.Focus(NavigationMethod.Tab);
            }
            else
            {
                Focus(NavigationMethod.Tab);
            }
        }, DispatcherPriority.Background);
    }

    private bool CanRestoreWorkspaceFocus(InputElement element) =>
        element.IsEffectivelyVisible && element.IsEffectivelyEnabled &&
        TopLevel.GetTopLevel(element) is not null &&
        (ReferenceEquals(element, this) || this.IsVisualAncestorOf(element));

    private void StartBackgroundRuntimeWhenReady(MainWindowViewModel viewModel)
    {
        if (!backgroundSyncRestartBlocked && isAttached && currentAttachment is { } envelope &&
            !envelope.Retire.Task.IsCompleted && ReferenceEquals(envelope.Owner, viewModel) &&
            envelope.Generation == startupAttachmentGeneration && ReferenceEquals(backgroundRuntimeViewModel, viewModel) &&
            ReferenceEquals(DataContext, viewModel) && viewModel.IsStartupComplete)
        {
            if(backgroundSyncRuntime is BackgroundSyncRuntime actualRuntime &&
                !envelope.OriginalCompletionConsumerBound)
            {
                var notifications=viewModel.OriginalCompletionNotificationOwner;
                if(notifications.UsesOriginalCompletionEvidence)
                {
                    actualRuntime.BindCycleConsumer(envelope,notifications,
                        (OriginalSyncCycleResult result)=>ReceiveBackgroundCycleAsync(envelope,result.AccountHealth,result));
                    envelope.OriginalCompletionConsumerBound=true;
                }
            }
            backgroundSyncRuntime?.Start();
        }
    }

    private Task ReceiveBackgroundCycleAsync(AttachmentEnvelope envelope,
        IReadOnlyDictionary<string, SyncHealth> completedAccountHealth, OriginalSyncCycleResult? completionResult = null)
    {
        OperationAdmission.Reservation reservation;
        var begin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (backgroundRefreshGate)
        {
            if (backgroundRefreshAdmissionClosed || !backgroundRefreshAdmission.TryReserve(out reservation!))
                return Task.FromException(new InvalidOperationException("Background result receipt is held; the worker retains this batch."));
        }
        var actual = RunBackgroundCycleReceiptAsync(begin.Task, envelope, completedAccountHealth,completionResult);
        reservation.Bind(actual);
        begin.TrySetResult();
        return actual;
    }

    private async Task RunBackgroundCycleReceiptAsync(Task begin, AttachmentEnvelope envelope,
        IReadOnlyDictionary<string, SyncHealth> completedAccountHealth, OriginalSyncCycleResult? completionResult)
    {
        await begin.ConfigureAwait(false);
        try
        {
            // Admission closure cannot drop a callback already accepted. Use the
            // captured generation/VM, never whichever DataContext is newest.
            if (envelope.Owner is not { } owner)
                throw new InvalidOperationException("The accepted background result has no captured view-model.");
            if(completionResult is null)
                await owner.RefreshBackgroundSyncStateAsync(completedAccountHealth).ConfigureAwait(false);
            else await owner.RefreshBackgroundSyncWithOriginalCompletionAsync(completionResult).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            lock (backgroundRefreshGate) shutdownBackgroundRefreshFailures.Add(error);
            AppStartupTrace.WriteException("Background sync UI receipt failed; batch retained by worker", error);
            throw;
        }
    }

    public static bool GetFocusWhenTrue(InputElement element) => element.GetValue(FocusWhenTrueProperty);

    public static void SetFocusWhenTrue(InputElement element, bool value) => element.SetValue(FocusWhenTrueProperty, value);

    private void OnMainWindowSizeChanged(object? sender, SizeChangedEventArgs args)
    {
        RefreshResponsiveLayouts(args.NewSize);
        MacNativeAccessibilityBridge.QueueLocalizationHostRefresh(this, startupAttachmentGeneration);
    }

    private void OnMainWindowLayoutUpdated(object? sender, EventArgs args)
    {
        if (DataContext is MainWindowViewModel settingsOwner && isAttached)
        {
            ObserveSettingsBackupDestinationView(settingsOwner);
        }

        if (OperatingSystem.IsMacOS() && DataContext is MainWindowViewModel languageOwner && isAttached &&
            languageOwner.IsMailWorkspaceVisible)
        {
            ObserveNativeLanguageControls(languageOwner);
            MacNativeAccessibilityBridge.QueueLocalizationHostRefresh(this, startupAttachmentGeneration);
        }
        RefreshMailboxResponsiveLayout();
        var mailWorkspaceIsExpected =
            DataContext is not MainWindowViewModel { IsMailWorkspaceVisible: false };
        var hasRequiredMailbox =
            DataContext is not MainWindowViewModel { IsInboxMailLayoutVisible: true } ||
            responsiveMailboxWorkspace is not null;
        var hasRequiredExecutiveHome =
            DataContext is not MainWindowViewModel { IsExecutiveHomeVisible: true } ||
            responsiveExecutiveHomeLayout is not null;
        var hasRequiredCleaningWorkspace =
            DataContext is not MainWindowViewModel { IsCleanSection: true } ||
            responsiveCleaningWorkspace is not null;
        var hasRequiredProvidersWorkspace =
            DataContext is not MainWindowViewModel { IsProvidersSection: true } ||
            (FindVisualControl<Grid>("ProvidersWorkspace") is { } currentProvidersWorkspace &&
             ReferenceEquals(responsiveProvidersWorkspace, currentProvidersWorkspace));
        var needsNativeLanguageLayout = OperatingSystem.IsMacOS() && isAttached && DataContext is MainWindowViewModel
            { IsMailWorkspaceVisible: true };
        if (!needsNativeLanguageLayout && (!mailWorkspaceIsExpected ||
            (responsiveMailWorkspaceRoot is not null && hasRequiredMailbox &&
             hasRequiredExecutiveHome && hasRequiredCleaningWorkspace &&
             hasRequiredProvidersWorkspace)))
        {
            LayoutUpdated -= OnMainWindowLayoutUpdated;
            isResponsiveLayoutRefreshArmed = false;
        }
    }

    private void ArmResponsiveLayoutRefresh()
    {
        if (isResponsiveLayoutRefreshArmed)
        {
            return;
        }

        isResponsiveLayoutRefreshArmed = true;
        LayoutUpdated += OnMainWindowLayoutUpdated;
    }

    private void RefreshResponsiveLayouts(Size viewportSize)
    {
        RefreshOnboardingResponsiveLayout(viewportSize.Width);
        RefreshMailboxResponsiveLayout();
    }

    private void RefreshOnboardingResponsiveLayout(double viewportWidth)
    {
        if (viewportWidth <= 0)
        {
            return;
        }

        var useCompactLayout = viewportWidth < CompactOnboardingBreakpoint;
        if (usesCompactOnboardingLayout == useCompactLayout)
        {
            return;
        }

        var workspace = this.FindControl<Grid>("OnboardingWorkspace");
        if (workspace is null)
        {
            return;
        }

        usesCompactOnboardingLayout = useCompactLayout;
        ApplyOnboardingGridLayout(workspace, useCompactLayout);
        AppStartupTrace.Write(
            $"Onboarding viewport: width={viewportWidth:0.##}; compact={useCompactLayout}.");
        if (useCompactLayout)
        {
            if (!workspace.Classes.Contains("CompactViewport"))
            {
                workspace.Classes.Add("CompactViewport");
            }

            return;
        }

        workspace.Classes.Remove("CompactViewport");
    }

    private static void ApplyOnboardingGridLayout(Grid workspace, bool useCompactLayout)
    {
        workspace.ColumnDefinitions = new ColumnDefinitions("*");

        ApplyOnboardingServerGridLayout(
            workspace,
            "IncomingServerGrid",
            "IncomingServerHostField",
            "IncomingServerPortField",
            "IncomingServerSecurityField",
            useCompactLayout);
        ApplyOnboardingServerGridLayout(
            workspace,
            "OutgoingServerGrid",
            "OutgoingServerHostField",
            "OutgoingServerPortField",
            "OutgoingServerSecurityField",
            useCompactLayout);
    }

    private static void ApplyOnboardingServerGridLayout(
        Grid workspace,
        string gridName,
        string hostFieldName,
        string portFieldName,
        string securityFieldName,
        bool useCompactLayout)
    {
        var grid = workspace.FindControl<Grid>(gridName);
        var hostField = workspace.FindControl<Control>(hostFieldName);
        var portField = workspace.FindControl<Control>(portFieldName);
        var securityField = workspace.FindControl<Control>(securityFieldName);
        if (grid is null || hostField is null || portField is null || securityField is null)
        {
            return;
        }

        grid.ColumnDefinitions = new ColumnDefinitions(useCompactLayout ? "*,*" : "*,74,128");
        grid.RowDefinitions = new RowDefinitions(useCompactLayout ? "Auto,Auto" : "Auto");
        grid.RowSpacing = useCompactLayout ? 8 : 0;

        Grid.SetColumn(hostField, 0);
        Grid.SetRow(hostField, 0);
        Grid.SetColumnSpan(hostField, useCompactLayout ? 2 : 1);

        Grid.SetColumn(portField, useCompactLayout ? 0 : 1);
        Grid.SetRow(portField, useCompactLayout ? 1 : 0);
        Grid.SetColumnSpan(portField, 1);

        Grid.SetColumn(securityField, useCompactLayout ? 1 : 2);
        Grid.SetRow(securityField, useCompactLayout ? 1 : 0);
        Grid.SetColumnSpan(securityField, 1);
    }

    private void RefreshMailboxResponsiveLayout()
    {
        if (!isAttached || nativeLanguageHostClosing) return;
        var mailWorkspaceRoot = FindVisualControl<Grid>("MailWorkspaceRoot");
        if (mailWorkspaceRoot is null || !ReferenceEquals(mailWorkspaceRoot.DataContext, DataContext)) return;
        var primaryChanged = !ReferenceEquals(responsiveMailWorkspaceRoot, mailWorkspaceRoot);
        ObserveMailPrimary(mailWorkspaceRoot);
        RefreshCommunicationNavigation(mailWorkspaceRoot);
        var spatialShell = FindVisualControl<InnvtSpatialShell>("SpatialShell");
        var viewportSize = spatialShell is { Bounds: { Width: > 0, Height: > 0 } }
            ? spatialShell.Bounds.Size
            : (Bounds is { Width: > 0, Height: > 0 } ? Bounds.Size : mailWorkspaceRoot.Bounds.Size);
        var viewportWidth = viewportSize.Width;
        if (!double.IsFinite(viewportWidth) || !double.IsFinite(viewportSize.Height) ||
            viewportWidth <= 0 || viewportSize.Height <= 0) return;

        var mailboxWorkspace = FindVisualControl<Grid>("MailboxWorkspace");
        var executiveHomeLayout = FindVisualControl<Grid>("ExecutiveHomeLayout");
        var cleaningWorkspace = FindVisualControl<Grid>("CleaningWorkspace");
        var providersWorkspace = FindVisualControl<Grid>("ProvidersWorkspace");
        var settingsWorkspace = FindVisualControl<Grid>("SettingsWorkspace");
        var auditWorkspace = FindVisualControl<Grid>("AuditWorkspace");
        var layoutMode = spatialShell is not null && spatialShell.IsCompactLayout
            ? MailboxLayoutMode.Compact
            : ResolveMailboxLayoutMode(viewportSize);
        var useNarrowTabletReaderLayout =
            layoutMode == MailboxLayoutMode.Tablet && viewportWidth < NarrowTabletReaderBreakpoint;
        var globalLayoutNeedsRefresh =
            mailboxLayoutMode != layoutMode ||
            usesNarrowTabletReaderLayout != useNarrowTabletReaderLayout ||
            primaryChanged;
        var mailboxLayoutNeedsRefresh =
            mailboxWorkspace is not null &&
            !ReferenceEquals(responsiveMailboxWorkspace, mailboxWorkspace);
        var executiveHomeLayoutNeedsRefresh =
            executiveHomeLayout is not null &&
            !ReferenceEquals(responsiveExecutiveHomeLayout, executiveHomeLayout);
        var cleaningLayoutNeedsRefresh =
            cleaningWorkspace is not null &&
            !ReferenceEquals(responsiveCleaningWorkspace, cleaningWorkspace);
        var providersLayoutNeedsRefresh =
            providersWorkspace is not null &&
            !ReferenceEquals(responsiveProvidersWorkspace, providersWorkspace);
        var settingsLayoutNeedsRefresh =
            settingsWorkspace is not null &&
            !ReferenceEquals(responsiveSettingsWorkspace, settingsWorkspace);
        var auditLayoutNeedsRefresh =
            auditWorkspace is not null &&
            !ReferenceEquals(responsiveAuditWorkspace, auditWorkspace);
        var isCompanionOpen = DataContext is MainWindowViewModel currentVm && currentVm.IsCompanionInspectorOpen;
        if (!globalLayoutNeedsRefresh &&
            !mailboxLayoutNeedsRefresh &&
            !executiveHomeLayoutNeedsRefresh &&
            !cleaningLayoutNeedsRefresh &&
            !providersLayoutNeedsRefresh &&
            !settingsLayoutNeedsRefresh &&
            !auditLayoutNeedsRefresh)
        {
            ConstrainCompactCommandBar(mailWorkspaceRoot, layoutMode, viewportWidth);
            ApplyCompanionInspectorLayout(mailWorkspaceRoot, layoutMode == MailboxLayoutMode.Compact, isCompanionOpen);
            return;
        }

        mailboxLayoutMode = layoutMode;
        usesNarrowTabletReaderLayout = useNarrowTabletReaderLayout;
        responsiveMailboxWorkspace = mailboxWorkspace;
        responsiveExecutiveHomeLayout = executiveHomeLayout;
        responsiveCleaningWorkspace = cleaningWorkspace;
        responsiveSettingsWorkspace = settingsWorkspace;
        responsiveAuditWorkspace = auditWorkspace;
        SetClass(mailWorkspaceRoot, "CompactViewport", layoutMode == MailboxLayoutMode.Compact);
        SetClass(mailWorkspaceRoot, "TabletViewport", layoutMode == MailboxLayoutMode.Tablet);
        SetClass(mailWorkspaceRoot, "NarrowTabletViewport", useNarrowTabletReaderLayout);
        ApplyGlobalCommandBarLayout(mailWorkspaceRoot, layoutMode, viewportWidth, isCompanionOpen);

        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.IsCompactMailboxLayout = layoutMode == MailboxLayoutMode.Compact;
            viewModel.IsTabletMailboxLayout = layoutMode == MailboxLayoutMode.Tablet;
        }

        if (mailboxWorkspace is not null)
        {
            ApplyMailboxGridLayout(mailboxWorkspace, layoutMode, useNarrowTabletReaderLayout);
        }

        if (executiveHomeLayout is not null)
        {
            ApplyExecutiveHomeGridLayout(
                executiveHomeLayout,
                layoutMode == MailboxLayoutMode.Compact);
        }

        if (cleaningWorkspace is not null)
        {
            ApplyCleaningGridLayout(cleaningWorkspace, layoutMode);
        }

        if (providersWorkspace is not null)
        {
            responsiveProvidersWorkspace = ApplyProvidersGridLayout(
                providersWorkspace,
                layoutMode == MailboxLayoutMode.Compact)
                    ? providersWorkspace
                    : null;
        }

        if (settingsWorkspace is not null)
        {
            ApplySettingsGridLayout(settingsWorkspace, layoutMode == MailboxLayoutMode.Compact);
        }

        if (auditWorkspace is not null)
        {
            ApplyAuditGridLayout(auditWorkspace, layoutMode == MailboxLayoutMode.Compact);
        }

        AppStartupTrace.Write(
            $"Mailbox viewport: width={viewportWidth:0.##}; height={viewportSize.Height:0.##}; mode={layoutMode}.");
    }

    private static MailboxLayoutMode ResolveMailboxLayoutMode(Size viewportSize)
    {
        var hasCompactHeight =
            viewportSize.Height > 0 && viewportSize.Height < CompactMailboxHeightBreakpoint;
        if (viewportSize.Width < CompactMailboxWidthBreakpoint || hasCompactHeight)
        {
            return MailboxLayoutMode.Compact;
        }

        var isNativeMobilePlatform = OperatingSystem.IsAndroid() || OperatingSystem.IsIOS();
        return isNativeMobilePlatform || viewportSize.Width < TabletMailboxWidthBreakpoint
            ? MailboxLayoutMode.Tablet
            : MailboxLayoutMode.Desktop;
    }

    private static void ApplyExecutiveHomeGridLayout(Grid homeLayout, bool useCompactLayout)
    {
        homeLayout.ColumnDefinitions = new ColumnDefinitions(useCompactLayout ? "*" : "1.08*,0.92*");
        homeLayout.RowDefinitions = new RowDefinitions(useCompactLayout ? "Auto,Auto" : "Auto");
        homeLayout.ColumnSpacing = useCompactLayout ? 0 : 12;
        homeLayout.RowSpacing = useCompactLayout ? 10 : 0;
        homeLayout.Margin = useCompactLayout
            ? new Thickness(10, 10, 10, 8)
            : new Thickness(20, 20, 20, 12);
        homeLayout.VerticalAlignment = useCompactLayout
            ? VerticalAlignment.Top
            : VerticalAlignment.Center;

        var outcomeCard = FindVisualControl<Border>(homeLayout, "ExecutiveHomeOutcomeCard");
        var actions = FindVisualControl<StackPanel>(homeLayout, "ExecutiveHomeActions");
        var pathGrid = FindVisualControl<Grid>(homeLayout, "ExecutiveHomePathGrid");
        var pathStepTwo = FindVisualControl<Border>(homeLayout, "ExecutiveHomePathStepTwo");
        var pathStepThree = FindVisualControl<Border>(homeLayout, "ExecutiveHomePathStepThree");
        if (outcomeCard is null || actions is null || pathGrid is null ||
            pathStepTwo is null || pathStepThree is null)
        {
            return;
        }

        Grid.SetColumn(outcomeCard, useCompactLayout ? 0 : 1);
        Grid.SetRow(outcomeCard, useCompactLayout ? 1 : 0);
        actions.Orientation = useCompactLayout ? Orientation.Vertical : Orientation.Horizontal;
        pathGrid.ColumnDefinitions = new ColumnDefinitions(useCompactLayout ? "*" : "*,*,*");
        pathGrid.RowDefinitions = new RowDefinitions(useCompactLayout ? "Auto,Auto,Auto" : "Auto");
        Grid.SetColumn(pathStepTwo, useCompactLayout ? 0 : 1);
        Grid.SetRow(pathStepTwo, useCompactLayout ? 1 : 0);
        Grid.SetColumn(pathStepThree, useCompactLayout ? 0 : 2);
        Grid.SetRow(pathStepThree, useCompactLayout ? 2 : 0);
    }

    private static void ApplyGlobalCommandBarLayout(
        Grid mailWorkspaceRoot,
        MailboxLayoutMode layoutMode,
        double viewportWidth,
        bool isCompanionOpen)
    {
        var useCompactLayout = layoutMode == MailboxLayoutMode.Compact;
        mailWorkspaceRoot.ColumnDefinitions =
            new ColumnDefinitions(useCompactLayout ? "*,0,0,0" : "*,Auto,Auto,Auto");

        ConstrainCompactCommandBar(mailWorkspaceRoot, layoutMode, viewportWidth);
        ApplyCompanionInspectorLayout(mailWorkspaceRoot, useCompactLayout, isCompanionOpen);

        var statusBarLayout = FindVisualControl<Grid>(mailWorkspaceRoot, "StatusBarLayout");

        if (statusBarLayout is not null)
        {
            statusBarLayout.ColumnDefinitions =
                new ColumnDefinitions(useCompactLayout ? "0,*,0,Auto" : "Auto,*,Auto,Auto");
        }
    }

    private static void ConstrainCompactCommandBar(
        Grid mailWorkspaceRoot,
        MailboxLayoutMode layoutMode,
        double viewportWidth)
    {
        var compactCommandBar =
            FindVisualControl<Grid>(mailWorkspaceRoot, "CompactGlobalCommandBarLayout");
        if (compactCommandBar is null)
        {
            return;
        }

        if (layoutMode != MailboxLayoutMode.Compact)
        {
            compactCommandBar.Width = double.NaN;
            compactCommandBar.MaxWidth = double.PositiveInfinity;
            var contextRail = FindVisualControl<Border>(mailWorkspaceRoot, "ContextRailPane");
            if (contextRail is not null)
            {
                Grid.SetColumn(contextRail, 2);
            }
            return;
        }

        var availableWidth = Math.Max(0, viewportWidth - CompactCommandBarHorizontalInset);
        compactCommandBar.Width = availableWidth;
        compactCommandBar.MaxWidth = availableWidth;

        var compactContextRail = FindVisualControl<Border>(mailWorkspaceRoot, "ContextRailPane");
        if (compactContextRail is not null)
        {
            Grid.SetColumn(compactContextRail, 0);
        }
    }

    private static void ApplyCompanionInspectorLayout(
        Grid mailWorkspaceRoot,
        bool useCompactLayout,
        bool isCompanionOpen)
    {
        var companionInspector = FindVisualControl<DeferredContentControl>(
            mailWorkspaceRoot,
            "CompanionInspectorPane");
        if (companionInspector is not null)
        {
            Grid.SetColumn(companionInspector, useCompactLayout ? 0 : 1);
            companionInspector.Margin = useCompactLayout
                ? new Thickness(0, 0, 0, 70)
                : new Thickness(0);
        }

        var companionCard = FindVisualControl<Border>(mailWorkspaceRoot, "CompanionInspectorCard");
        if (companionCard is not null)
        {
            companionCard.MaxWidth = useCompactLayout ? double.PositiveInfinity : 380d;
            companionCard.Margin = useCompactLayout
                ? new Thickness(0)
                : new Thickness(0, 8, 8, 8);
        }

        var mailboxWorkspace = FindVisualControl<Grid>(mailWorkspaceRoot, "MailboxWorkspace");
        if (mailboxWorkspace is not null)
        {
            var coverMailboxOnCompact = useCompactLayout && isCompanionOpen;
            mailboxWorkspace.Opacity = coverMailboxOnCompact ? 0d : 1d;
            mailboxWorkspace.IsHitTestVisible = !coverMailboxOnCompact;
        }
    }

    private static void ApplyMailboxGridLayout(
        Grid mailboxWorkspace,
        MailboxLayoutMode layoutMode,
        bool useNarrowTabletReaderLayout)
    {
        var useCompactLayout = layoutMode == MailboxLayoutMode.Compact;
        var splitGrid = FindVisualControl<Grid>(mailboxWorkspace, "SpatialMailSplitGrid");
        var listPane = FindVisualControl<Border>(mailboxWorkspace, "ConversationListPane");
        var contentWorkspace = FindVisualControl<Border>(mailboxWorkspace, "ContentWorkspacePane");
        if (splitGrid is not null)
        {
            splitGrid.ColumnDefinitions = new ColumnDefinitions(useCompactLayout ? "*" : "5*,7*");
            splitGrid.ColumnSpacing = useCompactLayout ? 0 : 12;
            if (listPane is not null)
            {
                Grid.SetColumn(listPane, 0);
                listPane.Margin = useCompactLayout ? new Thickness(0, 0, 0, 70) : new Thickness(0);
            }

            if (contentWorkspace is not null)
            {
                Grid.SetColumn(contentWorkspace, useCompactLayout ? 0 : 1);
                contentWorkspace.Margin = useCompactLayout ? new Thickness(0, 0, 0, 70) : new Thickness(0);
            }
        }
        else
        {
            mailboxWorkspace.ColumnDefinitions =
                new ColumnDefinitions(layoutMode switch
                {
                    MailboxLayoutMode.Compact => "0,0,*,0,0",
                    MailboxLayoutMode.Tablet => "0,0,Auto,Auto,*",
                    _ => "Auto,Auto,Auto,Auto,*"
                });
            if (contentWorkspace is not null)
            {
                Grid.SetColumn(contentWorkspace, useCompactLayout ? 2 : 4);
            }
        }

        var readerHeader = FindVisualControl<Grid>(mailboxWorkspace, "ReaderHeaderLayout");
        var readerSender = FindVisualControl<StackPanel>(mailboxWorkspace, "ReaderSenderSummary");
        var readerMetadata = FindVisualControl<StackPanel>(mailboxWorkspace, "ReaderMetadata");
        var readerActions = FindVisualControl<ScrollViewer>(mailboxWorkspace, "ReaderActionScroller");

        if (readerHeader is null || readerSender is null || readerMetadata is null || readerActions is null)
        {
            return;
        }

        readerHeader.ColumnDefinitions = new ColumnDefinitions(
            useCompactLayout
                ? "*,Auto"
                : useNarrowTabletReaderLayout
                    ? "44,*"
                    : "44,*,Auto");
        readerHeader.RowDefinitions = new RowDefinitions(
            useNarrowTabletReaderLayout ? "Auto,Auto,Auto" : "Auto,Auto");

        Grid.SetRow(readerSender, 0);
        Grid.SetColumn(readerSender, useCompactLayout ? 0 : 1);

        Grid.SetRow(readerMetadata, useNarrowTabletReaderLayout ? 1 : 0);
        Grid.SetColumn(
            readerMetadata,
            useCompactLayout ? 1 : useNarrowTabletReaderLayout ? 1 : 2);
        readerMetadata.HorizontalAlignment =
            useNarrowTabletReaderLayout ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Right;

        Grid.SetRow(readerActions, useNarrowTabletReaderLayout ? 2 : 1);
        Grid.SetColumn(readerActions, useCompactLayout ? 0 : 1);
        Grid.SetColumnSpan(readerActions, useNarrowTabletReaderLayout ? 1 : 2);
    }

    private static bool ApplyProvidersGridLayout(Grid providersWorkspace, bool useCompactLayout)
    {
        providersWorkspace.ColumnDefinitions =
            new ColumnDefinitions(useCompactLayout ? "*" : "260,8,*");
        providersWorkspace.RowDefinitions =
            new RowDefinitions(useCompactLayout ? "Auto,*" : "*");
        SetClass(providersWorkspace, "CompactViewport", useCompactLayout);

        var navigationPane = FindVisualControl<Border>(providersWorkspace, "ProviderNavigationPane");
        var splitter = FindVisualControl<GridSplitter>(providersWorkspace, "ProviderSplitter");
        var contentPane = FindVisualControl<Border>(providersWorkspace, "ProviderContentPane");
        var serviceDetailGrid = FindVisualControl<Grid>(providersWorkspace, "ProviderServiceDetailGrid");
        var selectedDetailPane = FindVisualControl<Border>(providersWorkspace, "ProviderSelectedDetailPane");
        if (navigationPane is null || splitter is null || contentPane is null ||
            serviceDetailGrid is null || selectedDetailPane is null)
        {
            return false;
        }

        Grid.SetRow(navigationPane, 0);
        Grid.SetColumn(navigationPane, 0);
        Grid.SetRow(contentPane, useCompactLayout ? 1 : 0);
        Grid.SetColumn(contentPane, useCompactLayout ? 0 : 2);
        splitter.IsVisible = !useCompactLayout;

        serviceDetailGrid.ColumnDefinitions =
            new ColumnDefinitions(useCompactLayout ? "*" : "4*,5*");
        serviceDetailGrid.RowDefinitions =
            new RowDefinitions(useCompactLayout ? "Auto,Auto" : "Auto");
        serviceDetailGrid.ColumnSpacing = useCompactLayout ? 0 : 18;
        serviceDetailGrid.RowSpacing = useCompactLayout ? 12 : 0;
        Grid.SetRow(selectedDetailPane, useCompactLayout ? 1 : 0);
        Grid.SetColumn(selectedDetailPane, useCompactLayout ? 0 : 1);
        return true;
    }

    private static void ApplySettingsGridLayout(Grid settingsWorkspace, bool useCompactLayout)
    {
        settingsWorkspace.ColumnDefinitions =
            new ColumnDefinitions(useCompactLayout ? "*" : "260,8,*");
        settingsWorkspace.RowDefinitions =
            new RowDefinitions(useCompactLayout ? "Auto,*" : "*");
        SetClass(settingsWorkspace, "CompactViewport", useCompactLayout);

        var navigationPane = FindVisualControl<Border>(settingsWorkspace, "SettingsNavigationPane");
        var navigationLayout = FindVisualControl<Grid>(settingsWorkspace, "SettingsNavigationLayout");
        var sectionsLabel = FindVisualControl<TextBlock>(settingsWorkspace, "SettingsSectionsLabel");
        var sectionScroller = FindVisualControl<ScrollViewer>(settingsWorkspace, "SettingsSectionScroller");
        var sectionButtons = FindVisualControl<StackPanel>(settingsWorkspace, "SettingsSectionButtons");
        var splitter = FindVisualControl<GridSplitter>(settingsWorkspace, "SettingsSplitter");
        var sectionPane = FindVisualControl<Border>(settingsWorkspace, "SettingsSectionPane");

        if (navigationPane is null || navigationLayout is null || sectionsLabel is null ||
            sectionScroller is null || sectionButtons is null || splitter is null || sectionPane is null)
        {
            return;
        }

        Grid.SetRow(navigationPane, 0);
        Grid.SetColumn(navigationPane, 0);
        Grid.SetRow(sectionPane, useCompactLayout ? 1 : 0);
        Grid.SetColumn(sectionPane, useCompactLayout ? 0 : 2);
        splitter.IsVisible = !useCompactLayout;

        navigationLayout.RowDefinitions =
            new RowDefinitions(useCompactLayout ? "Auto,0,Auto" : "Auto,Auto,*");
        sectionsLabel.IsVisible = !useCompactLayout;
        // Reserve a separate scrollbar row so compact tabs keep their full pointer/touch area.
        sectionScroller.AllowAutoHide = !useCompactLayout;
        sectionScroller.HorizontalScrollBarVisibility =
            useCompactLayout ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        sectionScroller.VerticalScrollBarVisibility =
            useCompactLayout ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        sectionButtons.Orientation = useCompactLayout ? Orientation.Horizontal : Orientation.Vertical;

        var searchControlsGrid = FindVisualControl<Grid>(settingsWorkspace, "SettingsSearchControlsGrid");
        var searchTextBox = FindVisualControl<TextBox>(settingsWorkspace, "SettingsSearchTextBox");
        var searchActionsPanel = FindVisualControl<WrapPanel>(settingsWorkspace, "SettingsSearchActionsPanel");
        if (searchControlsGrid is not null && searchTextBox is not null && searchActionsPanel is not null)
        {
            searchControlsGrid.ColumnDefinitions =
                new ColumnDefinitions(useCompactLayout ? "*" : "*,Auto");
            searchControlsGrid.RowDefinitions =
                new RowDefinitions(useCompactLayout ? "Auto,Auto" : "Auto");
            searchControlsGrid.ColumnSpacing = useCompactLayout ? 0 : 8;
            searchControlsGrid.RowSpacing = useCompactLayout ? 8 : 0;
            Grid.SetRow(searchTextBox, 0);
            Grid.SetColumn(searchTextBox, 0);
            Grid.SetRow(searchActionsPanel, useCompactLayout ? 1 : 0);
            Grid.SetColumn(searchActionsPanel, useCompactLayout ? 0 : 1);
            searchTextBox.PlaceholderText = useCompactLayout
                ? "Search settings…"
                : "Search settings by goal, scope, or keyword…";
        }
    }

    private static void ApplyAuditGridLayout(Grid auditWorkspace, bool useCompactLayout)
    {
        auditWorkspace.ColumnDefinitions =
            new ColumnDefinitions(useCompactLayout ? "*" : "260,8,*");
        auditWorkspace.RowDefinitions =
            new RowDefinitions(useCompactLayout ? "Auto,*" : "*");
        SetClass(auditWorkspace, "CompactViewport", useCompactLayout);

        var navigationPane = FindVisualControl<Border>(auditWorkspace, "ActivityNavigationPane");
        var splitter = FindVisualControl<GridSplitter>(auditWorkspace, "ActivitySplitter");
        var contentPane = FindVisualControl<Border>(auditWorkspace, "ActivityContentPane");
        var reviewFooter = FindVisualControl<Grid>(auditWorkspace, "ActivityReviewFooter");
        var safetyNote = FindVisualControl<TextBlock>(auditWorkspace, "ActivityReviewSafetyNote");
        if (navigationPane is null || splitter is null || contentPane is null)
        {
            return;
        }

        Grid.SetRow(navigationPane, 0);
        Grid.SetColumn(navigationPane, 0);
        Grid.SetRow(contentPane, useCompactLayout ? 1 : 0);
        Grid.SetColumn(contentPane, useCompactLayout ? 0 : 2);
        splitter.IsVisible = !useCompactLayout;

        if (reviewFooter is not null && safetyNote is not null)
        {
            reviewFooter.ColumnDefinitions =
                new ColumnDefinitions(useCompactLayout ? "*" : "*,*");
            reviewFooter.RowDefinitions =
                new RowDefinitions(useCompactLayout ? "Auto,Auto" : "Auto");
            Grid.SetRow(safetyNote, useCompactLayout ? 1 : 0);
            Grid.SetColumn(safetyNote, useCompactLayout ? 0 : 1);
        }
    }

    private static void ApplyCleaningGridLayout(
        Grid cleaningWorkspace,
        MailboxLayoutMode layoutMode)
    {
        cleaningWorkspace.ColumnDefinitions = new ColumnDefinitions(
            layoutMode switch
            {
                MailboxLayoutMode.Compact => "*,0,0,0,0",
                MailboxLayoutMode.Tablet => "1.08*,0,0,0,0.92*",
                _ => "240,8,*,8,360"
            });
        cleaningWorkspace.RowDefinitions = new RowDefinitions("*");
        SetClass(cleaningWorkspace, "CompactViewport", layoutMode == MailboxLayoutMode.Compact);
        SetClass(cleaningWorkspace, "TabletViewport", layoutMode == MailboxLayoutMode.Tablet);

        var navigationPane = FindVisualControl<Border>(cleaningWorkspace, "CleaningNavigationPane");
        var navigationSplitter = FindVisualControl<GridSplitter>(cleaningWorkspace, "CleaningNavigationSplitter");
        var queuePane = FindVisualControl<Border>(cleaningWorkspace, "CleaningQueuePane");
        var reviewSplitter = FindVisualControl<GridSplitter>(cleaningWorkspace, "CleaningReviewSplitter");
        var reviewPane = FindVisualControl<Border>(cleaningWorkspace, "CleaningReviewPane");
        if (navigationPane is null || navigationSplitter is null || queuePane is null ||
            reviewSplitter is null || reviewPane is null)
        {
            return;
        }

        Grid.SetColumn(navigationPane, 0);
        Grid.SetColumn(queuePane, layoutMode == MailboxLayoutMode.Desktop ? 2 : 0);
        Grid.SetColumn(reviewPane, layoutMode == MailboxLayoutMode.Compact ? 0 : 4);
        navigationSplitter.IsVisible = layoutMode == MailboxLayoutMode.Desktop;
        reviewSplitter.IsVisible = layoutMode == MailboxLayoutMode.Desktop;
    }

    private enum MailboxLayoutMode
    {
        Compact,
        Tablet,
        Desktop
    }

    private T? FindVisualControl<T>(string name)
        where T : Control =>
        FindVisualControl<T>(this, name);

    private static T? FindVisualControl<T>(Control root, string name)
        where T : Control =>
        root.GetVisualDescendants()
            .OfType<T>()
            .FirstOrDefault(control => string.Equals(control.Name, name, StringComparison.Ordinal));

    private static void SetClass(Control control, string className, bool enabled)
    {
        if (enabled)
        {
            if (!control.Classes.Contains(className))
            {
                control.Classes.Add(className);
            }

            return;
        }

        control.Classes.Remove(className);
    }

    private void OnCompactMessageRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel { IsCompactMailboxLayout: true } viewModel)
        {
            return;
        }

        QueueCompactMailboxReaderOpen(viewModel);
    }

    private void OnCompactMessageListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter ||
            DataContext is not MainWindowViewModel { IsCompactMailboxLayout: true } viewModel)
        {
            return;
        }

        e.Handled = true;
        QueueCompactMailboxReaderOpen(viewModel);
    }

    private static void QueueCompactMailboxReaderOpen(MainWindowViewModel viewModel)
    {
        AppStartupTrace.Write("Compact message reader: open queued after input.");
        Dispatcher.UIThread.Post(
            () =>
            {
                TryExecuteCommand(viewModel.OpenCompactMailboxReaderCommand);
                AppStartupTrace.Write("Compact message reader: open command completed.");
            },
            DispatcherPriority.Background);
    }

    private void OnCompactCleaningRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel { IsCompactMailboxLayout: true } viewModel)
        {
            return;
        }

        QueueCompactCleaningReviewOpen(viewModel);
    }

    private void OnCompactCleaningListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter ||
            DataContext is not MainWindowViewModel { IsCompactMailboxLayout: true } viewModel)
        {
            return;
        }

        e.Handled = true;
        QueueCompactCleaningReviewOpen(viewModel);
    }

    private static void QueueCompactCleaningReviewOpen(MainWindowViewModel viewModel)
    {
        AppStartupTrace.Write("Compact cleanup review: open queued after input.");
        Dispatcher.UIThread.Post(
            () =>
            {
                TryExecuteCommand(viewModel.OpenCompactCleaningReviewCommand);
                AppStartupTrace.Write("Compact cleanup review: open command completed.");
            },
            DispatcherPriority.Background);
    }

    private void OnGlobalShortcutKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        if (e.Key == Key.Escape &&
            e.KeyModifiers == KeyModifiers.None &&
            (viewModel.IsCommandPaletteOpen || viewModel.IsShortcutOverlayOpen) &&
            TryExecuteCommand(viewModel.CloseOverlaysCommand))
        {
            e.Handled = true;
            return;
        }

        var handled = e.Key switch
        {
            Key.Delete when !e.Handled && e.KeyModifiers == KeyModifiers.None =>
                TryExecuteOriginalMoveShortcut(e, viewModel, owner => owner.DeleteCommand),
            Key.A when !e.Handled &&
                e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) =>
                TryExecuteOriginalMoveShortcut(e, viewModel, owner => owner.ArchiveCommand),
            Key.J when !e.Handled &&
                e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) =>
                TryExecuteOriginalMoveShortcut(e, viewModel, owner => owner.MoveToJunkCommand),
            Key.M when !e.Handled &&
                e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) =>
                TryExecuteOriginalMoveShortcut(e, viewModel, owner => owner.MoveToSelectedFolderCommand),
            Key.F when e.KeyModifiers == KeyModifiers.Control =>
                TryExecuteCommand(viewModel.FocusGlobalSearchCommand),
            Key.K when e.KeyModifiers == KeyModifiers.Control =>
                TryExecuteCommand(viewModel.OpenCommandPaletteCommand),
            Key.OemQuestion when e.KeyModifiers == KeyModifiers.Control =>
                TryExecuteCommand(viewModel.ToggleShortcutOverlayCommand),
            _ => false
        };

        if (handled)
        {
            e.Handled = true;
        }
    }

    private void OnFirstRunOnboardingShortcutKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || DataContext is not MainWindowViewModel viewModel ||
            !viewModel.IsOnboardingWizardOpen || !viewModel.IsOnboardingSetupStep)
        {
            return;
        }

        // A focused interactive control owns its Return through the same routed event.
        // Background Return and explicit Option-Right keep the original setup shortcut.
        if (e.Key == Key.Return && e.KeyModifiers == KeyModifiers.None &&
            IsFromInteractiveElement(e.Source as Control))
        {
            return;
        }

        var handled = e.Key switch
        {
            Key.Return when e.KeyModifiers == KeyModifiers.None =>
                TryExecuteCommand(viewModel.ConfirmOnboardingShortcutCommand),
            Key.Right when e.KeyModifiers == KeyModifiers.Alt =>
                TryExecuteCommand(viewModel.ConfirmOnboardingShortcutCommand),
            Key.Left when e.KeyModifiers == KeyModifiers.Alt =>
                TryExecuteCommand(viewModel.PreviousOnboardingShortcutCommand),
            Key.S when e.KeyModifiers == KeyModifiers.Alt =>
                TryExecuteCommand(viewModel.SkipCurrentOnboardingShortcutCommand),
            Key.Escape when e.KeyModifiers == KeyModifiers.Shift =>
                TryExecuteCommand(viewModel.SkipAllOnboardingShortcutCommand),
            _ => false
        };

        if (handled)
        {
            e.Handled = true;
        }
    }

    private bool TryExecuteOriginalMoveShortcut(KeyEventArgs key, MainWindowViewModel owner,
        Func<MainWindowViewModel, ICommand> commandSource)
    {
        // The exact routed input enters before the original generated command
        // queries CanExecute or captures a selected-row Move origin. A second
        // key during a held action remains an observable newer request even
        // if its command refuses admission.
        ObserveOriginalMoveHostActionKeyInput();
        var attachment = currentAttachment;
        var generation = startupAttachmentGeneration;
        var context = originalMoveHostContextRevision;
        var spatialShell = FindVisualControl<InnvtSpatialShell>("SpatialShell");
        var shell = FindVisualControl<AdaptiveShell>("MailCommunicationShell");
        var mailRoot = FindVisualControl<Grid>("MailWorkspaceRoot");
        var top = TopLevel.GetTopLevel(this);
        bool OwnsShortcut() => ReferenceEquals(DataContext, owner) &&
            ReferenceEquals(currentAttachment, attachment) &&
            startupAttachmentGeneration == generation &&
            originalMoveHostContextRevision == context &&
            isAttached && top is not null && ReferenceEquals(TopLevel.GetTopLevel(this), top) &&
            mailRoot is not null &&
            ReferenceEquals(FindVisualControl<Grid>("MailWorkspaceRoot"), mailRoot) &&
            ((spatialShell is not null &&
              ReferenceEquals(FindVisualControl<InnvtSpatialShell>("SpatialShell"), spatialShell) &&
              ReferenceEquals(spatialShell.MainContent, mailRoot) &&
              spatialShell.IsEffectivelyVisible && spatialShell.IsEffectivelyEnabled) ||
             (shell is not null &&
              ReferenceEquals(FindVisualControl<AdaptiveShell>("MailCommunicationShell"), shell) &&
              ReferenceEquals(shell.PrimaryContent, mailRoot) &&
              shell.IsEffectivelyVisible && shell.IsEffectivelyEnabled &&
              shell.IsLayoutCurrent && !shell.IsCleanupHeld &&
              !shell.IsAssistantOverlayVisible));
        if (!OwnsShortcut()) return false;
        var command = commandSource(owner);
        if (!command.CanExecute(null) || !OwnsShortcut() ||
            !ReferenceEquals(command, commandSource(owner))) return false;
        originalMoveHandledKeyEvent = new WeakReference<KeyEventArgs>(key);
        command.Execute(null);
        return true;
    }

    private static bool TryExecuteCommand(ICommand command)
    {
        if (!command.CanExecute(null))
        {
            return false;
        }

        command.Execute(null);
        return true;
    }

    private void OnWindowDragRegionPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            !IsWindowDragBackground(e.Source as Control, sender as Control) ||
            IsFromInteractiveElement(e.Source as Control))
        {
            return;
        }

        if (TopLevel.GetTopLevel(this) is Window window)
        {
            e.Handled = true;
            window.BeginMoveDrag(e);
        }
    }

    private void OnPaneResizePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control control ||
            control.Tag is not string target ||
            DataContext is not MainWindowViewModel viewModel ||
            !e.GetCurrentPoint(control).Properties.IsLeftButtonPressed)
        {
            return;
        }

        activePaneResizeHandle = control;
        activePaneResizePointer = e.Pointer;
        activePaneResizeTarget = target;
        activePaneResizeStartX = e.GetPosition(this).X;
        activePaneResizeStartWidth = GetPaneWidth(viewModel, target);
        activePaneResizeLayoutInput = viewModel.CaptureShellLayoutInputForSave();
        e.Pointer.Capture(control);
        e.Handled = true;
    }

    private void OnPaneResizePointerMoved(object? sender, PointerEventArgs e)
    {
        if (sender != activePaneResizeHandle ||
            e.Pointer != activePaneResizePointer ||
            activePaneResizeTarget is null ||
            DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        var delta = e.GetPosition(this).X - activePaneResizeStartX;
        if (activePaneResizeTarget == ContextRailResizeTag)
        {
            delta = -delta;
        }

        var handle = activePaneResizeHandle;
        var pointer = activePaneResizePointer;
        var target = activePaneResizeTarget;
        var input = ResizePane(viewModel, target, activePaneResizeStartWidth + delta);
        if (ReferenceEquals(DataContext, viewModel) && ReferenceEquals(handle, activePaneResizeHandle) &&
            ReferenceEquals(pointer, activePaneResizePointer) && target == activePaneResizeTarget &&
            input is not null && viewModel.IsCurrentShellLayoutInput(input)) activePaneResizeLayoutInput = input;
        e.Handled = true;
    }

    private void OnPaneResizePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender != activePaneResizeHandle || e.Pointer != activePaneResizePointer)
        {
            return;
        }

        e.Pointer.Capture(null);
        CompletePaneResize();
        e.Handled = true;
    }

    private void OnPaneResizePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (sender == activePaneResizeHandle)
        {
            CompletePaneResize();
        }
    }

    private void OnPaneResizeKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not Control { Tag: string target } control || DataContext is not MainWindowViewModel viewModel ||
            e.Key is not (Key.Left or Key.Right)) return;
        var delta = e.Key == Key.Right ? 12 : -12;
        if (target == ContextRailResizeTag) delta = -delta;
        var input = ResizePane(viewModel, target, GetPaneWidth(viewModel, target) + delta);
        if (input is null) { e.Handled = true; return; }
        if (!ReferenceEquals(DataContext, viewModel) || !Equals(control.Tag, target) ||
            !viewModel.IsCurrentShellLayoutInput(input)) return;
        viewModel.StatusText = $"{GetPaneDisplayName(target)} resized";
        if (ReferenceEquals(DataContext, viewModel) && Equals(control.Tag, target) && viewModel.IsCurrentShellLayoutInput(input))
            viewModel.RequestShellLayoutPreferenceSave(input);
        e.Handled = true;
    }

    private void CompletePaneResize()
    {
        var handle = activePaneResizeHandle;
        var pointer = activePaneResizePointer;
        var target = activePaneResizeTarget;
        var input = activePaneResizeLayoutInput;
        try
        {
            if (target is not null && input is not null && DataContext is MainWindowViewModel viewModel &&
                viewModel.IsCurrentShellLayoutInput(input))
            {
                viewModel.StatusText = $"{GetPaneDisplayName(target)} resized";
                if (ReferenceEquals(DataContext, viewModel) && ReferenceEquals(handle, activePaneResizeHandle) &&
                    ReferenceEquals(pointer, activePaneResizePointer) && target == activePaneResizeTarget &&
                    ReferenceEquals(input, activePaneResizeLayoutInput) && viewModel.IsCurrentShellLayoutInput(input))
                    viewModel.RequestShellLayoutPreferenceSave(input);
            }
        }
        finally
        {
            if (ReferenceEquals(handle, activePaneResizeHandle) && ReferenceEquals(pointer, activePaneResizePointer) &&
                target == activePaneResizeTarget && ReferenceEquals(input, activePaneResizeLayoutInput))
            { activePaneResizeHandle = null; activePaneResizePointer = null; activePaneResizeTarget = null; activePaneResizeLayoutInput = null; }
        }
    }

    private static double GetPaneWidth(MainWindowViewModel viewModel, string target) => target switch
    {
        AccountRailResizeTag => viewModel.SidebarPaneWidth,
        ConversationListResizeTag => viewModel.MessageListPaneWidth,
        ContextRailResizeTag => viewModel.RightRailPaneWidth,
        _ => 0
    };

    private static object? ResizePane(MainWindowViewModel viewModel, string target, double width) => target switch
    {
        AccountRailResizeTag => viewModel.ReceiveRequestedShellLayoutWidth(MainWindowViewModel.ShellLayoutPane.Account, width),
        ConversationListResizeTag => viewModel.ReceiveRequestedShellLayoutWidth(MainWindowViewModel.ShellLayoutPane.Conversation, width),
        ContextRailResizeTag => viewModel.ReceiveRequestedShellLayoutWidth(MainWindowViewModel.ShellLayoutPane.Context, width),
        _ => null
    };

    private static string GetPaneDisplayName(string target) => target switch
    {
        AccountRailResizeTag => "Account Rail",
        ConversationListResizeTag => "Conversation List",
        ContextRailResizeTag => "Context Rail",
        _ => "Pane"
    };

    private void ObserveSettingsBackupDestinationView(MainWindowViewModel owner)
    {
        if (!isAttached || nativeLanguageHostClosing || !ReferenceEquals(DataContext, owner))
        {
            return;
        }

        var host = FindVisualControl<DeferredContentControl>("SettingsAccountsDeferredHost");
        var nextView = host?.GetVisualDescendants().OfType<InnvtBackupDestinationSettingsView>().FirstOrDefault();
        if (ReferenceEquals(nextView, attachedBackupDestinationSettingsView))
        {
            return;
        }

        RetireSettingsBackupDestinationView();
        attachedBackupDestinationSettingsView = nextView;
        if (nextView is not null)
        {
            nextView.DestinationChangeRequested += OnSettingsBackupDestinationChangeRequested;
            nextView.ConflictResolutionSelected += OnSettingsBackupConflictResolutionSelected;
            nextView.PropertyChanged += OnSettingsBackupDestinationPropertyChanged;
        }
    }

    private void RetireSettingsBackupDestinationView()
    {
        lastBackupConflictResolutionChoice = null;
        if (attachedBackupDestinationSettingsView is not { } existing)
        {
            return;
        }

        existing.DestinationChangeRequested -= OnSettingsBackupDestinationChangeRequested;
        existing.ConflictResolutionSelected -= OnSettingsBackupConflictResolutionSelected;
        existing.PropertyChanged -= OnSettingsBackupDestinationPropertyChanged;
        attachedBackupDestinationSettingsView = null;
    }

    private async void OnSettingsBackupDestinationChangeRequested(
        object? sender,
        InnvtBackupDestinationChangeRequestedArgs args)
    {
        if (sender is not InnvtBackupDestinationSettingsView view ||
            !isAttached ||
            !ReferenceEquals(sender, attachedBackupDestinationSettingsView) ||
            DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        try
        {
            lastBackupConflictResolutionChoice = null;
            if (!vm.TryValidateBackupDestinationChange(args, out var invalidResult) && invalidResult is not null)
            {
                await vm.ApplyBackupMigrationResultAsync(invalidResult, wasRestoreFromTarget: false, CancellationToken.None);
                return;
            }

            var request = await vm.BuildBackupMigrationRequestAsync(args, CancellationToken.None);
            var result = await view.RunMigrationAsync(vm.BackupMigrationCoordinator, request, CancellationToken.None);
            await vm.ApplyBackupMigrationResultAsync(result, wasRestoreFromTarget: false, CancellationToken.None);
        }
        catch (Exception error)
        {
            AppStartupTrace.WriteException("MainWindow.OnSettingsBackupDestinationChangeRequested failed", error);
        }
    }

    private void OnSettingsBackupConflictResolutionSelected(
        object? sender,
        InnvtBackupTargetConflictResolution resolution)
    {
        if (ReferenceEquals(sender, attachedBackupDestinationSettingsView))
        {
            lastBackupConflictResolutionChoice = resolution;
        }
    }

    private async void OnSettingsBackupDestinationPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property != InnvtBackupDestinationSettingsView.StatusResultProperty ||
            !isAttached ||
            !ReferenceEquals(sender, attachedBackupDestinationSettingsView) ||
            DataContext is not MainWindowViewModel vm ||
            args.NewValue is not InnvtBackupMigrationResult nextResult ||
            ReferenceEquals(nextResult, vm.LastAppliedBackupMigrationResult))
        {
            return;
        }

        var wasRestore = lastBackupConflictResolutionChoice == InnvtBackupTargetConflictResolution.RestoreFromExistingTarget;
        lastBackupConflictResolutionChoice = null;
        try
        {
            await vm.ApplyBackupMigrationResultAsync(nextResult, wasRestoreFromTarget: wasRestore, CancellationToken.None);
        }
        catch (Exception error)
        {
            AppStartupTrace.WriteException("MainWindow.OnSettingsBackupDestinationPropertyChanged failed", error);
        }
    }

    private async void OnBackupFolderPickerRequested(object? sender, EventArgs e)
    {
        if (sender is not MainWindowViewModel viewModel ||
            !isAttached ||
            !ReferenceEquals(DataContext, viewModel))
        {
            return;
        }

        var storageProvider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storageProvider is null)
        {
            return;
        }

        try
        {
            var folders = await storageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Choose Tapal Backup Folder",
                AllowMultiple = false
            });
            if (folders is null || folders.Count == 0 || !ReferenceEquals(DataContext, viewModel))
            {
                return;
            }

            var localPath = folders[0].TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(localPath))
            {
                viewModel.ApplySelectedBackupFolder(localPath);
            }
        }
        catch (Exception error)
        {
            AppStartupTrace.WriteException("MainWindow.OnBackupFolderPickerRequested failed", error);
        }
    }

    private void OnQuitApplicationRequested(object? sender, EventArgs e)
    {
        if (global::Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
            desktop.TryShutdown())
        {
            return;
        }

        if (TopLevel.GetTopLevel(this) is Window window)
        {
            window.Close();
        }
    }

    private void OnComposerBoldClicked(object? sender, RoutedEventArgs e) =>
        ApplyComposerFormattingFromSelection("bold");

    private void OnComposerItalicClicked(object? sender, RoutedEventArgs e) =>
        ApplyComposerFormattingFromSelection("italic");

    private void OnComposerBulletListClicked(object? sender, RoutedEventArgs e) =>
        ApplyComposerFormattingFromSelection("bulleted-list");

    private void OnComposerQuoteBlockClicked(object? sender, RoutedEventArgs e) =>
        ApplyComposerFormattingFromSelection("quote-block");

    private void OnComposerBodyKeyDown(object? sender, KeyEventArgs e)
    {
        var controlShift = KeyModifiers.Control | KeyModifiers.Shift;
        var handled =
            e.Key == Key.B && e.KeyModifiers == KeyModifiers.Control
                ? ApplyComposerFormattingFromSelection("bold")
                : e.Key == Key.I && e.KeyModifiers == KeyModifiers.Control
                    ? ApplyComposerFormattingFromSelection("italic")
                    : e.Key == Key.D8 && e.KeyModifiers == controlShift
                        ? ApplyComposerFormattingFromSelection("bulleted-list")
                        : e.Key == Key.Q && e.KeyModifiers == controlShift &&
                          ApplyComposerFormattingFromSelection("quote-block");

        if (handled)
        {
            e.Handled = true;
        }
    }

    private bool ApplyComposerFormattingFromSelection(string formatKey)
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return false;
        }

        var composerBodyTextBox = this
            .GetVisualDescendants()
            .OfType<TextBox>()
            .FirstOrDefault(control => string.Equals(control.Name, "ComposerBodyTextBox", StringComparison.Ordinal));
        if (composerBodyTextBox is null)
        {
            return false;
        }

        var applied = viewModel.ApplyComposerSelectionFormatting(
            formatKey,
            composerBodyTextBox.SelectionStart,
            composerBodyTextBox.SelectionEnd);
        if (applied)
        {
            composerBodyTextBox.Focus(NavigationMethod.Tab);
        }

        return applied;
    }

    private void OnQuickThemeToggleClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        viewModel.SelectedThemeMode = viewModel.IsDarkSurfaceTheme
            ? ThemeMode.Light
            : ThemeMode.Dark;
        viewModel.IsProfileSwitcherPopoverOpen = false;
    }

    private void OnSidebarProfileChipClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.IsProfileSwitcherPopoverOpen = !viewModel.IsProfileSwitcherPopoverOpen;
        }
    }

    private void OnProfilePopoverActionClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.IsProfileSwitcherPopoverOpen = false;
        }
    }

    private void OnSpatialNavItemSelected(object? sender, SpatialNavSelectedEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.ActivateSpatialNav(e.Item.Id);
        }
    }

    private void OnSpatialCollectionItemSelected(object? sender, SpatialCollectionSelectedEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.ActivateSpatialCollection(e.Item.Id);
        }
    }

    internal static bool IsWindowDragBackground(Control? control, Control? boundary = null)
    {
        for (var current = control; current is not null; current = (current.GetVisualParent() as Control) ?? current.Parent as Control)
        {
            if (string.Equals(current.Tag as string, WindowDragBackgroundTag, StringComparison.Ordinal))
            {
                return true;
            }

            if (ReferenceEquals(current, boundary))
            {
                break;
            }
        }

        return false;
    }

    internal static bool IsFromInteractiveElement(Control? control)
    {
        for (var current = control; current is not null; current = (current.GetVisualParent() as Control) ?? current.Parent as Control)
        {
            if (current is Button or ToggleButton or TextBox or SelectableTextBlock or ComboBox or SelectingItemsControl or
                ScrollBar or GridSplitter or Thumb or Slider or Expander)
            {
                return true;
            }
        }

        return false;
    }
}
