using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Domain;

namespace Tapal.Ai;

public interface IAiTextConnector
{
    AiConnectorDescriptor Descriptor { get; }

    Task<AiTextGenerationResult> GenerateAsync(
        AiTextGenerationRequest request,
        CancellationToken cancellationToken);
}

public interface ILocalLanguageModelConnector : IAiTextConnector
{
}

public interface ICloudLanguageModelConnector : IAiTextConnector
{
    bool RequiresExplicitContentConsent { get; }
}

public interface IAiEmbeddingGenerator
{
    int Dimensions { get; }

    Task<IReadOnlyList<float>> GenerateAsync(
        string text,
        CancellationToken cancellationToken);
}

/// <summary>Trusted local implementations keep input text on this device.</summary>
public interface ILocalAiEmbeddingGenerator : IAiEmbeddingGenerator
{
}

public sealed class LocalHeuristicTextConnector : ILocalLanguageModelConnector
{
    public AiConnectorDescriptor Descriptor { get; } =
        new(AiConnectorKind.LocalRules, "Tapal local rules", SendsMailContentOffDevice: false, IsEnabled: true);

    public Task<AiTextGenerationResult> GenerateAsync(
        AiTextGenerationRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var messages = request.Messages.Take(8).ToArray();
        if (messages.Length == 0)
        {
            return Task.FromResult(new AiTextGenerationResult("No matching mail was available.", []));
        }

        var subjects = messages
            .Select(message => CleanSubject(message.Subject))
            .Where(subject => subject.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToArray();
        var senders = messages
            .Select(message => message.From)
            .Where(sender => sender.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToArray();

        var summary = $"{request.Purpose}: {messages.Length} message(s)";
        if (subjects.Length > 0)
        {
            summary += $" about {string.Join(", ", subjects)}";
        }

        if (senders.Length > 0)
        {
            summary += $" from {string.Join(", ", senders)}";
        }

        var keyPoints = messages
            .Select(message => string.IsNullOrWhiteSpace(message.BodyPreview) ? CleanSubject(message.Subject) : message.BodyPreview.Trim())
            .Where(point => point.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToArray();

        return Task.FromResult(new AiTextGenerationResult(summary, keyPoints));
    }

    private static string CleanSubject(string value)
    {
        var subject = value.Trim();
        while (subject.StartsWith("re:", StringComparison.OrdinalIgnoreCase) ||
               subject.StartsWith("fwd:", StringComparison.OrdinalIgnoreCase))
        {
            subject = subject[subject.IndexOf(':')..].TrimStart(':', ' ');
        }

        return subject;
    }
}

public sealed class HashingEmbeddingGenerator : ILocalAiEmbeddingGenerator
{
    public int Dimensions { get; }

    public HashingEmbeddingGenerator(int dimensions = 32)
    {
        Dimensions = Math.Max(8, dimensions);
    }

    public Task<IReadOnlyList<float>> GenerateAsync(
        string text,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var vector = new float[Dimensions];
        foreach (var token in Tokenize(text))
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            var index = BitConverter.ToUInt16(hash, 0) % Dimensions;
            vector[index] += 1;
        }

        var length = MathF.Sqrt(vector.Sum(value => value * value));
        if (length > 0)
        {
            for (var index = 0; index < vector.Length; index++)
            {
                vector[index] /= length;
            }
        }

        return Task.FromResult<IReadOnlyList<float>>(vector);
    }

    private static IEnumerable<string> Tokenize(string text) =>
        text.Split([' ', '\t', '\r', '\n', '.', ',', ';', ':', '!', '?', '/', '\\', '-', '_', '(', ')', '[', ']'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token => token.ToLowerInvariant())
            .Where(token => token.Length > 2);
}
