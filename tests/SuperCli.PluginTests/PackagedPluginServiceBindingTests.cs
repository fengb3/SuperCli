using System.Xml.Linq;

namespace SuperCli.PluginTests;

[Collection("Published plugins")]
public sealed class PackagedPluginServiceBindingTests(PublishedPluginFixture packages)
{
    [Fact]
    public void CommandlessConsumerAndIndependentNativePluginCallBothDirections()
    {
        string contracts = Directory.CreateDirectory(Path.Combine(packages.Root, "BindingContracts")).FullName;
        var contractProject = Path.Combine(contracts, "BindingContracts.csproj");
        File.WriteAllText(contractProject, """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>
            """);
        File.WriteAllText(Path.Combine(contracts, "Contracts.cs"), """
            using System.Threading;
            using System.Threading.Tasks;
            public interface ILeft { int Id(); }
            public interface IRight { int Id(); }
            public interface IProbe : ILeft, IRight
            {
                int Count { get; set; }
                Message Echo(Message message);
                string Echo(string text);
                int? Echo(int? value);
                Task<int?> NumberAsync(int? value);
                ValueTask<string[]> EchoAsync(Message input);
                Task WaitAsync(CancellationToken token);
                ValueTask TouchAsync();
            }
            public record Message(string[] Text);
            public interface IHost { string Echo(string text); Task<string> EchoAsync(string text); }
            """);
        string plugin = packages.CreateProject("MathExtras");
        string host = packages.CreateProject("AbiProbe");
        foreach (var project in new[] { plugin, host })
        {
            var path = Directory.GetFiles(project, "*.csproj").Single();
            var xml = XDocument.Load(path);
            xml.Root!.Add(new XElement("ItemGroup", new XElement("ProjectReference", new XAttribute("Include", contractProject))));
            xml.Save(path);
        }
        File.WriteAllText(Path.Combine(plugin, "Commands.cs"), """
            using Microsoft.Extensions.DependencyInjection;
            namespace SuperCli;
            internal static partial class PluginServices
            {
                static partial void Configure(IServiceCollection services)
                {
                    services.ImportService<IHost>();
                    services.AddScoped<Probe>();
                    services.ExportScoped<IProbe>(p => p.GetRequiredService<Probe>());
                }
            }
            internal sealed class Probe(IHost host) : IProbe
            {
                int ILeft.Id() => 11;
                int IRight.Id() => 12;
                public int Count { get; set; }
                public Message Echo(Message message) => new([host.Echo(message.Text[0])]);
                public string Echo(string text) => host.Echo(text);
                public int? Echo(int? value) => value;
                public async Task<int?> NumberAsync(int? value) { await Task.Yield(); return value; }
                public async ValueTask<string[]> EchoAsync(Message input)
                {
                    await Task.Yield();
                    return [await host.EchoAsync(input.Text[0])];
                }
                public async Task WaitAsync(CancellationToken token)
                {
                    await host.EchoAsync("cancel");
                    await Task.Delay(Timeout.Infinite, token);
                }
                public ValueTask TouchAsync() { Count++; return ValueTask.CompletedTask; }
            }
            """);
        File.WriteAllText(Path.Combine(host, "Program.cs"), """
            using Microsoft.Extensions.DependencyInjection;
            using SuperCli;
            if (System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault)
                throw new InvalidOperationException("JSON reflection is enabled in the host.");
            var builder = CliApplication.CreateBuilder().LoadPlugin(args[0]);
            Configure(builder.Services);
            await using var app = builder.Build(new ServiceProviderOptions { ValidateScopes = true });
            await using var scope = app.CreateAsyncScope();
            var probe = scope.ServiceProvider.GetRequiredService<IProbe>();
            probe.Count = 10;
            if (probe.Count != 10 || ((ILeft)probe).Id() != 11 || ((IRight)probe).Id() != 12) return 1;
            if (probe.Echo(new Message(["数据\0"])).Text[0] != "1数据\0" || probe.Echo("") != "2") return 2;
            if (probe.Echo((int?)null) != null || probe.Echo(int.MinValue) != int.MinValue) return 3;
            await probe.TouchAsync();
            if (probe.Count != 11 || await probe.NumberAsync(null) != null || await probe.NumberAsync(-9) != -9) return 4;
            if ((await probe.EchoAsync(new Message(["文\0"])))[0] != "文\0!") return 5;
            try { await probe.WaitAsync(Callback.Stop.Token).WaitAsync(TimeSpan.FromSeconds(8)); return 6; }
            catch (OperationCanceledException) when (Callback.Stop.IsCancellationRequested) { }
            Console.WriteLine("Native service round trip passed");
            return 0;
            static void Configure(IServiceCollection services)
            {
                services.ImportService<IProbe>();
                services.AddScoped<Callback>();
                services.ExportScoped<IHost>(p => p.GetRequiredService<Callback>());
            }
            public sealed class Callback : IHost
            {
                int count;
                public string Echo(string text) => ++count + text;
                public static CancellationTokenSource Stop { get; } = new();
                public async Task<string> EchoAsync(string text)
                {
                    await Task.Yield();
                    if (text == "cancel") Stop.Cancel();
                    return text + "!";
                }
            }
            """);
        string publish = Path.Combine(plugin, "out");
        Publish(plugin, publish);
        string manifest = Directory.GetFiles(publish, "*.supercli.json").Single();
        PublishedPluginFixture.DotNet(host, "build", "-c", "Release",
            "-p:JsonSerializerIsReflectionEnabledByDefault=false").EnsureSuccess();
        var managed = PublishedPluginFixture.DotNet(host, Path.Combine(host, "bin", "Release", "net10.0", "AbiProbe.dll"), manifest);
        managed.EnsureSuccess();
        Assert.Contains("Native service round trip passed", managed.Stdout);
        string native = Path.Combine(host, "out");
        Publish(host, native);
        var executable = Path.Combine(native, OperatingSystem.IsWindows() ? "AbiProbe.exe" : "AbiProbe");
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(executable)
            { UseShellExecute = false, RedirectStandardOutput = true, ArgumentList = { manifest } })!;
        Assert.True(process.WaitForExit(30_000));
        Assert.Equal(0, process.ExitCode);
        Assert.Contains("Native service round trip passed", process.StandardOutput.ReadToEnd());
    }

    private void Publish(string project, string output) =>
        PublishedPluginFixture.DotNet(project, "publish", "-c", "Release", "-r", packages.Rid, "-o", output,
            "-p:PublishAot=true", "-p:IlcTreatWarningsAsErrors=true", "-p:ILLinkTreatWarningsAsErrors=true",
            "-p:JsonSerializerIsReflectionEnabledByDefault=false").EnsureSuccess();
}
