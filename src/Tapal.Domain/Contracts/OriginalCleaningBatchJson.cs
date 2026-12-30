// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Innvt.Framework.Core.Serialization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>One original Cleaning generated JSON metadata owner. It preserves
/// the caller's exact options; no reflection fallback or publication grant.</summary>
public static class OriginalCleaningBatchJson
{
    private static readonly ConditionalWeakTable<JsonSerializerOptions, MetadataViews> Contexts = new();

    private sealed class MetadataViews
    {
        internal JsonSerializerOptions Legacy { get; }
        internal JsonSerializerOptions Linked { get; }
        internal JsonSerializerOptions CurrentActions { get; }
        internal MetadataViews(JsonSerializerOptions source)
        {
            // Modify only our owned clones, through the BCL generated resolver
            // modifier before configuration. A context's bound Options are
            // read-only; caller/global metadata is never modified in place.
            Legacy = new(source)
            {
                TypeInfoResolver = OriginalCleaningBatchJsonContext.Default.WithAddedModifier(static info =>
                {
                    RemoveOperationalProperties(info, includeLinked: false);
                })
            };
            Linked = new(source)
            {
                TypeInfoResolver = OriginalCleaningBatchJsonContext.Default.WithAddedModifier(static info =>
                    RemoveOperationalProperties(info, includeLinked: true))
            };
            CurrentActions = new(source)
            {
                TypeInfoResolver = OriginalCleaningBatchJsonContext.Default.WithAddedModifier(static info =>
                {
                    // These existing transient operands are persisted ONLY by
                    // the new graph. Tighten their required presence in this
                    // view, not old documents or ordinary API defaults.
                    if (info.Type == typeof(MessageStateEffectRequest) ||
                        info.Type == typeof(ExplicitMessageStateSource) ||
                        info.Type == typeof(OriginalMailingListCleaningScope))
                        foreach (var property in info.Properties) property.IsRequired = true;
                    if (info.Type == typeof(RemoteMessageLocation))
                        foreach (var property in info.Properties)
                            if (property.Name != (info.Options.PropertyNamingPolicy?.ConvertName(nameof(RemoteMessageLocation.UidValidity)) ??
                                nameof(RemoteMessageLocation.UidValidity))) property.IsRequired = true;
                })
            };
            Legacy.MakeReadOnly(); Linked.MakeReadOnly(); CurrentActions.MakeReadOnly();
        }

        private static void RemoveOperationalProperties(JsonTypeInfo info, bool includeLinked)
        {
            if (info.Type != typeof(CleaningOperationBatchActiveIntent) &&
                info.Type != typeof(CleaningOperationBatchRecord)) return;
            string Name(string value) => info.Options.PropertyNamingPolicy?.ConvertName(value) ?? value;
            for (var at = info.Properties.Count - 1; at >= 0; at--)
                if ((!includeLinked && info.Properties[at].Name == Name(nameof(CleaningOperationBatchRecord.CohortLink))) ||
                    info.Properties[at].Name == Name(nameof(CleaningOperationBatchRecord.CurrentActionsReceipt)) ||
                    info.Properties[at].Name == Name(nameof(CleaningOperationBatchActiveIntent.CurrentActionsPlan)))
                    info.Properties.RemoveAt(at);
        }
    }

    public static JsonSerializerOptions CreateHistoryOptions() => new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
    public static JsonSerializerOptions CreateIntentOptions() => new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static JsonTypeInfo<T> TypeInfo<T>(JsonSerializerOptions options) =>
        TryTypeInfo(typeof(T), options) as JsonTypeInfo<T> ??
            throw new InvalidOperationException($"No generated JSON contract exists for {typeof(T)}.");

    public static JsonTypeInfo<T> LinkedTypeInfo<T>(JsonSerializerOptions options) =>
        TryTypeInfo(typeof(T),options,includeLinked:true) as JsonTypeInfo<T> ??
            throw new InvalidOperationException($"No generated JSON contract exists for {typeof(T)}.");

    public static JsonTypeInfo<T> CurrentActionsTypeInfo<T>(JsonSerializerOptions options) =>
        TryTypeInfo(typeof(T), options, includeCurrentActions: true) as JsonTypeInfo<T> ??
            throw new InvalidOperationException($"No generated JSON contract exists for {typeof(T)}.");

