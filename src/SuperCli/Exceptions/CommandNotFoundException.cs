namespace SuperCli.Exceptions;

public class CommandNotFoundException : Exception
{
    public string? HelpText { get; }

    public CommandNotFoundException(string commandName, string? helpText = null)
        : base($"Unknown command: {commandName}")
    {
        HelpText = helpText;
    }
}
