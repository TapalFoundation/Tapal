using System.Runtime.ExceptionServices;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

// Invoke ONLY as the genuine CaptureForQueuedTransferAsync awaited consumer.
// This adapter observes a snapshot; it cannot admit reads, issue source witnesses,
// activate a preference/provider/helper, repair files or permit restore/replay.
internal static class ProfileDocumentTransferProjection
{
    internal static async Task ConsumeBorrowedAsync(ProfileDocumentSnapshot borrowedSnapshot,
        ProfilePhysicalResourceLoan actualOutputResources,
        Action<IAsyncDisposable> retainActualSourceTemporary,
        Action<Exception> recordActualSourceBody,Action<Exception> recordActualSourceTemporaryRetirement,
        Func<ProfileTransferDocumentArchiveEntry,ProfileTransferDocumentProjection,CancellationToken,Task> retainedDocumentConsumer,
        Func<ProfileTransferQueuedArchiveEntry,ProfileTransferQueuedProjection,CancellationToken,Task> retainedComposerConsumer,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(borrowedSnapshot);ArgumentNullException.ThrowIfNull(actualOutputResources);
        ArgumentNullException.ThrowIfNull(retainActualSourceTemporary);ArgumentNullException.ThrowIfNull(retainedDocumentConsumer);
        ArgumentNullException.ThrowIfNull(retainedComposerConsumer);
        // Fixed private roster before callbacks. Borrowed payload memory remains
        // under the actual enclosing capture; it is never copied as a raw archive.
        var facts=borrowedSnapshot.Documents.Select(f=>f with{ExcludedFields=Array.AsReadOnly(f.ExcludedFields.ToArray())}).ToArray();
        var roster=CreateRoster(borrowedSnapshot.FormatVersion,borrowedSnapshot.LogicalPayloadBytes,facts);
        foreach(var member in roster)
        {
            token.ThrowIfCancellationRequested();var fact=member.Fact;
            if(member.Definition.Ordinal==11 && fact.Presence==ProfileDocumentPresence.Present)
            {
                ProfileTransferQueuedProjection? actualComposerOwner=null;Exception? first=null;
                try
                {
                    await ComposerRecoveryTransferProjection.ConsumeBorrowedAsync(fact,actualOutputResources,retainActualSourceTemporary,
                        recordActualSourceBody,recordActualSourceTemporaryRetirement,async(entry,owner,ct)=>
                        {
                            actualComposerOwner=owner;
                            await retainedComposerConsumer(entry,owner,ct).ConfigureAwait(false);
                        },token).ConfigureAwait(false);
                }
                catch(Exception error){first=error;}
                if(actualComposerOwner is not null)
                    try{await actualOutputResources.RetireAsync(actualComposerOwner).ConfigureAwait(false);}catch(Exception error){first??=error;}
                // A failed parser before callback still remains in output loan.
                if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();continue;
            }
            var owner=new ProfileTransferDocumentProjection(recordActualSourceBody,recordActualSourceTemporaryRetirement,
                actualOutputResources.RecordRetirementFailure);
            actualOutputResources.Retain(owner); // Before any text/parser/normalization factory.
            Exception? body=null;
            try
            {
                retainActualSourceTemporary(owner.CaptureTemporaryRetirement); // Actual live capture group, before parse.
                var entry=owner.RunCapture(()=>Project(member,roster,owner,token));
                await owner.ConsumeAsync(()=>retainedDocumentConsumer(entry,owner,token)).ConfigureAwait(false);
            }
            catch(Exception error){body=error;owner.RecordBodyFailure(error);}
            finally
            {
                try{await owner.CaptureTemporaryRetirement.DisposeAsync().ConfigureAwait(false);}catch(Exception error){body??=error;}
                // The awaited consumer must join its real borrowers before return.
                // Successful owners leave the finite output loan; failed owners,
                // actual tasks/buffers and cached B remain held in that real loan.
                try{await actualOutputResources.RetireAsync(owner).ConfigureAwait(false);}catch(Exception error){body??=error;}
            }
            if(body is not null)ExceptionDispatchInfo.Capture(body).Throw();
        }
    }
    internal static async Task ConsumeAssetBorrowedAsync(ProfileDocumentSnapshot borrowedSnapshot,
        ProfilePhysicalResourceLoan actualOutputResources,
        Action<IAsyncDisposable> retainActualSourceTemporary,
        Action<Exception> recordActualSourceBody,Action<Exception> recordActualSourceTemporaryRetirement,
        ProfileDocumentCapture.AssetIngressContext actualIngress,
        Func<ProfileTransferDocumentArchiveEntry,ProfileTransferDocumentProjection,CancellationToken,Task> retainedDocumentConsumer,
        Func<ProfileTransferQueuedArchiveEntry,ProfileTransferQueuedProjection,CancellationToken,Task> retainedComposerConsumer,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(borrowedSnapshot);ArgumentNullException.ThrowIfNull(actualOutputResources);
        ArgumentNullException.ThrowIfNull(retainActualSourceTemporary);ArgumentNullException.ThrowIfNull(retainedDocumentConsumer);
        ArgumentNullException.ThrowIfNull(retainedComposerConsumer);
        // Fixed private roster before callbacks. Borrowed payload memory remains
        // under the actual enclosing capture; it is never copied as a raw archive.
        var facts=borrowedSnapshot.Documents.Select(f=>f with{ExcludedFields=Array.AsReadOnly(f.ExcludedFields.ToArray())}).ToArray();
        var roster=CreateRoster(borrowedSnapshot.FormatVersion,borrowedSnapshot.LogicalPayloadBytes,facts);
        var factOrdinal=0;
        foreach(var member in roster)
        {
            token.ThrowIfCancellationRequested();var fact=member.Fact;var ordinal=factOrdinal++;
            if(member.Definition.Ordinal==11 && fact.Presence==ProfileDocumentPresence.Present)
            {
                ProfileTransferQueuedProjection? actualComposerOwner=null;Exception? first=null;
                try
                {
                    await ComposerRecoveryTransferProjection.ConsumeBorrowedAsync(fact,actualOutputResources,retainActualSourceTemporary,
                        recordActualSourceBody,recordActualSourceTemporaryRetirement,async(entry,owner,ct)=>
                        {
                            actualComposerOwner=owner;
                            await retainedComposerConsumer(entry,owner,ct).ConfigureAwait(false);
                        },token).ConfigureAwait(false);
                }
                catch(Exception error){first=error;}
                if(actualComposerOwner is not null)
                    try{await actualOutputResources.RetireAsync(actualComposerOwner).ConfigureAwait(false);}catch(Exception error){first??=error;}
                // A failed parser before callback still remains in output loan.
                if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();continue;
            }
            var owner=new ProfileTransferDocumentProjection(recordActualSourceBody,recordActualSourceTemporaryRetirement,
                actualOutputResources.RecordRetirementFailure);
            actualOutputResources.Retain(owner); // Before any text/parser/normalization factory.
            Exception? body=null;ProfileDocumentCapture.AssetIngressContext.FactIngress? ingress=null;
            try
            {
                ProfileTransferDocumentArchiveEntry entry;
                if(member.Definition.Ordinal==21 && fact.Presence==ProfileDocumentPresence.Present)
                {
                    ingress=actualIngress.ReserveFact(ordinal,owner);
                    retainActualSourceTemporary(ingress); // Combined exact ingress and original capture barrier, before parse.
                    var utf8=owner.RunCapture(()=>PrepareAssetUtf8(member,owner));
                    await ingress.CopyAsync(member.Slot,fact.RelativeName,utf8,token).ConfigureAwait(false);
                    entry=owner.RunCapture(()=>ProjectAssetUtf8(member,owner,utf8,token));
                }
                else
                {
                    retainActualSourceTemporary(owner.CaptureTemporaryRetirement);
                    entry=owner.RunCapture(()=>Project(member,roster,owner,token));
                }
                await owner.ConsumeAsync(()=>retainedDocumentConsumer(entry,owner,token)).ConfigureAwait(false);
            }
            catch(Exception error){body=error;owner.RecordBodyFailure(error);}
            finally
            {
                try{if(ingress is not null)await ingress.DisposeAsync().ConfigureAwait(false);else await owner.CaptureTemporaryRetirement.DisposeAsync().ConfigureAwait(false);}catch(Exception error){body??=error;}
                // The awaited consumer must join its real borrowers before return.
                // Successful owners leave the finite output loan; failed owners,
                // actual tasks/buffers and cached B remain held in that real loan.
                try{await actualOutputResources.RetireAsync(owner).ConfigureAwait(false);}catch(Exception error){body??=error;}
            }
            if(body is not null)ExceptionDispatchInfo.Capture(body).Throw();
        }
    }
    private static ReadOnlyMemory<byte> PrepareAssetUtf8(Member member,ProfileTransferDocumentProjection owner)
    {
        var fact=member.Fact;
        if(fact.SourceForm is null||fact.PayloadEncoding is null||fact.SourceFileLength is null||fact.SourceFileLength is <=0 or >ProfileTransferDocumentArchiveCodec.MaximumSourceBytes)throw Invalid();
        if(fact.PayloadEncoding==ProfileDocumentPayloadEncoding.Utf8)return fact.LogicalPayload;
        var little=fact.PayloadEncoding==ProfileDocumentPayloadEncoding.Utf16LittleEndian;var payload=fact.LogicalPayload;
        if(!little&&fact.PayloadEncoding!=ProfileDocumentPayloadEncoding.Utf16BigEndian||payload.Length<2||
            payload.Span[0]!=(little?0xff:0xfe)||payload.Span[1]!=(little?0xfe:0xff))throw Invalid();
        payload=payload[2..];var decoder=new UnicodeEncoding(!little,false,true);var encoder=new UTF8Encoding(false,true);
        char[]? characters=null;Exception? first=null;byte[]? known=null;
        try
        {
            characters=owner.AllocateCharacters(decoder.GetCharCount(payload.Span));decoder.GetChars(payload.Span,characters);
            var count=encoder.GetByteCount(characters.AsSpan());if(count>ProfileTransferDocumentArchiveCodec.MaximumSourceBytes)throw Invalid();
            known=owner.AllocateTemporaryBytes(count);encoder.GetBytes(characters.AsSpan(),known);
        }
        catch(Exception error){first=error;owner.RecordBodyFailure(error);}
        finally{if(characters is not null)try{owner.RetireTemporary(characters);}catch(Exception error){first??=error;}}
        // The single original transcode destination is borrowed by both cursor
        // and original parser; the combined temporary retires it only afterward.
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();return known!;
    }
    private static ProfileTransferDocumentArchiveEntry ProjectAssetUtf8(Member member,ProfileTransferDocumentProjection owner,
        ReadOnlyMemory<byte> borrowed,CancellationToken token)
    {
        var fact=member.Fact;
        var known=member.Definition.Ordinal==21
            ? ProfileTransferDocumentArchiveCodec.ProjectCapturedLegacyModelMetadataUtf8(owner,member.Slot,fact.RelativeName,fact.SourceSchemaVersion,
                (ProfileTransferDocumentSourceForm)fact.SourceForm!.Value,(ProfileTransferDocumentEncoding)fact.PayloadEncoding!.Value,
                fact.SourceFileLength,borrowed.Span,token)
            : ProfileTransferDocumentArchiveCodec.ProjectCapturedUtf8(owner,member.Slot,fact.RelativeName,fact.SourceSchemaVersion,
                (ProfileTransferDocumentSourceForm)fact.SourceForm!.Value,(ProfileTransferDocumentEncoding)fact.PayloadEncoding!.Value,
                fact.SourceFileLength,borrowed.Span,token);
        owner.RememberActualProducedData(known);return known;
    }
    internal sealed record CaptureSourceFact(ProfileTransferDocumentSourceSlot Slot, uint Ordinal,
        string ActualSourceName, ProfileTransferDocumentPresence Presence, int? Schema,
        ProfileTransferDocumentSourceForm? Form, ProfileTransferDocumentEncoding? Encoding,
        long? PhysicalLength, ProfileTransferCaptureRepairHeld? RepairHeld);
    internal static async Task ObserveCapturedSourceFactsAsync(ProfileDocumentSnapshot snapshot,
        Func<CaptureSourceFact, CancellationToken, Task> actualConsumer, CancellationToken token)
    {
        // Its caller preholds the fixed roster/string/reference allowance. These
        // borrowed fact objects never leave this callback or become archive keys.
        var roster = CreateRoster(snapshot.FormatVersion, snapshot.LogicalPayloadBytes, snapshot.Documents.ToArray());
        for (var index = 0; index < roster.Length; index++)
        {
            var member = roster[index]; var fact = member.Fact; ProfileTransferCaptureRepairHeld? held = null;
            if (member.Slot.Role == ProfileTransferDocumentRole.ResetJournal && fact.Presence == ProfileDocumentPresence.Present)
            {
                Member? actual = null;
                foreach (var candidate in roster)
                {
                    if (candidate.Definition.Ordinal != member.Definition.Ordinal ||
                        candidate.Slot.Role != ProfileTransferDocumentRole.ResetHeld ||
                        candidate.Fact.Presence != ProfileDocumentPresence.Present ||
                        !candidate.Fact.RelativeName.StartsWith("config/", StringComparison.Ordinal)) continue;
                    var leaf = candidate.Fact.RelativeName.AsSpan(7); var source = fact.LogicalPayload.Span;
                    if (source.Length != leaf.Length) continue;
                    var matches = true;
                    for (var c = 0; c < leaf.Length; c++) if (leaf[c] > 127 || source[c] != leaf[c]) { matches = false; break; }
                    if (!matches) continue;
                    if (actual is not null) throw Invalid(); actual = candidate;
                }
                var selected = actual ?? throw Invalid();
                held = new(checked((byte)selected.Slot.DefinitionOrdinal), selected.Slot.Role,
                    selected.Slot.SourceOccurrence, ProfileTransferDocumentPresence.Present);
            }
            await actualConsumer(new(member.Slot, checked((uint)index), fact.RelativeName,
                (ProfileTransferDocumentPresence)fact.Presence, fact.SourceSchemaVersion,
                fact.SourceForm is { } form ? (ProfileTransferDocumentSourceForm)form : null,
                fact.PayloadEncoding is { } encoding ? (ProfileTransferDocumentEncoding)encoding : null,
                fact.SourceFileLength, held), token).ConfigureAwait(false);
        }
    }
    private sealed record Member(ProfileDocumentFact Fact,ProfileTransferDocumentArchiveCodec.Definition Definition,ProfileTransferDocumentSourceSlot Slot);
    private static Member[] CreateRoster(int version,long bytes,ProfileDocumentFact[] facts)
    {
        if(version!=1 || facts.Length is <38 or >ProfileTransferDocumentArchiveCodec.MaximumFacts || bytes<0 ||
            bytes>ProfileTransferDocumentArchiveCodec.MaximumWholeSourceBytes)throw Invalid();
        var names=new HashSet<string>(StringComparer.Ordinal);var members=new List<Member>(facts.Length);long observedBytes=0;
        foreach(var fact in facts)
        {
            if(!Enum.IsDefined(fact.Role)||!Enum.IsDefined(fact.Presence)||!names.Add(fact.RelativeName) ||
                fact.LogicalPayload.Length>ProfileTransferDocumentArchiveCodec.MaximumSourceBytes)throw Invalid();
            ProfileTransferDocumentArchiveCodec.Definition? definition=null;
            foreach(var candidate in ProfileTransferDocumentArchiveCodec.FixedDocumentDefinitions)
            {
                try{ProfileTransferDocumentArchiveCodec.ValidateCapturedName(candidate,fact.RelativeName,(ProfileTransferDocumentRole)fact.Role);}
                catch(InvalidDataException){continue;}
                if(definition is not null)throw Invalid();definition=candidate;
            }
            if(definition is null)throw Invalid();
            var expectedTransfer=definition.AuthorizationOnly?ProfileDocumentTransfer.ExcludedAuthorization:
                definition.Ordinal==1?ProfileDocumentTransfer.CredentialProjection:ProfileDocumentTransfer.CompleteLogicalPayload;
            if(fact.Transfer!=expectedTransfer || fact.PayloadEncoding is {} encoding&&!Enum.IsDefined(encoding) ||
                fact.SourceForm is {} form&&!Enum.IsDefined(form))throw Invalid();
            var expectedExclusions=definition.AuthorizationOnly?new[]{"helperAuthorization"}:
                definition.Ordinal==1&&fact.Presence==ProfileDocumentPresence.Present?new[]{"secretName","microsoftPrincipal","googlePrincipal","principalSnapshot","credentialWitness.secretName"}:Array.Empty<string>();
            if(!fact.ExcludedFields.SequenceEqual(expectedExclusions,StringComparer.Ordinal) ||
                fact.ExclusionAction!=(expectedExclusions.Length==0?ProfileDocumentExclusionAction.None:ProfileDocumentExclusionAction.ReconsentRequired))throw Invalid();
            if(fact.Presence==ProfileDocumentPresence.Absent &&(!fact.LogicalPayload.IsEmpty || fact.SourceSchemaVersion is not null||fact.SourceForm is not null||
                fact.PayloadEncoding is not null||fact.SourceFileLength is not null||fact.LogicalPayloadSha256 is not null))throw Invalid();
            if(definition.AuthorizationOnly &&(!fact.LogicalPayload.IsEmpty||fact.PayloadEncoding is not null||fact.SourceFileLength is not null||fact.LogicalPayloadSha256 is not null))throw Invalid();
            observedBytes=checked(observedBytes+fact.LogicalPayload.Length);
            members.Add(new(fact,definition,new(definition.Ordinal,(ProfileTransferDocumentRole)fact.Role,0)));
        }
        if(observedBytes!=bytes)throw Invalid();
        foreach(var definition in ProfileTransferDocumentArchiveCodec.FixedDocumentDefinitions)
            if(members.Count(m=>m.Definition.Ordinal==definition.Ordinal&&m.Fact.Role==ProfileDocumentRole.Current)!=1)throw Invalid();
        var ordered=members.OrderBy(m=>m.Definition.Ordinal).ThenBy(m=>m.Fact.Role).ThenBy(m=>m.Fact.RelativeName,StringComparer.Ordinal).ToArray();
        for(var i=0;i<ordered.Length;i++)
        {
            var member=ordered[i];var occurrence=ordered.Take(i).Count(m=>m.Definition.Ordinal==member.Definition.Ordinal&&m.Fact.Role==member.Fact.Role);
            ordered[i]=member with{Slot=member.Slot with{SourceOccurrence=occurrence}};
        }
        return ordered;
    }
    private static ProfileTransferDocumentArchiveEntry Project(Member member,Member[] roster,ProfileTransferDocumentProjection owner,CancellationToken token)
    {
        var fact=member.Fact;var definition=member.Definition;
        if(fact.Presence==ProfileDocumentPresence.Absent)
            return Validate(new(member.Slot,definition.Name,ProfileTransferDocumentPresence.Absent,null,null,null,null,
                ProfileTransferDocumentValue.Null(),Array.AsReadOnly(definition.AuthorizationOnly?new[]{"HelperAuthorization"}:Array.Empty<string>())));
        if(definition.AuthorizationOnly)
            return Validate(new(member.Slot,definition.Name,ProfileTransferDocumentPresence.Present,fact.SourceSchemaVersion,
                fact.SourceForm is null?null:(ProfileTransferDocumentSourceForm)fact.SourceForm.Value,null,null,ProfileTransferDocumentValue.Null(),Array.AsReadOnly(new[]{"HelperAuthorization"})));
        if(fact.SourceForm is null||fact.PayloadEncoding is null||fact.SourceFileLength is null||fact.SourceFileLength is <=0 or >ProfileTransferDocumentArchiveCodec.MaximumSourceBytes)throw Invalid();
        if(member.Slot.Role==ProfileTransferDocumentRole.ResetJournal)
        {
            if(fact.SourceForm!=ProfileDocumentSourceForm.RepairJournal||fact.PayloadEncoding!=ProfileDocumentPayloadEncoding.Utf8||fact.SourceSchemaVersion is not null)throw Invalid();
            var heldLeaf=DecodeStrictText(owner,fact.LogicalPayload,new UTF8Encoding(false,true));
            var held=roster.SingleOrDefault(m=>m.Definition.Ordinal==definition.Ordinal&&m.Slot.Role==ProfileTransferDocumentRole.ResetHeld&&
                m.Fact.RelativeName=="config/"+heldLeaf&&m.Fact.Presence==ProfileDocumentPresence.Present)??throw Invalid();
            return Validate(new(member.Slot,definition.Name,ProfileTransferDocumentPresence.Present,null,ProfileTransferDocumentSourceForm.RepairJournal,
                ProfileTransferDocumentEncoding.Utf8,fact.SourceFileLength,ProfileTransferDocumentValue.Null(),Array.AsReadOnly(new[]{"SourceRepairStoragePath"}),held.Slot));
        }
        byte[]? utf8=null;char[]? characters=null;Exception? first=null;ProfileTransferDocumentArchiveEntry? known=null;
        try
        {
            var payload=fact.LogicalPayload;
            if(fact.PayloadEncoding!=ProfileDocumentPayloadEncoding.Utf8)
            {
                var little=fact.PayloadEncoding==ProfileDocumentPayloadEncoding.Utf16LittleEndian;
                if(!little&&fact.PayloadEncoding!=ProfileDocumentPayloadEncoding.Utf16BigEndian || payload.Length<2 ||
                    payload.Span[0]!=(little?0xff:0xfe)||payload.Span[1]!=(little?0xfe:0xff))throw Invalid();
                payload=payload[2..];var decoder=new UnicodeEncoding(!little,false,true);var encoder=new UTF8Encoding(false,true);
                characters=owner.AllocateCharacters(decoder.GetCharCount(payload.Span));decoder.GetChars(payload.Span,characters);
                var count=encoder.GetByteCount(characters.AsSpan());if(count>ProfileTransferDocumentArchiveCodec.MaximumSourceBytes)throw Invalid();
                utf8=owner.AllocateTemporaryBytes(count);encoder.GetBytes(characters.AsSpan(),utf8);payload=utf8;
                // Transcode characters no longer feed a parser/native borrower.
                owner.RetireTemporary(characters);characters=null;
            }
            known=definition.Ordinal==21
                ? ProfileTransferDocumentArchiveCodec.ProjectCapturedLegacyModelMetadataUtf8(owner,member.Slot,fact.RelativeName,fact.SourceSchemaVersion,
                    (ProfileTransferDocumentSourceForm)fact.SourceForm.Value,(ProfileTransferDocumentEncoding)fact.PayloadEncoding.Value,
                    fact.SourceFileLength,payload.Span,token)
                : ProfileTransferDocumentArchiveCodec.ProjectCapturedUtf8(owner,member.Slot,fact.RelativeName,fact.SourceSchemaVersion,
                    (ProfileTransferDocumentSourceForm)fact.SourceForm.Value,(ProfileTransferDocumentEncoding)fact.PayloadEncoding.Value,
                    fact.SourceFileLength,payload.Span,token);
            owner.RememberActualProducedData(known); // Exact produced entry precedes cached temporary B.
        }
        catch(Exception error){first=error;owner.RecordBodyFailure(error);}
        finally
        {
            if(utf8 is not null)try{owner.RetireTemporary(utf8);}catch(Exception error){first??=error;}
            if(characters is not null)try{owner.RetireTemporary(characters);}catch(Exception error){first??=error;}
        }
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();return known!;
    }
    private static string DecodeStrictText(ProfileTransferDocumentProjection owner,ReadOnlyMemory<byte> bytes,Encoding decoder)
    {
        var scratch=owner.AllocateCharacters(decoder.GetCharCount(bytes.Span));Exception? first=null;string? known=null;
        try{var count=decoder.GetChars(bytes.Span,scratch);known=new string(scratch,0,count);}
        catch(Exception error){first=error;owner.RecordBodyFailure(error);}
        finally{try{owner.RetireTemporary(scratch);}catch(Exception error){first??=error;}}
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();return known!;
    }
    private static ProfileTransferDocumentArchiveEntry Validate(ProfileTransferDocumentArchiveEntry entry)
    {ProfileTransferDocumentArchiveCodec.ValidateEntry(entry);return entry;}
    private static InvalidDataException Invalid()=>new("The actual captured document roster is unsupported or incoherent.");
}
