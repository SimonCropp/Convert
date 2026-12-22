using OfficeIMO.Html;
using OfficeIMO.Html.Pdf;
using OfficeIMO.Pdf;

/// <summary>
/// Every conversion runs on desktop .NET against a real input (Krilla and ImageSharp have desktop
/// natives). The Browser pack's canvas conversions need a browser and run in <see cref="BrowserTests"/>;
/// Publisher has no sample file.
/// </summary>
public class ConversionTests
{
    static ConversionRegistry Registry => Fixtures.Registry;

    public static IEnumerable<string> Ids() =>
        Registry.Conversions
            .Where(_ => _.Tool.Id != "browser" && _.Source != FileTypes.Pub)
            .Select(_ => _.Id)
            .Order(StringComparer.Ordinal);

    [Test]
    [MethodDataSource(nameof(Ids))]
    public async Task Runs(string id)
    {
        var conversion = Registry.Conversions.Single(_ => _.Id == id);
        var source = await Inputs.ForAsync(conversion.Source);
        var output = await conversion.RunAsync(
            source,
            conversion.CreateOptions(),
            new Progress<ConversionProgress>(),
            Cancel.None);

        await Assert.That(output.Parts.Count).IsGreaterThan(0);
        foreach (var part in output.Parts)
        {
            await Assert.That(part.Bytes.Length).IsGreaterThan(0);
            await Assert.That(part.Type).IsEqualTo(conversion.Target);
        }

        if (conversion.Target == FileTypes.Png)
        {
            await Assert.That(output.Parts[0].Bytes[..4]).IsEquivalentTo(new byte[] { 0x89, 0x50, 0x4E, 0x47 });
        }

        if (conversion.Target == FileTypes.Pdf)
        {
            await Assert.That(Encoding.ASCII.GetString(output.Parts[0].Bytes, 0, 4)).IsEqualTo("%PDF");
        }
    }

    // Text results are deterministic enough to read: these are snapshotted.
    [Test]
    [Arguments("md-html-markdig")]
    [Arguments("md-html-officeimo")]
    [Arguments("mermaid-svg-naiad")]
    [Arguments("geojson-wkt-geoconvert")]
    [Arguments("kml-geojson-geoconvert")]
    [Arguments("geojson-gpx-geoconvert")]
    [Arguments("xlsx-html-morph")]
    [Arguments("docx-md-morph")]
    [Arguments("html-md-officeimo")]
    [Arguments("pdf-txt-officeimo")]
    [Arguments("pdf-md-officeimo")]
    [Arguments("json-yaml-yamldotnet")]
    [Arguments("json-toml-tomlyn")]
    [Arguments("json-xml-dotnet")]
    [Arguments("json-csv-dotnet")]
    [Arguments("yaml-json-yamldotnet")]
    [Arguments("toml-json-tomlyn")]
    [Arguments("xml-json-dotnet")]
    [Arguments("tsv-json-dotnet")]
    [Arguments("xlsx-csv-officeimo")]
    public async Task TextOutput(string id)
    {
        var conversion = Registry.Conversions.Single(_ => _.Id == id);
        var source = await Inputs.ForAsync(conversion.Source);
        var output = await conversion.RunAsync(source, conversion.CreateOptions(), new Progress<ConversionProgress>(), Cancel.None);
        await Verify(ScrubPageWidth(output.Parts[0].Text), conversion.Target == FileTypes.Wkt ? "txt" : conversion.Target.Extension.TrimStart('.'))
            .UseParameters(id);
    }

    // Morph sizes a sheet's page from its column widths, which Excel counts in the default font's
    // characters: the width depends on whether Calibri is installed (it is not on CI runners).
    static string ScrubPageWidth(string text) =>
        Regex.Replace(text, @"(<body [^>]*max-width: )[\d.]+pt", "$1{scrubbed}");

    [Test]
    public async Task MermaidParseErrorIsUserInput()
    {
        var conversion = Registry.Conversions.Single(_ => _.Id == "mermaid-svg-naiad");
        var source = Document.FromText("bad.mmd", "flowchart LR\n  A[unclosed -->", FileTypes.Mermaid);
        await Assert.That(async () => await conversion.RunAsync(source, conversion.CreateOptions(), new Progress<ConversionProgress>(), Cancel.None))
            .Throws<UserInputException>();
    }

    [Test]
    public async Task DamagedPdfIsUserInput()
    {
        var conversion = Registry.Conversions.Single(_ => _.Id == "pdf-txt-officeimo");
        var source = new Document("bad.pdf", "%PDF-1.7\nnot a PDF"u8.ToArray(), FileTypes.Pdf);
        await Assert.That(async () => await conversion.RunAsync(source, conversion.CreateOptions(), new Progress<ConversionProgress>(), Cancel.None))
            .Throws<UserInputException>();
    }

