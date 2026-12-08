using Microsoft.Extensions.DependencyInjection;
using Reports;
using SuperCli.Attributes;

namespace SuperCli;

internal static partial class PluginServices
{
    static partial void Configure(IServiceCollection services)
    {
        services.ImportService<IJob>();
        services.AddScoped<Report>();
        services.ExportScoped<IReport>(p => p.GetRequiredService<Report>());
        services.ExportSingleton<ITarget>(_ => new Target("B.last"), key: "format");
    }
}

internal record Target(string Name) : ITarget;

internal sealed class Report(IJob job) : IReport, IDisposable
{
    private string? id;
    public string Write(string work)
    {
        if (System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault)
            throw new InvalidOperationException("Exporter JSON reflection is enabled.");
        id = job.Id;
        return $"B/{work}/{id}/{job.Increment()}";
    }
    public Task<string> FinishAsync(string work) => Task.FromResult(Write(work));
    public void Dispose() => Console.WriteLine($"disposed-B/{id}");
}

[Command("reports")]
internal partial class ReportCommands(IJob job)
{
    [Command("count")]
    public void Count() => Console.WriteLine($"host job {job.Id} count {job.Increment()}");
}
