using Microsoft.Extensions.DependencyInjection;
using SuperCli.Exceptions;

namespace SuperCli.Plugins;

/// <summary>Runtime bridge used by the generated native export in a plugin assembly.</summary>
public static class PluginInvocation
{
    public static unsafe int Execute(byte* buffer, int byteCount, delegate* unmanaged[Cdecl]<void*, int> isCancelled,
        void* invocation, string id, string catalogId, Func<IServiceProvider> getProvider,
        Func<string[], Func<IServiceProvider, CommandExecuteContext, Task<int>>?> resolveCommand)
    {
        string? commandName = null;
        try
        {
            if (byteCount <= 0) throw new PluginRequestException("Plugin request length must be positive.");
            if (buffer == null) throw new PluginRequestException("Plugin request buffer is null.");
            if (isCancelled == null) throw new PluginRequestException("Plugin cancellation callback is null.");
            var request = PluginRequest.Read(new ReadOnlySpan<byte>(buffer, byteCount));
            commandName = string.Join(" ", request.Path);
            if (request.CatalogId != catalogId)
                throw new PluginRequestException("Plugin catalog fingerprint does not match the request.");
            var command = resolveCommand(request.Path) ?? throw new PluginRequestException($"Unknown plugin command '{commandName}'.");

            // A synchronous ABI caller may hold a single-thread synchronization context.
            // Give async commands a thread-pool context before synchronously joining them.
            return Task.Run(() => RunAsync(request, commandName, command, getProvider,
                () => isCancelled(invocation) != 0)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            try { return ReportFailure(ex, id, commandName); }
            catch (Exception)
            {
                // Even reading a business exception's virtual Message can run plugin code.
                // Keep this last resort independent of both exceptions.
                try { Console.Error.WriteLine("Plugin '{0}' could not report its error for command '{1}'.", id, commandName ?? "(unknown)"); }
                catch (Exception) { }
                return 1;
            }
        }
    }

    private static int ReportFailure(Exception ex, string id, string? commandName)
    {
        if (ex is CommandExitException exit)
        {
            var message = exit.Message;
            if (message.Length != 0) WriteError(message);
            return exit.ExitCode;
        }
        if (ex is ArgumentParseException)
        {
            WriteError(ex.Message);
            return 1;
        }
        var location = commandName == null ? "" : $" command '{commandName}'";
        var reason = ex is PluginRequestException ? ex.Message : $"Unexpected {ex.GetType().Name}.";
        WriteError($"Plugin '{id}'{location} failed: {reason}");
        return 1;
    }

    private static async Task<int> RunAsync(PluginRequest request, string commandName,
        Func<IServiceProvider, CommandExecuteContext, Task<int>> command, Func<IServiceProvider> getProvider,
        Func<bool> isCancelled)
    {
        if (isCancelled()) return 130;
        using var cancellation = new CancellationTokenSource();
        using var stopPolling = new CancellationTokenSource();
        var polling = PollAsync(isCancelled, cancellation, stopPolling.Token);
        try
        {
            try
            {
                await using var scope = getProvider().CreateAsyncScope();
                var context = scope.ServiceProvider.GetRequiredService<CommandExecuteContext>();
                context.Arguments = request.Args;
                context.CommandName = commandName;
                context.CommandDepth = request.Path.Length;
                context.OutputFormat = request.OutputFormat;
                context.CancellationToken = cancellation.Token;
                return await command(scope.ServiceProvider, context).ConfigureAwait(false);
            }
            finally
            {
                stopPolling.Cancel();
                // The host frees its invocation and buffer as soon as Execute returns.
                await polling.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The host may have cancelled between the last poll and the exception.
            // Recheck only after joining the poller to avoid concurrent host callbacks.
            if (cancellation.IsCancellationRequested || isCancelled()) return 130;
            throw;
        }
    }

    private static async Task PollAsync(Func<bool> isCancelled, CancellationTokenSource cancellation,
        CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
        try
        {
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
            {
                if (isCancelled())
                {
                    cancellation.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private static void WriteError(string message)
    {
        // A closed pipe or a failing custom stderr writer must not unwind across the ABI.
        try { Console.Error.WriteLine(message); }
        catch (Exception) { }
    }
}
