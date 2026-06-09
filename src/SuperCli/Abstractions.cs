namespace SuperCli;

public class CommandExecuteContext
{
    public string CommandName { get; set; }

    public string[] Arguments { get; set; }
}

public class ArgumentParseException(string message) : Exception(message);

public interface ICommandFilter
{
    public Task HandleAsync(CommandExecuteContext context, Func<CommandExecuteContext, CancellationToken, Task> next, CancellationToken ct = default);
}

public interface ICommandRunner
{
    void Dispatch(IServiceProvider serviceProvider, string[] args, CancellationToken cancellationToken);
}

[Obsolete("No longer used. The source generator registers the command runner directly.", DiagnosticId = "SC001")]
[AttributeUsage(AttributeTargets.Assembly)]
public class CommandRunnerTypeAttribute(Type runnerType) : Attribute
{
    public Type RunnerType { get; } = runnerType;
}