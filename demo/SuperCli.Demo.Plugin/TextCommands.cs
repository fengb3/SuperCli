using SuperCli.Attributes;

namespace SuperCli.Demo.Plugin;

/// <summary>Text processing commands.</summary>
[Command("text")]
internal partial class TextCommands
{
    /// <summary>Convert text to uppercase using invariant culture.</summary>
    /// <param name="text">The input text.</param>
    /// <example>text upper "SuperCli demo"</example>
    [Command("upper")]
    public void Upper([Argument] string text) => Console.WriteLine(text.ToUpperInvariant());

    /// <summary>Return exit code 0 if the text contains the search term, or 1 otherwise.</summary>
    /// <param name="text">The text to search.</param>
    /// <param name="term">The substring to find.</param>
    /// <param name="context">The current command context.</param>
    /// <param name="ignoreCase">Ignore case when comparing text.</param>
    /// <example>text contains "SuperCli demo" --term supercli --ignore-case</example>
    [Command("contains")]
    public void Contains([Argument] string text, string term, CommandExecuteContext context, bool ignoreCase = false)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        context.ExitCode = text.Contains(term, comparison) ? 0 : 1;
    }
}
