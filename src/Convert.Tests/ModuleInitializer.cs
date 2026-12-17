using Morph;

static partial class ModuleInitializer
{
    [ModuleInitializer]
    public static void Initialize()
    {
        VerifierSettings.AddExtraSettings(_ => _.OmitTrailingIndentSpace = true);
        VerifyPlaywright.Initialize(installPlaywright: true);
        VerifierSettings.UseSsimForPng(.7);
        VerifierSettings.InitializePlugins();

        // bUnit stamps a fresh element-reference GUID on InputFile each render.
        VerifierSettings.ScrubLinesWithReplace(_ =>
            ElementReference.Replace(_, "blazor:elementreference=\"scrubbed\""));

        VerifyTests.AngleSharp.HtmlPrettyPrint.All();

        // Blazor emits <!--!--> markers between components; they are noise in html snapshots.
        // Registered after HtmlPrettyPrint with ScrubberLocation.First so it runs before the pretty printer.
        VerifierSettings.AddScrubber("html", _ => _.Replace("<!--!-->", ""));

        Fixtures.UseDesktopFonts();

        // What MorphServices.Register does in the browser once the Morph pack loads.
        new ServiceCollection().AddMorphPdf();
    }

    [GeneratedRegex("blazor:elementreference=\"[^\"]*\"", RegexOptions.IgnoreCase)]
    private static partial Regex ElementReference { get; }
}