    public static JsonTypeInfo<T> TypeInfoForValue<T>(T value,JsonSerializerOptions options) =>
        value is CleaningOperationBatchActiveIntentDocument { SchemaVersion: MailSubscriptionCurrentActionsFormat.IntentSchema } ||
        value is CleaningOperationBatchDocument { SchemaVersion: MailSubscriptionCurrentActionsFormat.HistorySchema }
            ? CurrentActionsTypeInfo<T>(options) :
        value is CleaningOperationBatchActiveIntentDocument { SchemaVersion: Tapal.Core.Domain.MailCleaningCohortStorageFormat.LinkedIntentSchema } ||
        value is CleaningOperationBatchDocument { SchemaVersion: Tapal.Core.Domain.MailCleaningCohortStorageFormat.LinkedHistorySchema }
            ? LinkedTypeInfo<T>(options) : TypeInfo<T>(options);

    /// <summary>Synchronous bounded raw-schema selection only, before typed
    /// binding. Invalid/missing/unsupported peek returns the legacy view so the
    /// original serializer/validator retains its original failure semantics.</summary>
    public static JsonTypeInfo<T> SelectSourceTypeInfo<T>(ReadOnlyMemory<byte> raw,JsonSerializerOptions options)
    {
        var version=PeekSourceSchema(raw.Span,options);
        return (typeof(T) == typeof(CleaningOperationBatchActiveIntentDocument) && version == MailSubscriptionCurrentActionsFormat.IntentSchema ||
                typeof(T) == typeof(CleaningOperationBatchDocument) && version == MailSubscriptionCurrentActionsFormat.HistorySchema)
            ? CurrentActionsTypeInfo<T>(options) : typeof(T)==typeof(CleaningOperationBatchActiveIntentDocument) &&
                version==Tapal.Core.Domain.MailCleaningCohortStorageFormat.LinkedIntentSchema ||
            typeof(T)==typeof(CleaningOperationBatchDocument) &&
                version==Tapal.Core.Domain.MailCleaningCohortStorageFormat.LinkedHistorySchema
            ? LinkedTypeInfo<T>(options) : TypeInfo<T>(options);
    }

