using System.Net;
using System.Text;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

internal enum ComposerAttachmentMetadataAdmission
{
    Allowed,
    ExistingDraftUnadmittable,
    CandidateExceedsTextBudget,
    CandidateInvalidMetadata
}

// One intake owns this cache. Field strings are immutable, so reference identity
// is an exact key; attachment metadata is deliberately never cached.
internal sealed class ComposerAttachmentSendProjectionCache
{
    private ComposeDraftViewModel? composer;
    private string? from;
    private string? to;
    private string? cc;
    private string? bcc;
    private string? subject;
    private string? body;
    private long projectedCharacters;
    private bool hasEntry;

    internal bool TryGet(ComposeDraftViewModel currentComposer, string? currentFrom,
        string? currentTo, string? currentCc, string? currentBcc,
        string? currentSubject, string? currentBody, out long characters)
    {
        if (hasEntry && ReferenceEquals(composer, currentComposer) &&
            ReferenceEquals(from, currentFrom) && ReferenceEquals(to, currentTo) &&
            ReferenceEquals(cc, currentCc) && ReferenceEquals(bcc, currentBcc) &&
            ReferenceEquals(subject, currentSubject) && ReferenceEquals(body, currentBody))
        {
            characters = projectedCharacters;
            return true;
        }

        characters = 0;
        return false;
    }

    internal void Store(ComposeDraftViewModel currentComposer, string? currentFrom,
        string? currentTo, string? currentCc, string? currentBcc,
        string? currentSubject, string? currentBody, long characters)
    {
        composer = currentComposer;
        from = currentFrom;
        to = currentTo;
        cc = currentCc;
        bcc = currentBcc;
        subject = currentSubject;
        body = currentBody;
        projectedCharacters = characters;
        hasEntry = true;
    }
}

// Synchronous UI-thread capture for Save/Schedule and Send/Undo. The returned
// owner must outlive any destination lookup or bounded serialization.
internal static class ComposerDraftSaveCapture
{
    // Check a prospective attachment against the same text projection that
    // Capture sends to DraftRequestCapture, without cloning attachment bytes.
    internal static ComposerAttachmentMetadataAdmission EvaluateAttachmentMetadata(
        ComposeDraftViewModel composer,
        string fileName,
        string contentType,
        ComposerAttachmentSendProjectionCache projectionCache,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(projectionCache);
        token.ThrowIfCancellationRequested();
        if (composer is null || composer.Attachments.Count >= DraftRequestCapture.MaximumAttachments)
            return ComposerAttachmentMetadataAdmission.ExistingDraftUnadmittable;
        if (fileName is null || contentType is null ||
            fileName.Length > DraftRequestCapture.MaximumReferenceCharacters ||
            contentType.Length > DraftRequestCapture.MaximumReferenceCharacters ||
            string.IsNullOrWhiteSpace(contentType))
            return ComposerAttachmentMetadataAdmission.CandidateInvalidMetadata;

        try
        {
            ValidateScalar(fileName, token);
            ValidateScalar(contentType, token);
        }
        catch (InvalidOperationException)
        {
            return ComposerAttachmentMetadataAdmission.CandidateInvalidMetadata;
        }

        try
        {
            var from = composer.From;
            var rawTo = composer.To;
            var rawCc = composer.Cc;
            var rawBcc = composer.Bcc;
            var subject = composer.Subject;
            var body = composer.Body;
            if (!projectionCache.TryGet(composer, from, rawTo, rawCc, rawBcc,
                    subject, body, out var projectedCharacters))
            {
                try
                {
                    projectedCharacters = ProjectSendBaseCharacters(
                        from, rawTo, rawCc, rawBcc, subject, body, token);
                }
                catch (InvalidOperationException)
                {
                    projectedCharacters = -1;
                }

                projectionCache.Store(composer, from, rawTo, rawCc, rawBcc,
                    subject, body, projectedCharacters);
            }

            if (projectedCharacters < 0)
                return ComposerAttachmentMetadataAdmission.ExistingDraftUnadmittable;

            var remaining = DraftRequestCapture.MaximumTextCharacters - projectedCharacters;
            foreach (var attachment in composer.Attachments)
            {
                if (attachment is null || attachment.Content is null ||
                    !ConsumeExistingMetadata(attachment.FileName, attachment.ContentType))
                    return ComposerAttachmentMetadataAdmission.ExistingDraftUnadmittable;
            }

            return Consume(fileName) && Consume(contentType)
                ? ComposerAttachmentMetadataAdmission.Allowed
                : ComposerAttachmentMetadataAdmission.CandidateExceedsTextBudget;

            bool Consume(string value)
            {
                if (value.Length > remaining) return false;
                remaining -= value.Length;
                return true;
            }

            bool ConsumeExistingMetadata(string name, string mediaType)
            {
                if (name is null || mediaType is null ||
                    name.Length > DraftRequestCapture.MaximumReferenceCharacters ||
                    mediaType.Length > DraftRequestCapture.MaximumReferenceCharacters ||
                    string.IsNullOrWhiteSpace(mediaType))
                    return false;
                ValidateScalar(name, token);
                ValidateScalar(mediaType, token);
                return Consume(name) && Consume(mediaType);
            }
        }
        catch (InvalidOperationException)
        {
            return ComposerAttachmentMetadataAdmission.ExistingDraftUnadmittable;
        }
    }

