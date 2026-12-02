using SuperCli.Attributes;

namespace SuperCli.Demo;

/// <summary>
/// Global options available across all commands.
/// </summary>
[GlobalOptions]
public class MyGlobalOptions
{
    /// <summary>
    /// Enable verbose output.
    /// </summary>
    [Option("--verbose", ShortName = "-v")]
    public bool Verbose { get; set; } = Environment.GetEnvironmentVariable("VERBOSE") == null && Environment.GetEnvironmentVariable("VERBOSE") == "true";

    /// <summary>Default page size when listing records.</summary>
    [Option("--default-page-size")]
    public int? DefaultPageSize { get; set; } = null;
}
