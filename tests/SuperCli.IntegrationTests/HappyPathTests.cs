namespace SuperCli.IntegrationTests;

public class HappyPathTests
{
    [Fact]
    public async Task Calc_Add()
    {
        var result = await CliRunner.RunAsync("calc", "add", "--x", "1", "--y", "2");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("1 + 2 = 3", result.Stdout);
    }

    [Fact]
    public async Task Calc_Sub()
    {
        var result = await CliRunner.RunAsync("calc", "sub", "--x", "5", "--y", "3");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("5 - 3 = 2", result.Stdout);
    }

    [Fact]
    public async Task Calc_Mul()
    {
        var result = await CliRunner.RunAsync("calc", "mul", "--x", "4", "--y", "7");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("4 * 7 = 28", result.Stdout);
    }

    [Fact]
    public async Task Calc_Div()
    {
        var result = await CliRunner.RunAsync("calc", "div", "--x", "10", "--y", "3");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("10 / 3 =", result.Stdout);
    }

    [Fact]
    public async Task Calc_Echo()
    {
        var result = await CliRunner.RunAsync("calc", "echo", "hello", "--count", "3");
        Assert.Equal(0, result.ExitCode);
        // Should contain 3 lines of "hello"
        var lines = result.Stdout.Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.All(lines, line => Assert.Equal("hello", line.Trim()));
    }

    [Fact]
    public async Task Calc_Echo_DefaultCount()
    {
        var result = await CliRunner.RunAsync("calc", "echo", "hi");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("hi", result.Stdout);
    }

    [Fact]
    public async Task Calc_Advanced_Pow()
    {
        var result = await CliRunner.RunAsync("calc", "advanced", "pow", "--x", "2", "--y", "10");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("2 ^ 10 = 1024", result.Stdout);
    }

    [Fact]
    public async Task Tool_Greet()
    {
        var result = await CliRunner.RunAsync("tool", "greet", "Alice", "--delay", "100");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Hello, Alice!", result.Stdout);
    }

    [Fact]
    public async Task Tool_Greet_OverridesNullDefault()
    {
        var result = await CliRunner.RunAsync("tool", "greet", "Alice", "--delay", "0", "--greeting", "Hi");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Hi, Alice!", result.Stdout);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(0, "--page-size", "0")]
    [InlineData(0, "--default-page-size", "0")]
    [InlineData(2, "--default-page-size", "2")]
    [InlineData(1, "--default-page-size", "2", "--page-size", "1")]
    public async Task Record_List_NullablePageSize(int expectedCount, params string[] options)
    {
        var result = await CliRunner.RunAsync(["record", "list", .. options]);
        Assert.Equal(0, result.ExitCode);
        using var records = System.Text.Json.JsonDocument.Parse(result.Stdout);
        Assert.Equal(expectedCount, records.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task Tool_Equal_Equal()
    {
        var result = await CliRunner.RunAsync("tool", "equal", "--x", "5", "--y", "5");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("5 == 5 (equal)", result.Stdout);
    }

    [Fact]
    public async Task Tool_Equal_NotEqual()
    {
        var result = await CliRunner.RunAsync("tool", "equal", "--x", "5", "--y", "6");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("5 != 6 (not equal)", result.Stderr);
    }

    [Fact]
    public async Task Tool_Time()
    {
        var result = await CliRunner.RunAsync("tool", "time");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Current UTC time:", result.Stdout);
    }

    [Fact]
    public async Task Tool_Reverse()
    {
        var result = await CliRunner.RunAsync("tool", "reverse", "hello world");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("dlrow olleh", result.Stdout);
    }

    [Fact]
    public async Task Tool_Count_Short()
    {
        var result = await CliRunner.RunAsync("tool", "count", "hello world");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("11 chars, 2 words, 1 lines", result.Stdout);
    }

    [Fact]
    public async Task Tool_Count_Full()
    {
        var result = await CliRunner.RunAsync("tool", "count", "hello world", "full");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Characters: 11", result.Stdout);
        Assert.Contains("Words:      2", result.Stdout);
        Assert.Contains("Lines:      1", result.Stdout);
    }

    [Fact]
    public async Task Your_Do()
    {
        var result = await CliRunner.RunAsync("your", "do-your", "--gg", "test");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("hello there gg", result.Stdout);
    }

    [Fact]
    public async Task Your_Foo()
    {
        var result = await CliRunner.RunAsync("your", "foo-your", "--num", "3");
        Assert.Equal(0, result.ExitCode);
        // "gg" appears 3 times
        var count = result.Stdout.Split("gg").Length - 1;
        Assert.Equal(3, count);
    }

    [Fact]
    public async Task Your_Go()
    {
        var result = await CliRunner.RunAsync("your", "go-your", "--go", "moon");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("let's go to moon", result.Stdout);
    }

    [Fact]
    public async Task Your_Go_DefaultDestination()
    {
        var result = await CliRunner.RunAsync("your", "go-your");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("let's go to go", result.Stdout);
    }
}
