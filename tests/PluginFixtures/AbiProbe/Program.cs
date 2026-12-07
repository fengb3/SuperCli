using System.Collections;
using System.Reflection;
using SuperCli;
using SuperCli.Plugins;

var tree = new CliApplicationBuilder().LoadPlugin(args[0]).CreatePluginTree(
    () => new HostCommandCatalog("", "", [], [], []))!;
int Run(string[] command, CancellationToken token = default) =>
    tree.ExecutePlugin(tree.Route(command), command, "json", token);

if (args[1] == "pre-cancel")
    return Run(args[2..], new CancellationToken(canceled: true));
if (args[1] == "retry")
{
    string[] command = ["calc", "average", "--x", "2", "--y", "4"];
    Console.WriteLine($"before={Run(command)}");
    File.Copy(args[2], args[3], overwrite: true);
    Console.WriteLine($"after={Run(command)}");
    return 0;
}
if (args[1] != "concurrent")
    return Run(args[1..]);

// Rendezvous inside each plugin command so cancellation always happens while both are running.
var scratch = args[2];
using var first = new CancellationTokenSource();
using var second = new CancellationTokenSource();
using var start = new Barrier(2);
Task<int> StartWait(string name, CancellationToken token) => Task.Factory.StartNew(() =>
{
    if (!start.SignalAndWait(TimeSpan.FromSeconds(30)))
        throw new TimeoutException("Concurrent plugin calls did not reach the start barrier.");
    return Run(["calc", "wait", "--signal", Path.Combine(scratch, name)], token);
}, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

var a = StartWait("first", first.Token);
var b = StartWait("second", second.Token);
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
while (!File.Exists(Path.Combine(scratch, "first.ready")) || !File.Exists(Path.Combine(scratch, "second.ready")))
    await Task.Delay(10, deadline.Token);
first.Cancel();
Console.WriteLine($"first={await a.WaitAsync(deadline.Token)}");
File.WriteAllText(Path.Combine(scratch, "second.done"), "");
Console.WriteLine($"second={await b.WaitAsync(deadline.Token)}");
Console.WriteLine($"third={Run(["calc", "average", "--x", "2", "--y", "4"])}");
// OS module tables coalesce repeated loads. Inspect the host cache in this managed probe.
var executor = typeof(PluginCommandTree).Assembly.GetType("SuperCli.Plugins.NativePluginExecutor", throwOnError: true)!;
var field = executor.GetField("Entries", BindingFlags.NonPublic | BindingFlags.Static)!;
Console.WriteLine($"cache={((IDictionary)field.GetValue(null)!).Count}");
return 0;
