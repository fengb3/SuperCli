namespace SuperCli.PluginTests;

[Collection("Plugin console")]
public sealed class OutputBindingTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.Threading;
        using System.Threading.Tasks;
        using SuperCli;
        using SuperCli.Attributes;

        [assembly: EnabledOutputFormats("json", "text", "jsonl", "markdown", "report")]
        public record Row(int Id);
        public record Manual(string Value);

        [Command("test")]
        public class Commands
        {
            [Command("count")] public int Count() => 23;
            [Command("async")] public Task<int> Async() => Task.FromResult(17);
            [Command("flag")] public ValueTask<bool> Flag() => new ValueTask<bool>(true);
            [Command("silent")] public ValueTask Silent() => default;
            [Command("empty")] public int? Empty() => null;
            [Command("code")] public int Code(CommandExecuteContext context)
            {
                context.ExitCode = 7;
                return 19;
            }
            [Command("print")] public ValueTask Print(IOutput output) => output.WriteAsync("a\nb");
            [Command("delegate")] public ValueTask Send(IOutput output)
            {
                Func<Manual, ValueTask> write = output.WriteAsync;
                return write(new Manual("delegated"));
            }
            [Command("nullable")] public Row[] WithNulls() => new Row[] { null, new Row(8), null };
            [Command("row")] public Row Get() => new Row(8);
            [Command("rows")] public List<Row> List() => new List<Row> { new Row(8), new Row(9) };
        }

        [OutputFormat("report", "r")]
        public sealed class General : OutputFormatterBase
        {
            public override void WriteString(string name, string value) => Writer.Write(name + "=" + value + ";");
            public override void WriteInt32(string name, int value) => Writer.Write(name + "#" + value + ";");
        }

        [OutputFormat("report")]
        public sealed class Exact(CommandExecuteContext context) : IOutputFormatter<Row>
        {
            ValueTask IOutputFormatter<Row>.WriteAsync(Row value, TextWriter writer, CancellationToken token)
            {
                if (context.CancellationToken != token || !token.CanBeCanceled) throw new Exception("wrong scope");
                writer.Write(context.OutputFormat + "/" + value.Id);
                return default;
            }
        }

        public static class Entry
        {
            public static async Task<int> Run(bool once, string[] args)
            {
                if (once) return await CliApplication.RunOnceAsync(args);
                await using var app = CliApplication.CreateBuilder().Build();
                return await app.RunAsync(args);
            }
        }
        """;

    private static readonly Lazy<Func<bool, string[], Task<int>>> Run = new(() =>
        new GeneratorFixture([Source]).Emit().GetType("Entry")!.GetMethod("Run")!
            .CreateDelegate<Func<bool, string[], Task<int>>>());

    [Theory]
    [InlineData("count", "23")]
    [InlineData("async", "17")]
    [InlineData("flag", "true")]
    [InlineData("silent", "")]
    [InlineData("empty", "null")]
    [InlineData("code", "19", 7)]
    [InlineData("print", "\"a\\nb\"")]
    [InlineData("row", "report/8", 0, "r")]
    [InlineData("rows", "Id#8;Id#9;", 0, "report")]
    [InlineData("row", "Id: 8", 0, "text")]
    [InlineData("delegate", "Value: delegated", 0, "text")]
    [InlineData("nullable", "| Id |\n| --- |\n| (none) |\n| 8 |\n| (none) |", 0, "markdown")]
    [InlineData("row", "{\"id\":8}", 0, "jsonl")]
    [InlineData("rows", "{\"id\":8}\n{\"id\":9}", 0, "jsonl")]
    public async Task BothEntrypointsUseDeclaredTypeAndIndependentExitCode(string command, string expected,
        int code = 0, string? format = null)
    {
        var saved = Console.Out;
        try
        {
            foreach (var once in new[] { true, false })
            {
                using var output = new StringWriter();
                Console.SetOut(output);
                string[] args = format == null ? ["test", command] : ["test", command, "--output", format];
                Assert.Equal(code, await Run.Value(once, args));
                Assert.Equal(expected, output.ToString().ReplaceLineEndings("\n").TrimEnd('\n'));
            }
        }
        finally { Console.SetOut(saved); }
    }

    [Fact]
    public void SpecializationAloneCannotHandleUnrelatedResults()
    {
        var fixture = new GeneratorFixture([Source.Replace("[OutputFormat(\"report\", \"r\")]", "")
            .Replace("public sealed class General", "public abstract class General")]);
        Assert.Contains(fixture.Diagnostics, d => d.Id == "SCOUT300" && d.GetMessage().Contains("int"));
    }

    [Fact]
    public void OpenManualTypeReportsGeneratorError()
    {
        var fixture = new GeneratorFixture(["""
            using SuperCli;
            class Helpers
            {
                public void Print<T>(IOutput output, T value) => _ = output.WriteAsync(value);
            }
            """]);
        Assert.Contains(fixture.Diagnostics, d => d.Id == "SCOUT200" && d.GetMessage().Contains("T"));
    }
}
