using Microsoft.Extensions.DependencyInjection;
using SuperCli.Exceptions;

namespace SuperCli.Plugins;

public enum CommandRouteKind { Help, Version, Unknown, Local, Plugin }

public sealed class CommandRoute
{
    internal CommandRoute(PluginCommandTree tree, CommandRouteKind kind, CommandNode node, string? unknownToken = null)
        => (Tree, Kind, Node, UnknownToken) = (tree, kind, node, unknownToken);

    internal PluginCommandTree Tree { get; }

    public CommandRouteKind Kind { get; }
    public string[] Path => (string[])Node.Path.Clone();
    public string? UnknownToken { get; }
    public Func<IServiceProvider, CommandExecuteContext, Task<int>>? LocalExecute => Node.Execute;
    internal PluginRegistration? Plugin => Node.Plugin;
    internal CommandNode Node { get; }
}

internal sealed class CommandNode(string[] path)
{
    internal string[] Path { get; } = path;
    internal SortedDictionary<string, CommandNode> Children { get; } = new(StringComparer.Ordinal);
    internal string Source { get; set; } = "";
    internal string Summary { get; set; } = "";
    internal PluginCommand? Command { get; set; }
    internal PluginRegistration? Plugin { get; set; }
    internal Func<IServiceProvider, CommandExecuteContext, Task<int>>? Execute { get; set; }
}

public sealed class PluginCommandTree : IAsyncDisposable
{
    private readonly CommandNode root = new([]);
    private readonly HostGlobalOption[] globals;
    private readonly string outputHelp;
    private readonly string[] outputFormats;
    private readonly HashSet<string> strippedSegments = new(StringComparer.Ordinal) { "--output" };
    public string Version { get; }

    private readonly PluginApplicationSession? session;
    internal PluginCommandTree(HostCommandCatalog host, PluginRegistration[] registrations, PluginApplicationSession? session = null)
    {
        this.session = session;
        root.Summary = host.Description;
        Version = host.Version;
        globals = (HostGlobalOption[])host.GlobalOptions.Clone();
        outputHelp = host.OutputHelp;
        outputFormats = (string[])host.OutputFormats.Clone();
        var options = new Dictionary<string, HostGlobalOption>(StringComparer.OrdinalIgnoreCase);
        foreach (var option in globals)
        {
            RegisterGlobal(option.Name, option);
            if (option.ShortName is { } alias) RegisterGlobal(alias, option);
        }
        foreach (var group in host.Groups)
            AddGroup(group, $"Host: {string.Join(' ', group.Path)}");
        foreach (var local in host.Commands)
            AddCommand(local.Command, $"Host: {local.MethodName}").Execute = local.Execute;

        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var plugin in registrations.OrderBy(p => p.Manifest.Id, StringComparer.Ordinal)
                     .ThenBy(p => p.ManifestPath, StringComparer.Ordinal))
        {
            var source = $"Plugin: {plugin.Manifest.Id} ({plugin.ManifestPath})";
            if (!ids.TryAdd(plugin.Manifest.Id, source))
                throw Conflict($"Plugin ID conflict: '{plugin.Manifest.Id}' is registered more than once.", ids[plugin.Manifest.Id], source);
            if (plugin.Manifest.Commands.Length != 0)
            {
                var missing = outputFormats.Except(plugin.Manifest.OutputFormats, StringComparer.Ordinal).ToArray();
                if (missing.Length != 0)
                    throw new PluginConfigurationException(
                        $"{source} does not support host output formats: {string.Join(", ", missing)}. " +
                        "Restrict [EnabledOutputFormats] to shared formats or republish the plugin.");
            }
            foreach (var group in plugin.Manifest.Groups)
                AddGroup(group, source);
            foreach (var command in plugin.Manifest.Commands)
            {
                AddCommand(command, source).Plugin = plugin;
                foreach (var parameter in command.Parameters)
                {
                    CheckOption(parameter.Name, source, options);
                    if (parameter.ShortName is { } alias) CheckOption(alias, source, options);
                }
            }
        }

