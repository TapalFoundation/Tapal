// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal Foundation contributors.
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Buffers;
using System.Text.Json;
using Tapal.App.Localization;
using Tapal.App.Views;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.ComponentModel;
using System.Collections.Specialized;
using System.Threading;
using System.Windows.Input;
using Avalonia.Threading;
using Avalonia.Controls;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Avalonia.Presentation;
using Innvt.Framework.Platform.Desktop.Presentation.MacOS;
using System.Linq;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Domain;
using Tapal.Mcp;

namespace Tapal.App.Diagnostics;

internal static partial class MacNativeAccessibilityBridge
{
    internal sealed class ManagedRegistrationLifetime
    {
        // This admission belongs to the VM's existing release owner. Its drain
        // is settlement only; it does not prove success or native quiescence.
        internal readonly Innvt.Framework.Core.Lifetime.OperationAdmission Work = new(int.MaxValue);
        private int closed;
        private Exception? firstFailure;
        internal Exception? FirstFailure => Volatile.Read(ref firstFailure);
        internal void RetainFailure(Exception error) => Interlocked.CompareExchange(ref firstFailure, error, null);
        internal bool IsOpen => Volatile.Read(ref closed) == 0;
        internal Task CloseAdmission()
        {
            Volatile.Write(ref closed, 1);
            return Work.CloseAdmission();
        }
    }

    private sealed class NativeManagedRegistration(MainWindowViewModel owner, Window host, IntPtr nativeWindow)
    {
        internal MainWindowViewModel Owner { get; } = owner;
        internal Window OriginalHost { get; } = host;
        internal IntPtr OriginalWindow { get; } = nativeWindow;
        internal MacNativeSurfaceRegistrationBackend? Surface;
        internal NativeSurfaceRetirement? SurfaceReturn;
        internal Task<INativeSurfaceRetirementReceipt>? NativeReturnTask;
        internal DispatcherOperation? NativeTreeRetirementOperation;
        internal DispatcherOperation? NativeContextReleaseOperation;
        internal Exception? NativeTreeTaskAcquisitionFailure;
        internal Exception? NativeReleaseTaskAcquisitionFailure;
        internal bool ManagedCleanupSucceeded;
        internal NativeSurfaceContextReleaseResult? ResourceRelease;
        internal bool NativeActivated;
        internal ManagedRegistrationLifetime Lifetime { get; } = owner.NativeManagedBridgeLifetime;
        internal readonly Innvt.Framework.Avalonia.Presentation.PresentationSubscriptions Primary = new();
        internal readonly Innvt.Framework.Avalonia.Presentation.PresentationSubscriptions Reminder = new();
        internal Exception? ReminderCleanupFailure;
        internal Exception? AcquisitionFailure;
        internal bool Attached;
        // Constructed and consumed only on this original registration's UI thread.
        internal readonly Innvt.Framework.Core.Lifetime.ObservablePublication<object> AccountCloseNotice = new(owner, new object());
        internal Exception? AccountCloseNoticeFailure, AccountCloseNoticeWithdrawalFailure;
    }

    private static NativeManagedRegistration? nativeManagedRegistration;
    private sealed class NativeOnboardingReviewPublication(
        NativeManagedRegistration registration, MainWindowViewModel.NativeOnboardingReviewInput input, string prefix)
    {
        internal NativeManagedRegistration Registration { get; } = registration;
        internal MainWindowViewModel.NativeOnboardingReviewInput Input { get; } = input;
        internal string Prefix { get; } = prefix;
        internal bool Returned;
    }
    private static NativeOnboardingReviewPublication? publishedOnboardingReview;
    private static long onboardingReviewPublicationOrdinal;
    private static bool onboardingReviewNativeUnavailableReported;

    private static int PublishOnboardingReviewState(MainWindowViewModel owner)
    {
        var registration = Volatile.Read(ref nativeManagedRegistration);
        if (registration is null || !ReferenceEquals(registration.Owner, owner) ||
            !registration.Lifetime.IsOpen || !Dispatcher.UIThread.CheckAccess()) return 0;
        var old = Volatile.Read(ref publishedOnboardingReview);
        if (old is not null && Volatile.Read(ref old.Returned) && ReferenceEquals(old.Registration, registration) &&
            owner.IsCurrentNativeOnboardingReviewInput(old.Input)) return old.Input.Mode;
        // Revoke managed admission before any native publication callback.
        Volatile.Write(ref publishedOnboardingReview, null);
        var input = owner.CaptureNativeOnboardingReviewInput();
        try
        {
            if (input is null)
            {
                _ = TapalSetAvaloniaNativeAccessibilityOnboardingReviewV1(
                    registration.OriginalWindow, [], 0, 0);
                return 0;
            }
            if (onboardingReviewPublicationOrdinal == long.MaxValue)
                throw new InvalidOperationException("Native onboarding publication capacity is exhausted.");
            var ordinal = ++onboardingReviewPublicationOrdinal;
            var prefix = "first-run-v1:" + ordinal.ToString(CultureInfo.InvariantCulture) + ":";
            var publication = new NativeOnboardingReviewPublication(registration, input, prefix);
            var bytes = Encoding.ASCII.GetBytes(prefix);
            try
            {
                Volatile.Write(ref publishedOnboardingReview, publication);
                var returned = TapalSetAvaloniaNativeAccessibilityOnboardingReviewV1(
                    registration.OriginalWindow, bytes, (nuint)bytes.Length, input.Mode);
                if (returned != 1 || !ReferenceEquals(Volatile.Read(ref publishedOnboardingReview), publication) ||
                    !ReferenceEquals(Volatile.Read(ref nativeManagedRegistration), registration) ||
                    !owner.IsCurrentNativeOnboardingReviewInput(input))
                {
                    if (ReferenceEquals(Volatile.Read(ref publishedOnboardingReview), publication))
                        Volatile.Write(ref publishedOnboardingReview, null);
                    return 0;
                }
                Volatile.Write(ref publication.Returned, true); // product setter returned, never native/effect retirement
                return input.Mode;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
        {
            Volatile.Write(ref publishedOnboardingReview, null);
            if (!onboardingReviewNativeUnavailableReported)
            {
                onboardingReviewNativeUnavailableReported = true;
                AppStartupTrace.Write("Scoped onboarding native actions unavailable in this runtime; managed review remains available.");
            }
            return 0;
        }
        catch (Exception error)
        {
            Volatile.Write(ref publishedOnboardingReview, null);
            registration.Lifetime.RetainFailure(error);
            throw;
        }
    }

    private sealed class NativeManagedCallbackScope(ManagedRegistrationLifetime lifetime, NativeManagedCallbackScope? parent)
    {
        internal ManagedRegistrationLifetime Lifetime { get; } = lifetime;
        internal NativeManagedCallbackScope? Parent { get; } = parent;
    }
    [ThreadStatic] private static NativeManagedCallbackScope? nativeManagedCallbackScope;

    internal static void RequireIndependentManagedRegistrationDisposal(ManagedRegistrationLifetime lifetime)
    {
        for (var scope = nativeManagedCallbackScope; scope is not null; scope = scope.Parent)
            if (ReferenceEquals(scope.Lifetime, lifetime))
                throw new InvalidOperationException("A native presentation callback cannot await its own encompassing disposal drain.");
    }

    private static Task RunNativeManagedSynchronousOperation(ManagedRegistrationLifetime lifetime, Action action)
    {
        var previous = nativeManagedCallbackScope;
        try
        {
            nativeManagedCallbackScope = new(lifetime, previous);
            if (lifetime.IsOpen) action();
            // Returned only after this actual synchronous invocation and its
            // finally have run. Separately queued work owns its original task.
            return Task.CompletedTask;
        }
        finally { nativeManagedCallbackScope = previous; }
    }

    private static bool TryRunNativeManaged(ManagedRegistrationLifetime lifetime, Action action)
    {
        if (!lifetime.IsOpen || !lifetime.Work.TryReserve(out var reservation)) return false;
        Task? actual = null;
        try
        {
            actual = RunNativeManagedSynchronousOperation(lifetime, action);
            reservation.Bind(actual);
            return lifetime.IsOpen;
        }
        catch (Exception error)
        {
            lifetime.RetainFailure(error);
            // A synchronous invocation failed before returning a task. A Bind
            // fault after return retains that original actual task/reservation.
            if (actual is null)
            {
                try { reservation.AbandonBeforeTask(); }
                catch (Exception setupError) { lifetime.RetainFailure(setupError); }
            }
            throw;
        }
    }

    private static bool TryRunNativeManagedChoice(ManagedRegistrationLifetime lifetime, Func<bool> action)
    {
        var result = false;
        return TryRunNativeManaged(lifetime, () => result = action()) && result;
    }

    private static void QueueNativeManagedTurn(ManagedRegistrationLifetime lifetime, Action action,
        DispatcherPriority priority)
    {
        if (!lifetime.IsOpen || !lifetime.Work.TryReserve(out var reservation)) return;
        var producerReturned = false;
        try
        {
            var operation = Dispatcher.UIThread.InvokeAsync(() =>
            {
                var previous = nativeManagedCallbackScope;
                try
                {
                    nativeManagedCallbackScope = new(lifetime, previous);
                    if (lifetime.IsOpen) action();
                }
                catch (Exception error) { lifetime.RetainFailure(error); throw; }
                finally { nativeManagedCallbackScope = previous; }
            }, priority);
            producerReturned = true;
            var actual = operation.GetTask();
            reservation.Bind(actual);
        }
        catch (Exception error)
        {
            lifetime.RetainFailure(error);
            if (!producerReturned)
            {
                try { reservation.AbandonBeforeTask(); }
                catch (Exception setupError) { lifetime.RetainFailure(setupError); }
            }
            // A returned dispatcher operation without a bound task stays held.
            // There is no same-task retry or manufactured successful receipt.
            throw;
        }
    }

    private static void ClearNativeSubscriptions(
        Innvt.Framework.Avalonia.Presentation.PresentationSubscriptions subscriptions,
        ref Exception? firstFailure)
    {
        var cleanup = new Innvt.Framework.Avalonia.Presentation.PresentationCleanup(firstFailure);
        try { subscriptions.Clear(cleanup); cleanup.ThrowIfFailed(); }
        catch (Exception error)
        {
            firstFailure ??= error;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }
    }

    internal static void CompleteManagedRegistrationRetirementOnUi(MainWindowViewModel owner)
    {
        var registration = Volatile.Read(ref nativeManagedRegistration);
        if (registration is null || !ReferenceEquals(registration.Owner, owner)) return;
        Dispatcher.UIThread.VerifyAccess();
        if (registration.Lifetime.IsOpen || !registration.Lifetime.CloseAdmission().IsCompleted)
            throw new InvalidOperationException("Native managed registration still owns an actual callback or UI turn.");
        var previous = nativeManagedCallbackScope;
        try
        {
            nativeManagedCallbackScope = new(registration.Lifetime, previous);
            CompleteManagedRegistrationRetirement(registration);
        }
        finally { nativeManagedCallbackScope = previous; }
    }

    private static void CompleteManagedRegistrationRetirement(NativeManagedRegistration registration)
    {
        // Removal accessors are part of the same retained VM release. A nested
        // DisposeAsync cannot await the release which is currently removing it.
        // Resource cleanup success is distinct from an earlier operation/callback fault.
        var cleanup = new Innvt.Framework.Avalonia.Presentation.PresentationCleanup();
        cleanup.Attempt(() => registration.Primary.Clear(cleanup));
        cleanup.Attempt(() => ClearNativeSubscriptions(registration.Reminder, ref registration.ReminderCleanupFailure));
        foreach (var subscription in observedHeldSendReviewItems.Values.ToArray())
            cleanup.Attempt(subscription.Retire);
        if (subscribedNativeFilesFirstItem is { } firstItem) cleanup.Attempt(firstItem.Retire);
        try { cleanup.ThrowIfFailed(); }
        catch (Exception error)
        {
            // Preserve an earlier acquisition fault while retaining the full
            // independent cleanup outcome in the exact still-held cohort.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(
                registration.Lifetime.FirstFailure ?? registration.AcquisitionFailure ?? error).Throw();
        }
        if (registration.Primary.IsCleanupHeld || registration.Reminder.IsCleanupHeld)
            throw new InvalidOperationException("Native managed subscription cleanup remains held.");
        Volatile.Write(ref publishedMcpChoices, null);
        Volatile.Write(ref publishedShellLocalization, null);
        Volatile.Write(ref publishedQueueReview, null);
        Volatile.Write(ref publishedOnboardingReview, null);
        HoldNativeFilesFirstPublication(clearPending: true);
        lock (NativeReminderActionGate)
        {
            reminderViewModelSubscriptionEpoch++;
            nativeReminderRowSubscriptionEpoch++;
            nativeReminderActionRevision++;
            publishedNativeReminderAction = null;
        }
        lock (AccessibilityRefreshGate)
        {
            accessibilityRefreshQueued = false;
            pendingMcpClientChange = false;
            pendingMcpClientOwner = null;
            pendingViewModelWork = ViewModelNotificationWork.None;
            pendingViewModelOwner = null;
            pendingQueueReviewWork = QueueReviewNotificationWork.None;
            pendingQueueReviewOwner = null;
        }
        Interlocked.Increment(ref folderSubscriptionEpoch);
        Interlocked.Increment(ref mcpClientSubscriptionEpoch);
        Interlocked.Increment(ref onboardingSubscriptionEpoch);
        Interlocked.Increment(ref composerSubscriptionEpoch);
        Interlocked.Increment(ref composerAttachmentsSubscriptionEpoch);
        Interlocked.Increment(ref nativeFilesSubscriptionEpoch);
        Interlocked.Increment(ref queueReviewSubscriptionEpoch);
        observedHeldSendReviewItems.Clear();
        nativeHeldSendRows.Clear();
        nativeBacklogRows.Clear();
        subscribedNativeFilesFirstItem = null;
        observedNativeReminderOwner = null;
        observedNativeReminderRow = null;
        subscribedNativeFilesOwner = null;
        subscribedNativeFilesSource = null;
        subscribedOnboarding = null;
        subscribedComposer = null;
        subscribedComposerAttachments = null;
        subscribedSyncBacklog = null;
        subscribedHeldSendReview = null;
        shellLocalizationHost = null;
        shellLocalizationHostOwner = null;
        shellLocalizationHostAttachment = 0;
        lastAgentChoiceRows = null;
        viewModelReference = null;
        subscribedViewModel = null;
        registration.ManagedCleanupSucceeded = true;
        // Keep this exact cohort published and ineligible for rebind until its native
        // wait/release and the original cached full VM disposal flight settle successfully.
        if (registration.Lifetime.FirstFailure is { } prior)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(prior).Throw();
        if (registration.AcquisitionFailure is { } acquisition)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(acquisition).Throw();
    }

    private const int MaxShellLocalizationPacketBytes = 64 * 1024;
    private const int MaxShellLocalizationCaptionBytes = 2048;
    private static int shellLocalizationCapability; // unknown, compatible, unavailable
    private static WeakReference<MainWindow>? shellLocalizationHost;
    private static WeakReference<MainWindowViewModel>? shellLocalizationHostOwner;
    private static long shellLocalizationHostAttachment;
    private static NativeShellLocalizationPublication? publishedShellLocalization;
    private static long shellLocalizationPublicationRevision;
    private static bool shellLocalizationRefreshChecking;
    private sealed record NativeShellLocalizationPublication(
        MainWindowViewModel Owner, TapalShellLocalizationState Localization, long OwnerEpoch,
        long CaptionRevision, MainWindow.NativeInterfaceLanguageCapture Capture, long PublicationRevision)
    {
        internal string ActionPrefix => "shell-v2:" + unchecked((ulong)Capture.WindowHandle.ToInt64()).ToString("x16", CultureInfo.InvariantCulture) +
            ":" + OwnerEpoch.ToString(CultureInfo.InvariantCulture) + ":" + CaptionRevision.ToString(CultureInfo.InvariantCulture) +
            ":" + PublicationRevision.ToString(CultureInfo.InvariantCulture) + ":";
        internal bool HasSamePresentation(NativeShellLocalizationPublication other) =>
            ReferenceEquals(Owner, other.Owner) && ReferenceEquals(Localization, other.Localization) && OwnerEpoch == other.OwnerEpoch &&
            CaptionRevision == other.CaptionRevision && Capture.HasSamePresentation(other.Capture);
    }

    private static readonly string[] NativeShellCaptionKeys =
    [
        "mail.shell.search.name", "mail.shell.search.help",
        "appearance.theme.system.name", "appearance.theme.system.help",
        "appearance.theme.light.name", "appearance.theme.light.help",
        "appearance.theme.dark.name", "appearance.theme.dark.help",
        "appearance.motion.name", "appearance.motion.help",
        "appearance.contrast.name", "appearance.contrast.help",
        "appearance.reset.name", "appearance.reset.help", "workspace.reset.name", "workspace.reset.help",
        "language.system.name", "language.system.help", "language.english.name", "language.english.help"
    ];

    internal static void TryBindLocalizationHost(MainWindow host, MainWindowViewModel owner, long attachment)
    {
        TryRunNativeManaged(owner.NativeManagedBridgeLifetime, () => TryBindLocalizationHostOnUi(host, owner, attachment));
    }

    private static void TryBindLocalizationHostOnUi(MainWindow host, MainWindowViewModel owner, long attachment)
    {
        if (!OperatingSystem.IsMacOS() || !Dispatcher.UIThread.CheckAccess() ||
            Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0 ||
            !host.IsNativeLocalizationHost(owner, attachment) ||
            (subscribedViewModel is not null && !ReferenceEquals(subscribedViewModel, owner))) return;
        if (shellLocalizationHost is not null && shellLocalizationHost.TryGetTarget(out var previous) &&
            !ReferenceEquals(previous, host)) return;
        shellLocalizationHost = new(host);
        shellLocalizationHostOwner = new(owner);
        shellLocalizationHostAttachment = attachment;
        QueueLocalizationHostRefresh(host, attachment);
    }

    internal static void QueueLocalizationHostRefresh(MainWindow host, long attachment)
    {
        if (shellLocalizationHostOwner is null || !shellLocalizationHostOwner.TryGetTarget(out var owner)) return;
        TryRunNativeManaged(owner.NativeManagedBridgeLifetime, () => QueueLocalizationHostRefreshOnUi(host, attachment));
    }

    private static void QueueLocalizationHostRefreshOnUi(MainWindow host, long attachment)
    {
        if (!OperatingSystem.IsMacOS() || !Dispatcher.UIThread.CheckAccess() ||
            shellLocalizationHost is null || !shellLocalizationHost.TryGetTarget(out var current) ||
            !ReferenceEquals(current, host) || attachment != shellLocalizationHostAttachment) return;
        var previous = Volatile.Read(ref publishedShellLocalization);
        if (previous is not null && !shellLocalizationRefreshChecking)
        {
            shellLocalizationRefreshChecking = true;
            try
            {
                if (!IsCurrentShellLocalization(previous, out _) ||
                    !host.TryCaptureNativeInterfaceLanguageControls(previous.Owner, attachment, previous.Localization,
                        previous.Capture.SearchVisible, out var currentCapture) || currentCapture is null ||
                    !previous.Capture.HasSamePresentation(currentCapture))
                    WithdrawShellLocalizationIfCurrent(previous, "Native shell actual presentation changed");
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                WithdrawShellLocalizationIfCurrent(previous, "Native shell actual presentation became unknown");
            }
            finally { shellLocalizationRefreshChecking = false; }
        }
        QueueAccessibilityStateRefresh("Native shell host presentation changed");
    }

    internal static void RetireLocalizationHost(MainWindow host, long attachment)
    {
        if (!Dispatcher.UIThread.CheckAccess() || shellLocalizationHost is null ||
            !shellLocalizationHost.TryGetTarget(out var current) || !ReferenceEquals(current, host) ||
            attachment != shellLocalizationHostAttachment) return;
        WithdrawShellLocalization("Native interface-language host retired");
        shellLocalizationHost = null;
        shellLocalizationHostOwner = null;
        shellLocalizationHostAttachment = 0;
    }

    private static bool IsCurrentShellLocalization(NativeShellLocalizationPublication publication,
        out MainWindow? host)
    {
        host = null;
        return Dispatcher.UIThread.CheckAccess() && Volatile.Read(ref accessibilityDispatcherShuttingDown) == 0 &&
            ReferenceEquals(subscribedViewModel, publication.Owner) &&
            publication.Owner.IsNativeAccessibilityBridgeBindingEligible &&
            Volatile.Read(ref reminderViewModelSubscriptionEpoch) == publication.OwnerEpoch &&
            publication.Owner.LocalizationCaptionRevision == publication.CaptionRevision &&
            ReferenceEquals(publication.Owner.ShellLocalization, publication.Localization) &&
            shellLocalizationHostOwner is not null && shellLocalizationHostOwner.TryGetTarget(out var hostOwner) &&
            ReferenceEquals(hostOwner, publication.Owner) && shellLocalizationHost is not null &&
            shellLocalizationHost.TryGetTarget(out host) &&
            host.IsNativeLocalizationHost(publication.Owner, publication.Capture.AttachmentGeneration);
    }

    private static void ClearNativeShellLocalization(NativeShellLocalizationPublication publication, string stage)
    {
        if (Volatile.Read(ref shellLocalizationCapability) != 1) return;
        try
        {
            var result = TapalClearAvaloniaNativeAccessibilityShellLocalizationV2(publication.Capture.WindowHandle,
                checked((ulong)publication.OwnerEpoch), checked((ulong)publication.CaptionRevision),
                checked((ulong)publication.PublicationRevision));
            if (result is not (1 or 2))
                AppStartupTrace.Write($"{stage}: native shell caption clear unconfirmed; new language actions held.");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            AppStartupTrace.Write($"{stage}: native shell caption clear unavailable; new language actions held.");
        }
    }

    private static void WithdrawShellLocalization(string stage)
    {
        var previous = Interlocked.Exchange(ref publishedShellLocalization, null);
        if (previous is not null && Dispatcher.UIThread.CheckAccess()) ClearNativeShellLocalization(previous, stage);
    }

    private static void WithdrawShellLocalizationIfCurrent(NativeShellLocalizationPublication? expected, string stage)
    {
        if (expected is not null && ReferenceEquals(
            Interlocked.CompareExchange(ref publishedShellLocalization, null, expected), expected))
            ClearNativeShellLocalization(expected, stage);
    }

    private static bool HasShellLocalizationCapability(string stage)
    {
        if (shellLocalizationCapability != 0) return shellLocalizationCapability == 1;
        try
        {
            shellLocalizationCapability = TapalGetAvaloniaNativeAccessibilityShellLocalizationAbiV2() == 0x0002003F ? 1 : -1;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            shellLocalizationCapability = -1;
        }
        if (shellLocalizationCapability != 1)
            AppStartupTrace.Write($"{stage}: native shell localization ABI unavailable; unrelated native routes retained; receipt-bound Context Rail, caption publication and language actions held.");
        return shellLocalizationCapability == 1;
    }

    // Fixed storage rejects a writer's request before it can grow the packet.
    private sealed class ShellLocalizationPacketBuffer : IBufferWriter<byte>, IDisposable
    {
        private readonly byte[] storage = new byte[MaxShellLocalizationPacketBytes];
        public int Length { get; private set; }
        public byte[] Storage => storage;
        public void Advance(int count)
        {
            if (count < 0 || count > storage.Length - Length) throw new InvalidOperationException("Caption packet capacity exceeded.");
            Length += count;
        }
        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            if (sizeHint < 0 || Math.Max(1, sizeHint) > storage.Length - Length)
                throw new InvalidOperationException("Caption packet capacity exceeded.");
            return storage.AsMemory(Length);
        }
        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
        public void Dispose() => Array.Clear(storage);
    }

