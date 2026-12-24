using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SuperCli.Plugins;

namespace SuperCli.PluginTests;

public sealed class PluginLoggingTests
{
    private const string Host = """
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.Logging;
        using SuperCli;
        using SuperCli.PluginTests;
        public static class HostSetup
        {
            public static void Configure(IServiceCollection services)
            {
                services.ImportService<IFirst>();
                services.AddSingleton<PluginLoggingTests.Capture>();
                services.AddSingleton<ILoggerFactory>(sp => sp.GetRequiredService<PluginLoggingTests.Capture>());
                services.ExportPluginLogging();
            }
        }
        """;

    private static string Plugin(string body, string registrations = "services.ImportHostLogging();", string members = "") => $$"""
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.Logging;
        using SuperCli.PluginTests;
        namespace SuperCli;
        internal static partial class PluginServices
        {
            static partial void Configure(IServiceCollection services)
            {
                {{registrations}}
                services.ExportTransient<IFirst>(sp => new Writer(sp));
            }
        }
        internal sealed class Writer(IServiceProvider sp) : IFirst
        {
            private sealed class PrivateExporter { public override string ToString() => "plugin text"; }
            {{members}}
            public string Read() { {{body}} }
        }
        """;

    private const string WriteEvents = """
        return WriteAsync().GetAwaiter().GetResult();

        async Task<string> WriteAsync()
        {
            var log = sp.GetRequiredService<ILogger<PrivateExporter>>();
            var id = Guid.NewGuid().ToString();
            using var outer = log.BeginScope("Batch {Id}", id);
            if (!BothWriters.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            await Task.Yield();
            using var inner = log.BeginScope("inner");
            log.LogDebug("filtered");
            try { throw new ApplicationException("export failed"); }
            catch (Exception ex)
            {
                for (int i = 0; i < 2; i++)
                    log.LogWarning(new EventId(42, "report"), ex, "Exported {Report} at {Count}", id, i);
            }
            return id;
        }
        """;

    private static PluginApplicationSession Build(string host, string plugin)
    {
        var h = new GeneratorFixture([host], assemblyName: "LogHost").Emit();
        var p = new PluginServiceBindingTests.Module("LogPlugin", plugin);
        return PluginServiceBindingTests.Build(null, h, p);
    }

