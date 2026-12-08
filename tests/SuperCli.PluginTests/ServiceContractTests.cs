using System.Globalization;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SuperCli.SourceGenerator;

namespace SuperCli.PluginTests;

public class ServiceContractTests
{
    private const string Registration = """
        using Microsoft.Extensions.DependencyInjection;
        using SuperCli;
        internal static class Registrations { public static void Add(IServiceCollection s) => s.ImportService<IWire>(); }
        """;

    private static GeneratorFixture Fixture(string declarations, string version = "1.0", bool plugin = false)
        => new([Registration, "[assembly: System.Reflection.AssemblyVersion(\"" + version + "\")]\n" + declarations],
            plugin: plugin, assemblyName: "Wire");

    private static ServiceContractModel Model(Compilation compilation)
        => ServiceContractModel.Create(compilation.GetTypeByMetadataName("IWire")!,
            d => Assert.Fail(d.ToString()))!;

    [Fact]
    public void IndependentlyCompiledContractsHaveGoldenSlotsBytesAndHash()
    {
        const string golden = "0200000004000000576972650000000005000000495769726502000000040000005769726500000000"
            + "0500000049576972650100000041060000006d6574686f640100000003000000693634030000006933320400"
            + "000073796e6300040000005769726500000000050000004957697265010000005a060000006d6574686f640000"
            + "000004000000766f69640400000073796e630100000000";
        const string signature = "9A46246617A16C2C5D775304B019AA77F69EB1BDE9C3EDC4D4A8D6A3A75CC57B";
        foreach (var fixture in new[]
                 {
                     Fixture("public interface IWire { void Z(System.Threading.CancellationToken t); int A(long arg); }"),
                     Fixture("public interface IWire { int A(long renamed); void Z(System.Threading.CancellationToken ct); }", "8.7", true)
                 })
        {
            var model = Model(fixture.Compilation);
            Assert.Equal(("Wire", "", "IWire"), model.ContractId);
            Assert.Equal(["A", "Z"], model.Slots.Select(s => s.Member.Name));
            Assert.Equal(Convert.FromHexString(golden), model.CanonicalBytes);
            Assert.Equal(signature, Convert.ToHexString(model.Hash));
            var signed = ((CSharpCompilation)fixture.Compilation).WithOptions(
                ((CSharpCompilationOptions)fixture.Compilation.Options)
                .WithCryptoPublicKey([.. typeof(object).Assembly.GetName().GetPublicKey()!]).WithDelaySign(true));
            var signedModel = Model(signed);
            Assert.NotEqual(model.ContractId, signedModel.ContractId);
            Assert.NotEqual(model.Hash, signedModel.Hash);
        }
    }

    [Fact]
    public void AllInheritedDeclarationsOccupyExactlyOneSlotEach()
    {
        var model = Model(Fixture("""
            public interface IRoot { void Open(); }
            public interface ILeft : IRoot { int Rate { get; set; } }
            public interface IRight : IRoot { int Rate { get; set; } }
            public interface IWire : IRight, ILeft { }
            """).Compilation);
        Assert.Equal(["ILeft:get", "ILeft:set", "IRight:get", "IRight:set", "IRoot:method"],
            model.Slots.Select(s => s.Member.ContainingType.Name + ":" + s.Kind));
    }

    [Fact]
    public void HashReflectsNestedDtoPropertiesAndMemberAbi()
    {
        const string source = """
            public record Leaf(long Size);
            public record Box(Leaf[] Items);
            public interface IWire { System.Threading.Tasks.Task<Box> Read(); int Count { get; } }
            """;
        var original = Model(Fixture(source).Compilation);
        foreach (var variant in new[] { source.Replace("long Size", "int Size"), source.Replace("get;", "get; set;"),
                     source.Replace(".Task<", ".ValueTask<"), source.Replace("int Count", "void Read(int n); int Count") })
            Assert.NotEqual(original.Hash, Model(Fixture(variant).Compilation).Hash);
    }

