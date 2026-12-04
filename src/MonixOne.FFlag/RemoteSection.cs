using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MonixOne.FFlag;

internal interface IRemoteSection
{
    string FlagKey { get; }
    FeatBitSectionStatus? Status { get; }
    void Initialize();
    bool Reconcile(
        string? json,
        string? deliveryError,
        bool configurationChanged,
        bool useLocal,
        DateTimeOffset? transportUpdate
    );
    void Notify();
}

internal sealed class RemoteSection<T> : IRemoteSection
    where T : class
{
    // ValidateOnStart can resolve the monitor before the hosted service starts.
    private readonly Lazy<Snapshot> _initial;
    private readonly IServiceProvider _services;
    private readonly PublishedConfiguration _configuration;
    private readonly FeatBitOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger _log;
    private readonly RemoteDocumentCache? _cache;
    private readonly object _listenerGate = new();
    private Action<T, string?>[] _listeners = [];
    private Snapshot? _current;

    // Keep the accepted remote basis even when a deployment override hides a change.
    private string? _acceptedRemote;
    private bool _requiresRevalidation;
    private DateTimeOffset? _lastCached;
    private DateTimeOffset _lastWarning;
    private string? _lastWarningCode;
    private int _suppressedWarnings;

    public RemoteSection(
        IServiceProvider services,
        FeatBitRemoteConfigurationBuilder registration,
        string section,
        string flagKey
    )
    {
        _services = services;
        _configuration = registration.Configuration;
        _options = services.GetRequiredService<LaunchSettings>().Package;
        _clock = services.GetRequiredService<TimeProvider>();
        _log = services.GetRequiredService<ILoggerFactory>().CreateLogger("MonixOne.FFlag");
        Section = section;
        FlagKey = flagKey;
        if (_options.Mode == FeatBitMode.Online && _options.CacheDirectory is not null)
        {
            _cache = new RemoteDocumentCache(registration, _options, section, flagKey, typeof(T));
        }

        _initial = new Lazy<Snapshot>(LoadInitial);
    }

    public string Section { get; }
    public string FlagKey { get; }
    public T Value => (Volatile.Read(ref _current) ?? _initial.Value).Value;
    public FeatBitSectionStatus? Status => Volatile.Read(ref _current)?.Status;

    public void Initialize() => _ = _initial.Value;

    public IDisposable Subscribe(Action<T, string?> listener)
    {
        lock (_listenerGate)
        {
            Volatile.Write(ref _listeners, [.. _listeners, listener]);
        }

        return new OptionsSubscription(() =>
        {
            lock (_listenerGate)
            {
                var index = Array.IndexOf(_listeners, listener);
                if (index >= 0)
                {
                    Volatile.Write(
                        ref _listeners,
                        [.. _listeners[..index], .. _listeners[(index + 1)..]]
                    );
                }
            }
        });
    }

    public void Notify()
    {
        var current = Value;
        foreach (var listener in Volatile.Read(ref _listeners))
        {
            Notify(listener, current, Microsoft.Extensions.Options.Options.DefaultName);
        }
    }

    public void Notify(Action<T, string?> listener, T value, string? name)
    {
        try
        {
            listener(value, name);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _log.LogWarning(
                new EventId(104, "OptionsSubscriberFailed"),
                new SafeRemoteException(error),
                "Options subscriber failed for {Section}; the accepted snapshot remains active.",
                Section
            );
        }
    }

    public bool Reconcile(
        string? json,
        string? deliveryError,
        bool configurationChanged,
        bool useLocal,
        DateTimeOffset? transportUpdate
    )
    {
        var now = _clock.GetUtcNow();
        var current = Volatile.Read(ref _current)!;
        var previous = current.Status;
        var next = current;
        var errorCode = deliveryError;
        Exception? failure = null;
        try
        {
            if (json is not null)
            {
                var source =
                    _options.Mode == FeatBitMode.Offline
                        ? FeatBitOptionsSource.OfflineBootstrap
                        : FeatBitOptionsSource.FeatBit;
                if (
                    json != _acceptedRemote
                    || configurationChanged
                    || _requiresRevalidation
                    || previous.Source != source
                )
                {
                    next = PrepareCandidate(current, json, source, now);
                    _acceptedRemote = json;
                    _requiresRevalidation = false;
                }
            }
            else if (
                configurationChanged || (useLocal && previous.Source != FeatBitOptionsSource.Local)
            )
            {
                var source = useLocal ? FeatBitOptionsSource.Local : previous.Source;
                var document = source == FeatBitOptionsSource.Local ? null : _acceptedRemote;
                next = PrepareCandidate(current, document, source, now);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _requiresRevalidation = true;
            failure = error;
            errorCode = error switch
            {
                JsonException => "InvalidJsonOrContract",
                OptionsValidationException => "ValidationFailed",
                InvalidOperationException => "OptionsConfigurationFailed",
                _ => "CandidateFailed",
            };
        }

        Publish(
            current,
            next with
            {
                Status = next.Status with
                {
                    CheckedUtc = now,
                    TransportUpdateUtc = transportUpdate ?? previous.TransportUpdateUtc,
                    DegradedSinceUtc = errorCode is null ? null : previous.DegradedSinceUtc ?? now,
                    ErrorCode = errorCode,
                },
            }
        );

        var changed = next.Status.Revision != previous.Revision;
        if (errorCode is not null)
        {
            Warn(errorCode, now, failure);
            if (previous.DegradedSinceUtc is null)
            {
                RemoteMetrics.Fallback.Add(
                    1,
                    new KeyValuePair<string, object?>("section", Section)
                );
            }

            return changed;
        }

        if (previous.DegradedSinceUtc is { } since)
        {
            _log.LogInformation(
                new EventId(103, "OptionsRecovered"),
                "Options recovered for {ServiceKey} {Section} {FlagKey} after {DurationMs} ms.",
                _options.ServiceKey,
                Section,
                FlagKey,
                (now - since).TotalMilliseconds
            );
            _lastWarningCode = null;
            _suppressedWarnings = 0;
        }
        else if (!changed && _options.LogUnchanged)
        {
            _log.LogDebug("Options unchanged for {Section} {FlagKey}.", Section, FlagKey);
        }

        if (
            _cache is not null
            && json is not null
            && transportUpdate is { } confirmed
            && confirmed != _lastCached
        )
        {
            _lastCached = confirmed;
            try
            {
                _cache.Write(json, confirmed);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Warn("CacheWrite", now, error);
            }
        }

        return changed;
    }

    private Snapshot LoadInitial()
    {
        var now = _clock.GetUtcNow();
        if (_cache is not null)
        {
            try
            {
                var json = _cache.Read(now);
                if (json is not null)
                {
                    var cached = PrepareCandidate(null, json, FeatBitOptionsSource.DiskCache, now);
                    _acceptedRemote = json;
                    Publish(null, cached);
                    return cached;
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Warn("CacheRead", now, error);
            }
        }

        try
        {
            var local = PrepareCandidate(null, null, FeatBitOptionsSource.Local, now);
            Publish(null, local);
            return local;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _log.LogError(
                new EventId(105, "InvalidStartupOptions"),
                new SafeRemoteException(error),
                "Cannot start with section {Section} and flag {FlagKey}; configure a valid local fallback.",
                Section,
                FlagKey
            );
            throw new OptionsValidationException(
                Section,
                typeof(T),
                [
                    $"Invalid initial options in section '{Section}'. Configure a valid local fallback for '{FlagKey}' ({error.GetType().Name}).",
                ]
            );
        }
    }

    private T CreateOptions(string? json)
    {
        using var overrides = _configuration.ReadOverrides();
        var overrideSection = overrides.GetSection(Section);
        if (json is not null)
        {
            return OptionsDocument.Read<T>(json, overrideSection);
        }

        using var bootstrap = _configuration.ReadLocal();
        var local = Activator.CreateInstance<T>();
        bootstrap.GetSection(Section).Bind(local);
        return OptionsDocument.ApplyOverrides(local, overrideSection);
    }

    private Snapshot PrepareCandidate(
        Snapshot? current,
        string? json,
        FeatBitOptionsSource source,
        DateTimeOffset now
    )
    {
        var factory = new CandidateOptionsFactory(
            CreateOptions(json),
            _services.GetServices<IConfigureOptions<T>>(),
            _services.GetServices<IPostConfigureOptions<T>>(),
            _services.GetServices<IValidateOptions<T>>()
        );
        var value = factory.Create(Microsoft.Extensions.Options.Options.DefaultName);
        var document = JsonSerializer.SerializeToNode(value, OptionsDocument.Serializer)!;
        var status = current?.Status
            ?? new FeatBitSectionStatus(
                Section,
                FlagKey,
                source,
                0,
                now,
                null,
                null,
                _options.Mode == FeatBitMode.LocalOnly ? null : now,
                null
            );
        if (current is not null && JsonNode.DeepEquals(current.Document, document))
        {
            return current with { Status = status with { Source = source } };
        }

        return new Snapshot(
            value,
            document,
            OptionsDocument.Flatten(Section, document),
            status with
            {
                Source = source,
                Revision = status.Revision + 1,
                AcceptedUtc = now,
            }
        );
    }

    private void Publish(Snapshot? current, Snapshot next)
    {
        var status = next.Status;
        var changed = status.Revision != current?.Status.Revision;
        if (changed)
        {
            _configuration.Publish(Section, next.Configuration);
        }

        Volatile.Write(ref _current, next);
        if (changed)
        {
            RemoteMetrics.Accepted.Add(1, new KeyValuePair<string, object?>("section", Section));
        }

        if (changed || status.Source != current?.Status.Source)
        {
            _log.LogInformation(
                new EventId(101, "OptionsAccepted"),
                "{Mode} options for {ServiceKey} {Section} {FlagKey} use {Source} at revision {Revision}.",
                _options.Mode,
                _options.ServiceKey,
                Section,
                FlagKey,
                status.Source,
                status.Revision
            );
        }
    }

    private void Warn(string code, DateTimeOffset now, Exception? error = null)
    {
        if (code == _lastWarningCode && now - _lastWarning < _options.WarningInterval)
        {
            _suppressedWarnings++;
            return;
        }

        var status = Status;
        RemoteMetrics.Rejected.Add(1, new KeyValuePair<string, object?>("section", Section));
        _log.LogWarning(
            new EventId(102, "OptionsRejected"),
            error is null ? null : new SafeRemoteException(error),
            "{Mode} options for {ServiceKey} {Section} {FlagKey} encountered {ErrorCode}; retained {Source} revision {Revision} from {LastAcceptedUtc}. Retry on the next signal or in {RetryIn}; suppressed {Suppressed}.",
            _options.Mode,
            _options.ServiceKey,
            Section,
            FlagKey,
            code,
            status?.Source,
            status?.Revision,
            status?.AcceptedUtc,
            _options.RefreshInterval,
            _suppressedWarnings
        );
        _lastWarningCode = code;
        _lastWarning = now;
        _suppressedWarnings = 0;
    }

    private sealed record Snapshot(
        T Value,
        JsonNode Document,
        IReadOnlyDictionary<string, string?> Configuration,
        FeatBitSectionStatus Status
    );

    private sealed class CandidateOptionsFactory(
        T candidate,
        IEnumerable<IConfigureOptions<T>> configure,
        IEnumerable<IPostConfigureOptions<T>> postConfigure,
        IEnumerable<IValidateOptions<T>> validate
    ) : OptionsFactory<T>(configure, postConfigure, validate)
    {
        protected override T CreateInstance(string name) => candidate;
    }
}
