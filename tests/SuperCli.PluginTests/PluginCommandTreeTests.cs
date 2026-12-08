using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using SuperCli.Exceptions;
using SuperCli.Plugins;

namespace SuperCli.PluginTests;

public sealed class PluginCommandTreeTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("supercli-中文-");
    private static readonly PluginCommand Add = new(["calc", "add"], "两数相加", "", []);
    private static readonly HostCommandCatalog Host = new("宿主", "1.2", [new("--profile", "-p", "配置")],
        [new(["calc"], "计算")], [new(Add, "MyCli.CalcCommand.Add", (_, _) => Task.FromResult(7))]);

    [Fact]
    public void TreeIsLazyAndFrozen()
    {
        var builder = new CliApplicationBuilder();
        Assert.Null(builder.CreatePluginTree(() => throw new InvalidOperationException()));
        builder.LoadPlugin(root.FullName);
        var tree = builder.CreatePluginTree(() => Host)!;
        builder.LoadPlugin(Write("Extra", [new(["extra"], "", "", [])]));
        Assert.Equal(CommandRouteKind.Unknown, tree.Route(["extra"]).Kind);
        Assert.Equal(CommandRouteKind.Plugin, builder.CreatePluginTree(() => Host)!.Route(["extra"]).Kind);
    }

    [Fact]
    public void SharedGroupsRenderOrdinalHelpAndRouteToTheNearestGroup()
    {
        var math = Write("MathExtras", [new(["calc","average"], "平均值", "calc average 3",
            [new("--x", "argument", "int", true, false, null, null, "输入"),
             new("--count", "option", "int", false, false, null, "1", "数量")])],
            [new(["calc"], "备用"), new(["calc","stats"], "首个")]);
        var stats = Write("Stats", [new(["calc","stats","min"], "最小", "", [])],
            [new(["calc","stats"], "后选")]);
        var tree = Build(math, stats);
        var reversed = Build(stats, math);
        var rootHelp = tree.RenderHelp(tree.Route([]));
        Assert.Equal(rootHelp, reversed.RenderHelp(reversed.Route([])));
        Assert.Equal(["calc add","calc average","calc stats min"], CommandLabels(rootHelp));
        var group = tree.RenderHelp(tree.Route(["calc","--help"]));
        Assert.Contains("计算", group);
        Assert.Contains("首个", group);
        Assert.Equal(["add","average","stats"], CommandLabels(group));
        var unknown = tree.Route(["calc","bogus","--help"]);
        Assert.Equal(CommandRouteKind.Unknown, unknown.Kind);
        Assert.Equal("bogus", unknown.UnknownToken);
        Assert.Equal(group, tree.RenderHelp(unknown));
        var leaf = tree.Route(["calc","average","3","-?"]);
        Assert.Equal(CommandRouteKind.Help, leaf.Kind);
        var help = tree.RenderHelp(leaf);
        foreach (var expected in new[] { "平均值", "Usage:", "Arguments:", "输入", "--count", "数量", "default: 1", "calc average 3" })
            Assert.Contains(expected, help);
        Assert.Equal(CommandRouteKind.Local, tree.Route(["calc","add"]).Kind);
        Assert.Equal(CommandRouteKind.Version, tree.Route(["--version"]).Kind);
        Assert.Equal(CommandRouteKind.Unknown, tree.Route(["calc","--version"]).Kind);
    }

    [Fact]
    public void PathsMatchAndSortWithOrdinalCase()
    {
        var tree = Build(Write("Cases", [new(["calc","a"], "", "", []), new(["calc","A"], "", "", [])]));
        Assert.Equal(["calc A", "calc a", "calc add"], CommandLabels(tree.RenderHelp(tree.Route([]))));
        Assert.Equal(["calc","A"], tree.Route(["calc","A"]).Path);
        Assert.Equal(["calc","a"], tree.Route(["calc","a"]).Path);
    }

    [Fact]
    public void DuplicateLeavesReportBothSourcesInChineseCulture()
    {
        var local = Write("MathExtras", [Add]);
        AssertConflict(() => Build(local), "Command path conflict: 'calc add' is registered more than once.",
            "Host: MyCli.CalcCommand.Add", $"Plugin: MathExtras ({local})");
        var backup = new PluginCommand(["db","backup"], "", "", []);
        var a = Write("DbAdmin", [backup]);
        var b = Write("DbTools", [backup]);
        AssertConflict(() => Build(a, b), "Command path conflict: 'db backup' is registered more than once.",
            $"Plugin: DbAdmin ({a})", $"Plugin: DbTools ({b})");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void GroupAndLeafConflictAtPrefix(bool explicitGroup, bool groupFirst)
    {
        var groupId = groupFirst ? "A" : "Z";
        var group = Write(groupId, explicitGroup ? [] : [new(["db","get"], "", "", [])],
            explicitGroup ? [new(["db"], "")] : []);
        var leaf = Write("B", [new(["db"], "", "", [])]);
        AssertConflict(() => Build(group, leaf), "'db'", $"Plugin: {groupId} ({group})", $"Plugin: B ({leaf})");
    }

    [Fact]
    public void DuplicateIdsReportBothFiles()
    {
        var a = Write("Same", [], filename: "a");
        var b = Write("Same", [], filename: "b");
        AssertConflict(() => Build(a,b), "Same", a, b);
    }

    [Theory]
    [InlineData("--PROFILE", null, "argument", "--profile")]
    [InlineData("--other", "-p", "option", "-p")]
    public void OptionConflictIncludesSpellingAndBothSources(string name, string? alias, string kind, string conflict)
    {
        var path = Write("Extra", [new(["extra"], "", "", [new(name, kind, "int", false, false, alias, null, "")])]);
        AssertConflict(() => Build(path), conflict, "Host:", $"Plugin: Extra ({path})");
    }

    [Theory]
    [InlineData("--version", true)]
    [InlineData("--version extra", false)]
    [InlineData("calc --help", false)]
    [InlineData("--help calc", true)]
    [InlineData("calc -h extra", true)]
    [InlineData("-h", false)]
    [InlineData("-? calc", false)]
    [InlineData("calc -?", true)]
    public void ReservedPathSegmentsReportDeclaringSource(string path, bool isHost)
    {
        var command = Add with { Path = path.Split(' ') };
        if (isHost)
        {
            var catalog = Host with { Commands = [Host.Commands[0] with { Command = command }] };
            var builder = new CliApplicationBuilder().LoadPlugin(root.FullName);
            AssertConflict(() => builder.CreatePluginTree(() => catalog), $"'{path}'", "reserved", "Host: MyCli.CalcCommand.Add");
        }
        else
        {
            var manifest = Write("Extra", [command]);
            AssertConflict(() => Build(manifest), $"'{path}'", "reserved", $"Plugin: Extra ({manifest})");
        }
    }

    [Fact]
    public void VersionIsOnlyReservedAtRoot()
    {
        var manifest = Write("Extra", [Add with { Path = ["calc", "--version"] }]);
        var tree = Build(manifest);
        Assert.Equal(CommandRouteKind.Plugin, tree.Route(["calc", "--version"]).Kind);
        Assert.Equal(CommandRouteKind.Version, tree.Route(["--version"]).Kind);
    }

    private static string[] CommandLabels(string help) => help.Split("Commands:")[1].TrimStart('\r','\n')
        .Split(Environment.NewLine + Environment.NewLine)[0].Split(Environment.NewLine)
        .Select(line => line.Trim().Split("  ")[0]).ToArray();

    private static void AssertConflict(Action action, params string[] fragments)
    {
        var culture = CultureInfo.CurrentCulture;
        var ui = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            var error = Assert.Throws<PluginConfigurationException>(action);
            foreach (var fragment in fragments) Assert.Contains(fragment, error.Message);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = ui;
        }
    }

    private static PluginCommandTree Build(params string[] manifests)
    {
        var builder = new CliApplicationBuilder();
        foreach (var path in manifests) builder.LoadPlugin(path);
        return builder.CreatePluginTree(() => Host)!;
    }

    private string Write(string id, PluginCommand[] commands, PluginGroup[]? groups = null, string? filename = null)
    {
        var manifest = new PluginManifest(2, 2, id, RuntimeInformation.RuntimeIdentifier, id + ".dll", new string('a', 64), groups ?? [], commands, [], []);
        File.WriteAllText(Path.Combine(root.FullName, manifest.Library), "");
        var path = Path.Combine(root.FullName, (filename ?? id) + ".supercli.json");
        File.WriteAllText(path, JsonSerializer.Serialize(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return path;
    }

    public void Dispose() => root.Delete(true);
}
