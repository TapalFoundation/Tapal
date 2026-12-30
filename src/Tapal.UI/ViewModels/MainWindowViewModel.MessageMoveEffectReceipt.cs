using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Store acquisition only. The original-move owner retains this typed result
    // before any observable publication; Undo requires a separate exact restore.
    private sealed record MessageMoveRowEffectReceipt(
        string AccountId,
        string? AccountIncarnationId,
        string MessageId,
        string? ExpectedLocalIncarnationToken,
        MessageMoveExpectedRoute ExpectedRoute,
        string ObservedSourceFolderId,
        string DestinationFolderId,
        string DestinationName,
        MessageOperationKind Kind,
        MessageMoveEffectResult StoreEffect,
        QueueCreationIdentity? AdmittedWriter,
        bool EffectIdentityHeld,
        bool IssuerCleanupHeld,
        string? IssuerCleanupDetail)
    {
        // A missing or malformed placement stamp blocks exact Undo, but never
        // demotes an otherwise acknowledged local move to Unconfirmed.
        // Only the original committed provider queue construction sets this.
        // An attempted ID or a later latest-row read cannot authorize Undo.
        public QueuedMailOperation? OriginalOperation { get; init; }

        public bool UndoPlacementHeld =>
            StoreEffect.Disposition == MessageMoveEffectDisposition.Committed &&
            !IsCanonicalMovePlacement(StoreEffect.CommittedPlacementGeneration);
    }

    private static bool IsCanonicalMovePlacement([global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? value) =>
        Guid.TryParseExact(value, "N", out var parsed) &&
        parsed != Guid.Empty &&
        string.Equals(parsed.ToString("N"), value, StringComparison.Ordinal);

    private async Task<MessageMoveRowEffectReceipt> AcquireMoveRowEffectReceiptAsync(
        MailMessageSummary observed,
        string? accountIncarnationId,
        MailFolder destination,
        IReadOnlyList<MailFolder> folders,
        bool providerReplay,
        bool isUndoRestore,
        CancellationToken cancellationToken,
        QueueCreationIdentity? originalWriter = null,
        string? expectedPlacementGeneration = null,
        IQueueCreationIdentitySelection? originalSelection = null,
        string? expectedLocalAccountGeneration = null,
        MailProviderKind? expectedProviderKind = null,
        OriginalMailingListCleaningExpectation? expectedCleaning = null,
        OriginalMailingListFrozenMoveExpectation? expectedFrozen = null)
    {
        RequireAppEffect(TapalAppEffect.ProviderMailChanges);
        ArgumentNullException.ThrowIfNull(observed);
        if ((providerReplay || isUndoRestore) && string.IsNullOrWhiteSpace(accountIncarnationId))
            throw new InvalidOperationException("The original provider account lifetime is unavailable.");
        if ((expectedLocalAccountGeneration is null) != (expectedProviderKind is null))
            throw new InvalidOperationException("The approved account source is incomplete.");
        if (expectedCleaning is not null && (isUndoRestore || expectedLocalAccountGeneration is null ||
            expectedProviderKind is null || expectedCleaning.Scope.AccountId != observed.AccountId ||
            expectedCleaning.Row.Source.MessageId != observed.Id ||
            expectedCleaning.Scope.ExpectedAccountIncarnationId != accountIncarnationId))
            throw new InvalidOperationException("The original list-cleaning source is incomplete.");
        if(expectedFrozen is not null && (isUndoRestore || expectedCleaning is null ||
            expectedFrozen.CurrentOriginal!=expectedCleaning || !MailCleaningCohortStorageFormat.IsOperationId(expectedFrozen.OperationId)))
            throw new InvalidOperationException("The same frozen original row expectation is required.");
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(folders);
        if (isUndoRestore && !IsCanonicalMovePlacement(expectedPlacementGeneration))
            throw new InvalidOperationException("The original placement receipt is unavailable.");
        if (isUndoRestore && providerReplay != (originalWriter is not null))
            throw new InvalidOperationException("The original queue writer receipt is unavailable.");
        if (LegacySampleMailboxIdentity.IsReservedAccountId(observed.AccountId))
            throw new InvalidOperationException(
                "This message account is unavailable for a local move.");

        // Capture the selected row and folder preimage before the first await.
        // The store admits this exact row incarnation again under its SQL gate.
        var accountId = observed.AccountId;
        var messageId = observed.Id;
        var token = observed.LocalIncarnationToken;
        var sourceFolderId = observed.FolderId;
        var destinationFolderId = destination.Id;
        var destinationName = destination.Name;
        if (!string.Equals(destination.AccountId, accountId, StringComparison.Ordinal) ||
            !folders.Any(folder =>
                string.Equals(folder.Id, destinationFolderId, StringComparison.Ordinal) &&
                string.Equals(folder.AccountId, accountId, StringComparison.Ordinal)))
            throw new InvalidOperationException("The destination folder is no longer in this message account.");
        var source = folders.FirstOrDefault(folder =>
            string.Equals(folder.Id, sourceFolderId, StringComparison.Ordinal) &&
            string.Equals(folder.AccountId, accountId, StringComparison.Ordinal)) ??
            throw new InvalidOperationException("The message folder is no longer in this account.");
        var sourceProviderPath = source.ProviderPath ?? source.Name;
        var destinationProviderPath = destination.ProviderPath ?? destination.Name;
        var providerMessageId = observed.ProviderMessageId ?? observed.Id;
        var expectedRoute = new MessageMoveExpectedRoute(
            sourceFolderId, source.Kind, sourceProviderPath, providerMessageId,
            null, destination.Kind, destinationProviderPath);
        var kind = isUndoRestore ? MessageOperationKind.Restore : destination.Kind switch
        {
            WellKnownFolder.Trash => MessageOperationKind.Delete,
            WellKnownFolder.Archive => MessageOperationKind.Archive,
            _ => MessageOperationKind.Move
        };
        QueueCreationIdentity? admittedWriter = null;
        QueuedMailOperation? constructedOperation = null;

        MessageMoveRowEffectReceipt Receipt(MessageMoveEffectResult effect,
            string? expectedQueueOperationId = null,
            bool issuerCleanupHeld = false, string? issuerCleanupDetail = null) =>
            new(accountId, accountIncarnationId, messageId, token, expectedRoute, sourceFolderId,
                destinationFolderId, destinationName, kind, effect, admittedWriter,
                !string.Equals(effect.AccountId, accountId, StringComparison.Ordinal) ||
                !string.Equals(effect.MessageId, messageId, StringComparison.Ordinal) ||
                !string.Equals(effect.DestinationFolderId, destinationFolderId, StringComparison.Ordinal) ||
                (effect.Disposition == MessageMoveEffectDisposition.Committed &&
                 !string.Equals(effect.PreviousFolderId, sourceFolderId,
                     StringComparison.Ordinal)) ||
                (expectedLocalAccountGeneration is not null &&
                 effect.Disposition == MessageMoveEffectDisposition.Committed &&
                 !string.Equals(effect.CommittedLocalAccountGeneration,
                     expectedLocalAccountGeneration, StringComparison.Ordinal)) ||
                (providerReplay && effect.Disposition == MessageMoveEffectDisposition.Committed &&
                 admittedWriter is null) ||
                (admittedWriter is not null &&
                 (!string.Equals(admittedWriter.AccountId, accountId,
                     StringComparison.Ordinal) ||
                  !string.Equals(admittedWriter.AccountIncarnationId,
                      accountIncarnationId, StringComparison.Ordinal))) ||
                (providerReplay && expectedQueueOperationId is not null &&
                 (!string.Equals(effect.AttemptedQueueOperationId, expectedQueueOperationId,
                     StringComparison.Ordinal) ||
                  (effect.Disposition == MessageMoveEffectDisposition.Committed &&
                   !string.Equals(effect.CommittedQueueOperationId, expectedQueueOperationId,
                       StringComparison.Ordinal)))) ||
                (!providerReplay && effect.CommittedQueueOperationId is not null),
                issuerCleanupHeld, issuerCleanupDetail)
            {
                OriginalOperation = !isUndoRestore &&
                    effect.Disposition == MessageMoveEffectDisposition.Committed &&
                    constructedOperation is not null &&
                    string.Equals(effect.CommittedQueueOperationId,
                        constructedOperation.Id, StringComparison.Ordinal)
                        ? constructedOperation : null
            };

        MessageMoveEffectResult Result(MessageMoveEffectDisposition disposition,
            string? attemptedQueueId, string detail) =>
            new(disposition, accountId, messageId, destinationFolderId,
                null, null, attemptedQueueId, false, detail);

        if (string.IsNullOrWhiteSpace(token))
            return Receipt(Result(MessageMoveEffectDisposition.NoEffect, null,
                "The selected message has no verified local row incarnation. Refresh before moving it."));
        if (string.Equals(sourceFolderId, destinationFolderId, StringComparison.Ordinal))
            return Receipt(Result(MessageMoveEffectDisposition.NoEffect, null,
                "The message is already in this destination folder."));

        if (!providerReplay)
        {
            // The typed store owns commit/cleanup truth for local-only moves.
            try
            {
                var effect = isUndoRestore
                    ? await commandService.RestoreMessageToFolderWithEffectAsync(
                        accountId, accountIncarnationId!, messageId,
                        destinationFolderId, token, expectedPlacementGeneration!,
                        expectedRoute, cancellationToken)
                    : expectedFrozen is not null
                    ? await commandService.MoveMessageToFolderWithEffectAsync(accountId,accountIncarnationId,messageId,
                        destinationFolderId,token,expectedRoute,expectedProviderKind!.Value,expectedLocalAccountGeneration!,expectedFrozen,cancellationToken)
                    : expectedCleaning is not null
                    ? await commandService.MoveMessageToFolderWithEffectAsync(
                        accountId, accountIncarnationId, messageId, destinationFolderId, token, expectedRoute,
                        expectedProviderKind!.Value, expectedLocalAccountGeneration!, expectedCleaning, cancellationToken)
                    : expectedLocalAccountGeneration is { } originalGeneration
                    ? await commandService.MoveMessageToFolderWithEffectAsync(
                        accountId, accountIncarnationId, messageId,
                        destinationFolderId, token, expectedRoute,
                        expectedProviderKind!.Value, originalGeneration, cancellationToken)
                    : await commandService.MoveMessageToFolderWithEffectAsync(
                        accountId, accountIncarnationId!, messageId,
                        destinationFolderId, token, expectedRoute,
                        cancellationToken);
                return Receipt(effect);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return Receipt(Result(MessageMoveEffectDisposition.Unconfirmed, null,
                    exception.GetType().Name));
            }
        }

        var location = new RemoteMessageLocation(sourceProviderPath, providerMessageId);
        object payload = kind switch
        {
            MessageOperationKind.Restore or MessageOperationKind.Move =>
                new MoveMailOperation(location, destinationProviderPath),
            MessageOperationKind.Archive =>
                new ArchiveMailOperation(location, destinationProviderPath),
            MessageOperationKind.Delete =>
                new DeleteMailOperation(location, Permanent: false),
            _ => throw new InvalidOperationException("Unsupported message move kind.")
        };

        // Selection records the configured writer. Admission reacquires that
        // same selected writer and remains retained through the typed store call.
        MessageMoveEffectResult? storeEffect = null;
        string? attemptedQueueId = null;
        var enteredStore = false;
        var invocation = await RunOriginalMailRowWriterAsync(accountId, accountIncarnationId!, originalSelection,
            isUndoRestore ? originalWriter : null, async (admission, admittedIdentity) =>
        {
            admittedWriter = admittedIdentity;
            attemptedQueueId = expectedFrozen?.OperationId ?? $"{kind.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}";
            if(expectedFrozen is not null && !attemptedQueueId.StartsWith(kind.ToString().ToLowerInvariant()+"-",StringComparison.Ordinal))
                throw new InvalidOperationException("The retained original queue operation kind changed.");
            var operation = new QueuedMailOperation(
                Id: attemptedQueueId,
                Kind: kind,
                AccountId: accountId,
                MessageId: messageId,
                CreatedAt: DateTimeOffset.UtcNow,
                SerializedPayload: ProviderNeutralMailOperationPayloads.Serialize(kind, payload),
                AttemptCount: 0) { CreationIdentity = admittedIdentity };
            constructedOperation = operation;
            enteredStore = true;
            return isUndoRestore
                ? await commandService.RestoreMessageMoveOperationWithEffectAsync(
                    operation, destinationFolderId, admittedIdentity.AccountIncarnationId,
                    token, expectedPlacementGeneration!, expectedRoute,
                    admission, cancellationToken)
                : expectedFrozen is not null
                ? await commandService.ApplyMessageMoveOperationWithEffectAsync(operation,destinationFolderId,token,expectedRoute,
                    expectedProviderKind!.Value,expectedLocalAccountGeneration!,expectedFrozen,admission,cancellationToken)
                : expectedCleaning is not null
                ? await commandService.ApplyMessageMoveOperationWithEffectAsync(
                    operation, destinationFolderId, token, expectedRoute, expectedProviderKind!.Value,
                    expectedLocalAccountGeneration!, expectedCleaning, admission, cancellationToken)
                : expectedLocalAccountGeneration is { } originalGeneration
                ? await commandService.ApplyMessageMoveOperationWithEffectAsync(
                    operation, destinationFolderId, token, expectedRoute,
                    expectedProviderKind!.Value, originalGeneration, admission, cancellationToken)
                : await commandService.ApplyMessageMoveOperationWithEffectAsync(
                    operation, destinationFolderId, token, expectedRoute,
                    admission, cancellationToken);
        }, cancellationToken);
        storeEffect = invocation.Result ?? Result(enteredStore
                ? MessageMoveEffectDisposition.Unconfirmed : MessageMoveEffectDisposition.NoEffect,
            enteredStore ? attemptedQueueId : null, invocation.Failure?.GetType().Name ?? "The typed store returned no move receipt.");
        var issuerCleanupHeld = invocation.CleanupFailure is not null;
        var issuerCleanupDetail = invocation.CleanupFailure?.GetType().Name;

        return Receipt(storeEffect ?? Result(MessageMoveEffectDisposition.Unconfirmed,
            attemptedQueueId, "The typed store returned no move receipt."),
            enteredStore ? attemptedQueueId : null, issuerCleanupHeld, issuerCleanupDetail);
    }

    private sealed record OriginalMailRowWriterResult<T>(T? Result, QueueCreationIdentity? Writer,
        Exception? Failure, Exception? CleanupFailure) where T : class;

    // SAME selected-account admission and its fully awaited physical return.
    // Legacy Move and current Read/Move keep their own typed effect semantics.
    private async Task<OriginalMailRowWriterResult<T>> RunOriginalMailRowWriterAsync<T>(string accountId,
        string accountIncarnationId, IQueueCreationIdentitySelection? originalSelection,
        QueueCreationIdentity? requiredWriter,
        Func<IQueueCreationIdentityAdmission, QueueCreationIdentity, Task<T>> body, CancellationToken token) where T : class
    {
        IQueueCreationIdentityAdmission? admission = null;
        QueueCreationIdentity? writer = null;
        T? result = null;
        Exception? first = null, cleanup = null;
        try
        {
            var selection = originalSelection ?? await accountConfigurationStore.CaptureCurrentSelectionAsync(accountId, token);
            if (selection.Identity.AccountId != accountId || selection.Identity.AccountIncarnationId != accountIncarnationId)
                throw new InvalidOperationException("The selected account lifetime changed before move admission.");
            if (requiredWriter is not null && selection.Identity != requiredWriter)
                throw new InvalidOperationException("The original selected queue writer changed before restore.");
            admission = await accountConfigurationStore.AcquireSameSelectedAdmissionAsync(selection, token);
            var admitted = admission.Identity;
            if (admitted != selection.Identity || requiredWriter is not null && admitted != requiredWriter)
                throw new InvalidOperationException("The selected queue writer changed before move admission.");
            writer = admitted;
            result = await body(admission, admitted);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { first = error; }
        finally
        {
            if (admission is not null)
                try { await admission.DisposeAsync(); }
                catch (Exception error) when (error is not OutOfMemoryException) { cleanup = error; }
        }
        return new(result, writer, first, cleanup);
    }

    private sealed record SubscriptionCurrentRowEffectReceipt(MailSubscriptionCurrentActionEffectResult Effect,
        bool EffectIdentityHeld, bool IssuerCleanupHeld);

    private async Task<SubscriptionCurrentRowEffectReceipt> AcquireSubscriptionCurrentRowEffectReceiptAsync(
        IRetainedOriginalCleaningBatchPublication publication, MailSubscriptionCurrentActionPlan plan,
        MailSubscriptionCurrentActionRowIntent row, OriginalMailingListCleaningExpectation currentOriginal,
        IQueueCreationIdentitySelection? selection, CancellationToken token)
    {
        RequireAppEffect(TapalAppEffect.ProviderMailChanges);
        var replay = MailSubscriptionCurrentActionsFormat.RequiresReplay(plan.Scope.ExpectedProviderKind);
        if (!MailSubscriptionCurrentActionsFormat.IsPlan(plan) ||
            !plan.Rows.Any(actual => ReferenceEquals(actual, row)) ||
            currentOriginal.Scope != plan.Scope || currentOriginal.DatabaseEpoch != plan.SourceDatabaseEpoch)
            throw new InvalidOperationException("The original current-action row is unavailable.");
        QueuedMailOperation? readOperation = null, moveOperation = null;
        var enteredStore = false;
        MailSubscriptionCurrentActionEffectResult? effect = null;
        QueueCreationIdentity? writer = null;
        Exception? first = null, cleanup = null;
        if (replay)
        {
            var invocation = await RunOriginalMailRowWriterAsync(row.AccountId, plan.Scope.ExpectedAccountIncarnationId,
                selection, row.Read?.SelectedQueueWriterIdentity ?? row.Move?.SelectedQueueWriterIdentity,
                async (admission, actualWriter) =>
                {
                    writer = actualWriter;
                    var createdAt = DateTimeOffset.UtcNow;
                    MailSubscriptionCurrentActionQueueOrigin Origin(MailSubscriptionCurrentActionLeg leg) =>
                        new(MailSubscriptionCurrentActionsFormat.RowActionFormat, plan.Link.CohortId, plan.Link.BatchId,
                            row.Ordinal, plan.Link.Actions, leg, row.Read?.OperationId, row.MoveOperationId,
                            leg == MailSubscriptionCurrentActionLeg.Move ? row.Read?.OperationId : null);
                    if (row.Read is { } read)
                        readOperation = new(read.OperationId, MessageOperationKind.MarkRead, row.AccountId, row.MessageId,
                            createdAt, ProviderNeutralMailOperationPayloads.Serialize(MessageOperationKind.MarkRead,
                                new MarkReadMailOperation(read.Request.SourceLocation, true)), 0)
                        { CreationIdentity = actualWriter, SubscriptionCurrentActions = Origin(MailSubscriptionCurrentActionLeg.Read) };
                    if (row.Move is { ExpectedMoveRoute: { } route } move)
                    {
                        var kind = Enum.Parse<MessageOperationKind>(move.OperationKind);
                        var location = new RemoteMessageLocation(route.SourceFolderProviderPath, route.SourceProviderMessageId);
                        object payload = kind switch
                        {
                            MessageOperationKind.Move => new MoveMailOperation(location, route.DestinationFolderProviderPath),
                            MessageOperationKind.Archive => new ArchiveMailOperation(location, route.DestinationFolderProviderPath),
                            MessageOperationKind.Delete => new DeleteMailOperation(location, Permanent: false),
                            _ => throw new InvalidOperationException("The original current Move kind is unavailable.")
                        };
                        moveOperation = new(row.MoveOperationId!, kind, row.AccountId, row.MessageId, createdAt,
                            ProviderNeutralMailOperationPayloads.Serialize(kind, payload), 0)
                        { CreationIdentity = actualWriter, SubscriptionCurrentActions = Origin(MailSubscriptionCurrentActionLeg.Move) };
                    }
                    enteredStore = true;
                    return await commandService.ApplyOriginalSubscriptionCurrentActionsAsync(
                        new(publication, row.Ordinal, currentOriginal, readOperation, moveOperation), admission, token);
                }, token);
            effect = invocation.Result; writer = invocation.Writer; first = invocation.Failure; cleanup = invocation.CleanupFailure;
        }
        else
        {
            try
            {
                enteredStore = true;
                effect = await commandService.ApplyOriginalSubscriptionCurrentActionsAsync(
                    new(publication, row.Ordinal, currentOriginal, null, null), null, token);
            }
            catch (Exception error) when (error is not OutOfMemoryException) { first = error; }
        }
        if (effect is null)
        {
            var read = row.Read is { } expected ? new MessageStateEffectResult(enteredStore
                ? MessageStateEffectDisposition.Unconfirmed : MessageStateEffectDisposition.NoEffect,
                expected.Request.Source, MessageOperationKind.MarkRead, null,
                enteredStore ? readOperation?.Id : null, false, first?.GetType().Name) : null;
            var move = row.Move is not null ? new MessageMoveEffectResult(enteredStore
                ? MessageMoveEffectDisposition.Unconfirmed : MessageMoveEffectDisposition.NoEffect,
                row.AccountId, row.MessageId, plan.Link.DestinationFolderId!, null, null,
                enteredStore ? moveOperation?.Id : null, false, first?.GetType().Name) : null;
            effect = new(row.Ordinal, read, false, null, move) { Failure = first };
        }
        if (cleanup is not null || first is not null)
            effect = effect with { Failure = effect.Failure ?? first ?? cleanup };
        var identityHeld = effect.Ordinal != row.Ordinal ||
            (effect.Read is not null) != (row.Read is not null) || (effect.Move is not null) != (row.Move is not null) ||
            effect.Read is { } actualRead && (row.Read is not { } plannedRead || actualRead.Source != plannedRead.Request.Source ||
                actualRead.Kind != MessageOperationKind.MarkRead ||
                actualRead.Disposition == MessageStateEffectDisposition.Committed && actualRead.CommittedQueueOperationId != readOperation?.Id) ||
            effect.Move is { } actualMove && (actualMove.AccountId != row.AccountId || actualMove.MessageId != row.MessageId ||
                actualMove.DestinationFolderId != plan.Link.DestinationFolderId ||
                actualMove.Disposition == MessageMoveEffectDisposition.Committed &&
                    (actualMove.PreviousFolderId != plan.Scope.SourceFolderId ||
                     actualMove.CommittedLocalAccountGeneration != plan.Scope.ExpectedLocalAccountGeneration ||
                     actualMove.CommittedQueueOperationId != moveOperation?.Id)) ||
            replay && writer != (row.Read?.SelectedQueueWriterIdentity ?? row.Move?.SelectedQueueWriterIdentity);
        return new(effect, identityHeld, cleanup is not null);
    }

    private async Task<MessageMoveRowEffectReceipt> AcquirePendingOriginalImapUndoReceiptAsync(
        OriginalMoveUndoPreparedItem item)
    {
        RequireAppEffect(TapalAppEffect.ProviderMailChanges);
        var original = item.Original;
        var operation = original.OriginalOperation;
        var writer = original.AdmittedWriter;
        var reverse = new MessageMoveExpectedRoute(
            original.DestinationFolderId,
            original.ExpectedRoute.DestinationFolderKind,
            original.ExpectedRoute.DestinationFolderProviderPath,
            original.ExpectedRoute.SourceProviderMessageId,
            original.ExpectedRoute.SourceUidValidity,
            original.ExpectedRoute.SourceFolderKind,
            original.ExpectedRoute.SourceFolderProviderPath);
        MessageMoveEffectResult NoEffect(string detail) =>
            new(MessageMoveEffectDisposition.NoEffect, original.AccountId,
                original.MessageId, original.ObservedSourceFolderId,
                null, null, null, false, detail);
        MessageMoveRowEffectReceipt Receipt(MessageMoveEffectResult result,
            bool issuerCleanupHeld = false, string? issuerCleanupDetail = null) =>
            new(original.AccountId, original.AccountIncarnationId,
                original.MessageId, original.ExpectedLocalIncarnationToken,
                reverse, original.DestinationFolderId,
                original.ObservedSourceFolderId, item.Destination.Name,
                MessageOperationKind.Restore, result, writer,
                !string.Equals(result.AccountId, original.AccountId,
                    StringComparison.Ordinal) ||
                !string.Equals(result.MessageId, original.MessageId,
                    StringComparison.Ordinal) ||
                !string.Equals(result.DestinationFolderId,
                    original.ObservedSourceFolderId, StringComparison.Ordinal) ||
                result.CommittedQueueOperationId is not null ||
                result.AttemptedQueueOperationId is not null ||
                (result.CancelledOriginalQueueOperationId is not null &&
                 !string.Equals(result.CancelledOriginalQueueOperationId,
                     operation?.Id, StringComparison.Ordinal)) ||
                (result.AttemptedOriginalCancellationId is not null &&
                 !string.Equals(result.AttemptedOriginalCancellationId,
                     operation?.Id, StringComparison.Ordinal)) ||
                (result.Disposition != MessageMoveEffectDisposition.Committed &&
                 (result.CancelledOriginalQueueOperationId is not null ||
                  result.CommittedPlacementGeneration is not null ||
                  result.PreviousPlacementGeneration is not null ||
                  result.CommittedLocalAccountGeneration is not null)) ||
                (result.Disposition == MessageMoveEffectDisposition.Committed &&
                 (operation is null || writer is null ||
                  !string.Equals(result.CancelledOriginalQueueOperationId,
                      operation.Id, StringComparison.Ordinal) ||
                  !string.Equals(result.PreviousFolderId,
                      original.DestinationFolderId, StringComparison.Ordinal) ||
                  !string.Equals(result.PreviousPlacementGeneration,
                      item.ExpectedPlacementGeneration, StringComparison.Ordinal) ||
                  !IsCanonicalMovePlacement(result.CommittedPlacementGeneration) ||
                  !string.Equals(result.CommittedLocalAccountGeneration,
                      original.StoreEffect.CommittedLocalAccountGeneration,
                      StringComparison.Ordinal))),
                issuerCleanupHeld, issuerCleanupDetail);

        if (operation is null || writer?.ProviderKind != MailProviderKind.ImapSmtp ||
            !string.Equals(operation.Id,
                original.StoreEffect.CommittedQueueOperationId,
                StringComparison.Ordinal) ||
            operation.CreationIdentity != writer ||
            original.ExpectedLocalIncarnationToken is not { } rowToken ||
            original.StoreEffect.CommittedLocalAccountGeneration is not { } accountGeneration ||
            original.StoreEffect.CommittedImapSourceLocation is not { } sourceLocation)
            return Receipt(NoEffect("The retained original IMAP queue and local lifetime are unavailable."));

        IQueueCreationIdentityAdmission? admission = null;
        MessageMoveEffectResult? effect = null;
        var enteredStore = false;
        var issuerCleanupHeld = false;
        string? issuerCleanupDetail = null;
        try
        {
            var selection = await accountConfigurationStore.CaptureCurrentSelectionAsync(
                original.AccountId, CancellationToken.None);
            if (selection.Identity != writer)
                throw new InvalidOperationException(
                    "The original selected IMAP writer changed before Undo.");
            admission = await accountConfigurationStore.AcquireSameSelectedAdmissionAsync(
                selection, CancellationToken.None);
            if (admission.Identity != writer)
                throw new InvalidOperationException(
                    "The original selected IMAP writer changed before Undo.");
            var request = new PendingOriginalImapMoveUndoRequest(operation,
                original.ObservedSourceFolderId, original.DestinationFolderId,
                original.ExpectedRoute, rowToken, accountGeneration,
                item.ExpectedPlacementGeneration, sourceLocation);
            enteredStore = true;
            effect = await commandService.CancelPendingOriginalImapMoveAndRestoreWithEffectAsync(
                request, admission, CancellationToken.None);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            effect ??= enteredStore
                ? new MessageMoveEffectResult(MessageMoveEffectDisposition.Unconfirmed,
                    original.AccountId, original.MessageId,
                    original.ObservedSourceFolderId, null, null, null,
                    false, error.GetType().Name)
                  { AttemptedOriginalCancellationId = operation.Id }
                : NoEffect(error.GetType().Name);
        }
        finally
        {
            if (admission is not null)
            {
                try { await admission.DisposeAsync(); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    issuerCleanupHeld = true;
                    issuerCleanupDetail = error.GetType().Name;
                }
            }
        }
        return Receipt(effect ?? NoEffect("The original IMAP Undo was not entered."),
            issuerCleanupHeld, issuerCleanupDetail);
    }
}
