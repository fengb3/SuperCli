namespace SuperCli.IntegrationTests;

public class HelpTests
{
    [Fact]
    public async Task Root_NoArgs_ShowsHelp()
    {
        var result = await CliRunner.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Usage:", result.Stdout);
        Assert.Contains("calc", result.Stdout);
        Assert.Contains("tool", result.Stdout);
        Assert.Contains("your", result.Stdout);
    }

    [Fact]
    public async Task Root_HelpFlag_ShowsHelp()
    {
        var result = await CliRunner.RunAsync("--help");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Usage:", result.Stdout);
    }

    [Fact]
    public async Task Root_ShortHFlag_ShowsHelp()
    {
        var result = await CliRunner.RunAsync("-h");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Usage:", result.Stdout);
    }

    [Fact]
    public async Task Root_QuestionMarkFlag_ShowsHelp()
    {
        var result = await CliRunner.RunAsync("-?");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Usage:", result.Stdout);
    }

    [Fact]
    public async Task Calc_NoSubcommand_ShowsCalcHelp()
    {
        var result = await CliRunner.RunAsync("calc");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("calc [command] [options]", result.Stdout);
        Assert.Contains("add", result.Stdout);
        Assert.Contains("sub", result.Stdout);
        Assert.Contains("mul", result.Stdout);
    }

    [Fact]
    public async Task Calc_HelpFlag_ShowsCalcHelp()
    {
        var result = await CliRunner.RunAsync("calc", "--help");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("calc [command] [options]", result.Stdout);
    }

    [Fact]
    public async Task Calc_Add_HelpFlag_ShowsAddHelp()
    {
        var result = await CliRunner.RunAsync("calc", "add", "--help");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("calc add [options]", result.Stdout);
        Assert.Contains("--x", result.Stdout);
        Assert.Contains("--y", result.Stdout);
    }

    [Fact]
    public async Task Tool_NoSubcommand_ShowsToolHelp()
    {
        var result = await CliRunner.RunAsync("tool");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("tool [command] [options]", result.Stdout);
        Assert.Contains("greet", result.Stdout);
        Assert.Contains("equal", result.Stdout);
        Assert.Contains("time", result.Stdout);
    }

    [Fact]
    public async Task Calc_Advanced_NoSubcommand_ShowsAdvancedHelp()
    {
        var result = await CliRunner.RunAsync("calc", "advanced");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("calc advanced [command] [options]", result.Stdout);
        Assert.Contains("pow", result.Stdout);
    }

    [Fact]
    public async Task Calc_Advanced_Pow_HelpFlag_ShowsPowHelp()
    {
        var result = await CliRunner.RunAsync("calc", "advanced", "pow", "--help");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("calc advanced pow [options]", result.Stdout);
        Assert.Contains("--x", result.Stdout);
        Assert.Contains("--y", result.Stdout);
    }

    [Fact]
    public async Task Your_NoSubcommand_ShowsYourHelp()
    {
        var result = await CliRunner.RunAsync("your");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("your [command] [options]", result.Stdout);
        Assert.Contains("do-your", result.Stdout);
        Assert.Contains("foo-your", result.Stdout);
        Assert.Contains("go-your", result.Stdout);
    }
}
