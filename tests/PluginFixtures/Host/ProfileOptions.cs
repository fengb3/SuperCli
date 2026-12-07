using SuperCli.Attributes;

namespace FixtureHost;

[GlobalOptions]
public class ProfileOptions
{
    // The generated parser sets the required CLI option for every execution.
    public ProfileOptions() => Profile = string.Empty;

    [Option("--profile", ShortName = "-p")]
    public string Profile { get; set; }

    [Option("--count")]
    public int? Count { get; set; }
}
