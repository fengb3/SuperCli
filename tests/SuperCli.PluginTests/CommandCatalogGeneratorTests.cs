using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using SuperCli.Plugins;

namespace SuperCli.PluginTests;

public class CommandCatalogGeneratorTests
{
    private const string Math = """
        using SuperCli;
        using SuperCli.Attributes;
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        [assembly: CliDescription("测试工具")]
        namespace Sample;
        [Command("calc")]
        public class Calc
        {
            /// <summary>求 "平均值"</summary>
            /// <example>
            /// calc average --x 2 --y 4
            /// calc average --x "6"
            /// </example>
            /// <param name="x">输入</param>
            [Command("average"), CommandFilter<Filter>]
            public void Average(CancellationToken token, CommandExecuteContext ctx, double x, int? y = null) =>
                ctx.ExitCode = (int)x + (y ?? 0);
        }
        public class Filter : ICommandFilter
        {
            public async Task HandleAsync(CommandExecuteContext context, Func<CommandExecuteContext, Task> next)
            {
                await next(context);
                context.ExitCode += 10;
            }
        }
        """;

    private const string Nested = """
        using SuperCli.Attributes;
        namespace Sample;
        /// <summary>外层组</summary>
        [Command("tools")]
        public static class Tools
        {
            [Command("nested")]
            public class Child
            {
                [Command("echo")]
                public void Echo([Argument] string text, double scale = 1.5) { }
            }
        }
        """;

    [Fact]
    public void DistinctPathsAndLiteralQuotesRemainValidInStaticHostAndPlugin()
    {
        var source = """"
            using SuperCli.Attributes;
            namespace Sample;
            [Command("a")] public class C {
                /// <summary>"""quoted"""</summary>
                [Command("two-words")] public void One(string value = "a\"b\nc") {}
                [Command("two_words")] public void Two(double scale = 1.0) {}
                [Command("two words")] public void Three() {}
            }
            """";
        var hostType = new GeneratorFixture([source]).Emit().GetType("SuperCli.GeneratedCommandCatalog", true)!;
        var host = (HostCommandCatalog)hostType.GetMethod("CreateHostCatalog")!.Invoke(null, null)!;
        Assert.Equal(3, host.Commands.Length);
        Assert.Contains(host.Commands, c => c.Command.Summary == "\"\"\"quoted\"\"\"");
        Assert.Equal(3, Metadata(new GeneratorFixture([source], true).Emit()).GetProperty("commands").GetArrayLength());
    }

