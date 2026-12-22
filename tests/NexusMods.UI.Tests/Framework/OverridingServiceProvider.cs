namespace NexusMods.UI.Tests.Framework;

/// <summary>
/// The services of the app, with some of them replaced.
/// </summary>
public class OverridingServiceProvider(IServiceProvider inner) : IServiceProvider
{
    private readonly Dictionary<Type, object> _overrides = new();

    public OverridingServiceProvider With<T>(T service) where T : notnull
    {
        _overrides[typeof(T)] = service;
        return this;
    }

    public object? GetService(Type serviceType) => _overrides.TryGetValue(serviceType, out var service) ? service : inner.GetService(serviceType);
}
