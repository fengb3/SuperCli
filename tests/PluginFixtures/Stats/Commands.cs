using SuperCli.Attributes;

namespace Stats;

[Command("calc")]
internal partial class Commands
{
    /// <summary>Statistical commands</summary>
    [Command("stats")]
    internal partial class Statistics
    {
        /// <summary>Print the smaller value</summary>
        [Command("min")]
        public void Min(int x, int y) => Console.WriteLine(Math.Min(x, y));
    }
}
