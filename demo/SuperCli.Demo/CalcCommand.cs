using SuperCli.Attributes;

namespace SuperCli.Demo;

/// <summary>
/// Provides basic arithmetic calculator commands (add, subtract, multiply, divide) with an advanced nested sub-command for exponentiation.
/// </summary>
[Command("calc")]
internal partial class CalcCommand
{
    private readonly MyGlobalOptions _globalOpts;

    public CalcCommand(MyGlobalOptions globalOpts)
    {
        _globalOpts = globalOpts;
    }

    /// <summary>
    /// Adds two integers together and prints the result to the console.
    /// </summary>
    /// <param name="x">The first operand (left-hand side of the addition).</param>
    /// <param name="y">The second operand (right-hand side of the addition).</param>
    /// <example>calc add --x 1 --y 2</example>
    [Command("add")]
    public void Add(int x, int y)
    {
        if (_globalOpts.Verbose)
            Console.WriteLine($"[verbose] Executing calc add with x={x}, y={y}");
        Console.WriteLine($"{x} + {y} = {x + y}");
    }

    /// <summary>
    /// Subtracts the second integer from the first and prints the result to the console.
    /// </summary>
    /// <param name="x">The minuend — the value to subtract from.</param>
    /// <param name="y">The subtrahend — the value to subtract.</param>
    [Command("sub")]
    public void Subtract(int x, int y)
    {
        if (_globalOpts.Verbose)
            Console.WriteLine($"[verbose] Executing calc sub with x={x}, y={y}");
        Console.WriteLine($"{x} - {y} = {x - y}");
    }

    /// <summary>
    /// Multiplies two integers together and prints the product to the console.
    /// </summary>
    /// <param name="x">The first factor (multiplicand).</param>
    /// <param name="y">The second factor (multiplier).</param>
    [Command("mul")]
    public void Multiply(int x, int y)
    {
        Console.WriteLine($"{x} * {y} = {x * y}");
    }

    /// <summary>
    /// Echoes a message back to the console, optionally repeating it.
    /// Demonstrates positional argument support.
    /// </summary>
    /// <param name="message">The message to echo back.</param>
    /// <param name="count">Number of times to repeat the message.</param>
    /// <example>calc echo hello --count 3</example>
    [Command("echo")]
    public void Echo([Argument] string message, int count = 1)
    {
        for (int i = 0; i < count; i++)
            Console.WriteLine(message);
    }

    /// <summary>
    /// Divides the first integer by the second and prints the quotient as a double-precision result.
    /// Beware: dividing by zero will produce <see cref="double.PositiveInfinity"/> or <see cref="double.NegativeInfinity"/>.
    /// </summary>
    /// <param name="x">The dividend — the number to be divided.</param>
    /// <param name="y">The divisor — the number to divide by. Should not be zero for meaningful results.</param>
    [Command("div")]
    public void Divide(int x, int y)
    {
        Console.WriteLine($"{x} / {y} = {(double)x / y}");
    }

    /// <summary>
    /// Provides advanced mathematical operations nested under the "calc advanced" command path.
    /// </summary>
    [Command(("advanced"))]
    internal partial class AdvancedCalcCommand
    {
        /// <summary>
        /// Raises an integer base to an integer exponent and prints the result to the console.
        /// Uses <see cref="Math.Pow"/> internally, so results are computed as doubles.
        /// </summary>
        /// <param name="x">The base value to be raised to a power.</param>
        /// <param name="y">The exponent indicating how many times the base is multiplied by itself.</param>
        /// <example>calc advanced pow --x 2 --y 10</example>
        [Command("pow")]
        public void Power(int x, int y)
        {
            Console.WriteLine($"{x} ^ {y} = {Math.Pow(x, y)}");
        }
    }

    /// <summary>
    /// A private utility that doubles the given integer.
    /// Used internally for demonstration purposes within the calculator commands.
    /// </summary>
    /// <param name="n">The input value to double.</param>
    /// <returns>The input value multiplied by two.</returns>
    private int Helper(int n) => n * 2;

}