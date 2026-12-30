namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private static IReadOnlyList<ComposerPreviewBlockViewModel> BuildComposerFormattedPreviewBlocks(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return [];
        }

        var blocks = new List<ComposerPreviewBlockViewModel>();
        foreach (var rawLine in body.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = rawLine.TrimEnd();
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (line.StartsWith("- ", StringComparison.Ordinal))
            {
                blocks.Add(new ComposerPreviewBlockViewModel(
                    ComposerPreviewBlockKind.Bullet,
                    BuildComposerPreviewInlines(line[2..])));
                continue;
            }

            if (line.StartsWith("> ", StringComparison.Ordinal))
            {
                blocks.Add(new ComposerPreviewBlockViewModel(
                    ComposerPreviewBlockKind.Quote,
                    BuildComposerPreviewInlines(line[2..])));
                continue;
            }

            blocks.Add(new ComposerPreviewBlockViewModel(
                ComposerPreviewBlockKind.Paragraph,
                BuildComposerPreviewInlines(line)));
        }

        return blocks;
    }

    private static IReadOnlyList<ComposerPreviewInlineViewModel> BuildComposerPreviewInlines(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [new ComposerPreviewInlineViewModel(string.Empty, isBold: false, isItalic: false)];
        }

        var inlines = new List<ComposerPreviewInlineViewModel>();
        var plainStart = 0;

        void FlushPlain(int end)
        {
            if (end <= plainStart)
            {
                return;
            }

            inlines.Add(new ComposerPreviewInlineViewModel(text[plainStart..end], isBold: false, isItalic: false));
        }

        for (var index = 0; index < text.Length;)
        {
            if (index + 1 < text.Length &&
                text[index] == '*' &&
                text[index + 1] == '*')
            {
                var end = text.IndexOf("**", index + 2, StringComparison.Ordinal);
                if (end > index + 2)
                {
                    FlushPlain(index);
                    inlines.Add(new ComposerPreviewInlineViewModel(text[(index + 2)..end], isBold: true, isItalic: false));
                    index = end + 2;
                    plainStart = index;
                    continue;
                }
            }

            if (text[index] == '_')
            {
                var end = text.IndexOf('_', index + 1);
                if (end > index + 1)
                {
                    FlushPlain(index);
                    inlines.Add(new ComposerPreviewInlineViewModel(text[(index + 1)..end], isBold: false, isItalic: true));
                    index = end + 1;
                    plainStart = index;
                    continue;
                }
            }

            index++;
        }

        FlushPlain(text.Length);
        return inlines.Count == 0
            ? [new ComposerPreviewInlineViewModel(text, isBold: false, isItalic: false)]
            : inlines;
    }

}
