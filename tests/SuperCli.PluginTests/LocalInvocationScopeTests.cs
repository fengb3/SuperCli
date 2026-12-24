using SuperCli.Plugins;

namespace SuperCli.PluginTests;

[Collection("Plugin console")]
public sealed class LocalInvocationScopeTests
{
    private delegate (IAsyncDisposable App, Func<string[], Task<int>> Run, PluginServiceScope Scope)
        Build(string? path, Func<IServiceProvider, IAsyncDisposable> create);

    private static readonly Lazy<Build> Host = new(() => new GeneratorFixture(["""
        using System;
        using System.Threading.Tasks;
        using Microsoft.Extensions.DependencyInjection;
        using SuperCli;
        using SuperCli.Attributes;
        using SuperCli.Plugins;

        [Command("scope")]
        public class Commands(IAsyncDisposable resource, IServiceProvider services)
        {
            [Command("run")] public void Run(CommandExecuteContext ctx) =>
                ctx.ExitCode = ReferenceEquals(resource, services.GetRequiredService<IAsyncDisposable>()) ? 7 : 1;

            [Command("fail")] public void Fail() => throw new InvalidOperationException("command failed");

            public static (IAsyncDisposable, Func<string[], Task<int>>, PluginServiceScope) Build(
                string path, Func<IServiceProvider, IAsyncDisposable> create)
            {
                var builder = CliApplication.CreateBuilder();
                if (path != null) builder.LoadPlugin(path);
                builder.Services.AddScoped<IAsyncDisposable>(create);
                var app = builder.Build(new ServiceProviderOptions { ValidateScopes = true });
                return (app, app.RunAsync, app.CreateAsyncScope());
            }
        }
        """]).Emit().GetType("Commands")!.GetMethod("Build")!.CreateDelegate<Build>());

    private sealed class Resource(Func<ValueTask> release) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => release();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyPluginRunsRegisterTheirInvocationScopeButPublicScopesStayTracked(bool plugins)
    {
        var directory = plugins ? Directory.CreateTempSubdirectory() : null;
        try
        {
            var providers = new List<IServiceProvider>();
            var disposed = 0;
            PluginServiceScope? scope = null;
            var host = Host.Value(directory?.FullName, provider =>
            {
                Assert.Equal(plugins, scope!.Directory.Owns(provider));
                providers.Add(provider);
                return new Resource(() => { disposed++; return ValueTask.CompletedTask; });
            });
            scope = host.Scope;
            await using (host.App)
            {
                Assert.True(scope.Directory.Owns(scope.ServiceProvider));
                Assert.Equal(7, await host.Run(["scope", "run"]));
                Assert.Equal(1, disposed);
                Assert.Equal(7, await host.Run(["scope", "run"]));
                Assert.Equal(2, disposed);
                Assert.NotSame(providers[0], providers[1]);
                Assert.All(providers, p => Assert.False(scope.Directory.Owns(p)));
                Assert.True(scope.Directory.Owns(scope.ServiceProvider));
            }
            Assert.False(scope.Directory.Owns(scope.ServiceProvider));
        }
        finally { directory?.Delete(); }
    }

    [Theory]
    [InlineData("run")]
    [InlineData("fail")]
    public async Task ClosingLocalApplicationWaitsForAsyncScopeCleanupEvenOnFailure(string name)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = Host.Value(null, _ => new Resource(async () =>
        {
            started.SetResult();
            await resume.Task;
        }));
        await using var app = host.App;
        var run = host.Run(["scope", name]);
        Task closing;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            closing = app.DisposeAsync().AsTask();
            Assert.False(run.IsCompleted);
            Assert.False(closing.IsCompleted);
        }
        finally { resume.TrySetResult(); }
        if (name == "run") Assert.Equal(7, await run);
        else Assert.Equal("command failed", (await Assert.ThrowsAsync<InvalidOperationException>(() => run)).Message);
        await closing.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
