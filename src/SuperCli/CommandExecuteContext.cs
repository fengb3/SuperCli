namespace SuperCli;

public class CommandExecuteContext
{
    public string CommandName { get; set; } = string.Empty;

    public string[] Arguments { get; set; } = [];
    
    public int CommandDepth { get; set; }
    
    public CancellationToken CancellationToken { get; set; }

    public object? ParsedArgs { get; set; }

    /// <summary>
    /// The active output format (<c>"json"</c>, <c>"markdown"</c>, ...) set by the framework
    /// while parsing the global <c>--output</c> option. Defaults to <c>"json"</c>.
    /// Read by the generated output dispatch and <see cref="IOutput"/>.
    /// </summary>
    public string OutputFormat { get; set; } = "json";

    public Dictionary<string, object > Items { get; } = new();

    public int ExitCode { get; set; }
}
