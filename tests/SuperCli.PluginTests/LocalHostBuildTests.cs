using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using SuperCli.Plugins;
using SuperCli.Plugins.Interop;

namespace SuperCli.PluginTests;

public sealed class LocalHostBuildTests
{
    private static PluginApplicationSession Build(CliApplicationBuilder builder) =>
        builder.BuildPluginSession(
            static () => throw new InvalidOperationException("Local builds do not need a plugin command tree."),
            new PluginServiceCatalog("Host", [], []),
            static _ => throw new InvalidOperationException("Local registrations must pass through unchanged."),
            new ServiceProviderOptions { ValidateScopes = true });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalBuildAndShutdownLeaveUnusedPluginStateUnallocated(bool publicScope)
    {
        var app = Build(new CliApplicationBuilder());
        // Inspect the backing state without triggering its lazy accessor or relying on a GC threshold.
        object? State<T>() => typeof(PluginApplicationSession)
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(f => f.FieldType == typeof(T)).GetValue(app);

        ScopeDirectory? directory = null;
        await using (app)
        {
            Assert.Null(State<ScopeDirectory>());
            if (publicScope)
            {
                await using var scope = app.CreateAsyncScope();
                directory = scope.Directory;
                Assert.Same(directory, State<ScopeDirectory>());
            }
        }
        Assert.Same(directory, State<ScopeDirectory>());
        Assert.Null(State<ConcurrentDictionary<string, Lazy<PluginApplicationSession.Connection>>>());
        Assert.Null(State<BindingWaitGraph>());
    }

    public interface IUnlistedService { }

    [Fact]
    public void EmptyCompiledCatalogStillRejectsUnlistedRegistrations()
    {
        var builder = new CliApplicationBuilder();
        builder.Services.ImportService<IUnlistedService>();
        Assert.Throws<Exceptions.PluginConfigurationException>(() => Build(builder));
    }

    [Fact]
    public async Task EachBuildCapturesItsOwnRegistrationsAndHonorsScopeValidation()
    {
        var builder = new CliApplicationBuilder();
        builder.Services.AddSingleton("first");
        builder.Services.AddScoped<CommandExecuteContext>();
        await using var first = Build(builder);
        builder.Services.AddSingleton("second");
        await using var second = Build(builder);
        builder.Services.Clear();

        Assert.Equal("first", first.Services.GetRequiredService<string>());
        Assert.Equal("second", second.Services.GetRequiredService<string>());
        Assert.Throws<InvalidOperationException>(() => first.Services.GetRequiredService<CommandExecuteContext>());
        await using var scope = first.CreateAsyncScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<CommandExecuteContext>());
    }

    [Fact]
    public async Task ConcurrentFirstScopesFromAdmittedRunsShareOneDirectoryAndCloseWithTheHost()
    {
        var app = Build(new CliApplicationBuilder());
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<PluginServiceScope> OpenAsync()
        {
            using var run = app.EnterRun();
            await start.Task;
            return run.CreateAsyncScope();
        }

        var opening = Task.WhenAll(Enumerable.Range(0, 8).Select(_ => OpenAsync()));
        var closing = app.DisposeAsync().AsTask();
        start.SetResult();
        var scopes = await opening.WaitAsync(TimeSpan.FromSeconds(10));
        await closing.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.All(scopes, scope =>
        {
            Assert.Same(scopes[0].Directory, scope.Directory);
            Assert.Throws<ObjectDisposedException>(() => scope.ServiceProvider.GetService(typeof(IServiceProvider)));
        });
        Assert.Throws<ObjectDisposedException>(() => app.CreateAsyncScope());
    }

    private sealed class Resource(Func<ValueTask> release) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => release();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingWithoutScopesSharesRootCleanupAndItsOutcome(bool fail)
    {
        var builder = new CliApplicationBuilder();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var error = new InvalidOperationException("root cleanup failed");
        var calls = 0;
        builder.Services.AddSingleton(_ => new Resource(async () =>
        {
            Interlocked.Increment(ref calls);
            await release.Task;
            if (fail) throw error;
        }));
        var app = Build(builder);
        _ = app.Services.GetRequiredService<Resource>();
        var closing = app.DisposeAsync().AsTask();
        try
        {
            Assert.False(closing.IsCompleted);
            Assert.Same(closing, app.DisposeAsync().AsTask());
        }
        finally { release.TrySetResult(); }

        if (fail) Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => closing));
        else await closing.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Same(closing, app.DisposeAsync().AsTask());
        Assert.Equal(1, calls);
    }
}
