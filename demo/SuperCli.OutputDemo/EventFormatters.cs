using System.Text.Json;
using System.Text.Json.Serialization;
using SuperCli.Attributes;

namespace SuperCli.OutputDemo;

[OutputFormat("text")]
internal sealed class EventTextFormatter : IOutputFormatter<IAsyncEnumerable<AgentEvent>>
{
    public async ValueTask WriteAsync(IAsyncEnumerable<AgentEvent> value, TextWriter writer,
        CancellationToken cancellationToken)
    {
        await foreach (var item in value.WithCancellation(cancellationToken))
        {
            if (item is not TextDelta delta) continue;
            await writer.WriteAsync(delta.Text.AsMemory(), cancellationToken);
            await writer.FlushAsync(cancellationToken);
        }
    }
}

[OutputFormat("json")]
internal sealed class EventJsonFormatter : IOutputFormatter<IAsyncEnumerable<AgentEvent>>
{
    public async ValueTask WriteAsync(IAsyncEnumerable<AgentEvent> value, TextWriter writer,
        CancellationToken cancellationToken)
    {
        await foreach (var item in value.WithCancellation(cancellationToken))
        {
            if (item is not Completed completed) continue;
            var json = JsonSerializer.Serialize(completed, EventJsonContext.Default.Completed);
            await writer.WriteLineAsync(json.AsMemory(), cancellationToken);
            await writer.FlushAsync(cancellationToken);
            return;
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Completed))]
internal partial class EventJsonContext : JsonSerializerContext;