        void RegisterGlobal(string spelling, HostGlobalOption option)
        {
            if (IsHelp(spelling) || spelling is "--version" or "--output")
            {
                var property = option.PropertyName is null ? "" : $" ({option.PropertyName})";
                throw new PluginConfigurationException(
                    $"Framework option '{spelling}' conflicts with host global option '{option.Name}'{property}.");
            }
            strippedSegments.Add(spelling);
            options.TryAdd(spelling, option);
        }
    }

    private static void CheckOption(string name, string source, Dictionary<string, HostGlobalOption> globals)
    {
        if (globals.TryGetValue(name, out var global))
        {
            var spelling = string.Equals(name, global.Name, StringComparison.OrdinalIgnoreCase) ? global.Name : global.ShortName;
            throw Conflict($"Option conflict: '{spelling}' overlaps a host global option.", $"Host: {global.Name}", source);
        }
    }

    private void AddGroup(PluginGroup group, string source)
    {
        var node = Insert(group.Path, source, isLeaf: false);
        if (string.IsNullOrWhiteSpace(node.Summary)) node.Summary = group.Summary;
    }

    private CommandNode AddCommand(PluginCommand command, string source)
    {
        var node = Insert(command.Path, source, isLeaf: true);
        node.Summary = command.Summary;
        node.Command = command with { Path = node.Path, Parameters = (PluginParameter[])command.Parameters.Clone() };
        return node;
    }

    private CommandNode Insert(string[] path, string source, bool isLeaf)
    {
        var node = root;
        for (var i = 0; i < path.Length; i++)
        {
            var segment = path[i];
            if (IsHelp(segment) || (i == 0 && segment == "--version") || strippedSegments.Contains(segment))
            {
                throw new PluginConfigurationException(
                    $"Command path conflict: '{string.Join(' ', path)}' contains reserved segment '{segment}'.{Environment.NewLine}  {source}");
            }
            var leafHere = isLeaf && i == path.Length - 1;
            if (!node.Children.TryGetValue(segment, out var child))
            {
                child = new CommandNode(path[..(i + 1)]) { Source = source };
                node.Children.Add(segment, child);
            }
            else if (leafHere || child.Command != null)
            {
                var detail = leafHere && child.Command != null
                    ? "is registered more than once." : "is both a command and a group.";
                throw Conflict($"Command path conflict: '{string.Join(' ', child.Path)}' {detail}", child.Source, source);
            }
            node = child;
        }
        return node;
    }

    private static PluginConfigurationException Conflict(string message, string first, string second)
        => new($"{message}{Environment.NewLine}  {first}{Environment.NewLine}  {second}");

    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public bool ContainsPath(IReadOnlyList<string> path)
    {
        var node = root;
        for (int i = 0; i < path.Count; i++)
            if (!node.Children.TryGetValue(path[i], out node)) return false;
        return true;
    }

    public CommandRoute Route(string[] args)
    {
        var node = root;
        for (int i = 0; i < args.Length; i++)
        {
            if (IsHelp(args[i])) return new(this, CommandRouteKind.Help, node);
            if (node == root && args[i] == "--version") return new(this, CommandRouteKind.Version, root);
            if (!node.Children.TryGetValue(args[i], out var child))
                return new(this, CommandRouteKind.Unknown, node, args[i]);
            node = child;
            if (node.Command is null) continue;
            for (int j = i + 1; j < args.Length && args[j] != "--"; j++)
                if (IsHelp(args[j])) return new(this, CommandRouteKind.Help, node);
            return new(this, node.Plugin is null ? CommandRouteKind.Local : CommandRouteKind.Plugin, node);
        }
        return new(this, CommandRouteKind.Help, node);
    }

    private static bool IsHelp(string token) => token is "--help" or "-h" or "-?";

    public string RenderHelp(CommandRoute route) => PluginHelp.Render(route.Node, globals, outputHelp);

    public async Task<int> DispatchAsync(IServiceProvider services, CommandExecuteContext context,
        string[] args, CancellationToken token, Action? validateRequired)
    {
        using var admission = session?.EnterRun();
        return await DispatchRunAsync(services, context, args, token, validateRequired);
    }

    internal async Task<int> DispatchRunAsync(IServiceProvider services, CommandExecuteContext context,
        string[] args, CancellationToken token, Action? validateRequired)
    {
        var route = Route(args);
        switch (route.Kind)
        {
            case CommandRouteKind.Help:
                Console.WriteLine(RenderHelp(route));
                return 0;
            case CommandRouteKind.Version:
                if (Version.Length > 0) Console.WriteLine(Version);
                return 0;
            case CommandRouteKind.Unknown:
                throw new CommandNotFoundException(route.UnknownToken!, RenderHelp(route));
        }

        validateRequired?.Invoke();
        await using var borrowed = session?.BorrowCommandScope(services);
        using var chain = new PluginCallChain(services, scope: borrowed);
        if (route.Kind == CommandRouteKind.Plugin)
        {
            // The native ABI is synchronous. Let it observe cancellation and return its exit code.
            return await Task.Run(() => ExecutePlugin(route, chain, args, context.OutputFormat, token));
        }

        context.CommandName = string.Join(' ', route.Node.Path);
        context.Arguments = args;
        context.CommandDepth = route.Node.Path.Length;
        context.CancellationToken = token;
        return await route.LocalExecute!(services, context);
    }

    public int ExecutePlugin(CommandRoute route, string[] args, string outputFormat, CancellationToken token)
    {
        if (route.Tree != this || route.Kind != CommandRouteKind.Plugin)
            throw new ArgumentException("Execution requires a plugin command route from this application.", nameof(route));
        using var admission = session!.EnterRun();
        var scope = admission.CreateAsyncScope();
        try
        {
            using var chain = new PluginCallChain(scope.ServiceProvider);
            return ExecutePlugin(route, chain, args, outputFormat, token);
        }
        finally { scope.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    private int ExecutePlugin(CommandRoute route, PluginCallChain chain, string[] args, string outputFormat, CancellationToken token)
    {
        var plugin = route.Plugin!;
        try
        {
            if (!outputFormats.Contains(outputFormat, StringComparer.Ordinal))
                throw new ArgumentParseException($"Unknown output format '{outputFormat}'. Known formats: {string.Join(", ", outputFormats)}.");
            var request = new PluginRequest(plugin.Manifest.CatalogId, route.Node.Path, args, outputFormat);
            return session!.GetConnection(plugin).Execute(chain, request.ToUtf8(), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return 130; }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Plugin '{plugin.Manifest.Id}' ({plugin.ManifestPath}) command '{string.Join(' ', route.Node.Path)}': {ex.Message}");
            return 1;
        }
    }

    public ValueTask DisposeAsync() => session?.DisposeAsync() ?? ValueTask.CompletedTask;
}
