using CommunityToolkit.Mvvm.Input;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private Task SaveAttachmentAsync(AttachmentViewModel attachment) =>
        RunReaderAttachmentActionAsync(attachment, ReaderAttachmentActionKind.Save);

    private Task PreviewAttachmentAsync(AttachmentViewModel attachment) =>
        RunReaderAttachmentActionAsync(attachment, ReaderAttachmentActionKind.Preview);

    private Task OpenAttachmentAsync(AttachmentViewModel attachment) =>
        RunReaderAttachmentActionAsync(attachment, ReaderAttachmentActionKind.Open);

    [RelayCommand]
    private Task SaveSelectedMessageAttachmentsAsync() =>
        RunReaderAttachmentActionAsync(null, ReaderAttachmentActionKind.SaveAll);

    [RelayCommand]
    private Task RecoverSelectedMessageAttachmentsAsync() =>
        RunReaderAttachmentRecoveryAsync(null, null, null);

    private Task RecoverAttachmentAsync(
        AttachmentViewModel attachment, string accountId, string messageId) =>
        RunReaderAttachmentRecoveryAsync(attachment, accountId, messageId);

    private static void DisposeAttachmentPreviews(MessageDetailViewModel detail)
    {
        foreach (var attachment in detail.Attachments)
            attachment.Dispose();
    }
}
