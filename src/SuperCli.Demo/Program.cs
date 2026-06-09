using SuperCli;

var builder = CliApplication.CreateBuilder();
var app = builder.Build();
return app.Run(args);

public class LoggingFilter : ICommandFilter
{
    public async Task HandleAsync(CommandExecuteContext context, Func<CommandExecuteContext, CancellationToken, Task> next, CancellationToken ct = default)
    {
        Console.WriteLine($"Executing command: {context.CommandName} with arguments: {string.Join(", ", context.Arguments)}");
        await next(context, ct);
        Console.WriteLine($"Finished executing command: {context.CommandName}");
    }
}

public class ValidationFilter : ICommandFilter
{
    public async Task HandleAsync(CommandExecuteContext context, Func<CommandExecuteContext, CancellationToken, Task> next, CancellationToken ct = default)
    {
        if (context.Arguments.Length == 0)
        {
            Console.WriteLine("No arguments provided. Command execution aborted.");
            return;
        }
        await next(context, ct);
    }
}

public class HappyFilter : ICommandFilter
{
    public async Task HandleAsync(CommandExecuteContext context, Func<CommandExecuteContext, CancellationToken, Task> next, CancellationToken ct = default)
    {
        Console.WriteLine("I'm happy to execute this command!");
        await next(context, ct);
    }
}


[Command("your")]
[CommandFilter<LoggingFilter>]
internal partial class YourCommand
{

    /// <summary>
    /// do something
    /// </summary>
    [Command("do-your")]
    [CommandFilter<ValidationFilter>, CommandFilter<HappyFilter>]
    public void Do(string gg)
    {
        Console.WriteLine($"hello there gg");
    }

    /// <summary>
    /// foo something
    /// </summary>
    [Command("foo-your")]
    public void Foo(int num)
    {
        Console.WriteLine("gg");
    }
    
    /// <summary>
    /// foo something
    /// </summary>
    [Command("go-your")]
    public void Go(string go = "go")
    {
        Console.WriteLine($"go - {go}");
    }
}

[Command("calc")]
internal partial class CalcCommand
{
    [Command("add")]
    public void Add(int x, int y)
    {
        Console.WriteLine($"{x} + {y} = {x + y}");
    }

    [Command("sub")]
    public void Subtract(int x, int y)
    {
        Console.WriteLine($"{x} - {y} = {x - y}");
    }

    [Command("mul")]
    public void Multiply(int x, int y)
    {
        Console.WriteLine($"{x} * {y} = {x * y}");
    }

    [Command("div")]
    public void Divide(int x, int y)
    {
        Console.WriteLine($"{x} / {y} = {(double)x / y}");
    }
    
    [Command(("advanced"))]
    internal partial class AdvancedCalcCommand
    {
        [Command("pow")]
        public void Power(int x, int y)
        {
            Console.WriteLine($"{x} ^ {y} = {Math.Pow(x, y)}");
        }
    }

    private int Helper(int n) => n * 2;
    
}