    [Theory]
    [InlineData("-h")]
    [InlineData("-?")]
    public void PluginCannotRegisterUnreachableHelpAlias(string alias)
    {
        var source = $"using SuperCli.Attributes; [Command(\"c\")] public class C {{ [Command(\"{alias}\")] public void A() {{ }} }}";
        var fixture = new GeneratorFixture([source], true);
        var diagnostic = Assert.Single(fixture.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.True(diagnostic.Location.IsInSource);
        Assert.Contains(alias, diagnostic.GetMessage(CultureInfo.GetCultureInfo("zh-CN")));
        Assert.Empty(fixture.Compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public async Task HostCatalogBindsMethodsWithTheirFilterAndArgumentPipeline()
    {
        const string globals = """
            using SuperCli.Attributes;
            [GlobalOptions] public class Globals {
                /// <summary>配置</summary>
                [Option("--profile", ShortName = "-p")] public string Profile { get; set; }
            }
            """;
        var assembly = new GeneratorFixture([Nested, Math, globals]).Emit();
        Assert.DoesNotContain(assembly.GetCustomAttributes<AssemblyMetadataAttribute>(), a => a.Key == "SuperCli.PluginCatalog.v2");
        var factory = assembly.GetType("SuperCli.GeneratedCommandCatalog", true)!.GetMethod("CreateHostCatalog")!;
        var host = (HostCommandCatalog)factory.Invoke(null, null)!;
        Assert.Equal("测试工具", host.Description);
        Assert.Equal("2.3", host.Version);
        var global = Assert.Single(host.GlobalOptions);
        Assert.Equal(("--profile", "-p"), (global.Name, global.ShortName));
        Assert.Contains("配置", global.Help);
        Assert.Contains(host.Groups, g => g.Path.SequenceEqual(["tools"]) && g.Summary == "外层组");
        var command = Assert.Single(host.Commands, c => c.MethodName == "Sample.Calc.Average");
        using var services = Services(assembly);
        Assert.Equal(16, await command.Execute(services, Context()));
    }

    [Fact]
    public async Task PluginMetadataAndInvokerUseTheSameLeafPath()
    {
        var assembly = new GeneratorFixture([Nested, Math], true).Emit();
        var catalog = Metadata(assembly);
        Assert.Equal("MathExtras", catalog.GetProperty("id").GetString());
        var commands = catalog.GetProperty("commands");
        Assert.Equal(new[] { "calc", "average" }, commands[0].GetProperty("path").Deserialize<string[]>());
        Assert.Equal("求 \"平均值\"", commands[0].GetProperty("summary").GetString());
        Assert.Equal("calc average --x 2 --y 4\ncalc average --x \"6\"", commands[0].GetProperty("example").GetString());
        var parameters = commands[0].GetProperty("parameters");
        Assert.Equal(new[] { "--x", "--y" }, parameters.EnumerateArray().Select(p => p.GetProperty("name").GetString()));
        Assert.Equal("double", parameters[0].GetProperty("type").GetString());
        Assert.Equal("null", parameters[1].GetProperty("default").GetString());
        Assert.Equal("argument", commands[1].GetProperty("parameters")[0].GetProperty("kind").GetString());
        var generated = assembly.GetType("SuperCli.PluginCatalog", true)!;
        Assert.Equal(catalog.GetProperty("catalogId").GetString(), generated.GetField("CatalogId")!.GetRawConstantValue());
        using var services = Services(assembly);
        Assert.Equal(16, await (Task<int>)generated.GetMethod("InvokeAsync")!.Invoke(null,
            new object[] { new[] { "calc", "average" }, services, Context() })!);
    }

    [Fact]
    public void FingerprintUsesOrdinalPathsAndOrderedMetadataAcrossCultures()
    {
        string Hash(string[] sources, string id = "选定ID")
        {
            var metadata = Metadata(new GeneratorFixture(sources, true, id).Emit());
            Assert.Equal(id, metadata.GetProperty("id").GetString());
            var hash = metadata.GetProperty("catalogId").GetString()!;
            Assert.Matches("^[a-f0-9]{64}$", hash);
            return hash;
        }
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var initial = Hash([Math, Nested]);
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            Assert.Equal(initial, Hash([Nested, Math]));
            Assert.NotEqual(initial, Hash([Math.Replace("输入", "数值"), Nested]));
            var requiredParams = Math.Replace("int? y = null", "int? y");
            Assert.NotEqual(Hash([requiredParams, Nested]), Hash([requiredParams.Replace("double x, int? y", "int? y, double x"), Nested]));
            Assert.NotEqual(initial, Hash([Math, Nested], "Other"));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void ServiceOnlyCatalogFingerprintsDeclarationsAndPreservesNullNames()
    {
        const string source = """
            using Microsoft.Extensions.DependencyInjection;
            using SuperCli;
            public interface IClock { long Read(); }
            public static class Registrations
            {
                public static void Configure(IServiceCollection s)
                {
                    s.ImportService<IClock>();
                    s.ExportScoped<IClock>(_ => throw new System.Exception(), key: "pdf");
                }
            }
            """;
        JsonElement Catalog(string code) => Metadata(new GeneratorFixture([code], true).Emit());
        var catalog = Catalog(source);
        Assert.Empty(catalog.GetProperty("commands").EnumerateArray());
        var import = Assert.Single(catalog.GetProperty("imports").EnumerateArray());
        var export = Assert.Single(catalog.GetProperty("exports").EnumerateArray());
        Assert.Equal(import.GetProperty("contractId").GetString(), export.GetProperty("contractId").GetString());
        Assert.Equal(import.GetProperty("fingerprint").GetString(), export.GetProperty("fingerprint").GetString());
        Assert.Equal("7294bfd6ed388c3856f400abaf3a7787784a36f5778086522f8316b518802003", export.GetProperty("exportId").GetString());
        Assert.Equal("scoped", export.GetProperty("lifetime").GetString());
        Assert.Equal("pdf", export.GetProperty("key").GetString());
        Assert.Equal(JsonValueKind.Null, export.GetProperty("name").ValueKind);
        foreach (var changed in new[] { source.Replace("Scoped", "Transient"), source.Replace("pdf", "PDF"),
                     source.Replace("s.ImportService<IClock>();", ""), source.Replace("long Read", "int Read") })
            Assert.NotEqual(catalog.GetProperty("catalogId").GetString(), Catalog(changed).GetProperty("catalogId").GetString());
    }

    [Theory]
    [InlineData("[GlobalOptions] public class Globals { }", "SCGEN101", "[GlobalOptions]")]
    [InlineData("[GlobalOptions] public record Globals;", "SCGEN101", "[GlobalOptions]")]
    [InlineData("[Command(\"c\")] public class C { [Command(\"a\")] public void A(string output) { } }", "SCGEN102", "--output")]
    [InlineData("[Command(\"c\")] public class C { [Command(\"a\")] public void A(string help) { } }", "SCGEN102", "--help")]
    [InlineData("[Command(\"c\")] public class C { [Command(\"a\")] public void A(bool version) { } }", "SCGEN102", "--version")]
    public void PluginOnlyRestrictionsHaveEnglishDiagnosticsAtTheirDeclarations(string body, string id, string term)
    {
        var fixture = new GeneratorFixture(["using SuperCli.Attributes; " + body], true);
        var error = Assert.Single(fixture.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Equal(id, error.Id);
        Assert.True(error.Location.IsInSource);
        Assert.Contains(term, error.GetMessage(CultureInfo.GetCultureInfo("zh-CN")));
        Assert.Contains("Plugin", error.GetMessage(CultureInfo.GetCultureInfo("zh-CN")));
        Assert.Empty(fixture.Compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public void CatalogRetainsBothDuplicateLeavesAndPrefixConflicts()
    {
        var source = """
            using SuperCli.Attributes;
            namespace Sample;
            [Command("a")] public class C {
                [Command("b")] public void One() {}
                [Command("b")] public void Two() {}
            }
            [Command("a b")] public class D { [Command("c")] public void Three() {} }
            """;
        var metadata = Metadata(new GeneratorFixture([source], true).Emit());
        Assert.Equal(new[] { "a b", "a b", "a b c" }, metadata.GetProperty("commands").EnumerateArray()
            .Select(c => string.Join(' ', c.GetProperty("path").Deserialize<string[]>()!)));
    }

    [Fact]
    public void ConflictingOverloadsKeepDistinctHostSourcesAndStablePluginFingerprint()
    {
        const string first = """
            using SuperCli.Attributes;
            [Command("calc")] public partial class Math {
                [Command("same")] public void Add(int x) {}
            }
            """;
        const string second = """
            using SuperCli.Attributes;
            public partial class Math {
                [Command("same")] public void Add(string x) {}
            }
            """;
        var a = Metadata(new GeneratorFixture([first, second], true).Emit());
        var b = Metadata(new GeneratorFixture([second, first], true).Emit());
        Assert.Equal(a.GetProperty("catalogId").GetString(), b.GetProperty("catalogId").GetString());
        var hostType = new GeneratorFixture([first, second]).Emit().GetType("SuperCli.GeneratedCommandCatalog", true)!;
        var host = (HostCommandCatalog)hostType.GetMethod("CreateHostCatalog")!.Invoke(null, null)!;
        Assert.Equal(2, host.Commands.Select(c => c.MethodName).Distinct().Count());
    }

    [Fact]
    public void ExamplePreservesBlankLinesAndRelativeIndentationInHelpAndFingerprint()
    {
        const string source = """
            using SuperCli.Attributes;
            [Command("calc")] public class Math {
                /// <example>
                /// calc run
                ///
                ///   --x 2
                /// </example>
                [Command("run")] public void Run() {}
            }
            """;
        var catalog = Metadata(new GeneratorFixture([source], true).Emit());
        const string expected = "calc run\n\n  --x 2";
        Assert.Equal(expected, catalog.GetProperty("commands")[0].GetProperty("example").GetString());
        var noBlankLine = source.ReplaceLineEndings("\n").Replace("    ///\n", "");
        var collapsed = Metadata(new GeneratorFixture([noBlankLine], true).Emit());
        Assert.NotEqual(catalog.GetProperty("catalogId").GetString(), collapsed.GetProperty("catalogId").GetString());
        var unindented = Metadata(new GeneratorFixture([source.Replace("///   --x", "/// --x")], true).Emit());
        Assert.NotEqual(catalog.GetProperty("catalogId").GetString(), unindented.GetProperty("catalogId").GetString());
        var host = ReadHost(new GeneratorFixture([source]).Emit());
        var tree = new PluginCommandTree(host, []);
        Assert.Contains(expected, tree.RenderHelp(tree.Route(["calc", "run", "--help"])));
    }

    [Fact]
    public void DistinctQualifiedSymbolsWithUnderscoresReachBuildConflictReporting()
    {
        const string source = """
            using SuperCli.Attributes;
            namespace A.B_C { [Command("calc")] public class Tool { [Command("run")] public void Run() {} } }
            namespace A_B.C { [Command("calc")] public class Tool { [Command("run")] public void Run() {} } }
            """;
        var host = ReadHost(new GeneratorFixture([source]).Emit());
        var error = Assert.Throws<Exceptions.PluginConfigurationException>(() => new PluginCommandTree(host, []));
        Assert.Contains("Host: A.B_C.Tool.Run", error.Message);
        Assert.Contains("Host: A_B.C.Tool.Run", error.Message);
        Assert.Equal(2, Metadata(new GeneratorFixture([source], true).Emit()).GetProperty("commands").GetArrayLength());
    }

    [Fact]
    public void LongCommandSignatureCompilesInStaticHost()
    {
        var parameters = string.Join(", ", Enumerable.Range(0, 90).Select(i => $"string p{i}"));
        var source = $$"""
            using SuperCli.Attributes;
            namespace Sample;
            [Command("tool")] public class Tool {
                [Command("run")] public void Run({{parameters}}) {}
            }
            """;
        var host = ReadHost(new GeneratorFixture([source]).Emit());
        var command = Assert.Single(host.Commands);
        Assert.Equal("Sample.Tool.Run", command.MethodName);
        Assert.Equal(90, command.Command.Parameters.Length);
    }

    private static HostCommandCatalog ReadHost(Assembly assembly) => (HostCommandCatalog)assembly
        .GetType("SuperCli.GeneratedCommandCatalog", true)!.GetMethod("CreateHostCatalog")!.Invoke(null, null)!;

    private static ServiceProvider Services(Assembly a) => new ServiceCollection()
        .AddTransient(a.GetType("Sample.Calc", true)!).AddTransient(a.GetType("Sample.Filter", true)!).BuildServiceProvider();

    private static CommandExecuteContext Context() => new()
        { Arguments = ["calc", "average", "--x", "2", "--y", "4"], CommandDepth = 2, CommandName = "calc average" };

    private static JsonElement Metadata(Assembly assembly) => JsonSerializer.Deserialize<JsonElement>(
        Assert.Single(assembly.GetCustomAttributes<AssemblyMetadataAttribute>(), a => a.Key == "SuperCli.PluginCatalog.v2").Value!);
}
