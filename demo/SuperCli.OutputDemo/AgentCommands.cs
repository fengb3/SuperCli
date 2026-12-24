using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using SuperCli.Attributes;

namespace SuperCli.OutputDemo;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(TextDelta), "text_delta")]
[JsonDerivedType(typeof(Completed), "completed")]
public abstract record AgentEvent;

public sealed record TextDelta(string Text) : AgentEvent;
public sealed record Completed(string Result, int Tokens) : AgentEvent;
public sealed record Record(int Id, string Text, JsonElement Metadata);

[Command("mib")]
internal sealed class AgentCommands
{
    /// <summary>Echo text as an agent event stream, counting each character as one token.</summary>
    /// <param name="text">The response to simulate.</param>
    /// <param name="pause">Wait for a line on stdin after the first event.</param>
    /// <example>mib run 你好 --output jsonl</example>
    [Command("run")]
    public async IAsyncEnumerable<AgentEvent> Run(
        [Argument] string text, [EnumeratorCancellation] CancellationToken token, bool pause = false)
    {
        yield return new TextDelta(text);
        if (pause && await Console.In.ReadLineAsync(token) is null)
            throw new InvalidOperationException("Expected a line on stdin.");
        token.ThrowIfCancellationRequested();
        yield return new Completed(text, text.Length);
    }

    /// <summary>Stream records using the built-in formatters.</summary>
    /// <param name="empty">Produce an empty stream.</param>
    /// <param name="fail">Simulate a failure after the first record.</param>
    /// <example>mib records --output json</example>
    [Command("records")]
    public async IAsyncEnumerable<Record> Records(
        [EnumeratorCancellation] CancellationToken token, bool empty = false, bool fail = false)
    {
        if (empty) yield break;
        yield return new Record(1, "hello\nworld", JsonElement.Parse("""
            {
              "labels": [
                "a",
                "b"
              ]
            }
            """));
        await Task.Yield();
        token.ThrowIfCancellationRequested();
        if (fail) throw new InvalidOperationException("Record stream interrupted.");
        yield return new Record(2, "done", default);
    }
}
