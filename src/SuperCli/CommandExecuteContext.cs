namespace SuperCli;

public class CommandExecuteContext
{
    public string CommandName { get; set; }

    public string[] Arguments { get; set; }
    
    public int CommandDepth { get; set; }
    
    public CancellationToken CancellationToken { get; set; }

    public object? ParsedArgs { get; set; }
    
    public Dictionary<string, object > Items { get; } = new();

    public int ExitCode { get; set; }
}