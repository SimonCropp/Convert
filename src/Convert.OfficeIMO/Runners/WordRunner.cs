using System.Net;
using OfficeIMO.Excel.Pdf;
using OfficeIMO.PowerPoint;
using OfficeIMO.PowerPoint.Pdf;
using OfficeIMO.Publisher;
using OfficeIMO.Publisher.Pdf;
using OfficeIMO.Word;
using OfficeIMO.Word.Pdf;

/// <summary>
/// docx/xlsx/pptx/pub/html/md/txt to PDF, after OfficeIMO's own browser converter.
///
/// One method per format, and the dispatcher names only OfficeIMO.Core and OfficeIMO.Pdf types (which
/// every route loads): Mono resolves a method's locals when it first interprets it, so a single switch
/// holding an ExcelDocument local would make Word to PDF load OfficeIMO.Excel.
/// </summary>
static class WordRunner
{
    // Browser budgets OfficeIMO's converter uses.
    const long maxPackageBytes = 25L * 1024 * 1024;
    const int maxPreviewRowsPerSheet = 250;

    /// <param name="diagramFonts">The faces Skia draws Mermaid fences with, when Naiad was loaded for a Markdown file.</param>
    public static (byte[] Bytes, IReadOnlyList<string> Notes) ToPdf(Document document, OfficeImoPdfOptions options, OfficeImoFonts.FontSet fonts, SkiaFonts.Faces? diagramFonts, Cancel cancel)
    {
        var pdfOptions = PdfProfiles.Create(options.Profile, fonts);
        var notes = new List<string>();
        OfficeConversionReport? report = null;
        Action<OfficeConversionReport> onReport = _ => report = _;
        using var pdf = document.Type.Id switch
        {
            "docx" => Word(document, pdfOptions, onReport, cancel),
            "xlsx" => Excel(document, pdfOptions, options.QuickPreview, onReport, cancel),
            "pptx" => PowerPoint(document, pdfOptions, onReport, cancel),
            "pub" => Publisher(document, pdfOptions, fonts, onReport, cancel),
            "html" => Html(document, pdfOptions, onReport, cancel),
            "md" => Markdown(document, pdfOptions, diagramFonts, notes, onReport, cancel),
            "txt" => PlainText(document, pdfOptions, onReport, cancel),
            _ => throw new NotSupportedException($"OfficeIMO does not convert {document.Type.DisplayName} to PDF here.")
        };
        cancel.ThrowIfCancellationRequested();
        var bytes = pdf.ToBytes(
            new()
            {
                LossPolicy = OfficeLossPolicy.Report
            },
            cancel);
        return (bytes, [.. notes, .. Reports.Notes(report)]);
    }

    static PdfDocument Word(Document document, PdfCreateOptions pdfOptions, Action<OfficeConversionReport> onReport, Cancel cancel)
    {
        using var stream = new MemoryStream(document.Bytes, writable: false);
        using var word = WordDocument.Load(
            stream,
            new()
            {
                MaxInputBytes = maxPackageBytes
            });
        return word.ToPdf(
            new()
            {
                LossPolicy = OfficeLossPolicy.Report,
                OnReport = onReport,
                PdfOptions = Portable(pdfOptions),
                // OfficeIMO 4 draws comments in a markup pane beside a scaled-down page; 3.x drew revisions in
                // the text and left comments out.
                Markup = WordPdfMarkupView.Inline
            },
            cancel);
    }

    static PdfDocument Excel(Document document, PdfCreateOptions pdfOptions, bool quickPreview, Action<OfficeConversionReport> onReport, Cancel cancel)
    {
        using var stream = new MemoryStream(document.Bytes, writable: false);
        using var excel = ExcelDocument.Load(
            stream,
            new()
            {
                AccessMode = OfficeDocumentAccessMode.ReadOnly,
                PackageSecurity = Security()
            });
        return excel.ToPdf(
            new()
            {
                LossPolicy = OfficeLossPolicy.Report,
                OnReport = onReport,
                PdfOptions = Portable(pdfOptions),
                MaxRowsPerSheet = quickPreview ? maxPreviewRowsPerSheet : null,
                WorksheetRead = quickPreview ? ExcelPdfWorksheetRead.Bounded : ExcelPdfWorksheetRead.Full
            },
            cancel);
    }

    static PdfDocument PowerPoint(Document document, PdfCreateOptions pdfOptions, Action<OfficeConversionReport> onReport, Cancel cancel)
    {
        using var stream = new MemoryStream(document.Bytes, writable: false);
        using var presentation = PowerPointDocument.Load(
            stream,
            new()
            {
                AccessMode = OfficeDocumentAccessMode.ReadOnly,
                PackageSecurity = Security()
            });
        return presentation.ToPdf(
            new()
            {
                LossPolicy = OfficeLossPolicy.Report,
                OnReport = onReport,
                PdfOptions = Portable(pdfOptions),
                WarnOnPictureAspectRatioDistortion = true
            },
            cancel);
    }

    static PdfDocument Publisher(Document document, PdfCreateOptions pdfOptions, OfficeImoFonts.FontSet fonts, Action<OfficeConversionReport> onReport, Cancel cancel)
    {
        var load = new PublisherLoadOptions
        {
            MaxInputBytes = maxPackageBytes,
            MaxPages = 128,
            MaxTotalImageBytes = 32 * 1024 * 1024,
            Fonts = fonts.Layout()
        };
        var publication = PublisherDocument.Load(document.Bytes, load, cancel);
        return publication.ToPdf(
            new()
            {
                LossPolicy = OfficeLossPolicy.Report,
                OnReport = onReport,
                PdfOptions = pdfOptions
            },
            cancel);
    }

