using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const string UnavailableMessageContentText =
        "Message content is unavailable. Review or refresh the message before using its body or attachments. The original may still be exported as EML.";

    private Task PrepareReplyAsync(bool replyAll) =>
        PrepareReplyFromVerifiedReaderAsync(replyAll);
}
