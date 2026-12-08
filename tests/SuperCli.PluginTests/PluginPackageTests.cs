using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using static SuperCli.PluginTests.PublishedPluginFixture;

namespace SuperCli.PluginTests;

[Collection("Published plugins")]
public sealed class PluginPackageTests(PublishedPluginFixture fixture)
{
    [Theory]
    [InlineData("WINDOWS", true)]
    [InlineData("LINUX", true)]
    [InlineData("OSX", false)]
    [InlineData("FREEBSD", false)]
    public void ModuleVisibilityUsesSupportedPlatforms(string platform, bool expected)
    {
        var target = OSPlatform.Create(platform);
        Assert.Equal(expected, FixtureWorker.ModuleVisibility.Supports(os => os == target));
    }

    [Fact]
    public void PackagedServiceConsumersProcessTwoJobsAfterInstallation()
    {
        var worker = fixture.CreateProject("WorkerHost");
        var output = Path.Combine(worker, "out");
        DotNet(worker, "publish", "-c", "Release", "-r", fixture.Rid, "--self-contained", "false",
            "-p:PublishAot=false", "-p:JsonSerializerIsReflectionEnabledByDefault=false", "-o", output).EnsureSuccess();
        var plugins = Directory.CreateDirectory(Path.Combine(output, "plugins")).FullName;
        void Run(string scenario)
        {
            var result = DotNet(worker, Path.Combine(output, "WorkerHost.dll"), scenario);
            result.EnsureSuccess();
            Assert.Contains($"PASS {scenario}", result.Stdout);
            Assert.Contains(OperatingSystem.IsWindows() || OperatingSystem.IsLinux()
                ? "module-enumeration=observed"
                : "module-enumeration=unsupported", result.Stdout);
        }
        Run("empty");
        fixture.VerifyRestoredCandidates(worker, "SuperCli");
        var binaries = new[] { Path.Combine(output, OperatingSystem.IsWindows() ? "WorkerHost.exe" : "WorkerHost"),
            Path.Combine(output, "WorkerHost.dll") };
        var before = fixture.Snapshot("host-only", binaries);
        foreach (string name in new[] { "ExporterA", "ExporterB" })
        {
            var project = fixture.CreateProject(name);
            var publish = Path.Combine(project, "native-output");
            var install = Directory.CreateDirectory(Path.Combine(plugins, name)).FullName;
            DotNet(project, "publish", "-c", "Release", "-r", fixture.Rid, "-o", publish,
                "-p:EnableAotAnalyzer=true", "-p:EnableTrimAnalyzer=true", "-p:PublishTrimmed=true",
                "-p:ILLinkTreatWarningsAsErrors=true", "-p:IlcTreatWarningsAsErrors=true",
                "-p:JsonSerializerIsReflectionEnabledByDefault=false").EnsureSuccess();
            fixture.VerifyRestoredCandidates(project, "SuperCli", "SuperCli.PluginSdk");
            var manifestName = name + ".supercli.json";
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(publish, manifestName)));
            var library = manifest.RootElement.GetProperty("library").GetString()!;
            foreach (var file in new[] { manifestName, library })
                File.Copy(Path.Combine(publish, file), Path.Combine(install, file));
            Assert.Equal(name == "ExporterA" ? 0 : 1, manifest.RootElement.GetProperty("commands").GetArrayLength());
            Run(name == "ExporterA" ? "one" : "jobs");
        }
        Run("scope-drain");
        Assert.Equal(before, fixture.Snapshot("installed", binaries));
    }

    [Fact]
    public void IndependentPackagePublishesPairedManifestAndNativeExport()
    {
        var project = fixture.CreateProject();
        var publish = Path.Combine(project, "publish");
        string Publish(string id)
        {
            DotNet(project, "publish", "-c", "Release", "-r", fixture.Rid, "-o", publish,
                "-p:SuperCliPluginId=" + id).EnsureSuccess();
            var manifest = File.ReadAllBytes(Path.Combine(publish, "MathExtras.supercli.json"));
            using var doc = JsonDocument.Parse(new UTF8Encoding(false, true).GetString(manifest));
            var root = doc.RootElement;
            Assert.Equal(id.Length > 0 ? id : "MathExtras", root.GetProperty("id").GetString());
            Assert.Equal(fixture.Rid, root.GetProperty("rid").GetString());
            Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(2, root.GetProperty("abiVersion").GetInt32());
            Assert.Empty(root.GetProperty("imports").EnumerateArray());
            Assert.Empty(root.GetProperty("exports").EnumerateArray());
            var library = Path.Combine(publish, root.GetProperty("library").GetString()!);
            Assert.True(File.Exists(library));
            Assert.Equal("MathExtras", Path.GetFileNameWithoutExtension(library));
            Assert.Contains(root.GetProperty("commands").EnumerateArray(), cmd =>
                cmd.GetProperty("summary").GetString() == "计算平均值");
            if (OperatingSystem.IsWindows())
            {
                using var native = new PEReader(File.OpenRead(library));
                Assert.False(native.HasMetadata);
                var rva = native.PEHeaders.PEHeader!.ExportTableDirectory.RelativeVirtualAddress;
                var exports = native.GetSectionData(rva).GetReader();
                exports.Offset = 24;
                var count = exports.ReadInt32();
                exports.ReadInt32(); // export address table
                var names = native.GetSectionData(exports.ReadInt32()).GetReader();
                var exported = new List<string>();
                for (var i = 0; i < count; i++)
                {
                    var name = native.GetSectionData(names.ReadInt32()).GetReader();
                    var length = name.IndexOf(0);
                    exported.Add(name.ReadUTF8(length));
                }
                Assert.Equal(["supercli_connect_v2"], exported.Where(n => n.StartsWith("supercli_", StringComparison.Ordinal)));
            }
            var catalogId = root.GetProperty("catalogId").GetString()!;
            var managed = Path.Combine(project, "obj", "Release", "net10.0", fixture.Rid, "MathExtras.dll");
            using var pe = new PEReader(File.OpenRead(managed));
            var metadata = pe.GetMetadataReader();
            var catalogs = new List<string>();
            foreach (var attributeHandle in metadata.GetAssemblyDefinition().GetCustomAttributes())
            {
                var attribute = metadata.GetCustomAttribute(attributeHandle);
                if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
                var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
                if (constructor.Parent.Kind != HandleKind.TypeReference) continue;
                var parent = metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent);
                if (metadata.GetString(parent.Name) != "AssemblyMetadataAttribute") continue;
                var value = metadata.GetBlobReader(attribute.Value);
                Assert.Equal(1, value.ReadUInt16());
                if (value.ReadSerializedString() == "SuperCli.PluginCatalog.v2")
                    catalogs.Add(value.ReadSerializedString()!);
            }
            using var compiled = JsonDocument.Parse(Assert.Single(catalogs));
            foreach (var property in compiled.RootElement.EnumerateObject())
                Assert.True(JsonElement.DeepEquals(property.Value, root.GetProperty(property.Name)), property.Name);
            var type = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition)
                .Single(t => metadata.GetString(t.Name) == "PluginCatalog");
            var field = type.GetFields().Select(metadata.GetFieldDefinition)
                .Single(f => metadata.GetString(f.Name) == "CatalogId");
            var bytes = metadata.GetBlobBytes(metadata.GetConstant(field.GetDefaultValue()).Value);
            Assert.Equal(Encoding.Unicode.GetString(bytes), catalogId);
            return catalogId;
        }

        var original = Publish("");
        Assert.NotEqual(original, Publish("custom-id"));

        using var assets = JsonDocument.Parse(File.ReadAllText(Path.Combine(project, "obj", "project.assets.json")));
        var libraries = assets.RootElement.GetProperty("libraries");
        Assert.True(libraries.TryGetProperty("SuperCli/" + fixture.Version, out _));
        Assert.True(libraries.TryGetProperty("SuperCli.PluginSdk/" + fixture.Version, out _));
        var analyzers = DotNet(project, "msbuild", "-nologo", "-t:ResolveReferences", "-getItem:Analyzer");
        analyzers.EnsureSuccess();
        using var items = JsonDocument.Parse(analyzers.Stdout);
        Assert.Single(items.RootElement.GetProperty("Items").GetProperty("Analyzer").EnumerateArray(),
            a => a.GetProperty("Filename").GetString() == "SuperCli.SourceGenerator");
    }

    [Fact]
    public void PublishRequiresRestoreTimeAotSetting()
    {
        var project = fixture.CreateProject();
        var csproj = Path.Combine(project, "MathExtras.csproj");
        File.WriteAllText(csproj, File.ReadAllText(csproj).Replace("<PublishAot>true</PublishAot>", ""));
        // An unrelated consumer's restored runtime pack must not mask the SDK diagnostic.
        var result = DotNet(project, "publish", "-c", "Release", "-r", fixture.Rid,
            "-p:RestorePackagesPath=" + Path.Combine(fixture.Root, "cold-cache"));
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Set PublishAot to true in the plugin project", result.Stdout + result.Stderr);
    }

    [Theory]
    [InlineData(null, "Missing 'SuperCli.PluginCatalog.v2' assembly metadata")]
    [InlineData("{broken", "Invalid plugin catalog JSON")]
    [InlineData("{}", "Invalid v2 plugin catalog")]
    [InlineData("""{"id":"safe","catalogId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","schemaVersion":2,"abiVersion":2,"commands":[{}],"groups":[],"imports":[],"exports":[]}""", "'path' must be an array")]
    [InlineData("""{"id":"safe","catalogId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","schemaVersion":2,"schemaVersion":2,"abiVersion":2,"commands":[],"groups":[],"imports":[],"exports":[]}""", "Invalid plugin catalog JSON")]
    [InlineData("""{"id":"safe","catalogId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","schemaVersion":2,"abiVersion":2,"commands":[],"groups":[],"imports":[],"exports":[]}""", null)]
    public void ManifestTaskReadsOnlyPeMetadata(string? json, string? expectedError)
    {
        var project = fixture.CreateProject();
        var managed = Path.Combine(project, "Metadata.dll");
        var attribute = json == null ? "" :
            $"[assembly: System.Reflection.AssemblyMetadata(\"SuperCli.PluginCatalog.v2\", {SymbolDisplay.FormatLiteral(json, true)})]";
        var source = attribute + """

            static class Module
            {
                [System.Runtime.CompilerServices.ModuleInitializer]
                internal static void Initialize() => throw new System.Exception("Plugin code must not run during publish.");
            }
            """;
        var compil = CSharpCompilation.Create("Metadata", [CSharpSyntaxTree.ParseText(source)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using (var stream = File.Create(managed)) Assert.True(compil.Emit(stream).Success);
        string taskAssembly = Path.Combine(project, "SuperCli.PluginSdk.dll");
        using (var archive = ZipFile.OpenRead(Path.Combine(fixture.Feed, $"SuperCli.PluginSdk.{fixture.Version}.nupkg")))
            archive.GetEntry("tasks/net10.0/SuperCli.PluginSdk.dll")!.ExtractToFile(taskAssembly);
        new XDocument(new XElement("Project",
            new XElement("UsingTask", new XAttribute("TaskName", "SuperCli.PluginSdk.WritePluginManifest"),
                new XAttribute("AssemblyFile", taskAssembly)),
            new XElement("Target", new XAttribute("Name", "Extract"),
                new XElement("WritePluginManifest", new XAttribute("ManagedAssembly", managed),
                    new XAttribute("NativeBinary", "Plugin.dll"), new XAttribute("RuntimeIdentifier", "test-target-rid"),
                    new XAttribute("PublishDirectory", project))))).Save(Path.Combine(project, "Extract.proj"));
        File.WriteAllBytes(Path.Combine(project, "Plugin.dll"), [1]);
        var manifest = Path.Combine(project, "Plugin.supercli.json");
        File.WriteAllText(manifest, "previous manifest");
        var result = DotNet(project, "msbuild", "Extract.proj", "-t:Extract");
        if (expectedError == null)
        {
            result.EnsureSuccess();
            using var parsed = JsonDocument.Parse(File.ReadAllText(manifest));
            Assert.Equal("safe", parsed.RootElement.GetProperty("id").GetString());
            Assert.Equal("test-target-rid", parsed.RootElement.GetProperty("rid").GetString());
        }
        else
        {
            Assert.NotEqual(0, result.ExitCode);
            Assert.DoesNotContain("MSB4018", result.Stdout);
            Assert.Contains(managed, result.Stdout);
            Assert.Contains(expectedError, result.Stdout);
            Assert.Equal("previous manifest", File.ReadAllText(manifest));
        }
    }

    [Fact]
    public void SdkInstallsPluginAuthorSkill()
    {
        var project = fixture.CreateProject();
        var expected = File.ReadAllBytes(Path.Combine(Repository, "skill", "supercli-plugin-sdk", "SKILL.md"));
        using var archive = ZipFile.OpenRead(Path.Combine(fixture.Feed, $"SuperCli.PluginSdk.{fixture.Version}.nupkg"));
        var entry = Assert.Single(archive.Entries, e => e.FullName == "build/skill/supercli-plugin-sdk/SKILL.md");
        using var stream = entry.Open();
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        Assert.Equal(expected, bytes.ToArray());
        void CheckInstall(string root)
        {
            foreach (var folder in new[] { ".agents", ".claude" })
                Assert.Equal(expected, File.ReadAllBytes(Path.Combine(root, folder, "skills", "supercli-plugin-sdk", "SKILL.md")));
        }
        DotNet(project, "build", "-p:SuperCliInstallSkill=false").EnsureSuccess();
        Assert.False(Directory.Exists(Path.Combine(project, ".agents")));
        DotNet(project, "build", "--no-restore").EnsureSuccess();
        CheckInstall(project);
        DotNet(project, "build", "--no-restore").EnsureSuccess();
        CheckInstall(project);
        var custom = Path.Combine(fixture.Root, "custom");
        DotNet(project, "build", "--no-restore", "-p:SuperCliSkillRoot=" + custom).EnsureSuccess();
        CheckInstall(custom);
    }
}