    // Markdown and plain text go through the HTML layout: OfficeIMO's plain-text importer is internal.
    static PdfDocument Markdown(Document document, PdfCreateOptions pdfOptions, SkiaFonts.Faces? diagramFonts, List<string> notes, Action<OfficeConversionReport> onReport, Cancel cancel)
    {
        var mermaid = diagramFonts is null ? null : MermaidBlocks.HtmlRenderer(diagramFonts, notes);
        return Html($"<html><body>{MarkdownRunner.ToHtml(document.Text, mermaid)}</body></html>", pdfOptions, onReport, cancel);
    }

    static PdfDocument PlainText(Document document, PdfCreateOptions pdfOptions, Action<OfficeConversionReport> onReport, Cancel cancel) =>
        Html($"<html><body><pre style=\"white-space: pre-wrap; font-family: inherit\">{WebUtility.HtmlEncode(document.Text)}</pre></body></html>", pdfOptions, onReport, cancel);

    static PdfDocument Html(Document document, PdfCreateOptions pdfOptions, Action<OfficeConversionReport> onReport, Cancel cancel) =>
        Html(document.Text, pdfOptions, onReport, cancel);

    static PdfDocument Html(string html, PdfCreateOptions pdfOptions, Action<OfficeConversionReport> onReport, Cancel cancel)
    {
        try
        {
            return LayOutHtml(html, pdfOptions, onReport, cancel);
        }
        catch (Exception exception) when (HtmlTableDisplay.IsSpanFailure(exception))
        {
            return LayOutHtml(HtmlTableDisplay.AsTables(html), pdfOptions, onReport, cancel);
        }
    }

    static PdfDocument LayOutHtml(string html, PdfCreateOptions pdfOptions, Action<OfficeConversionReport> onReport, Cancel cancel) =>
        HtmlConversionDocument.Parse(html)
            .ToPdf(
            new()
            {
                LossPolicy = OfficeLossPolicy.Report,
                OnReport = onReport,
                PdfOptions = Portable(pdfOptions)
            },
            cancel);

    // Word, Excel, PowerPoint and HTML: the bundled Aptos (registered by PdfProfiles) for text that names
    // no font, and nothing read from the host.
    static PdfCreateOptions Portable(PdfCreateOptions options)
    {
        options.FontFamily = OfficeImoFonts.Family;
        options.ResourcePolicy = PdfResourcePolicy.CreatePortableDeterministic();
        return options;
    }

    internal static OfficePackageSecurityOptions Security()
    {
        var options = OfficePackageSecurityOptions.SecureDefaults;
        options.MaxPackageBytes = maxPackageBytes;
        options.MaxPartCount = 5_000;
        options.MaxPartUncompressedBytes = 32L * 1024 * 1024;
        options.MaxTotalUncompressedBytes = 128L * 1024 * 1024;
        options.MaxCompressionRatio = 200;
        return options;
    }
}

/// <summary>
/// OfficeIMO diagnostics as result notes: each message once, leaving out what neither warns nor reports a
/// loss (the bytes each embedded font costs). The message alone: the diagnostic has no readable
/// <c>ToString</c>, and its location is mostly an internal name. Names only OfficeIMO.Core, which every
/// route loads.
/// </summary>
static class Reports
{
    public static List<string> Notes(OfficeConversionReport? report) =>
        report is null
            ? []
            :
            [
                .. report.Diagnostics
                    .Where(_ => _.Severity != OfficeDiagnosticSeverity.Information || _.LossKind != OfficeConversionLossKind.None)
                    .Select(_ => _.Message)
                    .Distinct()
            ];
}

/// <summary>The PDF writer settings, per profile, with the Aptos faces embedded for every family.</summary>
static class PdfProfiles
{
    public static PdfCreateOptions Create(PdfProfile profile, OfficeImoFonts.FontSet fonts)
    {
        var options = new PdfCreateOptions
        {
            DefaultFont = PdfStandardFont.Helvetica,
            FileVersion = PdfFileVersion.Pdf17,
            ObjectSerializationMode = PdfObjectSerializationMode.ForwardOnly,
            TaggedStructureMode = PdfTaggedStructureMode.CatalogMarkers,
            TextShapingMode = PdfTextShapingMode.LatinLigatures
        };
        switch (profile)
        {
            case PdfProfile.Archive:
                options
                    .PdfA(PdfComplianceProfile.PdfA2B, "und")
                    .RequireCompliance(PdfComplianceProfile.PdfA2B);
                break;
            case PdfProfile.Accessible:
                options.PdfUa(PdfComplianceProfile.PdfUa1, "und");
                break;
        }

        var family = fonts.PdfFamily();
        options.RegisterFontFamily(PdfStandardFont.Helvetica, family);
        options.RegisterNamedFontFamily(family);
        foreach (var alias in OfficeImoFonts.FontSet.Aliases)
        {
            options.RegisterFontFamilySubstitution(alias, OfficeImoFonts.Family);
        }

        return options;
    }
}
