using System.Diagnostics;
using System.Text.Json;
using SuperCli;

namespace OutputProbe;

// Published separately. Nothing here is included in the size measurement.
internal static class Timing
{
    private static void Main(string[] args)
    {
        int cpu = int.Parse(args[0]);
        if (cpu >= 0)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            using var process = Process.GetCurrentProcess();
            process.ProcessorAffinity = (nint)(1L << cpu);
        }
        int milliseconds = int.Parse(args[1]);

        // Isolate typed writes. Reuse the writer, its buffer and any wrapper, no
        // model/format selection, string conversion, console output or per-row setup.
        var row = (Row000)Models.Create(0, "one", 1);
        using var stream = new MemoryStream(4096);
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
#if VISITOR
        IShape<Row000> shape = Row000Shape.Instance;
        IVisitor visitor = new JsonVisitor(writer);
#elif CONCRETE
        var formatter = new JsonFormatter(writer);
#endif
        int Write()
        {
            stream.SetLength(0);
            writer.Reset(stream);
#if VISITOR
            writer.WriteStartObject();
            shape.Visit(row, visitor);
            writer.WriteEndObject();
#elif CONCRETE
            Renderer.WriteRow000(formatter, row);
#else
            OutputJson.WriteRow000(writer, row);
#endif
            writer.Flush();
            return (int)stream.Length;
        }
        var json = new Renderer("json");
        Write();
        if (System.Text.Encoding.UTF8.GetString(stream.ToArray()) != json.Serialize(row))
            throw new InvalidOperationException("Isolated JSON writer produced different output.");
        Measure("fields", Write, 256, milliseconds);

        foreach (var format in new[] { "json", "markdown" })
        {
            var renderer = new Renderer(format);
            foreach (var kind in new[] { "one", "list" })
            {
                object model = Models.Create(Models.Count / 2, kind, 100);
                Measure($"{format}-{kind}", () => renderer.Serialize(model).Length,
                        kind == "one" ? 256 : 4, milliseconds);
            }
        }

        // Match digit counts for the early, middle and late IDs (1/6/9 or 11/51/99).
        // Only change the row's location in the generated sequence of type cases.
        object early = Models.Create(Models.Count == 10 ? 0 : 10, "one", 1);
        object late = Models.Create(Models.Count - 2, "one", 1);
        int length = json.Serialize(Models.Create(Models.Count / 2, "one", 1)).Length;
        if (json.Serialize(early).Length != length || json.Serialize(late).Length != length)
            throw new InvalidOperationException("Different JSON sizes across type cases.");
        Measure("json-early", () => json.Serialize(early).Length, 256, milliseconds);
        Measure("json-late", () => json.Serialize(late).Length, 256, milliseconds);
    }

    private static void Measure(string name, Func<int> operation, int batch, int milliseconds)
    {
        int expected = operation();
        long warmup = Stopwatch.GetTimestamp();
        do
        {
            for (int i = 0; i < batch; i++) operation();
        } while (Stopwatch.GetElapsedTime(warmup).TotalMilliseconds < 30);
        GC.Collect();
        long calls = 0, checksum = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        long end;
        do
        {
            for (int i = 0; i < batch; i++) checksum += operation();
            calls += batch;
            end = Stopwatch.GetTimestamp();
        } while ((end - start) * 1000 < milliseconds * Stopwatch.Frequency);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        if (expected <= 0 || checksum != expected * calls) throw new InvalidOperationException(name);
        Console.WriteLine($"{name} {end - start} {Stopwatch.Frequency} {calls} {allocated} {expected}");
    }
}