    [Fact]
    public async Task PrivateCategoryForwardsStructuredEventsAndConcurrentScopes()
    {
        await using var app = Build(Host, Plugin(WriteEvents, members: "private static readonly Barrier BothWriters = new(2);"));
        var capture = app.Services.GetRequiredService<Capture>();
        var writer = app.Services.GetRequiredService<IFirst>();
        Assert.Empty(capture.Categories);
        var ids = await Task.WhenAll(Task.Run(writer.Read), Task.Run(writer.Read));
        Assert.Equal(["SuperCli.Writer.PrivateExporter"], capture.Categories);
        Assert.Equal(4, capture.Events.Count);
        foreach (var id in ids)
        {
            var records = capture.Events.Where(e => Equals(e.Fields[0].Value, id)).ToArray();
            Assert.Equal(2, records.Length);
            for (var i = 0; i < 2; i++)
            {
                var e = records[i];
                Assert.Equal(new EventId(42), e.EventId);
                Assert.Equal("report", e.EventId.Name);
                Assert.Equal(LogLevel.Warning, e.Level);
                Assert.Equal($"Exported {id} at {i}", e.Message);
                Assert.Equal(["Report", "Count", "{OriginalFormat}"], e.Fields.Select(f => f.Key));
                Assert.Equal(i, Assert.IsType<int>(e.Fields[1].Value));
                Assert.Equal("Exported {Report} at {Count}", e.Fields[2].Value);
                Assert.Equal(2, e.Scopes.Length);
                Assert.Equal("Batch " + id, e.Scopes[0].ToString());
                var outer = Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string,object?>>>(e.Scopes[0]);
                Assert.Contains(outer, field => field.Key == "Id" && Equals(field.Value, id));
                Assert.Equal("inner", e.Scopes[1].ToString());
                Assert.Equal("export failed", e.Exception!.Message);
                Assert.Contains("System.ApplicationException", e.Exception.ToString());
                Assert.Contains("Writer.", e.Exception.StackTrace);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplicationCloseForwardsDisposalLogs(bool singleton)
    {
        var host = Host.Replace("services.ExportPluginLogging();",
            "services.ExportPluginLogging(); services.ExportSingleton<ISecond>(_ => new Callback());") +
            " public sealed class Callback : ISecond { public string Read() => \"host\"; }";
        var lifetime = singleton ? "Singleton" : "Scoped";
        var plugin = $$"""
            using System;
            using System.Threading.Tasks;
            using Microsoft.Extensions.DependencyInjection;
            using Microsoft.Extensions.Logging;
            using SuperCli.PluginTests;
            namespace SuperCli;
            internal static partial class PluginServices
            {
                static partial void Configure(IServiceCollection services)
                {
                    services.ImportHostLogging();
                    services.ImportService<ISecond>();
                    services.Add{{lifetime}}<Writer>();
                    services.Export{{lifetime}}<IFirst>(sp => sp.GetRequiredService<Writer>());
                }
            }
            internal sealed class Writer(ILogger<Writer> log, ISecond callback) : IFirst, {{(singleton ? "IAsyncDisposable" : "IDisposable")}}
            {
                public string Read() { {{(singleton ? "_ = log.IsEnabled(LogLevel.Warning);" : "")}} return callback.Read(); }
                {{(singleton ? "public async ValueTask DisposeAsync() { await Task.Yield(); Release(); }"
                             : "public void Dispose() => Release();")}}
                private void Release()
                {
                    log.LogWarning("released");
                    try { callback.Read(); }
                    catch (ObjectDisposedException) { return; }
                    throw new Exception("Business calls cannot start during application shutdown.");
                }
            }
            """;
        var h = new GeneratorFixture([host], assemblyName: "LogHost").Emit();
        var module = new PluginServiceBindingTests.Module("LogPlugin", plugin, independentRuntime: true);
        var app = PluginServiceBindingTests.Build(null, h, module);
        var capture = app.Services.GetRequiredService<Capture>();
        var scope = app.CreateAsyncScope();
        Assert.Equal("host", scope.ServiceProvider.GetRequiredService<IFirst>().Read());
        Assert.Empty(capture.Events);

        await Task.Run(async () => await app.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("released", Assert.Single(capture.Events).Message);
        Assert.Equal(["SuperCli.Writer"], capture.Categories);
    }

    [Fact]
    public async Task HostLoggerFactoryAppliesItsConfiguredProviderFilter()
    {
        var host = Host.Replace("services.AddSingleton<ILoggerFactory>(sp => sp.GetRequiredService<PluginLoggingTests.Capture>());",
            """
            services.AddLogging(b => b.AddFilter("allowed", LogLevel.Error));
            services.AddSingleton<ILoggerProvider>(sp => sp.GetRequiredService<PluginLoggingTests.Capture>());
            """);
        await using var app = Build(host, Plugin("""
            var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("allowed");
            if (log.IsEnabled(LogLevel.Warning)) throw new Exception("host filter missing");
            log.LogWarning("filtered");
            log.LogError("published");
            return "";
            """));
        app.Services.GetRequiredService<IFirst>().Read();
        var entry = Assert.Single(app.Services.GetRequiredService<Capture>().Events);
        Assert.Equal("published", entry.Message);
        Assert.Equal(LogLevel.Error, entry.Level);
    }

    [Fact]
    public async Task MissingHostExportFailsAtFirstLoggerResolution()
    {
        await using var app = Build(Host.Replace("services.ExportPluginLogging();", ""), Plugin("""
            _ = sp.GetRequiredService<ILogger<PrivateExporter>>();
            return "logger resolved";
            """));
        var writer = app.Services.GetRequiredService<IFirst>();
        var error = Assert.Throws<SuperCli.Exceptions.PluginServiceException>(() => writer.Read());
        Assert.Contains("logging", error.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CommandWithoutLoggingImportDoesNotBindHostLogger()
    {
        var h = new GeneratorFixture([Host], assemblyName: "LogHost").Emit();
        const string source = """
            using SuperCli.Attributes;
            [Command("plain")] public sealed class Plain
            {
                [Command("run")] public void Run(SuperCli.CommandExecuteContext ctx) => ctx.ExitCode = 17;
            }
            """;
        var p = new PluginServiceBindingTests.Module("Plain", source, commands: [new(["plain", "run"], "", "", [])]);
        await using var app = PluginServiceBindingTests.Build(new HostCommandCatalog("", "", [], [], []), h, p);
        await using var scope = app.CreateAsyncScope();
        Assert.Equal(17, await app.Commands!.DispatchAsync(scope.ServiceProvider, new CommandExecuteContext(),
            ["plain", "run"], default, null));
        Assert.Empty(app.Services.GetRequiredService<Capture>().Categories);
    }

    [Fact]
    public async Task CustomFormatterAndTaggedScalarsSurviveTheWire()
    {
        await using var app = Build(Host, Plugin("""
            var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("dynamic");
            object[] values = { null, true, '\ud800', (sbyte)-1, (byte)255, (short)-7, (ushort)42,
                -2, 4u, long.MinValue, ulong.MaxValue, float.PositiveInfinity, double.NaN, "text", new PrivateExporter() };
            var state = values.Select(x => new KeyValuePair<string,object>("same key", x)).ToList();
            state.Insert(1, new("{OriginalFormat}", "custom template"));
            state.Add(new("{OriginalFormat}", "duplicate"));
            log.Log(LogLevel.Warning, default, state, null, (s, ex) => "local formatter");
            return "";
            """));
        app.Services.GetRequiredService<IFirst>().Read();
        var entry = Assert.Single(app.Services.GetRequiredService<Capture>().Events);
        Assert.Equal("local formatter", entry.Message);
        Assert.Equal("{OriginalFormat}", entry.Fields[1].Key);
        Assert.Equal("custom template", entry.Fields[1].Value);
        Assert.Single(entry.Fields, f => f.Key == "{OriginalFormat}");
        Assert.Equal(new object?[] { null, true, '\ud800', (sbyte)-1, (byte)255, (short)-7, (ushort)42, -2, 4u,
            long.MinValue, ulong.MaxValue, float.PositiveInfinity, double.NaN, "text", "plugin text" },
            entry.Fields.Where(f => f.Key == "same key").Select(f => f.Value).ToArray());
    }

    [Fact]
    public async Task RepeatedImportAndDistinctOrdinalCategoriesShareOneConnectionCache()
    {
        await using var app = Build(Host, Plugin("""
            foreach (var factory in sp.GetServices<ILoggerFactory>())
                foreach (var category in new[] { "Report", "report", "Report" })
                    if (!factory.CreateLogger(category).IsEnabled(LogLevel.Warning)) throw new Exception("filtered");
            return "";
            """, "services.ImportHostLogging(); services.ImportHostLogging();"));
        app.Services.GetRequiredService<IFirst>().Read();
        Assert.Equal(["Report", "report"], app.Services.GetRequiredService<Capture>().Categories);
    }

    [Fact]
    public async Task ClosingOneConnectionRetiresItsLoggersAndLeavesAnotherUsable()
    {
        var source = Plugin("""
            Last = sp.GetRequiredService<ILoggerFactory>();
            return Last.CreateLogger("shared").IsEnabled(LogLevel.Warning).ToString();
            """, members: "public static ILoggerFactory Last;");
        var plugin = new PluginServiceBindingTests.Module("LogPlugin", source);
        var host = new GeneratorFixture([Host], assemblyName: "LogHost").Emit();
        await using var first = PluginServiceBindingTests.Build(null, host, plugin);
        await using var second = PluginServiceBindingTests.Build(null, host, plugin);
        var writer = first.Services.GetRequiredService<IFirst>();
        Assert.Equal("True", writer.Read());
        var field = plugin.Assembly.GetType("SuperCli.Writer")!.GetField("Last")!;
        var firstFactory = Assert.IsAssignableFrom<ILoggerFactory>(field.GetValue(null));
        var stale = firstFactory.CreateLogger("shared");
        var other = second.Services.GetRequiredService<IFirst>();
        Assert.Equal("True", other.Read());
        Assert.Equal(["shared"], first.Services.GetRequiredService<Capture>().Categories);
        await first.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => firstFactory.CreateLogger("shared"));
        Assert.Throws<ObjectDisposedException>(() => stale.IsEnabled(LogLevel.Warning));
        Assert.Equal("True", other.Read());
        Assert.Equal(["shared"], second.Services.GetRequiredService<Capture>().Categories);
    }

    public sealed record Entry(LogLevel Level, EventId EventId, string Message, KeyValuePair<string, object?>[] Fields,
        Exception? Exception, object[] Scopes);

    public sealed class Capture : ILoggerFactory, ILoggerProvider
    {
        public ConcurrentQueue<string> Categories { get; } = new();
        public ConcurrentQueue<Entry> Events { get; } = new();
        private readonly LoggerExternalScopeProvider scopes = new();
        public ILogger CreateLogger(string categoryName)
        {
            Categories.Enqueue(categoryName);
            return new Sink(this);
        }
        public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();
        public void Dispose() { }
        private sealed class Sink(Capture capture) : ILogger
        {
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => capture.scopes.Push(state);
            public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState,Exception?,string> format)
            {
                var scopes = new List<object>();
                capture.scopes.ForEachScope((s, a) => a.Add(s!), scopes);
                var fields = Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(state);
                capture.Events.Enqueue(new(level, id, format(state, ex), fields.ToArray(), ex, scopes.ToArray()));
            }
        }
    }
}
