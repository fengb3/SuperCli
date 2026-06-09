namespace SuperCli;

[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public class CommandAttribute(string Name) : Attribute;