// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Innvt.Framework.AI.Ava;
using Tapal.Core.Domain;

namespace Tapal.Ai;

/// <summary>
/// Opt-in local Ava ABI 1 connector restricted to Q2 text-only transforms (translate, proofread, rewrite).
/// Disabled by default and fails closed on missing native runtime, attachments, or ABI/buffer errors.
/// </summary>
public sealed class AvaTextTransformConnector : ILocalLanguageModelConnector
{
    public const int MaximumInputUtf8Bytes = 65536;
    public const int MaximumOutputUtf8Bytes = 131072;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly IAvaNativeApi? _nativeApi;
    private readonly string? _statePath;
    private readonly uint _pollTimeoutMs;
    private readonly int _maxPollAttempts;

    public AvaTextTransformConnector(
        IAvaNativeApi? nativeApi = null,
        string? statePath = null,
        bool isEnabled = false,
        uint pollTimeoutMs = 500,
        int maxPollAttempts = 16)
    {
        if (pollTimeoutMs == 0 || pollTimeoutMs > AvaAbiConstants.MaxPollTimeoutMs)
            throw new ArgumentOutOfRangeException(nameof(pollTimeoutMs), $"Poll timeout must be within 1..{AvaAbiConstants.MaxPollTimeoutMs} ms.");
        if (maxPollAttempts <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxPollAttempts), "Poll attempts must be positive.");

        _nativeApi = nativeApi;
        _statePath = statePath;
        _pollTimeoutMs = pollTimeoutMs;
        _maxPollAttempts = maxPollAttempts;

