namespace SuperCli.IntegrationTests;

public class OutputTests
{
    [Fact]
    public async Task Server_List_Default_IsJson()
    {
        var result = await CliRunner.RunAsync("server", "list");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("\"name\": \"web-01\"", result.Stdout);
        Assert.Contains("\"primaryPort\"", result.Stdout);
        Assert.Contains("\"ports\"", result.Stdout);
    }

    [Fact]
    public async Task Server_List_OutputMarkdown_PreservesNestedData()
    {
        // ServerInfo has nested [Output] (PrimaryPort) + collection (Ports), so the list renders
        // per-item blocks (not a flat table) — nested data must NOT be dropped.
        var result = await CliRunner.RunAsync("server", "list", "--output", "markdown");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("## ServerInfo", result.Stdout);
        Assert.Contains("web-01", result.Stdout);
        Assert.Contains("## PortInfo", result.Stdout);           // nested [Output] rendered
        Assert.Contains("| Number | Protocol |", result.Stdout); // Ports collection as a table
        Assert.Contains("443", result.Stdout);
    }

    [Fact]
    public async Task Server_Services_Json_Edges()
    {
        // Exercises: nullable scalar, scalar-element collection, scalar array, [Output] array, enum collection.
        var result = await CliRunner.RunAsync("server", "services");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("\"retries\": 3", result.Stdout);          // nullable value -> number, not string
        Assert.Contains("\"retries\": null", result.Stdout);       // nullable null -> JSON null
        Assert.Contains("\"codes\"", result.Stdout);               // int[] rendered (was .Count compile error)
        Assert.Contains("404,", result.Stdout);                    // array element is a bare number…
        Assert.DoesNotContain("\"404\"", result.Stdout);           // …not a quoted JSON string
        Assert.Contains("\"labels\"", result.Stdout);              // enum collection (was SCOUT001)
        Assert.Contains("\"Active\"", result.Stdout);
        Assert.Contains("\"ports\"", result.Stdout);               // [Output] array via .Length
    }

    [Fact]
    public async Task Server_Port_Default_IsJson()
    {
        var result = await CliRunner.RunAsync("server", "port");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("\"number\": 8080", result.Stdout);
        Assert.Contains("\"protocol\": \"http\"", result.Stdout);
    }

    [Fact]
    public async Task Server_Port_OutputMarkdown_IsDefinitionBlock()
    {
        var result = await CliRunner.RunAsync("server", "port", "--output", "markdown");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("## PortInfo", result.Stdout);
        Assert.Contains("- **Number**: 8080", result.Stdout);
    }

    [Fact]
    public async Task Output_UnknownFormat_ErrorsWithExitOne()
    {
        var result = await CliRunner.RunAsync("--output", "yaml", "server", "list");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Unknown output format", result.Stderr);
        Assert.Contains("yaml", result.Stderr);
    }

    [Fact]
    public async Task Output_MissingValue_Errors()
    {
        // --output as the last token has no value to consume
        var result = await CliRunner.RunAsync("calc", "add", "--x", "1", "--y", "2", "--output");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("requires a value", result.Stderr);
    }

    [Fact]
    public async Task Help_ShowsOutputOption()
    {
        var result = await CliRunner.RunAsync("--help");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("--output", result.Stdout);
        Assert.Contains("json or markdown", result.Stdout);
    }

    [Fact]
    public async Task Output_Option_Stripped_BeforeDispatch()
    {
        // --output json should not leak into command argument parsing
        var result = await CliRunner.RunAsync("--output", "json", "calc", "add", "--x", "2", "--y", "3");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("2 + 3 = 5", result.Stdout);
    }
}
