namespace SuperCli.Demo.Contracts;

public interface IPluginGreeting
{
    string Greet(string name);
}

public interface IHostInfo
{
    string Name { get; }
}
