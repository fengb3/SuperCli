namespace SuperCli.Abstractions;

public class CommandExecuteContext
{
    public string CommandName { get; set; }
    
    public string[] Arguments { get; set; }
}

public class ArgumentParseException(string message) : Exception(message);

[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = true)]
public class CommandAttribute(string Name) : Attribute;


public interface ICommandDispatcher
{
    Task DispatchAsync(string[] args, CancellationToken ct);
}

public interface ICommandFilter
{
    public Task HandleAsync(CommandExecuteContext context, Func<CommandExecuteContext, Task> next, CancellationToken ct = default);
}

public interface ICommandRunner
{
    void Dispatch(IServiceProvider serviceProvider, string[] args, CancellationToken cancellationToken);
}

[AttributeUsage(AttributeTargets.Assembly)]
public class CommandRunnerTypeAttribute(Type runnerType) : Attribute
{
    public Type RunnerType { get; } = runnerType;
}

