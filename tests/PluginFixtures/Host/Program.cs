using System.Globalization;
using SuperCli;
using SuperCli.Exceptions;

if (Environment.GetEnvironmentVariable("FIXTURE_CULTURE") is { } culture)
    CultureInfo.CurrentUICulture = CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);

try
{
    var builder = CliApplication.CreateBuilder();
    builder.LoadPlugin(Path.Combine(AppContext.BaseDirectory, "plugins"));
    if (Environment.GetEnvironmentVariable("FIXTURE_EXTRA_PATH") is { } extraPath)
    {
        try { builder.LoadPlugin(extraPath); }
        catch (PluginConfigurationException e) when (Environment.GetEnvironmentVariable("FIXTURE_RECOVER") == "1")
        {
            Console.Error.WriteLine(e.Message);
        }
    }
    await using var app = builder.Build();
    return await app.RunAsync(args);
}
catch (PluginConfigurationException e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
