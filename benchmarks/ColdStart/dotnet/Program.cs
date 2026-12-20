namespace ColdStart;

internal static class Program
{
    static int Main(string[] args)
    {
        // Never parse a numeric control value before the first invocation.
        if (Environment.GetEnvironmentVariable("SUPERCLI_BENCH_ALLOC") != "1")
            return Adapter.Invoke(args);

        long before = GC.GetTotalAllocatedBytes(precise: true);
        int result = Adapter.Invoke(args);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Console.WriteLine(allocated);
        return result;
    }
}

internal static class Work
{
    internal static int Simple(string text) => text == "hello world" ? 5 : 3;

    internal static int Complex(string source, string target, string format, int jobs,
        int retries, long limit, double ratio, int timeout, bool verbose, bool force) =>
        source == "input file.csv" && target == "output file.json" && format == "json" &&
        jobs == 8 && retries == 3 && limit == 5000000000 && ratio == 0.75 &&
        timeout == 120 && verbose && force ? 7 : 3;
}