    [Fact]
    public void AsyncKindsAndTrailingTokenOverloadsHaveSeparateSlots()
    {
        var model = Model(Fixture("""
            public interface IWire {
                void A(System.Threading.CancellationToken ct); void A();
                System.Threading.Tasks.Task B();
                System.Threading.Tasks.Task<int> C();
                System.Threading.Tasks.ValueTask D();
                System.Threading.Tasks.ValueTask<int> E();
            }
            """).Compilation);
        Assert.Equal(["sync", "sync", "task", "taskOf", "valueTask", "valueTaskOf"], model.Slots.Select(s => s.AsyncKind));
        Assert.Equal([false, true], model.Slots.Take(2).Select(s => s.HasCancellationToken));
        Assert.Equal(["void", "void", "void", "i32", "void", "i32"], model.Slots.Select(s => s.Result.Tag));
    }

    [Fact]
    public void IndependentlyReferencedGenericContractsPreserveClosedDtoIdentities()
    {
        const string declarations = """
            public class Box<T> { public T Item { get; init; } }
            public class Marker<T> { }
            public interface IWire { Box<Box<int>> Read(); Marker<dynamic> Label(); }
            """;
        var library = Fixture(declarations);
        using var stream = new MemoryStream();
        var emitted = library.Compilation.Emit(stream);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        var reference = MetadataReference.CreateFromImage(stream.ToArray());
        var host = new GeneratorFixture([Registration], assemblyName: "SeparateHost", dependencies: [reference]);
        var hostModel = Model(host.Compilation);
        Assert.Equal(Model(library.Compilation).Hash, hostModel.Hash);
        Assert.Equal(3, hostModel.Values.Count(s => s.Dto != null));
        host.Emit();
    }

