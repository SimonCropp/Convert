/// <summary>Markdown to HTML and Word, and HTML to Markdown.</summary>
static class MarkdownRunner
{
    const int maxTextChars = 500_000;

    /// <param name="mermaid">Draws Mermaid fences, when Naiad was loaded for this file.</param>
    public static string ToHtml(string markdown, MarkdownFencedCodeBlockRenderer? mermaid = null)
    {
        Guard(markdown);
        var options = MarkdownRendererPresets.CreateStrictMinimal(MarkdownProfile.Portable);
        options.MarkdownOverflowHandling = OverflowHandling.Throw;
        if (mermaid is not null)
        {
            options.FencedCodeBlockRenderers.Add(mermaid);
        }

        return MarkdownRenderer.RenderBodyHtml(markdown, options);
    }

    public static (string Markdown, IReadOnlyList<string> Notes) FromHtml(string html)
    {
        Guard(html);
        OfficeConversionReport? report = null;
        var options = HtmlMarkdownExportOptions.CreatePortableProfile();
        options.LossPolicy = OfficeLossPolicy.Report;
        options.OnReport = _ => report = _;
        var converted = HtmlConversionDocument.Parse(html).ToMarkdown(options);
        return (converted.ToMarkdown(), Reports.Notes(report));
    }

    /// <param name="drawMermaid">Whether Naiad was loaded for this file, to draw its Mermaid fences.</param>
    public static async Task<(byte[] Bytes, IReadOnlyList<string> Notes)> ToDocxAsync(string markdown, bool drawMermaid, IProgress<ConversionProgress> progress, Cancel cancel)
    {
        Guard(markdown);
        var document = MarkdownDocument.Parse(markdown);
        var notes = new List<string>();
        if (drawMermaid)
        {
            await MermaidBlocks.DrawAsync(document, notes, progress, cancel);
        }

        progress.Report(new("Writing", "Word"));
        await using var word = document.ToWord(
            new()
            {
                LossPolicy = OfficeLossPolicy.Report,
                PreferNarrativeSingleLineDefinitions = true
            },
            cancel);
        return (word.ToBytes(), notes);
    }

    static void Guard(string text)
    {
        if (text.Length > maxTextChars)
        {
            throw new UserInputException($"Text input is limited to {maxTextChars:N0} characters in the browser.");
        }
    }
}
