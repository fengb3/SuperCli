using SuperCli;
using SuperCli.Attributes;

namespace SuperCli.Demo;

/// <summary>
/// A port exposed by a server. Marked <c>[Output]</c> so the source generator produces
/// reflection-free JSON / Markdown serializers for it (Native AOT compatible).
/// </summary>
[Output]
public class PortInfo
{
    public int Number { get; set; }
    public string Protocol { get; set; } = "";
}

/// <summary>Service lifecycle status (exercises enum-typed properties and collections).</summary>
public enum ServiceStatus
{
    Active,
    Disabled
}

/// <summary>
/// Exercises the harder serialization shapes: a nullable value-type scalar (<see cref="Retries"/>),
/// a scalar-element collection (<see cref="Tags"/>), an array of scalars (<see cref="Codes"/>),
/// an array of <c>[Output]</c> objects (<see cref="Ports"/>), and an enum collection (<see cref="Labels"/>).
/// </summary>
[Output]
public class ServiceInfo
{
    public string Name { get; set; } = "";
    public int? Retries { get; set; }
    public List<string> Tags { get; set; } = new();
    public int[] Codes { get; set; } = [];
    public PortInfo[] Ports { get; set; } = [];
    public List<ServiceStatus> Labels { get; set; } = new();
}

/// <summary>
/// A server record. Demonstrates a nested <c>[Output]</c> property (<see cref="PrimaryPort"/>)
/// and a collection of <c>[Output]</c> types (<see cref="Ports"/>) — both handled by the
/// serialization closure without reflection.
/// </summary>
[Output]
public class ServerInfo
{
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public PortInfo PrimaryPort { get; set; } = new();
    public List<PortInfo> Ports { get; set; } = new();
}

/// <summary>
/// Demonstrates structured output via the framework's IOutputFormatter.
/// Run with "server list" (default json) or "server list --output markdown".
/// </summary>
[Command("server")]
internal partial class ServerCommand
{
    private readonly IOutputFormatter _formatter;

    public ServerCommand(IOutputFormatter formatter)
    {
        _formatter = formatter;
    }

    /// <summary>
    /// Lists sample servers serialized in the active --output format.
    /// </summary>
    /// <example>server list --output markdown</example>
    [Command("list")]
    public void List()
    {
        var servers = new List<ServerInfo>
        {
            new()
            {
                Name = "web-01",
                Host = "10.0.0.1",
                PrimaryPort = new() { Number = 443, Protocol = "https" },
                Ports = new()
                {
                    new() { Number = 443, Protocol = "https" },
                    new() { Number = 80, Protocol = "http" },
                },
            },
            new()
            {
                Name = "db-01",
                Host = "10.0.0.2",
                PrimaryPort = new() { Number = 5432, Protocol = "postgres" },
                Ports = new() { new() { Number = 5432, Protocol = "postgres" } },
            },
        };

        Console.WriteLine(_formatter.Serialize(servers));
    }

    /// <summary>
    /// Shows a single port, serialized in the active --output format. Demonstrates
    /// method-parameter injection of IOutputFormatter (alternative to constructor injection).
    /// </summary>
    /// <example>server port --output markdown</example>
    [Command("port")]
    public void Port(IOutputFormatter formatter)
    {
        var port = new PortInfo { Number = 8080, Protocol = "http" };
        Console.WriteLine(formatter.Serialize(port));
    }

    /// <summary>
    /// Lists services with tricky serialization shapes (nullable scalars, scalar collections,
    /// arrays, enum collections) — exercises the source-generated JSON/Markdown writers.
    /// </summary>
    /// <example>server services --output json</example>
    [Command("services")]
    public void Services()
    {
        var services = new List<ServiceInfo>
        {
            new()
            {
                Name = "api",
                Retries = 3,
                Tags = new() { "v2", "stable" },
                Codes = new[] { 200, 404, 500 },
                Ports = new[] { new PortInfo { Number = 8080, Protocol = "http" } },
                Labels = new() { ServiceStatus.Active },
            },
            new()
            {
                Name = "worker",
                Retries = null,
                Tags = new(),
                Codes = new[] { 1, 2 },
                Ports = Array.Empty<PortInfo>(),
                Labels = new() { ServiceStatus.Disabled, ServiceStatus.Active },
            },
        };

        Console.WriteLine(_formatter.Serialize(services));
    }
}
