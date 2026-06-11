namespace SuperCli.IntegrationTests;

public class VersionTests
{
    [Fact]
    public async Task Version_Flag_ExitsWithZero()
    {
        var result = await CliRunner.RunAsync("--version");
        // Demo project has no Version set, so --version outputs nothing but exits 0
        Assert.Equal(0, result.ExitCode);
    }
}
