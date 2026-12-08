using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reports;
using SuperCli;

namespace ThirdParty.Reporting;

internal static class ExchangeRegistration
{
    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<Exchange>();
        services.ExportSingleton<IExchange>(p =>
        {
            // Count every export resolver invocation, including duplicate binds for the same DI singleton.
            p.GetRequiredService<IHostGate>().Created();
            return p.GetRequiredService<Exchange>();
        });
    }

    private sealed class PrivateCategory;

    private sealed class Exchange : IExchange
    {
        private readonly IHostGate gate;
        private readonly ILogger<PrivateCategory> logger;

        public Exchange(IHostGate gate, ILogger<PrivateCategory> logger)
        {
            if (System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault)
                throw new InvalidOperationException("Exporter JSON reflection is enabled.");
            this.gate = gate;
            this.logger = logger;
        }
        public int Count { get; set; }
        public string? Echo(string? text) => text;
        public Batch Echo(Batch batch) => batch;
        public async Task<Batch> EchoAsync(Batch batch)
        {
            using var scope = logger.BeginScope("batch {Size}", batch.Items.Length);
            await Task.Yield();
            logger.LogInformation("Filtered");
            try { throw new InvalidOperationException("private failure"); }
            catch (InvalidOperationException error)
            {
                logger.LogWarning(new EventId(17, "Export"), error, "Exported {Size} {First}", batch.Items.Length, batch.Items[0].Text);
            }
            return batch;
        }
        public async Task<string> WaitAsync(string value, CancellationToken token)
        {
            await Task.Yield();
            return await gate.WaitAsync(value, token);
        }
    }
}