    [Fact]
    public void RawStringCodecUsesStrictUtf8AndDistinguishesEmptyFromEmbeddedNul()
    {
        var fixture = Fixture("public interface IWire { string Read(); }");
        var model = Model(fixture.Compilation);
        var codec = model.CodecName(model.Slots.Single().Result);
        var harness = $$"""
            using System;
            using System.Text;
            public static class Harness {
                public static bool Run() {
                    if ({{codec}}.EncodeUtf8("").Length != 0 ||
                        !{{codec}}.EncodeUtf8("中\0文").AsSpan().SequenceEqual(new byte[] { 228,184,173,0,230,150,135 }) ||
                        {{codec}}.DecodeUtf8(new byte[] { 0 }) != "\0") return false;
                    try { {{codec}}.DecodeUtf8(new byte[] { 255 }); return false; } catch (DecoderFallbackException) { }
                    try { {{codec}}.EncodeUtf8("\ud800"); return false; } catch (EncoderFallbackException) { }
                    return true;
                }
            }
            """;
        Assert.True(Run(fixture.Compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(harness))));
    }

    [Fact]
    public void EquivalentClosedDtoSpellingsShareOneWireShape()
    {
        const string source = "public class Tag<T> {} public interface IWire { Tag<object> A(); Tag<dynamic> B(); }";
        var mixed = Model(Fixture(source).Compilation);
        var plain = Model(Fixture(source.Replace("dynamic", "object")).Compilation);
        Assert.Equal(plain.Hash, mixed.Hash);
        Assert.Equal(mixed.CodecName(mixed.Slots[0].Result), mixed.CodecName(mixed.Slots[1].Result));
    }

    [Theory]
    [InlineData("event System.Action Update;", "", "SCGEN204")]
    [InlineData("int this[int i] { get; }", "", "SCGEN204")]
    [InlineData("int Read<T>();", "", "SCGEN204")]
    [InlineData("void Read(ref int x, out byte y);", "", "SCGEN204")]
    [InlineData("void Read(System.Threading.CancellationToken ct, int x);", "", "SCGEN204")]
    [InlineData("System.Action Read();", "", "SCGEN204")]
    [InlineData("System.IO.Stream Read();", "", "SCGEN204")]
    [InlineData("object Read();", "", "SCGEN204")]
    [InlineData("decimal Read();", "", "SCGEN204")]
    [InlineData("IWire Read();", "", "SCGEN204")]
    [InlineData("Node Read();", "public record Node(Node[] Children);", "SCGEN205")]
    [InlineData("Node Read();", "public class Node { public int X {get;set;} public Node(){} public Node(int x){} }", "SCGEN205")]
    [InlineData("Node Read();", "public class Node { public int X; }", "SCGEN205")]
    [InlineData("Node<int> Read();", "public class Node<T> { public Node<T[]> Child {get;init;} }", "SCGEN205")]
    [InlineData("Node<int> Read();", "public record Box<T>(T Item); public record Node<T>(Box<Node<T[]>> Child);", "SCGEN205")]
    [InlineData("int Value { get; protected set; }", "", "SCGEN204")]
    [InlineData("int Count { get; init; }", "", "SCGEN204")]
    [InlineData("static int Read() => 0;", "", "SCGEN204")]
    public void InvalidContractReportsTheMemberAndSkipsItsCodec(string member, string dto, string diagnosticId)
    {
        var fixture = Fixture("public interface IWire { " + member + " } " + dto);
        var error = Assert.Single(fixture.Diagnostics.Where(d => d.Id == diagnosticId));
        Assert.Contains("IWire", error.GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Compilation.SyntaxTrees, t => t.FilePath.Contains("ServiceCodecs_"));
    }

    [Theory]
    [InlineData("fr-FR")]
    [InlineData("zh-CN")]
    public void GeneratedDtoCodecRoundTripsAndRejectsMalformedData(string culture)
    {
        const string declarations = """
            public record Row(long Min, ulong Max, char Code, int? Optional, float F, double D, string Text);
            public class Envelope {
                public Envelope(Row[][] rows) => Rows = rows;
                public Row[][] Rows { get; init; }
                public required string Tag { get; init; }
            }
            public interface IWire { Envelope Read(); }
            """;
        var fixture = Fixture(declarations);
        var model = Model(fixture.Compilation);
        var codec = model.CodecName(model.Slots.Single().Result);
        var harness = $$"""
            using System;
            using System.IO;
            using System.Text.Json;
            using System.Text;
            public static class Harness {
                private static byte[] Write(Envelope value) {
                    using var buffer = new MemoryStream();
                    using (var writer = new Utf8JsonWriter(buffer)) {{codec}}.Write(writer, value);
                    return buffer.ToArray();
                }
                private static Envelope Read(byte[] data) {
                    var reader = new Utf8JsonReader(data);
                    reader.Read();
                    return {{codec}}.Read(ref reader);
                }
                public static bool Run() {
                    var row = new Row(long.MinValue, ulong.MaxValue, '\udfff', null, float.PositiveInfinity, double.NaN, "中\0文");
                    var other = new Row(long.MaxValue, 0, 'A', -42, 1.5f, double.NegativeInfinity, null);
                    var dto = new Envelope([[row, other], [], null]) { Tag = "" };
                    var result = Read(Write(dto));
                    if (Read(Write(null)) != null || result.Rows[0][0] != row || result.Rows[0][1] != other ||
                        result.Rows[1].Length != 0 || result.Rows[2] != null || result.Tag != "") return false;
                    foreach (var bad in new[] { "{}"u8.ToArray(), "{\"Rows\":2,\"Tag\":\"ok\"}"u8.ToArray(),
                        new byte[] { 123,34,82,111,119,115,34,58,91,93,44,34,84,97,103,34,58,34,255,34,125 } }) {
                        try { Read(bad); return false; } catch (JsonException) { }
                    }
                    return true;
                }
            }
            """;
        var compilation = fixture.Compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(harness));
        var current = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            Assert.True(Run(compilation));
        }
        finally { CultureInfo.CurrentCulture = current; }
    }

    [Fact]
    public void AllEnumWidthsRoundTripTheirExtremeValues()
    {
        var types = new[] { "sbyte","byte","short","ushort","int","uint","long","ulong" };
        var declarations = string.Concat(types.Select((t,i) => $"public enum E{i} : {t} {{ Max = {t}.MaxValue }}\n"))
            + "public record Values(" + string.Join(", ", types.Select((_,i) => $"E{i} V{i}")) + ");"
            + "public interface IWire { Values Read(); }";
        var fixture = Fixture(declarations);
        var model = Model(fixture.Compilation);
        var codec = model.CodecName(model.Slots.Single().Result);
        var harness = $$"""
            using System.IO;
            using System.Text.Json;
            public static class Harness {
                public static bool Run() {
                    var values = new Values(E0.Max,E1.Max,E2.Max,E3.Max,E4.Max,E5.Max,E6.Max,E7.Max);
                    using var stream = new MemoryStream();
                    using (var writer = new Utf8JsonWriter(stream)) {{codec}}.Write(writer, values);
                    var reader = new Utf8JsonReader(stream.ToArray());
                    reader.Read();
                    return {{codec}}.Read(ref reader) == values;
                }
            }
            """;
        Assert.True(Run(fixture.Compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(harness))));
    }

    [Theory]
    [InlineData("Box<int> Seed(); Box<Middle> Read();")]
    [InlineData("Box<Middle> Read(); Box<int> Seed();")]
    public void FiniteGenericDtoGraphIsIndependentOfDiscoveryOrder(string slots)
    {
        var fixture = Fixture("public record Box<T>(T Item); public record Middle(Box<int> Item);" +
            "public interface IWire { " + slots + " }");
        var model = Model(fixture.Compilation);
        Assert.Equal(3, model.Values.Count(v => v.Dto != null));
        fixture.Emit();
    }

    [Fact]
    public void InheritedGenericPropertiesOnlyExpandTransmittedArguments()
    {
        var fixture = Fixture("""
            public record Marker<T>();
            public class Base<T> { public T Item { get; init; } }
            public class Wrapper<T> : Base<Marker<Wrapper<T[]>>> { }
            public interface IWire { Wrapper<int> Read(); }
            """);
        var model = Model(fixture.Compilation);
        Assert.Equal(2, model.Values.Count(v => v.Dto != null));
        fixture.Emit();
    }

    [Fact]
    public void ApplicationExceptionsFromNestedDtoConstructionRetainTheirType()
    {
        var fixture = Fixture("""
            public class Item {
                public Item(int x) { if (x < 0) throw new System.FormatException("constructor"); X = x; }
                public int X { get; set; }
                public int Y { get => 0; init { if (value < 0) throw new System.InvalidOperationException("initializer"); } }
            }
            public interface IWire { Item[] Read(); }
            """);
        var model = Model(fixture.Compilation);
        var codec = model.CodecName(model.Slots.Single().Result);
        var harness = $$"""
            public static class Harness {
                public static bool Run() {
                    try { {{codec}}.Decode("[{\"X\":-1,\"Y\":0}]"u8); return false; }
                    catch (System.FormatException e) when (e.Message == "constructor") { }
                    try { {{codec}}.Decode("[{\"X\":0,\"Y\":-1}]"u8); return false; }
                    catch (System.InvalidOperationException e) when (e.Message == "initializer") { }
                    try { {{codec}}.Decode("[{\"X\":\"wrong\",\"Y\":0}]"u8); return false; }
                    catch (System.Text.Json.JsonException) { return true; }
                }
            }
            """;
        Assert.True(Run(fixture.Compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(harness))));
    }

    [Fact]
    public void DeeplyNestedFiniteDataRoundTrips()
    {
        const int depth = 70;
        var fixture = Fixture("public interface IWire { int" + string.Concat(Enumerable.Repeat("[]", depth)) + " Read(); }");
        var model = Model(fixture.Compilation);
        var codec = model.CodecName(model.Slots.Single().Result);
        var json = new string('[', depth) + "42" + new string(']', depth);
        var harness = $$"""
            using System;
            public static class Harness {
                public static bool Run() => {{codec}}.Encode({{codec}}.Decode("{{json}}"u8)).AsSpan().SequenceEqual("{{json}}"u8);
            }
            """;
        Assert.True(Run(fixture.Compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(harness))));
    }

    [Fact]
    public void GlobalDtoNamesCanMatchFrameworkCodecTypes()
    {
        var fixture = Fixture("""
            public record JsonException(long Value);
            public record JsonTokenType(JsonException Error);
            public record Utf8JsonReader(JsonTokenType State);
            public record Utf8JsonWriter(Utf8JsonReader Reader);
            public record UTF8Encoding(string Text);
            public record List<T>(T Item);
            public interface IWire { List<Utf8JsonWriter>[] Read(); UTF8Encoding Text(); }
            """);
        fixture.Emit();
    }

    private static bool Run(Compilation compilation)
    {
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return (bool)Assembly.Load(stream.ToArray()).GetType("Harness")!.GetMethod("Run")!.Invoke(null, null)!;
    }
}
