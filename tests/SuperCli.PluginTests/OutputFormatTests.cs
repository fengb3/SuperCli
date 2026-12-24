using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SuperCli.Exceptions;
using SuperCli.Plugins;

namespace SuperCli.PluginTests;

public sealed class OutputFormatTests
{
    private const string Commands = """
        using SuperCli.Attributes;
        [Command("outer")]
        public sealed class Commands
        {
            [Command("run")]
            public void Run() { }
        }
        """;

    private const string Configuration = """
        using SuperCli;
        using SuperCli.Attributes;
        [assembly: DefaultOutputFormat("tsv")]
        [assembly: EnabledOutputFormats("text", "tab", "jsonl")]
        [OutputFormat("tab", "tsv")]
        public sealed class Tab : OutputFormatterBase
        {
            public override void WriteString(string name, string value) => Writer.Write(value);
        }
        """;

    private delegate int Parse(Span<string> args, CommandExecuteContext ctx, PluginCommandTree? tree, out int end);

    private static Parse Parser(Assembly app) => app.GetType("SuperCli.OutputOptionsParser")!
        .GetMethod("ParseAndStrip")!.CreateDelegate<Parse>();

    private static HostCommandCatalog Host(Assembly app) => app.GetType("SuperCli.GeneratedCommandCatalog")!
        .GetMethod("CreateHostCatalog")!.CreateDelegate<Func<HostCommandCatalog>>()();

    [Fact]
    public async Task ParserNormalizesAliasesResetsDefaultAndRespectsArgumentSeparator()
    {
        var app = new GeneratorFixture([Commands, Configuration]).Emit();
        var parse = Parser(app);
        var context = new CommandExecuteContext();
        string[] args = ["--output", "jsonl", "outer", "run", "--", "--output", "text"];
        Assert.Equal(2, parse(args, context, null, out int end));
        Assert.Equal(4, end);
        Assert.Equal(["outer", "run"], args[..2]);
        Assert.Equal(["--", "--output", "text"], args[end..]);
        Assert.Equal("jsonl", context.OutputFormat);
        parse(["outer", "run"], context, null, out _);
        Assert.Equal("tab", context.OutputFormat);

        await using var tree = new PluginCommandTree(Host(app), []);
        foreach (var plugins in new PluginCommandTree?[] { null, tree })
        {
            parse(["outer", "--output", "tsv", "run"], context, plugins, out _);
            Assert.Equal("tab", context.OutputFormat);
            var bad = Assert.Throws<ArgumentParseException>(() => parse(["--output", "json"], context, plugins, out _));
            Assert.Equal("Unknown output format 'json'. Known formats: text, tab, tsv, jsonl.", bad.Message);
            var missing = Assert.Throws<ArgumentParseException>(() => parse(["--output", "--"], context, plugins, out _));
            Assert.Equal("Option '--output' requires a value. Known formats: text, tab, tsv, jsonl.", missing.Message);
        }
    }

    [Fact]
    public async Task RootBranchLeafAndMergedPluginHelpUseOneFormatList()
    {
        var app = new GeneratorFixture([Commands, Configuration]).Emit();
        var host = Host(app);
        Assert.Equal(["text", "tab", "jsonl"], host.OutputFormats);
        Assert.Equal("Output format: text, tab/tsv, jsonl (default: tab)", host.OutputHelp);
        var fields = app.GetType("SuperCli.CommandHelp")!.GetFields(BindingFlags.Static | BindingFlags.Public);
        Assert.Equal(3, fields.Length);
        foreach (var field in fields)
            Assert.Contains(host.OutputHelp, (string)field.GetRawConstantValue()!);

        var plugin = Registration(["jsonl", "tab", "text", "json"]);
        await using var tree = new PluginCommandTree(host, [plugin]);
        foreach (string[] path in new string[][] { [], ["outer"], ["outer", "run"], ["extra"], ["extra", "run"] })
        {
            var help = tree.RenderHelp(tree.Route([.. path, "--help"]));
            Assert.Contains(host.OutputHelp, help);
            Assert.DoesNotContain("markdown", help);
        }
    }

