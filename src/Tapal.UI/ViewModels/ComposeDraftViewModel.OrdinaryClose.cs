// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Collections.ObjectModel;
using System.Security.Cryptography;

namespace Tapal.App.ViewModels;

public sealed partial class ComposeDraftViewModel
{
    // The existing draft owns acceptance. This gate does not freeze arbitrary
    // aliases of attachment byte arrays or turn a read receipt into a save.
    private readonly object inputAdmissionGate = new();
    private int acceptedInputDepth;
    private long acceptedMutationRevision;
    private object? ordinaryCloseInputSeal;

    internal bool IsOrdinaryCloseInputSealed
    { get { lock (inputAdmissionGate) return ordinaryCloseInputSeal is not null; } }

    internal long AcceptedMutationRevision
    { get { lock (inputAdmissionGate) return acceptedMutationRevision; } }

    internal bool HasAcceptedInputInFlight
    { get { lock (inputAdmissionGate) return acceptedInputDepth != 0 || Volatile.Read(ref clearInProgress) != 0; } }

    private bool TryEnterComposerInput()
    {
        lock (inputAdmissionGate)
        {
            if (ordinaryCloseInputSeal is not null) return false;
            acceptedInputDepth = checked(acceptedInputDepth + 1);
            // Reserve actual mutation intent BEFORE base collection mutation or
            // any scalar callback. Count/Item[] can throw after base stores but
            // before the original CollectionChanged EditRevision notification.
            acceptedMutationRevision = unchecked(acceptedMutationRevision + 1);
            return true;
        }
    }

    private void ExitComposerInput()
    {
        lock (inputAdmissionGate) acceptedInputDepth = checked(acceptedInputDepth - 1);
    }

    // Picker/drop, typed-path and inspected-Files routes borrow the SAME input
    // admission before their first await. Their original finally releases it
    // only after stream/grant/read custody returns; close never cancels them.
    internal IDisposable? TryBeginAttachmentInput()
    {
        lock (inputAdmissionGate)
        {
            if (ordinaryCloseInputSeal is not null) return null;
            var actual = new AttachmentInputAdmission(this);
            acceptedInputDepth = checked(acceptedInputDepth + 1);
            return actual;
        }
    }

    private sealed class AttachmentInputAdmission(ComposeDraftViewModel owner) : IDisposable
    {
        private ComposeDraftViewModel? actual = owner;
        public void Dispose() => Interlocked.Exchange(ref actual, null)?.ExitComposerInput();
    }

    internal bool TrySealOrdinaryCloseInput(object actualOwner, long expectedEditRevision, long expectedMutationRevision)
    {
        ArgumentNullException.ThrowIfNull(actualOwner);
        lock (inputAdmissionGate)
        {
            if (ordinaryCloseInputSeal is not null)
                return ReferenceEquals(ordinaryCloseInputSeal, actualOwner) && EditRevision == expectedEditRevision &&
                    acceptedMutationRevision == expectedMutationRevision;
            if (acceptedInputDepth != 0 || Volatile.Read(ref clearInProgress) != 0 ||
                EditRevision != expectedEditRevision || acceptedMutationRevision != expectedMutationRevision) return false;
            ordinaryCloseInputSeal = actualOwner;
            return true;
        }
    }

    internal void ReleaseOrdinaryCloseInput(object actualOwner)
    {
        lock (inputAdmissionGate)
            if (ReferenceEquals(ordinaryCloseInputSeal, actualOwner)) ordinaryCloseInputSeal = null;
    }

    // Preserve the original public ObservableCollection contract and events,
    // while checking acceptance BEFORE any base mutation or notification.
    private sealed class ComposerAttachmentCollection(ComposeDraftViewModel owner)
        : ObservableCollection<ComposerAttachmentViewModel>
    {
        private void Mutate(Action original)
        {
            if (!owner.TryEnterComposerInput())
                throw new InvalidOperationException("The draft is closing; attachment input is no longer accepted.");
            try { original(); }
            finally { owner.ExitComposerInput(); }
        }
        protected override void InsertItem(int index, ComposerAttachmentViewModel item) => Mutate(() => base.InsertItem(index, item));
        protected override void SetItem(int index, ComposerAttachmentViewModel item) => Mutate(() =>
        {
            var displaced = Items[index];
            base.SetItem(index, item);
            if (!ReferenceEquals(displaced, item))
                ZeroDisplacedIfUnreferenced(displaced);
        });
        protected override void MoveItem(int oldIndex, int newIndex) => Mutate(() => base.MoveItem(oldIndex, newIndex));
        protected override void RemoveItem(int index) => Mutate(() =>
        {
            var displaced = Items[index];
            base.RemoveItem(index);
            ZeroDisplacedIfUnreferenced(displaced);
        });
        protected override void ClearItems() => Mutate(() =>
        {
            var displaced = Items.ToArray();
            base.ClearItems();
            foreach (var item in displaced)
                ZeroDisplacedIfUnreferenced(item);
        });

        private void ZeroDisplacedIfUnreferenced(ComposerAttachmentViewModel displaced)
        {
            var bytes = displaced.Content;
            if (bytes is null || bytes.Length == 0) return;
            for (var index = 0; index < Items.Count; index++)
            {
                if (ReferenceEquals(Items[index].Content, bytes))
                    return;
            }
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
