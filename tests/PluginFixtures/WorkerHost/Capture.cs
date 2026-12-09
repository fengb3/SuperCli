using Microsoft.Extensions.Logging;
using SuperCli.Plugins.Logging;

internal sealed class Capture : ILoggerFactory, ILogger
{
    public int Binds { get; private set; }
    public int Writes { get; private set; }
    public int OpenScopes { get; private set; }

    public ILogger CreateLogger(string category)
    {
        if (category != "ThirdParty.Reporting.ExchangeRegistration.PrivateCategory") throw new InvalidOperationException(category);
        Binds++;
        return this;
    }

    public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;

    public IDisposable BeginScope<TState>(TState state) where TState : notnull
    {
        if (state.ToString() != "batch 3" || state is not IReadOnlyList<KeyValuePair<string, object?>> fields ||
            !fields.Any(p => p.Key == "Size" && p.Value is 3))
            throw new InvalidOperationException($"Invalid scope: {state}");
        OpenScopes++;
        return new EndScope(this);
    }

    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (level != LogLevel.Warning || id.Id != 17 || id.Name != "Export" || OpenScopes != 1 ||
            exception is not PluginLogException { OriginalType: "System.InvalidOperationException", Message: "private failure", StackTrace: not null } ||
            state is not IReadOnlyList<KeyValuePair<string, object?>> fields || fields.Count != 3 ||
            fields[0].Key != "Size" || fields[0].Value is not 3 ||
            fields[1].Key != "First" || !Equals(fields[1].Value, "数据\0尾") ||
            fields[2].Key != "{OriginalFormat}" || !Equals(fields[2].Value, "Exported {Size} {First}") ||
            formatter(state, exception) != "Exported 3 数据\0尾")
            throw new InvalidOperationException($"Invalid structured event: {state}");
        Writes++;
    }
    public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();
    public void Dispose() { }

    private sealed class EndScope(Capture capture) : IDisposable
    {
        public void Dispose() => capture.OpenScopes--;
    }
}
