using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using SuperCli.SourceGenerator;

namespace SuperCli.PluginTests;

internal sealed class GeneratorFixture
{
    private static readonly MetadataReference[] References =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    // Match the opt-in supplied by the packed SuperCli.targets, using the 4.11 feature spelling.
    private static readonly CSharpParseOptions ParseOptions = CSharpParseOptions.Default.WithFeatures(
        [new KeyValuePair<string, string>("InterceptorsPreviewNamespaces", "SuperCli.Generated.Startup")]);

    public Compilation Compilation { get; }
    public Compilation WithSource(string source) => Compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(source, ParseOptions));
    public ImmutableArray<Diagnostic> Diagnostics { get; }

    public GeneratorFixture(string[] sources, bool plugin = false, string? id = null, string version = "2.3",
        string assemblyName = "MathExtras", bool allowUnsafe = true, params MetadataReference[] dependencies)
    {
        var options = new Dictionary<string, string> { ["build_property.Version"] = version };
        if (plugin) options["build_property.SuperCliPluginMode"] = "true";
        if (id != null) options["build_property.SuperCliPluginId"] = id;
        var trees = sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, options: ParseOptions, path: $"Commands{i}.cs"));
        var input = CSharpCompilation.Create(assemblyName, trees, References.Concat(dependencies),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: allowUnsafe));
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new CommandGenerator().AsSourceGenerator()],
            parseOptions: ParseOptions, optionsProvider: new OptionsProvider(options));
        driver.RunGeneratorsAndUpdateCompilation(input, out var output, out var diagnostics);
        Compilation = output;
        Diagnostics = diagnostics;
    }

    public Assembly Emit(AssemblyLoadContext? context = null)
    {
        using var stream = new MemoryStream();
        var result = Compilation.Emit(stream);
        var errors = Diagnostics.Concat(result.Diagnostics).Where(d => d.Severity == DiagnosticSeverity.Error);
        Assert.True(result.Success && !errors.Any(), string.Join(Environment.NewLine, errors));
        if (context == null) return Assembly.Load(stream.ToArray());
        stream.Position = 0;
        return context.LoadFromStream(stream);
    }

    private sealed class OptionsProvider(Dictionary<string, string> values) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(values);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => GlobalOptions;
    }

    private sealed class Options(Dictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value) => values.TryGetValue(key, out value!);
    }
}
