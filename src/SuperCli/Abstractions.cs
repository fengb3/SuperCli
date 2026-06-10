namespace SuperCli;

public class CommandExecuteContext
{
    public string CommandName { get; set; }

    public string[] Arguments { get; set; }
    
    public int CommandDepth { get; set; }
    
    public CancellationToken CancellationToken { get; set; }

    public object? ParsedArgs { get; set; }
    
    public Dictionary<string, object > Items { get; } = new();
}

public interface ICommandFilter
{
    public Task HandleAsync(CommandExecuteContext context, Func<CommandExecuteContext, Task> next);
}

public interface ICommandRunner
{
    void Dispatch(IServiceProvider serviceProvider, string[] args, CancellationToken cancellationToken);
}