    private static void WriteShellChoice(Utf8JsonWriter writer, MainWindow.NativeLanguageChoiceCapture choice)
    {
        writer.WriteStartObject();
        writer.WriteBoolean("visible", choice.Visible);
        writer.WriteBoolean("enabled", choice.Enabled);
        writer.WriteBoolean("selected", choice.Selected);
        writer.WriteStartArray("bounds");
        writer.WriteNumberValue(choice.Bounds.X); writer.WriteNumberValue(choice.Bounds.Y);
        writer.WriteNumberValue(choice.Bounds.Width); writer.WriteNumberValue(choice.Bounds.Height);
        writer.WriteEndArray(); writer.WriteEndObject();
    }

    private static void TryUpdateShellLocalization(string stage, MainWindowViewModel owner, bool searchVisible)
    {
        if (!Dispatcher.UIThread.CheckAccess() || !HasShellLocalizationCapability(stage))
        {
            Volatile.Write(ref publishedShellLocalization, null);
            return;
        }
        var previous = Volatile.Read(ref publishedShellLocalization);
        NativeShellLocalizationPublication? attemptedCandidate = null;
        try
        {
            var localization = owner.ShellLocalization;
            var captionRevision = owner.LocalizationCaptionRevision;
            var epoch = Volatile.Read(ref reminderViewModelSubscriptionEpoch);
            if (shellLocalizationHostOwner is null || !shellLocalizationHostOwner.TryGetTarget(out var hostOwner) ||
                !ReferenceEquals(hostOwner, owner) || shellLocalizationHost is null ||
                !shellLocalizationHost.TryGetTarget(out var host) ||
                !host.TryCaptureNativeInterfaceLanguageControls(owner, shellLocalizationHostAttachment,
                    localization, searchVisible, out var capture) || capture is null)
            {
                WithdrawShellLocalizationIfCurrent(previous, stage);
                return;
            }
            // UI publisher identity is reserved before native setters can notify or invoke callbacks.
            // Checked overflow stays held; refusal, clear or a different view never reuses a revision.
            var publicationRevision = checked(shellLocalizationPublicationRevision + 1);
            shellLocalizationPublicationRevision = publicationRevision;
            var candidate = new NativeShellLocalizationPublication(owner, localization, epoch, captionRevision, capture, publicationRevision);
            if (!IsCurrentShellLocalization(candidate, out _)) { WithdrawShellLocalizationIfCurrent(previous, stage); return; }
            if (previous is not null && candidate.HasSamePresentation(previous)) return;
            var captions = new string[NativeShellCaptionKeys.Length];
            // A valid catalogue can exceed this bridge's limits. Refusal affects
            // only this native caption projection; the managed catalogue stays valid.
            var worstCasePacketBytes = 8192;
            for (var i = 0; i < captions.Length; i++)
            {
                var text = localization[NativeShellCaptionKeys[i]].Text;
                if (text.IndexOf('\0') >= 0 || StrictNativeActionUtf8.GetByteCount(text) > MaxShellLocalizationCaptionBytes)
                {
                    WithdrawShellLocalizationIfCurrent(previous, stage);
                    AppStartupTrace.Write($"{stage}: valid resource caption exceeds native UTF-8 projection limits; new language actions held.");
                    return;
                }
                worstCasePacketBytes = checked(worstCasePacketBytes + text.Length * 6);
                captions[i] = text;
            }
            if (capture.Rail.Count != RightRailModuleCatalog.All.Count) { WithdrawShellLocalizationIfCurrent(previous, stage); return; }
            for (var index = 0; index < capture.Rail.Count; index++)
            {
                var item = capture.Rail[index];
                if (item.Id != RightRailModuleCatalog.All[index].NativeActionId) { WithdrawShellLocalizationIfCurrent(previous, stage); return; }
                foreach (var text in new[] { item.Id, item.Name, item.Help })
                {
                    if (text.IndexOf('\0') >= 0 || StrictNativeActionUtf8.GetByteCount(text) > MaxShellLocalizationCaptionBytes)
                    { WithdrawShellLocalizationIfCurrent(previous, stage); return; }
                    worstCasePacketBytes = checked(worstCasePacketBytes + text.Length * 6);
                }
            }
            if (worstCasePacketBytes > MaxShellLocalizationPacketBytes)
            {
                WithdrawShellLocalizationIfCurrent(previous, stage);
                AppStartupTrace.Write($"{stage}: valid resource captions exceed conservative native JSON projection capacity; new language actions held.");
                return;
            }
            using var packet = new ShellLocalizationPacketBuffer();
            using (var writer = new Utf8JsonWriter(packet))
            {
                writer.WriteStartObject(); writer.WriteNumber("schema", 2);
                writer.WriteStartArray("captions");
                foreach (var text in captions) writer.WriteStringValue(text);
                writer.WriteEndArray(); writer.WriteStartArray("choices");
                WriteShellChoice(writer, capture.System); WriteShellChoice(writer, capture.English);
                writer.WriteEndArray(); writer.WriteBoolean("searchVisible", capture.SearchVisible);
                writer.WriteBoolean("generalVisible", capture.GeneralVisible);
                writer.WriteStartArray("hostClientSize");
                writer.WriteNumberValue(capture.ClientSize.Width); writer.WriteNumberValue(capture.ClientSize.Height);
                writer.WriteEndArray(); writer.WriteStartArray("rail");
                foreach (var item in capture.Rail)
                {
                    writer.WriteStartObject(); writer.WriteString("id", item.Id);
                    writer.WriteString("name", item.Name); writer.WriteString("help", item.Help);
                    writer.WriteBoolean("visible", item.Visible); writer.WriteBoolean("enabled", item.Enabled);
                    writer.WriteStartArray("bounds");
                    writer.WriteNumberValue(item.Bounds.X); writer.WriteNumberValue(item.Bounds.Y);
                    writer.WriteNumberValue(item.Bounds.Width); writer.WriteNumberValue(item.Bounds.Height);
                    writer.WriteEndArray(); writer.WriteEndObject();
                }
                writer.WriteEndArray(); writer.WriteEndObject(); writer.Flush();
            }
            if (!IsCurrentShellLocalization(candidate, out _)) { WithdrawShellLocalizationIfCurrent(previous, stage); return; }
            attemptedCandidate = candidate;
            var result = TapalSetAvaloniaNativeAccessibilityShellLocalizationV2(capture.WindowHandle,
                checked((ulong)epoch), checked((ulong)captionRevision), checked((ulong)candidate.PublicationRevision),
                packet.Storage, checked((nuint)packet.Length));
            if (result is not (1 or 2) || !IsCurrentShellLocalization(candidate, out var currentHost) ||
                currentHost is null || !currentHost.TryCaptureNativeInterfaceLanguageControls(owner,
                    capture.AttachmentGeneration, localization, searchVisible, out var currentCapture) || currentCapture is null || !capture.HasSamePresentation(currentCapture))
            {
                ClearNativeShellLocalization(candidate, stage);
                WithdrawShellLocalizationIfCurrent(previous, stage);
                AppStartupTrace.Write($"{stage}: native shell caption publication refused or superseded; new language actions held.");
                return;
            }
            if (!ReferenceEquals(Interlocked.CompareExchange(ref publishedShellLocalization, candidate, previous), previous))
            {
                var currentPublication = Volatile.Read(ref publishedShellLocalization);
                if (currentPublication is null || !candidate.HasSamePresentation(currentPublication)) ClearNativeShellLocalization(candidate, stage);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Set may have committed before reentrant validation threw. Clear
            // only that captured owner/caption/layout lease; a newer bank refuses it.
            if (attemptedCandidate is not null) ClearNativeShellLocalization(attemptedCandidate, stage);
            WithdrawShellLocalizationIfCurrent(previous, stage);
            AppStartupTrace.Write($"{stage}: native shell caption projection held; unrelated native routes retained and receipt-bound Context Rail/language actions held.");
        }
    }

    private static bool IsNativeInterfaceLanguageAction(string actionId) =>
        string.Equals(actionId, "settings-general-use-system-interface-language", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(actionId, "settings-general-use-original-english-interface-language", StringComparison.OrdinalIgnoreCase);

    private static bool CanRunNativeInterfaceLanguageAction(MainWindowViewModel owner, string actionId,
        NativeShellLocalizationPublication? receipt)
    {
        if (receipt is null || !ReferenceEquals(receipt.Owner, owner) ||
            !ReferenceEquals(Volatile.Read(ref publishedShellLocalization), receipt) ||
            !IsCurrentShellLocalization(receipt, out var host) || host is null ||
            !host.TryCaptureNativeInterfaceLanguageControls(owner, receipt.Capture.AttachmentGeneration,
                receipt.Localization, receipt.Capture.SearchVisible, out var current) || current is null || !receipt.Capture.HasSamePresentation(current))
            return false;
        var choice = string.Equals(actionId, "settings-general-use-system-interface-language", StringComparison.OrdinalIgnoreCase)
            ? current.System : current.English;
        return choice.Visible && choice.Enabled && choice.Control is not null &&
            choice.Control.TryGetTarget(out var control) && control.IsEffectivelyVisible &&
            control.IsEffectivelyEnabled && ReferenceEquals(control.DataContext, owner) &&
            owner.CanChangeInterfaceLanguage && IsCurrentShellLocalization(receipt, out _) &&
            ReferenceEquals(Volatile.Read(ref publishedShellLocalization), receipt);
    }

    private static bool IsNativeRightRailAction(string actionId) =>
        RightRailModuleCatalog.All.Any(module => module.NativeActionId == actionId);

    private static bool CanRunNativeRightRailAction(MainWindowViewModel owner, string actionId,
        NativeShellLocalizationPublication? receipt)
    {
        if (receipt is null || !ReferenceEquals(receipt.Owner, owner) ||
            !ReferenceEquals(Volatile.Read(ref publishedShellLocalization), receipt) ||
            !IsCurrentShellLocalization(receipt, out var host) || host is null ||
            !host.TryCaptureNativeInterfaceLanguageControls(owner, receipt.Capture.AttachmentGeneration,
                receipt.Localization, receipt.Capture.SearchVisible, out var current) || current is null ||
            !receipt.Capture.HasSamePresentation(current)) return false;
        var item = current.Rail.SingleOrDefault(record => record.Id == actionId);
        return item is { Visible: true, Enabled: true, Control: not null, Command: not null } &&
            item.Control.TryGetTarget(out var control) && control.IsEffectivelyVisible && control.IsEffectivelyEnabled &&
            ReferenceEquals(control.DataContext, owner) && ReferenceEquals(control.Command, item.Command) &&
            item.Command.CanExecute(null) && IsCurrentShellLocalization(receipt, out _) &&
            ReferenceEquals(Volatile.Read(ref publishedShellLocalization), receipt);
    }

    [DllImport("libAvaloniaNative", CallingConvention = CallingConvention.Cdecl)]
    private static extern int TapalGetAvaloniaNativeAccessibilityShellLocalizationAbiV2();
    [DllImport("libAvaloniaNative", CallingConvention = CallingConvention.Cdecl)]
    private static extern int TapalSetAvaloniaNativeAccessibilityShellLocalizationV2(IntPtr window, ulong ownerEpoch,
        ulong captionRevision, ulong layoutRevision, [In] byte[] payload, nuint payloadLength);
    [DllImport("libAvaloniaNative", CallingConvention = CallingConvention.Cdecl)]
    private static extern int TapalClearAvaloniaNativeAccessibilityShellLocalizationV2(IntPtr window, ulong ownerEpoch,
        ulong captionRevision, ulong layoutRevision);

    [DllImport("libAvaloniaNative", CallingConvention = CallingConvention.Cdecl)]
    private static extern int TapalGetAvaloniaNativeAccessibilityShellLocalizationAbiV1();
    [DllImport("libAvaloniaNative", CallingConvention = CallingConvention.Cdecl)]
    private static extern int TapalSetAvaloniaNativeAccessibilityShellLocalizationV1(IntPtr window, ulong ownerEpoch,
        ulong captionRevision, ulong layoutRevision, [In] byte[] payload, nuint payloadLength);
    [DllImport("libAvaloniaNative", CallingConvention = CallingConvention.Cdecl)]
    private static extern int TapalClearAvaloniaNativeAccessibilityShellLocalizationV1(IntPtr window, ulong ownerEpoch,
        ulong captionRevision, ulong layoutRevision);

    private const int MaxNativeAccessibilityActionBytes = 8 * 1024 * 1024;
    private const int PreparedDraftNativePageChars = 4096;
    private static readonly UTF8Encoding StrictNativeActionUtf8 = new(false, true);
    private static readonly object AccessibilityRefreshGate = new();
    private static readonly object NativeReminderActionGate = new();
    private static long nativeReminderActionRevision;
    private static long reminderViewModelSubscriptionEpoch;
    private static long nativeReminderRowSubscriptionEpoch;
    private static MainWindowViewModel? observedNativeReminderOwner;
    private static MessageRowViewModel? observedNativeReminderRow;
    private static NativeReminderActionCapture? publishedNativeReminderAction;
    private static bool nativeReminderActionTokenEntryPointUnavailable;
    private static bool nativeReminderActionTokenCapabilityVerified;
    private sealed record NativeReminderActionCapture(
        MainWindowViewModel Owner,
        MainWindowViewModel.NativeReminderActionSnapshot Snapshot,
        long Revision,
        string Token,
        long PublishedAtTick);
    private static WeakReference<MainWindowViewModel>? viewModelReference;
    private static MainWindowViewModel? subscribedViewModel;
    // An attempted no-VM native install can leave elements published even if
    // interop later fails; it cannot subsequently be assigned a new VM owner.
    private static bool nativeAccessibilityInstallAttempted;
    private static OnboardingViewModel? subscribedOnboarding;
    private static long onboardingSubscriptionEpoch;
    private static ComposeDraftViewModel? subscribedComposer;
    private static long composerSubscriptionEpoch;
    private static INotifyCollectionChanged? subscribedComposerAttachments;
    private static long composerAttachmentsSubscriptionEpoch;
    private static bool accessibilityRefreshQueued;
    private static int accessibilityDispatcherShuttingDown;
    private static long folderSubscriptionEpoch;
    private static long mcpClientSubscriptionEpoch;
    private static bool pendingMcpClientChange;
    private static MainWindowViewModel? pendingMcpClientOwner;
    private static long pendingMcpClientEpoch;
    private static long mcpClientChangeRevision;
    private static long mcpClientPublishedRevision;
    [Flags]
    private enum ViewModelNotificationWork
    {
        None = 0,
        AgentChoices = 1,
        AgentSelectedClient = 2,
        AgentSettingsVisibility = 4,
        QueueReview = 8,
        Refresh = 16
    }
    private const ViewModelNotificationWork AgentViewModelNotificationWork =
        ViewModelNotificationWork.AgentChoices | ViewModelNotificationWork.AgentSelectedClient |
        ViewModelNotificationWork.AgentSettingsVisibility;
    private static MainWindowViewModel? pendingViewModelOwner;
    private static long pendingViewModelEpoch;
    private static ViewModelNotificationWork pendingViewModelWork;
    private static long pendingViewModelAgentRevision;
    private static long mainAgentNotificationRevision;
    private static long mainAgentAppliedRevision;
    private static long pendingViewModelQueueRevision;
    private static long mainQueueNotificationRevision;
    private static long mainQueueAppliedRevision;
    private static long queueReviewSubscriptionEpoch;
    private static INotifyCollectionChanged? subscribedSyncBacklog;
    private static INotifyCollectionChanged? subscribedHeldSendReview;
    [Flags]
    private enum QueueReviewNotificationWork
    {
        None = 0,
        BacklogCollection = 1,
        HeldCollection = 2,
        HeldItem = 4
    }
    private static MainWindowViewModel? pendingQueueReviewOwner;
    private static long pendingQueueReviewEpoch;
    private static QueueReviewNotificationWork pendingQueueReviewWork;
    private static long pendingQueueReviewRevision;
    private static long queueReviewNotificationRevision;
    private static long queueReviewAppliedRevision;
    private static NativeQueueReviewPublication? publishedQueueReview;
    private sealed record NativeQueueReviewPublication(
        MainWindowViewModel Owner, long Epoch, long Revision, long MainRevision);
    private static bool ruleScopeSummaryEntryPointUnavailable;
    private static bool ruleAttemptStatusEntryPointUnavailable;
    private static bool rulesHeldDraftStateEntryPointUnavailable;
    private static bool agentsChoicesEntryPointUnavailable;
    // Exact ABI version and complete feature set are required before any future
    // managed path may transfer a credential to native accessibility state.
    // The current native patch reports version 1 with no read/copy/clear features.
    private const int CompleteManualEntryAbiV1 = (1 << 16) | 0x07;
    private static readonly Lazy<int> NativeManualEntryCapabilities = new(ReadNativeManualEntryCapabilities);
    internal static bool HasCompleteNativeManualEntryAbi =>
        OperatingSystem.IsMacOS() && NativeManualEntryCapabilities.Value == CompleteManualEntryAbiV1;
    private const int AgentClientChoicePageSize = 12;
    private static int agentClientChoicePageIndex;
    private static NativeAgentChoiceRow[]? lastAgentChoiceRows;
    private static bool providerContentRecoveryEntryPointUnavailable;
    private static bool preparedDraftEntryPointUnavailable;
    private static bool preparedDraftPagedEntryPointUnavailable;
    private static int preparedDraftNativePageIndex;
    private static string preparedDraftNativeReviewToken = string.Empty;
    private static bool queueReviewEntryPointUnavailable;
    private static bool queueReviewStateDirty = true;
    private static int heldSendNativePageFromNewest;
    private static int backlogNativePageFromNewest;
    private static readonly Dictionary<HeldSendReviewItemViewModel, NativeHeldSendItemSubscription>
        observedHeldSendReviewItems = [];
    private sealed class NativeHeldSendItemSubscription
    {
        internal NativeHeldSendItemSubscription(
            MainWindowViewModel owner, HeldSendReviewItemViewModel item, long epoch)
        {
            Owner = owner;
            Item = item;
            Epoch = epoch;
            Command = item.CancelCommand;
            var lifetime = owner.NativeManagedBridgeLifetime;
            PropertyHandler = (sender, args) => TryRunNativeManaged(lifetime, () =>
                OnHeldSendReviewItemPropertyChanged(sender, args.PropertyName, this));
            CommandHandler = (sender, _) => TryRunNativeManaged(lifetime, () =>
                OnHeldSendReviewCommandCanExecuteChanged(sender, this));
        }

        internal MainWindowViewModel Owner { get; }
        internal HeldSendReviewItemViewModel Item { get; }
        internal long Epoch { get; }
        internal ICommand Command { get; }
        internal PropertyChangedEventHandler PropertyHandler { get; }
        internal EventHandler CommandHandler { get; }
        private int retired;
        private readonly Innvt.Framework.Avalonia.Presentation.PresentationSubscriptions subscriptions = new();
        private Exception? cleanupFailure;
        internal bool IsRetired => Volatile.Read(ref retired) != 0;

        internal void Attach()
        {
            subscriptions.Begin();
            if (!Owner.NativeManagedBridgeLifetime.IsOpen ||
                !subscriptions.TryAdd(() => Item.PropertyChanged += PropertyHandler,
                    () => Item.PropertyChanged -= PropertyHandler)) return;
            if (Owner.NativeManagedBridgeLifetime.IsOpen)
                subscriptions.TryAdd(() => Command.CanExecuteChanged += CommandHandler,
                () => Command.CanExecuteChanged -= CommandHandler);
        }

        internal void Retire()
        {
            Volatile.Write(ref retired, 1);
            ClearNativeSubscriptions(subscriptions, ref cleanupFailure);
        }
    }
    private static readonly Dictionary<string, NativeHeldSendRow> nativeHeldSendRows = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, NativeBacklogRow> nativeBacklogRows = new(StringComparer.Ordinal);
    private sealed record NativeHeldSendRow(HeldSendReviewItemViewModel Item, string Id, string AccountId, string Generation);
    private sealed record NativeBacklogRow(SyncBacklogItemViewModel Item, string Id, string AccountId, string? Generation);
    private static (bool Visible, bool CanAct, bool CanCopy, bool ReviewOpen, string Summary, string ReviewText, int PageIndex)? lastPreparedDraftAccessibilityState;
    private static string queuedAccessibilityRefreshStage = "Accessibility state changed";
    private static (
        bool Visible,
        bool HasUnread,
        bool HasAttachmentPreview,
        bool HasPriorityItem,
        bool CorrectionEditorOpen,
        bool CanSaveCorrection,
        bool CanUndoCorrection)? lastDailyMailAccessibilityState;
    private const int MailboxFilterInboxMask = 1 << 0;
    private const int MailboxFilterSentMask = 1 << 1;
    private const int MailboxFilterDraftsMask = 1 << 2;
    private const int MailboxFilterArchiveMask = 1 << 3;
    private const int MailboxFilterJunkMask = 1 << 4;
    private const int MailboxFilterTrashMask = 1 << 5;
    private const string WelcomeSampleMailActionId = "welcome-sample-mail";
    private const string HomeSampleMailActionId = "home-sample-mail";
    // Native patch action ids above route through MainWindowViewModel.TryRunNativeAccessibilityAction
    // to OpenSampleMailboxFromWelcomeAsync and OpenSampleMailboxAsync.

    public static void TryInstallForStartupTrace(string stage, MainWindowViewModel viewModel, Window originalHost)
    {
        var lifetime = viewModel.NativeManagedBridgeLifetime;
        TryRunNativeManaged(lifetime, () => TryInstallForStartupTraceOnUi(stage, viewModel, originalHost));
    }

    private static void TryInstallForStartupTraceOnUi(string stage, MainWindowViewModel viewModel, Window originalHost)
    {
        if (!OperatingSystem.IsMacOS() || !CanInstallForViewModel(stage, viewModel)) return;
        var platform = originalHost.TryGetPlatformHandle();
        if (!originalHost.IsVisible || originalHost.Content is not MainWindow view ||
            !ReferenceEquals(view.DataContext, viewModel) || platform is null ||
            platform.HandleDescriptor != "NSWindow" || platform.Handle == IntPtr.Zero) return;
        if (!TryConfirmNativeReminderTokenCapability(stage)) return;
        if (!RegisterViewModel(stage, viewModel, originalHost, platform.Handle)) return;
        var registration = Volatile.Read(ref nativeManagedRegistration);
        if (registration is null || !ReferenceEquals(registration.Owner, viewModel) ||
            !ReferenceEquals(registration.OriginalHost, originalHost) || registration.OriginalWindow != platform.Handle ||
            !registration.Lifetime.IsOpen || registration.NativeActivated) return;
        try
        {
            nativeAccessibilityInstallAttempted = true;
            if (registration.Surface is not null) throw new InvalidOperationException("Original native preparation is already held; it cannot be replayed.");
            var surface = new MacNativeSurfaceRegistrationBackend(registration, registration.OriginalWindow,
                (bytes, length) => OnNativeAccessibilityAction(registration, bytes, length), registration.Lifetime.RetainFailure);
            registration.Surface = surface; // original owner retained before ANY native producer
            registration.SurfaceReturn = new NativeSurfaceRetirement(surface, registration,
                () => RequireIndependentManagedRegistrationDisposal(registration.Lifetime),
                () => registration.ManagedCleanupSucceeded);
            surface.PrepareOnce(registration, 4096, TapalNativeSurfaceRootFactoryV1(), TapalNativeSurfaceTreeRetireV1());
            // Initial product data comes from this captured cohort before the native tree is active.
            TryUpdateOnboardingAccessibilityState(stage);
            if (!registration.Lifetime.IsOpen) throw new InvalidOperationException("Original managed owner closed during native preparation.");
            surface.ActivateOnUiOnce(registration);
            registration.NativeActivated = true;
            TryUpdateOnboardingAccessibilityState(stage);
            AppStartupTrace.Write($"{stage}: native accessibility bridge activated for the original window.");
        }
        catch (Exception error)
        {
            registration.AcquisitionFailure ??= error;
            registration.Lifetime.RetainFailure(error);
            // The exact existing VM flight retains an uncertain producer/context. No retry/rebind.
            registration.Lifetime.CloseAdmission();
            AppStartupTrace.WriteException($"{stage}: original native accessibility preparation held", error);
        }
    }

    internal static Task<INativeSurfaceRetirementReceipt?> BeginOriginalNativeSurfaceRetirement(MainWindowViewModel owner)
    {
        var registration = Volatile.Read(ref nativeManagedRegistration);
        if (registration is null || !ReferenceEquals(registration.Owner, owner))
            return Task.FromResult<INativeSurfaceRetirementReceipt?>(null);
        RequireIndependentManagedRegistrationDisposal(registration.Lifetime);
        if (registration.SurfaceReturn is null) return Task.FromResult<INativeSurfaceRetirementReceipt?>(null);
        // BeginOnce caches the actual task BEFORE native withdrawal or UI callbacks.
        registration.NativeReturnTask ??= registration.SurfaceReturn.BeginOnce(() =>
        {
            try
            {
                var operation = Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var previous = nativeManagedCallbackScope;
                    try
                    {
                        nativeManagedCallbackScope = new(registration.Lifetime, previous);
                        registration.Surface!.RetireOriginalTreeOnUi(registration);
                    }
                    finally { nativeManagedCallbackScope = previous; }
                }, DispatcherPriority.Send);
                // Retain the genuine returned producer BEFORE acquiring its Task. BeginOnce
                // already owns this one invocation; an acquisition failure cannot replay it.
                registration.NativeTreeRetirementOperation = operation;
                return operation.GetTask();
            }
            catch (Exception error)
            {
                registration.NativeTreeTaskAcquisitionFailure ??= error;
                registration.Lifetime.RetainFailure(error);
                // No Task/physical-return success is invented. Returned operation, if any,
                // and its original cohort remain held even when the cached flight faults.
                throw;
            }
        });
        return AwaitOriginalNativeReturn(registration.NativeReturnTask);
    }
    private static async Task<INativeSurfaceRetirementReceipt?> AwaitOriginalNativeReturn(Task<INativeSurfaceRetirementReceipt> actual)
        => await actual.ConfigureAwait(false);

