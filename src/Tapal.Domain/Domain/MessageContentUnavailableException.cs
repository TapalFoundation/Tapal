namespace Tapal.Core.Domain;

/// <summary>
/// A retained message has no usable provider projection. This is distinct from
/// a missing attachment and does not authorize attachment retry or raw deletion.
/// </summary>
public sealed class MessageContentUnavailableException : InvalidOperationException
{
    public MessageContentUnavailableException(string messageId, ProviderContentObservation contentObservation)
        : base("Message content is unavailable. Refresh the message before using its attachments.")
    {
        MessageId = messageId;
        ContentObservation = contentObservation;
    }

    public string MessageId { get; }
    public ProviderContentObservation ContentObservation { get; }
}
