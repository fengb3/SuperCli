using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using SuperCli.Exceptions;

namespace SuperCli.PluginTests;

public sealed class PluginRegistryTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("supercli-插件-");
    private readonly CliApplicationBuilder builder = new();

    [Fact]
    public void DirectoryDiscoversRootAndDirectChildren()
    {
        WriteManifest("A");
        WriteManifest("B", "child");
        WriteManifest("C", Path.Combine("child", "grandchild"));
        WriteManifest("D", filename: "D.json");

        Assert.Same(builder, builder.LoadPlugin(root.FullName));
        Assert.Equal(["A", "B"], RegisteredIds());
    }

    [Fact]
    public void ManifestAndLibrarySelectOnlyTheirPlugin()
    {
        var manifest = WriteManifest("A");
        WriteManifest("B");

        builder.LoadPlugin(manifest);
        Assert.Equal(["A"], RegisteredIds());

        var library = Path.Combine(root.FullName, "B.dll");
        var libraryBuilder = new CliApplicationBuilder().LoadPlugin(library);
        var registration = Assert.Single(libraryBuilder.Plugins.Snapshot());
        Assert.Equal("B", registration.Manifest.Id);
        Assert.Equal(Path.Combine(root.FullName, "B.supercli.json"), registration.ManifestPath);
        Assert.Equal(library, registration.LibraryPath);
    }

    [Fact]
    public async Task ApplicationCannotExecuteACommandRouteFromAnotherSnapshot()
    {
        var manifest = WriteManifest("Later", configure: value =>
            value["commands"] = JsonNode.Parse("""[{"path":["later"]}]"""));
        var empty = Directory.CreateDirectory(Path.Combine(root.FullName, "empty"));
        static Plugins.HostCommandCatalog Host() => new("", "", [], [], []);
        await using var first = builder.LoadPlugin(empty.FullName).CreatePluginTree(Host)!;
        await using var second = builder.LoadPlugin(manifest).CreatePluginTree(Host)!;
        string[] args = ["later"];
        Assert.Throws<ArgumentException>(() => first.ExecutePlugin(second.Route(args), args, "json", default));
    }

    [Fact]
    public void RelativePathUsesCallingWorkingDirectory()
    {
        var manifest = WriteManifest("A");
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, manifest);

        builder.LoadPlugin(relative);

        Assert.Equal(manifest, Assert.Single(builder.Plugins.Snapshot()).ManifestPath);
    }

    [Fact]
    public void EmptyDirectoryEnablesPluginMode()
    {
        Assert.False(builder.Plugins.IsEnabled);

        builder.LoadPlugin(root.FullName);

        Assert.True(builder.Plugins.IsEnabled);
        Assert.Empty(builder.Plugins.Snapshot());
    }

    [Fact]
    public void RepeatedLoadsOfSameManifestRegisterOnce()
    {
        var manifest = WriteManifest("A");

        builder.LoadPlugin(root.FullName);
        builder.LoadPlugin(Path.Combine(root.FullName, ".", Path.GetFileName(manifest)));
        builder.LoadPlugin(Path.Combine(root.FullName, "A.dll"));

        Assert.Equal(["A"], RegisteredIds());
    }

    [Fact]
    public void BatchFailurePreservesPreviousSnapshot()
    {
        builder.LoadPlugin(WriteManifest("A"));
        var previous = builder.Plugins.Snapshot();
        WriteManifest("B");
        var brokenManifest = WriteManifest("C");
        File.WriteAllText(brokenManifest, "{");

        var exception = Assert.Throws<PluginConfigurationException>(() => builder.LoadPlugin(root.FullName));
        Assert.Contains(brokenManifest, exception.Message);
        Assert.Equal(["A"], RegisteredIds());

        WriteManifest("C");
        builder.LoadPlugin(root.FullName);
        Assert.Equal(["A", "B", "C"], RegisteredIds());
        Assert.Equal("A", Assert.Single(previous).Manifest.Id);
    }

    [Fact]
    public void V1InMixedBatchKeepsPriorSnapshot()
    {
        builder.LoadPlugin(WriteManifest("A"));
        var previous = builder.Plugins.Snapshot();
        WriteManifest("B");
        var old = WriteManifest("Legacy", configure: json =>
        {
            json["schemaVersion"] = 1;
            json["abiVersion"] = 1;
            json.Remove("rid");
        });

        var error = Assert.Throws<PluginConfigurationException>(() => builder.LoadPlugin(root.FullName));
        Assert.Contains(old, error.Message);
        Assert.Contains("schemaVersion=1", error.Message);
        Assert.Contains("abiVersion=1", error.Message);
        Assert.Contains("Republish the host and plugin with matching SuperCli and SuperCli.PluginSdk packages.", error.Message);
        Assert.Equal(previous, builder.Plugins.Snapshot());
    }

    [Fact]
    public void MissingPathReportsSourceInEnglish()
    {
        var missing = Path.Combine(root.FullName, "missing");

        AssertConfigurationError(missing, missing, "does not exist");
    }

    [Theory]
    [InlineData("id", "\"\"", "id")]
    [InlineData("catalogId", "null", "catalogId")]
    [InlineData("catalogId", "\"fixture\"", "SHA-256")]
    [InlineData("imports", "null", "imports")]
    [InlineData("exports", "null", "exports")]
    [InlineData("rid", "\"incompatible-rid\"", "RID")]
    [InlineData("schemaVersion", "1", "schemaVersion")]
    [InlineData("abiVersion", "1", "abiVersion")]
    [InlineData("library", "\"../A.dll\"", "file name")]
    [InlineData("library", "\"sub\\\\A.dll\"", "file name")]
    [InlineData("library", "\"C:A.dll\"", "file name")]
    [InlineData("library", "\"/A.dll\"", "file name")]
    [InlineData("library", "\".\"", "file name")]
    [InlineData("library", "\"..\"", "file name")]
    [InlineData("library", "\"missing.dll\"", "does not exist")]
    [InlineData("commands", "null", "commands")]
    [InlineData("commands", "[{\"path\":[]}]", "path")]
    [InlineData("commands", "[{\"path\":[\"calc\",\"\"]}]", "path")]
    [InlineData("commands", "[{\"path\":[\"add\"],\"parameters\":[{\"name\":\"--x\",\"kind\":\"other\",\"type\":\"int\",\"required\":true,\"isFlag\":false}]}]", "kind")]
    [InlineData("commands", "[{\"path\":[\"add\"],\"parameters\":[{\"name\":\"--x\",\"kind\":\"option\",\"type\":\"int\",\"required\":true,\"isFlag\":\"false\"}]}]", "isFlag")]
    public void InvalidFieldReportsManifestInEnglish(string field, string json, string reason)
    {
        var manifest = WriteManifest("A", configure: value => value[field] = JsonNode.Parse(json));

        AssertConfigurationError(manifest, manifest, reason);
    }

    [Fact]
    public void MalformedJsonReportsManifestInEnglish()
    {
        var manifest = WriteManifest("A");
        File.WriteAllText(manifest, "{");

        AssertConfigurationError(manifest, manifest, "invalid JSON");
    }

    [Fact]
    public void SingleLibraryMustMatchManifestEntry()
    {
        WriteManifest("B");
        var manifest = WriteManifest("A", configure: value => value["library"] = "B.dll");
        var library = Path.Combine(root.FullName, "A.dll");

        AssertConfigurationError(library, manifest, "does not match");
    }

    [Fact]
    public void AbbreviatedManifestDefaultsMissingFlagsToFalse()
    {
        var manifest = WriteManifest("MathExtras", configure: value =>
            value["commands"] = JsonNode.Parse("""
                [{"path":["calc","average"],"summary":"计算平均值","parameters":[
                  {"name":"--x","kind":"option","type":"double","required":true},
                  {"name":"--y","kind":"option","type":"double","required":true}
                ]}]
                """));

        builder.LoadPlugin(manifest);

        var metadata = Assert.Single(builder.Plugins.Snapshot()).Manifest;
        var command = Assert.Single(metadata.Commands);
        Assert.Equal(["--x", "--y"], command.Parameters.Select(parameter => parameter.Name));
        Assert.All(command.Parameters, parameter => Assert.False(parameter.IsFlag));
    }

    [Fact]
    public void MetadataPreservesAuthorTextAndParameterOrder()
    {
        var manifest = WriteManifest("A", configure: value =>
        {
            value["groups"] = JsonNode.Parse("""[{"path":["Calc"],"summary":"计算"}]""");
            value["commands"] = JsonNode.Parse("""
                [{"path":["Calc","Sum"],"parameters":[
                  {"name":"--x","kind":"argument","type":"int","required":true},
                  {"name":"--verbose","kind":"option","type":"bool","required":false,"isFlag":true,
                   "shortName":"-v","default":"false","description":"详细输出"}
                ]}]
                """);
        });

        builder.LoadPlugin(manifest);

        var metadata = Assert.Single(builder.Plugins.Snapshot()).Manifest;
        Assert.Equal("计算", Assert.Single(metadata.Groups).Summary);
        var command = Assert.Single(metadata.Commands);
        Assert.Equal(["Calc", "Sum"], command.Path);
        Assert.Equal("", command.Summary);
        Assert.Equal("", command.Example);
        Assert.Collection(command.Parameters,
            parameter =>
            {
                Assert.Equal("--x", parameter.Name);
                Assert.Equal("argument", parameter.Kind);
                Assert.False(parameter.IsFlag);
                Assert.Equal("", parameter.Description);
                Assert.Null(parameter.ShortName);
            },
            parameter =>
            {
                Assert.Equal("--verbose", parameter.Name);
                Assert.True(parameter.IsFlag);
                Assert.Equal("-v", parameter.ShortName);
                Assert.Equal("false", parameter.Default);
                Assert.Equal("详细输出", parameter.Description);
            });
    }

    private string[] RegisteredIds() => builder.Plugins.Snapshot()
        .Select(registration => registration.Manifest.Id)
        .Order(StringComparer.Ordinal)
        .ToArray();

    private void AssertConfigurationError(string input, string source, string reason)
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            var exception = Assert.Throws<PluginConfigurationException>(() => builder.LoadPlugin(input));
            Assert.Contains(source, exception.Message);
            Assert.Contains(reason, exception.Message);
            Assert.False(builder.Plugins.IsEnabled);
            Assert.Empty(builder.Plugins.Snapshot());
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    private string WriteManifest(string id, string subdirectory = "", string? filename = null,
        Action<JsonObject>? configure = null)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root.FullName, subdirectory)).FullName;
        var metadata = new JsonObject
        {
            ["schemaVersion"] = 2,
            ["abiVersion"] = 2,
            ["id"] = id,
            ["rid"] = RuntimeInformation.RuntimeIdentifier,
            ["library"] = id + ".dll",
            ["catalogId"] = new string('a', 64),
            ["imports"] = new JsonArray(),
            ["exports"] = new JsonArray(),
            ["commands"] = new JsonArray()
        };
        configure?.Invoke(metadata);
        File.WriteAllText(Path.Combine(directory, id + ".dll"), "");

        var manifest = Path.Combine(directory, filename ?? id + ".supercli.json");
        File.WriteAllText(manifest, metadata.ToJsonString());
        return manifest;
    }

    public void Dispose() => root.Delete(recursive: true);
}