    internal static Task ReleaseOriginalNativeSurfaceOnUiAsync(MainWindowViewModel owner, INativeSurfaceRetirementReceipt? receipt)
    {
        // Freeze the same original before the UI producer or any release/deallocation callback.
        var registration = Volatile.Read(ref nativeManagedRegistration);
        if (registration is null) return Task.CompletedTask;
        if (!ReferenceEquals(registration.Owner, owner))
            throw new InvalidOperationException("Native release owner does not match the original registration.");
        RequireIndependentManagedRegistrationDisposal(registration.Lifetime);
        try
        {
            var operation = Dispatcher.UIThread.InvokeAsync(() => ReleaseOriginalNativeSurfaceOnUi(registration, receipt),
                DispatcherPriority.Send);
            // The existing cached full VM flight invokes this release producer once.
            // Hold its actual returned operation before the possibly failing Task accessor.
            registration.NativeContextReleaseOperation = operation;
            return operation.GetTask();
        }
        catch (Exception error)
        {
            registration.NativeReleaseTaskAcquisitionFailure ??= error;
            registration.Lifetime.RetainFailure(error);
            // Retention is original unresolved debt, not UI settlement or permission to retry.
            throw;
        }
    }

    private static void ReleaseOriginalNativeSurfaceOnUi(NativeManagedRegistration registration, INativeSurfaceRetirementReceipt? receipt)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!ReferenceEquals(Volatile.Read(ref nativeManagedRegistration), registration))
            throw new InvalidOperationException("The original native release cohort was replaced before its actual UI turn.");
        RequireIndependentManagedRegistrationDisposal(registration.Lifetime);
        if (!registration.ManagedCleanupSucceeded) throw new InvalidOperationException("Original managed cleanup is still held.");
        if (registration.SurfaceReturn is null)
        {
            if (receipt is not null) throw new InvalidOperationException("Unexpected native receipt for an unpublished original surface.");
            registration.ResourceRelease = new(true, true, null, null, null);
            return;
        }
        if (receipt is null) throw new InvalidOperationException("Original native return is missing.");
        var outcome = registration.SurfaceReturn.ReleaseReturnedOriginal(receipt, releaseBody =>
        {
            // Generic independent caller, exact returned receipt and original cleanup checks
            // have ALL succeeded before entering this existing original-cohort scope.
            var previous = nativeManagedCallbackScope;
            try
            {
                nativeManagedCallbackScope = new(registration.Lifetime, previous);
                return releaseBody(); // native window/deallocation, GCHandle.Free and End all remain inside
            }
            finally { nativeManagedCallbackScope = previous; }
        });
        registration.ResourceRelease = outcome; // commitment remains recorded even with an earlier callback fault
        if (outcome.ReleaseFailure is { } release) registration.Lifetime.RetainFailure(release);
        if (outcome.PriorCallbackFailure is { } callback) registration.Lifetime.RetainFailure(callback);
        if (outcome.FailureSinkFailure is { } sinkFailure) registration.Lifetime.RetainFailure(sinkFailure);
        if (!outcome.NativeHandleReleased || !outcome.ManagedContextReleased || outcome.ReleaseFailure is not null)
            throw new InvalidOperationException("Original native context release remains held.", outcome.ReleaseFailure);
        if (registration.Lifetime.FirstFailure is { } first)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    private static bool TryRetireSettledNativeCohortForRebind()
    {
        Dispatcher.UIThread.VerifyAccess();
        var original = Volatile.Read(ref nativeManagedRegistration);
        if (original is null || original.Lifetime.IsOpen) return true;
        // Core Released alone is insufficient: the actual backend call/GCHandle.Free/End,
        // managed cleanup and cached encompassing VM flight must all have returned successfully.
        if (!original.ManagedCleanupSucceeded || !original.Owner.IsNativeManagedBridgeDisposalSucceeded ||
            original.ResourceRelease is not { NativeHandleReleased: true, ManagedContextReleased: true, ReleaseFailure: null }) return false;
        Volatile.Write(ref nativeManagedRegistration, null);
        nativeAccessibilityInstallAttempted = false;
        return true;
    }

    private static bool CanInstallForViewModel(string stage, MainWindowViewModel? viewModel)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            AppStartupTrace.Write($"{stage}: native accessibility bridge held; install requires the UI thread.");
            return false;
        }

        if (Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0)
        {
            AppStartupTrace.Write($"{stage}: native accessibility bridge held; UI dispatcher is shutting down.");
            return false;
        }

        if (!TryRetireSettledNativeCohortForRebind())
        {
            AppStartupTrace.Write($"{stage}: original native return/cleanup flight still owns the binding.");
            return false;
        }
        var registered = subscribedViewModel;
        var reference = viewModelReference;
        if ((reference is null) != (registered is null) ||
            (reference is not null &&
             (!reference.TryGetTarget(out var target) || !ReferenceEquals(target, registered))))
        {
            AppStartupTrace.Write($"{stage}: native accessibility bridge held; registered owner is unavailable or inconsistent.");
            return false;
        }

        if (registered is not null && !registered.IsNativeAccessibilityBridgeBindingEligible)
        {
            AppStartupTrace.Write($"{stage}: native accessibility bridge held; registered owner is not on its live UI actor.");
            return false;
        }

        if (viewModel is null)
        {
            if (registered is null)
            {
                AppStartupTrace.Write($"{stage}: native accessibility bridge held; no registered owner is available.");
                return false;
            }

            return true;
        }

        if (!viewModel.IsNativeAccessibilityBridgeBindingEligible)
        {
            AppStartupTrace.Write($"{stage}: native accessibility bridge held; requested owner is not on its live UI actor.");
            return false;
        }

        if (registered is not null && !ReferenceEquals(registered, viewModel))
        {
            AppStartupTrace.Write($"{stage}: native accessibility bridge held; replacing a registered owner requires native teardown.");
            return false;
        }

        if (registered is null && nativeAccessibilityInstallAttempted)
        {
            AppStartupTrace.Write($"{stage}: native accessibility bridge held; an ownerless native install was already attempted.");
            return false;
        }

        return true;
    }

    private static bool TryConfirmNativeReminderTokenCapability(string stage)
    {
        if (nativeReminderActionTokenEntryPointUnavailable) return false;
        if (nativeReminderActionTokenCapabilityVerified) return true;

        try
        {
            // Probe before installing the custom AX tree. The empty token does
            // not enable a reminder action and no ViewModel is published yet.
            TapalSetAvaloniaNativeAccessibilitySelectedMessageReminderActionTokenV1(string.Empty);
            nativeReminderActionTokenCapabilityVerified = true;
            return true;
        }
        catch (DllNotFoundException exception)
        {
            nativeReminderActionTokenEntryPointUnavailable = true;
            AppStartupTrace.Write($"{stage}: custom native accessibility bridge withheld; reminder token library unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            nativeReminderActionTokenEntryPointUnavailable = true;
            AppStartupTrace.Write($"{stage}: custom native accessibility bridge withheld; reminder token entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: custom native accessibility bridge withheld; reminder token capability probe failed", exception);
        }

        return false;
    }

    public static void TryRefreshForCurrentViewModel(string stage)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        QueueAccessibilityStateRefresh(stage);
    }

    private static bool RegisterViewModel(string stage, MainWindowViewModel viewModel, Window originalHost, IntPtr originalWindow)
    {
        if (!CanInstallForViewModel(stage, viewModel)) return false;
        if (ReferenceEquals(subscribedViewModel, viewModel))
            return nativeManagedRegistration is { Attached: true } current && current.Lifetime.IsOpen;
        var lifetime = viewModel.NativeManagedBridgeLifetime;
        if (!lifetime.IsOpen) return false;
        // Freeze the complete primary and initial child cohort before the first
        // add accessor. No source is recovered from the VM after an add callback.
        var confirmation = viewModel.DestructiveConfirmation;
        INotifyCollectionChanged folders = viewModel.Folders;
        var clients = viewModel.McpClients;
        var backlog = viewModel.SyncBacklog;
        var held = viewModel.HeldSendReviewItems;
        var onboarding = viewModel.Onboarding;
        var composer = viewModel.Composer;
        var attachments = composer.Attachments;
        var files = viewModel.AttachmentMemoryItems;
        var reminderRow = viewModel.SelectedMessage;
        // Match the existing dictionary/current reconciliation equality policy.
        var initialHeld = held.Distinct().ToArray();
        var initialFile = files.Count == 0 ? null : files[0];
        var foldersEpoch = Interlocked.Increment(ref folderSubscriptionEpoch);
        var clientsEpoch = Interlocked.Increment(ref mcpClientSubscriptionEpoch);
        var onboardingEpoch = Interlocked.Increment(ref onboardingSubscriptionEpoch);
        var composerEpoch = Interlocked.Increment(ref composerSubscriptionEpoch);
        var attachmentsEpoch = Interlocked.Increment(ref composerAttachmentsSubscriptionEpoch);
        var filesEpoch = Interlocked.Increment(ref nativeFilesSubscriptionEpoch);
        var queueEpoch = Interlocked.Increment(ref queueReviewSubscriptionEpoch);
        long reminderEpoch;
        long initialReminderRowEpoch;
        lock (NativeReminderActionGate)
        {
            reminderEpoch = ++reminderViewModelSubscriptionEpoch;
            initialReminderRowEpoch = ++nativeReminderRowSubscriptionEpoch;
            nativeReminderActionRevision++;
            publishedNativeReminderAction = null;
        }
        var registration = new NativeManagedRegistration(viewModel, originalHost, originalWindow);
        registration.Primary.Begin();
        registration.Reminder.Begin();
        var heldChildren = initialHeld.Select(item => new NativeHeldSendItemSubscription(viewModel, item, queueEpoch)).ToArray();
        var fileChild = initialFile is null ? null : new NativeFilesItemSubscription(viewModel, initialFile, filesEpoch);
        PropertyChangedEventHandler vmHandler = (sender, args) => TryRunNativeManaged(lifetime, () =>
        {
            OnNativeFilesOwnerPropertyChanged(sender, args.PropertyName, viewModel, filesEpoch);
            OnReminderViewModelPropertyChanged(sender, args, viewModel, reminderEpoch);
            OnViewModelPropertyChanged(sender, args, viewModel, reminderEpoch);
        });
        PropertyChangedEventHandler confirmationHandler = (sender, args) => TryRunNativeManaged(lifetime, () =>
        {
            if (ReferenceEquals(sender, confirmation) &&
                string.Equals(args.PropertyName, nameof(DestructiveConfirmationPresentation.IsOpen), StringComparison.Ordinal))
                OnViewModelPropertyChanged(viewModel,
                    new PropertyChangedEventArgs(nameof(MainWindowViewModel.IsDestructiveConfirmationOpen)), viewModel, reminderEpoch);
        });
        NotifyCollectionChangedEventHandler foldersHandler = (sender, _) => TryRunNativeManaged(lifetime,
            () => OnFoldersCollectionChanged(sender, folders, viewModel, foldersEpoch));
        NotifyCollectionChangedEventHandler clientsHandler = (sender, _) => TryRunNativeManaged(lifetime,
            () => OnMcpClientsCollectionChanged(sender, clients, viewModel, clientsEpoch));
        NotifyCollectionChangedEventHandler backlogHandler = (sender, _) => TryRunNativeManaged(lifetime,
            () => OnSyncBacklogCollectionChanged(sender, backlog, viewModel, queueEpoch));
        NotifyCollectionChangedEventHandler heldHandler = (sender, _) => TryRunNativeManaged(lifetime,
            () => OnHeldSendReviewCollectionChanged(sender, held, viewModel, queueEpoch));
        PropertyChangedEventHandler onboardingHandler = (sender, args) => TryRunNativeManaged(lifetime,
            () => OnOnboardingPropertyChanged(sender, args.PropertyName, onboarding, viewModel, onboardingEpoch));
        PropertyChangedEventHandler composerHandler = (sender, args) => TryRunNativeManaged(lifetime,
            () => OnComposerPropertyChanged(sender, args.PropertyName, composer, viewModel, composerEpoch));
        NotifyCollectionChangedEventHandler attachmentsHandler = (sender, _) => TryRunNativeManaged(lifetime,
            () => OnComposerAttachmentsChanged(sender, attachments, viewModel, attachmentsEpoch));
        EventHandler shutdownHandler = (sender, args) => TryRunNativeManaged(lifetime,
            () => OnAccessibilityDispatcherShutdownStarted(sender, args));
        (Action Add, Action Remove)[] primary =
        [
            (() => Dispatcher.UIThread.ShutdownStarted += shutdownHandler, () => Dispatcher.UIThread.ShutdownStarted -= shutdownHandler),
            (() => viewModel.PropertyChanged += vmHandler, () => viewModel.PropertyChanged -= vmHandler),
            (() => confirmation.PropertyChanged += confirmationHandler, () => confirmation.PropertyChanged -= confirmationHandler),
            (() => folders.CollectionChanged += foldersHandler, () => folders.CollectionChanged -= foldersHandler),
            (() => clients.CollectionChanged += clientsHandler, () => clients.CollectionChanged -= clientsHandler),
            (() => backlog.CollectionChanged += backlogHandler, () => backlog.CollectionChanged -= backlogHandler),
            (() => held.CollectionChanged += heldHandler, () => held.CollectionChanged -= heldHandler),
            (() => onboarding.PropertyChanged += onboardingHandler, () => onboarding.PropertyChanged -= onboardingHandler),
            (() => composer.PropertyChanged += composerHandler, () => composer.PropertyChanged -= composerHandler),
            (() => attachments.CollectionChanged += attachmentsHandler, () => attachments.CollectionChanged -= attachmentsHandler)
        ];
        var fileSources = CaptureNativeFilesSourceSubscriptions(viewModel, filesEpoch, files);
        PropertyChangedEventHandler? reminderHandler = reminderRow is null ? null :
            (sender, _) => TryRunNativeManaged(lifetime,
                () => OnNativeReminderRowPropertyChanged(sender, reminderRow, viewModel, reminderEpoch,
                    initialReminderRowEpoch));
        Interlocked.Increment(ref queueReviewNotificationRevision);
        Volatile.Write(ref publishedQueueReview, null);
        HoldNativeFilesFirstPublication(clearPending: true);
        Volatile.Write(ref nativeFilesAppliedRevision, Volatile.Read(ref nativeFilesNotificationRevision));
        lock (AccessibilityRefreshGate)
        {
            pendingMcpClientChange = false;
            pendingMcpClientOwner = null;
            pendingViewModelWork = ViewModelNotificationWork.None;
            pendingViewModelOwner = null;
            Volatile.Write(ref mainAgentAppliedRevision, Volatile.Read(ref mainAgentNotificationRevision));
            Volatile.Write(ref mainQueueAppliedRevision, Volatile.Read(ref mainQueueNotificationRevision));
            pendingQueueReviewWork = QueueReviewNotificationWork.None;
            pendingQueueReviewOwner = null;
            Volatile.Write(ref queueReviewAppliedRevision, Volatile.Read(ref queueReviewNotificationRevision));
        }
        Interlocked.Increment(ref mcpClientChangeRevision);
        nativeHeldSendRows.Clear();
        nativeBacklogRows.Clear();
        heldSendNativePageFromNewest = 0;
        backlogNativePageFromNewest = 0;
        queueReviewStateDirty = true;
        lastPreparedDraftAccessibilityState = null;
        preparedDraftNativePageIndex = 0;
        preparedDraftNativeReviewToken = string.Empty;
        agentClientChoicePageIndex = 0;
        lastAgentChoiceRows = null;
        subscribedViewModel = viewModel;
        viewModelReference = new(viewModel);
        subscribedOnboarding = onboarding;
        subscribedComposer = composer;
        subscribedComposerAttachments = attachments;
        subscribedSyncBacklog = backlog;
        subscribedHeldSendReview = held;
        subscribedNativeFilesOwner = viewModel;
        subscribedNativeFilesSource = files;
        observedNativeReminderOwner = viewModel;
        observedNativeReminderRow = reminderRow;
        foreach (var child in heldChildren) observedHeldSendReviewItems.Add(child.Item, child);
        subscribedNativeFilesFirstItem = fileChild;
        // Release-publication makes the complete captured cohort visible at once.
        Volatile.Write(ref nativeManagedRegistration, registration);
        try
        {
            foreach (var pair in primary.Concat(fileSources))
                if (!lifetime.IsOpen || !registration.Primary.TryAdd(pair.Add, pair.Remove)) return false;
            if (reminderRow is not null && reminderHandler is not null && lifetime.IsOpen)
                registration.Reminder.TryAdd(() => reminderRow.PropertyChanged += reminderHandler,
                    () => reminderRow.PropertyChanged -= reminderHandler);
            foreach (var child in heldChildren)
                if (lifetime.IsOpen) child.Attach();
            if (lifetime.IsOpen) fileChild?.Attach();
            registration.Attached = lifetime.IsOpen;
            if (registration.Attached) InvalidateNativeReminderAction("Native reminder owner changed");
            return registration.Attached;
        }
        catch (Exception error)
        {
            registration.AcquisitionFailure ??= error;
            lifetime.CloseAdmission();
            throw;
        }
    }

    private static void OnReminderViewModelPropertyChanged(
        object? sender, PropertyChangedEventArgs args, MainWindowViewModel owner, long epoch)
    {
        if (!ReferenceEquals(sender, owner) ||
            Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0 ||
            !(string.IsNullOrEmpty(args.PropertyName) ||
             string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedMessage), StringComparison.Ordinal) ||
             string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasSelectedMessage), StringComparison.Ordinal) ||
             string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedAccount), StringComparison.Ordinal) ||
             string.Equals(args.PropertyName, nameof(MainWindowViewModel.ReminderDelayDays), StringComparison.Ordinal) ||
             string.Equals(args.PropertyName, nameof(MainWindowViewModel.FollowUpDelayDays), StringComparison.Ordinal) ||
             string.Equals(args.PropertyName, nameof(MainWindowViewModel.FollowUpNote), StringComparison.Ordinal) ||
             string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsFirstRunOnboardingActive), StringComparison.Ordinal) ||
             string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsInboxMailLayoutVisible), StringComparison.Ordinal) ||
             string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsResponsiveContentWorkspaceVisible), StringComparison.Ordinal) ||
             string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasRealAccounts), StringComparison.Ordinal))) return;

        // Property notifications can arrive on the publisher thread. Revoke
        // admission before posting; a stale owner cannot clear a new token.
        lock (NativeReminderActionGate)
        {
            if (epoch != reminderViewModelSubscriptionEpoch ||
                Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0) return;
            nativeReminderActionRevision++;
            publishedNativeReminderAction = null;
        }
        QueueAccessibilityStateRefresh("Native reminder selection or form changed");
    }

    private static void OnViewModelPropertyChanged(
        object? sender, PropertyChangedEventArgs args, MainWindowViewModel owner, long epoch)
    {
        if (!ReferenceEquals(sender, owner) ||
            epoch != Volatile.Read(ref reminderViewModelSubscriptionEpoch) ||
            Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0) return;
        var work = ClassifyViewModelNotification(args);
        if (work == ViewModelNotificationWork.None) return;
        lock (AccessibilityRefreshGate)
        {
            if (epoch != Volatile.Read(ref reminderViewModelSubscriptionEpoch) ||
                Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0) return;
            if (pendingViewModelWork == ViewModelNotificationWork.None ||
                pendingViewModelEpoch != epoch || !ReferenceEquals(pendingViewModelOwner, owner))
            {
                pendingViewModelOwner = owner;
                pendingViewModelEpoch = epoch;
                pendingViewModelWork = ViewModelNotificationWork.None;
                pendingViewModelAgentRevision = Volatile.Read(ref mainAgentNotificationRevision);
                pendingViewModelQueueRevision = Volatile.Read(ref mainQueueNotificationRevision);
            }
            pendingViewModelWork |= work;
            if ((work & AgentViewModelNotificationWork) != 0)
            {
                // Replace immediate off-actor map clearing with admission
                // refusal until the captured notification is applied on UI.
                pendingViewModelAgentRevision = Interlocked.Increment(ref mainAgentNotificationRevision);
                Interlocked.Increment(ref mcpClientChangeRevision);
            }
            if ((work & ViewModelNotificationWork.QueueReview) != 0)
                pendingViewModelQueueRevision = Interlocked.Increment(ref mainQueueNotificationRevision);
        }
        QueueAccessibilityStateRefresh("Onboarding accessibility state changed");
    }

    private static ViewModelNotificationWork ClassifyViewModelNotification(PropertyChangedEventArgs args)
    {
        var work = ViewModelNotificationWork.None;
        if (string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedMcpPolicy), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedMcpConfigTarget), StringComparison.Ordinal))
            work |= ViewModelNotificationWork.AgentChoices;
        if (string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedMcpClient), StringComparison.Ordinal))
            work |= ViewModelNotificationWork.AgentSelectedClient;
        if (string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsAgentsSection), StringComparison.Ordinal))
            work |= ViewModelNotificationWork.AgentSettingsVisibility;
        if (string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsFirstRunOnboardingActive), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsDiagnosticsSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasMoreSyncBacklogItems), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasMoreHeldSendItems), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasHeldSendReviewOrMore), StringComparison.Ordinal))
            work |= ViewModelNotificationWork.QueueReview;
        if (string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsOnboardingLocalReviewRequested), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsOnboardingLocalReviewVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedSettingsSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.MailImportPath), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.MailImportStatus), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.MailImportReviewSummary), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsMailImportRunning), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedMboxImportPolicy), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.BlockRemoteContent), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.RequireAttachmentConfirmation), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsAiEnabled), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsLocalEmbeddingsEnabled), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.ShellLocalization), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanChangeInterfaceLanguage), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsFirstRunOnboardingActive), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsOnboardingWelcomeStep), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSampleWalkthroughVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SampleWalkthroughStepTitle), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsOnboardingSetupStep), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsAccountOnboardingStep), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsFinishOnboardingStep), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.OnboardingPrimaryActionLabel), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsAccountSetupRecoveryVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasAccountSetupClosePostponedNotice), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasAccountSetupKeepActivity), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.AccountSetupKeepActivityCaption), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.AccountSetupClosePostponedCaption), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.AccountSetupRecoveryTitle), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.AccountSetupRecoveryDetail), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.AccountSetupRecoveryRetryLabel), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanRetryAccountSetup), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanReviewAccountSetup), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsMailWorkspaceVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsExecutiveHomeVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsInboxMailLayoutVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSidebarVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsMessageListVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsMessageListPaneVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsResponsiveMessageListPaneVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsResponsiveContentWorkspaceVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsContentWorkspaceVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsStatusBarVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsCompanionInspectorOpen), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasRealAccounts), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsComposerOpen), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanQueueComposerOperation), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanSendComposerOperation), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasPreparedDraftRecovery), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanReviewDraftPublication), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanExportPreparedDraftRecovery), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.DraftPublicationReviewSummary), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsPreparedDraftReviewOpen), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.PreparedDraftReviewText), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedAccount), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SearchText), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsCommandPaletteOpen), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CommandPaletteQuery), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanRunSelectedCommandPaletteAction), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsRightRailVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsFilesInspector), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.AttachmentMemorySearchText), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsAttachmentMemoryCurrentAccountOnly), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.AttachmentMemoryCompanionSummary), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsConnectedDailyBriefVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasConnectedDailyBriefUnread), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasConnectedDailyBriefPriorityItem), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsDailyBriefCorrectionEditorOpen), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanSaveDailyBriefCorrection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanUndoDailyBriefCorrection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasSelectedMessage), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedMessage), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedMessageDetail), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.VisibleSelectedMessageDetail), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasVisibleSelectedMessage), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsDestructiveConfirmationOpen), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsCleanSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsCleaningAssistantScanRunning), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasVisibleCleaningGroups), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanApplyCleaningAction), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsCleaningOverviewDetailsExpanded), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsCleaningDecisionDetailsExpanded), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsCleaningReplayCancellationAvailable), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsCleaningReplayPauseAvailable), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsCleaningReplayResumeAvailable), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsCleaningActionConfirmationOpen), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsAuditSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedSettingsSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsGeneralSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsMailSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsComposingSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsRulesSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsSafetySection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsCleanupSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsAgentsSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsDiagnosticsSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsViewingSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsPrivacySection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanReviewProviderContentRecovery), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanStopReviewedProviderContentAttempts), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanCancelProviderContentRecovery), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.ProviderContentRecoveryStatus), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsAccountLifecycleBusy), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsAccountRemovalConfirmationOpen), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.KeepLocalMailAfterAccountRemoval), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.MailRuleName), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.MailRulePattern), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.MailRuleScopeSummary), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.NativeRulesAttemptStatus), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.MailRulesOriginalResultDetails), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.MailRulesOriginalResultListText), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.MailRulesOriginalResultDisplayStamp), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanAcknowledgeOriginalMailRulesResult), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsMailRuleEditorHeldForReview), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsMailRuleEditorCreateAvailable), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsMailRuleEditorCreateArmed), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsMailRuleEditorCopyAvailable), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsMailRuleEditorCopyArmed), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsMailRuleEditorRebaseAvailable), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsMailRuleEditorRebaseArmed), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsMailRuleEditorDiscardArmed), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.NativeHeldMailRuleActionToken), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SenderPreferenceEmail), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SenderPreferenceNote), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SenderNotificationEmail), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SenderNotificationNote), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedSenderNotificationMode), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsBlockedSenderApplyConfirmationOpen), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedMcpClient), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedMcpPolicy), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedMcpConfigTarget), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.McpOneTimeToken), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedSyncBacklogItem), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasSelectedSyncBacklogItem), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanCancelSelectedSyncBacklogItem), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanRetrySelectedSyncBacklogItem), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasMoreSyncBacklogItems), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasMoreHeldSendItems), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsReviewedOperationRetryConfirmationOpen), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedThemeMode), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedDensity), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.MessagePreviewLineCount), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsConversationGroupingEnabled), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.MarkSelectedMessageRead), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.ReaderHeaderMode), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.UseSmartAddresses), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.EmphasizeUnreadMessages), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.ShowReaderSummaryPreview), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsReducedMotionEnabled), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsHighContrastEnabled), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.BlockRemoteContent), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.RequireAttachmentConfirmation), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsAiEnabled), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsLocalEmbeddingsEnabled), StringComparison.Ordinal))
        {
            work |= ViewModelNotificationWork.Refresh;
        }
        return work;
    }

    private static void ObserveNativeReminderRow(
        MainWindowViewModel? owner, MessageRowViewModel? row, long ownerEpoch)
    {
        if (!Dispatcher.UIThread.CheckAccess()) throw new StatusPresentationAffinityException();
        var registration = nativeManagedRegistration;
        if (registration is null || !registration.Lifetime.IsOpen ||
            !ReferenceEquals(registration.Owner, owner)) return;
        owner?.AssertNativeAccessibilityActor();
        if (ReferenceEquals(observedNativeReminderOwner, owner) && ReferenceEquals(observedNativeReminderRow, row)) return;
        long rowEpoch;
        lock (NativeReminderActionGate)
        {
            rowEpoch = ++nativeReminderRowSubscriptionEpoch;
            nativeReminderActionRevision++;
            publishedNativeReminderAction = null;
        }
        ClearNativeSubscriptions(registration.Reminder, ref registration.ReminderCleanupFailure);
        observedNativeReminderOwner = owner;
        observedNativeReminderRow = row;
        registration.Reminder.Begin();
        if (owner is not null && row is not null)
        {
            var lifetime = registration.Lifetime;
            PropertyChangedEventHandler handler = (sender, _) => TryRunNativeManaged(lifetime,
                () => OnNativeReminderRowPropertyChanged(sender, row, owner, ownerEpoch, rowEpoch));
            registration.Reminder.TryAdd(() => row.PropertyChanged += handler, () => row.PropertyChanged -= handler);
        }
    }

    private static void OnNativeReminderRowPropertyChanged(
        object? sender, MessageRowViewModel row, MainWindowViewModel owner,
        long ownerEpoch, long rowEpoch)
    {
        if (!ReferenceEquals(sender, row) ||
            Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0) return;
        lock (NativeReminderActionGate)
        {
            if (ownerEpoch != reminderViewModelSubscriptionEpoch ||
                rowEpoch != nativeReminderRowSubscriptionEpoch ||
                !ReferenceEquals(Volatile.Read(ref subscribedViewModel), owner) ||
                Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0) return;
            nativeReminderActionRevision++;
            publishedNativeReminderAction = null;
        }
        QueueAccessibilityStateRefresh("Native reminder selected row changed");
    }

    private static void InvalidateNativeReminderAction(string stage)
    {
        lock (NativeReminderActionGate)
        {
            nativeReminderActionRevision++;
            publishedNativeReminderAction = null;
        }
        QueueAccessibilityStateRefresh(stage);
    }

    private static void OnComposerPropertyChanged(
        object? sender, string? propertyName, ComposeDraftViewModel source,
        MainWindowViewModel owner, long epoch)
    {
        // Publisher-thread callbacks inspect identity and immutable names only.
        // Composer content is read by the existing coalesced UI publication.
        if (!ReferenceEquals(sender, source) ||
            epoch != Volatile.Read(ref composerSubscriptionEpoch) ||
            !ReferenceEquals(Volatile.Read(ref subscribedComposer), source) ||
            !ReferenceEquals(Volatile.Read(ref subscribedViewModel), owner) ||
            Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0) return;
        if (string.Equals(propertyName, nameof(ComposeDraftViewModel.To), StringComparison.Ordinal) ||
            string.Equals(propertyName, nameof(ComposeDraftViewModel.Subject), StringComparison.Ordinal) ||
            string.Equals(propertyName, nameof(ComposeDraftViewModel.Body), StringComparison.Ordinal))
        {
            QueueAccessibilityStateRefresh("Composer field accessibility state changed");
        }
    }

    private static void OnComposerAttachmentsChanged(
        object? sender, object source, MainWindowViewModel owner, long epoch)
    {
        if (!ReferenceEquals(sender, source) ||
            epoch != Volatile.Read(ref composerAttachmentsSubscriptionEpoch) ||
            !ReferenceEquals(Volatile.Read(ref subscribedComposerAttachments), source) ||
            !ReferenceEquals(Volatile.Read(ref subscribedViewModel), owner) ||
            Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0) return;
        QueueAccessibilityStateRefresh("Composer attachment accessibility state changed");
    }

    private static void OnFoldersCollectionChanged(
        object? sender, object source, MainWindowViewModel owner, long epoch)
    {
        // The publisher can run off the UI actor. Inspect only immutable
        // subscription identity here; the coalesced UI refresh reads folders.
        if (!ReferenceEquals(sender, source) ||
            Volatile.Read(ref folderSubscriptionEpoch) != epoch ||
            !ReferenceEquals(Volatile.Read(ref subscribedViewModel), owner) ||
            Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0) return;
        QueueAccessibilityStateRefresh("Mailbox filter accessibility state changed");
    }

    private static void OnMcpClientsCollectionChanged(
        object? sender, object source, MainWindowViewModel owner, long epoch)
    {
        // The event can arrive on a publisher thread. Capture only immutable
        // subscription identity here; native choice maps stay UI-owned.
        if (!ReferenceEquals(sender, source) ||
            Volatile.Read(ref mcpClientSubscriptionEpoch) != epoch ||
            Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0) return;
        Interlocked.Increment(ref mcpClientChangeRevision);
        lock (AccessibilityRefreshGate)
        {
            if (Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0) return;
            if (!pendingMcpClientChange || epoch >= pendingMcpClientEpoch)
            {
                pendingMcpClientChange = true;
                pendingMcpClientOwner = owner;
                pendingMcpClientEpoch = epoch;
            }
        }
        QueueAccessibilityStateRefresh("Helper app choices changed");
    }

    private static void OnSyncBacklogCollectionChanged(
        object? sender, object source, MainWindowViewModel owner, long epoch)
    {
        if (!ReferenceEquals(sender, source) ||
            !ReferenceEquals(Volatile.Read(ref subscribedSyncBacklog), source)) return;
        QueueReviewNotification(owner, epoch, QueueReviewNotificationWork.BacklogCollection,
            "Diagnostics backlog accessibility state changed");
    }

    private static void OnHeldSendReviewCollectionChanged(
        object? sender, object source, MainWindowViewModel owner, long epoch)
    {
        if (!ReferenceEquals(sender, source) ||
            !ReferenceEquals(Volatile.Read(ref subscribedHeldSendReview), source)) return;
        QueueReviewNotification(owner, epoch, QueueReviewNotificationWork.HeldCollection,
            "Held send review accessibility state changed");
    }

    private static void QueueReviewNotification(
        MainWindowViewModel owner, long epoch, QueueReviewNotificationWork work, string stage,
        NativeHeldSendItemSubscription? itemSubscription = null)
    {
        // Notification producers only revoke admission and retain finite work
        // flags. The UI turn owns maps, paging and item subscription changes.
        lock (AccessibilityRefreshGate)
        {
            if (epoch != Volatile.Read(ref queueReviewSubscriptionEpoch) ||
                !ReferenceEquals(Volatile.Read(ref subscribedViewModel), owner) ||
                Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0 ||
                (itemSubscription is not null && itemSubscription.IsRetired)) return;
            if (pendingQueueReviewWork == QueueReviewNotificationWork.None ||
                pendingQueueReviewEpoch != epoch || !ReferenceEquals(pendingQueueReviewOwner, owner))
            {
                pendingQueueReviewOwner = owner;
                pendingQueueReviewEpoch = epoch;
                pendingQueueReviewWork = QueueReviewNotificationWork.None;
            }
            pendingQueueReviewWork |= work;
            pendingQueueReviewRevision = Interlocked.Increment(ref queueReviewNotificationRevision);
        }
        QueueAccessibilityStateRefresh(stage);
    }

    private static void RefreshHeldSendReviewItemSubscriptions(MainWindowViewModel owner, long epoch)
    {
        if (!Dispatcher.UIThread.CheckAccess() ||
            epoch != Volatile.Read(ref queueReviewSubscriptionEpoch) ||
            !ReferenceEquals(subscribedViewModel, owner) ||
            !owner.IsNativeAccessibilityBridgeBindingEligible) return;
        owner.AssertNativeAccessibilityActor();
        var current = owner.HeldSendReviewItems;
        if (!ReferenceEquals(subscribedHeldSendReview, current)) return;
        foreach (var pair in observedHeldSendReviewItems.ToArray())
        {
            if (current.Contains(pair.Key)) continue;
            pair.Value.Retire();
            observedHeldSendReviewItems.Remove(pair.Key);
        }
        foreach (var item in current)
        {
            if (observedHeldSendReviewItems.ContainsKey(item)) continue;
            var subscription = new NativeHeldSendItemSubscription(owner, item, epoch);
            observedHeldSendReviewItems.Add(item, subscription);
            subscription.Attach();
        }
    }

    private static void OnHeldSendReviewItemPropertyChanged(
        object? sender, string? propertyName, NativeHeldSendItemSubscription subscription)
    {
        if (!ReferenceEquals(sender, subscription.Item) ||
            !string.Equals(propertyName, nameof(HeldSendReviewItemViewModel.Detail), StringComparison.Ordinal)) return;
        QueueReviewNotification(subscription.Owner, subscription.Epoch, QueueReviewNotificationWork.HeldItem,
            "Held send review detail changed", subscription);
    }

    private static void OnHeldSendReviewCommandCanExecuteChanged(
        object? sender, NativeHeldSendItemSubscription subscription)
    {
        if (!ReferenceEquals(sender, subscription.Command)) return;
        QueueReviewNotification(subscription.Owner, subscription.Epoch, QueueReviewNotificationWork.HeldItem,
            "Held send review action availability changed", subscription);
    }

    private static void OnOnboardingPropertyChanged(
        object? sender, string? propertyName, OnboardingViewModel source,
        MainWindowViewModel owner, long epoch)
    {
        // The Secret notification is classified by name; no credential value
        // or event args cross into the queued refresh.
        if (!ReferenceEquals(sender, source) ||
            epoch != Volatile.Read(ref onboardingSubscriptionEpoch) ||
            !ReferenceEquals(Volatile.Read(ref subscribedOnboarding), source) ||
            !ReferenceEquals(Volatile.Read(ref subscribedViewModel), owner) ||
            Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0) return;
        if (string.Equals(propertyName, nameof(OnboardingViewModel.EmailAddress), StringComparison.Ordinal) ||
            string.Equals(propertyName, nameof(OnboardingViewModel.CredentialUserName), StringComparison.Ordinal) ||
            string.Equals(propertyName, nameof(OnboardingViewModel.Secret), StringComparison.Ordinal) ||
            string.Equals(propertyName, nameof(OnboardingViewModel.IsAdvancedServerSettingsOpen), StringComparison.Ordinal) ||
            string.Equals(propertyName, nameof(OnboardingViewModel.SelectedProvider), StringComparison.Ordinal) ||
            string.Equals(propertyName, nameof(OnboardingViewModel.IncomingHost), StringComparison.Ordinal) ||
            string.Equals(propertyName, nameof(OnboardingViewModel.IncomingPort), StringComparison.Ordinal) ||
            string.Equals(propertyName, nameof(OnboardingViewModel.OutgoingHost), StringComparison.Ordinal) ||
            string.Equals(propertyName, nameof(OnboardingViewModel.OutgoingPort), StringComparison.Ordinal))
        {
            QueueAccessibilityStateRefresh("Setup account field accessibility state changed");
        }
    }

    private static void OnAccessibilityDispatcherShutdownStarted(object? sender, EventArgs args)
    {
        Volatile.Read(ref nativeManagedRegistration)?.Lifetime.CloseAdmission();
        Volatile.Write(ref accessibilityDispatcherShuttingDown, 1);
        WithdrawShellLocalization("Native shell localization dispatcher shutdown");
        shellLocalizationHost = null;
        shellLocalizationHostOwner = null;
        shellLocalizationHostAttachment = 0;
        HoldNativeFilesFirstPublication(clearPending: true);
        lock (AccessibilityRefreshGate)
        {
            accessibilityRefreshQueued = false;
            pendingMcpClientChange = false;
            pendingMcpClientOwner = null;
            pendingViewModelWork = ViewModelNotificationWork.None;
            pendingViewModelOwner = null;
            pendingQueueReviewWork = QueueReviewNotificationWork.None;
            pendingQueueReviewOwner = null;
        }
        lock (NativeReminderActionGate)
        {
            nativeReminderActionRevision++;
            publishedNativeReminderAction = null;
        }
        Interlocked.Increment(ref mcpClientChangeRevision);
        Interlocked.Increment(ref queueReviewNotificationRevision);
        Volatile.Write(ref publishedQueueReview, null);
        lastAgentChoiceRows = null;
        AppStartupTrace.Write("Native accessibility UI dispatcher is shutting down; pending refresh held.");
    }

    private static void QueueAccessibilityStateRefresh(string stage)
    {
        if (Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0)
        {
            lock (NativeReminderActionGate)
            {
                nativeReminderActionRevision++;
                publishedNativeReminderAction = null;
            }
            return;
        }
        var registration = Volatile.Read(ref nativeManagedRegistration);
        if (registration is null || !registration.Lifetime.IsOpen) return;
        var lifetime = registration.Lifetime;
        lock (AccessibilityRefreshGate)
        {
            if (!lifetime.IsOpen || Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0) return;
            queuedAccessibilityRefreshStage = stage;
            if (accessibilityRefreshQueued)
            {
                return;
            }

            accessibilityRefreshQueued = true;
        }

        try
        {
            QueueNativeManagedTurn(lifetime,
                () =>
                {
                    string queuedStage;
                    MainWindowViewModel? changedMcpClientOwner;
                    long changedMcpClientEpoch;
                    lock (AccessibilityRefreshGate)
                    {
                        accessibilityRefreshQueued = false;
                        queuedStage = queuedAccessibilityRefreshStage;
                        changedMcpClientOwner = pendingMcpClientChange
                            ? pendingMcpClientOwner : null;
                        changedMcpClientEpoch = pendingMcpClientEpoch;
                        pendingMcpClientChange = false;
                        pendingMcpClientOwner = null;
                    }

                    try
                    {
                        ApplyPendingViewModelNotificationOnUi();
                        ApplyPendingQueueReviewNotificationOnUi();
                        ApplyPendingNativeFilesNotificationOnUi();
                        if (changedMcpClientOwner is not null)
                            ApplyMcpClientCollectionChangeOnUi(
                                changedMcpClientOwner, changedMcpClientEpoch);
                        TryUpdateOnboardingAccessibilityState(queuedStage);
                    }
                    catch (StatusPresentationAffinityException)
                    {
                        NeutralizeRefusedAccessibilityRefresh(queuedStage);
                    }
                    catch (Exception)
                    {
                        NeutralizeRefusedAccessibilityRefresh(queuedStage);
                        AppStartupTrace.Write($"{queuedStage}: native accessibility refresh outcome unconfirmed.");
                    }
                },
                DispatcherPriority.Background);
        }
        catch (Exception)
        {
            lock (AccessibilityRefreshGate)
            {
                accessibilityRefreshQueued = false;
                pendingMcpClientChange = false;
                pendingMcpClientOwner = null;
                // Keep one bounded main-VM intent for a later UI refresh. Its
                // agent admission fence stays closed if this post failed.
                if (Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0)
                {
                    pendingViewModelWork = ViewModelNotificationWork.None;
                    pendingViewModelOwner = null;
                    pendingQueueReviewWork = QueueReviewNotificationWork.None;
                    pendingQueueReviewOwner = null;
                }
            }
            lock (NativeReminderActionGate)
            {
                nativeReminderActionRevision++;
                publishedNativeReminderAction = null;
            }
            AppStartupTrace.Write($"{stage}: native accessibility refresh dispatch unavailable; native-visible state unconfirmed.");
        }
    }

    private static void ApplyPendingViewModelNotificationOnUi()
    {
        if (!Dispatcher.UIThread.CheckAccess() ||
            Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0) return;

        MainWindowViewModel? owner;
        long epoch;
        long agentRevision;
        long queueRevision;
        ViewModelNotificationWork work;
        lock (AccessibilityRefreshGate)
        {
            owner = pendingViewModelOwner;
            epoch = pendingViewModelEpoch;
            work = pendingViewModelWork;
            agentRevision = pendingViewModelAgentRevision;
            queueRevision = pendingViewModelQueueRevision;
            pendingViewModelWork = ViewModelNotificationWork.None;
            pendingViewModelOwner = null;
        }
        if (owner is null || work == ViewModelNotificationWork.None ||
            epoch != Volatile.Read(ref reminderViewModelSubscriptionEpoch) ||
            !ReferenceEquals(subscribedViewModel, owner) ||
            !owner.IsNativeAccessibilityBridgeBindingEligible) return;
        try
        {
            owner.AssertNativeAccessibilityActor();

            if ((work & ViewModelNotificationWork.AgentChoices) != 0)
                lastAgentChoiceRows = null;
            if ((work & ViewModelNotificationWork.AgentSelectedClient) != 0)
            {
                var selectedIndex = owner.SelectedMcpClient is { } selected
                    ? owner.McpClients.IndexOf(selected) : -1;
                agentClientChoicePageIndex = selectedIndex < 0 ? 0 : selectedIndex / AgentClientChoicePageSize;
                lastAgentChoiceRows = null;
            }
            if ((work & ViewModelNotificationWork.AgentSettingsVisibility) != 0 &&
                (!owner.IsSettingsSection || !owner.IsSettingsAgentsSection))
            {
                agentClientChoicePageIndex = 0;
                lastAgentChoiceRows = null;
            }
            if ((work & ViewModelNotificationWork.QueueReview) != 0)
            {
                queueReviewStateDirty = true;
                Volatile.Write(ref mainQueueAppliedRevision, queueRevision);
            }
            if ((work & AgentViewModelNotificationWork) != 0)
                Volatile.Write(ref mainAgentAppliedRevision, agentRevision);
        }
        catch
        {
            if ((work & ViewModelNotificationWork.QueueReview) != 0)
            {
                // Preserve this queue fence if an earlier unrelated UI map
                // effect refused. A later refresh can retry its dirty intent.
                lock (AccessibilityRefreshGate)
                {
                    if (epoch == Volatile.Read(ref reminderViewModelSubscriptionEpoch) &&
                        ReferenceEquals(subscribedViewModel, owner) &&
                        Volatile.Read(ref accessibilityDispatcherShuttingDown) == 0)
                    {
                        if (pendingViewModelWork == ViewModelNotificationWork.None)
                        {
                            pendingViewModelOwner = owner;
                            pendingViewModelEpoch = epoch;
                            pendingViewModelAgentRevision = Volatile.Read(ref mainAgentNotificationRevision);
                        }
                        pendingViewModelWork |= ViewModelNotificationWork.QueueReview;
                        pendingViewModelQueueRevision = Math.Max(pendingViewModelQueueRevision, queueRevision);
                    }
                }
            }
            throw;
        }
    }

    private static void ApplyPendingQueueReviewNotificationOnUi()
    {
        if (!Dispatcher.UIThread.CheckAccess() ||
            Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0) return;
        MainWindowViewModel? owner;
        long epoch;
        long revision;
        QueueReviewNotificationWork work;
        lock (AccessibilityRefreshGate)
        {
            owner = pendingQueueReviewOwner;
            epoch = pendingQueueReviewEpoch;
            work = pendingQueueReviewWork;
            revision = pendingQueueReviewRevision;
            pendingQueueReviewWork = QueueReviewNotificationWork.None;
            pendingQueueReviewOwner = null;
        }
        if (owner is null || work == QueueReviewNotificationWork.None ||
            epoch != Volatile.Read(ref queueReviewSubscriptionEpoch) ||
            !ReferenceEquals(subscribedViewModel, owner) ||
            !owner.IsNativeAccessibilityBridgeBindingEligible) return;
        try
        {
            owner.AssertNativeAccessibilityActor();
            if ((work & QueueReviewNotificationWork.BacklogCollection) != 0)
            {
                nativeBacklogRows.Clear();
                backlogNativePageFromNewest = 0;
            }
            if ((work & QueueReviewNotificationWork.HeldCollection) != 0)
            {
                nativeHeldSendRows.Clear();
                heldSendNativePageFromNewest = 0;
                RefreshHeldSendReviewItemSubscriptions(owner, epoch);
            }
            queueReviewStateDirty = true;
            Volatile.Write(ref queueReviewAppliedRevision, revision);
        }
        catch
        {
            // Keep the bounded intent for a later eligible UI retry. Partial
            // subscription/map work must not reopen native queue admission.
            lock (AccessibilityRefreshGate)
            {
                if (epoch == Volatile.Read(ref queueReviewSubscriptionEpoch) &&
                    ReferenceEquals(subscribedViewModel, owner) &&
                    Volatile.Read(ref accessibilityDispatcherShuttingDown) == 0)
                {
                    pendingQueueReviewOwner = owner;
                    pendingQueueReviewEpoch = epoch;
                    pendingQueueReviewWork |= work;
                    pendingQueueReviewRevision = Math.Max(pendingQueueReviewRevision, revision);
                }
            }
            throw;
        }
    }

    private static void ApplyMcpClientCollectionChangeOnUi(
        MainWindowViewModel owner, long epoch)
    {
        if (!Dispatcher.UIThread.CheckAccess() ||
            epoch != Volatile.Read(ref mcpClientSubscriptionEpoch) ||
            !ReferenceEquals(subscribedViewModel, owner) ||
            !owner.IsNativeAccessibilityBridgeBindingEligible) return;
        try { owner.AssertNativeAccessibilityActor(); }
        catch (StatusPresentationAffinityException) { return; }
        agentClientChoicePageIndex = 0;
        lastAgentChoiceRows = null;
    }

    private static void TryUpdateOnboardingAccessibilityState(string stage)
    {
        if (Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0)
        {
            lock (NativeReminderActionGate)
            {
                nativeReminderActionRevision++;
                publishedNativeReminderAction = null;
            }
            return;
        }
        if (!Dispatcher.UIThread.CheckAccess())
        {
            lock (NativeReminderActionGate)
            {
                nativeReminderActionRevision++;
                publishedNativeReminderAction = null;
            }
            AppStartupTrace.Write($"{stage}: native accessibility refresh held off UI; native-visible state unconfirmed.");
            return;
        }

        var reference = Volatile.Read(ref viewModelReference);
        if (reference is null || !reference.TryGetTarget(out var viewModel) ||
            !ReferenceEquals(subscribedViewModel, viewModel) ||
            !viewModel.IsNativeAccessibilityBridgeBindingEligible)
        {
            NeutralizeRefusedAccessibilityRefresh(stage);
            return;
        }
        try
        {
            viewModel.AssertNativeAccessibilityActor();
        }
        catch (StatusPresentationAffinityException)
        {
            NeutralizeRefusedAccessibilityRefresh(stage);
            return;
        }

        // Also consume retained work when a direct startup/UI refresh retries
        // after a failed post; no private values crossed the callback boundary.
        ApplyPendingViewModelNotificationOnUi();
        ApplyPendingQueueReviewNotificationOnUi();
        ApplyPendingNativeFilesNotificationOnUi();
        ObserveNativeReminderRow(viewModel, viewModel.SelectedMessage,
            Volatile.Read(ref reminderViewModelSubscriptionEpoch));
        var rightRailAvailable = viewModel.IsMailWorkspaceVisible &&
                                 !viewModel.IsFirstRunOnboardingActive;
        var paneTogglesVisible = viewModel.IsInboxMailLayoutVisible &&
                                 viewModel.HasRealAccounts &&
                                 !viewModel.IsFirstRunOnboardingActive;
        var mailboxFiltersVisible = viewModel.IsInboxMailLayoutVisible &&
                                    viewModel.HasRealAccounts &&
                                    viewModel.IsResponsiveMessageListPaneVisible &&
                                    !viewModel.IsFirstRunOnboardingActive;
        var mailboxFilterMask = BuildMailboxFilterMask(viewModel);
        var composeVisible = viewModel.IsMailWorkspaceVisible &&
                             viewModel.HasRealAccounts &&
                             !viewModel.IsFirstRunOnboardingActive;
        var composerOpen = composeVisible && viewModel.IsComposerOpen;
        var selectedMessageActionsVisible = viewModel.IsInboxMailLayoutVisible &&
                                            viewModel.IsResponsiveContentWorkspaceVisible &&
                                            viewModel.HasRealAccounts &&
                                            viewModel.HasSelectedMessage &&
                                            !viewModel.IsFirstRunOnboardingActive;
        var destructiveConfirmationVisible = viewModel.IsInboxMailLayoutVisible &&
                                             viewModel.HasRealAccounts &&
                                             viewModel.IsDestructiveConfirmationOpen &&
                                             !viewModel.IsFirstRunOnboardingActive;
        var filesVisible = rightRailAvailable &&
                           viewModel.IsCompanionInspectorOpen &&
                           viewModel.IsFilesInspector;
        try
        {
            var onboardingReviewMode = PublishOnboardingReviewState(viewModel);
            var sampleWalkthroughVisible = viewModel.IsSampleWalkthroughVisible;
            var sampleWalkthroughStage = viewModel.CanReviewSampleProtection ? 0 :
                viewModel.CanPreviewSampleCleanup ? 1 :
                viewModel.CanApplySampleCleanup ? 2 :
                viewModel.CanUndoSampleCleanup ? 3 :
                viewModel.CanReplaySampleCleanup ? 4 : -1;
            var getStartedVisible = viewModel.IsOnboardingWizardOpen &&
                                    !viewModel.IsOnboardingLocalReviewRequested && viewModel.IsOnboardingWelcomeStep &&
                                    !sampleWalkthroughVisible;
            var setupVisible = viewModel.IsOnboardingWizardOpen && viewModel.IsOnboardingSetupStep;
            var accountSetupVisible = setupVisible && viewModel.IsAccountOnboardingStep;
            var finishSetupVisible = setupVisible && viewModel.IsFinishOnboardingStep;
            var homeVisible = viewModel.IsExecutiveHomeVisible && !viewModel.IsFirstRunOnboardingActive;
            var dailyMailVisible = viewModel.IsConnectedDailyBriefVisible && !viewModel.IsFirstRunOnboardingActive;
            var cleanVisible = viewModel.IsCleanSection && !viewModel.IsFirstRunOnboardingActive;
            var settingsVisible = viewModel.IsSettingsSection && !viewModel.IsFirstRunOnboardingActive;
            var accountsSettingsVisible = settingsVisible && viewModel.IsSettingsAccountsSection;
            var generalSettingsVisible = settingsVisible && viewModel.IsSettingsGeneralSection;
            var mailSettingsVisible = settingsVisible && viewModel.IsSettingsMailSection;
            var composingSettingsVisible = settingsVisible && viewModel.IsSettingsComposingSection;
            var rulesSettingsVisible = settingsVisible && viewModel.IsSettingsRulesSection;
            var safetySettingsVisible = settingsVisible && viewModel.IsSettingsSafetySection;
            var notificationsSettingsVisible = settingsVisible && viewModel.IsSettingsNotificationsSection;
            var cleanupSettingsVisible = settingsVisible && viewModel.IsSettingsCleanupSection;
            var agentsSettingsVisible = settingsVisible && viewModel.IsSettingsAgentsSection;
            var diagnosticsSettingsVisible = settingsVisible && viewModel.IsSettingsDiagnosticsSection || onboardingReviewMode == 2;
            var viewingSettingsVisible = settingsVisible && viewModel.IsSettingsViewingSection;
            var privacySettingsVisible = viewModel.IsSettingsSection &&
                                         viewModel.IsSettingsPrivacySection &&
                                         (!viewModel.IsFirstRunOnboardingActive || onboardingReviewMode == 3);
            var dailyMailAccessibilityState = (
                Visible: dailyMailVisible,
                HasUnread: viewModel.HasConnectedDailyBriefUnread,
                HasAttachmentPreview: viewModel.VisibleSelectedMessageDetail.HasAttachments,
                HasPriorityItem: viewModel.HasConnectedDailyBriefPriorityItem,
                CorrectionEditorOpen: viewModel.IsDailyBriefCorrectionEditorOpen,
                CanSaveCorrection: viewModel.CanSaveDailyBriefCorrection,
                CanUndoCorrection: viewModel.CanUndoDailyBriefCorrection);
            if (lastDailyMailAccessibilityState != dailyMailAccessibilityState)
            {
                lastDailyMailAccessibilityState = dailyMailAccessibilityState;
                AppStartupTrace.Write(
                    $"{stage}: Daily Mail accessibility state " +
                    $"visible={dailyMailAccessibilityState.Visible}; " +
                    $"unread={dailyMailAccessibilityState.HasUnread}; " +
                    $"attachment={dailyMailAccessibilityState.HasAttachmentPreview}; " +
                    $"priority={dailyMailAccessibilityState.HasPriorityItem}; " +
                    $"editor={dailyMailAccessibilityState.CorrectionEditorOpen}; " +
                    $"save={dailyMailAccessibilityState.CanSaveCorrection}; " +
                    $"undo={dailyMailAccessibilityState.CanUndoCorrection}.");
            }
            TapalSetAvaloniaNativeAccessibilitySampleWalkthroughState(
                sampleWalkthroughVisible ? 1 : 0,
                sampleWalkthroughStage,
                viewModel.SampleWalkthroughStepTitle,
                viewModel.SampleWalkthroughStepDetail);
            TapalSetAvaloniaNativeAccessibilityGetStartedVisible(getStartedVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilitySetupVisible(setupVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityAccountSetupVisible(accountSetupVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilitySetupFinishState(
                finishSetupVisible ? 1 : 0,
                viewModel.OnboardingPrimaryActionLabel,
                viewModel.OnboardingPrimaryActionHelpText);
            TapalSetAvaloniaNativeAccessibilitySetupRecoveryState(
                accountSetupVisible && viewModel.IsAccountSetupRecoveryVisible ? 1 : 0,
                viewModel.CanRetryAccountSetup ? 1 : 0,
                viewModel.CanReviewAccountSetup ? 1 : 0,
                viewModel.AccountSetupRecoveryTitle,
                viewModel.AccountSetupRecoveryDetail,
                viewModel.AccountSetupRecoveryRetryLabel);
            TapalSetAvaloniaNativeAccessibilityHomeVisible(homeVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityDailyMailVisible(
                dailyMailAccessibilityState.Visible ? 1 : 0,
                dailyMailAccessibilityState.HasUnread ? 1 : 0,
                dailyMailAccessibilityState.HasAttachmentPreview ? 1 : 0,
                dailyMailAccessibilityState.HasPriorityItem ? 1 : 0,
                dailyMailAccessibilityState.CorrectionEditorOpen ? 1 : 0,
                dailyMailAccessibilityState.CanSaveCorrection ? 1 : 0,
                dailyMailAccessibilityState.CanUndoCorrection ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityCleanVisible(cleanVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityCleanDecisionState(
                viewModel.HasVisibleCleaningGroups ? 1 : 0,
                viewModel.CanApplyCleaningAction ? 1 : 0,
                viewModel.IsCleaningActionConfirmationOpen ? 1 : 0,
                viewModel.IsCleaningOverviewDetailsExpanded ? 1 : 0,
                viewModel.IsCleaningDecisionDetailsExpanded ? 1 : 0,
                viewModel.IsCleaningAssistantScanRunning ? 1 : 0);
            TryUpdateNativeFilesAccessibilityState(viewModel, filesVisible);
            TapalSetAvaloniaNativeAccessibilitySettingsVisible(settingsVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityAccountsSettingsVisible(accountsSettingsVisible ? 1 : 0);
            TrySetAccountSetupCloseNotice(viewModel, accountsSettingsVisible);
            TapalSetAvaloniaNativeAccessibilityAccountsLifecycleState(
                accountsSettingsVisible && viewModel.Accounts.Any(account => !account.IsUnified) ? 1 : 0,
                accountsSettingsVisible && viewModel.CanManageSelectedAccount ? 1 : 0,
                accountsSettingsVisible && viewModel.CanPauseSelectedAccount ? 1 : 0,
                accountsSettingsVisible && viewModel.IsAccountRemovalConfirmationOpen ? 1 : 0,
                accountsSettingsVisible && viewModel.IsAccountRemovalKeepLocalOptionVisible ? 1 : 0,
                viewModel.KeepLocalMailAfterAccountRemoval ? 1 : 0,
                viewModel.IsAccountLifecycleBusy ? 1 : 0);
            TrySetProviderContentRecoveryState(
                accountsSettingsVisible && viewModel.CanReviewProviderContentRecovery,
                accountsSettingsVisible && viewModel.CanStopReviewedProviderContentAttempts,
                accountsSettingsVisible && viewModel.CanCancelProviderContentRecovery,
                accountsSettingsVisible ? viewModel.ProviderContentRecoveryStatus : string.Empty);
            TapalSetAvaloniaNativeAccessibilityAccountsNotificationControlsVisible(
                accountsSettingsVisible && viewModel.CanSetSelectedAccountNotificationMode ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityGeneralSettingsVisible(generalSettingsVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityMailSettingsVisible(mailSettingsVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityComposingSettingsVisible(composingSettingsVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityRulesSettingsVisible(rulesSettingsVisible ? 1 : 0);
            TrySetRulesHeldDraftState(viewModel, rulesSettingsVisible);
            TapalSetAvaloniaNativeAccessibilityRulesFields(viewModel.MailRuleName, viewModel.MailRulePattern);
            TrySetRuleScopeSummary(viewModel.MailRuleScopeSummary);
            TrySetRuleAttemptStatus(viewModel.NativeRulesAttemptStatus);
            TrySetOriginalRulesResultState(viewModel.MailRulesOriginalResultListText, viewModel.MailRulesOriginalResultDetails,
                viewModel.MailRulesOriginalResultDisplayStamp, viewModel.CanAcknowledgeOriginalMailRulesResult);
            TrySetOriginalRulesUndoState(viewModel.CanUndoOriginalMailRulesMoves);
            TapalSetAvaloniaNativeAccessibilitySafetySettingsVisible(
                safetySettingsVisible ? 1 : 0,
                viewModel.IsBlockedSenderApplyConfirmationOpen ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilitySafetyFields(
                viewModel.SenderPreferenceEmail,
                viewModel.SenderPreferenceNote);
            TapalSetAvaloniaNativeAccessibilitySafetyNotificationFields(
                viewModel.SenderNotificationEmail,
                viewModel.SenderNotificationNote);
            TapalSetAvaloniaNativeAccessibilityNotificationsSettingsVisible(notificationsSettingsVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityCleanupSettingsVisible(
                cleanupSettingsVisible ? 1 : 0,
                viewModel.IsCleaningReplayCancellationAvailable ? 1 : 0,
                viewModel.IsCleaningReplayPauseAvailable ? 1 : 0,
                viewModel.IsCleaningReplayResumeAvailable ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityAgentsSettingsVisible(
                agentsSettingsVisible ? 1 : 0,
                viewModel.HasSelectedMcpClient ? 1 : 0,
                viewModel.HasMcpOneTimeToken ? 1 : 0);
            TrySetAgentChoices(viewModel, agentsSettingsVisible);
            TapalSetAvaloniaNativeAccessibilityDiagnosticsSettingsVisible(
                diagnosticsSettingsVisible ? 1 : 0,
                viewModel.CanCancelSelectedSyncBacklogItem ? 1 : 0,
                viewModel.CanRetrySelectedSyncBacklogItem ? 1 : 0,
                viewModel.IsReviewedOperationRetryConfirmationOpen ? 1 : 0,
                viewModel.CanCancelMailImport ? 1 : 0,
                viewModel.CanRequestMailImportRollback ? 1 : 0,
                viewModel.IsMailImportRollbackConfirmationOpen ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityViewingSettingsVisible(viewingSettingsVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityPrivacySettingsVisible(privacySettingsVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityPrivacyChoices(
                viewModel.BlockRemoteContent ? 1 : 0,
                viewModel.RequireAttachmentConfirmation ? 1 : 0,
                viewModel.IsAiEnabled ? 1 : 0,
                viewModel.IsLocalEmbeddingsEnabled ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityCommandPaletteState(
                viewModel.IsCommandPaletteOpen ? 1 : 0,
                viewModel.CommandPaletteQuery);
            TapalSetAvaloniaNativeAccessibilityCommandPaletteCanRun(
                viewModel.CanRunSelectedCommandPaletteAction ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilitySetupEmailValue(accountSetupVisible ? viewModel.Onboarding.EmailAddress : string.Empty);
            TapalSetAvaloniaNativeAccessibilitySetupCredentialState(
                accountSetupVisible && viewModel.Onboarding.IsCredentialEntryVisible ? 1 : 0,
                accountSetupVisible && viewModel.Onboarding.IsAdvancedServerSettingsOpen ? 1 : 0,
                accountSetupVisible && viewModel.Onboarding.IsManualServerSettingsVisible ? 1 : 0,
                accountSetupVisible && !string.IsNullOrWhiteSpace(viewModel.Onboarding.Secret) ? 1 : 0,
                accountSetupVisible ? viewModel.Onboarding.CredentialUserName : string.Empty,
                accountSetupVisible ? viewModel.Onboarding.IncomingHost : string.Empty,
                accountSetupVisible ? viewModel.Onboarding.IncomingPort : string.Empty,
                accountSetupVisible ? viewModel.Onboarding.OutgoingHost : string.Empty,
                accountSetupVisible ? viewModel.Onboarding.OutgoingPort : string.Empty);
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility state setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility state setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility state setter failed", exception);
        }

        TryUpdateRightRailAccessibilityState(
            stage,
            rightRailAvailable,
            viewModel.IsRightRailVisible,
            viewModel.RightRailAccessibilityItemMask,
            viewModel.GetOrderedAccessibleRightRailDescriptors());
        TryUpdatePaneToggleAccessibilityState(
            stage,
            paneTogglesVisible,
            viewModel.IsSidebarVisible,
            viewModel.IsMessageListPaneVisible,
            viewModel.IsContentWorkspaceVisible,
            viewModel.IsStatusBarVisible);
        TryUpdateMailSearchAccessibilityState(stage, mailboxFiltersVisible, viewModel.SearchText);
        TryUpdateShellLocalization(stage, viewModel, mailboxFiltersVisible);
        TryUpdateMailboxFilterAccessibilityState(stage, mailboxFiltersVisible, mailboxFilterMask);
        TryUpdateMailSelectionAccessibilityState(
            stage,
            mailboxFiltersVisible && viewModel.IsBulkSelectionModeToggleVisible,
            viewModel.IsMessageRowBulkSelectionVisible);
        TryUpdateComposerAccessibilityState(stage, composeVisible, composerOpen);
        TryUpdatePreparedDraftAccessibilityState(stage, viewModel);
        TryUpdateQueueReviewAccessibilityState(stage, viewModel);
        var reminderTokenReady = TryUpdateNativeReminderActionToken(stage, viewModel, selectedMessageActionsVisible);
        TryUpdateSelectedMessageActionsAccessibilityState(
            stage, selectedMessageActionsVisible && reminderTokenReady);
        TryUpdateDestructiveConfirmationAccessibilityState(stage, destructiveConfirmationVisible);
    }

    // This runs only on the UI dispatcher after a refused refresh. Managed
    // action IDs are invalidated even when an older or absent native ABI cannot
    // confirm that its last published accessibility elements were hidden.
    private static void NeutralizeRefusedAccessibilityRefresh(string stage)
    {
        // Reserve this withdrawal before any existing native callback. A nested
        // newer publication revokes it and cannot be erased by this older tail.
        var captionRegistration = Volatile.Read(ref nativeManagedRegistration);
        object? captionAttempt = null;
        if (Dispatcher.UIThread.CheckAccess() && captionRegistration is not null &&
            captionRegistration.Lifetime.IsOpen && ReferenceEquals(subscribedViewModel, captionRegistration.Owner))
        {
            try { captionAttempt = captionRegistration.AccountCloseNotice.Begin(captionRegistration.Owner); }
            catch (Exception error) { captionRegistration.AccountCloseNoticeFailure ??= error; }
        }
        Exception? originalFailure = null;
        try
        {
            WithdrawShellLocalization(stage);
            HoldNativeFilesFirstPublication();
            lock (NativeReminderActionGate)
            {
                nativeReminderActionRevision++;
                publishedNativeReminderAction = null;
            }
            preparedDraftNativeReviewToken = string.Empty;
            preparedDraftNativePageIndex = 0;
            lastPreparedDraftAccessibilityState = null;
            Volatile.Write(ref publishedQueueReview, null);
            nativeHeldSendRows.Clear();
            nativeBacklogRows.Clear();
            heldSendNativePageFromNewest = 0;
            backlogNativePageFromNewest = 0;
            queueReviewStateDirty = true;

            if (!nativeAccessibilityInstallAttempted)
            {
                AppStartupTrace.Write($"{stage}: native accessibility refresh held before native installation; managed actions cleared.");
                return;
            }

            var nativeConfirmed = true;
            try { TapalSetAvaloniaNativeAccessibilityFilesFirstActionTokenV1(string.Empty); }
            catch (Exception) { nativeConfirmed = false; }
            try { TapalSetAvaloniaNativeAccessibilitySelectedMessageReminderActionTokenV1(string.Empty); }
            catch (Exception) { nativeConfirmed = false; }
            try { TapalSetAvaloniaNativeAccessibilitySelectedMessageActionsVisible(0); }
            catch (Exception) { nativeConfirmed = false; }
            try { TapalSetAvaloniaNativeAccessibilityPreparedDraftPagedState(0, 0, 0, 0, 0, 0,
                string.Empty, string.Empty, string.Empty); }
            catch (Exception) { nativeConfirmed = false; }
            try { TapalSetAvaloniaNativeAccessibilityPreparedDraftState(0, 0, 0, 0,
                string.Empty, string.Empty); }
            catch (Exception) { nativeConfirmed = false; }
            try
            {
                TapalBeginAvaloniaNativeAccessibilityQueueReview(0, 0, 0, 0, 0, 0, 0, 0);
                TapalEndAvaloniaNativeAccessibilityQueueReview();
            }
            catch (Exception) { nativeConfirmed = false; }
            AppStartupTrace.Write(nativeConfirmed
                ? $"{stage}: native accessibility refresh held; native clear calls returned."
                : $"{stage}: native accessibility refresh held; managed actions cleared, native-visible state unconfirmed.");
        }
        catch (Exception error) { originalFailure = error; throw; }
        finally
        {
            // No live caption exists before installation. This finalization
            // neither changes the original raw error policy nor promises a
            // native/OOM recovery; only this new text attempt is withdrawn.
            if (nativeAccessibilityInstallAttempted)
            {
                try
                {
                    if (captionRegistration is null || !WithdrawAccountSetupCloseNotice(
                        captionRegistration, captionAttempt, captionAttempt is not null))
                        AppStartupTrace.Write("Native account close caption withdrawal unconfirmed.");
                }
                catch (Exception withdrawal)
                {
                    if (captionRegistration is not null)
                        captionRegistration.AccountCloseNoticeWithdrawalFailure ??= withdrawal;
                    if (originalFailure is null) throw; // Keep the original raw E1 otherwise.
                }
            }
        }
    }

    private static void TryUpdateRightRailAccessibilityState(
        string stage,
        bool visible,
        bool expanded,
        int availableItemMask,
        IReadOnlyList<RightRailModuleDescriptor> orderedModules)
    {
        // The current rail sends all canonical catalog entries and their existing
        // visual slots. The live customization owner will supply its rendered
        // order here when its focus and Settings workflow is installed.
        var actionIds = string.Join(",", orderedModules.Select(module => module.NativeActionId));
        var visualSlots = Enumerable.Range(0, orderedModules.Count).ToArray();
        try
        {
            if (TapalSetAvaloniaNativeAccessibilityRightRailDescriptorsV1(
                    actionIds, visualSlots, orderedModules.Count, availableItemMask) == 0)
            {
                AppStartupTrace.Write($"{stage}: native accessibility right rail rejected ordered descriptors.");
            }
        }
        catch (EntryPointNotFoundException exception)
        {
            // Local development can still open against an older native runtime;
            // packaging requires the versioned ordered-descriptor export.
            AppStartupTrace.Write($"{stage}: native accessibility right rail ordered descriptor entry point unavailable: {exception.GetType().Name}.");
            try { TapalSetAvaloniaNativeAccessibilityRightRailItems(availableItemMask); }
            catch (Exception fallbackException)
            {
                AppStartupTrace.WriteException($"{stage}: native accessibility right rail mask fallback failed", fallbackException);
            }
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility right rail ordered descriptor setter unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility right rail ordered descriptor setter failed", exception);
        }

        try
        {
            TapalSetAvaloniaNativeAccessibilityRightRailVisible(visible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityRightRailExpanded(expanded ? 1 : 0);
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility right rail setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility right rail setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility right rail setter failed", exception);
        }
    }

    private static void TryUpdatePaneToggleAccessibilityState(
        string stage,
        bool visible,
        bool accountsRailExpanded,
        bool messageListExpanded,
        bool contentWorkspaceExpanded,
        bool statusBarExpanded)
    {
        try
        {
            TapalSetAvaloniaNativeAccessibilityPaneToggles(
                visible ? 1 : 0,
                accountsRailExpanded ? 1 : 0,
                messageListExpanded ? 1 : 0,
                contentWorkspaceExpanded ? 1 : 0,
                statusBarExpanded ? 1 : 0);
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility pane toggle setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility pane toggle setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility pane toggle setter failed", exception);
        }
    }

    private static void TryUpdateMailboxFilterAccessibilityState(string stage, bool visible, int availableMask)
    {
        try
        {
            TapalSetAvaloniaNativeAccessibilityMailboxFilters(visible ? 1 : 0, availableMask);
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility mailbox filter setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility mailbox filter setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility mailbox filter setter failed", exception);
        }
    }

    private static void TryUpdateMailSelectionAccessibilityState(string stage, bool visible, bool active)
    {
        try
        {
            TapalSetAvaloniaNativeAccessibilityMailSelectionState(visible ? 1 : 0, active ? 1 : 0);
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility mail selection setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility mail selection setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility mail selection setter failed", exception);
        }
    }

    private static void TryUpdateMailSearchAccessibilityState(string stage, bool visible, string value)
    {
        try
        {
            TapalSetAvaloniaNativeAccessibilityMailSearchState(visible ? 1 : 0, value);
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility mail search setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility mail search setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility mail search setter failed", exception);
        }
    }

    private static void TryUpdateComposerAccessibilityState(string stage, bool composeVisible, bool composerOpen)
    {
        try
        {
            TapalSetAvaloniaNativeAccessibilityComposerState(composeVisible ? 1 : 0, composerOpen ? 1 : 0);
            if (viewModelReference?.TryGetTarget(out var viewModel) == true)
            {
                TapalSetAvaloniaNativeAccessibilityComposerFields(
                    composerOpen ? viewModel.Composer.To : string.Empty,
                    composerOpen ? viewModel.Composer.Subject : string.Empty,
                    composerOpen ? viewModel.Composer.Body : string.Empty,
                    composerOpen && viewModel.CanQueueComposerOperation ? 1 : 0,
                    composerOpen && viewModel.CanSendComposerOperation ? 1 : 0);
            }
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility composer setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility composer setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility composer setter failed", exception);
        }
    }

    private static void TryUpdatePreparedDraftAccessibilityState(string stage, MainWindowViewModel viewModel)
    {
        if (preparedDraftEntryPointUnavailable) return;

        try
        {
            var visible = !viewModel.IsFirstRunOnboardingActive && viewModel.HasPreparedDraftRecovery;
            var reviewOpen = visible && viewModel.IsPreparedDraftReviewOpen;
            var canAct = visible && viewModel.CanReviewDraftPublication;
            var canCopy = visible && viewModel.CanExportPreparedDraftRecovery;
            var summary = visible ? viewModel.DraftPublicationReviewSummary : string.Empty;
            var rawReviewText = reviewOpen ? viewModel.PreparedDraftReviewText : string.Empty;
            if (lastPreparedDraftAccessibilityState is not { } prior ||
                !ReferenceEquals(prior.ReviewText, rawReviewText) || !reviewOpen)
            {
                preparedDraftNativePageIndex = 0;
                preparedDraftNativeReviewToken = reviewOpen ? Guid.NewGuid().ToString("N") : string.Empty;
            }
            var pageCount = rawReviewText.Length == 0 ? 1 :
                1 + (rawReviewText.Length - 1) / PreparedDraftNativePageChars;
            preparedDraftNativePageIndex = Math.Min(preparedDraftNativePageIndex, pageCount - 1);
            if (lastPreparedDraftAccessibilityState is { } previous &&
                previous.Visible == visible && previous.CanAct == canAct && previous.CanCopy == canCopy &&
                previous.ReviewOpen == reviewOpen && previous.PageIndex == preparedDraftNativePageIndex &&
                string.Equals(previous.Summary, summary, StringComparison.Ordinal) &&
                ReferenceEquals(previous.ReviewText, rawReviewText))
                return;

            // Each native call carries at most one small page. Adjust boundaries around
            // surrogate pairs so page navigation preserves every UTF-16 code unit.
            var pageStart = preparedDraftNativePageIndex * PreparedDraftNativePageChars;
            if (pageStart > 0 && pageStart < rawReviewText.Length && char.IsLowSurrogate(rawReviewText[pageStart]))
                pageStart--;
            var pageEnd = Math.Min(rawReviewText.Length,
                (long)(preparedDraftNativePageIndex + 1) * PreparedDraftNativePageChars);
            var end = (int)pageEnd;
            if (end < rawReviewText.Length && end > pageStart && char.IsHighSurrogate(rawReviewText[end - 1]))
                end--;
            var page = rawReviewText[pageStart..end].Replace('\0', '\u2400');
            var reviewText = reviewOpen
                ? $"Page {preparedDraftNativePageIndex + 1} of {pageCount}. " + page
                : string.Empty;
            var nativeSummary = summary.Replace('\0', '\u2400');
            if (!preparedDraftPagedEntryPointUnavailable)
            {
                try
                {
                    TapalSetAvaloniaNativeAccessibilityPreparedDraftPagedState(
                        visible ? 1 : 0, canAct ? 1 : 0, canCopy ? 1 : 0, reviewOpen ? 1 : 0,
                        reviewOpen && preparedDraftNativePageIndex > 0 ? 1 : 0,
                        reviewOpen && preparedDraftNativePageIndex + 1 < pageCount ? 1 : 0,
                        nativeSummary, reviewText, preparedDraftNativeReviewToken);
                }
                catch (EntryPointNotFoundException)
                {
                    preparedDraftPagedEntryPointUnavailable = true;
                }
            }
            if (preparedDraftPagedEntryPointUnavailable)
            {
                // An older native library has no page actions. Disclose the limit and
                // direct the reader to the complete managed review or private .eml copy.
                if (pageCount > 1 && reviewOpen)
                    reviewText = $"Native page navigation is unavailable. This is only page 1 of {pageCount}. " +
                        "Use the managed read-only review or Save private original draft copy (.eml) for the complete content. " +
                        page;
                TapalSetAvaloniaNativeAccessibilityPreparedDraftState(
                    visible ? 1 : 0, canAct ? 1 : 0, canCopy ? 1 : 0, reviewOpen ? 1 : 0,
                    nativeSummary, reviewText);
            }
            lastPreparedDraftAccessibilityState =
                (visible, canAct, canCopy, reviewOpen, summary, rawReviewText, preparedDraftNativePageIndex);
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility prepared draft setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            preparedDraftEntryPointUnavailable = true;
            AppStartupTrace.Write($"{stage}: native accessibility prepared draft setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility prepared draft setter failed", exception);
        }
    }

    private static void TryUpdateQueueReviewAccessibilityState(string stage, MainWindowViewModel viewModel)
    {
        if (queueReviewEntryPointUnavailable) return;
        if (!queueReviewStateDirty) return;
        var revision = Volatile.Read(ref queueReviewNotificationRevision);
        var mainRevision = Volatile.Read(ref mainQueueNotificationRevision);
        var epoch = Volatile.Read(ref queueReviewSubscriptionEpoch);
        if (revision != Volatile.Read(ref queueReviewAppliedRevision) ||
            mainRevision != Volatile.Read(ref mainQueueAppliedRevision)) return;
        Volatile.Write(ref publishedQueueReview, null);

        // A fresh token map makes stale accessibility elements fail closed after
        // any refresh, page change, or row removal. Tokens contain no mail data.
        nativeHeldSendRows.Clear();
        nativeBacklogRows.Clear();
        try
        {
            var heldVisible = !viewModel.IsFirstRunOnboardingActive &&
                              viewModel.HasHeldSendReviewOrMore;
            var backlogVisible = !viewModel.IsFirstRunOnboardingActive &&
                                 viewModel.IsSettingsSection && viewModel.IsSettingsDiagnosticsSection;
            var heldWindow = NativeQueueWindow(viewModel.HeldSendReviewItems.Count, 10, heldSendNativePageFromNewest);
            var backlogWindow = NativeQueueWindow(viewModel.SyncBacklog.Count, 25, backlogNativePageFromNewest);
            TapalBeginAvaloniaNativeAccessibilityQueueReview(
                heldVisible ? 1 : 0,
                heldVisible && heldSendNativePageFromNewest == 0 && viewModel.HasMoreHeldSendItems ? 1 : 0,
                backlogVisible ? 1 : 0,
                backlogVisible && backlogNativePageFromNewest == 0 && viewModel.HasMoreSyncBacklogItems ? 1 : 0,
                heldVisible && heldWindow.HasOlder ? 1 : 0,
                heldVisible && heldWindow.HasNewer ? 1 : 0,
                backlogVisible && backlogWindow.HasOlder ? 1 : 0,
                backlogVisible && backlogWindow.HasNewer ? 1 : 0);

            if (heldVisible)
            {
                // The Avalonia list can grow through pagination; the native
                // tree owns only the newest finite page at any one time.
                foreach (var item in viewModel.HeldSendReviewItems.Skip(heldWindow.Start).Take(heldWindow.Length))
                {
                    var token = Guid.NewGuid().ToString("N");
                    nativeHeldSendRows.Add(token, new NativeHeldSendRow(
                        item, item.Id, item.AccountId, item.PresentationGeneration));
                    TapalAppendAvaloniaNativeAccessibilityHeldSendReviewRow(
                        BoundNativeQueueLabel(item.Title),
                        BoundNativeQueueLabel(item.Detail),
                        $"held-send-review-text:{token}",
                        item.CanCancel && item.CancelCommand.CanExecute(null)
                            ? $"held-send-review-cancel:{token}"
                            : string.Empty);
                }
            }

            if (backlogVisible)
            {
                foreach (var item in viewModel.SyncBacklog.Skip(backlogWindow.Start).Take(backlogWindow.Length))
                {
                    var token = Guid.NewGuid().ToString("N");
                    nativeBacklogRows.Add(token, new NativeBacklogRow(
                        item, item.Id, item.AccountId, item.PresentationGeneration));
                    TapalAppendAvaloniaNativeAccessibilityBacklogReviewRow(
                        BoundNativeQueueLabel($"{item.StatusBadge}: {item.Kind} {item.CreatedLabel}"),
                        BoundNativeQueueLabel(item.AccessibilityLabel),
                        $"settings-diagnostics-select-backlog:{token}");
                }
            }

            TapalEndAvaloniaNativeAccessibilityQueueReview();
            if (epoch == Volatile.Read(ref queueReviewSubscriptionEpoch) &&
                revision == Volatile.Read(ref queueReviewNotificationRevision) &&
                revision == Volatile.Read(ref queueReviewAppliedRevision) &&
                mainRevision == Volatile.Read(ref mainQueueNotificationRevision) &&
                mainRevision == Volatile.Read(ref mainQueueAppliedRevision) &&
                Volatile.Read(ref accessibilityDispatcherShuttingDown) == 0 &&
                ReferenceEquals(subscribedViewModel, viewModel) &&
                viewModel.IsNativeAccessibilityBridgeBindingEligible)
            {
                Volatile.Write(ref publishedQueueReview,
                    new NativeQueueReviewPublication(viewModel, epoch, revision, mainRevision));
                queueReviewStateDirty = false;
            }
            else
            {
                nativeHeldSendRows.Clear();
                nativeBacklogRows.Clear();
                QueueAccessibilityStateRefresh("Native queue review changed during publication");
            }
        }
        catch (DllNotFoundException exception)
        {
            nativeHeldSendRows.Clear();
            nativeBacklogRows.Clear();
            AppStartupTrace.Write($"{stage}: native queue review setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            nativeHeldSendRows.Clear();
            nativeBacklogRows.Clear();
            queueReviewEntryPointUnavailable = true;
            AppStartupTrace.Write($"{stage}: native queue review setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            nativeHeldSendRows.Clear();
            nativeBacklogRows.Clear();
            AppStartupTrace.WriteException($"{stage}: native queue review setter failed", exception);
        }
    }

    private static (int Start, int Length, bool HasOlder, bool HasNewer) NativeQueueWindow(
        int count, int pageSize, int pageFromNewest)
    {
        var last = Math.Max(0, count - pageFromNewest * pageSize);
        var start = Math.Max(0, last - pageSize);
        return (start, last - start, start > 0, pageFromNewest > 0);
    }

    private static string BoundNativeQueueLabel(string value)
    {
        const int maxCharacters = 2048;
        if (value.Length <= maxCharacters) return value.Replace('\0', '\u2400');
        var end = char.IsHighSurrogate(value[maxCharacters - 1])
            ? maxCharacters - 1 : maxCharacters;
        return value[..end].Replace('\0', '\u2400') + " [display shortened]";
    }

    private static bool TryUpdateNativeReminderActionToken(
        string stage, MainWindowViewModel viewModel, bool visible)
    {
        if (nativeReminderActionTokenEntryPointUnavailable)
        {
            lock (NativeReminderActionGate) publishedNativeReminderAction = null;
            return false;
        }

        long revision;
        lock (NativeReminderActionGate) revision = nativeReminderActionRevision;
        var snapshot = visible ? viewModel.CaptureNativeReminderActionSnapshot() : null;
        string token;
        lock (NativeReminderActionGate)
        {
            if (revision != nativeReminderActionRevision)
            {
                publishedNativeReminderAction = null;
                QueueAccessibilityStateRefresh("Native reminder state changed during publication");
                return false;
            }
            if (snapshot is null)
            {
                publishedNativeReminderAction = null;
                token = string.Empty;
            }
            else if (publishedNativeReminderAction is { } current &&
                     ReferenceEquals(current.Owner, viewModel) &&
                     current.Revision == revision &&
                     current.Snapshot == snapshot &&
                     Environment.TickCount64 - current.PublishedAtTick < 300_000)
            {
                token = current.Token;
            }
            else
            {
                token = "v1-" + Guid.NewGuid().ToString("N");
                publishedNativeReminderAction = new NativeReminderActionCapture(
                    viewModel, snapshot, revision, token, Environment.TickCount64);
            }
        }

        try
        {
            TapalSetAvaloniaNativeAccessibilitySelectedMessageReminderActionTokenV1(token);
            return snapshot is not null;
        }
        catch (DllNotFoundException exception)
        {
            nativeReminderActionTokenEntryPointUnavailable = true;
            lock (NativeReminderActionGate) publishedNativeReminderAction = null;
            AppStartupTrace.Write($"{stage}: native reminder token setter unavailable: {exception.GetType().Name}.");
            return false;
        }
        catch (EntryPointNotFoundException exception)
        {
            nativeReminderActionTokenEntryPointUnavailable = true;
            lock (NativeReminderActionGate) publishedNativeReminderAction = null;
            AppStartupTrace.Write($"{stage}: native reminder token setter entry point unavailable: {exception.GetType().Name}.");
            return false;
        }
        catch (Exception exception)
        {
            lock (NativeReminderActionGate) publishedNativeReminderAction = null;
            AppStartupTrace.WriteException($"{stage}: native reminder token setter failed", exception);
            return false;
        }
    }

    private static void TryUpdateSelectedMessageActionsAccessibilityState(string stage, bool visible)
    {
        try
        {
            TapalSetAvaloniaNativeAccessibilitySelectedMessageActionsVisible(visible ? 1 : 0);
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility selected message action setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility selected message action setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility selected message action setter failed", exception);
        }
    }

    private static void TryUpdateDestructiveConfirmationAccessibilityState(string stage, bool visible)
    {
        try
        {
            TapalSetAvaloniaNativeAccessibilityDestructiveConfirmationVisible(visible ? 1 : 0);
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility destructive confirmation setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility destructive confirmation setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility destructive confirmation setter failed", exception);
        }
    }

    private static int BuildMailboxFilterMask(MainWindowViewModel viewModel)
    {
        var mask = 0;
        foreach (var folder in viewModel.Folders)
        {
            mask |= folder.Kind switch
            {
                WellKnownFolder.Inbox => MailboxFilterInboxMask,
                WellKnownFolder.Sent => MailboxFilterSentMask,
                WellKnownFolder.Drafts => MailboxFilterDraftsMask,
                WellKnownFolder.Archive => MailboxFilterArchiveMask,
                WellKnownFolder.Junk => MailboxFilterJunkMask,
                WellKnownFolder.Trash => MailboxFilterTrashMask,
                _ => 0
            };
        }

        return mask;
    }

    private static void OnNativeAccessibilityAction(NativeManagedRegistration original, IntPtr actionIdPointer, nuint actionIdByteLength)
    {
        var lifetime = original.Lifetime;
        if (!ReferenceEquals(Volatile.Read(ref nativeManagedRegistration), original)) return;
        try { TryRunNativeManaged(lifetime, () => OnNativeAccessibilityActionAdmitted(actionIdPointer, actionIdByteLength, lifetime)); }
        catch (Exception error)
        {
            lifetime.RetainFailure(error);
            try { AppStartupTrace.Write("Native accessibility action rejected."); }
            catch (Exception loggingError) { lifetime.RetainFailure(loggingError); }
        }
    }

    private static void OnNativeAccessibilityActionAdmitted(IntPtr actionIdPointer, nuint actionIdByteLength,
        ManagedRegistrationLifetime lifetime)
    {
        // Native owns this pointer only for the duration of the callback. Never scan it as a C string.
        if (actionIdPointer == IntPtr.Zero || actionIdByteLength == 0 ||
            actionIdByteLength > (nuint)MaxNativeAccessibilityActionBytes)
        {
            AppStartupTrace.Write("Native accessibility action ignored: invalid length.");
            return;
        }

        byte[]? actionBytes = null;
        try
        {
            actionBytes = new byte[(int)actionIdByteLength];
            Marshal.Copy(actionIdPointer, actionBytes, 0, actionBytes.Length);
            if (Array.IndexOf(actionBytes, (byte)0) >= 0)
            {
                AppStartupTrace.Write("Native accessibility action ignored: embedded NUL.");
                return;
            }

            var actionId = StrictNativeActionUtf8.GetString(actionBytes);
            NativeOnboardingReviewPublication? onboardingReceipt = null;
            if (actionId.StartsWith("first-run-v1:", StringComparison.Ordinal))
            {
                var candidate = Volatile.Read(ref publishedOnboardingReview);
                if (candidate is null || !Volatile.Read(ref candidate.Returned) ||
                    !actionId.StartsWith(candidate.Prefix, StringComparison.Ordinal)) return;
                actionId = actionId[candidate.Prefix.Length..];
                if (!MainWindowViewModel.IsNativeOnboardingReviewActionAllowed(candidate.Input.Mode, actionId)) return;
                onboardingReceipt = candidate;
            }
            NativeShellLocalizationPublication? shellReceipt = null;
            if (actionId.StartsWith("shell-v2:", StringComparison.Ordinal))
            {
                // Only immutable receipt fields cross the unmanaged thread. No mutable VM/control state is read here.
                var candidate = Volatile.Read(ref publishedShellLocalization);
                if (candidate is null || !actionId.StartsWith(candidate.ActionPrefix, StringComparison.Ordinal)) return;
                actionId = actionId[candidate.ActionPrefix.Length..];
                if (!IsNativeRightRailAction(actionId) && !IsNativeInterfaceLanguageAction(actionId)) return;
                shellReceipt = candidate;
            }
            var redactedActionId = RedactNativeAccessibilityActionId(actionId);
            var nativeReminderAction = actionId.StartsWith("message-snooze", StringComparison.OrdinalIgnoreCase) ||
                                       actionId.StartsWith("message-follow-up", StringComparison.OrdinalIgnoreCase);
            var nativeFilesFirstAction = MainWindowViewModel.IsNativeFilesFirstActionIdentifier(actionId);
            var filesPublication = nativeFilesFirstAction ? Volatile.Read(ref publishedNativeFilesFirst) : null;
            var interfaceLanguageAction = IsNativeInterfaceLanguageAction(actionId);
            var interfaceLanguagePublication = interfaceLanguageAction ? shellReceipt : null;
            var rightRailAction = IsNativeRightRailAction(actionId);
            var rightRailPublication = rightRailAction ? shellReceipt : null;
            var queueReviewAction = IsQueueReviewActionId(actionId);
            var queuePublication = queueReviewAction ? Volatile.Read(ref publishedQueueReview) : null;
            // Capture one strong origin and its holder before the UI post. Never
            // read mutable VM state or a token on this unmanaged callback thread.
            var originReference = Volatile.Read(ref viewModelReference);
            if (originReference is null ||
                !originReference.TryGetTarget(out var origin) || origin is null)
            {
                AppStartupTrace.Write("Native accessibility action held before dispatch; no owner and no action started.");
                return;
            }

            QueueNativeManagedTurn(lifetime, () =>
            {
                // The receipt-time origin also fences held Rules actions before
                // any reminder, draft, queue, or generic branch can read state.
                try
                {
                    var currentReference = Volatile.Read(ref viewModelReference);
                    if (Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0 ||
                        !Dispatcher.UIThread.CheckAccess() ||
                        !ReferenceEquals(currentReference, originReference) ||
                        currentReference is null ||
                        !currentReference.TryGetTarget(out var currentOwner) ||
                        !ReferenceEquals(currentOwner, origin) ||
                        !ReferenceEquals(subscribedViewModel, origin) ||
                        !origin.IsNativeAccessibilityBridgeBindingEligible)
                    {
                        AppStartupTrace.Write("Native accessibility action held before dispatch; owner or actor changed and no action started.");
                        return;
                    }

                    origin.AssertNativeAccessibilityActor();
                }
                catch (StatusPresentationAffinityException)
                {
                    AppStartupTrace.Write("Native accessibility action held before dispatch; actor changed and no action started.");
                    return;
                }
                catch (Exception)
                {
                    AppStartupTrace.Write("Native accessibility action held before dispatch; owner validation failed and no action started.");
                    return;
                }

                try
                {
                    if (onboardingReceipt is { } review)
                    {
                        if (!ReferenceEquals(Volatile.Read(ref publishedOnboardingReview), review) || !Volatile.Read(ref review.Returned) ||
                            !ReferenceEquals(Volatile.Read(ref nativeManagedRegistration), review.Registration) ||
                            !ReferenceEquals(review.Input.Owner, origin) ||
                            !origin.IsCurrentNativeOnboardingReviewInput(review.Input)) return;
                        _ = origin.TryRunNativeOnboardingReviewAction(review.Input, actionId);
                        QueueAccessibilityStateRefresh("Scoped onboarding action returned; original result remains tracked");
                        return;
                    }
                    if (interfaceLanguageAction &&
                        !CanRunNativeInterfaceLanguageAction(origin, actionId, interfaceLanguagePublication))
                    {
                        AppStartupTrace.Write("Native interface-language action held before dispatch; actual owner, control or publication changed.");
                        return;
                    }
                    if (rightRailAction && !CanRunNativeRightRailAction(origin, actionId, rightRailPublication))
                    {
                        AppStartupTrace.Write("Native Context Rail action held before dispatch; actual control or publication changed.");
                        return;
                    }
                    if (nativeFilesFirstAction)
                    {
                        if (!TryRunNativeFilesFirstAction(origin, actionId, filesPublication))
                        {
                            AppStartupTrace.Write("Native Files first-item action held before dispatch; no action started.");
                            return;
                        }
                        QueueAccessibilityStateRefresh("Native Files first-item command admitted");
                        AppStartupTrace.Write("Native Files first-item command admitted; source result remains tracked.");
                        return;
                    }
                    if (queueReviewAction && !IsCurrentQueueReviewPublication(origin, queuePublication))
                    {
                        AppStartupTrace.Write("Native queue review action held before dispatch; publication changed and no action started.");
                        return;
                    }
                    if (nativeReminderAction)
                    {
                        var handled = TryRunNativeReminderAction(origin, actionId);
                        if (!handled) origin.ReportNativeReminderActionHeld();
                        QueueAccessibilityStateRefresh(handled
                            ? "Native reminder action handled" : "Native reminder action held");
                        AppStartupTrace.Write($"Native accessibility action {(handled ? "handled" : "ignored")}: {redactedActionId}.");
                        return;
                    }
                    if (TryRunPreparedDraftPageAction(origin, actionId))
                    {
                        QueueAccessibilityStateRefresh("Native prepared draft page changed");
                        AppStartupTrace.Write($"Native accessibility action handled: {redactedActionId}.");
                        return;
                    }
                    if (TryRunQueueReviewAccessibilityAction(origin, actionId, queuePublication))
                    {
                        QueueAccessibilityStateRefresh("Native queue review accessibility action handled");
                        AppStartupTrace.Write($"Native accessibility action handled: {redactedActionId}.");
                        return;
                    }
                    if (origin.TryRunNativeAccessibilityAction(actionId))
                    {
                        QueueAccessibilityStateRefresh("Native accessibility action handled");
                        AppStartupTrace.Write($"Native accessibility action handled: {redactedActionId}.");
                        return;
                    }

                    QueueAccessibilityStateRefresh("Native accessibility action ignored");
                    AppStartupTrace.Write($"Native accessibility action ignored: {redactedActionId}.");
                }
                catch (StatusPresentationAffinityException)
                {
                    AppStartupTrace.Write("Native accessibility presentation held; outcome unconfirmed.");
                }
                catch (Exception)
                {
                    // A helper or command may already have changed state.
                    AppStartupTrace.Write("Native accessibility action outcome unconfirmed.");
                }
            }, DispatcherPriority.Normal);
        }
        catch (Exception)
        {
            // No exception or raw action value may cross the unmanaged callback boundary.
            AppStartupTrace.Write("Native accessibility action rejected.");
        }
        finally
        {
            if (actionBytes is not null)
            {
                CryptographicOperations.ZeroMemory(actionBytes);
            }
        }
    }

    private static bool TryRunNativeReminderAction(MainWindowViewModel viewModel, string actionId)
    {
        viewModel.AssertNativeAccessibilityActor();
        if (!Dispatcher.UIThread.CheckAccess() ||
            !viewModel.IsNativeAccessibilityBridgeBindingEligible ||
            !ReferenceEquals(subscribedViewModel, viewModel)) return false;

        const string snoozePrefix = "message-snooze:";
        const string followUpPrefix = "message-follow-up:";
        var followUp = actionId.StartsWith(followUpPrefix, StringComparison.Ordinal);
        var prefix = followUp ? followUpPrefix : snoozePrefix;
        if (!actionId.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var token = actionId[prefix.Length..];
        if (token.Length != 35 || !token.StartsWith("v1-", StringComparison.Ordinal) ||
            token[3..].Any(ch => !((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f'))))
            return false;

        NativeReminderActionCapture? capture;
        lock (NativeReminderActionGate)
        {
            capture = publishedNativeReminderAction;
            if (capture is null || !string.Equals(capture.Token, token, StringComparison.Ordinal) ||
                capture.Revision != nativeReminderActionRevision ||
                !ReferenceEquals(capture.Owner, viewModel) ||
                Environment.TickCount64 - capture.PublishedAtTick >= 300_000)
                return false;
            // Consume before entering a command. A duplicate queued callback holds.
            publishedNativeReminderAction = null;
        }
        return viewModel.TryRunCapturedNativeReminderAction(capture.Snapshot, followUp);
    }

    private static bool TryRunPreparedDraftPageAction(MainWindowViewModel viewModel, string actionId)
    {
        viewModel.AssertNativeAccessibilityActor();
        if (!Dispatcher.UIThread.CheckAccess() ||
            !viewModel.IsNativeAccessibilityBridgeBindingEligible ||
            !ReferenceEquals(subscribedViewModel, viewModel)) return false;

        if (preparedDraftPagedEntryPointUnavailable || viewModel.IsFirstRunOnboardingActive ||
            !viewModel.HasPreparedDraftRecovery || !viewModel.IsPreparedDraftReviewOpen ||
            string.IsNullOrEmpty(preparedDraftNativeReviewToken) ||
            lastPreparedDraftAccessibilityState is not { ReviewOpen: true } published ||
            !ReferenceEquals(published.ReviewText, viewModel.PreparedDraftReviewText)) return false;
        const string nextPrefix = "prepared-draft-next-page:";
        const string previousPrefix = "prepared-draft-previous-page:";
        var next = actionId.StartsWith(nextPrefix, StringComparison.Ordinal);
        var previous = actionId.StartsWith(previousPrefix, StringComparison.Ordinal);
        if (!next && !previous) return false;
        var token = actionId[(next ? nextPrefix.Length : previousPrefix.Length)..];
        if (!string.Equals(token, preparedDraftNativeReviewToken, StringComparison.Ordinal)) return false;
        var length = viewModel.PreparedDraftReviewText.Length;
        var pageCount = length == 0 ? 1 : 1 + (length - 1) / PreparedDraftNativePageChars;
        if (next)
        {
            if (preparedDraftNativePageIndex + 1 >= pageCount) return false;
            preparedDraftNativePageIndex++;
            return true;
        }
        if (preparedDraftNativePageIndex == 0) return false;
        preparedDraftNativePageIndex--;
        return true;
    }

    private static bool IsQueueReviewActionId(string actionId) =>
        string.Equals(actionId, "queue-review-older-held", StringComparison.Ordinal) ||
        string.Equals(actionId, "queue-review-newer-held", StringComparison.Ordinal) ||
        string.Equals(actionId, "settings-diagnostics-older-loaded-backlog", StringComparison.Ordinal) ||
        string.Equals(actionId, "settings-diagnostics-newer-loaded-backlog", StringComparison.Ordinal) ||
        actionId.StartsWith("held-send-review-cancel:", StringComparison.Ordinal) ||
        actionId.StartsWith("settings-diagnostics-select-backlog:", StringComparison.Ordinal);

    private static bool IsCurrentQueueReviewPublication(
        MainWindowViewModel owner, NativeQueueReviewPublication? publication) =>
        publication is not null &&
        ReferenceEquals(Volatile.Read(ref publishedQueueReview), publication) &&
        ReferenceEquals(publication.Owner, owner) &&
        publication.Epoch == Volatile.Read(ref queueReviewSubscriptionEpoch) &&
        publication.Revision == Volatile.Read(ref queueReviewNotificationRevision) &&
        publication.Revision == Volatile.Read(ref queueReviewAppliedRevision) &&
        publication.MainRevision == Volatile.Read(ref mainQueueNotificationRevision) &&
        publication.MainRevision == Volatile.Read(ref mainQueueAppliedRevision) &&
        Volatile.Read(ref accessibilityDispatcherShuttingDown) == 0;

    private static bool TryRunQueueReviewAccessibilityAction(
        MainWindowViewModel viewModel, string actionId, NativeQueueReviewPublication? publication)
    {
        viewModel.AssertNativeAccessibilityActor();
        if (!Dispatcher.UIThread.CheckAccess() ||
            !viewModel.IsNativeAccessibilityBridgeBindingEligible ||
            !ReferenceEquals(subscribedViewModel, viewModel) ||
            !IsCurrentQueueReviewPublication(viewModel, publication)) return false;

        if (viewModel.IsCommandPaletteOpen || viewModel.IsFirstRunOnboardingActive) return false;
        if (string.Equals(actionId, "queue-review-older-held", StringComparison.Ordinal))
        {
            if (viewModel.HeldSendReviewItems.Count <= (heldSendNativePageFromNewest + 1) * 10) return false;
            heldSendNativePageFromNewest++;
            Volatile.Write(ref publishedQueueReview, null);
            nativeHeldSendRows.Clear();
            queueReviewStateDirty = true;
            QueueAccessibilityStateRefresh("Older loaded held sends selected");
            return true;
        }
        if (string.Equals(actionId, "queue-review-newer-held", StringComparison.Ordinal))
        {
            if (heldSendNativePageFromNewest == 0) return false;
            heldSendNativePageFromNewest--;
            Volatile.Write(ref publishedQueueReview, null);
            nativeHeldSendRows.Clear();
            queueReviewStateDirty = true;
            QueueAccessibilityStateRefresh("Newer loaded held sends selected");
            return true;
        }
        if (viewModel.IsSettingsSection && viewModel.IsSettingsDiagnosticsSection &&
            string.Equals(actionId, "settings-diagnostics-older-loaded-backlog", StringComparison.Ordinal))
        {
            if (viewModel.SyncBacklog.Count <= (backlogNativePageFromNewest + 1) * 25) return false;
            backlogNativePageFromNewest++;
            Volatile.Write(ref publishedQueueReview, null);
            nativeBacklogRows.Clear();
            queueReviewStateDirty = true;
            QueueAccessibilityStateRefresh("Older loaded mail work selected");
            return true;
        }
        if (viewModel.IsSettingsSection && viewModel.IsSettingsDiagnosticsSection &&
            string.Equals(actionId, "settings-diagnostics-newer-loaded-backlog", StringComparison.Ordinal))
        {
            if (backlogNativePageFromNewest == 0) return false;
            backlogNativePageFromNewest--;
            Volatile.Write(ref publishedQueueReview, null);
            nativeBacklogRows.Clear();
            queueReviewStateDirty = true;
            QueueAccessibilityStateRefresh("Newer loaded mail work selected");
            return true;
        }

        const string heldPrefix = "held-send-review-cancel:";
        if (actionId.StartsWith(heldPrefix, StringComparison.Ordinal))
        {
            var token = actionId[heldPrefix.Length..];
            if (!nativeHeldSendRows.TryGetValue(token, out var row) ||
                !IsCurrentQueueReviewPublication(viewModel, publication) ||
                !viewModel.TryCancelNativeHeldSendReview(
                    row.Item, row.Id, row.AccountId, row.Generation)) return false;
            Volatile.Write(ref publishedQueueReview, null);
            nativeHeldSendRows.Clear();
            queueReviewStateDirty = true;
            return true;
        }

        const string backlogPrefix = "settings-diagnostics-select-backlog:";
        if (actionId.StartsWith(backlogPrefix, StringComparison.Ordinal))
        {
            var token = actionId[backlogPrefix.Length..];
            if (!nativeBacklogRows.TryGetValue(token, out var row) ||
                !IsCurrentQueueReviewPublication(viewModel, publication) ||
                !viewModel.TrySelectNativeSyncBacklogReview(
                    row.Item, row.Id, row.AccountId, row.Generation)) return false;
            Volatile.Write(ref publishedQueueReview, null);
            nativeBacklogRows.Clear();
            queueReviewStateDirty = true;
            return true;
        }

        return false;
    }

    private static string RedactNativeAccessibilityActionId(string actionId)
    {
        if (actionId.StartsWith("setup-secret:", StringComparison.Ordinal))
        {
            return "setup-secret:<redacted>";
        }

        if (actionId.StartsWith("setup-email:", StringComparison.Ordinal))
        {
            return "setup-email:<redacted>";
        }

        if (actionId.StartsWith("setup-username:", StringComparison.Ordinal))
        {
            return "setup-username:<redacted>";
        }

        if (actionId.StartsWith("setup-incoming-host:", StringComparison.Ordinal))
        {
            return "setup-incoming-host:<redacted>";
        }

        if (actionId.StartsWith("setup-outgoing-host:", StringComparison.Ordinal))
        {
            return "setup-outgoing-host:<redacted>";
        }

        if (actionId.StartsWith("mail-search:", StringComparison.Ordinal))
        {
            return "mail-search:<redacted>";
        }

        if (actionId.StartsWith("composer-to:", StringComparison.Ordinal))
        {
            return "composer-to:<redacted>";
        }

        if (actionId.StartsWith("composer-subject:", StringComparison.Ordinal))
        {
            return "composer-subject:<redacted>";
        }

        if (actionId.StartsWith("composer-body:", StringComparison.Ordinal))
        {
            return "composer-body:<redacted>";
        }

        if (actionId.StartsWith("prepared-draft-next-page:", StringComparison.Ordinal) ||
            actionId.StartsWith("prepared-draft-previous-page:", StringComparison.Ordinal))
            return "prepared-draft-page:<opaque-token>";
        if (actionId.StartsWith("held-send-review-cancel:", StringComparison.Ordinal) ||
            actionId.StartsWith("settings-diagnostics-select-backlog:", StringComparison.Ordinal))
            return "queue-review:<opaque-token>";

        // Other native actions can contain message, account, or opaque queue
        // identities. Keep the log useful as a handled/ignored signal without
        // copying an unclassified callback payload into diagnostics.
        return "<action>";
    }

    [DllImport("libAvaloniaNative", EntryPoint = "TapalNativeSurfaceRootFactoryV1", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr TapalNativeSurfaceRootFactoryV1();
    [DllImport("libAvaloniaNative", EntryPoint = "TapalNativeSurfaceTreeRetireV1", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr TapalNativeSurfaceTreeRetireV1();

    // Tapal product patch only; missing older runtime export means no scoped
    // native action publication, never an invented successful native receipt.
    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityOnboardingReviewV1", CallingConvention = CallingConvention.Cdecl)]
    private static extern int TapalSetAvaloniaNativeAccessibilityOnboardingReviewV1(
        IntPtr window, [In] byte[] prefix, nuint prefixLength, int mode);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityGetStartedVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityGetStartedVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySampleWalkthroughState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySampleWalkthroughState(
        int visible,
        int stage,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string detail);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySetupVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySetupVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityAccountSetupVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityAccountSetupVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySetupFinishState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySetupFinishState(
        int visible,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string primaryActionTitle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string primaryActionHelp);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySetupRecoveryState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySetupRecoveryState(
        int visible,
        int canRetry,
        int canReview,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string detail,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string retryLabel);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityHomeVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityHomeVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityDailyMailVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityDailyMailVisible(
        int visible,
        int hasUnread,
        int hasAttachmentPreview,
        int hasPriorityItem,
        int correctionEditorOpen,
        int canSaveCorrection,
        int canUndoCorrection);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityCleanVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityCleanVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityCleanDecisionState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityCleanDecisionState(
        int hasVisibleGroups,
        int canApplyDecision,
        int confirmationOpen,
        int overviewDetailsExpanded,
        int decisionDetailsExpanded,
        int scanRunning);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityFilesState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityFilesState(
        int visible,
        int hasFirstItem,
        int canScopeCurrentAccount,
        int currentAccountOnly,
        int canLoadMore,
        int firstCanPreview,
        int firstCanSave,
        int firstCanOpen,
        int firstCanRecover,
        int firstCanUseInComposer,
        int firstOpenConfirmationArmed,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string query);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySettingsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityPrivacySettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityPrivacySettingsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityGeneralSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityGeneralSettingsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityAccountsSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityAccountsSettingsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityAccountsLifecycleState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityAccountsLifecycleState(
        int hasAccounts,
        int canManageSelectedAccount,
        int canPauseSelectedAccount,
        int removalConfirmationOpen,
        int keepLocalOptionVisible,
        int keepLocalMail,
        int lifecycleBusy);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityAccountsNotificationControlsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityAccountsNotificationControlsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityMailSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityMailSettingsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityComposingSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityComposingSettingsVisible(int visible);

    private static void TrySetProviderContentRecoveryState(bool canReview, bool canStop, bool canCancel, string status)
    {
        if (providerContentRecoveryEntryPointUnavailable) return;
        try { TapalSetAvaloniaNativeAccessibilityProviderContentRecoveryState(canReview ? 1 : 0, canStop ? 1 : 0, canCancel ? 1 : 0, status); }
        catch (EntryPointNotFoundException)
        {
            providerContentRecoveryEntryPointUnavailable = true;
            AppStartupTrace.Write("Native download recovery actions unavailable; updated native accessibility package required.");
        }
    }

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityProviderContentRecoveryState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityProviderContentRecoveryState(
        int canReview, int canStop, int canCancel, [MarshalAs(UnmanagedType.LPUTF8Str)] string status);

    private static void TrySetRuleScopeSummary(string summary)
    {
        if (ruleScopeSummaryEntryPointUnavailable) return;
        try { TapalSetAvaloniaNativeAccessibilityRuleScopeSummary(summary); }
        catch (EntryPointNotFoundException)
        {
            // An older native package must not interrupt the remaining state
            // refresh. Scope accessibility requires the matching rebuilt patch.
            ruleScopeSummaryEntryPointUnavailable = true;
            AppStartupTrace.Write("Native rule scope summary unavailable; updated native accessibility package required.");
        }
    }

    private static bool accountCloseNoticeEntryPointUnavailable;
    internal static Func<IntPtr, byte[], nuint, int>? AccountSetupCloseNoticePublisherForTests { get; set; }
    internal static Action<int, int, int, int>? PrivacyChoicesPublisherForTests { get; set; }

    internal static void ResetAccountCloseNoticeTestStateForTests()
    {
        AccountSetupCloseNoticePublisherForTests = null;
        accountCloseNoticeEntryPointUnavailable = false;
    }

    internal static bool IsAccountCloseNoticeUnavailableForTests => accountCloseNoticeEntryPointUnavailable;

    internal sealed class AccountCloseNoticeTestScope : IDisposable
    {
        private readonly Action<bool> publish;
        private readonly Action<string> neutralize;
        private readonly Func<Exception?> getFailure;
        private readonly Func<Exception?> getWithdrawalFailure;
        private readonly Action restore;
        private int disposed;

        internal AccountCloseNoticeTestScope(
            Action<bool> publish,
            Action<string> neutralize,
            Func<Exception?> getFailure,
            Func<Exception?> getWithdrawalFailure,
            Action restore)
        {
            this.publish = publish;
            this.neutralize = neutralize;
            this.getFailure = getFailure;
            this.getWithdrawalFailure = getWithdrawalFailure;
            this.restore = restore;
        }

        internal Exception? Failure => getFailure();
        internal Exception? WithdrawalFailure => getWithdrawalFailure();

        internal void Publish(bool accountsVisible) => publish(accountsVisible);

        internal void Neutralize(string stage) => neutralize(stage);

        internal void Dispose() => ((IDisposable)this).Dispose();

        void IDisposable.Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            restore();
        }
    }

    internal static AccountCloseNoticeTestScope InstallAccountCloseNoticeTestRegistration(
        MainWindowViewModel owner,
        IntPtr nativeWindow)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (!Dispatcher.UIThread.CheckAccess())
        {
            throw new InvalidOperationException("Account close notice test registration requires the UI thread.");
        }

        var registration = new NativeManagedRegistration(owner, null!, nativeWindow);
        var previousRegistration = Interlocked.Exchange(ref nativeManagedRegistration, registration);
        var previousSubscribed = subscribedViewModel;
        subscribedViewModel = owner;
        var previousAttempted = nativeAccessibilityInstallAttempted;
        nativeAccessibilityInstallAttempted = true;
        return new AccountCloseNoticeTestScope(
            accountsVisible => TrySetAccountSetupCloseNotice(owner, accountsVisible),
            stage => NeutralizeRefusedAccessibilityRefresh(stage),
            () => registration.AccountCloseNoticeFailure,
            () => registration.AccountCloseNoticeWithdrawalFailure,
            () =>
            {
                if (ReferenceEquals(Volatile.Read(ref nativeManagedRegistration), registration))
                {
                    Volatile.Write(ref nativeManagedRegistration, previousRegistration);
                }
                if (ReferenceEquals(subscribedViewModel, owner))
                {
                    subscribedViewModel = previousSubscribed;
                }
                nativeAccessibilityInstallAttempted = previousAttempted;
            });
    }

    private static int InvokeAccountSetupCloseNoticeNative(IntPtr originalWindow, byte[] bytes) =>
        AccountSetupCloseNoticePublisherForTests is { } testPublisher
            ? testPublisher(originalWindow, bytes, (nuint)bytes.Length)
            : TapalSetAvaloniaNativeAccessibilityAccountSetupCloseNoticeV1(
                originalWindow,
                bytes,
                (nuint)bytes.Length);
    private static bool OwnsAccountCloseNoticeAttempt(NativeManagedRegistration original, object? attempt, bool began) =>
        Dispatcher.UIThread.CheckAccess() && ReferenceEquals(Volatile.Read(ref nativeManagedRegistration), original) &&
        original.Lifetime.IsOpen && ReferenceEquals(subscribedViewModel, original.Owner) &&
        (began ? original.AccountCloseNotice.IsCurrent(original.Owner, attempt) : !original.AccountCloseNotice.IsOpen);

    private static bool WithdrawAccountSetupCloseNotice(NativeManagedRegistration original, object? attempt, bool began, byte[]? preparedCurrentWarning = null)
    {
        if (accountCloseNoticeEntryPointUnavailable || !OwnsAccountCloseNoticeAttempt(original, attempt, began)) return false;
        // Store only empty or the caller's already prepared/current warning
        // before notification. A nested newer publication wins; no later clear.
        var bytes = preparedCurrentWarning ?? [];
        return InvokeAccountSetupCloseNoticeNative(original.OriginalWindow, bytes) == 1;
    }

    private static void TrySetAccountSetupCloseNotice(MainWindowViewModel owner, bool accountsVisible)
    {
        if (accountCloseNoticeEntryPointUnavailable || !Dispatcher.UIThread.CheckAccess()) return;
        var registration = Volatile.Read(ref nativeManagedRegistration);
        if (registration is null || !ReferenceEquals(registration.Owner, owner) ||
            !registration.Lifetime.IsOpen || !ReferenceEquals(subscribedViewModel, owner)) return;
        object? attempt = null; var began = false; var published = false; Exception? first = null;
        MainWindowViewModel.AccountSetupCloseNoticePresentation? originalProjection = null;
        byte[]? originalWarning = null;
        try
        {
            // Revoke the old attempt before localization, encoding or native callbacks.
            attempt = registration.AccountCloseNotice.Begin(owner); began = true;
            var close = owner.CaptureAccountSetupCloseNoticePresentation();
            originalProjection = close;
            var warning = StrictNativeActionUtf8.GetBytes(close.Caption);
            if (warning.Length > 4096) throw new InvalidOperationException("The fixed account close caption exceeds its native byte bound.");
            originalWarning = warning;
            var original = owner.CaptureAccountSetupRecoveryTextPresentation(close);
            bool Current() => OwnsAccountCloseNoticeAttempt(registration, attempt, began) &&
                owner.IsNativeAccessibilityBridgeBindingEligible && owner.IsCurrentAccountSetupRecoveryTextPresentation(original) &&
                accountsVisible == (owner.IsSettingsSection && owner.IsSettingsAccountsSection && !owner.IsFirstRunOnboardingActive) &&
                OwnsAccountCloseNoticeAttempt(registration, attempt, began);
            if (!Current()) return;
            var bytes = StrictNativeActionUtf8.GetBytes(accountsVisible ? original.Caption : "");
            if (bytes.Length > 4096) throw new InvalidOperationException("The fixed account close caption exceeds its native byte bound.");
            if (!Current()) return;
            var returned = InvokeAccountSetupCloseNoticeNative(
                registration.OriginalWindow, bytes);
            published = returned == 1 && Current();
            if (!published) AppStartupTrace.Write("Native account close caption publication unconfirmed.");
        }
        catch (EntryPointNotFoundException error)
        {
            first = error; registration.AccountCloseNoticeFailure ??= error;
            accountCloseNoticeEntryPointUnavailable = true;
            AppStartupTrace.Write("Native account close caption unavailable; matching rebuilt product patch required.");
        }
        catch (Exception error)
        {
            first = error; registration.AccountCloseNoticeFailure ??= error; throw;
        }
        finally
        {
            if (!published)
            {
                try
                {
                    // Busy-only invalidation must not suppress a still-current
                    // warning. Use only this capture's already encoded bytes;
                    // never sample a newer warning or clear a nested publish.
                    byte[]? safeWarning = null;
                    if (OwnsAccountCloseNoticeAttempt(registration, attempt, began) && originalWarning is not null &&
                        originalProjection is { } captured && owner.IsCurrentAccountSetupCloseNoticePresentation(captured))
                        safeWarning = originalWarning;
                    _ = WithdrawAccountSetupCloseNotice(registration, attempt, began, safeWarning);
                }
                catch (Exception withdrawal)
                {
                    registration.AccountCloseNoticeWithdrawalFailure ??= withdrawal;
                    if (first is null) throw; // Preserve the original publication FIRST otherwise.
                }
            }
        }
    }

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityAccountSetupCloseNoticeV1", CallingConvention = CallingConvention.Cdecl)]
    private static extern int TapalSetAvaloniaNativeAccessibilityAccountSetupCloseNoticeV1(
        IntPtr originalWindow, byte[] captionBytes, nuint captionLength);

    private static void TrySetRuleAttemptStatus(string status)
    {
        if (ruleAttemptStatusEntryPointUnavailable) return;
        try { TapalSetAvaloniaNativeAccessibilityRulesAttemptStatus(status); }
        catch (EntryPointNotFoundException)
        {
            ruleAttemptStatusEntryPointUnavailable = true;
            AppStartupTrace.Write("Native Rules attempt status unavailable; updated native accessibility package required.");
        }
    }

    private static void TrySetRulesHeldDraftState(MainWindowViewModel viewModel, bool rulesSettingsVisible)
    {
        if (rulesHeldDraftStateEntryPointUnavailable) return;
        try
        {
            TapalSetAvaloniaNativeAccessibilityRulesHeldDraftStateV4(
                rulesSettingsVisible && viewModel.IsMailRuleEditorHeldForReview ? 1 : 0,
                rulesSettingsVisible && viewModel.IsMailRuleEditorCreateAvailable ? 1 : 0,
                rulesSettingsVisible && viewModel.IsMailRuleEditorCreateArmed ? 1 : 0,
                rulesSettingsVisible && viewModel.IsMailRuleEditorCopyAvailable ? 1 : 0,
                rulesSettingsVisible && viewModel.IsMailRuleEditorCopyArmed ? 1 : 0,
                rulesSettingsVisible && viewModel.IsMailRuleEditorRebaseAvailable ? 1 : 0,
                rulesSettingsVisible && viewModel.IsMailRuleEditorRebaseArmed ? 1 : 0,
                rulesSettingsVisible && viewModel.IsMailRuleEditorDiscardArmed ? 1 : 0,
                rulesSettingsVisible ? viewModel.NativeHeldMailRuleActionToken : string.Empty);
        }
        catch (EntryPointNotFoundException)
        {
            rulesHeldDraftStateEntryPointUnavailable = true;
            AppStartupTrace.Write("Native Rules held-draft controls unavailable; updated native accessibility package required.");
        }
    }

    private static int ReadNativeManualEntryCapabilities()
    {
        try { return TapalGetAvaloniaNativeManualEntryCapabilities(); }
        catch (DllNotFoundException) { return 0; }
        catch (EntryPointNotFoundException) { return 0; }
        catch (BadImageFormatException) { return 0; }
    }

    private static bool IsRegistryAgentClientId(string id) =>
        id.Length == 38 && id.StartsWith("agent-", StringComparison.Ordinal) &&
        id[6..].All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    [DllImport("libAvaloniaNative", EntryPoint = "TapalGetAvaloniaNativeManualEntryCapabilities", CallingConvention = CallingConvention.Cdecl)]
    private static extern int TapalGetAvaloniaNativeManualEntryCapabilities();

    [DllImport("libAvaloniaNative", EntryPoint = "TapalBeginAvaloniaNativeAccessibilityAgentChoices", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalBeginAvaloniaNativeAccessibilityAgentChoices();

    [DllImport("libAvaloniaNative", EntryPoint = "TapalAppendAvaloniaNativeAccessibilityAgentChoice", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalAppendAvaloniaNativeAccessibilityAgentChoice(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string help,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string actionId);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalEndAvaloniaNativeAccessibilityAgentChoices", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalEndAvaloniaNativeAccessibilityAgentChoices();

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityRuleScopeSummary", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityRuleScopeSummary(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string summary);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityRulesAttemptStatus", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityRulesAttemptStatus(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string status);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityRulesSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityRulesSettingsVisible(int visible);

    // V4 adds same-ID rebase review state to the captured-token ABI. Earlier native
    // packages cannot advertise this complete held-action tree.
    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityRulesHeldDraftStateV4", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityRulesHeldDraftStateV4(
        int held, int createAvailable, int createArmed, int copyAvailable, int copyArmed,
        int rebaseAvailable, int rebaseArmed, int discardArmed,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string actionToken);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityRulesFields", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityRulesFields(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string ruleName,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pattern);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySafetySettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySafetySettingsVisible(int visible, int confirmationOpen);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySafetyFields", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySafetyFields(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string senderEmail,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string note);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySafetyNotificationFields", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySafetyNotificationFields(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string senderEmail,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string note);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityNotificationsSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityNotificationsSettingsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityCleanupSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityCleanupSettingsVisible(
        int visible,
        int canCancelReplay,
        int canPauseReplay,
        int canResumeReplay);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityAgentsSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityAgentsSettingsVisible(
        int visible,
        int hasSelectedClient,
        int hasOneTimeToken);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityDiagnosticsSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityDiagnosticsSettingsVisible(
        int visible,
        int canCancelBacklogItem,
        int canRetryBacklogItem,
        int retryConfirmationOpen,
        int canCancelMailImport,
        int canRequestMailImportRollback,
        int mailImportRollbackConfirmationOpen);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalBeginAvaloniaNativeAccessibilityQueueReview", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalBeginAvaloniaNativeAccessibilityQueueReview(
        int heldVisible, int hasMoreHeld, int backlogVisible, int hasMoreBacklog,
        int hasOlderHeld, int hasNewerHeld, int hasOlderBacklog, int hasNewerBacklog);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalAppendAvaloniaNativeAccessibilityHeldSendReviewRow", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalAppendAvaloniaNativeAccessibilityHeldSendReviewRow(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string detail,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string textActionId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string cancelActionId);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalAppendAvaloniaNativeAccessibilityBacklogReviewRow", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalAppendAvaloniaNativeAccessibilityBacklogReviewRow(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string detail,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string selectActionId);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalEndAvaloniaNativeAccessibilityQueueReview", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalEndAvaloniaNativeAccessibilityQueueReview();

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityViewingSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityViewingSettingsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityRightRailVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityRightRailVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityRightRailExpanded", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityRightRailExpanded(int expanded);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityRightRailItems", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityRightRailItems(int availableItemMask);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityRightRailDescriptorsV1", CallingConvention = CallingConvention.Cdecl)]
    private static extern int TapalSetAvaloniaNativeAccessibilityRightRailDescriptorsV1(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string orderedActionIds,
        [In] int[] visualSlots,
        int count,
        int availableItemMask);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityPaneToggles", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityPaneToggles(
        int visible,
        int accountsRailExpanded,
        int messageListExpanded,
        int contentWorkspaceExpanded,
        int statusBarExpanded);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityMailboxFilters", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityMailboxFilters(int visible, int availableMask);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityMailSelectionState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityMailSelectionState(int visible, int active);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityMailSearchState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityMailSearchState(
        int visible,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityCommandPaletteState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityCommandPaletteState(
        int visible,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string query);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityCommandPaletteCanRun", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityCommandPaletteCanRun(int canRun);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityComposerState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityComposerState(int composeVisible, int composerOpen);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityPreparedDraftState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityPreparedDraftState(
        int visible,
        int canAct,
        int canCopy,
        int reviewOpen,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string summary,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string reviewText);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityPreparedDraftPagedState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityPreparedDraftPagedState(
        int visible, int canAct, int canCopy, int reviewOpen, int hasPreviousPage, int hasNextPage,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string summary,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string reviewText,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string reviewToken);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityComposerFields", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityComposerFields(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string to,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string subject,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string body,
        int canSaveDraft,
        int canSend);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySelectedMessageReminderActionTokenV1", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySelectedMessageReminderActionTokenV1(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string token);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySelectedMessageActionsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySelectedMessageActionsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityDestructiveConfirmationVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityDestructiveConfirmationVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityPrivacyChoices", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityPrivacyChoices(
        int blockRemoteContent,
        int requireAttachmentConfirmation,
        int enableLocalAi,
        int enableLocalEmbeddings);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySetupEmailValue", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySetupEmailValue([MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySetupCredentialState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySetupCredentialState(
        int credentialEntryVisible,
        int advancedServerSettingsOpen,
        int manualServerSettingsVisible,
        int secretEntered,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string credentialUserName,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string incomingHost,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string incomingPort,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string outgoingHost,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string outgoingPort);
}