    [Fact]
    public void WithoutWhitelistGeneralFormatsAndExplicitDefaultAreEnabled()
    {
        var source = Configuration.Replace("[assembly: EnabledOutputFormats(\"text\", \"tab\", \"jsonl\")]", "")
            .Replace("DefaultOutputFormat(\"tsv\")", "DefaultOutputFormat(\"text\")");
        var app = new GeneratorFixture([Commands, source]).Emit();
        Assert.Equal(["json", "markdown", "tab", "text"], Host(app).OutputFormats);
        var ctx = new CommandExecuteContext();
        Parser(app)([], ctx, null, out _);
        Assert.Equal("text", ctx.OutputFormat);
    }

    [Theory]
    [InlineData("[assembly: EnabledOutputFormats()]", "SCOUT106")]
    [InlineData("[assembly: EnabledOutputFormats(\"text\")]", "SCOUT105")]
    [InlineData("[assembly: EnabledOutputFormats(\"json\", \"json\")]", "SCOUT102")]
    [InlineData("[assembly: EnabledOutputFormats(\"json\", \"bad\")]", "SCOUT104")]
    [InlineData("[assembly: DefaultOutputFormat(\"bad\")]", "SCOUT104")]
    [InlineData("[assembly: DefaultOutputFormat(\" \")]", "SCOUT100")]
    [InlineData("[OutputFormat(\"\")] public class F : Base { }", "SCOUT100")]
    [InlineData("[OutputFormat(\"csv\", \"\")] public class F : Base { }", "SCOUT100")]
    [InlineData("[OutputFormat(\"csv\", \"json\")] public class F : Base { }", "SCOUT102")]
    [InlineData("[OutputFormat(\"csv\", \"x\")] public class F : Base { } [OutputFormat(\"x\")] public class G : Base { }", "SCOUT102")]
    [InlineData("[OutputFormat(\"csv\")] public class F : Base { } [OutputFormat(\"csv\")] public class G : Base { }", "SCOUT103")]
    [InlineData("[OutputFormat(\"csv\")] public class F : Exact { } [OutputFormat(\"csv\")] public class G : Exact { }", "SCOUT103")]
    [InlineData("[OutputFormat(\"csv\")] public class F { }", "SCOUT101")]
    [InlineData("[OutputFormat(\"csv\")] public class F : Base, IOutputFormatter { void IOutputFormatter.BeginObject(string name, string type) { } }", "SCOUT107")]
    [InlineData("public class F : Base { }", "SCOUT101")]
    public void InvalidConfigurationsAreBuildErrors(string declaration, string id)
    {
        var source = $$"""
            using SuperCli;
            using SuperCli.Attributes;
            {{declaration}}
            public abstract class Base : OutputFormatterBase
            {
                public override void WriteString(string name, string value) { }
            }
            public abstract class Exact : IOutputFormatter<int>
            {
                public System.Threading.Tasks.ValueTask WriteAsync(int value, System.IO.TextWriter writer, System.Threading.CancellationToken ct) => default;
            }
            """;
        var diagnostics = new GeneratorFixture([Commands, source]).Diagnostics;
        Assert.Contains(diagnostics, d => d.Id == id && d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error && d.Location.IsInSource);
        Assert.DoesNotContain(diagnostics, d => d.Id == "CS8785");
    }

    [Fact]
    public void PluginCatalogFingerprintsCanonicalNamesAndAcceptsLegacyManifests()
    {
        static JsonObject Catalog(params string[] sources)
        {
            var app = new GeneratorFixture(sources, plugin: true).Emit();
            var metadata = Assert.Single(app.GetCustomAttributes<AssemblyMetadataAttribute>(), a => a.Key == "SuperCli.PluginCatalog.v2");
            return JsonNode.Parse(metadata.Value!)!.AsObject();
        }
        var legacy = Catalog(Commands);
        Assert.False(legacy.ContainsKey("outputFormats"));
        var current = Catalog(Commands, Configuration);
        Assert.Equal(["jsonl", "tab", "text"], current["outputFormats"]!.Deserialize<string[]>()!);
        Assert.NotEqual(legacy["catalogId"]!.GetValue<string>(), current["catalogId"]!.GetValue<string>());
        var renamedAlias = Catalog(Commands, Configuration.Replace("tsv", "tabs"));
        Assert.Equal(current["catalogId"]!.GetValue<string>(), renamedAlias["catalogId"]!.GetValue<string>());

        static void Validate(JsonObject catalog) =>
            PluginManifest.ValidateCatalog(JsonSerializer.SerializeToElement(catalog), "fixture", RuntimeInformation.RuntimeIdentifier, "test.dll");
        Validate(legacy);
        Validate(current);
        foreach (var invalid in new[] { "null", "[]", "[\"\"]", "[\"text\",\"text\"]", "[\"bad name\"]" })
        {
            current["outputFormats"] = JsonNode.Parse(invalid);
            Assert.Contains("outputFormats", Assert.Throws<PluginConfigurationException>(() => Validate(current)).Message);
        }
    }

