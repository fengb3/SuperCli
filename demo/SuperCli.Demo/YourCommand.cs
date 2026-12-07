using SuperCli.Attributes;

namespace SuperCli.Demo;

/// <summary>
/// Provides a set of demo commands grouped under the "your" namespace for testing command filters and basic CLI interactions.
/// </summary>
[Command("your")]
[CommandFilter<LoggingFilter>]
internal partial class YourCommand
{

    /// <summary>
    /// Executes the primary "your" action and prints a greeting to the console.
    /// This method is filtered through validation and happiness pipelines before execution.
    /// </summary>
    /// <param name="gg">A descriptive label for the greeting target. Currently unused in output but reserved for future personalization.</param>
    [Command("do-your")]
    [CommandFilter<ValidationFilter, HappyFilter>]
    public void Do(string gg)
    {
        Console.WriteLine($"hello there gg");
    }

    /// <summary>
    /// Prints "gg" to the console the specified number of times in a loop.
    /// Useful for stress-testing console output or just spamming your terminal.
    /// </summary>
    /// <param name="num">The number of times to repeat the "gg" output. Must be a non-negative integer.</param>
    [Command("foo-your")]
    [CommandFilter<ValidationFilter, HappyFilter, SuperFilter>]
    public void Foo(int num)
    {
        for(int i = 0; i < num; i++)
            Console.WriteLine("gg");
    }

    /// <summary>
    /// Simulates a stepped journey to the specified destination, printing progress over 5 iterations.
    /// Supports cooperative cancellation so the journey can be interrupted mid-stride.
    /// </summary>
    /// <param name="go">The name of the destination to travel towards. Defaults to "go" if not specified.</param>
    /// <param name="ct">A cancellation token that can be used to abort the loop early. Checked on each iteration.</param>
    [Command("go-your")]
    [CommandFilter<HappyFilter, SuperFilter>]
    public void Go(string go = "go", CancellationToken ct = default)
    {
        var count = 0;
        while (count < 5)
        {
            Console.WriteLine($"let's go to {go} - step {count}");
            if (ct.IsCancellationRequested)
            {
                return;
            }
            count++;
        }
    }
}