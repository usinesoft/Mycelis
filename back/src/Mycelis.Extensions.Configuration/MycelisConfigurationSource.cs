using Microsoft.Extensions.Configuration;

namespace Mycelis.Extensions.Configuration;

/// <summary>A configuration source reading collections of the Mycelis configuration store.</summary>
public sealed class MycelisConfigurationSource(MycelisConfigurationOptions options) : IConfigurationSource
{
    public MycelisConfigurationOptions Options { get; } = options ?? throw new ArgumentNullException(nameof(options));

    public IConfigurationProvider Build(IConfigurationBuilder builder) => new MycelisConfigurationProvider(Options);
}
