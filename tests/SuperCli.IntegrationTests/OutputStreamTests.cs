using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace SuperCli.IntegrationTests;

public class OutputStreamTests
{
    [Fact]
    public async Task DefaultTextFlushesDeltasAndOmitsCompletion()
    {
        var result = await RunAsync(["mib", "run", "你好", "--pause"], async (reader, token) =>
        {
            var buffer = new char[2];
            Assert.Equal(2, await reader.ReadBlockAsync(buffer.AsMemory(), token));
            Assert.Equal("你好", new string(buffer));
        });

        Assert.Equal(new CliResult("", "", 0), result);
    }

    [Fact]
    public async Task SpecializedJsonWritesOnlyTheFinalResult()
    {
        var json = JsonElement.Parse(await SuccessAsync("mib", "run", "你好", "--output", "json"));
        Assert.Equal("你好", json.GetProperty("result").GetString());
        Assert.Equal(2, json.GetProperty("tokens").GetInt32());
        Assert.False(json.TryGetProperty("type", out _));
    }

    [Fact]
    public async Task JsonLinesFlushesTheFirstPolymorphicEventBeforeRequestingTheNext()
    {
        var result = await RunAsync(["mib", "run", "你好", "--pause", "--output", "jsonl"],
            async (reader, token) =>
            {
                var line = await reader.ReadLineAsync(token);
                Assert.NotNull(line);
                var delta = JsonElement.Parse(line);
                Assert.Equal("text_delta", delta.GetProperty("type").GetString());
                Assert.Equal("你好", delta.GetProperty("text").GetString());
            });

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Stderr);
        var completed = Assert.Single(ParseLines(result.Stdout));
        Assert.Equal("completed", completed.GetProperty("type").GetString());
        Assert.Equal("你好", completed.GetProperty("result").GetString());
        Assert.Equal(2, completed.GetProperty("tokens").GetInt32());
    }

    [Theory]
    [InlineData("json")]
    [InlineData("jsonl")]
    public async Task GenericStreamsPreserveOrderAndMultilineJson(string format)
    {
        var output = await SuccessAsync("mib", "records", "--output", format);
        var records = format == "json" ? JsonElement.Parse(output).EnumerateArray().ToArray() : ParseLines(output);
        Assert.Collection(records, CheckFirstRecord, second =>
        {
            Assert.Equal(2, second.GetProperty("id").GetInt32());
            Assert.Equal("done", second.GetProperty("text").GetString());
            Assert.Equal(JsonValueKind.Null, second.GetProperty("metadata").ValueKind);
        });
    }

    [Fact]
    public async Task EmptyStreamsRespectTheFormatBoundaries()
    {
        Assert.Equal("[]", (await SuccessAsync("mib", "records", "--empty", "--output", "json")).Trim());
        Assert.Empty(await SuccessAsync("mib", "records", "--empty", "--output", "jsonl"));
    }

    [Fact]
    public async Task StreamFailureRetainsCompletedLinesAndReportsTheErrorSeparately()
    {
        var result = await RunAsync(["mib", "records", "--fail", "--output", "jsonl"]);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Record stream interrupted.", result.Stderr);
        Assert.DoesNotContain("Unhandled exception", result.Stderr);
        CheckFirstRecord(Assert.Single(ParseLines(result.Stdout)));
    }

    private static void CheckFirstRecord(JsonElement first)
    {
        Assert.Equal(1, first.GetProperty("id").GetInt32());
        Assert.Equal("hello\nworld", first.GetProperty("text").GetString());
        var labels = first.GetProperty("metadata").GetProperty("labels");
        Assert.Equal(["a", "b"], labels.EnumerateArray().Select(label => label.GetString()));
    }

    private static JsonElement[] ParseLines(string output)
    {
        var lines = output.ReplaceLineEndings("\n").Split('\n');
        Assert.Empty(lines[^1]);
        return lines[..^1].Select(line => JsonElement.Parse(line)).ToArray();
    }

    private static async Task<string> SuccessAsync(params string[] args)
    {
        var result = await RunAsync(args);
        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Stderr);
        return result.Stdout;
    }

    private static async Task<CliResult> RunAsync(string[] args,
        Func<StreamReader, CancellationToken, Task>? readBeforeResume = null)
    {
        var testDir = new DirectoryInfo(AppContext.BaseDirectory);
        var root = Path.GetFullPath(Path.Combine(testDir.FullName, "..", "..", "..", "..", ".."));
        var executable = OperatingSystem.IsWindows() ? "SuperCli.OutputDemo.exe" : "SuperCli.OutputDemo";
        var path = Path.Combine(root, "demo", "SuperCli.OutputDemo", "bin", testDir.Parent!.Name, testDir.Name, executable);
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);

        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        try
        {
            var error = process.StandardError.ReadToEndAsync(token);
            if (readBeforeResume is not null)
            {
                // The producer cannot complete until we have received and checked its first output.
                await readBeforeResume(process.StandardOutput, token);
                Assert.False(process.HasExited);
                await process.StandardInput.WriteLineAsync("continue");
            }
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            return new CliResult(await output, await error, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
}
