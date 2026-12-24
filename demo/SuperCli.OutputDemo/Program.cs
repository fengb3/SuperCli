using System.Text;
using SuperCli;
using SuperCli.Attributes;

[assembly: EnabledOutputFormats("text", "json", "jsonl")]
[assembly: DefaultOutputFormat("text")]

// A pipe should see events as the formatter flushes them, even with buffered stdout.
using var output = Console.IsOutputRedirected
    ? new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false))
    : null;
if (output is not null) Console.SetOut(output);

await using var app = CliApplication.CreateBuilder().Build();
return await app.RunAsync(args);
