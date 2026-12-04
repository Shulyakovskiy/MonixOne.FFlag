using System.Collections.Immutable;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Primitives;

namespace MonixOne.FFlag;

internal sealed class PublishedConfiguration(
    IConfigurationManager host,
    IReadOnlyList<IConfiguration> additionalOverrides
) : ConfigurationProvider, IConfigurationSource
{
    private ImmutableDictionary<string, IReadOnlyDictionary<string, string?>> _sections =
        ImmutableDictionary.Create<string, IReadOnlyDictionary<string, string?>>(
            StringComparer.OrdinalIgnoreCase
        );
    private int _publishingThread;

    private IEnumerable<IConfigurationProvider> HostProviders =>
        ((IConfigurationRoot)host).Providers.Where(provider => provider != this);

    IConfigurationProvider IConfigurationSource.Build(IConfigurationBuilder builder) => this;

    public ConfigurationRoot ReadBootstrap() =>
        new([.. HostProviders.Select(provider => new ProviderView(provider))]);

    public ConfigurationRoot ReadLocal() =>
        new([
            .. HostProviders
                .Where(provider =>
                    provider
                        is not EnvironmentVariablesConfigurationProvider
                            and not CommandLineConfigurationProvider
                )
                .Select(provider => new ProviderView(provider)),
        ]);

    public ConfigurationRoot ReadOverrides()
    {
        var providers = HostProviders.ToArray();
        return new ConfigurationRoot([
            .. providers
                .OfType<EnvironmentVariablesConfigurationProvider>()
                .Select(provider => new ProviderView(provider)),
            .. providers
                .OfType<CommandLineConfigurationProvider>()
                .Select(provider => new ProviderView(provider)),
            .. additionalOverrides.Select(configuration => new ChainedConfigurationProvider(
                new ChainedConfigurationSource { Configuration = configuration }
            )),
        ]);
    }

    public IEnumerable<IDisposable> Watch(Action changed)
    {
        yield return ChangeToken.OnChange(host.GetReloadToken, () =>
        {
            if (Volatile.Read(ref _publishingThread) != Environment.CurrentManagedThreadId)
            {
                changed();
            }
        });
        foreach (var configuration in additionalOverrides)
        {
            yield return ChangeToken.OnChange(configuration.GetReloadToken, changed);
        }
    }

    public bool IsLastProvider() => ((IConfigurationRoot)host).Providers.LastOrDefault() == this;

    public void Publish(string sectionName, IReadOnlyDictionary<string, string?> values) =>
        ImmutableInterlocked.AddOrUpdate(ref _sections, sectionName, values, (_, _) => values);

    public void Notify()
    {
        Volatile.Write(ref _publishingThread, Environment.CurrentManagedThreadId);
        try
        {
            OnReload();
        }
        finally
        {
            Volatile.Write(ref _publishingThread, 0);
        }
    }

    public override bool TryGet(string key, out string? value)
    {
        foreach (var (section, values) in Volatile.Read(ref _sections))
        {
            if (IsWithin(key, section))
            {
                values.TryGetValue(key, out value);
                return true; // Mask missing descendants from all lower-priority providers.
            }
        }

        value = null;
        return false;
    }

    public override void Set(string key, string? value) { }

    public override IEnumerable<string> GetChildKeys(
        IEnumerable<string> earlierKeys,
        string? parentPath
    )
    {
        var prefix = parentPath is null ? "" : parentPath + ConfigurationPath.KeyDelimiter;
        var sections = Volatile.Read(ref _sections);
        if (parentPath is not null && sections.Keys.Any(section => IsWithin(parentPath, section)))
        {
            earlierKeys = [];
        }

        return earlierKeys
            .Concat(
                sections
                    .Values.SelectMany(static values => values.Keys)
                    .Where(key =>
                        key.Length > prefix.Length
                        && key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    )
                    .Select(key => key[prefix.Length..].Split(ConfigurationPath.KeyDelimiter, 2)[0])
            )
            .OrderBy(static key => key, ConfigurationKeyComparer.Instance);
    }

    private static bool IsWithin(string key, string section) =>
        key.Equals(section, StringComparison.OrdinalIgnoreCase)
        || key.StartsWith(
            section + ConfigurationPath.KeyDelimiter,
            StringComparison.OrdinalIgnoreCase
        );

    // ConfigurationRoot owns the views. The host still owns and reloads the wrapped providers.
    private sealed class ProviderView(IConfigurationProvider provider) : ConfigurationProvider
    {
        public override bool TryGet(string key, out string? value) =>
            provider.TryGet(key, out value);

        public override IEnumerable<string> GetChildKeys(
            IEnumerable<string> earlierKeys,
            string? parentPath
        ) => provider.GetChildKeys(earlierKeys, parentPath);
    }
}
