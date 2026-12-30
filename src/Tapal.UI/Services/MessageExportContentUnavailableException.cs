namespace Tapal.App.Services;

internal sealed class MessageExportContentUnavailableException(string message) : InvalidOperationException(message);
