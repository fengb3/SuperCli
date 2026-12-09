using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Reports;
using SuperCli;
using SuperCli.Exceptions;

if (Environment.GetEnvironmentVariable("FIXTURE_CULTURE") is { } culture)
    CultureInfo.CurrentUICulture = CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);

try
{
    if (System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault)
        throw new InvalidOperationException("JSON reflection is enabled in the CLI host.");
    var builder = CliApplication.CreateBuilder();
    builder.Services.ImportService<IReport>();
    builder.Services.AddScoped<CommandJob>();
    builder.Services.ExportScoped<IJob>(p => p.GetRequiredService<CommandJob>());
    builder.LoadPlugin(Path.Combine(AppContext.BaseDirectory, "plugins"));
    if (Environment.GetEnvironmentVariable("FIXTURE_EXTRA_PATH") is { } extraPath)
    {
        try { builder.LoadPlugin(extraPath); }
        catch (PluginConfigurationException e) when (Environment.GetEnvironmentVariable("FIXTURE_RECOVER") == "1")
        {
            Console.Error.WriteLine(e.Message);
        }
    }
    await using var app = builder.Build(new ServiceProviderOptions { ValidateScopes = true });
    return await app.RunAsync(args);
}
catch (PluginConfigurationException e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

internal sealed class CommandJob(CommandExecuteContext context) : IJob
{
    public string Id => Environment.GetEnvironmentVariable("FIXTURE_JOB_FAILURE") == "1"
        ? throw new InvalidOperationException("Command job unavailable.") : context.OutputFormat;
    public int Count { get; private set; }
    public int Increment() => ++Count;
}
