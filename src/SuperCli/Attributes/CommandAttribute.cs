namespace SuperCli.Attributes;

[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public class CommandAttribute : Attribute
{
    // The source generator reads the command name from the constructor argument in metadata.
    public CommandAttribute(string Name) { }
}
