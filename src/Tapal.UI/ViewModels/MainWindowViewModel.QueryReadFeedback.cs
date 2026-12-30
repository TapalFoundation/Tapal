// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Presentation;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private QueryReadFeedbackState mailQueryReadFeedback =
        QueryReadFeedbackState.FromObservation(
            isRequested: false,
            isLoading: false,
            coverage: QueryReadCoverageKind.Complete,
            acceptedRowCount: 0);

    private QueryReadFeedbackState filesQueryReadFeedback =
        QueryReadFeedbackState.FromObservation(
            isRequested: false,
            isLoading: false,
            coverage: QueryReadCoverageKind.Complete,
            acceptedRowCount: 0);

    /// <summary>
    /// Host-bound Mail read feedback state backed by Framework <see cref="QueryReadFeedbackState"/> (Wave 12F)
    /// for <see cref="Innvt.Framework.Avalonia.Controls.QueryReadFeedbackBanner"/>.
    /// </summary>
    public QueryReadFeedbackState MailQueryReadFeedback
    {
        get => mailQueryReadFeedback;
        private set
        {
            if (Equals(mailQueryReadFeedback, value)) return;
            mailQueryReadFeedback = value;
            OnPropertyChanged(nameof(MailQueryReadFeedback));
            OnPropertyChanged(nameof(MailQueryPresentationState));
            OnPropertyChanged(nameof(IsMailQueryFeedbackBannerVisible));
        }
    }

    public QueryPresentationState MailQueryPresentationState =>
        MailQueryReadFeedback.ToQueryPresentationState();

    public bool IsMailQueryFeedbackBannerVisible => ShouldShowQueryFeedbackBanner(mailQueryReadFeedback);

    /// <summary>
    /// Host-bound Files read feedback state backed by Framework <see cref="QueryReadFeedbackState"/> (Wave 12F).
    /// </summary>
    public QueryReadFeedbackState FilesQueryReadFeedback
    {
        get => filesQueryReadFeedback;
        private set
        {
            if (Equals(filesQueryReadFeedback, value)) return;
            filesQueryReadFeedback = value;
            OnPropertyChanged(nameof(FilesQueryReadFeedback));
            OnPropertyChanged(nameof(FilesQueryPresentationState));
            OnPropertyChanged(nameof(IsFilesQueryFeedbackBannerVisible));
        }
    }

    public QueryPresentationState FilesQueryPresentationState =>
        FilesQueryReadFeedback.ToQueryPresentationState();

    public bool IsFilesQueryFeedbackBannerVisible => ShouldShowQueryFeedbackBanner(filesQueryReadFeedback);

    private static bool ShouldShowQueryFeedbackBanner(QueryReadFeedbackState state) =>
        state.Kind is QueryReadFeedbackKind.InitialLoading
            or QueryReadFeedbackKind.RefreshingWithData
            or QueryReadFeedbackKind.PartialCoverage
            or QueryReadFeedbackKind.StaleWithData
            or QueryReadFeedbackKind.Cancelled
            or QueryReadFeedbackKind.FailedWithoutData
            or QueryReadFeedbackKind.FailedWithRetainedData
        || !string.IsNullOrWhiteSpace(state.ReadErrorText)
        || !string.IsNullOrWhiteSpace(state.UnrelatedMutationStatus);

    public QueryReadFeedbackState BeginMailQueryRead(bool? hasActiveFilter = null) =>
        MailQueryReadFeedback = MailQueryReadFeedback.BeginRead(hasActiveFilter);

    public QueryReadFeedbackState CompleteMailQueryRead(
        QueryReadCoverageKind coverage,
        int acceptedRowCount,
        bool hasActiveFilter = false) =>
        MailQueryReadFeedback = MailQueryReadFeedback.ApplyReadSuccess(
            coverage,
            acceptedRowCount,
            hasActiveFilter);

    public QueryReadFeedbackState CancelMailQueryRead(bool canRetryRead = true) =>
        MailQueryReadFeedback = MailQueryReadFeedback.ApplyReadCancelled(canRetryRead);

    public QueryReadFeedbackState FailMailQueryRead(string? readErrorText, bool canRetryRead = true) =>
        MailQueryReadFeedback = MailQueryReadFeedback.ApplyReadFailure(readErrorText, canRetryRead);

    public QueryReadFeedbackState NoteUnrelatedMailMutationStatus(string? status) =>
        MailQueryReadFeedback = MailQueryReadFeedback.WithUnrelatedMutationStatus(status);

    public QueryReadFeedbackState BeginFilesQueryRead(bool? hasActiveFilter = null) =>
        FilesQueryReadFeedback = FilesQueryReadFeedback.BeginRead(hasActiveFilter);

    public QueryReadFeedbackState CompleteFilesQueryRead(
        QueryReadCoverageKind coverage,
        int acceptedRowCount,
        bool hasActiveFilter = false) =>
        FilesQueryReadFeedback = FilesQueryReadFeedback.ApplyReadSuccess(
            coverage,
            acceptedRowCount,
            hasActiveFilter);

    public QueryReadFeedbackState CancelFilesQueryRead(bool canRetryRead = true) =>
        FilesQueryReadFeedback = FilesQueryReadFeedback.ApplyReadCancelled(canRetryRead);

    public QueryReadFeedbackState FailFilesQueryRead(string? readErrorText, bool canRetryRead = true) =>
        FilesQueryReadFeedback = FilesQueryReadFeedback.ApplyReadFailure(readErrorText, canRetryRead);

    public QueryReadFeedbackState NoteUnrelatedFilesMutationStatus(string? status) =>
        FilesQueryReadFeedback = FilesQueryReadFeedback.WithUnrelatedMutationStatus(status);
}
