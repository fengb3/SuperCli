namespace SuperCli.Exceptions;

public class CommandExitException : Exception
{
    public int ExitCode { get; }

    public CommandExitException(int exitCode) : base(string.Empty)
    {
        ExitCode = exitCode;
    }

    public CommandExitException(int exitCode, string message) : base(message)
    {
        ExitCode = exitCode;
    }
}
