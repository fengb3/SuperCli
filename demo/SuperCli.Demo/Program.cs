using Microsoft.Extensions.DependencyInjection;
using System.Text;
using SuperCli;
using SuperCli.Demo;
using SuperCli.Demo.Contracts;

[assembly: CliDescription("SuperCli Demo — a sample CLI application showcasing all SuperCli features")]

// Preserve Unicode when the CLI output is piped or captured.
var redirectedEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
if (Console.IsOutputRedirected)
{
    Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), redirectedEncoding) { AutoFlush = true });
}
if (Console.IsErrorRedirected)
{
    Console.SetError(new StreamWriter(Console.OpenStandardError(), redirectedEncoding) { AutoFlush = true });
}

var builder = CliApplication.CreateBuilder();
builder.Services.ExportSingleton<IHostInfo>(_ => new HostInfo());
builder.Services.ImportService<IPluginGreeting>();
var pluginDirectory = Path.Combine(AppContext.BaseDirectory, "plugins");
if (Directory.Exists(pluginDirectory))
{
    builder.LoadPlugin(pluginDirectory);
}

await using var app = builder.Build();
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
