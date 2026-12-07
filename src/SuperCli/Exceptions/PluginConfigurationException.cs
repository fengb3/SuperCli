namespace SuperCli.Exceptions;

public class PluginConfigurationException(string message, Exception? innerException = null)
    : Exception(message, innerException);
