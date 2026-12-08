namespace Reports;

public interface IJob
{
    string Id { get; }
    int Count { get; }
    int Increment();
}

public interface IReport
{
    string Write(string job);
    Task<string> FinishAsync(string job);
}

public interface ITarget
{
    string Name { get; }
}

public interface IHostGate
{
    void Created();
    Task<string> WaitAsync(string value, CancellationToken token);
}

public record Item(string? Text);
public record Batch(Item[] Items);

public interface IExchange
{
    int Count { get; set; }
    string? Echo(string? text);
    Batch Echo(Batch batch);
    Task<Batch> EchoAsync(Batch batch);
    Task<string> WaitAsync(string value, CancellationToken token);
}