        Descriptor = new AiConnectorDescriptor(
            AiConnectorKind.LocalLlm,
            "Ava local text transform",
            SendsMailContentOffDevice: false,
            IsEnabled: isEnabled);
    }

    public AiConnectorDescriptor Descriptor { get; }

    public Task<AiTextGenerationResult> GenerateAsync(
        AiTextGenerationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (!Descriptor.IsEnabled)
            throw new InvalidOperationException("Ava local text-transform connector is disabled.");

        if (_nativeApi is null)
            throw new InvalidOperationException("Ava native runtime API is unavailable.");

        if (string.IsNullOrWhiteSpace(_statePath))
            throw new InvalidOperationException("Ava runtime state path is missing.");

        var operation = NormalizeQ2Purpose(request.Purpose);

        foreach (var message in request.Messages)
        {
            if (message.HasAttachments)
                throw new NotSupportedException("Attachment-bearing AI transforms are excluded in Tapal v1.");
        }

        var text = BuildTextPayload(request);
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("Text transform input cannot be empty.", nameof(request));

        if (StrictUtf8.GetByteCount(text) > MaximumInputUtf8Bytes)
            throw new ArgumentException($"Text transform input exceeds {MaximumInputUtf8Bytes} UTF-8 bytes.", nameof(request));

        var openResult = AvaRuntimeClient.Open(_nativeApi, _statePath);
        if (openResult.Status != AvaStatus.Ok || openResult.Client is null)
            throw new InvalidOperationException($"Ava runtime open failed with status {openResult.Status}.");

        var client = openResult.Client;
        try
        {
            var submitJson = JsonSerializer.Serialize(
                new AvaTextTransformSubmitRequest(operation, text, NormalizeInstruction(request.ExtraInstruction)),
                AvaTextTransformJsonContext.Default.AvaTextTransformSubmitRequest);

            var submitResult = client.SubmitJson(submitJson);
            if (submitResult.Status != AvaStatus.Ok || submitResult.Operation is null)
                throw new InvalidOperationException($"Ava runtime submit failed with status {submitResult.Status}.");

            for (var attempt = 0; attempt < _maxPollAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var poll = client.PollNextEvent(_pollTimeoutMs);

                if (poll.Status == AvaStatus.Empty)
                    continue;

                if (poll.Status != AvaStatus.Ok)
                    throw new InvalidOperationException($"Ava runtime poll failed with status {poll.Status}.");

                if (poll.BufferReleaseStatus != AvaStatus.Ok)
                    throw new InvalidOperationException($"Ava native buffer release failed with status {poll.BufferReleaseStatus}.");

                if (poll.PayloadUtf8 is null || poll.PayloadUtf8.Length == 0)
                    throw new InvalidOperationException("Ava runtime returned an empty text-transform payload.");

                if (poll.PayloadUtf8.Length > MaximumOutputUtf8Bytes)
                    throw new InvalidOperationException($"Ava runtime payload exceeds {MaximumOutputUtf8Bytes} UTF-8 bytes.");

                return Task.FromResult(ParseTransformResponse(poll.PayloadUtf8));
            }

            throw new InvalidOperationException("Ava runtime did not produce a text-transform result within the poll budget.");
        }
        finally
        {
            try
            {
                _ = client.Shutdown();
            }
            finally
            {
                _ = client.Close();
            }
        }
    }

    private static string NormalizeQ2Purpose(string? purpose)
    {
        if (string.IsNullOrWhiteSpace(purpose))
            throw new NotSupportedException("Unsupported AI text-transform purpose; Tapal v1 permits only translate, proofread, or rewrite.");

        return purpose.Trim().ToLowerInvariant() switch
        {
            "translate" => "translate",
            "proofread" => "proofread",
            "rewrite" => "rewrite",
            _ => throw new NotSupportedException($"AI purpose '{purpose.Trim()}' is not permitted; Tapal v1 permits only translate, proofread, or rewrite.")
        };
    }

    private static string BuildTextPayload(AiTextGenerationRequest request)
    {
        var builder = new StringBuilder();
        foreach (var message in request.Messages)
        {
            var body = string.IsNullOrWhiteSpace(message.BodyPreview) ? message.Subject : message.BodyPreview;
            if (string.IsNullOrWhiteSpace(body))
                continue;

            if (builder.Length > 0)
                builder.Append('\n');
            builder.Append(body.Trim());
        }

        if (builder.Length == 0 && !string.IsNullOrWhiteSpace(request.ExtraInstruction))
            builder.Append(request.ExtraInstruction.Trim());

        return builder.ToString();
    }

    private static string? NormalizeInstruction(string? instruction) =>
        string.IsNullOrWhiteSpace(instruction) ? null : instruction.Trim();

    private static AiTextGenerationResult ParseTransformResponse(byte[] payloadUtf8)
    {
        AvaTextTransformEventResponse? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(
                payloadUtf8,
                AvaTextTransformJsonContext.Default.AvaTextTransformEventResponse);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Ava runtime returned malformed JSON for text transform.");
        }

        if (parsed is null)
            throw new InvalidOperationException("Ava runtime returned a null text-transform response.");

        if (!string.IsNullOrWhiteSpace(parsed.Status) &&
            !string.Equals(parsed.Status, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Ava text transform reported non-ok status '{parsed.Status}'.");
        }

        if (string.IsNullOrWhiteSpace(parsed.Text))
            throw new InvalidOperationException("Ava text transform returned empty output text.");

        var trimmed = parsed.Text.Trim();
        if (StrictUtf8.GetByteCount(trimmed) > MaximumOutputUtf8Bytes)
            throw new InvalidOperationException($"Ava text transform output exceeds {MaximumOutputUtf8Bytes} UTF-8 bytes.");

        var keyPoints = parsed.KeyPoints?
            .Where(point => !string.IsNullOrWhiteSpace(point))
            .Select(point => point.Trim())
            .Take(8)
            .ToArray() ?? [];

        return new AiTextGenerationResult(trimmed, keyPoints);
    }
}

internal sealed record AvaTextTransformSubmitRequest(
    [property: JsonPropertyName("operation")] string Operation,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("instruction")] string? Instruction);

internal sealed record AvaTextTransformEventResponse(
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("text")] string? Text,
    [property: JsonPropertyName("keyPoints")] IReadOnlyList<string>? KeyPoints);

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AvaTextTransformSubmitRequest))]
[JsonSerializable(typeof(AvaTextTransformEventResponse))]
internal sealed partial class AvaTextTransformJsonContext : JsonSerializerContext;
