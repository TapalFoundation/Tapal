using CommunityToolkit.Mvvm.Input;
using System.Windows.Input;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long composerTemplateSelectionIntentRevision;
    private long composerTemplateNameIntentRevision;
    private long composerTemplateSelectionAssignmentRevision;
    private long composerTemplateNameAssignmentRevision;
    private long composerTemplateReadRevision;
    private bool composerTemplateSourceNeedsReview;
    private ComposerTemplateViewModel[] trustedComposerTemplateRows = [];
    private MailRefreshProjectionCollection<ComposerTemplateViewModel>? trustedComposerTemplateCollection;
    private long trustedComposerTemplateRowsRevision;
    private IReadOnlyList<ComposerTemplateChoiceViewModel> composerTemplateChoices = [];

    private readonly record struct ComposerTemplateMetadataInput(
        long Selection, long Name, bool ProjectName);

    // The original List task returns authenticated storage separately from any
    // admitted UI rows. This value does not admit another producer or lifetime.
    private sealed record ComposerTemplateReadback(
        IReadOnlyList<ComposerTemplate> Templates,
        ComposerTemplateViewModel[] PublishedRows, Func<bool> PublishedRowsCurrent);

    public ComposerTemplateViewModel? SelectedComposerTemplate
    {
        get => selectedComposerTemplate;
        set => TryProjectComposerTemplateSelection(value,
            CaptureComposerTemplateMetadataInput(reserveChoice: true), acceptRaw: true);
    }

    public string ComposerTemplateName
    {
        get => composerTemplateName;
        set => TryProjectComposerTemplateName(value,
            Interlocked.Increment(ref composerTemplateNameIntentRevision), acceptRaw: true);
    }

    public IReadOnlyList<ComposerTemplateChoiceViewModel> ComposerTemplateChoices => composerTemplateChoices;
    public string ComposerTemplatePickerLabel => composerTemplateMetadataResumedSelection is not null
        ? ComposerTemplateMetadataRecoveredSelectionLabel : SelectedComposerTemplate is not { } row
        ? "Choose template"
        : IsCurrentComposerTemplateRow(row) ? row.Name : $"{row.Name} (review)";

    private bool IsComposerTemplateMetadataActor => !disposed &&
        !Volatile.Read(ref startupShutdownRequested) && !mailContentActorHandoffUnavailable &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor);

    private ComposerTemplateMetadataInput CaptureComposerTemplateMetadataInput(bool reserveChoice = false)
    {
        var selection = reserveChoice
            ? Interlocked.Increment(ref composerTemplateSelectionIntentRevision)
            : Volatile.Read(ref composerTemplateSelectionIntentRevision);
        var name = reserveChoice
            ? Interlocked.Increment(ref composerTemplateNameIntentRevision)
            : Volatile.Read(ref composerTemplateNameIntentRevision);
        // A first automatic read can fill the untouched default name. It cannot
        // replace raw input already accepted before that read even began.
        return new(selection, name, reserveChoice || name == 0);
    }

    private bool TryProjectComposerTemplateName(string value, long intent,
        Func<bool>? continuation = null, bool acceptRaw = false) =>
        TrySetTrackedComposerTemplateMetadataName(value, intent, acceptRaw, continuation);

    private bool TryProjectComposerTemplateSelection(ComposerTemplateViewModel? value,
        ComposerTemplateMetadataInput input, Func<bool>? continuation = null, bool acceptRaw = false) =>
        TrySetTrackedComposerTemplateMetadataSelection(value, input, acceptRaw, continuation);

    private bool IsCurrentComposerTemplateRow(ComposerTemplateViewModel row) =>
        IsComposerTemplateMetadataActor && !composerTemplateSourceNeedsReview &&
        trustedComposerTemplateCollection is { } collection &&
        ReferenceEquals(collection, ComposerTemplates) &&
        collection.MutationRevision == trustedComposerTemplateRowsRevision &&
        trustedComposerTemplateRows.Any(value => ReferenceEquals(value, row)) &&
        collection.Any(value => ReferenceEquals(value, row));

    private IReadOnlyList<ComposerTemplateChoiceViewModel> CreateComposerTemplateChoices(
        MailRefreshProjectionCollection<ComposerTemplateViewModel> collection,
        ComposerTemplateViewModel[] rows, long revision)
    {
        var actor = statusPresentationActor;
        bool Owns(ComposerTemplateViewModel? row) => row is not null &&
            ReferenceEquals(actor, statusPresentationActor) &&
            actor?.IsHeadless != true && !composerTemplateMetadataRecoveryClosed && IsCurrentComposerTemplateRow(row) &&
            ReferenceEquals(collection, ComposerTemplates) && revision == collection.MutationRevision &&
            rows.Any(value => ReferenceEquals(value, row));
        var command = new RelayCommand<ComposerTemplateViewModel?>(row =>
        {
            if (!CanEnterComposerTemplateMetadataAction || !Owns(row)) return;
            // Rendering has no SelectedItem write-back. Only the explicit menu
            // command reserves a genuine choice, including an equal choice.
            _ = TryProjectComposerTemplateSelection(row,
                CaptureComposerTemplateMetadataInput(reserveChoice: true), () => Owns(row), acceptRaw: true);
        }, row => CanEnterComposerTemplateMetadataAction && Owns(row));
        return Array.AsReadOnly(rows.Select(row => new ComposerTemplateChoiceViewModel(row, command)).ToArray());
    }

    private static bool ComposerTemplateRowMatches(ComposerTemplateViewModel row, ComposerTemplate value) =>
        row.Id == value.Id && row.Name == value.Name && row.Subject == value.Subject &&
        row.Body == value.Body && row.UpdatedAtUtc == value.UpdatedAtUtc && row.IsBuiltIn == value.IsBuiltIn;

    private bool HoldDetachedComposerTemplate(ComposerTemplateViewModel? row)
    {
        if (row is null || IsCurrentComposerTemplateRow(row)) return false;
        ComposerTemplateStatus = "The selected template changed or could not be safely loaded. Choose a current template before changing or inserting it.";
        StatusText = "Composer template selection needs review";
        return true;
    }

    [RelayCommand]
    private void InsertSignature()
    {
        if (!IsComposerEditable) return;
        var signature = SelectedComposerIdentity?.SignatureText;
        if (string.IsNullOrWhiteSpace(signature))
        {
            signature = PlainSignature(ClientSettings.SignatureHtml);
        }

        if (string.IsNullOrWhiteSpace(signature))
        {
            StatusText = "No signature is available for this identity";
            IdentitySettingsStatus = "Add a signature in Settings before inserting it.";
            return;
        }

        if (!IsComposerOpen)
        {
            ComposeNew();
        }

        if (!string.IsNullOrWhiteSpace(composerInsertedSignature) &&
            Composer.Body.EndsWith(composerInsertedSignature, StringComparison.Ordinal))
        {
            var bodyWithoutSignature = Composer.Body[..^composerInsertedSignature.Length].TrimEnd();
            Composer.Body = string.IsNullOrWhiteSpace(bodyWithoutSignature)
                ? signature
                : $"{bodyWithoutSignature}{Environment.NewLine}{Environment.NewLine}{signature}";
        }
        else
        {
            Composer.Body = string.IsNullOrWhiteSpace(Composer.Body)
                ? signature
                : $"{Composer.Body.TrimEnd()}{Environment.NewLine}{Environment.NewLine}{signature}";
        }

        composerInsertedSignature = signature;
        StatusText = "Signature inserted";
        AddAudit("User", "Signature inserted", "One composer identity");
    }

    private bool UpdateInsertedComposerSignature(string? replacement, Func<bool>? continuation = null,
        Action? reserveComposerEdit = null)
    {
        bool Owns() => !disposed && continuation?.Invoke() != false;
        if (!Owns()) return false;
        if (!IsComposerEditable || string.IsNullOrWhiteSpace(composerInsertedSignature)) return Owns();
        var originalSignature = composerInsertedSignature;
        var originalBody = Composer.Body;
        if (!originalBody.EndsWith(originalSignature, StringComparison.Ordinal))
        {
            if (Owns() && string.Equals(composerInsertedSignature, originalSignature, StringComparison.Ordinal))
                composerInsertedSignature = null;
            return Owns();
        }
        var bodyWithoutSignature = originalBody[..^originalSignature.Length].TrimEnd();
        var body = string.IsNullOrWhiteSpace(replacement) ? bodyWithoutSignature :
            string.IsNullOrWhiteSpace(bodyWithoutSignature) ? replacement :
            $"{bodyWithoutSignature}{Environment.NewLine}{Environment.NewLine}{replacement}";
        reserveComposerEdit?.Invoke();
        if (!Composer.TrySetBodyOwned(body, Owns) || !Owns()) return false;
        composerInsertedSignature = string.IsNullOrWhiteSpace(replacement) ? null : replacement;
        return string.IsNullOrWhiteSpace(replacement) ||
            SetStatusText("Signature updated for the selected identity", _ => Owns());
    }

    [RelayCommand(CanExecute = nameof(CanFormatComposer))]
    private void InsertComposerBold() =>
        AppendComposerFormatting("**bold text**", "Bold");

    [RelayCommand(CanExecute = nameof(CanFormatComposer))]
    private void InsertComposerItalic() =>
        AppendComposerFormatting("_italic text_", "Italic");

    [RelayCommand(CanExecute = nameof(CanFormatComposer))]
    private void InsertComposerBulletList() =>
        AppendComposerFormatting(
            $"- First item{Environment.NewLine}- Second item",
            "Bulleted list");

    [RelayCommand(CanExecute = nameof(CanFormatComposer))]
    private void InsertComposerQuoteBlock() =>
        AppendComposerFormatting("> quoted text", "Quote block");

    private bool CanFormatComposer() => IsComposerOpen && IsComposerEditable;

    private void NotifyComposerFormattingCommandsChanged()
    {
        InsertComposerBoldCommand.NotifyCanExecuteChanged();
        InsertComposerItalicCommand.NotifyCanExecuteChanged();
        InsertComposerBulletListCommand.NotifyCanExecuteChanged();
        InsertComposerQuoteBlockCommand.NotifyCanExecuteChanged();
    }

    public bool ApplyComposerSelectionFormatting(
        string formatKey,
        int selectionStart,
        int selectionEnd)
    {
        if (!CanFormatComposer())
        {
            StatusText = "Open the composer before using formatting";
            return false;
        }

        var body = Composer.Body ?? string.Empty;
        var start = Math.Clamp(Math.Min(selectionStart, selectionEnd), 0, body.Length);
        var end = Math.Clamp(Math.Max(selectionStart, selectionEnd), 0, body.Length);
        if (start == end)
        {
            InsertComposerFormattingByKey(formatKey);
            return true;
        }

        var selected = body[start..end];
        if (!TryBuildComposerSelectionReplacement(
                formatKey,
                selected,
                out var replacement,
                out var label))
        {
            StatusText = "Unknown composer formatting action";
            return false;
        }

        Composer.Body = string.Concat(body.AsSpan(0, start), replacement, body.AsSpan(end));
        StatusText = $"{label} formatting applied to selection";
        AddAudit("User", "Composer selection formatting applied", label);
        return true;
    }

    private void InsertComposerFormattingByKey(string formatKey)
    {
        if (string.Equals(formatKey, "bold", StringComparison.OrdinalIgnoreCase))
        {
            InsertComposerBold();
        }
        else if (string.Equals(formatKey, "italic", StringComparison.OrdinalIgnoreCase))
        {
            InsertComposerItalic();
        }
        else if (string.Equals(formatKey, "bulleted-list", StringComparison.OrdinalIgnoreCase))
        {
            InsertComposerBulletList();
        }
        else if (string.Equals(formatKey, "quote-block", StringComparison.OrdinalIgnoreCase))
        {
            InsertComposerQuoteBlock();
        }
    }

    private static bool TryBuildComposerSelectionReplacement(
        string formatKey,
        string selected,
        out string replacement,
        out string label)
    {
        if (string.Equals(formatKey, "bold", StringComparison.OrdinalIgnoreCase))
        {
            replacement = $"**{selected}**";
            label = "Bold";
            return true;
        }

        if (string.Equals(formatKey, "italic", StringComparison.OrdinalIgnoreCase))
        {
            replacement = $"_{selected}_";
            label = "Italic";
            return true;
        }

        if (string.Equals(formatKey, "bulleted-list", StringComparison.OrdinalIgnoreCase))
        {
            replacement = PrefixSelectedComposerLines(selected, "- ");
            label = "Bulleted list";
            return true;
        }

        if (string.Equals(formatKey, "quote-block", StringComparison.OrdinalIgnoreCase))
        {
            replacement = PrefixSelectedComposerLines(selected, "> ");
            label = "Quote block";
            return true;
        }

        replacement = string.Empty;
        label = string.Empty;
        return false;
    }

    private static string PrefixSelectedComposerLines(string selected, string prefix) =>
        string.Join(
            Environment.NewLine,
            selected
                .ReplaceLineEndings("\n")
                .Split('\n')
                .Select(line => string.IsNullOrWhiteSpace(line) ? prefix.TrimEnd() : $"{prefix}{line}"));

    private void AppendComposerFormatting(string text, string label)
    {
        if (!IsComposerEditable) return;
        Composer.Body = string.IsNullOrWhiteSpace(Composer.Body)
            ? text
            : $"{Composer.Body.TrimEnd()}{Environment.NewLine}{Environment.NewLine}{text}";
        StatusText = $"{label} formatting inserted";
        AddAudit("User", "Composer formatting inserted", label);
    }

    private Task<ComposerTemplateReadback?> ReloadComposerTemplatesAsync(
        CancellationToken cancellationToken, ComposerTemplateMetadataInput? carriedInput = null,
        ComposerTemplateMetadataOriginalAction? parent = null) =>
        TrackComposerTemplateMetadataOriginalAction(ComposerTemplateMetadataActionKind.Reload,
            carriedInput ?? CaptureComposerTemplateMetadataInput(),
            original => ReloadComposerTemplatesCoreAsync(cancellationToken, original), parent);

    private async Task<ComposerTemplateReadback?> ReloadComposerTemplatesCoreAsync(
        CancellationToken cancellationToken, ComposerTemplateMetadataOriginalAction original)
    {
        var input = new ComposerTemplateMetadataInput(original.SelectionIntent, original.NameIntent, original.ProjectName);
        var previousId = original.ActualSelectedSource?.Id;
        var read = Interlocked.Increment(ref composerTemplateReadRevision);
        var actor = statusPresentationActor;
        var collection = (MailRefreshProjectionCollection<ComposerTemplateViewModel>)ComposerTemplates;
        var rowsRevision = collection.MutationRevision;
        var previousRows = ReferenceEquals(collection, trustedComposerTemplateCollection) &&
            rowsRevision == trustedComposerTemplateRowsRevision ? trustedComposerTemplateRows : [];
        bool Current() => IsComposerTemplateMetadataActor && ReferenceEquals(actor, statusPresentationActor) &&
            read == Volatile.Read(ref composerTemplateReadRevision) &&
            ReferenceEquals(collection, ComposerTemplates) && rowsRevision == collection.MutationRevision;
        ComposerTemplateReadback Readback(IReadOnlyList<ComposerTemplate> values) => new(values, [], () => false);
        void HoldSource()
        {
            if (!Current()) return;
            composerTemplateSourceNeedsReview = true;
            composerTemplateMetadataLatestCatalog = new(ComposerTemplateMetadataCatalogKind.HeldForReview, Array.Empty<ComposerTemplateMetadataRow>());
            OnPropertyChanged(nameof(ComposerTemplatePickerLabel));
        }
        IReadOnlyList<ComposerTemplate> templates;
        try
        {
            templates = await AwaitComposerTemplateMetadataLowerAsync(original,
                () => composerTemplateService.ListObservedAsync(cancellationToken, original));
            composerTemplateMetadataLatestCatalog = ComposerTemplateMetadataUnfinishedWorkContract.CaptureReturnedCatalog(templates);
        }
        catch (ComposerTemplateLimitException exception)
        {
            HoldSource();
            ComposerTemplateStatus = $"{exception.Message} The original file was retained for review.";
            AddAudit("TAPAL", "Composer templates held at size limit", exception.GetType().Name);
            return null;
        }
        catch (Exception exception) when (IsPrivateDocumentFailure(exception) || exception is InvalidOperationException)
        {
            HoldSource();
            ComposerTemplateStatus =
                "Private templates could not be safely loaded. The original file was retained for support review.";
            AddAudit("TAPAL", "Composer templates held", exception.GetType().Name);
            return null;
        }

        if (!Current()) return Readback(templates);
        var nextRows = templates.Select(template => previousRows.FirstOrDefault(row =>
            ComposerTemplateRowMatches(row, template)) ?? new ComposerTemplateViewModel(template)).ToArray();
        var replacement = new MailRefreshProjectionCollection<ComposerTemplateViewModel>();
        foreach (var row in nextRows) replacement.Add(row);
        var replacementRevision = (long)nextRows.Length; // Known private population, before subscribers.
        var choices = CreateComposerTemplateChoices(replacement, nextRows, replacementRevision);
        OnPropertyChanging(nameof(ComposerTemplates));
        if (!Current()) return Readback(templates);
        OnPropertyChanging(nameof(ComposerTemplateChoices));
        if (!Current()) return Readback(templates);
        // Detach the original subscription before swapping. There is no observer
        // call inside this transfer, and disposal still unsubscribes the current set.
        collection.CollectionChanged -= OnSettingsOverviewCollectionChanged;
        ComposerTemplates = replacement;
        replacement.CollectionChanged += OnSettingsOverviewCollectionChanged;
        collection = replacement;
        rowsRevision = replacementRevision;
        trustedComposerTemplateCollection = replacement;
        trustedComposerTemplateRows = nextRows;
        trustedComposerTemplateRowsRevision = replacementRevision;
        composerTemplateChoices = choices;
        // The complete authenticated source is installed before any observer.
        // New command bindings must see its genuine usable rows immediately.
        composerTemplateSourceNeedsReview = false;
        OnPropertyChanged(nameof(ComposerTemplates));
        if (!Current()) return Readback(templates);
        OnPropertyChanged(nameof(ComposerTemplateChoices));
        if (!Current()) return Readback(templates);
        OnPropertyChanged(nameof(ComposerTemplatePickerLabel));
        if (!Current()) return Readback(templates);
        _ = TryProjectComposerTemplateSelection(
            nextRows.FirstOrDefault(template => template.Id == previousId) ?? nextRows.FirstOrDefault(), input, Current);
        if (!Current()) return Readback(templates);
        ComposerTemplateStatus = nextRows.Length == 0
            ? "No templates are available yet."
            : $"{nextRows.Length} template(s) available.";
        if (Current() && !composerTemplateMetadataRawDirty)
        {
            composerTemplateMetadataOriginalRaw = CaptureComposerTemplateMetadataRaw();
            composerTemplateMetadataOriginalSelectedSource = selectedComposerTemplate;
            composerTemplateMetadataOriginalCatalog = composerTemplateMetadataLatestCatalog;
        }
        return new(templates, nextRows, () => Current() && !composerTemplateSourceNeedsReview);
    }

    [RelayCommand(CanExecute = nameof(CanUseComposerTemplateMetadataCommands))]
    private Task SaveComposerTemplateAsync() =>
        TrackComposerTemplateMetadataOriginalAction(ComposerTemplateMetadataActionKind.Save,
            CaptureComposerTemplateMetadataInput(reserveChoice: true), async original =>
            {
                var product = SaveComposerTemplateCoreAsync(original);
                original.ActualProductActionTask = product;
                await AwaitRetainedComposerTemplateMetadataTaskAsync(product, original.RetainFailure);
                return true;
            });

    private async Task SaveComposerTemplateCoreAsync(ComposerTemplateMetadataOriginalAction original)
    {
        var input = new ComposerTemplateMetadataInput(original.SelectionIntent, original.NameIntent, original.ProjectName);
        var source = original.ActualSelectedSource;
        var rawName = original.EntryRaw.Name!;
        var subject = original.ActualSubmittedSubject!;
        var body = original.ActualSubmittedBody!;
        if (HoldDetachedComposerTemplate(source)) return;
        if (string.IsNullOrWhiteSpace(subject) && string.IsNullOrWhiteSpace(body))
        {
            ComposerTemplateStatus = "Write a subject or body before saving a template.";
            StatusText = "Template not saved";
            return;
        }

        ComposerTemplate saved;
        try
        {
            saved = await AwaitComposerTemplateMetadataLowerAsync(original,
                () => composerTemplateService.SaveObservedAsync(original.RequestedId, rawName, subject, body,
                    CancellationToken.None, original));
        }
        catch (ComposerTemplateLimitException exception)
        {
            ComposerTemplateStatus = exception.Message;
            StatusText = "Composer template exceeds a safe limit";
            AddAudit("TAPAL", "Composer template save held at size limit", exception.GetType().Name);
            return;
        }
        catch (Exception exception) when (IsPrivateDocumentFailure(exception) || exception is InvalidOperationException)
        {
            ComposerTemplateStatus = "The template write may have completed, but Tapal could not verify its saved state. Review private templates before retrying.";
            StatusText = "Composer template result needs review";
            AddAudit("TAPAL", "Composer template save needs review", exception.GetType().Name);
            return;
        }

        var reloaded = await ReloadComposerTemplatesAsync(CancellationToken.None, input, original);
        var savedView = reloaded?.Templates.FirstOrDefault(template => template.Id == saved.Id);
        if (reloaded is null || savedView is null ||
            savedView.Name != saved.Name ||
            savedView.Subject != saved.Subject ||
            savedView.Body != saved.Body ||
            savedView.UpdatedAtUtc != saved.UpdatedAtUtc)
        {
            if (reloaded is not null) original.Readback = ComposerTemplateMetadataReadbackKind.KnownMissingOrDifferent;
            ComposerTemplateStatus = "The template write may have completed, but the saved version is not available in the current list. Review private template storage before retrying.";
            StatusText = "Composer template result needs review";
            AddAudit("TAPAL", "Composer template save needs review", "Saved version not present on readback");
            return;
        }

        original.Readback = ComposerTemplateMetadataReadbackKind.MatchingReturnedRecord;
        var publishedView = reloaded.PublishedRows.FirstOrDefault(template => ComposerTemplateRowMatches(template, saved));
        if (publishedView is not null && reloaded.PublishedRowsCurrent())
            _ = TryProjectComposerTemplateSelection(publishedView, input, reloaded.PublishedRowsCurrent);
        ComposerTemplateStatus = $"Saved template '{saved.Name}'.";
        StatusText = "Composer template saved";
        AddAudit("User", "Composer template saved", "One composer template");
    }

    [RelayCommand(CanExecute = nameof(CanUseComposerTemplateMetadataCommands))]
    private void InsertComposerTemplate()
    {
        if (!CanUseComposerTemplateMetadataCommands || !IsComposerEditable) return;
        if (SelectedComposerTemplate is null)
        {
            ComposerTemplateStatus = "Select a template before inserting it.";
            StatusText = "No template selected";
            return;
        }

        var template = SelectedComposerTemplate!;
        var selection = Volatile.Read(ref composerTemplateSelectionIntentRevision);
        if (HoldDetachedComposerTemplate(template)) return;
        bool Current() => selection == Volatile.Read(ref composerTemplateSelectionIntentRevision) &&
            ReferenceEquals(template, SelectedComposerTemplate) && IsCurrentComposerTemplateRow(template);
        if (!Current()) return;
        if (!IsComposerOpen)
        {
            ComposeNew();
        }
        if (!Current()) return;

        if (string.IsNullOrWhiteSpace(Composer.Subject) && !string.IsNullOrWhiteSpace(template.Subject))
        {
            if (!Composer.TrySetSubjectOwned(template.Subject, Current)) return;
        }
        if (!Current()) return;

        if (!string.IsNullOrWhiteSpace(template.Body))
        {
            if (!Composer.TrySetBodyOwned(string.IsNullOrWhiteSpace(Composer.Body)
                    ? template.Body
                    : $"{Composer.Body.TrimEnd()}{Environment.NewLine}{Environment.NewLine}{template.Body}", Current)) return;
        }
        if (!Current()) return;

        ComposerTemplateStatus = $"Inserted template '{template.Name}'.";
        StatusText = "Composer template inserted";
        AddAudit("User", "Composer template inserted", "One composer template");
    }

    [RelayCommand(CanExecute = nameof(CanUseComposerTemplateMetadataCommands))]
    private Task DeleteComposerTemplateAsync() =>
        TrackComposerTemplateMetadataOriginalAction(ComposerTemplateMetadataActionKind.Delete,
            CaptureComposerTemplateMetadataInput(reserveChoice: true), async original =>
            {
                var product = DeleteComposerTemplateCoreAsync(original);
                original.ActualProductActionTask = product;
                await AwaitRetainedComposerTemplateMetadataTaskAsync(product, original.RetainFailure);
                return true;
            });

    private async Task DeleteComposerTemplateCoreAsync(ComposerTemplateMetadataOriginalAction original)
    {
        var input = new ComposerTemplateMetadataInput(original.SelectionIntent, original.NameIntent, original.ProjectName);
        var source = original.ActualSelectedSource;
        if (HoldDetachedComposerTemplate(source)) return;
        if (source is null)
        {
            ComposerTemplateStatus = "Select a custom template before deleting it.";
            StatusText = "No template selected";
            return;
        }

        if (source.IsBuiltIn)
        {
            ComposerTemplateStatus = "Built-in templates cannot be deleted.";
            StatusText = "Built-in template kept";
            return;
        }

        var id = source.Id;
        var name = source.Name;
        try
        {
            await AwaitComposerTemplateMetadataLowerAsync(original,
                () => composerTemplateService.DeleteObservedAsync(id, CancellationToken.None, original));
        }
        catch (ComposerTemplateLimitException exception)
        {
            ComposerTemplateStatus = exception.Message;
            StatusText = "Composer template exceeds a safe limit";
            AddAudit("TAPAL", "Composer template delete held at size limit", exception.GetType().Name);
            return;
        }
        catch (Exception exception) when (IsPrivateDocumentFailure(exception) || exception is InvalidOperationException)
        {
            ComposerTemplateStatus = "The template deletion may have completed, but Tapal could not verify its saved state. Review private templates before retrying.";
            StatusText = "Composer template result needs review";
            AddAudit("TAPAL", "Composer template delete needs review", exception.GetType().Name);
            return;
        }

        var reloaded = await ReloadComposerTemplatesAsync(CancellationToken.None, input, original);
        if (reloaded is null)
        {
            ComposerTemplateStatus = "The delete may have completed, but private templates could not be read back. Review private template storage before retrying.";
            StatusText = "Composer template result needs review";
            AddAudit("TAPAL", "Composer template delete needs review", "Private templates unavailable on readback");
            return;
        }

        if (reloaded.Templates.Any(template => string.Equals(template.Id, id, StringComparison.OrdinalIgnoreCase)))
        {
            original.Readback = ComposerTemplateMetadataReadbackKind.DeleteStillPresent;
            ComposerTemplateStatus = "The template is still present after deletion. Review private template storage before retrying.";
            StatusText = "Composer template result needs review";
            AddAudit("TAPAL", "Composer template delete needs review", "Deleted template still present on readback");
            return;
        }

        original.Readback = ComposerTemplateMetadataReadbackKind.KnownDeletedAbsent;
        ComposerTemplateStatus = $"Deleted template '{name}'.";
        StatusText = "Composer template deleted";
        AddAudit("User", "Composer template deleted", "One composer template");
    }
}

// Product rows and commands only; the native menu rendering uses the existing
// common MenuFlyout/ControlTheme pattern, without a second selection control.
public sealed class ComposerTemplateChoiceViewModel
{
    internal ComposerTemplateChoiceViewModel(ComposerTemplateViewModel row, ICommand selectCommand)
    {
        Row = row;
        SelectCommand = selectCommand;
    }
    public ComposerTemplateViewModel Row { get; }
    public ICommand SelectCommand { get; }
    public string Name => Row.Name;
    public string Detail => Row.Detail;
}
