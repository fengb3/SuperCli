using SuperCli.Attributes;

namespace SuperCli.Demo;

/// <summary>
/// Utility commands demonstrating async support, exit codes, and positional arguments.
/// </summary>
[Command("tool")]
internal partial class ToolCommand
{
    /// <summary>
    /// Simulates a delay then prints a greeting. Demonstrates async Task support.
    /// </summary>
    /// <param name="name">The name to greet.</param>
    /// <param name="delay">Delay in milliseconds before greeting.</param>
    /// <param name="greeting">Optional greeting to use in place of "Hello".</param>
    /// <example>tool greet Alice --delay 500</example>
    [Command("greet")]
    public async Task Greet([Argument] string name, int delay = 200, string? greeting = null)
    {
        Console.WriteLine($"Waiting {delay}ms...");
        await Task.Delay(delay);
        Console.WriteLine($"{greeting ?? "Hello"}, {name}!");
    }

    /// <summary>
    /// Checks if two numbers are equal and returns an exit code.
    /// Exit code 0 if equal, 1 if not equal. Demonstrates async Task&lt;int&gt; exit code support.
    /// </summary>
    /// <param name="x">The first number to compare.</param>
    /// <param name="y">The second number to compare.</param>
    /// <example>tool equal --x 5 --y 5</example>
    [Command("equal")]
    public async Task<int> Equal(int x, int y)
    {
        await Task.Delay(50); // simulate async work
        if (x == y)
        {
            Console.WriteLine($"{x} == {y} (equal)");
            return 0;
        }
        else
        {
            Console.Error.WriteLine($"{x} != {y} (not equal)");
            return 1;
        }
    }

    /// <summary>
    /// Prints the current UTC time. Demonstrates sync int exit code (always returns 0).
    /// </summary>
    /// <example>tool time</example>
    [Command("time")]
    public int Time()
    {
        Console.WriteLine($"Current UTC time: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}");
        return 0;
    }

    /// <summary>
    /// Reverses the given text. Demonstrates positional argument with string type.
    /// </summary>
    /// <param name="text">The text to reverse.</param>
    /// <example>tool reverse "hello world"</example>
    [Command("reverse")]
    public void Reverse([Argument] string text)
    {
        var reversed = new string(text.Reverse().ToArray());
        Console.WriteLine(reversed);
    }

    /// <summary>
    /// Counts characters, words, and lines in the given text. Demonstrates multiple positional arguments.
    /// </summary>
    /// <param name="text">The text to analyze.</param>
    /// <param name="format">Output format: "short" or "full".</param>
    /// <example>tool count "hello world"</example>
    [Command("count")]
    public void Count([Argument] string text, [Argument] string format = "short")
    {
        var chars = text.Length;
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        var lines = text.Split('\n').Length;

        if (format == "full")
        {
            Console.WriteLine($"Characters: {chars}");
            Console.WriteLine($"Words:      {words}");
            Console.WriteLine($"Lines:      {lines}");
        }
        else
        {
            Console.WriteLine($"{chars} chars, {words} words, {lines} lines");
        }
    }
}
