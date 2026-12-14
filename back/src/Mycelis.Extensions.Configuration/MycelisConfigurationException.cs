namespace Mycelis.Extensions.Configuration;

/// <summary>The configuration could not be read from the store (and there was no cache to fall back on).</summary>
public sealed class MycelisConfigurationException(string message, Exception? innerException = null) : Exception(message, innerException);
