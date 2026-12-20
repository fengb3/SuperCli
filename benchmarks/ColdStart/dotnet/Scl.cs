using System.CommandLine;

namespace ColdStart;

internal static class Adapter
{
    internal static int Invoke(string[] args)
    {
        var text = new Option<string>("--text") { Required = true };
        var simple = new Command("run") { text };
        simple.SetAction(r => Work.Simple(r.GetRequiredValue(text)));

        var source = new Option<string>("--source") { Required = true };
        var target = new Option<string>("--target") { Required = true };
        var format = new Option<string>("--format") { Required = true };
        var jobs = new Option<int>("--jobs") { Required = true };
        var retries = new Option<int>("--retries") { Required = true };
        var limit = new Option<long>("--limit") { Required = true };
        var ratio = new Option<double>("--ratio") { Required = true };
        var timeout = new Option<int>("--timeout") { Required = true };
        var verbose = new Option<bool>("--verbose");
        var force = new Option<bool>("--force");
        var complex = new Command("run")
        {
            source, target, format, jobs, retries, limit, ratio, timeout, verbose, force
        };
        complex.SetAction(r => Work.Complex(
            r.GetRequiredValue(source), r.GetRequiredValue(target), r.GetRequiredValue(format),
            r.GetRequiredValue(jobs), r.GetRequiredValue(retries), r.GetRequiredValue(limit),
            r.GetRequiredValue(ratio), r.GetRequiredValue(timeout), r.GetValue(verbose), r.GetValue(force)));

        var root = new RootCommand { new Command("probe") { simple, new Command("batch") { complex } } };
        return root.Parse(args).Invoke();
    }
}
