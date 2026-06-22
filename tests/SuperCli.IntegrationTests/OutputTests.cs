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

    [Fact]
    public async Task Record_List_Json_RawJsonPassthrough()
    {
        // RecordInfo.Fields is a System.Text.Json.JsonElement, emitted via GetRawText() so the native
        // JSON type (object/array/number/bool) survives verbatim — NOT re-stringified/double-encoded.
        var result = await CliRunner.RunAsync("record", "list", "--output", "json");
        Assert.Equal(0, result.ExitCode);

        // Object with non-ASCII keys; number (30) and bool (true) are bare, not quoted. These verbatim
        // substrings would NOT match if the value were double-encoded (its inner quotes would be escaped).
        Assert.Contains("""{"姓名":"张三","年龄":30,"复选框":true,"多选":["选项1","选项2"]}""", result.Stdout);
        // Nested object + fractional number stay native.
        Assert.Contains("""{"score":98.5,"tags":["a","b"],"nested":{"k":1}}""", result.Stdout);

        // Fields = default(JsonElement) has ValueKind == Undefined; GetRawText() throws there, so the
        // emit must guard and write null rather than crash.
        Assert.Contains("\"recordId\": \"rec003\"", result.Stdout);
        Assert.Contains("\"fields\": null", result.Stdout);
    }

    [Fact]
    public async Task Record_List_Markdown_RawJsonAndUndefinedFallback()
    {
        var result = await CliRunner.RunAsync("record", "list", "--output", "markdown");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("## RecordInfo", result.Stdout);
        // Raw JSON rendered inline, compact and verbatim.
        Assert.Contains("""- **Fields**: {"score":98.5,"tags":["a","b"],"nested":{"k":1}}""", result.Stdout);
        // Undefined JsonElement falls back to (none) instead of throwing on GetRawText().
        Assert.Contains("- **Fields**: (none)", result.Stdout);
    }

    [Fact]
    public async Task Record_Page_Json_NestedRawJsonReachesNewEmitBranch()
    {
        // RecordPage.Records is a collection of [Output] RecordInfo, each carrying a JsonElement —
        // confirms the nested-output path (WriteRecordPage -> WriteRecordInfo) reaches the raw-json emit.
        var result = await CliRunner.RunAsync("record", "page", "--output", "json");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("\"hasMore\": true", result.Stdout);
        Assert.Contains("\"pageToken\": \"next-token\"", result.Stdout);
        Assert.Contains("""{"k":"v","n":42}""", result.Stdout);
    }
}
