using System.Runtime.ExceptionServices;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

// Pure consumer only: invoke under ProfileDocumentCapture.CaptureForQueuedTransferAsync's exact
// awaited callback, which keeps the borrowed plaintext alive. A Fact/snapshot is
// data, not read authority. The eventual assembler must bind the genuine source
// temporary barrier and retain the output loan before this entry; neither is
// issued by this adapter. No Load, ReadState, Save, CAS or encrypted-envelope copy.
internal static class ComposerRecoveryTransferProjection
{
    internal static async Task ConsumeBorrowedAsync(ProfileDocumentFact fact,
        ProfilePhysicalResourceLoan actualOutputResources,
        Action<IAsyncDisposable> retainActualSourceTemporary,
        Action<Exception> recordActualSourceBody,Action<Exception> recordActualSourceTemporaryRetirement,
        Func<ProfileTransferQueuedArchiveEntry,ProfileTransferQueuedProjection,CancellationToken,Task> retainedConsumer,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(retainActualSourceTemporary);
        if (!ProfileTransferQueuedPayloadPolicy.IsComposerSource(fact.RelativeName,fact.Role.ToString()) ||
            fact.Transfer != ProfileDocumentTransfer.CompleteLogicalPayload || fact.ExcludedFields.Count != 0 ||
            fact.ExclusionAction != ProfileDocumentExclusionAction.None) throw Invalid();
        if (fact.Presence == ProfileDocumentPresence.Absent)
        {
            if (!fact.LogicalPayload.IsEmpty || fact.SourceSchemaVersion is not null || fact.PayloadEncoding is not null) throw Invalid();
            // The global manifest retains the already-captured absence. There
            // is no fabricated empty editor or automatically created recovery.
            return;
        }
        if (fact.Presence != ProfileDocumentPresence.Present || (fact.SourceSchemaVersion is not { } sourceSchema || !ComposerPreservedInputContract.IsSupportedDocumentSchemaVersion(sourceSchema)) ||
            fact.SourceForm is not (ProfileDocumentSourceForm.Plaintext or ProfileDocumentSourceForm.AuthenticatedEnvelope) ||
            fact.PayloadEncoding is null || fact.LogicalPayload.Length >
            (fact.PayloadEncoding == ProfileDocumentPayloadEncoding.Utf8
                ? ProfileTransferQueuedPayloadPolicy.MaximumComposerUtf8Bytes + 3 // Optional BOM; normalized parser input stays160MiB.
                : ProfileTransferQueuedPayloadPolicy.MaximumComposerUtf16Bytes)) throw Invalid();
        var owner = ProfileTransferQueuedProjection.ForComposer(recordActualSourceBody,
            recordActualSourceTemporaryRetirement,actualOutputResources.RecordRetirementFailure);
        actualOutputResources.Retain(owner); // Before parser, transcode or attachment destinations.
        // Issued by the live capture callback: the same cached B-only barrier
        // gates every actual document source adapter before parser production.
        retainActualSourceTemporary(owner.CaptureTemporaryRetirement);
        Exception? first = null;
        try
        {
            var entry = owner.RunCapture(() =>
            {
                var input = fact.LogicalPayload;
                byte[]? utf8 = null; char[]? characters = null; Exception? body = null;
                ProfileTransferQueuedArchiveEntry? known = null;
                try
                {
                    if (fact.PayloadEncoding == ProfileDocumentPayloadEncoding.Utf8)
                    {
                        if (input.Span.StartsWith("\uFEFF"u8)) input = input[3..];
                        known = ProfileTransferQueuedPayloadPolicy.ParseComposer(owner,input,fact.RelativeName,fact.Role.ToString(),fact.SourceSchemaVersion.Value,token);
                    }
                    else
                    {
                        var little = fact.PayloadEncoding == ProfileDocumentPayloadEncoding.Utf16LittleEndian;
                        if (!little && fact.PayloadEncoding != ProfileDocumentPayloadEncoding.Utf16BigEndian) throw Invalid();
                        var prefix = little ? (input.Length >= 2 && input.Span[0] == 0xff && input.Span[1] == 0xfe) :
                            (input.Length >= 2 && input.Span[0] == 0xfe && input.Span[1] == 0xff);
                        if (!prefix) throw Invalid(); input = input[2..];
                        var encoding = new UnicodeEncoding(!little,false,true); var target = new UTF8Encoding(false,true);
                        var count = encoding.GetCharCount(input.Span); characters = owner.AllocateCharacters(count);
                        encoding.GetChars(input.Span,characters);
                        var byteCount = target.GetByteCount(characters.AsSpan());
                        if (byteCount > ProfileTransferQueuedPayloadPolicy.MaximumComposerUtf8Bytes) throw Invalid();
                        utf8 = owner.AllocateTemporaryBytes(byteCount); target.GetBytes(characters.AsSpan(),utf8);
                        known = ProfileTransferQueuedPayloadPolicy.ParseComposer(owner,utf8,fact.RelativeName,fact.Role.ToString(),fact.SourceSchemaVersion.Value,token);
                    }
                }
                catch (Exception error) { body = error; owner.RecordBodyFailure(error); }
                finally
                {
                    if (utf8 is not null) try { owner.RetireTemporary(utf8); } catch (Exception error) { body ??= error; }
                    if (characters is not null) try { owner.RetireTemporary(characters); } catch (Exception error) { body ??= error; }
                }
                if (body is not null) ExceptionDispatchInfo.Capture(body).Throw(); return known!;
            });
            await owner.ConsumeAsync(() => retainedConsumer(entry,owner,token)).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; owner.RecordBodyFailure(error); }
        finally
        {
            // B-only actual cached temporary join. The full output owner remains
            // in the assembler's loan through its real downstream consumer drain.
            try { await owner.CaptureTemporaryRetirement.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private static InvalidDataException Invalid() => new("The retained composer archive representation is unsupported.");
}
