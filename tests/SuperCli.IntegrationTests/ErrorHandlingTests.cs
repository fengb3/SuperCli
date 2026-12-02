namespace SuperCli.IntegrationTests;

public class ErrorHandlingTests
{
    [Fact]
    public async Task UnknownRootCommand()
    {
        var result = await CliRunner.RunAsync("nonexistent");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Unknown command: nonexistent", result.Stderr);
        Assert.Contains("Usage:", result.Stdout);
    }

    [Fact]
    public async Task UnknownSubCommand()
    {
        var result = await CliRunner.RunAsync("calc", "bogus");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Unknown command: bogus", result.Stderr);
        Assert.Contains("calc [command] [options]", result.Stdout);
    }

    [Fact]
    public async Task UnknownNestedCommand()
    {
        var result = await CliRunner.RunAsync("calc", "advanced", "bogus");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Unknown command: bogus", result.Stderr);
        Assert.Contains("calc advanced [command] [options]", result.Stdout);
    }

    [Fact]
    public async Task MissingRequiredArgument()
    {
        var result = await CliRunner.RunAsync("calc", "add", "--x", "1");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Required argument", result.Stderr);
    }

    [Fact]
    public async Task UnknownArgument()
    {
        var result = await CliRunner.RunAsync("calc", "add", "--x", "1", "--y", "2", "--z", "3");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Unknown argument", result.Stderr);
    }

    [Theory]
    [InlineData("--page-size")]
    [InlineData("--default-page-size")]
    public async Task Record_List_RejectsInvalidPageSize(string option)
    {
        var result = await CliRunner.RunAsync("record", "list", option, "invalid-size");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("invalid-size", result.Stderr);
    }
}
