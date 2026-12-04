namespace SuperCli.Plugins;

public sealed record HostCommandCatalog(string Description, string Version, HostGlobalOption[] GlobalOptions,
    PluginGroup[] Groups, HostCommand[] Commands);

public sealed record HostGlobalOption(string Name, string? ShortName, string Help);

public sealed record HostCommand(PluginCommand Command, string MethodName,
    Func<IServiceProvider, CommandExecuteContext, Task<int>> Execute);

public sealed record PluginGroup(string[] Path, string Summary);

public sealed record PluginCommand(string[] Path, string Summary, string Example, PluginParameter[] Parameters);

public sealed record PluginParameter(string Name, string Kind, string Type, bool Required, bool IsFlag,
    string? ShortName, string? Default, string Description);
