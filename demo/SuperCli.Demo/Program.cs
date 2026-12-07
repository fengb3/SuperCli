using Microsoft.Extensions.DependencyInjection;
using SuperCli;

[assembly: CliDescription("SuperCli Demo — a sample CLI application showcasing all SuperCli features")]

var builder = CliApplication.CreateBuilder();
var pluginDirectory = Path.Combine(AppContext.BaseDirectory, "plugins");
if (Directory.Exists(pluginDirectory))
{
    builder.LoadPlugin(pluginDirectory);
}

var app = builder.Build();
return await app.RunAsync(args);

public class LoggingFilter : ICommandFilter
{
    public async Task HandleAsync(
        CommandExecuteContext context,
        Func<CommandExecuteContext, Task> next
    )
    {
        Console.WriteLine(
            $"Executing command: {context.CommandName} with arguments: {string.Join(", ", context.Arguments)}"
        );
        await next(context);
        Console.WriteLine($"Finished executing command: {context.CommandName}");
    }
}

public class ValidationFilter : ICommandFilter
{
    public async Task HandleAsync(
        CommandExecuteContext context,
        Func<CommandExecuteContext, Task> next
    )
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
    public async Task HandleAsync(
        CommandExecuteContext context,
        Func<CommandExecuteContext, Task> next
    )
    {
        Console.WriteLine("I'm happy to execute this command!");
        await next(context);
    }
}

public class SuperFilter : ICommandFilter
{
    public const string SomeName = "SomeName";
    
    public async Task HandleAsync(
        CommandExecuteContext context,
        Func<CommandExecuteContext, Task> next
    )
    {
        Console.WriteLine("This is a super filter that runs for all commands!");
        await next(context);
    }
}
