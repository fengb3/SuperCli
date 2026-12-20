using System.CommandLine;

namespace SuperCli.Comparison;

public static class SystemCommandLineProbe
{
    public static int Main(string[] args)
    {
        var ping = new Command("ping");
        ping.SetAction(_ => 5);

        var deepPing = new Command("ping");
        deepPing.SetAction(_ => 6);
        var deep = new Command("deep") { new Command("level") { new Command("three") { deepPing } } };

        var str = new Option<string>("--str") { Required = true };
        var number = new Option<int>("--number") { Required = true };
        var flag = new Option<bool>("--flag");
        var run = new Command("run") { str, number, flag };
        run.SetAction(result => result.GetRequiredValue(str) == "hello world" &&
            result.GetRequiredValue(number) == 13 && result.GetValue(flag) ? 7 : 3);

        var root = new RootCommand { new Command("probe") { ping, deep, run } };
        return root.Parse(args).Invoke();
    }
}
