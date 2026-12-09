using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace SuperCli.Plugins.Logging;

internal delegate IPluginLog PluginLogCategoryFactory(string category);

internal sealed class PluginLoggerFactory(PluginLogCategoryFactory bind) : ILoggerFactory
{
    private readonly Dictionary<string, ILogger> categories = new(StringComparer.Ordinal);
    private readonly LoggerExternalScopeProvider scopes = new();
    private bool disposed;

    internal static void AddTo(IServiceCollection services)
    {
        services.AddSingleton<ILoggerFactory>(sp => new PluginLoggerFactory(sp.GetService<PluginLogCategoryFactory>()
            ?? throw new InvalidOperationException("The required host logging service is missing. Configure ExportPluginLogging on the host.")));
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
    }

    public ILogger CreateLogger(string categoryName)
    {
        lock (categories)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!categories.TryGetValue(categoryName, out var logger))
                categories.Add(categoryName, logger = new Forwarder(bind(categoryName), scopes));
            return logger;
        }
    }

    public void Dispose()
    {
        lock (categories)
        {
            disposed = true;
            categories.Clear();
        }
    }

    public void AddProvider(ILoggerProvider provider) =>
        throw new NotSupportedException("Configure logging providers on the plugin host.");

    private sealed class Forwarder(IPluginLog host, LoggerExternalScopeProvider scopes) : ILogger
    {
        public bool IsEnabled(LogLevel logLevel) => host.IsEnabled(logLevel);
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => scopes.Push(state);

        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(level)) return;
            var message = formatter(state, exception);
            var fields = Fields(state, message)!;
            var snapshot = new List<PluginLogScope>();
            scopes.ForEachScope(static (scope, list) =>
                list.Add(new(PluginLogField.Capture("", scope), Fields(scope, null))), snapshot);
            var error = exception == null ? null : new PluginLogError(exception.GetType().FullName ?? exception.GetType().Name,
                exception.Message, exception.StackTrace);
            host.Log(new(level, eventId.Id, eventId.Name, message, fields, error, snapshot.ToArray()));
        }

        private static PluginLogField[]? Fields(object? state, string? defaultTemplate)
        {
            if (state is not IEnumerable<KeyValuePair<string, object?>> pairs)
                return defaultTemplate == null ? null : [PluginLogField.Capture("{OriginalFormat}", defaultTemplate)];
            var fields = new List<PluginLogField>();
            bool hasTemplate = false;
            foreach (var (key, value) in pairs)
            {
                if (key == "{OriginalFormat}")
                {
                    if (hasTemplate) continue;
                    hasTemplate = true;
                }
                fields.Add(PluginLogField.Capture(key, value));
            }
            if (!hasTemplate && defaultTemplate != null)
                fields.Add(PluginLogField.Capture("{OriginalFormat}", defaultTemplate));
            return fields.ToArray();
        }
    }
}
