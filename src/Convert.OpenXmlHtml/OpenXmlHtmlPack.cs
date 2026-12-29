/// <summary>HTML to Word with OfficeOpenXml.Html.</summary>
public sealed class OpenXmlHtmlPack : IPack
{
    public static Tool Tool { get; } = new(
        "openxmlhtml",
        "OfficeOpenXml.Html",
        "Converts HTML into native Word paragraphs, tables, lists and styles.",
        "https://github.com/Papyrine/OfficeOpenXml");

    internal static IReadOnlyList<string> Assemblies { get; } =
    [
        "OfficeOpenXml.Html.wasm",
        "OfficeOpenXml.wasm",
        "System.IO.Packaging.wasm",
        "AngleSharp.wasm"
    ];

    public void Register(ConversionRegistry registry) =>
        registry.Add(new HtmlToDocx());
}