    [Fact]
    public async Task HostChecksEveryCommandPluginBeforeLoadingNativeCodeAndAllowsSharedSubset()
    {
        var host = new HostCommandCatalog("", "", [], [], []) { OutputFormats = ["json", "text"] };
        var plugin = Registration(["json", "markdown"]);
        var error = Assert.Throws<PluginConfigurationException>(() => new PluginCommandTree(host, [plugin]));
        Assert.Contains("Extra", error.Message);
        Assert.Contains("text", error.Message);
        await using var tree = new PluginCommandTree(host with { OutputFormats = ["json"] }, [plugin]);
        Assert.Equal(CommandRouteKind.Plugin, tree.Route(["extra", "run"]).Kind);
        await using var services = new PluginCommandTree(host, [plugin with { Manifest = plugin.Manifest with { Commands = [] } }]);
    }

    [Fact]
    public async Task HostAliasCrossesGeneratedPluginEndpointAsCanonicalName()
    {
        var app = new GeneratorFixture([Commands, Configuration]).Emit();
        const string plugin = """
            using SuperCli;
            using SuperCli.Attributes;
            [assembly: EnabledOutputFormats("text", "tab", "jsonl")]
            [assembly: DefaultOutputFormat("text")]
            [OutputFormat("tab")]
            public sealed class Tab : OutputFormatterBase
            {
                public static string Observed;
                public override void WriteString(string name, string value) => Observed = value;
            }
            [Command("extra")]
            public sealed class Extra
            {
                [Command("run")]
                public string Run(CommandExecuteContext context) => context.OutputFormat;
            }
            """;
        var module = new PluginServiceBindingTests.Module("Extra", plugin);
        var metadata = Assert.Single(module.Assembly.GetCustomAttributes<AssemblyMetadataAttribute>(), a => a.Key == "SuperCli.PluginCatalog.v2");
        var catalog = JsonNode.Parse(metadata.Value!)!.AsObject();
        catalog["rid"] = RuntimeInformation.RuntimeIdentifier;
        catalog["library"] = "Extra.dll";
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, catalog.ToJsonString());
            var registration = new PluginRegistration(path, "Extra.dll", PluginManifest.Read(path));
            await using var session = new PluginApplicationSession(Host(app), [registration],
                new(new PluginServiceCatalog("host", [], []), []), [], connect: module.Connect);
            var context = new CommandExecuteContext();
            string[] args = ["extra", "run", "--output", "tsv"];
            int kept = Parser(app)(args, context, session.Commands, out _);
            await using var scope = session.CreateAsyncScope();
            int code = await session.Commands!.DispatchAsync(scope.ServiceProvider, context, args[..kept], default, null);
            Assert.Equal(0, code);
            Assert.Equal("tab", module.Assembly.GetType("Tab")!.GetField("Observed")!.GetValue(null));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void PluginRequestsOnlyAcceptEnabledCanonicalNames()
    {
        var request = new PluginRequest("catalog", ["extra", "run"], ["extra", "run"], "tab");
        string[] formats = ["tab", "jsonl"];
        Assert.Equal("tab", PluginRequest.Read(request.ToUtf8(), formats).OutputFormat);
        foreach (var name in new[] { "tsv", "markdown", "json", "unknown" })
            Assert.Throws<PluginRequestException>(() => PluginRequest.Read((request with { OutputFormat = name }).ToUtf8(), formats));
    }

    private static PluginRegistration Registration(string[] formats)
    {
        var command = new PluginCommand(["extra", "run"], "", "", []);
        var manifest = new PluginManifest(2, 2, "Extra", RuntimeInformation.RuntimeIdentifier, "Extra.dll", new string('a', 64),
            [], [command], [], []) { OutputFormats = formats };
        return new PluginRegistration("Extra.supercli.json", "Extra.dll", manifest);
    }
}