    private static long ProjectSendBaseCharacters(string? from, string? rawTo,
        string? rawCc, string? rawBcc, string? subject, string? body,
        CancellationToken token)
    {
        if (from is null || rawTo is null || rawCc is null || rawBcc is null ||
            subject is null || body is null) throw Invalid();

        long rawCharacters = 0;
        foreach (var value in new[] { from, rawTo, rawCc, rawBcc, subject, body })
        {
            rawCharacters += value.Length;
            if (rawCharacters > DraftRequestCapture.MaximumTextCharacters) throw Limit();
            ValidateScalar(value, token);
        }

        if (from.Length > DraftRequestCapture.MaximumOrdinaryCharacters ||
            subject.Length > DraftRequestCapture.MaximumOrdinaryCharacters) throw Limit();

        var recipients = 0;
        var to = Addresses(rawTo, ref recipients, token);
        var cc = Addresses(rawCc, ref recipients, token);
        var bcc = Addresses(rawBcc, ref recipients, token);
        var html = Html(body, token);
        var projectedSubject = string.IsNullOrWhiteSpace(subject) ? "(No subject)" : subject.Trim();
        long projectedCharacters = 0;
        if (!Consume(from) || !Consume(projectedSubject) || !Consume(body) || !Consume(html))
            throw Limit();
        foreach (var address in to)
            if (!Consume(address)) throw Limit();
        foreach (var address in cc)
            if (!Consume(address)) throw Limit();
        foreach (var address in bcc)
            if (!Consume(address)) throw Limit();
        return projectedCharacters;

        bool Consume(string value)
        {
            if (value.Length > DraftRequestCapture.MaximumTextCharacters - projectedCharacters)
                return false;
            projectedCharacters += value.Length;
            return true;
        }
    }

    internal static DraftRequestCapture Capture(ComposeDraftViewModel composer, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(composer);
        token.ThrowIfCancellationRequested();
        var from = composer.From;
        var rawTo = composer.To;
        var rawCc = composer.Cc;
        var rawBcc = composer.Bcc;
        var subject = composer.Subject;
        var body = composer.Body;
        long rawCharacters = 0;
        foreach (var text in new[] { from, rawTo, rawCc, rawBcc, subject, body })
        {
            if (text is null) throw Invalid();
            rawCharacters += text.Length;
            if (rawCharacters > DraftRequestCapture.MaximumTextCharacters) throw Limit();
            ValidateScalar(text, token);
        }
        if (from.Length > DraftRequestCapture.MaximumOrdinaryCharacters ||
            subject.Length > DraftRequestCapture.MaximumOrdinaryCharacters) throw Limit();
        var count = composer.Attachments.Count;
        if (count > DraftRequestCapture.MaximumAttachments) throw Limit();
        var attachments = new RemoteAttachment[count];
        var attachmentBytes = 0;
        for (var index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            var item = composer.Attachments[index];
            if (item is null || item.Content is null) throw Invalid();
            if (item.Content.Length > DraftRequestCapture.MaximumAttachmentBytes ||
                item.Content.Length > DraftRequestCapture.MaximumAggregateAttachmentBytes - attachmentBytes) throw Limit();
            attachmentBytes += item.Content.Length;
            attachments[index] = new(item.FileName, item.ContentType, item.Content);
        }
        if (composer.Attachments.Count != count) throw Invalid();
        var recipients = 0;
        var to = Addresses(rawTo, ref recipients, token);
        var cc = Addresses(rawCc, ref recipients, token);
        var bcc = Addresses(rawBcc, ref recipients, token);
        var html = Html(body, token);
        // Domain capture owns the bytes before this synchronous method returns.
        return DraftRequestCapture.Capture(new(from, to, cc, bcc,
            string.IsNullOrWhiteSpace(subject) ? "(No subject)" : subject.Trim(), body, html,
            Array.AsReadOnly(attachments)), token);
    }

