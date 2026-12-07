namespace SuperCli.Plugins;

public sealed record HostCommandCatalog(string Description, string Version, HostGlobalOption[] GlobalOptions,
    PluginGroup[] Groups, HostCommand[] Commands);

public sealed record HostGlobalOption(string Name, string? ShortName, string Help)
{
    public string? PropertyName { get; init; }
}

public sealed record HostCommand(PluginCommand Command, string MethodName,
    Func<IServiceProvider, CommandExecuteContext, Task<int>> Execute);
