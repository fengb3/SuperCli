using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SuperCli.PluginTests;

[Collection("Plugin console")]
public sealed class ConcreteOutputTests
{
    private const string Source = """
        using SuperCli;
        using SuperCli.Attributes;

        public record Item(int Number, string Name, bool Enabled, ulong[] Limits, decimal? Amount);
        public record Page(Item[] Items);

        [Command("sample")]
        public class Sample
        {
            [Command("read")]
            public Page Read() => new Page(new Item[]
            {
                new(int.MinValue, "a\"b", true, new ulong[] { 0, ulong.MaxValue }, decimal.MaxValue),
                new(int.MaxValue, "", false, new ulong[0], null)
            });
        }

        public static class Entry
        {
            public static async System.Threading.Tasks.Task<int> Run() =>
                await CliApplication.RunOnceAsync(new[] { "sample", "read" });
        }
        """;

    [Fact]
    public void GeneratedJsonWritersBindToOneConcreteFormatter()
    {
        var compilation = new GeneratorFixture([Source]).Compilation;
        var formatter = compilation.GetTypeByMetadataName("SuperCli.OutputJsonFormatter");
        Assert.NotNull(formatter);
        Assert.True(formatter.IsSealed);
        var writers = compilation.GetTypeByMetadataName("SuperCli.GeneratedOutput")!;
        var methods = writers.GetMembers().OfType<IMethodSymbol>().Where(m => m.Name.StartsWith("Write_") && m.Parameters[0].Type.Name == "OutputJsonFormatter").ToArray();
        Assert.NotEmpty(methods);
        Assert.All(methods, m => Assert.True(SymbolEqualityComparer.Default.Equals(formatter, m.Parameters[0].Type)));

        var tree = writers.DeclaringSyntaxReferences.Single().SyntaxTree;
        var model = compilation.GetSemanticModel(tree);
        var nodes = tree.GetRoot().DescendantNodes();
        Assert.Single(nodes.OfType<ObjectCreationExpressionSyntax>(),
            n => SymbolEqualityComparer.Default.Equals(formatter, model.GetTypeInfo(n).Type));
        var calls = nodes.OfType<InvocationExpressionSyntax>()
            .Select(n => model.GetSymbolInfo(n).Symbol).OfType<IMethodSymbol>()
            .Where(m => SymbolEqualityComparer.Default.Equals(formatter, m.ContainingType))
            .Select(m => m.Name).ToArray();
        Assert.Contains("WriteInt32", calls);
        Assert.Contains("WriteString", calls);
    }

    [Fact]
    public async Task JsonPreservesScalarTypesAndPrecisionAcrossNestedRows()
    {
        var run = new GeneratorFixture([Source]).Emit().GetType("Entry")!.GetMethod("Run")!
            .CreateDelegate<Func<Task<int>>>();
        var saved = Console.Out;
        using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            Assert.Equal(0, await run());
        }
        finally { Console.SetOut(saved); }
        using var document = JsonDocument.Parse(output.ToString());
        var rows = document.RootElement.GetProperty("items");
        Assert.Equal(2, rows.GetArrayLength());
        Assert.Equal(int.MinValue, rows[0].GetProperty("number").GetInt32());
        Assert.Equal("a\"b", rows[0].GetProperty("name").GetString());
        Assert.True(rows[0].GetProperty("enabled").GetBoolean());
        Assert.Equal(ulong.MaxValue, rows[0].GetProperty("limits")[1].GetUInt64());
        Assert.Equal(decimal.MaxValue, rows[0].GetProperty("amount").GetDecimal());
        Assert.Equal(int.MaxValue, rows[1].GetProperty("number").GetInt32());
        Assert.False(rows[1].GetProperty("enabled").GetBoolean());
        Assert.Equal(0, rows[1].GetProperty("limits").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("amount").ValueKind);
    }
}
