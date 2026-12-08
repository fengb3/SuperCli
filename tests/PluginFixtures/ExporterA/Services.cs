using Microsoft.Extensions.DependencyInjection;
using ThirdParty.Reporting;
using Reports;

namespace SuperCli;

internal static partial class PluginServices
{
    static partial void Configure(IServiceCollection services)
    {
        services.ImportHostLogging();
        services.ImportService<IJob>();
        services.ImportService<IHostGate>();
        services.AddScoped<Report>();
        services.ExportScoped<IReport>(p => p.GetRequiredService<Report>());
        services.ExportSingleton<ITarget>(_ => new Target("A.second"), key: "format", name: "second");
        services.ExportSingleton<ITarget>(_ => new Target("A.first"), key: "format", name: "first");
        services.ExportSingleton<ITarget>(_ => new Target("A.upper"), key: "Format");
        ExchangeRegistration.Register(services);
    }
}

internal record Target(string Name) : ITarget;

internal sealed class Report(IJob job, IHostGate gate) : IReport, IDisposable
{
    private string? id;
    public string Write(string work)
    {
        id = job.Id;
        return $"A/{work}/{id}/{job.Increment()}";
    }
    public async Task<string> FinishAsync(string work)
    {
        await gate.WaitAsync(work, default);
        return Write(work);
    }
    public void Dispose() => Console.WriteLine($"disposed-A/{id}");
}
