using Microsoft.Extensions.DependencyInjection;
using SuperCli.Plugins;
using SuperCli.Plugins.Interop;
using System.Reflection;
using static SuperCli.Plugins.Interop.PluginAbi;

namespace SuperCli.PluginTests;

public interface IFirst { string Read(); }
public interface ISecond { string Read(); }
public record Packet(string[] Values);
public sealed class CountedValue(int number)
{
    public int Number { get { BeforeRead?.Invoke(); Reads++; return number; } init => number = value; }
    internal Action? BeforeRead;
    internal int Reads;
}
public interface IBindingProbe : IFirst, ISecond
{
    int Count { get; set; }
    Packet Echo(Packet data);
    string Echo(string value);
    int Mark(CancellationToken token);
    string Origin();
    int Inspect(CountedValue value);
}
public interface ICallback { string Echo(string input); int Inspect(CountedValue value); }
public interface IHidden { void Hidden(); }
public interface ILifetimeProbe : IDisposable, IAsyncDisposable { int Read(); }

public sealed class PluginServiceBindingTests
{
    private const string PluginSource = """
        using System;
        using System.Threading.Tasks;
        using System.Threading;
        using Microsoft.Extensions.DependencyInjection;
        using SuperCli.PluginTests;
        namespace SuperCli;
        internal static partial class PluginServices
        {
            static partial void Configure(IServiceCollection s)
            {
                s.ImportService<ICallback>();
                s.AddScoped<Probe>();
                s.AddTransient<ProbeForKey>();
                s.AddTransient<FirstProbe>();
                s.ExportScoped<IBindingProbe>(p => { Observe.Trace("bind"); return p.GetRequiredService<Probe>(); });
                s.ExportTransient<IBindingProbe>(p => p.GetRequiredService<ProbeForKey>(), key:"pdf", name:"second");
                s.ExportTransient<IBindingProbe>(p => p.GetRequiredService<FirstProbe>(), key:"pdf", name:"first");
                s.ExportSingleton<IBindingProbe>(p => p.GetRequiredService<Probe>(), key:"PDF");
                s.AddSingleton<RootProbe>();
                s.ExportSingleton<IBindingProbe>(p => p.GetRequiredService<RootProbe>(), key:"root");
                s.ExportSingleton<IHidden>(_ => new HiddenImpl());
            }
        }
        internal class HiddenImpl : IHidden { public void Hidden() {} }
        public static class Observe
        {
            public static Action<string> Trace = _ => {};
            public static Action<CancellationToken> OnMark = _ => {};
            public static Func<CountedValue, int> Detached;
        }
        internal class RootProbe() : Probe(null) { public override string Kind => "root"; }
        internal class ProbeForKey(ICallback callback) : Probe(callback);
        internal class FirstProbe : Probe
        {
            public FirstProbe(ICallback callback) : base(callback) => Count = 10;
        }
        internal class Probe(ICallback callback) : IBindingProbe, IAsyncDisposable
        {
            public virtual string Kind => "scope";
            public async ValueTask DisposeAsync() { await Task.Yield(); Observe.Trace("plugin " + Kind); }
            public int Count { get; set; }
            public string Origin() { Observe.Detached = callback.Inspect; return PluginCatalog.Id; }
            public int Inspect(CountedValue value) { Observe.Trace("inspect"); return value.Number; }
            string IFirst.Read() => "first";
            string ISecond.Read() => "second";
            public Packet Echo(Packet data) => new([callback.Echo(data.Values[0])]);
            public string Echo(string input) { Observe.Trace("before-callback"); return callback.Echo(input); }
            public int Mark(CancellationToken token)
            {
                Observe.Trace("invoke"); Observe.OnMark(token); token.ThrowIfCancellationRequested(); return Count;
            }
        }
        """;
    private const string HostSource = """
        using Microsoft.Extensions.DependencyInjection;
        using System;
        using SuperCli;
        using SuperCli.PluginTests;
        public static class HostSetup
        {
            public static Action<string> Trace = _ => {};
            public static void Configure(IServiceCollection s)
            {
                s.ImportService<IBindingProbe>();
                s.AddScoped<Callback>();
                s.AddSingleton<HostRoot>();
                s.ExportScoped<ICallback>(p => p.GetRequiredService<Callback>());
            }
        }
        public sealed class HostRoot : IDisposable { public void Dispose() => HostSetup.Trace("host root"); }
        public sealed class Callback(HostRoot root) : ICallback, IDisposable
        {
            int count;
            public string Echo(string value) { HostSetup.Trace("echo"); return (++count) + value; }
            public int Inspect(CountedValue value) { HostSetup.Trace("inspect"); return value.Number; }
            public void Dispose() { GC.KeepAlive(root); HostSetup.Trace("host scope"); }
        }
        """;
    internal sealed class Module(string id, string source = PluginSource, string? assemblyName = null, PluginCommand[]? commands = null,
        bool independentRuntime = false)
    {
        private readonly GeneratorFixture fixture = new([source], true, id, assemblyName: assemblyName ?? id);
        private readonly System.Runtime.Loader.AssemblyLoadContext? context = independentRuntime ? CreateContext() : null;
        private Assembly? assembly;
        internal Assembly Assembly => assembly ??= fixture.Emit(context);
        private static System.Runtime.Loader.AssemblyLoadContext CreateContext()
        {
            var context = new System.Runtime.Loader.AssemblyLoadContext("independent plugin runtime", isCollectible:true);
            context.LoadFromAssemblyPath(typeof(CliApplicationBuilder).Assembly.Location);
            return context;
        }
        internal Func<CountedValue, int> Detached => (Func<CountedValue, int>)Assembly.GetType("SuperCli.Observe")!.GetField("Detached")!.GetValue(null)!;
        internal void AlignModuleCounterWithHost(ulong chain)
        {
            var runtime = context!.Assemblies.Single(a => a.GetName().Name == "SuperCli");
            // The pre-fix adapter issued a sink ID and then a chain ID from the independent module counter.
            runtime.GetType("SuperCli.Plugins.Interop.PluginIds")!.GetField("last", BindingFlags.Static | BindingFlags.NonPublic)!
                .SetValue(null, checked((long)(chain >> 1) - 2));
        }
        internal readonly string Id = id;
        internal int Connections;
        internal void Observe(Action<string> observer) => Assembly.GetType("SuperCli.Observe")!.GetField("Trace")!.SetValue(null, observer);
        internal PluginRegistration Registration()
        {
            var catalog = Catalog(context == null ? Assembly : fixture.Emit());
            return new(Id, Id, new(2, 2, Id, "win-x64", Id, Assembly.GetType("SuperCli.PluginCatalog")!
                .GetField("CatalogId", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!.GetRawConstantValue()!.ToString()!,
                [], commands ?? [], catalog.Imports.Select(i => i.Metadata).ToArray(), catalog.Exports.Select(e => e.Metadata).ToArray()));
        }
        internal unsafe Endpoint Connect(PluginRegistration plugin, Endpoint host, HostOffers offers)
        {
            Interlocked.Increment(ref Connections);
            return PluginAbi.Connect((delegate* unmanaged[Cdecl]<ConnectIn*, Endpoint*, Call*, int>)Assembly
                .GetType("SuperCli.PluginExports")!.GetMethod("Connect")!.MethodHandle.GetFunctionPointer(), host, offers, plugin.Manifest.CatalogId);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DetachedReverseCallRetainsAdmissionAcrossSerialization(bool cached, bool closeApp)
    {
        var module = new Module("Detached");
        var app = Build(module);
        var scope = app.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBindingProbe>().Origin();
        var detached = module.Detached;
        if (cached) Assert.Equal(11, detached(new CountedValue(11)));
        using var encoding = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var dto = new CountedValue(17) { BeforeRead = () =>
        {
            encoding.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        }};
        var work = Task.Run(() => detached(dto));
        Assert.True(encoding.Wait(TimeSpan.FromSeconds(10)));
        var close = Task.Run(async () =>
        {
            if (closeApp) await app.DisposeAsync(); else await scope.DisposeAsync();
        });
        try
        {
            Assert.True(SpinWait.SpinUntil(() =>
            {
                try
                {
                    using var admission = closeApp ? (IDisposable)app.EnterRun() : scope.Enter(ulong.MaxValue);
                    return false;
                }
                catch (ObjectDisposedException) { return true; }
            }, TimeSpan.FromSeconds(5)));
            Assert.False(close.IsCompleted);
            release.Set();
            Assert.Equal(17, await work.WaitAsync(TimeSpan.FromSeconds(5)));
            await close.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.Set();
            await Task.Run(async () => await app.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndependentModuleCannotReuseHostChainDuringConcurrentWork(bool closing)
    {
        var module = new Module("Independent", independentRuntime:true);
        await using var app = Build(module);
        await using var heldScope = app.CreateAsyncScope();
        await using var otherScope = app.CreateAsyncScope();
        var held = heldScope.ServiceProvider.GetRequiredService<IBindingProbe>();
        var origin = (closing ? heldScope : otherScope).ServiceProvider.GetRequiredService<IBindingProbe>();
        origin.Origin();
        var detached = module.Detached;
        Assert.Equal(3, detached(new CountedValue(3)));
        ulong heldId = 0, detachedId = 0;
        using var admitted = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var trace = Host.Value.GetType("HostSetup")!.GetField("Trace")!;
        var previous = trace.GetValue(null);
        trace.SetValue(null, (Action<string>)(e =>
        {
            if (e == "echo") { heldId = PluginCallChain.Current!.Id; admitted.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(10))); }
            if (e == "inspect") detachedId = PluginCallChain.Current!.Id;
        }));
        var work = Task.Run(() => held.Echo("held"));
        try
        {
            Assert.True(admitted.Wait(TimeSpan.FromSeconds(10)));
            module.AlignModuleCounterWithHost(heldId);
            if (closing)
            {
                var close = app.DisposeAsync().AsTask();
                var failure = Record.Exception(() => detached(new CountedValue(22)));
                Assert.NotNull(failure);
                Assert.Equal(0UL, detachedId);
                release.Set();
                await close.WaitAsync(TimeSpan.FromSeconds(5));
            }
            else
            {
                Assert.Equal(22, detached(new CountedValue(22)));
                Assert.NotEqual(heldId, detachedId);
            }
        }
        finally { release.Set(); await work; trace.SetValue(null, previous); }
    }

    [Fact]
    public async Task IndependentConcurrentResolversCannotWaitOnEachOther()
    {
        Module Create(string id) => new(id, PluginSource.Replace("Observe.Trace(\"bind\");",
            $"p.GetRequiredService<ICallback>().Echo(\"{id}\");"), independentRuntime: true);
        var host = new GeneratorFixture([HostSource.Replace("HostSetup.Trace(\"echo\")", "HostSetup.Trace(value)")],
            assemblyName: "ConcurrentCycleHost").Emit();
        var app = Build(host, Create("Alpha"), Create("Beta"));
        var scope = app.CreateAsyncScope();
        var probes = scope.ServiceProvider.GetServices<IBindingProbe>().ToArray();
        Assert.Equal(2, probes.Length);
        using var bothResolvers = new Barrier(2);
        host.GetType("HostSetup")!.GetField("Trace")!.SetValue(null, (Action<string>)(id =>
        {
            if (id is not ("Alpha" or "Beta")) return;
            Assert.True(bothResolvers.SignalAndWait(TimeSpan.FromSeconds(10)));
            _ = probes[id == "Alpha" ? 1 : 0].Count;
        }));
        var calls = probes.Select(probe => Task.Factory.StartNew(() =>
            Record.Exception(() => probe.Count), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
        var faults = await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.All(faults, ex => Assert.Contains("Circular binding", Assert.IsType<SuperCli.Exceptions.PluginServiceException>(ex).Reason));
        await app.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ImportedDisposableContractLeavesProviderOwnedByItsContainer(bool bound, bool disposeAsync)
    {
        var module = new Module("Lifetime", PluginSource.Replace("s.AddScoped<Probe>();", """
            s.AddScoped<Probe>();
            s.AddScoped<Lifetime>();
            s.ExportScoped<ILifetimeProbe>(p => p.GetRequiredService<Lifetime>());
            """) + """
            internal sealed class Lifetime : ILifetimeProbe
            {
                public int Read() => 17;
                public void Dispose() => Observe.Trace("dispose");
                public ValueTask DisposeAsync() { Observe.Trace("dispose"); return default; }
            }
            """);
        int disposals = 0;
        module.Observe(e => { if (e == "dispose") disposals++; });
        var host = new GeneratorFixture([HostSource.Replace("s.ImportService<IBindingProbe>();",
            "s.ImportService<ILifetimeProbe>();")], assemblyName: "LifetimeHost").Emit();
        await using var app = Build(host, module);
        var scope = app.CreateAsyncScope();
        var probe = scope.ServiceProvider.GetRequiredService<ILifetimeProbe>();
        if (bound) Assert.Equal(17, probe.Read());
        if (disposeAsync) await probe.DisposeAsync(); else probe.Dispose();
        Assert.Throws<ObjectDisposedException>(() => probe.Read());
        Assert.Equal(0, disposals);
        Assert.Equal(bound ? 1 : 0, module.Connections);
        await scope.DisposeAsync();
        probe.Dispose();
        await probe.DisposeAsync();
        Assert.Equal(bound ? 1 : 0, disposals);
        Assert.Equal(bound ? 1 : 0, module.Connections);
    }

    [Fact]
    public async Task WaitsInIndependentPluginAndHostParticipateInTheSameCycle()
    {
        var module = new Module("MixedWait", PluginSource.Replace("Observe.Trace(\"bind\");",
            "Observe.Trace(\"bind\"); p.GetRequiredService<ICallback>().Echo(\"bind\");"), independentRuntime: true);
        var host = new GeneratorFixture([HostSource.Replace("p => p.GetRequiredService<Callback>()",
            "p => { Trace(\"bind-host\"); return p.GetRequiredService<Callback>(); }")], assemblyName: "MixedWaitHost").Emit();
        var app = Build(host, module);
        var scope = app.CreateAsyncScope();
        var unkeyed = scope.ServiceProvider.GetRequiredService<IBindingProbe>();
        var keyed = scope.ServiceProvider.GetRequiredKeyedService<IBindingProbe>("pdf");
        Assert.Equal(0, keyed.Count);
        using var resolvers = new Barrier(2);
        module.Observe(e => { if (e == "bind") Assert.True(resolvers.SignalAndWait(TimeSpan.FromSeconds(10))); });
        host.GetType("HostSetup")!.GetField("Trace")!.SetValue(null, (Action<string>)(e =>
        {
            if (e != "bind-host") return;
            Assert.True(resolvers.SignalAndWait(TimeSpan.FromSeconds(10)));
            _ = unkeyed.Count;
        }));
        var read = Task.Run(() => Record.Exception(() => unkeyed.Count));
        var echo = Task.Run(() => Record.Exception(() => keyed.Echo("call")));
        var faults = await Task.WhenAll(read, echo).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.All(faults, ex => Assert.Contains("Circular binding", Assert.IsType<SuperCli.Exceptions.PluginServiceException>(ex).Reason));
        await app.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("")]
    [InlineData("((")]
    public async Task ResolverUsingGeneratedMemberMatchesRuntimeRegistration(string parentheses)
    {
        const string resolver = "p => { p.GetRequiredService<ICallback>().Echo(PluginCatalog.Id); return p.GetRequiredService<Probe>(); }";
        var expression = parentheses + resolver + new string(')', parentheses.Length);
        var module = new Module("Discovery", PluginSource.Replace(
            "p => { Observe.Trace(\"bind\"); return p.GetRequiredService<Probe>(); }",
            expression + ", name: \"generated\", key: \"catalog\""));
        var export = Assert.Single(module.Registration().Manifest.Exports, x => x.Name == "generated");
        Assert.Equal("catalog", export.Key);
        await using var app = Build(module);
        await using var scope = app.CreateAsyncScope();
        Assert.Equal("Discovery", scope.ServiceProvider.GetRequiredKeyedService<IBindingProbe>("catalog").Origin());
    }

    [Fact]
    public async Task RecursiveFirstBindAcrossThreadHopReturnsConfigurationFault()
    {
        var source = PluginSource.Replace("Observe.Trace(\"bind\");", """
            System.Threading.Tasks.Task.Run(() => p.GetRequiredService<ICallback>().Echo("bind"))
                .WaitAsync(System.TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            """);
        var module = new Module("Cycle", source, independentRuntime:true);
        await using var app = Build(module);
        await using var scope = app.CreateAsyncScope();
        var probe = scope.ServiceProvider.GetRequiredService<IBindingProbe>();
        var trace = Host.Value.GetType("HostSetup")!.GetField("Trace")!;
        var previous = trace.GetValue(null);
        trace.SetValue(null, (Action<string>)(e => { if (e == "echo") _ = probe.Count; }));
        try
        {
            var failure = Assert.Throws<SuperCli.Exceptions.PluginServiceException>(() => probe.Count);
            Assert.Contains("Circular binding", failure.Reason);
        }
        finally { trace.SetValue(null, previous); }
    }

    [Fact]
    public async Task HostExportResolverCanRunAMixedCommandThatDetectsItsBindingCycle()
    {
        const string command = """

            [global::SuperCli.Attributes.Command("mixed")]
            public sealed class Mixed(ICallback callback)
            {
                [global::SuperCli.Attributes.Command("run")]
                public void Run(global::SuperCli.CommandExecuteContext ctx)
                {
                    try { callback.Echo("inside"); ctx.ExitCode = 31; }
                    catch (global::SuperCli.Exceptions.PluginConfigurationException ex)
                        when (ex.Message.Contains("Circular binding")) { ctx.ExitCode = 29; }
                }
            }
            """;
        const string hostSource = """
            using System;
            using System.Threading.Tasks;
            using Microsoft.Extensions.DependencyInjection;
            using SuperCli;
            using SuperCli.Plugins;
            using SuperCli.PluginTests;
            public static class HostSetup
            {
                public static Action OnBind;
                public static Task<int> Run(PluginApplicationSession session, string[] args) =>
                    new CliApplication(session).RunAsync(args);
                public static void Configure(IServiceCollection services)
                {
                    services.AddScoped<CommandExecuteContext>();
                    services.ImportService<IBindingProbe>();
                    services.AddSingleton<Callback>();
                    services.ExportSingleton<ICallback>(sp => { OnBind(); return sp.GetRequiredService<Callback>(); });
                }
            }
            public sealed class Callback : ICallback
            {
                public string Echo(string value) => value + "/host";
                public int Inspect(CountedValue value) => value.Number;
            }
            """;
        var module = new Module("MixedCycle", PluginSource + command, commands: [new(["mixed", "run"], "", "", [])],
            independentRuntime: true);
        var host = new GeneratorFixture([hostSource], assemblyName: "MixedHost").Emit();
        var setup = host.GetType("HostSetup")!;
        var run = setup.GetMethod("Run")!.CreateDelegate<Func<PluginApplicationSession, string[], Task<int>>>();
        await using var app = Build(host, module);
        await using var scope = app.CreateAsyncScope();
        int? nestedExitCode = null;
        setup.GetField("OnBind")!.SetValue(null, (Action)(() =>
        {
            nestedExitCode = run(app, ["mixed", "run"]).WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
        }));
        var proxy = scope.ServiceProvider.GetRequiredService<IBindingProbe>();
        // The synchronous resolver joins RunAsync. Leave the test runner's synchronization context
        // available to run continuations while the dedicated caller waits for the binding result.
        var outer = await Task.Factory.StartNew(() => proxy.Echo("outer"), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.Equal("outer/host", outer);
        Assert.Equal(29, nestedExitCode);
    }

    private sealed class CommandFrameProbe() : PluginEndpoint("ordinary", new object(), [])
    {
        public override int Execute(Lease lease, ReadOnlySpan<byte> request, Call call) =>
            call.Flags == 0 && lease.Bindings == null ? (int)call.Header.ByteSize : -1;
    }

    [Fact]
    public async Task CommandOnlyPeerReceivesBaseCallInsideAResolver()
    {
        var registration = new PluginRegistration("ordinary.json", "ordinary.dll", new(2, 2, "ordinary", "win-x64",
            "ordinary.dll", new string('a', 64), [], [new(["run"], "", "", [])], [], []));
        await using var session = new PluginApplicationSession(new HostCommandCatalog("", "", [], [], []), [registration],
            new(new PluginServiceCatalog("host", [], []), []), new ServiceCollection(),
            connect: (_, _, _) => new CommandFrameProbe().Publish());
        using var resolver = BindingPath.Push(BindingToken.Create());
        var commands = session.Commands!;
        Assert.Equal(64, commands.ExecutePlugin(commands.Route(["run"]), ["run"], "json", default));
    }

    [Fact]
    public async Task HostManagementCallCanOpenAnotherScopeDuringDetachedPluginWork()
    {
        var module = new Module("Management", independentRuntime:true);
        await using var app = Build(module);
        await using var scope = app.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBindingProbe>().Origin();
        var detached = module.Detached;
        Assert.Equal(8, detached(new CountedValue(8)));
        using var control = new PluginCallSink();
        var management = control.CreateCall();
        module.AlignModuleCounterWithHost(management.Chain);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var trace = Host.Value.GetType("HostSetup")!.GetField("Trace")!;
        var previous = trace.GetValue(null);
        trace.SetValue(null, (Action<string>)(e =>
        {
            if (e == "inspect") { entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(10))); }
        }));
        var work = Task.Run(() => detached(new CountedValue(21)));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            var peer = app.GetConnection(module.Registration()).Channel.Peer;
            OpenAndClose(peer, management);
        }
        finally { release.Set(); trace.SetValue(null, previous); }
        Assert.Equal(21, await work.WaitAsync(TimeSpan.FromSeconds(5)));

        static unsafe void OpenAndClose(Endpoint peer, Call management)
        {
            ulong opened = 0;
            Assert.Equal(Success, peer.Table->OpenScope(peer.Connection, ulong.MaxValue, &management, &opened));
            Assert.Equal(Success, peer.Table->CloseScope(peer.Connection, opened, &management));
        }
    }

    [Fact]
    public async Task HostAdmissionRejectsAnUnissuedClaimOfReentry()
    {
        var module = new Module("Unissued");
        await using var app = Build(module);
        var channel = app.GetConnection(module.Registration()).Channel;
        // Publish the host table for the same live endpoint. The plugin has no active
        // incoming call on this connection, so a nonzero inherited ID is invalid.
        var host = HostCallAdmission.Publish((ServiceEndpoint)channel.Local);
        using var sink = new PluginCallSink();
        Assert.Throws<ObjectDisposedException>(() =>
        {
            using var claim = HostCallAdmission.Acquire(host, 0, 0, ulong.MaxValue, sink);
        });
    }

    [Fact]
    public async Task ParallelSiblingsInOneCommandChainJoinTheSameFirstBind()
    {
        var module = new Module("Siblings");
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int binds = 0;
        module.Observe(e =>
        {
            if (e != "bind") return;
            Interlocked.Increment(ref binds);
            started.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        });
        await using var app = Build(module);
        await using var scope = app.CreateAsyncScope();
        using var command = PluginApplicationSession.EnterLocalCommand(scope.ServiceProvider);
        var service = scope.ServiceProvider.GetRequiredService<IBindingProbe>();
        var first = Task.Run(() => service.Count);
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        using var ready = new ManualResetEventSlim();
        var second = Task.Run(() => { ready.Set(); return service.Count; });
        Assert.True(ready.Wait(TimeSpan.FromSeconds(5)));
        try { Assert.False(((IAsyncResult)second).AsyncWaitHandle.WaitOne(TimeSpan.FromMilliseconds(200))); }
        finally { release.Set(); }
        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([0, 0], results);
        Assert.Equal(1, binds);
    }
    private static PluginServiceCatalog Catalog(Assembly assembly) => assembly.GetType("SuperCli.GeneratedServiceCatalog")!
        .GetMethod("Create", BindingFlags.NonPublic | BindingFlags.Static)!.CreateDelegate<Func<PluginServiceCatalog>>()();
    private static readonly Lazy<Assembly> Host = new(() => new GeneratorFixture([HostSource], assemblyName:"BindHost").Emit());

    private static PluginApplicationSession Build(params Module[] modules) => Build(Host.Value, modules);

    private static PluginApplicationSession Build(Assembly host, params Module[] modules) =>
        Build(new HostCommandCatalog("", "", [], [], []), host, modules);

    internal static PluginApplicationSession Build(HostCommandCatalog? commands, Assembly host, params Module[] modules)
    {
        var services = new ServiceCollection();
        host.GetType("HostSetup")!.GetMethod("Configure")!.CreateDelegate<Action<IServiceCollection>>()(services);
        var catalog = Catalog(host);
        return new(commands, modules.Select(m => m.Registration()).ToArray(), catalog.Reconcile(services), services,
            new ServiceProviderOptions { ValidateScopes = true }, (p, h, o) => modules.Single(m => m.Id == p.Manifest.Id).Connect(p, h, o));
    }

    [Fact]
    public async Task PublicCommandTreeDispatchUsesTheProvidedCommandScope()
    {
        const string command = """

            [global::SuperCli.Attributes.Command("test")]
            public class Worker(ICallback callback)
            {
                [global::SuperCli.Attributes.Command("run")]
                public void Run(global::SuperCli.CommandExecuteContext ctx) => ctx.ExitCode = 30 + int.Parse(callback.Echo(""));
            }
            """;
        var module = new Module("ExternalCommand", PluginSource + command, commands: [new(["test", "run"], "", "", [])]);
        await using var app = Build(module);
        var services = new ServiceCollection();
        Host.Value.GetType("HostSetup")!.GetMethod("Configure")!.CreateDelegate<Action<IServiceCollection>>()(services);
        await using var external = services.BuildServiceProvider();
        await using var commandScope = external.CreateAsyncScope();
        var result = await app.Commands!.DispatchAsync(commandScope.ServiceProvider, new CommandExecuteContext(),
            ["test", "run"], default, null);
        Assert.Equal(31, result);
    }

    [Fact]
    public async Task ChangedNestedDtoRejectsIndependentProviderBeforeInvocation()
    {
        const string host = """
            using Microsoft.Extensions.DependencyInjection;
            using SuperCli;
            public record Envelope(Data Value);
            public record Data(int Number);
            public interface IShape { Envelope Read(); }
            public static class HostSetup
            {
                public static void Configure(IServiceCollection services) => services.ImportService<IShape>();
                public static void Run(System.IServiceProvider sp) => sp.GetRequiredService<IShape>().Read();
            }
            """;
        const string skew = """
            using Microsoft.Extensions.DependencyInjection;
            public record Envelope(Data Value);
            public record Data(long Number);
            public interface IShape { Envelope Read(); }
            public sealed class Provider : IShape
            {
                public static int Invocations;
                public Envelope Read() => new(new(++Invocations));
            }
            namespace SuperCli
            {
                internal static partial class PluginServices
                {
                    static partial void Configure(IServiceCollection s)
                    {
                        s.AddScoped<Provider>();
                        s.ExportScoped<IShape>(p => p.GetRequiredService<Provider>());
                    }
                }
            }
            """;
        var consumer = new GeneratorFixture([host], assemblyName:"Versioned").Emit();
        var module = new Module("Skew", skew, "Versioned");
        await using var app = Build(consumer, module);
        await using var scope = app.CreateAsyncScope();
        var run = consumer.GetType("HostSetup")!.GetMethod("Run")!.CreateDelegate<Action<IServiceProvider>>();
        var error = Assert.Throws<SuperCli.Exceptions.PluginConfigurationException>(() => run(scope.ServiceProvider));
        Assert.Contains("Versioned::IShape", error.Message);
        Assert.Equal(0, module.Assembly.GetType("Provider")!.GetField("Invocations")!.GetValue(null));
    }

    [Fact]
    public async Task ConcurrentFirstBind()
    {
        var module = new Module("Concurrent");
        int bindings = 0, calls = 0;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        module.Observe(e =>
        {
            if (e == "bind") { Interlocked.Increment(ref bindings); entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(10))); }
            if (e == "invoke") Interlocked.Increment(ref calls);
        });
        await using var app = Build(module);
        await using var scope = app.CreateAsyncScope();
        var probe = scope.ServiceProvider.GetRequiredService<IBindingProbe>();
        var first = Task.Run(() => probe.Mark(default));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var second = Task.Run(() => probe.Mark(default));
        release.Set();
        await Task.WhenAll(first, second);
        Assert.Equal(1, bindings);
        Assert.Equal(2, calls);
        Assert.Equal(1, module.Connections);
    }

    [Fact]
    public async Task IndependentScopeRetriesAfterBindFails()
    {
        var module = new Module("Retry");
        int bindings = 0;
        module.Observe(e =>
        {
            if (e == "bind" && ++bindings == 1) throw new InvalidOperationException("first attempt");
        });
        await using var app = Build(module);
        await using (var first = app.CreateAsyncScope())
        {
            var unavailable = first.ServiceProvider.GetRequiredService<IBindingProbe>();
            var error = Assert.Throws<SuperCli.Exceptions.PluginServiceException>(() => unavailable.Count);
            Assert.Equal("first attempt", error.Reason);
        }
        await using var next = app.CreateAsyncScope();
        Assert.Equal(0, next.ServiceProvider.GetRequiredService<IBindingProbe>().Count);
        Assert.Equal(2, bindings);
    }

    [Fact]
    public async Task ReverseCallbackCanFirstBindAProxyOwnedByAnotherLiveScope()
    {
        var module = new Module("CrossScope");
        await using var app = Build(module);
        await using var owner = app.CreateAsyncScope();
        await using var caller = app.CreateAsyncScope();
        var captured = owner.ServiceProvider.GetRequiredService<IBindingProbe>();
        var invoking = caller.ServiceProvider.GetRequiredService<IBindingProbe>();
        var trace = Host.Value.GetType("HostSetup")!.GetField("Trace")!;
        var previous = trace.GetValue(null);
        try
        {
            trace.SetValue(null, (Action<string>)(e => { if (e == "echo") captured.Count = 61; }));
            Assert.Equal("1call", invoking.Echo("call"));
        }
        finally { trace.SetValue(null, previous); }
        Assert.Equal(61, captured.Count);
        Assert.Equal(0, invoking.Count);
    }

    [Fact]
    public async Task ClosingAdmitsInFlightReverseCallsAndRejectsNewCalls()
    {
        var module = new Module("InFlight");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        module.Observe(e =>
        {
            if (e != "before-callback") return;
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        });
        var app = Build(module);
        var scope = app.CreateAsyncScope();
        var probe = scope.ServiceProvider.GetRequiredService<IBindingProbe>();
        var work = Task.Run(() => probe.Echo("result"));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var closeScope = scope.DisposeAsync().AsTask();
        var closeApp = app.DisposeAsync().AsTask();
        Assert.False(closeScope.IsCompleted);
        Assert.False(closeApp.IsCompleted);
        Assert.Throws<ObjectDisposedException>(() => probe.Count);
        release.Set();
        Assert.Equal("1result", await work);
        await Task.WhenAll(closeScope, closeApp);
    }

    [Fact]
    public async Task FirstSynchronousCallObservesCancellationAfterEntry()
    {
        var module = new Module("Cancellation");
        using var entered = new ManualResetEventSlim();
        module.Assembly.GetType("SuperCli.Observe")!.GetField("OnMark")!.SetValue(null, (Action<CancellationToken>)(token =>
        {
            entered.Set();
            if (!token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5))) throw new TimeoutException();
        }));
        await using var app = Build(module);
        await using var scope = app.CreateAsyncScope();
        var probe = scope.ServiceProvider.GetRequiredService<IBindingProbe>();
        using var cancellation = new CancellationTokenSource();
        var work = Task.Run(() => probe.Mark(cancellation.Token));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Fact]
    public async Task TwoAppsSameModule()
    {
        var module = new Module("Shared");
        await using var a = Build(module);
        await using var b = Build(module);
        var scopeA = a.CreateAsyncScope();
        await using var scopeB = b.CreateAsyncScope();
        var first = scopeA.ServiceProvider.GetRequiredKeyedService<IBindingProbe>("root");
        var second = scopeB.ServiceProvider.GetRequiredKeyedService<IBindingProbe>("root");
        first.Count = 16;
        await scopeA.DisposeAsync();
        Assert.Equal(16, first.Count);
        Assert.Equal(0, second.Count);
        await a.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => first.Count);
        second.Count = 8;
        Assert.Equal(8, second.Count);
        Assert.Equal(2, module.Connections);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingTwiceDisposesInOrder(bool fail)
    {
        var events = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var module = new Module("Closing");
        module.Observe(e =>
        {
            if (!e.StartsWith("plugin")) return;
            events.Enqueue(e);
            if (fail && e == "plugin scope") throw new InvalidOperationException("scope failed");
        });
        Host.Value.GetType("HostSetup")!.GetField("Trace")!.SetValue(null,
            (Action<string>)(e => { if (e.StartsWith("host")) events.Enqueue(e); }));
        var app = Build(module);
        var scope = app.CreateAsyncScope();
        var scoped = scope.ServiceProvider.GetRequiredService<IBindingProbe>();
        Assert.Equal("1x", scoped.Echo("x"));
        Assert.Equal(0, scope.ServiceProvider.GetRequiredKeyedService<IBindingProbe>("root").Count);
        var close = app.DisposeAsync().AsTask();
        Assert.Same(close, app.DisposeAsync().AsTask());
        if (fail) await Assert.ThrowsAnyAsync<Exception>(() => close);
        else await close;
        Assert.Equal(["plugin scope", "host scope", "plugin root", "host root"], events.ToArray());
        Assert.Throws<ObjectDisposedException>(() => scoped.Count);
        Assert.Throws<ObjectDisposedException>(() => app.CreateAsyncScope());
    }

    [Fact]
    public async Task ProvidersAreOrderedAndLastRegistrationWins()
    {
        var a = new Module("Alpha");
        var b = new Module("Beta");
        var localHost = new GeneratorFixture([HostSource.Replace("s.ImportService<IBindingProbe>();",
            "s.ImportService<IBindingProbe>(); s.AddScoped<IBindingProbe, SuperCli.PluginTests.LocalProbe>();")],
            assemblyName: "OrderHost").Emit();
        await using var app = Build(localHost, b, a);
        await using var scope = app.CreateAsyncScope();
        var ordered = scope.ServiceProvider.GetServices<IBindingProbe>().ToArray();
        Assert.Equal(0, a.Connections + b.Connections);
        Assert.Equal(["local", "Alpha", "Beta"], ordered.Select(p => p.Origin()).ToArray());
        Assert.Same(ordered[^1], scope.ServiceProvider.GetRequiredService<IBindingProbe>());
    }

    [Fact]
    public async Task SendsTheDtoOnceAndReportsTheFailedBusinessMember()
    {
        var module = new Module("Errors");
        int invocations = 0;
        module.Observe(e =>
        {
            if (e != "inspect") return;
            if (++invocations == 2) throw new ApplicationException("rejected by provider");
        });
        await using var app = Build(module);
        await using var scope = app.CreateAsyncScope();
        var probe = scope.ServiceProvider.GetRequiredService<IBindingProbe>();
        var data = new CountedValue(7);
        Assert.Equal(7, probe.Inspect(data));
        Assert.Equal(1, data.Reads);
        var fault = Assert.Throws<SuperCli.Exceptions.PluginServiceException>(() => probe.Inspect(data));
        Assert.Equal("Errors", fault.PluginId);
        Assert.Contains("IBindingProbe", fault.ContractId);
        Assert.Equal("Inspect", fault.Member);
        Assert.Equal("rejected by provider", fault.Reason);
        Assert.Equal(2, invocations);
        Assert.Equal(2, data.Reads);
    }

    [Fact]
    public void PureCommandHostStillBuildsWithoutUnsafe()
    {
        new GeneratorFixture(["""
            using SuperCli.Attributes;
            [Command("local")] public sealed class Local { [Command("run")] public int Run() => 17; }
            """], allowUnsafe: false).Emit();
    }

    [Fact]
    public void UserTypeNamesDoNotShadowTheGeneratedSlotAbi()
    {
        new GeneratorFixture(["""
            using SuperCli;
            using Microsoft.Extensions.DependencyInjection;
            public record Call(int Value);
            public record Slice(Call Value);
            public interface IProbe { Slice Get(Call input); }
            public static class Setup
            {
                public static void Configure(IServiceCollection s) => s.ImportService<IProbe>();
            }
            """]).Emit();
    }

    [Fact]
    public async Task ScopedRoundTripReusesPair()
    {
        var module = new Module("Pair");
        await using var app = Build(module);
        await using var scope = app.CreateAsyncScope();
        var probe = scope.ServiceProvider.GetRequiredService<IBindingProbe>();
        Assert.Equal(0, module.Connections);
        Assert.Null(scope.ServiceProvider.GetService<IHidden>());
        Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<IHidden>());
        probe.Count = 19;
        Assert.Equal(19, probe.Count);
        Assert.Equal("first", ((IFirst)probe).Read());
        Assert.Equal("second", ((ISecond)probe).Read());
        Assert.Equal("1中文\0", probe.Echo("中文\0"));
        Assert.Equal("2dto", probe.Echo(new Packet(["dto"])).Values.Single());
        Assert.Equal(1, module.Connections);
        Assert.ThrowsAny<OperationCanceledException>(() => probe.Mark(new CancellationToken(true)));
    }