    private static IReadOnlyList<string> Addresses(string value, ref int count, CancellationToken token)
    {
        var result = new List<string>();
        var start = 0;
        for (var index = 0; index <= value.Length; index++)
        {
            if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
            if (index < value.Length && value[index] is not (',' or ';' or '\r' or '\n')) continue;
            var entry = value.AsSpan(start, index - start).Trim();
            start = index + 1;
            if (entry.IsEmpty) continue;
            if (entry.Length > DraftRequestCapture.MaximumReferenceCharacters ||
                count >= DraftRequestCapture.MaximumRecipients) throw Limit();
            count++;
            result.Add(entry.ToString());
        }
        return Array.AsReadOnly(result.ToArray());
    }

    // Same paragraph/list/quote and simple inline formatting as the existing
    // composer renderer, with no all-lines array and a bound before each append.
    private static string Html(string body, CancellationToken token)
    {
        var normalized = body.ReplaceLineEndings("\n");
        using var output = new BoundedHtmlWriter(token);
        var inList = false;
        var inQuote = false;
        var start = 0;
        while (start <= normalized.Length)
        {
            token.ThrowIfCancellationRequested();
            var end = normalized.IndexOf('\n', start);
            if (end < 0) end = normalized.Length;
            var line = normalized.AsSpan(start, end - start).TrimEnd();
            start = end + 1;
            if (line.IsEmpty) { CloseList(); CloseQuote(); continue; }
            if (line.StartsWith("- ", StringComparison.Ordinal))
            {
                CloseQuote();
                if (!inList) { output.Write("<ul>"); inList = true; }
                output.Write("<li>"); Inline(line[2..].ToString()); output.Write("</li>");
            }
            else if (line.StartsWith("> ", StringComparison.Ordinal))
            {
                CloseList();
                if (!inQuote) { output.Write("<blockquote>"); inQuote = true; }
                else output.Write("<br/>");
                Inline(line[2..].ToString());
            }
            else
            {
                CloseList(); CloseQuote();
                output.Write("<p>"); Inline(line.ToString()); output.Write("</p>");
            }
        }
        CloseList(); CloseQuote();
        return output.Count == 0 ? "<p></p>" : output.ToString();

        void CloseList() { if (inList) { output.Write("</ul>"); inList = false; } }
        void CloseQuote() { if (inQuote) { output.Write("</blockquote>"); inQuote = false; } }
        void Inline(string text)
        {
            for (var index = 0; index < text.Length;)
            {
                token.ThrowIfCancellationRequested();
                if (index + 1 < text.Length && text[index] == '*' && text[index + 1] == '*')
                {
                    var end = text.IndexOf("**", index + 2, StringComparison.Ordinal);
                    if (end > index + 2)
                    {
                        output.Write("<strong>"); WebUtility.HtmlEncode(text[(index + 2)..end], output);
                        output.Write("</strong>"); index = end + 2; continue;
                    }
                }
                if (text[index] == '_')
                {
                    var end = text.IndexOf('_', index + 1);
                    if (end > index + 1)
                    {
                        output.Write("<em>"); WebUtility.HtmlEncode(text[(index + 1)..end], output);
                        output.Write("</em>"); index = end + 1; continue;
                    }
                }
                // Encode a Unicode scalar together; splitting a valid surrogate
                // pair into two HtmlEncode calls loses the original character.
                var width = char.IsHighSurrogate(text[index]) && index + 1 < text.Length &&
                    char.IsLowSurrogate(text[index + 1]) ? 2 : 1;
                WebUtility.HtmlEncode(text.Substring(index, width), output);
                index += width;
            }
        }
    }

    private static void ValidateScalar(string value, CancellationToken token)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
            var character = value[index];
            if (char.IsLowSurrogate(character) || char.IsHighSurrogate(character) &&
                (++index >= value.Length || !char.IsLowSurrogate(value[index]))) throw Invalid();
        }
    }

    private sealed class BoundedHtmlWriter(CancellationToken token) : TextWriter
    {
        private readonly StringBuilder builder = new();
        public override Encoding Encoding => Encoding.UTF8;
        internal int Count => builder.Length;
        public override void Write(char value) { Admit(1); builder.Append(value); }
        public override void Write(string? value) { if (value is not null) { Admit(value.Length); builder.Append(value); } }
        public override void Write(char[] buffer, int index, int count) => Write(buffer.AsSpan(index, count));
        public override void Write(ReadOnlySpan<char> value) { Admit(value.Length); builder.Append(value); }
        public override string ToString() => builder.ToString();
        private void Admit(int length)
        {
            token.ThrowIfCancellationRequested();
            if (length > DraftRequestCapture.MaximumTextCharacters - builder.Length) throw Limit();
        }
    }

    private static InvalidOperationException Limit() => new("The complete message exceeds the local payload limits. The composer was left unchanged.");
    private static InvalidOperationException Invalid() => new("The message contains invalid text or attachment data. The composer was left unchanged.");
}
