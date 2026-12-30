using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

/// <summary>Memory custody only. The actual capture caller retains this owner in
/// its real loan before calling Run. It cannot issue a read, stage or export.</summary>
public sealed class ProfileTransferQueuedProjection : IAsyncDisposable
{
    private const int DefaultMaximumSlots = 4096;
    private readonly int maximumSlots, maximumCredits;
    public const int MaximumBytes = 256 * 1024 * 1024;
    // The existing TPSA/TPST single-record wire ceiling, including its finite
    // names/reference metadata. Input plus closed-JSON UTF8 copy and UTF16
    // scratch can coexist before the decoder returns its complete row model.
    public const int MaximumSqlRecordWireBytes = ProfileLogicalSqlLimits.MaximumScalarBytes / 2 * 3 +
        ProfileLogicalSqlLimits.MaximumColumns * (4 + 128 + 4 + 4 + 4 + 8 + 4 + 4096) + 256;
    public const int MaximumSqlRecordReadBytes = checked(4 * MaximumSqlRecordWireBytes);
    private readonly object gate = new();
    private readonly Action<Exception> bodyObserver, captureRetirementObserver, retirementObserver;
    private readonly TemporaryBarrier temporaryBarrier;
    private Task? temporaryClose;
    private Exception? captureRetirementFailure;
    private readonly List<Buffer> buffers = new();
    private readonly List<Invocation> invocations = new(4096);
    private static readonly AsyncLocal<Invocation?> current = new();
    private Task? close;
    private int allocated;
    private Exception? bodyFailure, retirementFailure;
    private object? actualProduced;
    private sealed class Invocation(ProfileTransferQueuedProjection owner, Invocation? parent, bool capture)
    {
        internal readonly ProfileTransferQueuedProjection Owner = owner;
        internal readonly Invocation? Parent = parent;
        internal readonly TaskCompletionSource Settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Active;
        internal readonly bool Capture = capture;
        internal Task? ActualConsumer;
    }
    private sealed class Buffer
    {
        internal byte[]? Bytes;
        internal char[]? Characters;
        internal Task? Close;
        internal int Credit;
        internal Exception? RetirementFailure;
        internal bool CaptureTemporary, Temporary;
    }
    private sealed class TemporaryBarrier(ProfileTransferQueuedProjection owner) : IAsyncDisposable
    { public ValueTask DisposeAsync() => owner.CloseTemporaryAsync(); }
    public ProfileTransferQueuedProjection(Action<Exception> recordBodyFailure,
        Action<Exception> recordCaptureRetirementFailure, Action<Exception> recordOutputRetirementFailure)
        : this(recordBodyFailure,recordCaptureRetirementFailure,recordOutputRetirementFailure,DefaultMaximumSlots) { }
    private ProfileTransferQueuedProjection(Action<Exception> recordBodyFailure,
        Action<Exception> recordCaptureRetirementFailure,Action<Exception> recordOutputRetirementFailure,int maximumSlots,int maximumCredits = MaximumBytes)
    {
        bodyObserver = recordBodyFailure; captureRetirementObserver = recordCaptureRetirementFailure;
        retirementObserver = recordOutputRetirementFailure; temporaryBarrier = new(this); this.maximumSlots = maximumSlots; this.maximumCredits = maximumCredits;
    }
    // Pure memory budgets. These factories issue no source, output or export authority.
    // SQL: 512 * (256 attachment destinations + one canonical output per row).
    public static ProfileTransferQueuedProjection ForSqlPage(Action<Exception> body,Action<Exception> captureRetirement,Action<Exception> outputRetirement) =>
        new(body,captureRetirement,outputRetirement,checked(ProfileLogicalSqlLimits.MaximumRowsPerPage * (DraftRequestCapture.MaximumAttachments + 1)));
    // One decoded SQL record at a time; the real staged owner additionally
    // admits modeled DTO/text/reference capacity before invoking this factory.
    public static ProfileTransferQueuedProjection ForSqlRecordRead(Action<Exception> body,
        Action<Exception> captureRetirement, Action<Exception> outputRetirement) =>
        new(body,captureRetirement,outputRetirement,4096,MaximumSqlRecordReadBytes);
    // Composer: editor plus one valid prepared form and four overlapping temporary arrays.
    public static ProfileTransferQueuedProjection ForComposer(Action<Exception> body,Action<Exception> captureRetirement,Action<Exception> outputRetirement) =>
        new(body,captureRetirement,outputRetirement,checked(2 * DraftRequestCapture.MaximumAttachments + 4),
            768 * 1024 * 1024); // 256MiB transcode chars +160MiB UTF8 +max(352MiB root,256MiB nested); per-document arrays only.
    public IAsyncDisposable CaptureTemporaryRetirement => temporaryBarrier;
    public T Run<T>(Func<T> producer) => RunCore(producer,false);
    public T RunCapture<T>(Func<T> producer) => RunCore(producer,true);
    private T RunCore<T>(Func<T> producer,bool capture)
    {
        ArgumentNullException.ThrowIfNull(producer);
        capture |= current.Value is { Capture: true } parent && ReferenceEquals(parent.Owner,this);
        var frame = new Invocation(this, current.Value,capture); // Actual promise before admission/effects.
        lock (gate)
        {
            if (close is not null || capture && temporaryClose is not null || bodyFailure is not null || retirementFailure is not null) throw Held();
            if (invocations.Count >= 4096) throw Capacity();
            invocations.Add(frame); frame.Active = true;
        }
        Exception? first = null; T? value = default;
        try { current.Value = frame; value = producer(); actualProduced = value; }
        catch (Exception error) { first = error; RecordBodyFailure(error); }
        finally
        {
            try { current.Value = frame.Parent; }
            catch (Exception error) { first ??= error; RecordRetirementFailure(error,frame.Capture); }
            lock (gate) frame.Active = false;
            frame.Settlement.TrySetResult();
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return value!;
    }
    public async Task ConsumeAsync(Func<Task> actualConsumer)
    {
        ArgumentNullException.ThrowIfNull(actualConsumer);
        var frame = new Invocation(this,current.Value,false);
        lock (gate)
        {
            if (close is not null || bodyFailure is not null || retirementFailure is not null) throw Held();
            if (invocations.Count >= 4096) throw Capacity();
            invocations.Add(frame); frame.Active = true;
        }
        Exception? first = null;
        try
        {
            current.Value = frame;
            frame.ActualConsumer = actualConsumer() ?? throw Held(); // Actual task kept before await.
            await frame.ActualConsumer.ConfigureAwait(false);
        }
        catch (Exception error) { first = error; RecordBodyFailure(error); }
        finally
        {
            try { current.Value = frame.Parent; }
            catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            lock (gate) frame.Active = false;
            frame.Settlement.TrySetResult();
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    public void RecordBodyFailure(Exception error)
    {
        lock (gate)
        {
            // Only exact privately retained failure references suppress body observation.
            // A cached zero/retirement B must never be relabelled malformed source A.
            if (ReferenceEquals(error,retirementFailure) || buffers.Any(buffer => ReferenceEquals(error,buffer.RetirementFailure))) return;
            bodyFailure ??= error;
        }
        try { bodyObserver(error); } catch { /* raw A already retained */ }
    }
    private void RecordRetirementFailure(Exception error,bool capture = false)
    {
        lock (gate) { retirementFailure ??= error; if (capture) captureRetirementFailure ??= error; }
        try { if (capture) captureRetirementObserver(error); else retirementObserver(error); } catch { /* actual B already retained */ }
    }
    private void RequireProducer()
    {
        var value = current.Value;
        lock (gate)
            if (close is not null || value is null || !ReferenceEquals(value.Owner, this) || !value.Active ||
                !invocations.Contains(value) || retirementFailure is not null) throw Held();
    }
    private Buffer Reserve(int credit,bool temporary = false)
    {
        RequireProducer();
        var buffer = new Buffer { Credit = credit, Temporary = temporary, CaptureTemporary = temporary && current.Value!.Capture };
        lock (gate)
        {
            if (close is not null) throw Held();
            if (credit < 0 || credit > maximumCredits - allocated || buffers.Count >= maximumSlots) throw Capacity();
            buffers.Add(buffer); allocated += credit;
        }
        return buffer;
    }
    public byte[] AllocateBytes(int length)
    {
        var buffer = Reserve(length);
        try { buffer.Bytes = new byte[length]; return buffer.Bytes; }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }
    public char[] AllocateCharacters(int length)
    {
        var buffer = Reserve(checked(length * 2),temporary:true);
        try { buffer.Characters = new char[length]; return buffer.Characters; }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }
    public byte[] AllocateTemporaryBytes(int length)
    {
        var buffer = Reserve(length,temporary:true);
        try { buffer.Bytes = new byte[length]; return buffer.Bytes; }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }
    public byte[] CopyBytes(ReadOnlySpan<byte> source)
    { var target = AllocateBytes(source.Length); source.CopyTo(target); return target; }
    public void RetireTemporary(Array actualBuffer)
    {
        Buffer? buffer;
        lock (gate) buffer = buffers.FirstOrDefault(b => ReferenceEquals(b.Bytes, actualBuffer) || ReferenceEquals(b.Characters, actualBuffer));
        if (buffer is null || !buffer.Temporary) throw Held();
        Retire(buffer).GetAwaiter().GetResult(); // Same cached real zero, never a second attempt.
    }
    private Task Retire(Buffer buffer)
    {
        TaskCompletionSource completion;
        lock (gate)
        {
            if (buffer.Close is not null) return buffer.Close;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously); buffer.Close = completion.Task;
        }
        try
        {
            if (buffer.Bytes is not null) CryptographicOperations.ZeroMemory(buffer.Bytes);
            if (buffer.Characters is not null) CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(buffer.Characters.AsSpan()));
            lock (gate)
            {
                buffer.Bytes = null; buffer.Characters = null;
                buffers.Remove(buffer); allocated -= buffer.Credit;
            }
            completion.TrySetResult();
        }
        catch (Exception error)
        {
            lock (gate) buffer.RetirementFailure ??= error;
            RecordRetirementFailure(error,buffer.CaptureTemporary); completion.TrySetException(error);
        }
        return completion.Task;
    }
    private void RequireNotProducer()
    {
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame.Owner, this) && frame.Active) throw Held();
    }
    private ValueTask CloseTemporaryAsync()
    {
        RequireNotProducer();
        TaskCompletionSource completion; Invocation[] joined;
        lock (gate)
        {
            if (temporaryClose is not null) return new(temporaryClose);
            joined = invocations.Where(x => x.Capture).ToArray();
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously); temporaryClose = completion.Task;
        }
        _ = CloseTemporaryCoreAsync(joined,completion); return new(completion.Task);
    }
    private async Task CloseTemporaryCoreAsync(Invocation[] joined,TaskCompletionSource completion)
    {
        Exception? first = null;
        try
        {
            foreach (var invocation in joined) await invocation.Settlement.Task.ConfigureAwait(false);
            Buffer[] retired; lock (gate) retired = buffers.Where(x => x.CaptureTemporary).ToArray();
            for (var index = retired.Length-1; index >= 0; index--)
                try { await Retire(retired[index]).ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            lock (gate) first = captureRetirementFailure ?? first;
            if (first is not null) throw first;
            completion.TrySetResult();
        }
        catch (Exception error) { RecordRetirementFailure(error,true); completion.TrySetException(error); }
    }
    public ValueTask DisposeAsync()
    {
        RequireNotProducer(); // Pure linked guard before even joining an existing close.
        TaskCompletionSource completion; Invocation[] joined; Buffer[] retired;
        lock (gate)
        {
            if (close is not null) return new(close);
            joined = invocations.ToArray(); retired = buffers.ToArray(); // Before cache publication.
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously); close = completion.Task;
        }
        _ = CloseAsync(joined, retired, completion); return new(completion.Task);
    }
    private async Task CloseAsync(Invocation[] joined, Buffer[] retired, TaskCompletionSource completion)
    {
        Exception? first = null;
        try
        {
            foreach (var invocation in joined) try { await invocation.Settlement.Task.ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            // Admission is sealed; in-flight producers may have adopted buffers
            // after the first snapshot, so drain the actual post-settlement roster.
            lock (gate) retired = buffers.ToArray();
            for (var index = retired.Length - 1; index >= 0; index--)
                try { await Retire(retired[index]).ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            lock (gate) first = retirementFailure ?? first;
            if (first is not null) throw first;
            actualProduced = null; completion.TrySetResult();
        }
        catch (Exception error) { RecordRetirementFailure(error); completion.TrySetException(error); }
    }
    private static ProfileTransferQueuedOwnershipException Held() => new();
    private static ProfileTransferQueuedCapacityException Capacity() => new();
}

// Diagnostic classes issued only by the real finite memory owner. They are never
// permission, source provenance or a physical-retirement confirmation.
public sealed class ProfileTransferQueuedOwnershipException : InvalidOperationException
{ internal ProfileTransferQueuedOwnershipException() : base("Queued archive memory custody is held or unavailable.") { } }
public sealed class ProfileTransferQueuedCapacityException : InvalidOperationException
{ internal ProfileTransferQueuedCapacityException() : base("Queued archive memory exceeds its finite capacity.") { } }

/// <summary>Separate closed builtin grammar. Ordinary provider/replay parsers
/// are deliberately not used, and none of this data admits an export.</summary>
public static class ProfileTransferQueuedPayloadPolicy
{
    public const int MaximumNodes = 100000;
    public const int MaximumDepth = 16;
    public const int MaximumWireBytes = 64 * 1024 * 1024;
    public const int MaximumComposerUtf8Bytes = 160 * 1024 * 1024;
    public const int MaximumComposerUtf16Bytes = 256 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly string[] MailFields = ["from","to","cc","bcc","subject","plaintextbody","htmlbody","attachments","clientoperationid"];
    private static readonly string[] MailRequired = ["from","to","cc","bcc","subject","plaintextbody","attachments"];
    internal static InvalidDataException Invalid() => new("The queued archive has unknown, ambiguous, malformed or unsupported data.");
    internal static ProfileTransferQueuedValue? Find(ProfileTransferQueuedValue node, string name) =>
        node.Fields.FirstOrDefault(f => f.Name == name)?.Value;
    private static bool Has(ProfileTransferQueuedValue node, string name) => Find(node, name) is not null;
    private static void Shape(ProfileTransferQueuedValue node, string[] allowed, string[] required)
    {
        if (node.Kind != ProfileTransferQueuedValueKind.Object || node.Fields.Count > allowed.Length) throw Invalid();
        string? previous = null;
        foreach (var field in node.Fields)
        {
            if (!allowed.Contains(field.Name, StringComparer.Ordinal) || (previous is not null && StringComparer.Ordinal.Compare(previous, field.Name) >= 0)) throw Invalid();
            previous = field.Name;
        }
        if (required.Any(name => !Has(node, name))) throw Invalid();
    }
    internal static string RequiredText(ProfileTransferQueuedValue node, string name, int cap = 4096)
    {
        var value = Find(node, name);
        if (value is null || value.Kind != ProfileTransferQueuedValueKind.Text || value.Text!.Length > cap) throw Invalid();
        return value.Text;
    }
    internal static long RequiredNumber(ProfileTransferQueuedValue node, string name)
    { var v = Find(node, name); if (v?.Kind != ProfileTransferQueuedValueKind.Integer) throw Invalid(); return v.Number; }
    internal static void TextOrNull(ProfileTransferQueuedValue value, int cap)
    { if (value.Kind == ProfileTransferQueuedValueKind.Null) return; if (value.Kind != ProfileTransferQueuedValueKind.Text || value.Text!.Length > cap) throw Invalid(); }
    private static void Boolean(ProfileTransferQueuedValue node, string name)
    { if (Find(node, name)?.Kind != ProfileTransferQueuedValueKind.Boolean) throw Invalid(); }
    private static void Strings(ProfileTransferQueuedValue node, string name)
    {
        var value = Find(node, name);
        if (value?.Kind != ProfileTransferQueuedValueKind.List || value.Items.Count > 1024) throw Invalid();
        foreach (var item in value.Items) { if (item.Kind != ProfileTransferQueuedValueKind.Text || item.Text!.Length > 65536) throw Invalid(); }
    }
    private static void Mail(ProfileTransferQueuedValue node, bool historicalProviderAttachments)
    {
        Shape(node, MailFields, MailRequired);
        RequiredText(node,"from",65536); RequiredText(node,"subject",65536);
        RequiredText(node,"plaintextbody",DraftRequestCapture.MaximumTextCharacters);
        if (Find(node,"htmlbody") is { } html) TextOrNull(html,DraftRequestCapture.MaximumTextCharacters);
        if (Find(node,"clientoperationid") is { } id) TextOrNull(id,65536);
        Strings(node,"to"); Strings(node,"cc"); Strings(node,"bcc");
        if (Find(node,"to")!.Items.Count + Find(node,"cc")!.Items.Count + Find(node,"bcc")!.Items.Count > 1024) throw Invalid();
        var attachments = Find(node,"attachments")!;
        if (attachments.Kind != ProfileTransferQueuedValueKind.List || attachments.Items.Count > 256) throw Invalid();
        long bytes = 0;
        foreach (var item in attachments.Items)
        {
            Shape(item,historicalProviderAttachments ? ["id","filename","contenttype","content"] : ["filename","contenttype","content"], ["filename","contenttype","content"]);
            RequiredText(item,"filename"); if (string.IsNullOrWhiteSpace(RequiredText(item,"contenttype"))) throw Invalid();
            if (Find(item,"id") is { } aid) TextOrNull(aid,4096);
            var content = Find(item,"content")!;
            if (content.Kind != ProfileTransferQueuedValueKind.Bytes || content.Bytes.Length > DraftRequestCapture.MaximumAttachmentBytes) throw Invalid();
            bytes += content.Bytes.Length; if (bytes > DraftRequestCapture.MaximumAggregateAttachmentBytes) throw Invalid();
        }
        long text = 0;
        foreach (var field in node.Fields)
        {
            if (field.Value.Kind == ProfileTransferQueuedValueKind.Text) text += field.Value.Text!.Length;
            else if (field.Name is "to" or "cc" or "bcc") text += field.Value.Items.Sum(x => (long)x.Text!.Length);
        }
        foreach (var item in attachments.Items) foreach (var field in item.Fields) if (field.Value.Kind == ProfileTransferQueuedValueKind.Text) text += field.Value.Text!.Length;
        if (text > DraftRequestCapture.MaximumTextCharacters) throw Invalid();
    }
    public static ProfileTransferQueuedPayload ParsePayload(ProfileTransferQueuedProjection owner,
        ProfileTransferQueuedKind kind, ReadOnlyMemory<byte> utf8Json, string? historicalProviderKind, CancellationToken token,
        bool trackedSendSyntax = false)
    {
        return owner.Run(() =>
        {
            var parser = new Parser(owner,utf8Json.Span,token,false);
            var node = parser.Parse(NodeShape.Payload);
            return CapturePayload(kind,node,historicalProviderKind,trackedSendSyntax);
        });
    }
    private static ProfileTransferQueuedPayload CapturePayload(ProfileTransferQueuedKind kind, ProfileTransferQueuedValue node, string? provider, bool trackedSendSyntax = false)
    {
        ProfileTransferQueuedFamily family;
        if (Has(node,"version") || Has(node,"providerkind") || Has(node,"correlationid") || Has(node,"request"))
        {
            if (!trackedSendSyntax || kind != ProfileTransferQueuedKind.Send) throw Invalid();
            Shape(node,["version","providerkind","correlationid","request"],["version","providerkind","correlationid","request"]);
            var trackedProvider = RequiredText(node,"providerkind",64);
            if (RequiredNumber(node,"version") != TrackedSendOperationPayloads.CurrentVersion ||
                trackedProvider is not ("Gmail" or "MicrosoftGraph") || trackedProvider != provider ||
                !TrackedSendOperationPayloads.IsCanonicalCorrelation(RequiredText(node,"correlationid",32))) throw Invalid();
            Mail(Find(node,"request") ?? throw Invalid(),false);
            family = ProfileTransferQueuedFamily.TrackedSend;
        }
        else if (Has(node,"from"))
        {
            if (kind is not (ProfileTransferQueuedKind.Send or ProfileTransferQueuedKind.SaveDraft)) throw Invalid();
            if (kind == ProfileTransferQueuedKind.SaveDraft && provider is not ("Gmail" or "MicrosoftGraph")) throw Invalid();
            Mail(node,provider is "Gmail" or "MicrosoftGraph"); family = ProfileTransferQueuedFamily.Mail;
        }
        else if (Has(node,"draft"))
        {
            if (kind != ProfileTransferQueuedKind.SaveDraft) throw Invalid();
            Shape(node,["draft","draftsfolderproviderpath"],["draft","draftsfolderproviderpath"]);
            Mail(Find(node,"draft")!,false); RequiredText(node,"draftsfolderproviderpath"); family = ProfileTransferQueuedFamily.NeutralDraft;
        }
        else if (Has(node,"message"))
        {
            var location = Find(node,"message")!;
            Shape(location,["folderproviderpath","providermessageid","uidvalidity"],["folderproviderpath","providermessageid"]);
            RequiredText(location,"folderproviderpath"); RequiredText(location,"providermessageid");
            if (Find(location,"uidvalidity") is { } uid && uid.Kind != ProfileTransferQueuedValueKind.Null &&
                (uid.Kind != ProfileTransferQueuedValueKind.Integer || uid.Number < 0 || uid.Number > uint.MaxValue)) throw Invalid();
            string[] fields;
            if (kind is ProfileTransferQueuedKind.Move or ProfileTransferQueuedKind.Restore)
            { fields = ["message","destinationfolderproviderpath"]; RequiredText(node,fields[1]); family = ProfileTransferQueuedFamily.NeutralMove; }
            else if (kind == ProfileTransferQueuedKind.Delete)
            { fields = ["message","permanent"]; Boolean(node,fields[1]); family = ProfileTransferQueuedFamily.NeutralDelete; }
            else if (kind is ProfileTransferQueuedKind.Flag or ProfileTransferQueuedKind.Unflag)
            { fields = ["message","isflagged"]; Boolean(node,fields[1]); family = ProfileTransferQueuedFamily.NeutralFlag; }
            else if (kind is ProfileTransferQueuedKind.MarkRead or ProfileTransferQueuedKind.MarkUnread)
            { fields = ["message","isread"]; Boolean(node,fields[1]); family = ProfileTransferQueuedFamily.NeutralRead; }
            else if (kind == ProfileTransferQueuedKind.Archive)
            { fields = ["message","archivefolderproviderpath"]; RequiredText(node,fields[1]); family = ProfileTransferQueuedFamily.NeutralArchive; }
            else if (kind is ProfileTransferQueuedKind.ApplyLabel or ProfileTransferQueuedKind.RemoveLabel)
            { fields = ["message","labelproviderpath","labelname"]; RequiredText(node,fields[1]); RequiredText(node,fields[2]); family = ProfileTransferQueuedFamily.NeutralLabel; }
            else throw Invalid();
            Shape(node,fields,fields);
        }
        else
        {
            RequiredText(node,"messageid"); string[] fields;
            if (Has(node,"addlabelids"))
            {
                if (provider != "Gmail" || kind is ProfileTransferQueuedKind.Send or ProfileTransferQueuedKind.SaveDraft or ProfileTransferQueuedKind.Delete) throw Invalid();
                fields = ["messageid","addlabelids","removelabelids"]; Strings(node,fields[1]); Strings(node,fields[2]); family = ProfileTransferQueuedFamily.GmailLabels;
            }
            else if (Has(node,"permanent"))
            {
                if (provider is not ("Gmail" or "MicrosoftGraph") || kind != ProfileTransferQueuedKind.Delete) throw Invalid();
                fields = ["messageid","permanent"]; Boolean(node,fields[1]); family = ProfileTransferQueuedFamily.DirectDelete;
            }
            else if (Has(node,"destinationfolderid"))
            {
                if (provider != "MicrosoftGraph" || kind is not (ProfileTransferQueuedKind.Move or ProfileTransferQueuedKind.Restore or ProfileTransferQueuedKind.Archive)) throw Invalid();
                fields = ["messageid","destinationfolderid"]; RequiredText(node,fields[1]); family = ProfileTransferQueuedFamily.GraphMove;
            }
            else if (Has(node,"isread"))
            {
                if (provider != "MicrosoftGraph" || kind is not (ProfileTransferQueuedKind.MarkRead or ProfileTransferQueuedKind.MarkUnread)) throw Invalid();
                fields = ["messageid","isread"]; Boolean(node,fields[1]); family = ProfileTransferQueuedFamily.GraphRead;
            }
            else if (Has(node,"isflagged"))
            {
                if (provider != "MicrosoftGraph" || kind is not (ProfileTransferQueuedKind.Flag or ProfileTransferQueuedKind.Unflag)) throw Invalid();
                fields = ["messageid","isflagged"]; Boolean(node,fields[1]); family = ProfileTransferQueuedFamily.GraphFlag;
            }
            else throw Invalid();
            Shape(node,fields,fields);
        }
        if (!Enum.IsDefined(kind)) throw Invalid();
        return new(kind,family,node);
    }
    public static void ValidatePayload(ProfileTransferQueuedPayload payload, string? provider, bool trackedSendSyntax = false)
    { if (CapturePayload(payload.Kind,payload.Content,provider,trackedSendSyntax).Family != payload.Family) throw Invalid(); }
    private static void ValidateTrackedOperationId(ProfileTransferQueuedPayload payload,string operationId)
    {
        if (payload.Family == ProfileTransferQueuedFamily.TrackedSend &&
            operationId != "send-" + RequiredText(payload.Content,"correlationid",32)) throw Invalid();
    }

    public static ProfileTransferQueuedArchiveEntry ParseComposer(ProfileTransferQueuedProjection owner,
        ReadOnlyMemory<byte> utf8Json,string sourceName,string sourceRole,int sourceVersion,CancellationToken token)
    {
        return owner.Run(() =>
        {
            var parser = new Parser(owner,utf8Json.Span,token,true,MaximumComposerUtf8Bytes);
            var root = parser.Parse(NodeShape.Composer);
            if (RequiredNumber(root,"schemaversion") != sourceVersion || !ComposerPreservedInputContract.IsSupportedDocumentSchemaVersion(sourceVersion)) throw Invalid();
            var payloadVersion = ComposerPayloadSchemaVersion(root,token);
            var slots = new List<ProfileTransferQueuedPayloadSlot>(3);
            var content = new List<ProfileTransferQueuedField>(root.Fields.Count);
            foreach (var field in root.Fields)
            {
                if (field.Name is "preparedsend" or "prepareddraft" or "preparedscheduledsend")
                {
                    if (field.Value.Kind == ProfileTransferQueuedValueKind.Null) { content.Add(field); continue; }
                    var wrapper = field.Value;
                    var operation = field.Name == "preparedsend" ? wrapper : Find(wrapper,"operation") ?? throw Invalid();
                    var identity = Find(operation,"creationidentity");
                    var provider = identity is null || identity.Kind == ProfileTransferQueuedValueKind.Null ? null : RequiredText(identity,"providerkind",64);
                    var kindNumber = RequiredNumber(operation,"kind");
                    if (kindNumber is < 0 or > 11) throw Invalid();
                    var payloadText = RequiredText(operation,"serializedpayload",MaximumWireBytes);
                    var bytes = owner.AllocateTemporaryBytes(Utf8.GetByteCount(payloadText)); Exception? first = null;
                    ProfileTransferQueuedPayload? payload = null;
                    try { Utf8.GetBytes(payloadText,bytes); payload = ParsePayload(owner,(ProfileTransferQueuedKind)kindNumber,bytes,provider,token,trackedSendSyntax: payloadVersion is 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion); }
                    catch (Exception error) { first = error; owner.RecordBodyFailure(error); }
                    finally { try { owner.RetireTemporary(bytes); } catch (Exception error) { first ??= error; } }
                    if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                    slots.Add(new(field.Name == "preparedsend" ? (byte)1 : field.Name == "prepareddraft" ? (byte)2 : (byte)3,payload!));
                    var metadata = ProjectOperation(operation);
                    content.Add(new(field.Name,field.Name == "preparedsend" ? metadata : ProfileTransferQueuedValue.Object(wrapper.Fields.Select(x =>
                        x.Name == "operation" ? new ProfileTransferQueuedField(x.Name,metadata) : x).ToArray())));
                }
                else content.Add(field);
            }
            var entry = new ProfileTransferQueuedArchiveEntry(ProfileTransferQueuedCarrier.ComposerRecovery,
                sourceName,sourceRole,sourceVersion,0,0,null,ProfileTransferQueuedValue.Object(content),slots.OrderBy(x => x.Slot).ToArray(),
                usesTrackedSendSyntax: payloadVersion is 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion);
            ValidateEntry(entry,token:token); return entry;
        });
    }
    private static ProfileTransferQueuedValue ProjectOperation(ProfileTransferQueuedValue operation)
    {
        var fields = operation.Fields.Where(f => f.Name != "serializedpayload" && f.Name != "lasterror").ToList();
        var diagnostic = Find(operation,"lasterror");
        fields.Add(new("diagnosticpresence",ProfileTransferQueuedValue.Integer(diagnostic is null ? 0 :
            diagnostic.Kind == ProfileTransferQueuedValueKind.Null ? 1 : diagnostic.Text!.Length == 0 ? 2 : 3)));
        fields.Add(new("diagnosticdetailsomitted",ProfileTransferQueuedValue.Boolean(diagnostic?.Kind == ProfileTransferQueuedValueKind.Text)));
        fields.Add(new("authorityfieldsomitted",ProfileTransferQueuedValue.Boolean(true)));
        fields.Add(new("authorityfieldpolicycount",ProfileTransferQueuedValue.Integer(7)));
        return ProfileTransferQueuedValue.Object(fields);
    }
    private enum NodeShape { Payload, Mail, Attachment, Location, Composer, RecipientDefaults, Operation, Creation, DraftPrepared, ScheduledPrepared, PreservedInput, ManagedTransition, ManagedSlot, StringList, AttachmentList }
    private ref struct Parser
    {
        private Utf8JsonReader reader;
        private readonly ProfileTransferQueuedProjection owner;
        private readonly CancellationToken token;
        private readonly bool composer;
        private int nodes, textCharacters;
        private long attachmentBytes;
        internal Parser(ProfileTransferQueuedProjection owner,ReadOnlySpan<byte> bytes,CancellationToken token,bool composer,int maximumInput = MaximumWireBytes)
        {
            if (bytes.Length > maximumInput) throw Invalid();
            reader = new(bytes,new JsonReaderOptions { MaxDepth = MaximumDepth, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            this.owner = owner; this.token = token; this.composer = composer; nodes = 0; textCharacters = 0; attachmentBytes = 0;
        }
        private bool Next() { token.ThrowIfCancellationRequested(); if (++nodes > MaximumNodes) throw Invalid(); return reader.Read(); }
        internal ProfileTransferQueuedValue Parse(NodeShape shape)
        { if (!Next()) throw Invalid(); var value = Object(shape); if (Next()) throw Invalid(); return value; }
        private ProfileTransferQueuedValue Object(NodeShape shape)
        {
            if (reader.TokenType != JsonTokenType.StartObject) throw Invalid();
            var fields = new List<ProfileTransferQueuedField>(); var seen = new HashSet<string>(StringComparer.Ordinal);
            var exactManagedNames = true;
            while (Next() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) throw Invalid();
                var rawName = Text(256,false); var name = rawName.ToLowerInvariant();
                if (name.Length == 0 || !composer && !KnownPascalName(rawName,name)) throw Invalid();
                if (!seen.Add(name) || !Allowed(shape,name) || !Next()) throw Invalid();
                if (shape == NodeShape.PreservedInput && !ManagedReferenceJsonFields.Contains(rawName,StringComparer.Ordinal)) exactManagedNames = false;
                if (shape == NodeShape.ManagedTransition && !ManagedTransitionJsonFields.Contains(rawName,StringComparer.Ordinal) ||
                    shape == NodeShape.ManagedSlot && !ManagedSlotJsonFields.Contains(rawName,StringComparer.Ordinal)) throw Invalid();
                var omitted = Excluded(shape,name);
                if (omitted)
                {
                    if ((name == "accountincarnationid" && reader.TokenType != JsonTokenType.String) || (reader.TokenType != JsonTokenType.Null && reader.TokenType != JsonTokenType.String)) throw Invalid();
                    if (reader.TokenType == JsonTokenType.String) Text(4096,false,keep:false);
                    continue;
                }
                ProfileTransferQueuedValue value;
                if (shape == NodeShape.Operation && name == "lasterror")
                {
                    value = reader.TokenType == JsonTokenType.Null ? ProfileTransferQueuedValue.Null() :
                        reader.TokenType == JsonTokenType.String ? ProfileTransferQueuedValue.String(Text(4096,false,keep:false)) : throw Invalid();
                }
                else if (shape == NodeShape.Attachment && name == "content") value = Binary();
                else if (shape == NodeShape.PreservedInput && name == "transition" || shape == NodeShape.ManagedTransition && name == "slot")
                    value = reader.TokenType == JsonTokenType.Null ? ProfileTransferQueuedValue.Null() :
                        Object(shape == NodeShape.PreservedInput ? NodeShape.ManagedTransition : NodeShape.ManagedSlot);
                else if (name is "request" or "draft" or "message" or "creationidentity" or "operation" or "preparedsend" or "prepareddraft" or "preparedscheduledsend" or "preservedinput" or "recipientdefaults")
                {
                    if (reader.TokenType == JsonTokenType.Null) value = ProfileTransferQueuedValue.Null();
                    else value = Object(name switch { "request" or "draft" => NodeShape.Mail, "message" => NodeShape.Location,
                        "creationidentity" => NodeShape.Creation, "prepareddraft" => NodeShape.DraftPrepared,
                        "preparedscheduledsend" => NodeShape.ScheduledPrepared, "preservedinput" => NodeShape.PreservedInput,
                        "recipientdefaults" => NodeShape.RecipientDefaults, _ => NodeShape.Operation });
                }
                else if (name == "attachments") value = Array(NodeShape.AttachmentList);
                else if (((name is "to" or "cc" or "bcc") && (shape is NodeShape.Payload or NodeShape.Mail)) || name is "addlabelids" or "removelabelids") value = Array(NodeShape.StringList);
                else value = Scalar(shape,name);
                fields.Add(new(name,value));
            }
            if (reader.TokenType != JsonTokenType.EndObject) throw Invalid();
            var result = ProfileTransferQueuedValue.Object(fields);
            if (shape == NodeShape.PreservedInput && Find(result,"schemaversion") is { Kind: ProfileTransferQueuedValueKind.Integer, Number: ComposerManagedInputReferenceContract.SchemaVersion } && !exactManagedNames) throw Invalid();
            ValidateParsedObject(shape,result,seen,token); return result;
        }
        private ProfileTransferQueuedValue Scalar(NodeShape shape,string name)
        {
            if (reader.TokenType == JsonTokenType.Null) return ProfileTransferQueuedValue.Null();
            if (reader.TokenType == JsonTokenType.String)
            {
                if (name is "updatedatutc" or "createdat" or "lastattemptat" or "availableat" or "replayleaseexpiresat")
                    if (!reader.TryGetDateTimeOffset(out _)) throw Invalid();
                return ProfileTransferQueuedValue.String(Text(name is "pendingcurrentbase64" or "pendingtargetbase64" ? ComposerPreservedInputContract.MaximumPendingCurrentBase64Characters :
                name == "serializedpayload" ? MaximumWireBytes :
                name is "body" or "plaintextbody" or "htmlbody" or "to" or "cc" or "bcc" or "ccbase" or "ccapplied" or "bccbase" or "bccapplied" ? DraftRequestCapture.MaximumTextCharacters :
                shape == NodeShape.RecipientDefaults ? 4096 : 65536,
                shape is not (NodeShape.PreservedInput or NodeShape.ManagedTransition or NodeShape.ManagedSlot) &&
                name is not ("serializedpayload" or "pendingcurrentbase64" or "pendingtargetbase64")));
            }
            if (reader.TokenType is JsonTokenType.True or JsonTokenType.False) return ProfileTransferQueuedValue.Boolean(reader.TokenType == JsonTokenType.True);
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var value)) return ProfileTransferQueuedValue.Integer(value);
            throw Invalid();
        }
        private ProfileTransferQueuedValue Array(NodeShape shape)
        {
            if (reader.TokenType != JsonTokenType.StartArray) throw Invalid();
            var values = new List<ProfileTransferQueuedValue>();
            while (Next() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (values.Count >= (shape == NodeShape.AttachmentList ? 256 : 1024)) throw Invalid();
                values.Add(shape == NodeShape.AttachmentList ? Object(NodeShape.Attachment) :
                    reader.TokenType == JsonTokenType.String ? ProfileTransferQueuedValue.String(Text(65536,true)) : throw Invalid());
            }
            if (reader.TokenType != JsonTokenType.EndArray) throw Invalid();
            return ProfileTransferQueuedValue.List(values);
        }
        private string Text(int cap,bool aggregate,bool keep = true)
        {
            if (reader.TokenType is not (JsonTokenType.String or JsonTokenType.PropertyName) || reader.HasValueSequence || reader.ValueSpan.Length > checked(cap * 6L)) throw Invalid();
            var scratch = owner.AllocateCharacters(Utf8.GetCharCount(reader.ValueSpan));
            Exception? first = null; string? result = null;
            try
            {
                var count = Utf8.GetChars(reader.ValueSpan,scratch);
                count = Unescape(scratch.AsSpan(0,count));
                if (count > cap || aggregate && count > DraftRequestCapture.MaximumTextCharacters - textCharacters) throw Invalid();
                if (aggregate) textCharacters += count;
                if (keep) result = new string(scratch,0,count);
                else result = count == 0 ? string.Empty : "present"; // Structural presence only; never source diagnostic/authority text.
            }
            catch (Exception error) { first = error; owner.RecordBodyFailure(error); }
            finally { try { owner.RetireTemporary(scratch); } catch (Exception error) { first ??= error; } }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return result ?? string.Empty;
        }
        private static int Unescape(Span<char> characters)
        {
            var read = 0; var write = 0;
            while (read < characters.Length)
            {
                var value = characters[read++];
                if (value == '\\')
                {
                    if (read == characters.Length) throw Invalid();
                    var escaped = characters[read++];
                    value = escaped switch
                    {
                        '"' => '"', '\\' => '\\', '/' => '/', 'b' => '\b', 'f' => '\f',
                        'n' => '\n', 'r' => '\r', 't' => '\t', 'u' => Unicode(characters,ref read), _ => throw Invalid()
                    };
                }
                if (char.IsHighSurrogate(value))
                {
                    char lower;
                    if (read+1 < characters.Length && characters[read] == '\\' && characters[read+1] == 'u')
                    { read += 2; lower = Unicode(characters,ref read); }
                    else { if (read == characters.Length) throw Invalid(); lower = characters[read++]; }
                    if (!char.IsLowSurrogate(lower)) throw Invalid();
                    characters[write++] = value; characters[write++] = lower;
                }
                else
                {
                    if (char.IsLowSurrogate(value)) throw Invalid();
                    characters[write++] = value;
                }
            }
            return write;
        }
        private static char Unicode(ReadOnlySpan<char> characters,ref int position)
        {
            if (position > characters.Length-4) throw Invalid(); var value = 0;
            for (var index = 0; index < 4; index++)
            {
                var character = characters[position++];
                var digit = character is >= '0' and <= '9' ? character-'0' : character is >= 'a' and <= 'f' ? character-'a'+10 :
                    character is >= 'A' and <= 'F' ? character-'A'+10 : -1;
                if (digit < 0) throw Invalid(); value = value*16+digit;
            }
            return (char)value;
        }
        private ProfileTransferQueuedValue Binary()
        {
            if (reader.TokenType != JsonTokenType.String || reader.ValueSpan.Length > 48 * 1024 * 1024) throw Invalid();
            var scratch = owner.AllocateCharacters(Utf8.GetCharCount(reader.ValueSpan)); Exception? first = null; byte[]? target = null;
            try
            {
                var count = Utf8.GetChars(reader.ValueSpan,scratch);
                count = Unescape(scratch.AsSpan(0,count));
                var chars = scratch.AsSpan(0,count); var length = 0;
                foreach (var c in chars) if (!char.IsWhiteSpace(c)) length++;
                if (length % 4 != 0) throw Invalid();
                var maximum = checked(length / 4 * 3);
                var padding = 0; for (var at = chars.Length - 1; at >= 0; at--) { if (char.IsWhiteSpace(chars[at])) continue; if (chars[at] == '=' && padding < 2) { padding++; continue; } break; }
                var actual = maximum - padding;
                if (actual < 0 || actual > DraftRequestCapture.MaximumAttachmentBytes || actual > DraftRequestCapture.MaximumAggregateAttachmentBytes - attachmentBytes) throw Invalid();
                target = owner.AllocateBytes(actual);
                if (!Convert.TryFromBase64Chars(chars,target,out var written) || written != actual) throw Invalid();
                attachmentBytes += actual;
            }
            catch (Exception error) { first = error; owner.RecordBodyFailure(error); }
            finally { try { owner.RetireTemporary(scratch); } catch (Exception error) { first ??= error; } }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return ProfileTransferQueuedValue.Binary(target!);
        }
    }
    private static bool KnownPascalName(string raw,string lower) => raw == (lower switch
    {
        "providerkind" => "ProviderKind", "correlationid" => "CorrelationId",
        "plaintextbody" => "PlainTextBody", "htmlbody" => "HtmlBody", "clientoperationid" => "ClientOperationId",
        "filename" => "FileName", "contenttype" => "ContentType", "folderproviderpath" => "FolderProviderPath",
        "providermessageid" => "ProviderMessageId", "uidvalidity" => "UidValidity",
        "draftsfolderproviderpath" => "DraftsFolderProviderPath", "destinationfolderproviderpath" => "DestinationFolderProviderPath",
        "archivefolderproviderpath" => "ArchiveFolderProviderPath", "labelproviderpath" => "LabelProviderPath", "labelname" => "LabelName",
        "messageid" => "MessageId", "addlabelids" => "AddLabelIds", "removelabelids" => "RemoveLabelIds",
        "destinationfolderid" => "DestinationFolderId", "isread" => "IsRead", "isflagged" => "IsFlagged",
        _ => char.ToUpperInvariant(lower[0]) + lower[1..]
    });
    // Derive the new manual JSON names from the actual immutable product records.
    // The old ref1 member table and CapturePreservedInputReference stay exact.
    private static readonly string[] ManagedReferenceJsonFields = new[]
    {
        nameof(ComposerManagedInputReference.SchemaVersion), nameof(ComposerManagedInputReference.ArchiveRecordIdentity),
        nameof(ComposerManagedInputReference.ArchiveRevision), nameof(ComposerManagedInputReference.ArchivePayloadSha256),
        nameof(ComposerManagedInputReference.ArchiveFormat), nameof(ComposerManagedInputReference.Transition)
    }.Select(JsonNamingPolicy.CamelCase.ConvertName).ToArray();
    private static readonly string[] ManagedTransitionJsonFields = new[]
    {
        nameof(ComposerManagedInputTransition.OperationIdentity), nameof(ComposerManagedInputTransition.Intent),
        nameof(ComposerManagedInputTransition.ExpectedMainRecoveryId), nameof(ComposerManagedInputTransition.ExpectedMainRevision),
        nameof(ComposerManagedInputTransition.ExpectedMainRetired), nameof(ComposerManagedInputTransition.GuardSnapshotOriginalRevision),
        nameof(ComposerManagedInputTransition.GuardSnapshotSha256), nameof(ComposerManagedInputTransition.TargetArchivePayloadSha256),
        nameof(ComposerManagedInputTransition.TargetArchiveRevision), nameof(ComposerManagedInputTransition.Slot), nameof(ComposerManagedInputTransition.PendingTargetContentSchemaVersion),
        nameof(ComposerManagedInputTransition.PendingTargetBase64)
    }.Select(JsonNamingPolicy.CamelCase.ConvertName).ToArray();
    private static readonly string[] ManagedSlotJsonFields = new[]
    {
        nameof(ComposerPreservedInputSlotToken.Slot), nameof(ComposerPreservedInputSlotToken.Generation),
        nameof(ComposerPreservedInputSlotToken.SnapshotSha256)
    }.Select(JsonNamingPolicy.CamelCase.ConvertName).ToArray();
    private static readonly string[] ManagedReferenceFields = ManagedReferenceJsonFields.Select(name => name.ToLowerInvariant()).ToArray();
    private static readonly string[] ManagedTransitionFields = ManagedTransitionJsonFields.Select(name => name.ToLowerInvariant()).ToArray();
    private static readonly string[] ManagedSlotFields = ManagedSlotJsonFields.Select(name => name.ToLowerInvariant()).ToArray();
    private static string[] Fields(NodeShape shape) => shape switch
    {
        NodeShape.Payload => [..MailFields,"version","providerkind","correlationid","request","draft","draftsfolderproviderpath","message","destinationfolderproviderpath","permanent","isflagged","isread","archivefolderproviderpath","labelproviderpath","labelname","messageid","addlabelids","removelabelids","destinationfolderid"],
        NodeShape.Mail => MailFields,
        NodeShape.Attachment => ["id","filename","contenttype","content"],
        NodeShape.Location => ["folderproviderpath","providermessageid","uidvalidity"],
        NodeShape.Composer => ["schemaversion","updatedatutc","from","to","cc","bcc","subject","body","attachments","recoveryid","revision","preparedsend","prepareddraft","preparedscheduledsend","isretired","trackrepliesforpreparedsend","payloadschemaversion","preservedinput","recipientdefaults"],
        NodeShape.RecipientDefaults => ["schemaversion","accountid","accountincarnationid","identityid","identityincarnationid","defaultsrevision",
            "ccbase","ccapplied","bccbase","bccapplied","ccedited","bccedited","requiresreview","defaultssuppressed"],
        NodeShape.PreservedInput => ["schemaversion","archiverecordidentity","pairsha256","originalrecoveryid","originalrevision","expectedarchiverecordidentity","expectedarchiverevision","phase","pendingcurrentbase64"],
        NodeShape.ManagedTransition => ManagedTransitionFields,
        NodeShape.ManagedSlot => ManagedSlotFields,
        NodeShape.Operation => ["id","kind","accountid","messageid","createdat","serializedpayload","attemptcount","lastattemptat","lasterror","availableat","replayleaseexpiresat","requiresreview","hasconflict","ispaused","isawaitingundowindow","undopresentationgeneration","queuestatus","undowindowseconds","creationidentity"],
        NodeShape.Creation => ["accountid","accountincarnationid","providerkind","primaryaddress","principalissuer","principalsubject","principaltenantid","imapwritergeneration","imapauthoritydigest"],
        NodeShape.DraftPrepared => ["operation","draftfolderid"],
        NodeShape.ScheduledPrepared => ["operation","phase","accountincarnationid"],
        _ => throw Invalid()
    };
    private static bool Allowed(NodeShape shape,string name) => Fields(shape).Contains(name,StringComparer.Ordinal) ||
        shape == NodeShape.PreservedInput && ManagedReferenceFields.Contains(name,StringComparer.Ordinal);
    private static bool Excluded(NodeShape shape,string name) =>
        shape == NodeShape.Operation && name == "undopresentationgeneration" ||
        shape == NodeShape.ScheduledPrepared && name == "accountincarnationid" ||
        shape == NodeShape.Creation && name is "accountincarnationid" or "principalissuer" or "principalsubject" or "principaltenantid" or "imapwritergeneration" or "imapauthoritydigest";
    private static void ValidateParsedObject(NodeShape shape,ProfileTransferQueuedValue node,HashSet<string> seen,CancellationToken token = default)
    {
        if (shape == NodeShape.Composer)
        {
            Shape(node,Fields(shape),["schemaversion","updatedatutc","from","to","cc","bcc","subject","body","attachments"]);
            var version = ComposerPayloadSchemaVersion(node,token);
            if (version == ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion)
            {
                var required = new[] { "schemaversion","updatedatutc","from","to","cc","bcc","subject","body","attachments",
                    "recoveryid","revision","preparedsend","prepareddraft","preparedscheduledsend","isretired",
                    "trackrepliesforpreparedsend","recipientdefaults" };
                if (RequiredNumber(node,"schemaversion") == ComposerPreservedInputContract.MainDocumentSchemaVersion)
                    required = [..required,"payloadschemaversion","preservedinput"];
                Shape(node,required,required);
            }
            _ = CaptureComposerRecipientDefaults(node,token);
            Instant(Find(node,"updatedatutc")!,false);
            foreach (var name in new[] {"from","to","cc","bcc","subject","body"})
                RequiredText(node,name,name is "from" or "subject" ? 65536 : DraftRequestCapture.MaximumTextCharacters);
            ValidateAttachments(Find(node,"attachments")!,false);
            if (Find(node,"recoveryid") is { } recovery) TextOrNull(recovery,4096);
            if (Find(node,"revision") is { } revision && (revision.Kind != ProfileTransferQueuedValueKind.Integer || revision.Number < 0)) throw Invalid();
            if (Find(node,"isretired") is { } retired && retired.Kind != ProfileTransferQueuedValueKind.Boolean) throw Invalid();
            // Match the original Document discriminator before prepared payload factories.
            // Presence matters for pre-v3 scheduled fields, including explicit null.
            var send = Find(node,"preparedsend"); var draft = Find(node,"prepareddraft"); var scheduled = Find(node,"preparedscheduledsend");
            var hasSend = send is { Kind: not ProfileTransferQueuedValueKind.Null };
            var hasDraft = draft is { Kind: not ProfileTransferQueuedValueKind.Null };
            var hasScheduled = scheduled is { Kind: not ProfileTransferQueuedValueKind.Null };
            if (version == 1 && hasDraft || version < 3 && (scheduled is not null || seen.Contains("preparedscheduledsend")) ||
                hasDraft && (hasSend || hasScheduled || Find(node,"attachments")!.Items.Count != 0) || hasSend && hasScheduled) throw Invalid();
            var track = Find(node,"trackrepliesforpreparedsend");
            if (version < 4 ? track is not null : track?.Kind != ProfileTransferQueuedValueKind.Boolean)
                throw Invalid();
            if (track?.Number == 1)
            {
                var recoveryId = RequiredText(node,"recoveryid",32);
                if (!Guid.TryParseExact(recoveryId,"N",out var canonical) ||
                    !string.Equals(canonical.ToString("N"),recoveryId,StringComparison.Ordinal)) throw Invalid();
                var operation = hasSend ? send! : hasScheduled ? Find(scheduled!,"operation") : null;
                if (operation is null || operation.Kind != ProfileTransferQueuedValueKind.Object ||
                    RequiredNumber(operation,"kind") != (long)MessageOperationKind.Send ||
                    !string.Equals(RequiredText(operation,"id"),"send-"+recoveryId,StringComparison.Ordinal))
                    throw Invalid();
                var identity = Find(operation,"creationidentity");
                if (identity?.Kind != ProfileTransferQueuedValueKind.Object ||
                    (version == 4 ? RequiredText(identity,"providerkind",64) != "Gmail" :
                        RequiredText(identity,"providerkind",64) is not ("Gmail" or "MicrosoftGraph")) ||
                    RequiredText(identity,"accountid") != RequiredText(operation,"accountid")) throw Invalid();
            }
        }
        if (shape == NodeShape.RecipientDefaults) _ = CaptureRecipientDefaultsNode(node,token,0);
        if (shape == NodeShape.PreservedInput) _ = CapturePreservedState(node,token);
        if (shape is NodeShape.ManagedTransition or NodeShape.ManagedSlot) Shape(node,Fields(shape),Fields(shape));
        if (shape == NodeShape.Operation)
        {
            Shape(node,Fields(shape),["id","kind","accountid","createdat","serializedpayload"]);
            RequiredText(node,"id"); RequiredText(node,"accountid"); RequiredText(node,"serializedpayload",MaximumWireBytes);
            if (RequiredNumber(node,"kind") is < 0 or > 11) throw Invalid();
            ValidateOperationMetadata(node,false);
        }
        if (shape == NodeShape.Creation)
        {
            if (!seen.Contains("accountincarnationid")) throw Invalid();
            Shape(node,["accountid","providerkind","primaryaddress"],["accountid","providerkind","primaryaddress"]);
            RequiredText(node,"accountid"); RequiredText(node,"primaryaddress");
            if (RequiredText(node,"providerkind",64) is not ("Gmail" or "MicrosoftGraph" or "ImapSmtp" or "Pop3" or "AppleMailImport" or "ThunderbirdImport" or "Maildir")) throw Invalid();
        }
        if (shape is NodeShape.DraftPrepared or NodeShape.ScheduledPrepared)
        {
            Shape(node,shape == NodeShape.DraftPrepared ? ["operation","draftfolderid"] : ["operation","phase"],
                shape == NodeShape.DraftPrepared ? ["operation","draftfolderid"] : ["operation","phase"]);
            if (Find(node,"operation")?.Kind != ProfileTransferQueuedValueKind.Object) throw Invalid();
            if (shape == NodeShape.DraftPrepared) RequiredText(node,"draftfolderid");
            else if (!seen.Contains("accountincarnationid") || RequiredNumber(node,"phase") is < 0 or > 1) throw Invalid();
        }
    }
    private static void Instant(ProfileTransferQueuedValue value,bool nullable)
    {
        if (nullable && value.Kind == ProfileTransferQueuedValueKind.Null) return;
        if (value.Kind != ProfileTransferQueuedValueKind.Text || value.Text!.Length > 128 ||
            !DateTimeOffset.TryParse(value.Text,System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,out _)) throw Invalid();
    }
    private static void ValidateOperationMetadata(ProfileTransferQueuedValue node,bool projected)
    {
        Instant(Find(node,"createdat") ?? throw Invalid(),false);
        foreach (var name in new[] {"lastattemptat","availableat","replayleaseexpiresat"}) if (Find(node,name) is { } at) Instant(at,true);
        foreach (var name in new[] {"messageid","lasterror"}) if (Find(node,name) is { } text) TextOrNull(text,4096);
        if (Find(node,"queuestatus") is { } status && (status.Kind != ProfileTransferQueuedValueKind.Text || !KnownQueueStatus(status.Text!))) throw Invalid();
        foreach (var name in new[] {"attemptcount","undowindowseconds"})
            if (Find(node,name) is { } number && (number.Kind != ProfileTransferQueuedValueKind.Integer || number.Number < 0 || number.Number > int.MaxValue)) throw Invalid();
        foreach (var name in new[] {"requiresreview","hasconflict","ispaused","isawaitingundowindow"})
            if (Find(node,name) is { } flag && flag.Kind != ProfileTransferQueuedValueKind.Boolean) throw Invalid();
        if (Find(node,"creationidentity") is { Kind: not ProfileTransferQueuedValueKind.Null } identity)
        {
            Shape(identity,["accountid","providerkind","primaryaddress"],["accountid","providerkind","primaryaddress"]);
            if (RequiredText(identity,"accountid") != RequiredText(node,"accountid")) throw Invalid();
            RequiredText(identity,"primaryaddress"); var p = RequiredText(identity,"providerkind",64);
            if (p is not ("Gmail" or "MicrosoftGraph" or "ImapSmtp" or "Pop3" or "AppleMailImport" or "ThunderbirdImport" or "Maildir")) throw Invalid();
        }
        if (projected)
        {
            if (Find(node,"authorityfieldsomitted")?.Kind != ProfileTransferQueuedValueKind.Boolean || Find(node,"authorityfieldsomitted")!.Number != 1 ||
                RequiredNumber(node,"authorityfieldpolicycount") != 7) throw Invalid();
            if (RequiredNumber(node,"diagnosticpresence") is < 0 or > 3 || Find(node,"diagnosticdetailsomitted")?.Kind != ProfileTransferQueuedValueKind.Boolean) throw Invalid();
            if (Find(node,"diagnosticdetailsomitted")!.Number != (RequiredNumber(node,"diagnosticpresence") >= 2 ? 1 : 0)) throw Invalid();
        }
    }
    private static void ValidateAttachments(ProfileTransferQueuedValue value,bool historicalId)
    {
        // Reuse precisely the same attachment validation without normalizing
        // editor strings or deriving a prepared representation from them.
        var mail = ProfileTransferQueuedValue.Object([
            new("from",ProfileTransferQueuedValue.String("")), new("to",ProfileTransferQueuedValue.List([])),
            new("cc",ProfileTransferQueuedValue.List([])),new("bcc",ProfileTransferQueuedValue.List([])),
            new("subject",ProfileTransferQueuedValue.String("")),new("plaintextbody",ProfileTransferQueuedValue.String("")),new("attachments",value)]);
        Mail(mail,historicalId);
    }
    public static bool IsComposerSource(string name,string role)
    {
        const string directory = "config/";
        const string root = "composer-recovery.json";
        // Exact captured logical names only: preserve the manifest namespace,
        // with no basename normalization, alternate prefix or path authority.
        if (!name.StartsWith(directory,StringComparison.Ordinal)) return false;
        var leaf = name.AsSpan(directory.Length);
        if (role == "Current") return leaf.SequenceEqual(root.AsSpan());
        if (role != "PreparedTemporary") return false;
        ReadOnlySpan<char> prefix = leaf.StartsWith("."+root+".",StringComparison.Ordinal) ? "."+root+"." : root+".";
        if (!leaf.StartsWith(prefix,StringComparison.Ordinal) || !leaf.EndsWith(".tmp",StringComparison.Ordinal) || leaf.Length != prefix.Length+32+4) return false;
        var suffix = leaf.Slice(prefix.Length,32);
        foreach (var character in suffix) if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }
    // Wire6 remains wire6 in the archive. Its logical content policy retains
    // the genuine original1..5 or7 discriminator, including v4 tracking semantics.
    internal static int ComposerPayloadSchemaVersion(ProfileTransferQueuedValue root,CancellationToken token = default)
    {
        var wire = RequiredNumber(root,"schemaversion");
        if (wire == ComposerPreservedInputContract.MainDocumentSchemaVersion)
        {
            var payload = RequiredNumber(root,"payloadschemaversion");
            if (payload is not (1 or 2 or 3 or 4 or 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion)) throw Invalid();
            _ = CapturePreservedState(Find(root,"preservedinput") ?? throw Invalid(),token);
            return (int)payload;
        }
        if (wire is not (1 or 2 or 3 or 4 or 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion) ||
            Find(root,"payloadschemaversion") is not null ||
            Find(root,"preservedinput") is not null) throw Invalid();
        return (int)wire;
    }
    // Pure typed data reconstruction shared with the real receiving adapter.
    // Caller ValidateEntry retains the complete closed root/entry relationship.
    public static ComposerRecipientDefaultsState? CaptureComposerRecipientDefaults(
        ProfileTransferQueuedValue root, CancellationToken token = default)
    {
        var version = ComposerPayloadSchemaVersion(root,token);
        var node = Find(root,"recipientdefaults");
        if (version != ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion)
        { if (node is not null) throw Invalid(); return null; }
        if (node is null) throw Invalid();
        if (node.Kind == ProfileTransferQueuedValueKind.Null)
        {
            if (Find(root,"isretired") is not { Kind: ProfileTransferQueuedValueKind.Boolean, Number: 1 } ||
                new[] {"from","to","cc","bcc","subject","body"}.Any(name => RequiredText(root,name,DraftRequestCapture.MaximumTextCharacters).Length != 0) ||
                Find(root,"attachments") is not { Kind: ProfileTransferQueuedValueKind.List, Items.Count: 0 } ||
                new[] {"preparedsend","prepareddraft","preparedscheduledsend"}.Any(name => Find(root,name) is not { Kind: ProfileTransferQueuedValueKind.Null }) ||
                Find(root,"trackrepliesforpreparedsend") is not { Kind: ProfileTransferQueuedValueKind.Boolean, Number: 0 }) throw Invalid();
            return null;
        }
        var enteredCharacters = 0;
        foreach (var name in new[] {"from","to","cc","bcc","subject","body"})
        {
            var text = RequiredText(root,name,DraftRequestCapture.MaximumTextCharacters);
            if (text.Length > DraftRequestCapture.MaximumTextCharacters - enteredCharacters) throw Invalid();
            enteredCharacters += text.Length;
        }
        var state = CaptureRecipientDefaultsNode(node,token,enteredCharacters);
        if (!state.CcEdited && RequiredText(root,"cc",DraftRequestCapture.MaximumTextCharacters) != state.CcApplied ||
            !state.BccEdited && RequiredText(root,"bcc",DraftRequestCapture.MaximumTextCharacters) != state.BccApplied) throw Invalid();
        return state;
    }

    private static ComposerRecipientDefaultsState CaptureRecipientDefaultsNode(
        ProfileTransferQueuedValue node, CancellationToken token, int enteredCharacters)
    {
        var names = Fields(NodeShape.RecipientDefaults); Shape(node,names,names);
        var schema = RequiredNumber(node,"schemaversion");
        if (schema != ComposerPreservedInputContract.RecipientDefaultsStateSchemaVersion) throw Invalid();
        foreach (var name in new[] {"ccedited","bccedited","requiresreview","defaultssuppressed"}) Boolean(node,name);
        var state = new ComposerRecipientDefaultsState((int)schema,
            Claim("accountid"),Claim("accountincarnationid"),Claim("identityid"),Claim("identityincarnationid"),Claim("defaultsrevision"),
            RequiredText(node,"ccbase",DraftRequestCapture.MaximumTextCharacters),RequiredText(node,"ccapplied",DraftRequestCapture.MaximumTextCharacters),
            RequiredText(node,"bccbase",DraftRequestCapture.MaximumTextCharacters),RequiredText(node,"bccapplied",DraftRequestCapture.MaximumTextCharacters),
            Find(node,"ccedited")!.Number == 1,Find(node,"bccedited")!.Number == 1,
            Find(node,"requiresreview")!.Number == 1,Find(node,"defaultssuppressed")!.Number == 1);
        return ComposerPreservedInputContract.CaptureRecipientDefaults(state,AdmitText);
        string? Claim(string name)
        {
            var value = Find(node,name) ?? throw Invalid(); TextOrNull(value,4096);
            return value.Kind == ProfileTransferQueuedValueKind.Null ? null : value.Text;
        }
        void AdmitText(string text, int maximum)
        {
            token.ThrowIfCancellationRequested();
            if (text is null || text.Length > maximum || text.Length > DraftRequestCapture.MaximumTextCharacters - enteredCharacters) throw Invalid();
            _ = Utf8.GetByteCount(text); // Strict UTF8 scalar validation, no text normalization/copy.
            enteredCharacters += text.Length;
        }
    }

    public static ComposerPreservedInputReference CaptureComposerPreservedReference(
        ProfileTransferQueuedArchiveEntry entry,CancellationToken token)
    {
        if (entry.Carrier != ProfileTransferQueuedCarrier.ComposerRecovery ||
            entry.SourceSchemaVersion != ComposerPreservedInputContract.MainDocumentSchemaVersion) throw Invalid();
        ValidateEntry(entry,token:token);
        return CapturePreservedInputReference(Find(entry.Content,"preservedinput") ?? throw Invalid(),token);
    }
    internal static ComposerPreservedInputReference CapturePreservedInputReference(ProfileTransferQueuedValue node,CancellationToken token = default)
    {
        var names = Fields(NodeShape.PreservedInput);
        Shape(node,names,names);
        var schema = RequiredNumber(node,"schemaversion");
        var phase = RequiredNumber(node,"phase");
        if (schema != ComposerPreservedInputContract.ReferenceSchemaVersion || phase is < 0 or > 1)
            throw Invalid();
        var expectedIdentity = Find(node,"expectedarchiverecordidentity")!;
        var expectedRevision = Find(node,"expectedarchiverevision")!;
        var pending = Find(node,"pendingcurrentbase64")!;
        if (expectedIdentity.Kind is not (ProfileTransferQueuedValueKind.Null or ProfileTransferQueuedValueKind.Text) ||
            expectedRevision.Kind is not (ProfileTransferQueuedValueKind.Null or ProfileTransferQueuedValueKind.Integer) ||
            pending.Kind is not (ProfileTransferQueuedValueKind.Null or ProfileTransferQueuedValueKind.Text)) throw Invalid();
        var result = new ComposerPreservedInputReference((int)schema,
            RequiredText(node,"archiverecordidentity",32), RequiredText(node,"pairsha256",64),
            RequiredText(node,"originalrecoveryid",4096), RequiredNumber(node,"originalrevision"),
            expectedIdentity.Kind == ProfileTransferQueuedValueKind.Null ? null : expectedIdentity.Text,
            expectedRevision.Kind == ProfileTransferQueuedValueKind.Null ? null : expectedRevision.Number,
            (ComposerPreservedInputPhase)phase,
            pending.Kind == ProfileTransferQueuedValueKind.Null ? null : pending.Text);
        ComposerPreservedInputContract.ValidateReference(result,token);
        return result;
    }
    // Both returned formats are inert data. Neither grants a source/target,
    // archive observation, slot-token currency, CAS or provider permission.
    public static ComposerRecoveryPreservedState CaptureComposerPreservedState(
        ProfileTransferQueuedArchiveEntry entry, CancellationToken token)
    {
        if (entry.Carrier != ProfileTransferQueuedCarrier.ComposerRecovery ||
            entry.SourceSchemaVersion != ComposerPreservedInputContract.MainDocumentSchemaVersion) throw Invalid();
        ValidateEntry(entry,token:token);
        return CapturePreservedState(Find(entry.Content,"preservedinput") ?? throw Invalid(),token);
    }
    internal static bool HasManagedComposerReference(ProfileTransferQueuedArchiveEntry entry) =>
        entry.Carrier == ProfileTransferQueuedCarrier.ComposerRecovery &&
        entry.SourceSchemaVersion == ComposerPreservedInputContract.MainDocumentSchemaVersion &&
        Find(entry.Content,"preservedinput") is { Kind: ProfileTransferQueuedValueKind.Object } reference &&
        Find(reference,"schemaversion") is { Kind: ProfileTransferQueuedValueKind.Integer, Number: ComposerManagedInputReferenceContract.SchemaVersion };
    private static ComposerRecoveryPreservedState CapturePreservedState(ProfileTransferQueuedValue node,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return RequiredNumber(node,"schemaversion") switch
        {
            ComposerPreservedInputContract.ReferenceSchemaVersion => CapturePreservedInputReference(node,token),
            ComposerManagedInputReferenceContract.SchemaVersion => CaptureManagedReference(node,token),
            _ => throw Invalid()
        };
    }
    private static ComposerManagedInputReference CaptureManagedReference(ProfileTransferQueuedValue node,CancellationToken token)
    {
        Shape(node,ManagedReferenceFields,ManagedReferenceFields);
        var schema = RequiredNumber(node,"schemaversion");
        var format = RequiredNumber(node,"archiveformat");
        // Range checks precede every enum/int conversion; no truncated aliases.
        if (schema != ComposerManagedInputReferenceContract.SchemaVersion || format is < 1 or > 2) throw Invalid();
        var rawTransition = Find(node,"transition")!;
        if (rawTransition.Kind is not (ProfileTransferQueuedValueKind.Null or ProfileTransferQueuedValueKind.Object)) throw Invalid();
        var result = new ComposerManagedInputReference((int)schema,RequiredText(node,"archiverecordidentity",32),
            RequiredNumber(node,"archiverevision"),RequiredText(node,"archivepayloadsha256",64),
            (ComposerPreservedArchiveFormat)format,rawTransition.Kind == ProfileTransferQueuedValueKind.Null ? null : CaptureManagedTransition(rawTransition));
        ComposerManagedInputReferenceContract.Validate(result,token);
        return result;
    }
    private static ComposerManagedInputTransition CaptureManagedTransition(ProfileTransferQueuedValue node)
    {
        Shape(node,ManagedTransitionFields,ManagedTransitionFields);
        var intent = RequiredNumber(node,"intent");
        if (intent is < 1 or > 4) throw Invalid();
        var expectedId = Find(node,"expectedmainrecoveryid")!; TextOrNull(expectedId,4096);
        var expectedRevision = Find(node,"expectedmainrevision")!;
        if (expectedRevision.Kind is not (ProfileTransferQueuedValueKind.Null or ProfileTransferQueuedValueKind.Integer)) throw Invalid();
        var retired = Find(node,"expectedmainretired")!;
        if (retired.Kind != ProfileTransferQueuedValueKind.Boolean || retired.Number is not (0 or 1)) throw Invalid();
        var pendingVersion = Find(node,"pendingtargetcontentschemaversion")!;
        if (pendingVersion.Kind != ProfileTransferQueuedValueKind.Null &&
            (pendingVersion.Kind != ProfileTransferQueuedValueKind.Integer || pendingVersion.Number is not (1 or 2 or 3 or 4 or 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion))) throw Invalid();
        var pending = Find(node,"pendingtargetbase64")!;
        TextOrNull(pending,ComposerPreservedInputContract.MaximumPendingCurrentBase64Characters);
        var rawSlot = Find(node,"slot")!;
        ComposerPreservedInputSlotToken? slot = null;
        if (rawSlot.Kind == ProfileTransferQueuedValueKind.Object)
        {
            Shape(rawSlot,ManagedSlotFields,ManagedSlotFields);
            var ordinal = RequiredNumber(rawSlot,"slot");
            if (ordinal is not (0 or 1)) throw Invalid();
            slot = new((int)ordinal,RequiredNumber(rawSlot,"generation"),RequiredText(rawSlot,"snapshotsha256",64));
        }
        else if (rawSlot.Kind != ProfileTransferQueuedValueKind.Null) throw Invalid();
        var targetRevision = RequiredNumber(node,"targetarchiverevision");
        if (targetRevision <= 0) throw Invalid();
        return new(OperationIdentity: RequiredText(node,"operationidentity",32),Intent: (ComposerManagedInputIntent)intent,
            ExpectedMainRecoveryId: expectedId.Kind == ProfileTransferQueuedValueKind.Null ? null : expectedId.Text,
            ExpectedMainRevision: expectedRevision.Kind == ProfileTransferQueuedValueKind.Null ? null : expectedRevision.Number,
            ExpectedMainRetired: retired.Number == 1,GuardSnapshotOriginalRevision: RequiredNumber(node,"guardsnapshotoriginalrevision"),
            GuardSnapshotSha256: RequiredText(node,"guardsnapshotsha256",64),
            TargetArchivePayloadSha256: RequiredText(node,"targetarchivepayloadsha256",64),TargetArchiveRevision: targetRevision,Slot: slot,
            PendingTargetContentSchemaVersion: pendingVersion.Kind == ProfileTransferQueuedValueKind.Null ? null : (int)pendingVersion.Number,
            PendingTargetBase64: pending.Kind == ProfileTransferQueuedValueKind.Null ? null : pending.Text);
    }
    private static bool KnownQueueStatus(string value) => value is "pending" or "processing" or "review_required" or "conflict" or "paused" or "send_undo_hold" or "completed" or "cancelled";
    public static void ValidateEntry(ProfileTransferQueuedArchiveEntry entry, bool filesCatalogFrame = false, bool historicalHeadersFrame = false, bool replyWatchFrame = false, bool specialFolderPolicyFrame = false, bool graphClaimInstancesFrame = false,CancellationToken token = default, bool cleaningEvidenceFrame = false, bool frozenCleaningFrame = false, bool currentActionsFrame = false, bool stopRetentionFrame = false)
    {
        token.ThrowIfCancellationRequested();
        if(stopRetentionFrame && (filesCatalogFrame || historicalHeadersFrame || replyWatchFrame || specialFolderPolicyFrame ||
            graphClaimInstancesFrame || cleaningEvidenceFrame || frozenCleaningFrame || currentActionsFrame ||
            entry.Carrier==ProfileTransferQueuedCarrier.ComposerRecovery ||
            !StopRetentionAndVcardOriginFormat.IsSourceCatalog(entry.SourceSchemaVersion)))throw Invalid();
        if(StopRetentionAndVcardOriginFormat.IsSourceCatalog(entry.SourceSchemaVersion) &&
            entry.Carrier!=ProfileTransferQueuedCarrier.ComposerRecovery && !stopRetentionFrame)throw Invalid();
        if(currentActionsFrame && (filesCatalogFrame || historicalHeadersFrame || replyWatchFrame || specialFolderPolicyFrame ||
            graphClaimInstancesFrame || cleaningEvidenceFrame || frozenCleaningFrame ||
            entry.Carrier==ProfileTransferQueuedCarrier.ComposerRecovery ||
            !MailSubscriptionCurrentActionsFormat.IsSourceCatalog(entry.SourceSchemaVersion)))throw Invalid();
        if(MailSubscriptionCurrentActionsFormat.IsSourceCatalog(entry.SourceSchemaVersion) &&
            entry.Carrier!=ProfileTransferQueuedCarrier.ComposerRecovery && !currentActionsFrame)throw Invalid();
        if(frozenCleaningFrame && (filesCatalogFrame || historicalHeadersFrame || replyWatchFrame || specialFolderPolicyFrame ||
            graphClaimInstancesFrame || cleaningEvidenceFrame || entry.Carrier==ProfileTransferQueuedCarrier.ComposerRecovery ||
            !MailCleaningCohortStorageFormat.IsSourceCatalog(entry.SourceSchemaVersion)))throw Invalid();
        if(MailCleaningCohortStorageFormat.IsSourceCatalog(entry.SourceSchemaVersion) &&
            entry.Carrier!=ProfileTransferQueuedCarrier.ComposerRecovery && !frozenCleaningFrame)throw Invalid();
        if(cleaningEvidenceFrame && (filesCatalogFrame || historicalHeadersFrame || replyWatchFrame || specialFolderPolicyFrame ||
            graphClaimInstancesFrame || entry.Carrier==ProfileTransferQueuedCarrier.ComposerRecovery ||
            !MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(entry.SourceSchemaVersion)))throw Invalid();
        if(MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(entry.SourceSchemaVersion) &&
            entry.Carrier!=ProfileTransferQueuedCarrier.ComposerRecovery && !cleaningEvidenceFrame)throw Invalid();
        if (graphClaimInstancesFrame && (filesCatalogFrame || historicalHeadersFrame || replyWatchFrame || specialFolderPolicyFrame ||
            !ProfileTransferSqlCarrierPolicy.UsesSqlArchiveSchema6(entry.SourceSchemaVersion))) throw Invalid();
        if (specialFolderPolicyFrame && (filesCatalogFrame || historicalHeadersFrame || replyWatchFrame ||
            entry.Carrier == ProfileTransferQueuedCarrier.ComposerRecovery ||
            entry.SourceSchemaVersion != ProfileTransferSqlCarrierPolicy.SpecialFolderPolicySourceCatalog)) throw Invalid();
        if (replyWatchFrame && (filesCatalogFrame || historicalHeadersFrame ||
            entry.Carrier == ProfileTransferQueuedCarrier.ComposerRecovery ||
            entry.SourceSchemaVersion != ProfileTransferSqlCarrierPolicy.ReplyWatchSourceCatalog)) throw Invalid();
        if (historicalHeadersFrame && (filesCatalogFrame || entry.Carrier == ProfileTransferQueuedCarrier.ComposerRecovery ||
            entry.SourceSchemaVersion != ProfileTransferSqlCarrierPolicy.HistoricalHeadersSourceCatalog)) throw Invalid();
        if (filesCatalogFrame && (entry.Carrier == ProfileTransferQueuedCarrier.ComposerRecovery ||
            entry.SourceSchemaVersion != ProfileTransferSqlCarrierPolicy.FilesSearchSourceCatalog)) throw Invalid();
        if (!Enum.IsDefined(entry.Carrier) || entry.SourceName.Length is < 1 or > 4096 || entry.SourceRole.Length is < 1 or > 64 ||
            entry.PageOrdinal < 0 || entry.RowOrdinal < 0 || entry.SourceSchemaVersion < 1 || entry.Payloads.Count > 3) throw Invalid();
        var composerPayloadSchema = entry.Carrier == ProfileTransferQueuedCarrier.ComposerRecovery
            ? ComposerPayloadSchemaVersion(entry.Content,token) : 0;
        if (entry.UsesTrackedSendSyntax &&
            (entry.Carrier == ProfileTransferQueuedCarrier.ComposerRecovery
                ? composerPayloadSchema is not (5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion)
                : !(stopRetentionFrame && StopRetentionAndVcardOriginFormat.IsSourceCatalog(entry.SourceSchemaVersion) || currentActionsFrame && MailSubscriptionCurrentActionsFormat.IsSourceCatalog(entry.SourceSchemaVersion) || frozenCleaningFrame && MailCleaningCohortStorageFormat.IsSourceCatalog(entry.SourceSchemaVersion) || cleaningEvidenceFrame && MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(entry.SourceSchemaVersion) || ProfileTransferSqlCarrierPolicy.UsesSqlArchiveSchema6(entry.SourceSchemaVersion)))) throw Invalid();
        ValidateTree(entry.Content,0,new Counter { MaximumText =
            entry.Carrier == ProfileTransferQueuedCarrier.ComposerRecovery &&
            entry.SourceSchemaVersion == ComposerPreservedInputContract.MainDocumentSchemaVersion
                ? MaximumComposerUtf8Bytes : MaximumWireBytes });
        if (entry.Carrier == ProfileTransferQueuedCarrier.ComposerRecovery)
        {
            if (!IsComposerSource(entry.SourceName,entry.SourceRole) || !ComposerPreservedInputContract.IsSupportedDocumentSchemaVersion(entry.SourceSchemaVersion) ||
                (composerPayloadSchema is 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion) != entry.UsesTrackedSendSyntax || entry.SourceRowId is not null || entry.PageOrdinal != 0 || entry.RowOrdinal != 0) throw Invalid();
            ValidateParsedObject(NodeShape.Composer,entry.Content,new HashSet<string>(),token);
            if (RequiredNumber(entry.Content,"schemaversion") != entry.SourceSchemaVersion) throw Invalid();
            var present = new List<byte>(3);
            foreach (var (name,slot) in new[] {("preparedsend",(byte)1),("prepareddraft",(byte)2),("preparedscheduledsend",(byte)3)})
            {
                var node = Find(entry.Content,name);
                if (node is null || node.Kind == ProfileTransferQueuedValueKind.Null) continue;
                present.Add(slot);
                var operation = slot == 1 ? node : Find(node,"operation") ?? throw Invalid();
                if (slot == 2) { Shape(node,["operation","draftfolderid"],["operation","draftfolderid"]); RequiredText(node,"draftfolderid"); }
                if (slot == 3) { Shape(node,["operation","phase"],["operation","phase"]); if (RequiredNumber(node,"phase") is < 0 or > 1) throw Invalid(); }
                var allowed = Fields(NodeShape.Operation).Where(x => x is not ("serializedpayload" or "lasterror" or "undopresentationgeneration")).Concat(["diagnosticpresence","diagnosticdetailsomitted","authorityfieldsomitted","authorityfieldpolicycount"]).ToArray();
                Shape(operation,allowed,["id","kind","accountid","createdat","diagnosticpresence","diagnosticdetailsomitted","authorityfieldsomitted","authorityfieldpolicycount"]);
                RequiredText(operation,"id"); RequiredText(operation,"accountid"); ValidateOperationMetadata(operation,true);
                var payload = entry.Payloads.SingleOrDefault(x => x.Slot == slot)?.Payload ?? throw Invalid();
                if ((long)payload.Kind != RequiredNumber(operation,"kind") || (slot == 2 ? payload.Kind != ProfileTransferQueuedKind.SaveDraft : payload.Kind != ProfileTransferQueuedKind.Send)) throw Invalid();
                var identity = Find(operation,"creationidentity");
                ValidatePayload(payload,identity is null || identity.Kind == ProfileTransferQueuedValueKind.Null ? null : RequiredText(identity,"providerkind",64),entry.UsesTrackedSendSyntax);
                ValidateTrackedOperationId(payload,RequiredText(operation,"id"));
                if ((composerPayloadSchema is 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion) && (slot is 1 or 3) &&
                    (payload.Family == ProfileTransferQueuedFamily.TrackedSend) != (Find(entry.Content,"trackrepliesforpreparedsend")?.Number == 1)) throw Invalid();
                if (payload.Family == ProfileTransferQueuedFamily.TrackedSend &&
                    RequiredText(payload.Content,"correlationid",32) != RequiredText(entry.Content,"recoveryid",32)) throw Invalid();
                ValidateTree(payload.Content,0,new Counter());
            }
            if (!entry.Payloads.Select(p => p.Slot).SequenceEqual(present)) throw Invalid();
        }
        else
        {
            var specification = SqlSpecification(entry.Carrier,entry.SourceSchemaVersion);
            if ((stopRetentionFrame ? !StopRetentionAndVcardOriginFormat.IsSourceCatalog(entry.SourceSchemaVersion) : currentActionsFrame ? !MailSubscriptionCurrentActionsFormat.IsSourceCatalog(entry.SourceSchemaVersion) : frozenCleaningFrame ? !MailCleaningCohortStorageFormat.IsSourceCatalog(entry.SourceSchemaVersion) : cleaningEvidenceFrame ? !MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(entry.SourceSchemaVersion) : graphClaimInstancesFrame ? !ProfileTransferSqlCarrierPolicy.UsesSqlArchiveSchema6(entry.SourceSchemaVersion) : specialFolderPolicyFrame ? entry.SourceSchemaVersion != ProfileTransferSqlCarrierPolicy.SpecialFolderPolicySourceCatalog : replyWatchFrame ? entry.SourceSchemaVersion != ProfileTransferSqlCarrierPolicy.ReplyWatchSourceCatalog : historicalHeadersFrame ? entry.SourceSchemaVersion != ProfileTransferSqlCarrierPolicy.HistoricalHeadersSourceCatalog : filesCatalogFrame ? entry.SourceSchemaVersion != ProfileTransferSqlCarrierPolicy.FilesSearchSourceCatalog : entry.SourceSchemaVersion is < 94 or > 100) || entry.SourceName != specification.Table || entry.SourceRole != "Current" ||
                ((entry.Carrier is ProfileTransferQueuedCarrier.OperationQueue or ProfileTransferQueuedCarrier.MessageLocations) != entry.SourceRowId.HasValue)) throw Invalid();
            Shape(entry.Content,specification.Output,specification.Output);
            if(entry.Carrier==ProfileTransferQueuedCarrier.OperationQueue && entry.SourceSchemaVersion is 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog &&
                RequiredNumber(entry.Content,"rules_origin_format") is not (0 or 4))throw Invalid();
            foreach (var field in entry.Content.Fields)
            {
                if (field.Name is "diagnosticdetailsomitted" or "requestfingerprintomitted" or "authorityfieldsomitted" or "hadsourcereplaylease")
                {
                    if (field.Value.Kind != ProfileTransferQueuedValueKind.Boolean || (field.Name is "requestfingerprintomitted" or "authorityfieldsomitted") && field.Value.Number != 1) throw Invalid();
                    continue;
                }
                if (field.Name is "diagnosticpresence" or "requestfingerprintpresence")
                { if (field.Value.Kind != ProfileTransferQueuedValueKind.Integer || field.Value.Number is < 1 or > 3) throw Invalid(); continue; }
                if (field.Name == "authorityfieldpolicycount")
                { if (field.Value.Kind != ProfileTransferQueuedValueKind.Integer || field.Value.Number != specification.Columns.Count(x => x.Action == SqlFieldAction.ExcludedAuthority)) throw Invalid(); continue; }
                var sourceName = field.Name switch { "was_current_observation" => "is_current", "asset_reference" => "storage_key", _ => field.Name };
                var source = specification.Columns.SingleOrDefault(x => x.Name == sourceName) ?? throw Invalid();
                if (field.Value.Kind == ProfileTransferQueuedValueKind.Null)
                { if (field.Name == "asset_reference") throw Invalid(); continue; }
                if (source.DeclaredType == "integer" ? field.Value.Kind != ProfileTransferQueuedValueKind.Integer :
                    source.DeclaredType != "text" || field.Value.Kind != ProfileTransferQueuedValueKind.Text || field.Value.Text!.Length > 65536) throw Invalid();
                if (field.Name == "asset_reference" && (field.Value.Text!.Length == 0 || field.Value.Text.Length > 4096)) throw Invalid();
            }
            if (entry.Carrier == ProfileTransferQueuedCarrier.ReviewDecisions)
            {
                var operationKind = RequiredText(entry.Content,"operation_kind",64);
                if (!Enum.TryParse<ProfileTransferQueuedKind>(operationKind,false,out var reviewKind) || !Enum.IsDefined(reviewKind) || reviewKind.ToString() != operationKind ||
                    RequiredText(entry.Content,"decision",64) != "UserRetry") throw Invalid();
            }
            if (entry.Carrier == ProfileTransferQueuedCarrier.DraftPublications)
            {
                var state = RequiredText(entry.Content,"state",64);
                if (!Enum.TryParse<DraftPublicationObservationKind>(state,false,out var publicationState) || !Enum.IsDefined(publicationState) ||
                    publicationState == DraftPublicationObservationKind.Unknown || publicationState.ToString() != state) throw Invalid();
                if (Find(entry.Content,"hold_reason") is { Kind: not ProfileTransferQueuedValueKind.Null } reason)
                {
                    if (reason.Kind != ProfileTransferQueuedValueKind.Text || !Enum.TryParse<DraftPublicationReason>(reason.Text,false,out var knownReason) ||
                        !Enum.IsDefined(knownReason) || knownReason.ToString() != reason.Text) throw Invalid();
                }
            }
            if (entry.Carrier == ProfileTransferQueuedCarrier.OperationQueue)
            {
                if(currentActionsFrame)RequireHistoricalSubscriptionQueueOrigin(entry);
                if (!KnownQueueStatus(RequiredText(entry.Content,"status",64))) throw Invalid();
                if (entry.Payloads.Count != 1 || entry.Payloads[0].Slot != 0) throw Invalid();
                var kindText = RequiredText(entry.Content,"kind",64);
                if (!Enum.TryParse<ProfileTransferQueuedKind>(kindText,false,out var kind) || !Enum.IsDefined(kind) || kind.ToString() != kindText || entry.Payloads[0].Payload.Kind != kind) throw Invalid();
                var provider = Find(entry.Content,"creation_provider_kind");
                ValidatePayload(entry.Payloads[0].Payload,provider?.Kind == ProfileTransferQueuedValueKind.Text ? provider.Text : null,entry.UsesTrackedSendSyntax);
                ValidateTrackedOperationId(entry.Payloads[0].Payload,RequiredText(entry.Content,"id"));
                ValidateTree(entry.Payloads[0].Payload.Content,0,new Counter());
                if (RequiredNumber(entry.Content,"diagnosticpresence") is < 1 or > 3 || Find(entry.Content,"diagnosticdetailsomitted")?.Kind != ProfileTransferQueuedValueKind.Boolean ||
                    Find(entry.Content,"diagnosticdetailsomitted")!.Number != (RequiredNumber(entry.Content,"diagnosticpresence") >= 2 ? 1 : 0)) throw Invalid();
            }
            else if (entry.Payloads.Count != 0) throw Invalid();
        }
    }
    private sealed class Counter { internal int Nodes; internal long Bytes,Text; internal int MaximumText = MaximumWireBytes; }
    private static void ValidateTree(ProfileTransferQueuedValue value,int depth,Counter count)
    {
        if (depth > MaximumDepth || ++count.Nodes > MaximumNodes || !Enum.IsDefined(value.Kind)) throw Invalid();
        if (value.Kind == ProfileTransferQueuedValueKind.Text)
        { if (value.Text is null || value.Text.Length > count.MaximumText) throw Invalid(); count.Text += value.Text.Length; }
        if (value.Kind == ProfileTransferQueuedValueKind.Bytes) count.Bytes += value.Bytes.Length;
        if (count.Text > count.MaximumText || count.Bytes > ProfileTransferQueuedProjection.MaximumBytes) throw Invalid();
        if (value.Kind == ProfileTransferQueuedValueKind.Boolean && value.Number is not (0 or 1)) throw Invalid();
        string? previous = null;
        foreach (var field in value.Fields)
        {
            if (field.Name.Length is < 1 or > 128 || previous is not null && StringComparer.Ordinal.Compare(previous,field.Name) >= 0) throw Invalid();
            previous = field.Name; ValidateTree(field.Value,depth+1,count);
        }
        foreach (var item in value.Items) ValidateTree(item,depth+1,count);
    }
    internal static bool IsSubscriptionQueueOperationBinding(string name) => name is
        "subscription_read_operation_id" or "subscription_move_operation_id" or "subscription_required_read_operation_id";

    // Called only for the actual source122 native row, before the existing
    // payload parser. A temporary source DATA value reuses the original pure
    // origin grammar; imported portable history never reconstructs this value.
    public static SubscriptionQueueOriginShape RequireSourceSubscriptionQueueOrigin(IReadOnlyList<ProfileTransferQueuedField> sourceFields,
        string operationId,ProfileTransferQueuedKind kind,long rulesOriginFormat)
    {
        var columns=MailSubscriptionCurrentActionsTransferFormat.QueueOriginColumns;
        if(sourceFields.Count!=columns.Count)throw Invalid();
        for(var index=0;index<columns.Count;index++)
            if(sourceFields[index].Name!=columns[index].Name)throw Invalid();
        if(sourceFields.All(field=>field.Value.Kind==ProfileTransferQueuedValueKind.Null))return default;
        ProfileTransferQueuedValue Cell(int index)=>sourceFields[index].Value;
        string Text(int index,int maximum)
        {
            var value=Cell(index);
            if(value.Kind!=ProfileTransferQueuedValueKind.Text || value.Text!.Length>maximum)throw Invalid();
            return value.Text!;
        }
        string? OptionalText(int index,int maximum)=>Cell(index).Kind==ProfileTransferQueuedValueKind.Null?null:Text(index,maximum);
        long Number(int index)=>Cell(index).Kind==ProfileTransferQueuedValueKind.Integer?Cell(index).Number:throw Invalid();
        var format=Number(0);var ordinal=Number(3);var actions=Number(4);var legText=Text(5,4);
        if(format!=MailSubscriptionCurrentActionsFormat.RowActionFormat || ordinal<0 || actions is <1 or >3 ||
            rulesOriginFormat!=0 || !Enum.TryParse<MailSubscriptionCurrentActionLeg>(legText,false,out var leg) ||
            !Enum.IsDefined(leg) || leg.ToString()!=legText ||
            !Enum.TryParse<MessageOperationKind>(kind.ToString(),false,out var operationKind))throw Invalid();
        var observed=new MailSubscriptionCurrentActionQueueOrigin((int)format,Text(1,32),Text(2,32),ordinal,
            (MailSubscriptionCurrentActions)actions,leg,OptionalText(6,MailSubscriptionCurrentActionsFormat.ReadOperationIdCharacters),
            OptionalText(7,MailSubscriptionCurrentActionsFormat.ReadOperationIdCharacters),
            OptionalText(8,MailSubscriptionCurrentActionsFormat.ReadOperationIdCharacters));
        if(!MailSubscriptionCurrentActionsFormat.IsQueueOrigin(observed,operationId,operationKind))throw Invalid();
        var mask=(byte)((observed.ReadOperationId is null?0:1)|(observed.MoveOperationId is null?0:2)|
            (observed.RequiredReadOperationId is null?0:4));
        return new(true,observed.Actions,observed.Leg,mask);
    }

    // Semantic comparison DATA only. This public value cannot issue the opaque
    // private Data owner/row context used to inspect an already-omitted row.
    public readonly record struct SubscriptionQueueOriginShape(bool HasOrigin,
        MailSubscriptionCurrentActions Actions,MailSubscriptionCurrentActionLeg? Leg,byte BindingPresence);
    public static bool IsSubscriptionQueueOriginShape(SubscriptionQueueOriginShape value)
    {
        if(!value.HasOrigin)return value==default;
        if(!MailSubscriptionCurrentActionsFormat.IsActions(value.Actions) || value.Leg is not { } leg ||
            !Enum.IsDefined(leg) || (leg==MailSubscriptionCurrentActionLeg.Read
                ? !MailSubscriptionCurrentActionsFormat.HasRead(value.Actions) : !MailSubscriptionCurrentActionsFormat.HasMove(value.Actions)))return false;
        var mask=(MailSubscriptionCurrentActionsFormat.HasRead(value.Actions)?1:0)|
            (MailSubscriptionCurrentActionsFormat.HasMove(value.Actions)?2:0)|
            (leg==MailSubscriptionCurrentActionLeg.Move && MailSubscriptionCurrentActionsFormat.HasRead(value.Actions)?4:0);
        return value.BindingPresence==mask;
    }

    public static void RequireOmittedSubscriptionQueueOrigin(IReadOnlyList<ProfileTransferQueuedField> sourceFields,
        ProfileTransferQueuedKind kind,long rulesOriginFormat,SubscriptionQueueOriginShape retained)
    {
        var columns=MailSubscriptionCurrentActionsTransferFormat.QueueOriginColumns;
        if(sourceFields.Count!=columns.Count || !IsSubscriptionQueueOriginShape(retained) ||
            retained.HasOrigin && rulesOriginFormat!=0)throw Invalid();
        byte mask=0;
        for(var index=0;index<columns.Count;index++)
        {
            if(sourceFields[index].Name!=columns[index].Name)throw Invalid();
            if(index<6)continue;
            var value=sourceFields[index].Value;
            if(value.Kind==ProfileTransferQueuedValueKind.Null)continue;
            if(value.Kind!=ProfileTransferQueuedValueKind.Text || value.Text!="\0")throw Invalid();
            mask|=(byte)(1<<(index-6));
        }
        var content=ProfileTransferQueuedValue.Object(sourceFields.Take(6).ToArray());
        var actual=RequireHistoricalSubscriptionQueueOrigin(content,kind.ToString());
        if(actual!=retained || mask!=retained.BindingPresence)throw Invalid();
    }

    private static void RequireHistoricalSubscriptionQueueOrigin(ProfileTransferQueuedArchiveEntry entry) =>
        _=RequireHistoricalSubscriptionQueueOrigin(entry.Content,RequiredText(entry.Content,"kind",64));
    private static SubscriptionQueueOriginShape RequireHistoricalSubscriptionQueueOrigin(ProfileTransferQueuedValue content,string kind)
    {
        var columns=MailSubscriptionCurrentActionsTransferFormat.QueueOriginColumns;
        var historical=columns.Where(column=>!IsSubscriptionQueueOperationBinding(column.Name));
        if(historical.All(column=>Find(content,column.Name)?.Kind==ProfileTransferQueuedValueKind.Null))return default;
        // Historical parent/child IDs are inert text under the existing route
        // policy. Do not rebuild
        // an active origin or infer a Read prerequisite from a queue status.
        if(RequiredNumber(content,"subscription_action_format")!=MailSubscriptionCurrentActionsFormat.RowActionFormat ||
            RequiredNumber(content,"subscription_member_ordinal")<0 ||
            (Find(content,"rules_origin_format") is { } rules &&
                (rules.Kind!=ProfileTransferQueuedValueKind.Integer || rules.Number!=0)))throw Invalid();
        if(!MailCleaningCohortStorageFormat.IsCanonicalId(RequiredText(content,"subscription_cohort_id",32)) ||
            !MailCleaningCohortStorageFormat.IsCanonicalId(RequiredText(content,"subscription_batch_id",32)))throw Invalid();
        var actionsNumber=RequiredNumber(content,"subscription_requested_actions");
        if(actionsNumber is <1 or >3)throw Invalid();
        var actions=(MailSubscriptionCurrentActions)actionsNumber;
        if(!MailSubscriptionCurrentActionsFormat.IsActions(actions))throw Invalid();
        var leg=RequiredText(content,"subscription_action_leg",4);
        if(leg==nameof(MailSubscriptionCurrentActionLeg.Read)
            ? !MailSubscriptionCurrentActionsFormat.HasRead(actions) || kind!=nameof(MessageOperationKind.MarkRead)
            : leg!=nameof(MailSubscriptionCurrentActionLeg.Move) || !MailSubscriptionCurrentActionsFormat.HasMove(actions) ||
                kind is not (nameof(MessageOperationKind.Move) or nameof(MessageOperationKind.Archive) or nameof(MessageOperationKind.Delete)))throw Invalid();
        var selectedLeg=leg==nameof(MailSubscriptionCurrentActionLeg.Read)?MailSubscriptionCurrentActionLeg.Read:MailSubscriptionCurrentActionLeg.Move;
        var mask=(byte)((MailSubscriptionCurrentActionsFormat.HasRead(actions)?1:0)|
            (MailSubscriptionCurrentActionsFormat.HasMove(actions)?2:0)|
            (selectedLeg==MailSubscriptionCurrentActionLeg.Move && MailSubscriptionCurrentActionsFormat.HasRead(actions)?4:0));
        return new(true,actions,selectedLeg,mask);
    }

    public enum SqlFieldAction { Historical, Payload, Diagnostic, ExcludedAuthority, SourceFingerprint, AssetReference, HistoricalCurrent }
    public sealed record SqlColumnSpecification(string Name,SqlFieldAction Action,string DeclaredType);
    public sealed record SqlTableSpecification(string Table,string[] Input,string[] Output,SqlColumnSpecification[] Columns);
    public static SqlTableSpecification SqlSpecification(ProfileTransferQueuedCarrier carrier,int? sourceCatalog)
    {
        var old=SqlSpecification(carrier);
        if(carrier!=ProfileTransferQueuedCarrier.OperationQueue || sourceCatalog is not (119 or
            MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or
            MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog))return old;
        var rules=new SqlColumnSpecification("rules_origin_format",SqlFieldAction.Historical,"integer");
        var previous=new SqlTableSpecification(old.Table,old.Input.Append(rules.Name).ToArray(),
            old.Output.Append(rules.Name).ToArray(),old.Columns.Append(rules).ToArray());
        if(!MailSubscriptionCurrentActionsFormat.IsSourceCatalog(sourceCatalog) &&
            !StopRetentionAndVcardOriginFormat.IsSourceCatalog(sourceCatalog))return previous;
        // One actual source122 column owner; portable history excludes the
        // operation bindings, while retaining the leg/parent/child coordinates.
        var origin=MailSubscriptionCurrentActionsTransferFormat.QueueOriginColumns.Select(column=>
            new SqlColumnSpecification(column.Name,IsSubscriptionQueueOperationBinding(column.Name)
                ? SqlFieldAction.ExcludedAuthority : SqlFieldAction.Historical,column.DeclaredType)).ToArray();
        return new(previous.Table,previous.Input.Concat(origin.Select(column=>column.Name)).ToArray(),
            previous.Output.Concat(origin.Where(column=>column.Action!=SqlFieldAction.ExcludedAuthority).Select(column=>column.Name)).ToArray(),
            previous.Columns.Concat(origin).ToArray());
    }
    public static SqlTableSpecification SqlSpecification(ProfileTransferQueuedCarrier carrier) => carrier switch
    {
        ProfileTransferQueuedCarrier.OperationQueue => new(
            "operation_queue",
            [
                "id","kind","account_id","message_id",
                "created_at_utc","payload","attempt_count","last_attempt_at_utc",
                "last_error","status","available_at_utc","lease_owner",
                "lease_expires_at_utc","undo_presentation_generation","review_generation","original_available_at_utc",
                "creation_incarnation_id","creation_provider_kind","creation_primary_address","creation_principal_issuer",
                "creation_principal_subject","creation_principal_tenant_id","creation_imap_writer_generation","creation_imap_authority_digest",
                "undo_window_seconds"
            ],
            [
                "id","kind","account_id","message_id",
                "created_at_utc","attempt_count","last_attempt_at_utc","diagnosticpresence",
                "diagnosticdetailsomitted","status","available_at_utc","lease_expires_at_utc",
                "review_generation","original_available_at_utc","creation_provider_kind","creation_primary_address",
                "undo_window_seconds","hadsourcereplaylease","authorityfieldsomitted","authorityfieldpolicycount"
            ],
            [
                new("id",SqlFieldAction.Historical,"text"),
                new("kind",SqlFieldAction.Historical,"text"),
                new("account_id",SqlFieldAction.Historical,"text"),
                new("message_id",SqlFieldAction.Historical,"text"),
                new("created_at_utc",SqlFieldAction.Historical,"text"),
                new("payload",SqlFieldAction.Payload,"text"),
                new("attempt_count",SqlFieldAction.Historical,"integer"),
                new("last_attempt_at_utc",SqlFieldAction.Historical,"text"),
                new("last_error",SqlFieldAction.Diagnostic,"text"),
                new("status",SqlFieldAction.Historical,"text"),
                new("available_at_utc",SqlFieldAction.Historical,"text"),
                new("lease_owner",SqlFieldAction.ExcludedAuthority,"text"),
                new("lease_expires_at_utc",SqlFieldAction.Historical,"text"),
                new("undo_presentation_generation",SqlFieldAction.ExcludedAuthority,"text"),
                new("review_generation",SqlFieldAction.Historical,"integer"),
                new("original_available_at_utc",SqlFieldAction.Historical,"text"),
                new("creation_incarnation_id",SqlFieldAction.ExcludedAuthority,"text"),
                new("creation_provider_kind",SqlFieldAction.Historical,"text"),
                new("creation_primary_address",SqlFieldAction.Historical,"text"),
                new("creation_principal_issuer",SqlFieldAction.ExcludedAuthority,"text"),
                new("creation_principal_subject",SqlFieldAction.ExcludedAuthority,"text"),
                new("creation_principal_tenant_id",SqlFieldAction.ExcludedAuthority,"text"),
                new("creation_imap_writer_generation",SqlFieldAction.ExcludedAuthority,"text"),
                new("creation_imap_authority_digest",SqlFieldAction.ExcludedAuthority,"text"),
                new("undo_window_seconds",SqlFieldAction.Historical,"integer")
            ]),
        ProfileTransferQueuedCarrier.ReviewDecisions => new(
            "operation_review_decisions",
            [
                "operation_id","review_generation","account_id","operation_kind",
                "decision","decided_at_utc","observed_last_attempt_at_utc"
            ],
            [
                "operation_id","review_generation","account_id","operation_kind",
                "decision","decided_at_utc","observed_last_attempt_at_utc"
            ],
            [
                new("operation_id",SqlFieldAction.Historical,"text"),
                new("review_generation",SqlFieldAction.Historical,"integer"),
                new("account_id",SqlFieldAction.Historical,"text"),
                new("operation_kind",SqlFieldAction.Historical,"text"),
                new("decision",SqlFieldAction.Historical,"text"),
                new("decided_at_utc",SqlFieldAction.Historical,"text"),
                new("observed_last_attempt_at_utc",SqlFieldAction.Historical,"text")
            ]),
        ProfileTransferQueuedCarrier.ScheduledInstances => new(
            "queue_scheduled_row_instances",
            [
                "id","instance_token"
            ],
            [
                "id","authorityfieldsomitted","authorityfieldpolicycount"
            ],
            [
                new("id",SqlFieldAction.Historical,"text"),
                new("instance_token",SqlFieldAction.ExcludedAuthority,"blob")
            ]),
        ProfileTransferQueuedCarrier.DraftPublications => new(
            "draft_publications",
            [
                "operation_id","publication_token","message_id","account_id",
                "folder_id","request_version","request_sha256","serialized_payload_bytes",
                "account_provider_kind","account_primary_address","account_is_enabled","drafts_provider_path",
                "created_at","available_at","attachment_count","prepared_at_utc",
                "is_current","state","terminal_at_utc","hold_reason",
                "creation_binding_version","creation_identity_sha256"
            ],
            [
                "operation_id","message_id","account_id","folder_id",
                "request_version","requestfingerprintomitted","requestfingerprintpresence","serialized_payload_bytes",
                "account_provider_kind","account_primary_address","account_is_enabled","drafts_provider_path",
                "created_at","available_at","attachment_count","prepared_at_utc",
                "was_current_observation","state","terminal_at_utc","hold_reason",
                "creation_binding_version","authorityfieldsomitted","authorityfieldpolicycount"
            ],
            [
                new("operation_id",SqlFieldAction.Historical,"text"),
                new("publication_token",SqlFieldAction.ExcludedAuthority,"text"),
                new("message_id",SqlFieldAction.Historical,"text"),
                new("account_id",SqlFieldAction.Historical,"text"),
                new("folder_id",SqlFieldAction.Historical,"text"),
                new("request_version",SqlFieldAction.Historical,"integer"),
                new("request_sha256",SqlFieldAction.SourceFingerprint,"text"),
                new("serialized_payload_bytes",SqlFieldAction.Historical,"integer"),
                new("account_provider_kind",SqlFieldAction.Historical,"text"),
                new("account_primary_address",SqlFieldAction.Historical,"text"),
                new("account_is_enabled",SqlFieldAction.Historical,"integer"),
                new("drafts_provider_path",SqlFieldAction.Historical,"text"),
                new("created_at",SqlFieldAction.Historical,"text"),
                new("available_at",SqlFieldAction.Historical,"text"),
                new("attachment_count",SqlFieldAction.Historical,"integer"),
                new("prepared_at_utc",SqlFieldAction.Historical,"text"),
                new("is_current",SqlFieldAction.HistoricalCurrent,"integer"),
                new("state",SqlFieldAction.Historical,"text"),
                new("terminal_at_utc",SqlFieldAction.Historical,"text"),
                new("hold_reason",SqlFieldAction.Historical,"text"),
                new("creation_binding_version",SqlFieldAction.Historical,"integer"),
                new("creation_identity_sha256",SqlFieldAction.ExcludedAuthority,"text")
            ]),
        ProfileTransferQueuedCarrier.DraftCancellations => new(
            "draft_preparation_cancellations",
            [
                "operation_id","message_id","account_id","folder_id",
                "request_version","request_sha256","serialized_payload_bytes","drafts_provider_path",
                "attachment_count","created_at","available_at","cancelled_at_utc",
                "creation_binding_version","creation_identity_sha256"
            ],
            [
                "operation_id","message_id","account_id","folder_id",
                "request_version","requestfingerprintomitted","requestfingerprintpresence","serialized_payload_bytes",
                "drafts_provider_path","attachment_count","created_at","available_at",
                "cancelled_at_utc","creation_binding_version","authorityfieldsomitted","authorityfieldpolicycount"
            ],
            [
                new("operation_id",SqlFieldAction.Historical,"text"),
                new("message_id",SqlFieldAction.Historical,"text"),
                new("account_id",SqlFieldAction.Historical,"text"),
                new("folder_id",SqlFieldAction.Historical,"text"),
                new("request_version",SqlFieldAction.Historical,"integer"),
                new("request_sha256",SqlFieldAction.SourceFingerprint,"text"),
                new("serialized_payload_bytes",SqlFieldAction.Historical,"integer"),
                new("drafts_provider_path",SqlFieldAction.Historical,"text"),
                new("attachment_count",SqlFieldAction.Historical,"integer"),
                new("created_at",SqlFieldAction.Historical,"text"),
                new("available_at",SqlFieldAction.Historical,"text"),
                new("cancelled_at_utc",SqlFieldAction.Historical,"text"),
                new("creation_binding_version",SqlFieldAction.Historical,"integer"),
                new("creation_identity_sha256",SqlFieldAction.ExcludedAuthority,"text")
            ]),
        ProfileTransferQueuedCarrier.DraftBlobReferences => new(
            "draft_publication_blobs",
            [
                "operation_id","ordinal","storage_key","attachment_id",
                "file_name","content_type","plaintext_length","sha256"
            ],
            [
                "operation_id","ordinal","asset_reference","attachment_id",
                "file_name","content_type","plaintext_length","sha256"
            ],
            [
                new("operation_id",SqlFieldAction.Historical,"text"),
                new("ordinal",SqlFieldAction.Historical,"integer"),
                new("storage_key",SqlFieldAction.AssetReference,"text"),
                new("attachment_id",SqlFieldAction.Historical,"text"),
                new("file_name",SqlFieldAction.Historical,"text"),
                new("content_type",SqlFieldAction.Historical,"text"),
                new("plaintext_length",SqlFieldAction.Historical,"integer"),
                new("sha256",SqlFieldAction.Historical,"text")
            ]),
        ProfileTransferQueuedCarrier.MessageLocations => new(
            "provider_message_locations",
            [
                "account_id","message_id","folder_provider_path","provider_message_id",
                "uid_validity","pending_operation_id","pending_destination_path"
            ],
            [
                "account_id","message_id","folder_provider_path","provider_message_id",
                "uid_validity","pending_operation_id","pending_destination_path"
            ],
            [
                new("account_id",SqlFieldAction.Historical,"text"),
                new("message_id",SqlFieldAction.Historical,"text"),
                new("folder_provider_path",SqlFieldAction.Historical,"text"),
                new("provider_message_id",SqlFieldAction.Historical,"text"),
                new("uid_validity",SqlFieldAction.Historical,"integer"),
                new("pending_operation_id",SqlFieldAction.Historical,"text"),
                new("pending_destination_path",SqlFieldAction.Historical,"text")
            ]),
        _ => throw Invalid()
    };
}