    [Fact]
    public async Task TransientPerResolution()
    {
        await using var app = Build(new Module("Keys"));
        await using var scope = app.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var probes = sp.GetKeyedServices<IBindingProbe>("pdf").ToArray();
        Assert.Equal([10, 0], probes.Select(p => p.Count).ToArray());
        probes[1].Count = 11;
        Assert.Equal(11, probes[1].Count);
        Assert.Equal(0, sp.GetRequiredKeyedService<IBindingProbe>("pdf").Count);
    }

    [Fact]
    public async Task SingletonCannotCaptureScopedWhenValidated()
    {
        await using var app = Build(new Module("Validation"));
        await using var scope = app.CreateAsyncScope();
        var single = scope.ServiceProvider.GetRequiredKeyedService<IBindingProbe>("PDF");
        var error = Assert.Throws<SuperCli.Exceptions.PluginServiceException>(() => single.Count);
        Assert.Contains("scoped", error.Reason, StringComparison.OrdinalIgnoreCase);
    }
    [Fact]
    public async Task CommandlessValidatedHostUsesItsLocalServices()
    {
        const string program = """
            using Microsoft.Extensions.DependencyInjection;
            using System.Linq;
            using System.Threading.Tasks;
            using SuperCli;
            public interface IValue { int Value { get; } }
            public sealed class Local : IValue { public int Value => 17; }
            public static class Program
            {
                public static async Task<int[]> Probe()
                {
                    var builder = CliApplication.CreateBuilder();
                    Configure(builder.Services);
                    await using var empty = builder.Build(new ServiceProviderOptions { ValidateScopes = true });
                    await using var scope = empty.CreateAsyncScope();
                    var absent = scope.ServiceProvider.GetServices<IValue>().Count();
                    builder.Services.AddScoped<IValue, Local>();
                    await using var local = builder.Build();
                    await using var second = local.CreateAsyncScope();
                    return new[] { absent, second.ServiceProvider.GetRequiredService<IValue>().Value };
                }
                static void Configure(IServiceCollection services) => services.ImportService<IValue>();
            }
            """;
        var entry = new GeneratorFixture([program]).Emit().GetType("Program")!.GetMethod("Probe")!;
        var actual = await entry.CreateDelegate<Func<Task<int[]>>>()();
        Assert.Equal([0, 17], actual);
    }
}

public sealed class LocalProbe : IBindingProbe
{
    public string Origin() => "local";
    public int Count { get; set; }
    public Packet Echo(Packet data) => data;
    public string Echo(string value) => value;
    public string Read() => Origin();
    public int Mark(CancellationToken token) => Count;
    public int Inspect(CountedValue value) => value.Number;
}
