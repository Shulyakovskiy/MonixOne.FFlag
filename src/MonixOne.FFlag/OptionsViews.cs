using Microsoft.Extensions.Options;

namespace MonixOne.FFlag;

internal sealed class RemoteOptionsView<T>(RemoteSection<T> section, OptionsMonitor<T> named)
    : IOptions<T>,
        IOptionsMonitor<T>
    where T : class
{
    public T Value => section.Value;
    public T CurrentValue => Value;

    public T Get(string? name) => string.IsNullOrEmpty(name) ? Value : named.Get(name);

    public IDisposable OnChange(Action<T, string?> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        var subscription = section.Subscribe(listener);
        var namedSubscription = named.OnChange(
            (value, name) => section.Notify(listener, value, name)
        );
        return new OptionsSubscription(() =>
        {
            subscription.Dispose();
            namedSubscription?.Dispose();
        });
    }
}

internal sealed class RemoteOptionsSnapshot<T>(RemoteSection<T> section, IOptionsFactory<T> factory)
    : IOptionsSnapshot<T>
    where T : class
{
    private readonly Lazy<T> _default = new(() => section.Value);
    private readonly OptionsManager<T> _named = new(factory);

    public T Value => _default.Value;

    public T Get(string? name) => string.IsNullOrEmpty(name) ? Value : _named.Get(name);
}

internal sealed class OptionsSubscription(Action dispose) : IDisposable
{
    private Action? _dispose = dispose;

    public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
}