    public static JsonTypeInfo? TryTypeInfo(Type type, JsonSerializerOptions options,bool includeLinked=false,
        bool includeCurrentActions=false)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(options);
        var views=Contexts.GetValue(options,static source=>new MetadataViews(source));
        return (includeCurrentActions ? views.CurrentActions : includeLinked?views.Linked:views.Legacy)
            .TryGetTypeInfo(type,out var metadata)?metadata:null;
    }

    // The retained Data row uses this SAME active Domain graph, never TPDD's
    // deliberately authority-stripped portable document representation.
    private static readonly JsonSerializerOptions RetainedIntentOptions=CreateIntentOptions();
    private static readonly JsonSerializerOptions RetainedReceiptOptions=CreateHistoryOptions();
    public const int MaximumRetainedIntentBytes=4*1024*1024;
    public const int MaximumRetainedReceiptBytes=16*1024*1024;
    // Closed scalar nested graph: a complete Read+Move row is <=200 tokens;
    // 512 retains margin, and 1024 covers the fixed root/link/account arrays.
    // The existing whole maximum and every wire/refusal meaning stay literal.
    public const int RetainedJsonTokensPerRow=512,RetainedJsonRootTokens=1024;
    public const int MaximumLinkedJsonTokens=Tapal.Core.Domain.MailCleaningCohortStorageFormat.MaximumChildRows*
        RetainedJsonTokensPerRow+RetainedJsonRootTokens;

    public static byte[] EncodeRetainedLinkedIntent(CleaningOperationBatchActiveIntent value) =>
        EncodeBounded(SnapshotLinkedIntent(value),LinkedTypeInfo<CleaningOperationBatchActiveIntent>(RetainedIntentOptions),MaximumRetainedIntentBytes);
    public static byte[] EncodeRetainedLinkedReceipt(CleaningOperationBatchRecord value) =>
        EncodeBounded(SnapshotLinkedReceipt(value),LinkedTypeInfo<CleaningOperationBatchRecord>(RetainedReceiptOptions),MaximumRetainedReceiptBytes);
    public static byte[] EncodeRetainedCurrentActionsIntent(CleaningOperationBatchActiveIntent value) =>
        EncodeBounded(OriginalCleaningBatchPolicy.SnapshotAndValidateCurrentActions(value),
            CurrentActionsTypeInfo<CleaningOperationBatchActiveIntent>(RetainedIntentOptions), MaximumRetainedIntentBytes);
    public static byte[] EncodeRetainedCurrentActionsReceipt(CleaningOperationBatchRecord value) =>
        EncodeBounded(OriginalCleaningBatchPolicy.SnapshotFinalCurrentActions(value),
            CurrentActionsTypeInfo<CleaningOperationBatchRecord>(RetainedReceiptOptions), MaximumRetainedReceiptBytes);
    public static CleaningOperationBatchActiveIntent DecodeRetainedCurrentActionsIntent(ReadOnlySpan<byte> bytes)
    {
        _ = MeasureRetainedLinkedJsonWorkingBytes(bytes, MaximumRetainedIntentBytes);
        return OriginalCleaningBatchPolicy.SnapshotAndValidateCurrentActions(JsonSerializer.Deserialize(bytes,
            CurrentActionsTypeInfo<CleaningOperationBatchActiveIntent>(RetainedIntentOptions)) ??
                throw new InvalidDataException("The retained subscription intent is null."));
    }
    public static CleaningOperationBatchRecord DecodeRetainedCurrentActionsReceipt(ReadOnlySpan<byte> bytes)
    {
        _ = MeasureRetainedLinkedJsonWorkingBytes(bytes, MaximumRetainedReceiptBytes);
        return OriginalCleaningBatchPolicy.SnapshotFinalCurrentActions(JsonSerializer.Deserialize(bytes,
            CurrentActionsTypeInfo<CleaningOperationBatchRecord>(RetainedReceiptOptions)) ??
                throw new InvalidDataException("The retained subscription receipt is null."));
    }
    public static CleaningOperationBatchActiveIntent DecodeRetainedLinkedIntent(ReadOnlySpan<byte> bytes)
    {
        _=MeasureRetainedLinkedJsonWorkingBytes(bytes,MaximumRetainedIntentBytes);
        return SnapshotLinkedIntent(JsonSerializer.Deserialize(bytes,LinkedTypeInfo<CleaningOperationBatchActiveIntent>(RetainedIntentOptions))
            ?? throw new InvalidDataException("The retained linked intent is null."));
    }
    public static CleaningOperationBatchRecord DecodeRetainedLinkedReceipt(ReadOnlySpan<byte> bytes)
    {
        _=MeasureRetainedLinkedJsonWorkingBytes(bytes,MaximumRetainedReceiptBytes);
        return SnapshotLinkedReceipt(JsonSerializer.Deserialize(bytes,LinkedTypeInfo<CleaningOperationBatchRecord>(RetainedReceiptOptions))
            ?? throw new InvalidDataException("The retained linked receipt is null."));
    }
    private static CleaningOperationBatchActiveIntent SnapshotLinkedIntent(CleaningOperationBatchActiveIntent value)
    {
        var snapshot=OriginalCleaningBatchPolicy.SnapshotAndValidateExactMove(value,allowLinked:true);
        if(snapshot.CohortLink is null || snapshot.Items.Count!=snapshot.CohortLink.Attempts.Count ||
            snapshot.Items.Any(item=>item.ExactMoveScopeVersion!=2))
            throw new InvalidDataException("The retained intent requires its exact linked Move attempts.");
        return snapshot;
    }
    private static CleaningOperationBatchRecord SnapshotLinkedReceipt(CleaningOperationBatchRecord value)
    {
        var snapshot=OriginalCleaningBatchPolicy.SnapshotFinalBatch(value,allowLinked:true);
        if(snapshot.CohortLink is null || snapshot.Items.Count>Tapal.Core.Domain.MailCleaningCohortStorageFormat.MaximumChildRows)
            throw new InvalidDataException("The retained receipt requires its bounded linked child.");
        return snapshot;
    }
    private static byte[] EncodeBounded<T>(T value,JsonTypeInfo<T> metadata,int maximum)
    {
        // Bounded destination BEFORE serializer writes. Caller admission funds
        // stream capacity plus ToArray overlap, model and serializer scratch.
        using var destination=new LinkedJsonDestination(maximum);
        JsonSerializer.Serialize(destination,value,metadata);
        return destination.ToArray();
    }
    public static long MeasureRetainedLinkedJsonWorkingBytes(ReadOnlySpan<byte> bytes,int maximum)
    {
        if(maximum is not (MaximumRetainedIntentBytes or MaximumRetainedReceiptBytes) ||
            bytes.Length is <1 || bytes.Length>maximum)throw new InvalidDataException("The retained linked JSON exceeds its original file purpose.");
        var shape=InspectJsonWorkingShape(bytes,MaximumLinkedJsonTokens);
        return checked(8L*bytes.Length+128L*shape.TokenCount+8192);
    }

    // Borrowed original response bytes are inspected without DTO, string,
    // argument-array or duplicate-property-set factories. This is working DATA
    // for the original completion gate, never successful provider evidence.
    public static long MeasureRequiredReadStateJsonWorking(ReadOnlySpan<byte> bytes)
    {
        if(bytes.Length is <1 or >MailSubscriptionCurrentActionsFormat.MaximumRequiredReadVerificationResponseBytes)
            throw new InvalidDataException("The original state response exceeds its admitted byte limit.");
        var shape=InspectJsonWorkingShape(bytes,bytes.Length);
        if(shape.FirstTokenType!=JsonTokenType.StartObject)throw new InvalidDataException("The original state response has no object root.");
        // Closed provider DTOs: <=18 constructor operands, <=32 rented refs,
        // per-object ArgumentState/DTO/validation/duplicate-set state; parsed
        // scalar boxing and cumulative List growth; property caches/names and
        // Graph duplicate-set entries. A builder can copy its <=64-entry
        // PropertyRef cache twice; price each entry at32 and each array at24.
        // UTF16/unescape copies and bounded stack/type-configuration scratch
        // are separate. No pool/GC refund or exact physical heap claim.
        var cacheCopies=2L*(24+64*32)*Math.Min(shape.ObjectCount,shape.PropertyCount);
        return checked(16L*bytes.Length+1024L*shape.ObjectCount+128L*shape.ArrayCount+
            512L*shape.PropertyCount+64L*shape.TokenCount+cacheCopies+256*1024);
    }

    // The shared scanner borrows these bytes only until return. Tapal keeps
    // the original depth, token refusal, object-root policy and working prices.
    private static JsonStructuralMetrics InspectJsonWorkingShape(ReadOnlySpan<byte> bytes,int maximumTokens)
    {
        if(!JsonStructuralScanner.TryInspect(bytes,maximumTokens,64,out var shape))
            throw new InvalidDataException("The bounded linked child JSON shape is unavailable.");
        return shape;
    }
    private sealed class LinkedJsonDestination(int maximum):MemoryStream
    {
        private void Require(int count)
        {
            if(count<0 || Position>maximum-count)throw new InvalidDataException("The bounded linked JSON destination is full.");
        }
        public override void Write(byte[] buffer,int offset,int count){Require(count);base.Write(buffer,offset,count);}
        public override void Write(ReadOnlySpan<byte> buffer){Require(buffer.Length);base.Write(buffer);}
        public override void WriteByte(byte value){Require(1);base.WriteByte(value);}
    }

    private static int? PeekSourceSchema(ReadOnlySpan<byte> raw,JsonSerializerOptions options)
    {
        try
        {
            var reader=new Utf8JsonReader(raw,new JsonReaderOptions
            {AllowTrailingCommas=options.AllowTrailingCommas,CommentHandling=options.ReadCommentHandling,MaxDepth=options.MaxDepth});
            if(!reader.Read() || reader.TokenType!=JsonTokenType.StartObject)return null;
            int? last=null;Span<char> name=stackalloc char[13];
            while(reader.Read())
            {
                if(reader.TokenType==JsonTokenType.EndObject)return reader.Read()?null:last;
                if(reader.TokenType!=JsonTokenType.PropertyName)return null;
                var schema=false;
                // Thirteen ASCII characters require at most78 escaped bytes.
                // Unknown long names are skipped without string factories.
                if(reader.ValueSpan.Length<=78)
                {
                    try
                    {
                        var count=reader.CopyString(name);
                        schema=count==13 && ((ReadOnlySpan<char>)name).Equals("schemaVersion".AsSpan(),options.PropertyNameCaseInsensitive
                            ?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal);
                    }
                    catch(ArgumentException) { /* Not the known scalar name. */ }
                }
                if(!reader.Read())return null;
                if(schema)
                    last=JsonSerializer.Deserialize(ref reader,TypeInfo<int>(options));
                else reader.Skip();
            }
        }
        catch(Exception error) when(error is JsonException or FormatException or InvalidOperationException or ArgumentException)
        { /* Only this nonauthoritative peek falls back; the original read still runs. */ }
        return null;
    }
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(CleaningOperationBatchDocument))]
[JsonSerializable(typeof(CleaningOperationBatchActiveIntentDocument))]
internal partial class OriginalCleaningBatchJsonContext : JsonSerializerContext;
