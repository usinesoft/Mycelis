using Mycelis.Extensions.Configuration;

// In the namespace of the other providers' extensions (AddJsonFile…), so no extra using is needed.
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.Configuration;

public static class MycelisConfigurationExtensions
{
    /// <summary>Adds collections of the Mycelis configuration store, configured by <paramref name="configure"/>.</summary>
    public static IConfigurationBuilder AddMycelis(this IConfigurationBuilder builder, Action<MycelisConfigurationOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new MycelisConfigurationOptions();
        configure(options);
        return builder.Add(new MycelisConfigurationSource(options));
    }

    /// <summary>
    /// Adds collections of the Mycelis configuration store, with options read from <paramref name="section"/> (see
    /// <see cref="MycelisConfigurationOptions.Bind"/>), e.g. the <c>Mycelis</c> section of a configuration built from
    /// the local sources first.
    /// </summary>
    public static IConfigurationBuilder AddMycelis(this IConfigurationBuilder builder, IConfiguration section, Action<MycelisConfigurationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(section);
        return builder.AddMycelis(options =>
        {
            options.Bind(section);
            configure?.Invoke(options);
        });
    }

    /// <summary>Adds <paramref name="collections"/> of the Mycelis configuration store reached through <paramref name="endpoints"/>.</summary>
    public static IConfigurationBuilder AddMycelis(
        this IConfigurationBuilder builder, IEnumerable<string> endpoints, IEnumerable<string> collections, bool optional = false, TimeSpan reloadInterval = default)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(collections);
        return builder.AddMycelis(options =>
        {
            foreach (var endpoint in endpoints)
            {
                options.Endpoints.Add(endpoint);
            }

            foreach (var collection in collections)
            {
                options.Collections.Add(collection);
            }

            options.Optional = optional;
            options.ReloadInterval = reloadInterval;
        });
    }
}