    // OfficeIMO's diagnostics read as their messages, without the font-embedding byte counts.
    [Test]
    public async Task OfficeImoNotesAreMessages()
    {
        var conversion = Registry.Conversions.Single(_ => _.Id == "docx-pdf-officeimo");
        var output = await conversion.RunAsync(await Inputs.ForAsync(FileTypes.Docx), conversion.CreateOptions(), new Progress<ConversionProgress>(), Cancel.None);
        await Assert.That(output.Notes).Contains(_ => _.Contains("'Century Gothic' was substituted", StringComparison.Ordinal));
        await Assert.That(output.Notes).DoesNotContain(_ => _.StartsWith("OfficeIMO.", StringComparison.Ordinal));
        await Assert.That(output.Notes).DoesNotContain(_ => _.Contains("font-stream bytes", StringComparison.Ordinal));
    }

    const string blockTablePage =
        """
        <html><head><style>table{display:block;overflow-x:auto}</style></head><body>
        <table><tr><td colspan="2">Spanned heading</td></tr><tr><td>Left cell</td><td>Right cell</td></tr></table>
        </body></html>
        """;

    // When this fails, OfficeIMO converts these tables itself (https://github.com/EvotecIT/OfficeIMO/pull/4676 has
    // shipped): delete HtmlTableDisplay, its use in WordRunner.Html, and this test.
    [Test]
    public async Task OfficeImoStillRejectsSpansInBlockTables()
    {
        var exception = await Assert.That(() => HtmlConversionDocument.Parse(blockTablePage).ToPdf(new()))
            .Throws<ArgumentException>();
        await Assert.That(exception!.Message).StartsWith("Canvas structure spans are valid only for table cells");
    }

    [Test]
    public async Task HtmlWithSpansInBlockTablesConverts()
    {
        var conversion = Registry.Conversions.Single(_ => _.Id == "html-pdf-officeimo");
        var source = Document.FromText("table.html", blockTablePage, FileTypes.Html);
        var output = await conversion.RunAsync(source, conversion.CreateOptions(), new Progress<ConversionProgress>(), Cancel.None);
        using var pdf = PdfDocument.Load(output.Parts.Single().Bytes);
        var text = pdf.ExtractText();
        await Assert.That(text).Contains("Spanned heading");
        await Assert.That(text).Contains("Right cell");
    }
}

/// <summary>A real input for each type: a published sample, or a conversion of one.</summary>
static class Inputs
{
    static readonly Dictionary<string, Task<Document>> cache = [];
    static readonly Lock gate = new();

    public static Task<Document> ForAsync(FileType type)
    {
        lock (gate)
        {
            if (!cache.TryGetValue(type.Id, out var task))
            {
                task = CreateAsync(type);
                cache[type.Id] = task;
            }

            return task;
        }
    }

    static async Task<Document> CreateAsync(FileType type)
    {
        switch (type.Id)
        {
            case "docx" or "xlsx" or "pptx":
                return Sample($"_content/Morph.Blazor/sample/sample{type.Extension}", type);
            case "md":
                return Sample("_content/Convert.Markdig/samples/readme.md", type);
            case "mermaid":
                return Sample("_content/Convert.Naiad/samples/flowchart.mmd", type);
            case "json" or "yaml" or "toml" or "xml" or "tsv":
                return Sample($"_content/Convert.Data/samples/planets{type.Extension}", type);
            case "geojson":
                return Sample("_content/Convert.Geo/samples/europe.geojson", type);
            case "html":
                return Document.FromText(
                    "page.html",
                    "<html><body><h1>Title</h1><p>Some <b>bold</b> and <i>italic</i> text.</p><ul><li>One</li><li>Two</li></ul><table><tr><th>A</th><th>B</th></tr><tr><td>1</td><td>2</td></tr></table></body></html>",
                    type);
            case "pdf":
                return Sample("_content/Convert.Browser/samples/sample.pdf", type);
            case "png":
                return await ConvertAsync("mermaid-png-naiad");
            case "svg":
                return await ConvertAsync("mermaid-svg-naiad");
            case "txt":
                return Document.FromText(
                    "notes.txt",
                    """
                    Shopping list

                      - Bread
                      - Café au lait
                      - 牛乳

                    A long line that should wrap rather than run off the edge of the page when it is laid out as PDF.

                    """,
                    type);
            case "wbmp":
                return new("sample.wbmp", Wbmp(), type);
            default:
                if (type.Group == FileGroup.Images)
                {
                    return await ConvertAsync($"png-{type.Id}-imagesharp");
                }

                if (type.Group == FileGroup.Data)
                {
                    return await ConvertAsync($"geojson-{type.Id}-geoconvert");
                }

                throw new NotSupportedException($"No test input for {type.Id}.");
        }
    }

    // Nothing here encodes WBMP: an 8×2 one, by hand (type 0, fixed header 0, width, height, then 1-bit
    // rows, 1 = white): a white row over a row of alternating pixels.
    static byte[] Wbmp() => [0, 0, 8, 2, 0b1111_1111, 0b1010_1010];

    static Document Sample(string url, FileType type) =>
        new(Path.GetFileName(url), Fixtures.Asset(url), type);

    static async Task<Document> ConvertAsync(string id)
    {
        var conversion = Fixtures.Registry.Conversions.Single(_ => _.Id == id);
        var source = await ForAsync(conversion.Source);
        var output = await conversion.RunAsync(source, conversion.CreateOptions(), new Progress<ConversionProgress>(), Cancel.None);
        return output.Parts[0] with { FileName = conversion.Target.FileNameFor("sample") };
    }
}
