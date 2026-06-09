using Microsoft.Extensions.DependencyInjection;
using SuperCli;
using SuperCli.Attributes;

var builder = CliApplication.CreateBuilder();
var app     = builder.Build();
return app.Run(args);

public class LoggingFilter : ICommandFilter
{
    public async Task HandleAsync(CommandExecuteContext context, Func<CommandExecuteContext,  Task> next)
    {
        Console.WriteLine($"Executing command: {context.CommandName} with arguments: {string.Join(", ", context.Arguments)}");
        await next(context);
        Console.WriteLine($"Finished executing command: {context.CommandName}");
    }
}

public class ValidationFilter : ICommandFilter
{
    public async Task HandleAsync(CommandExecuteContext context, Func<CommandExecuteContext,  Task> next)
    {
        if (context.Arguments.Length == 0)
        {
            Console.WriteLine("No arguments provided. Command execution aborted.");
            return;
        }
        await next(context);
    }
}

public class HappyFilter : ICommandFilter
{
    public async Task HandleAsync(CommandExecuteContext context, Func<CommandExecuteContext,  Task> next)
    {
        Console.WriteLine("I'm happy to execute this command!");
        await next(context);
    }
}

public class SuperFilter : ICommandFilter
{
    public async Task HandleAsync(CommandExecuteContext context, Func<CommandExecuteContext,  Task> next)
    {
        Console.WriteLine("This is a super filter that runs for all commands!");
        await next(context);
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
    [CommandFilter<ValidationFilter, HappyFilter>]
    public void Do(string gg)
    {
        Console.WriteLine($"hello there gg");
    }

    /// <summary>
    /// foo something
    /// </summary>
    [Command("foo-your")]
    [CommandFilter<ValidationFilter, HappyFilter, SuperFilter>]
    public void Foo(int num)
    {
        Console.WriteLine("gg");
    }

    /// <summary>
    /// foo something
    /// </summary>
    [Command("go-your")]
    [CommandFilter<HappyFilter, SuperFilter>]
    public void Go(string go = "go", CancellationToken ct = default)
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

#region example

public static class Example
{
    public static async Task CallCommand_YourCommand_Go_0(IServiceProvider sp, CommandExecuteContext context)
    {
        // get filter instance and command instance from service provider
        var filter0  = sp.GetRequiredService<LoggingFilter>();
        var filter1  = sp.GetRequiredService<ValidationFilter>();
        var filter2  = sp.GetRequiredService<HappyFilter>();
        var instance = sp.GetRequiredService<YourCommand>();

        // var next  = instance.ParseCommandArgsAndCall_Go;
        // var prev2 = next;
        // next = (ctx) => filter2.HandleAsync(ctx, prev2);
        // var prev1 = next;
        // next = (ctx ) => filter1.HandleAsync(ctx, prev1);
        // var prev0 = next;
        // next = (ctx) => filter0.HandleAsync(ctx, prev0);
        // await next(context);

    }
}

#endregion