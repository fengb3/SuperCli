using System.Text.Json;

namespace SuperCli.PluginTests;

[Collection("Plugin console")]
public sealed class OutputPolymorphismTests
{
    private const string Commands = """
        #nullable enable
        using System.Collections.Generic;
        using System.IO;
        using System.Text.Json.Serialization;
        using System.Threading;
        using System.Threading.Tasks;
        using SuperCli;
        using SuperCli.Attributes;
        [assembly: EnabledOutputFormats("json", "jsonl", "text")]

        public static class Entry
        {
            public static async Task<int> Run(string[] args)
            {
                await using var app = CliApplication.CreateBuilder().Build();
                return await app.RunAsync(args);
            }
        }

        [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
        [JsonDerivedType(typeof(Text), "delta")]
        [JsonDerivedType(typeof(Done), 42)]
        [JsonDerivedType(typeof(Pulse))]
        public abstract record Event(int Id);
        public record Text(int Id, string Content) : Event(Id);
        public sealed record Extra(int Id, string Content, string Secret) : Text(Id, Content);
        public sealed record Done(int Id, bool Success) : Event(Id);
        public sealed record Pulse(int Id, int Tick) : Event(Id);

        public interface IIdentity { int Id { get; } }
        [JsonDerivedType(typeof(Person), "person")]
        public interface IUser : IIdentity { string Name { get; } }
        public sealed record Person(int Id, string Name, string Email) : IUser;
        public sealed record Batch(List<Event?> Items, IUser Owner, Event[] Tail);

        [Command("events")]
        public sealed class Commands
        {
            [Command("one")] public Event One() => new Text(1, "hello");
            [Command("leaf")] public Text Leaf() => new Text(2, "world");
            [Command("person")] public IUser User() => new Person(3, "Ann", "ann@example.com");
            [Command("identity")] public IIdentity Identity() => User();
            [Command("unknown")] public Event Unknown() => new Extra(4, "message", "secret");
            [Command("batch")] public Batch Many() =>
                new(new() { One(), new Done(5, true), null }, User(), [new Pulse(6, 10), One()]);
            [Command("stream")] public async IAsyncEnumerable<Event?> Stream()
            {
                yield return One();
                await Task.Yield();
                yield return null;
                yield return new Done(7, true);
            }
        }

        [OutputFormat("text")]
        public sealed class EventFormatter : IOutputFormatter<Event>
        {
            public ValueTask WriteAsync(Event value, TextWriter writer, CancellationToken cancellationToken)
            {
                writer.Write($"event {value.Id}");
                return default;
            }
        }
        [OutputFormat("text")]
        public sealed class TextFormatter : IOutputFormatter<Text>
        {
            public ValueTask WriteAsync(Text value, TextWriter writer, CancellationToken cancellationToken)
            {
                writer.Write($"text {value.Content}");
                return default;
            }
        }
        """;

    private static readonly Lazy<Func<string[], Task<int>>> Run = new(() =>
        new GeneratorFixture([Commands]).Emit().GetType("Entry")!.GetMethod("Run")!
            .CreateDelegate<Func<string[], Task<int>>>());

    private static async Task<(int Code, string Output, string Error)> Capture(string command, string format)
    {
        var (stdout, stderr) = (Console.Out, Console.Error);
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            var result = await Run.Value(["events", command, "--output", format]);
            return (result, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
    }

    [Theory]
    [InlineData("one", """{"kind":"delta","id":1,"content":"hello"}""")]
    [InlineData("leaf", """{"id":2,"content":"world"}""")]
    [InlineData("person", """{"$type":"person","id":3,"name":"Ann","email":"ann@example.com"}""")]
    [InlineData("identity", """{"id":3}""")]
    public async Task OnlyDeclaredPolymorphismExposesDerivedMembers(string command, string expected)
    {
        var (code, output, error) = await Capture(command, "json");
        Assert.Equal((0, ""), (code, error));
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse(expected), JsonElement.Parse(output)), output);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("jsonl")]
    public async Task DispatchesEachNestedValueIndependently(string format)
    {
        var (code, output, error) = await Capture("batch", format);
        Assert.Equal((0, ""), (code, error));
        var expected = JsonElement.Parse("""
            {
              "items": [{"kind":"delta","id":1,"content":"hello"}, {"kind":42,"id":5,"success":true}, null],
              "owner": {"$type":"person","id":3,"name":"Ann","email":"ann@example.com"},
              "tail": [{"id":6,"tick":10}, {"kind":"delta","id":1,"content":"hello"}]
            }
            """);
        Assert.True(JsonElement.DeepEquals(expected, JsonElement.Parse(output)), output);
        if (format == "jsonl") Assert.DoesNotContain('\n', output.TrimEnd());
    }

    [Fact]
    public async Task JsonLinesStreamRetainsTheDeclaredElementTypeAcrossAwaits()
    {
        var (code, output, error) = await Capture("stream", "jsonl");
        Assert.Equal((0, ""), (code, error));
        var lines = output.TrimEnd().Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.Equal("delta", JsonElement.Parse(lines[0]).GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, JsonElement.Parse(lines[1]).ValueKind);
        Assert.Equal(42, JsonElement.Parse(lines[2]).GetProperty("kind").GetInt32());
    }

    [Fact]
    public async Task RegisteredParentDoesNotMatchUnknownGrandchild()
    {
        var (code, output, error) = await Capture("unknown", "json");
        Assert.NotEqual(0, code);
        Assert.Contains("Extra", error);
        Assert.DoesNotContain("secret", output);
        Assert.DoesNotContain("message", output);
    }

    [Theory]
    [InlineData("one", "event 1")]
    [InlineData("unknown", "event 4")]
    [InlineData("leaf", "text world")]
    public async Task SpecializationBindsToDeclaredTypeBeforePolymorphism(string command, string expected)
    {
        Assert.Equal((0, expected, ""), await Capture(command, "text"));
    }
}
