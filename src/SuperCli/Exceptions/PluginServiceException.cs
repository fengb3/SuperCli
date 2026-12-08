namespace SuperCli.Exceptions;

/// <summary>A remote service reported an error while handling a request.</summary>
public sealed class PluginServiceException(string pluginId, string contractId, string member, string reason)
    : Exception($"Plugin '{pluginId}' failed in '{contractId}.{member}'. {reason}")
{
    public string PluginId { get; } = pluginId;
    public string ContractId { get; } = contractId;
    public string Member { get; } = member;
    public string Reason { get; } = reason;
}
