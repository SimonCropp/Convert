/// <summary>
/// The part that must be right (plan §4): every entry declares the transitive closure of what it loads,
/// the csproj lazy list is exactly the union, and nothing reached at startup names a lazy assembly.
/// </summary>
public class LazyLoadTests
{
    static ConversionRegistry Registry => Fixtures.Registry;

    static readonly string runtimeDirectory = RuntimeEnvironment.GetRuntimeDirectory();

    // Loaded at boot in the browser: the framework, Core and the pack glue, the icon runtime.
    // Referenced in metadata but never loaded at run time, and not a package dependency: Parlot 2 names
    // Roslyn only for its source-generator support.
    // Referenced in metadata but trimmed out of the published app: nothing the trimmer keeps of
    // ImageSharp.Drawing reaches PolygonClipper, so it is not shipped, and a lazy entry for it fails the
    // publish (BLAZORSDK1001). Morph.Blazor rooted it, and so kept it, until 1.42. PolygonClipperIsTrimmedOut
    // fails if it is shipped again. OfficeIMO.Json, which OfficeIMO.Yaml and OfficeIMO.Toml reference, is trimmed
    // out the same way, and OfficeImoJsonIsTrimmedOut is its check.
    static bool NeverLoaded(string assembly, AssemblyName reference) =>
        (assembly == "Parlot" &&
         reference.Name!.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal)) ||
        (assembly == "SixLabors.ImageSharp.Drawing" &&
         reference.Name == "SixLabors.PolygonClipper") ||
        (assembly is "OfficeIMO.Yaml" or "OfficeIMO.Toml" &&
         reference.Name == "OfficeIMO.Json");

    static bool IsEager(AssemblyName name)
    {
        var simple = name.Name!;
        if (simple.StartsWith("Convert.", StringComparison.Ordinal) ||
            simple.StartsWith("IconifyBundle", StringComparison.Ordinal) ||
            simple.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal) ||
            simple.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal) ||
            simple == "Microsoft.JSInterop")
        {
            return true;
        }

        try
        {
            var location = System.Reflection.Assembly.Load(name).Location;
            return location.StartsWith(Path.GetDirectoryName(runtimeDirectory.TrimEnd(Path.DirectorySeparatorChar))!, StringComparison.OrdinalIgnoreCase) &&
                   !location.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    static IEnumerable<(string Entry, IReadOnlyList<string> Assemblies)> Entries =>
    [
        .. Registry.Conversions.Select(_ => ($"conversion {_.Id}", _.Assemblies)),
        // What a conversion that loads less for some files loads for the least of them, an empty one.
        .. Registry.Conversions
            .Select(_ => (Conversion: _, Least: _.AssembliesFor(new($"empty{_.Source.Extension}", [], _.Source))))
            .Where(_ => !ReferenceEquals(_.Least, _.Conversion.Assemblies))
            .Select(_ => ($"conversion {_.Conversion.Id} for an empty file", _.Least)),
        .. Registry.Previews.Select(_ => ($"preview {_.Type.Id} {_.Component.Name}", _.Assemblies)),
        .. Registry.Editors.Select(_ => ($"editor {_.Type.Id} {_.Component.Name}", _.Assemblies))
    ];

    [Test]
    public async Task EveryEntryDeclaresItsClosure()
    {
        var problems = new List<string>();
        foreach (var (entry, assemblies) in Entries)
        {
            var declared = assemblies
                .Select(_ => _.Replace(".wasm", ""))
                .ToHashSet(StringComparer.Ordinal);
            var queue = new Queue<string>(declared);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (queue.TryDequeue(out var name))
            {
                if (!seen.Add(name))
                {
                    continue;
                }

                Assembly assembly;
                try
                {
                    assembly = System.Reflection.Assembly.Load(name);
                }
                catch (FileNotFoundException)
                {
                    problems.Add($"{entry}: declares {name}, which is not shipped");
                    continue;
                }

                foreach (var reference in assembly.GetReferencedAssemblies())
                {
                    if (IsEager(reference) || NeverLoaded(name, reference))
                    {
                        continue;
                    }

                    if (!declared.Contains(reference.Name!))
                    {
                        problems.Add($"{entry}: {name} references {reference.Name}, which is not declared");
                    }

                    queue.Enqueue(reference.Name!);
                }
            }
        }

        await Assert.That(problems.Distinct()).IsEmpty();
    }

    [Test]
    public async Task CsprojListIsTheUnionOfEveryEntry()
    {
        var csproj = XDocument.Load(ProjectFiles.SolutionDirectory + "Convert.Web" + "Convert.Web.csproj");
        var listed = csproj.Descendants("BlazorWebAssemblyLazyLoad")
            .Select(_ => (string) _.Attribute("Include")!)
            .Order(StringComparer.Ordinal)
            .ToList();
        await Assert.That(listed).IsEquivalentTo(Registry.AllAssemblies);
        await Assert.That(listed.Distinct().Count()).IsEqualTo(listed.Count);
    }

    // The other half of NeverLoaded's PolygonClipper exception. Should a later Morph or ImageSharp.Drawing
    // reach PolygonClipper, the trimmer keeps it, and with no lazy entry it would join the boot download
    // without failing anything. Then declare it again (MorphPack.Assemblies, the csproj lazy list) and drop
    // the exception. Read from the boot config the publish embeds in dotnet.js, not from _framework, which
    // keeps the files of earlier publishes.
    [Test]
    public async Task PolygonClipperIsTrimmedOut()
    {
        var shipped = PublishedAssemblies();
        await Assert.That(shipped).Contains("SixLabors.ImageSharp.Drawing.wasm");
        await Assert.That(shipped).DoesNotContain("SixLabors.PolygonClipper.wasm");
    }

    // The same for OfficeIMO.Json. If it is shipped, declare it (OfficeImoPack, the csproj lazy list) and drop
    // its exception.
    [Test]
    public async Task OfficeImoJsonIsTrimmedOut()
    {
        var shipped = PublishedAssemblies();
        await Assert.That(shipped).Contains("OfficeIMO.Yaml.wasm");
        await Assert.That(shipped).DoesNotContain("OfficeIMO.Json.wasm");
    }

    // Every assembly the published app's boot config names, loaded at boot or on first use.
    static List<string> PublishedAssemblies()
    {
        var script = File.ReadAllText(DotnetScriptPath());
        const string startMarker = "/*json-start*/";
        var start = script.IndexOf(startMarker, StringComparison.Ordinal);
        var end = script.IndexOf("/*json-end*/", StringComparison.Ordinal);
        if (start < 0 || end < start)
        {
            throw new InvalidOperationException("dotnet.js no longer embeds its boot config between json-start and json-end.");
        }

        using var config = JsonDocument.Parse(script[(start + startMarker.Length)..end]);
        var resources = config.RootElement.GetProperty("resources");
        var names = new List<string>();
        foreach (var group in (string[]) ["coreAssembly", "assembly", "lazyAssembly"])
        {
            if (resources.TryGetProperty(group, out var entries))
            {
                names.AddRange(entries.EnumerateArray().Select(_ => _.GetProperty("virtualPath").GetString()!));
            }
        }

        return names;
    }

    // The publish names dotnet.js by its fingerprint (OverrideHtmlAssetPlaceholders), and _framework keeps
    // earlier publishes' copies, so the one this publish's index.html maps it to in its import map.
    static string DotnetScriptPath()
    {
        var html = File.ReadAllText(Path.Combine(Fixtures.Wwwroot, "index.html"));
        const string startMarker = "<script type=\"importmap\">";
        var start = html.IndexOf(startMarker, StringComparison.Ordinal);
        if (start < 0)
        {
            throw new InvalidOperationException("index.html has no import map: is OverrideHtmlAssetPlaceholders still set?");
        }

        start += startMarker.Length;
        var end = html.IndexOf("</script>", start, StringComparison.Ordinal);
        using var map = JsonDocument.Parse(html[start..end]);
        var url = map.RootElement.GetProperty("imports").GetProperty("./_framework/dotnet.js").GetString()!;
        return Path.Combine(Fixtures.Wwwroot, url.TrimStart('.', '/').Replace('/', Path.DirectorySeparatorChar));
    }

    // Mono lays a class out (and loads every assembly its fields name) on first touch, so the types touched
    // at startup may name only eager assemblies, in their bases, interfaces, fields, properties,
    // constructors and generic arguments, nested compiler-generated types included.
    [Test]
    public async Task StartupTypesTouchNoLazyAssembly()
    {
        var startup = new HashSet<Type>();
        foreach (var pack in Registry.Packs)
        {
            startup.Add(pack.GetType());
        }

        foreach (var conversion in Registry.Conversions)
        {
            startup.Add(conversion.GetType());
            startup.Add(conversion.CreateOptions().GetType());
            if (conversion.OptionsComponent is { } options)
            {
                startup.Add(options);
            }
        }

        foreach (var preview in Registry.Previews)
        {
            startup.Add(preview.Component);
        }

        foreach (var editor in Registry.Editors)
        {
            startup.Add(editor.Component);
        }

        var problems = new List<string>();
        foreach (var type in startup.SelectMany(WithNested))
        {
            foreach (var (what, named) in Named(type))
            {
                foreach (var part in Expand(named))
                {
                    if (!IsEager(part.Assembly.GetName()))
                    {
                        problems.Add($"{type.FullName} {what} names {part.FullName} from {part.Assembly.GetName().Name}");
                    }
                }
            }
        }

        await Assert.That(problems.Distinct()).IsEmpty();
    }

    static IEnumerable<Type> WithNested(Type type) =>
        [type, .. type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).SelectMany(WithNested)];

    const BindingFlags all = BindingFlags.Public |
                             BindingFlags.NonPublic |
                             BindingFlags.Instance |
                             BindingFlags.Static |
                             BindingFlags.DeclaredOnly;

    static IEnumerable<(string What, Type Named)> Named(Type type)
    {
        for (var baseType = type.BaseType; baseType is not null; baseType = baseType.BaseType)
        {
            yield return ("base type", baseType);
        }

        foreach (var contract in type.GetInterfaces())
        {
            yield return ("interface", contract);
        }

        foreach (var field in type.GetFields(all))
        {
            yield return ($"field {field.Name}", field.FieldType);
        }

        foreach (var property in type.GetProperties(all))
        {
            yield return ($"property {property.Name}", property.PropertyType);
        }

        foreach (var constructor in type.GetConstructors(all))
        {
            foreach (var parameter in constructor.GetParameters())
            {
                yield return ($"constructor parameter {parameter.Name}", parameter.ParameterType);
            }
        }
    }

    static IEnumerable<Type> Expand(Type type)
    {
        while (true)
        {
            if (type.HasElementType)
            {
                type = type.GetElementType()!;
                continue;
            }

            if (type.IsGenericParameter)
            {
                yield break;
            }

            yield return type;
            foreach (var argument in type.GetGenericArguments())
            {
                foreach (var expanded in Expand(argument))
                {
                    yield return expanded;
                }
            }

            break;
        }
    }

    // Only runners, previews and editors may name a tool's namespace.
    [Test]
    public async Task StartupSourceHasNoHeavyUsings()
    {
        string[] heavy = ["Morph", "Naiad", "GeoConvert", "Markdig", "OpenXmlHtml", "OfficeIMO", "SixLabors", "DocumentFormat", "AngleSharp", "SkiaSharp", "Svg", "YamlDotNet", "Tomlyn"];
        var problems = new List<string>();
        foreach (var project in Directory.GetDirectories(ProjectFiles.SolutionDirectory, "Convert.*"))
        {
            var files = Directory.GetFiles(project, "*Pack.cs")
                .Concat(Folder(project, "Conversions"))
                .Concat(Folder(project, "Options"))
                .Concat(Folder(project, "Sniffers"));
            foreach (var file in files)
            {
                foreach (var line in await File.ReadAllLinesAsync(file))
                {
                    var trimmed = line.Trim();
                    if (heavy.Any(_ => trimmed.StartsWith($"using {_};", StringComparison.Ordinal) ||
                                       trimmed.StartsWith($"using {_}.", StringComparison.Ordinal) ||
                                       trimmed.StartsWith($"@using {_}", StringComparison.Ordinal) ||
                                       trimmed.StartsWith($"@using global::{_}", StringComparison.Ordinal)))
                    {
                        problems.Add($"{Path.GetRelativePath(ProjectFiles.SolutionDirectory, file)}: {trimmed}");
                    }
                }
            }
        }

        await Assert.That(problems).IsEmpty();
    }

    static IEnumerable<string> Folder(string project, string name)
    {
        var path = Path.Combine(project, name);
        if (Directory.Exists(path))
        {
            return Directory
                .GetFiles(path, "*.*", SearchOption.AllDirectories)
                .Where(_ => _.EndsWith(".cs") || _.EndsWith(".razor"));
        }

        return [];
    }
}
