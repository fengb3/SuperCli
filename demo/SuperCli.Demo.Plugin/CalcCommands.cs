using SuperCli.Attributes;

namespace SuperCli.Demo.Plugin;

/// <summary>Additional calculator commands.</summary>
[Command("calc")]
internal partial class CalcCommands
{
    /// <summary>Print the square of an integer.</summary>
    /// <param name="value">The integer to square.</param>
    /// <example>calc square --value 12</example>
    [Command("square")]
    public void Square(int value) => Console.WriteLine((long)value * value);
}
