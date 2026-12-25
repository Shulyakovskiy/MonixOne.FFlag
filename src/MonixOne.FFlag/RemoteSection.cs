using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MonixOne.FFlag;

internal interface IRemoteSection
{
    string Section { get; }
    string FlagKey { get; }
    FeatBitSectionStatus? Status { get; }
    void Initialize();
    IReadOnlyList<string> CompleteOnlineStartup();
    bool Reconcile(
        FlagEvaluation evaluation,
        bool configurationChanged,
        bool useLocal,
        DateTimeOffset? transportUpdate
    );
    void Notify();
}

internal sealed class RemoteSection<T> : IRemoteSection
    where T : class
{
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
    private OptionsRejection? _startupRejection;

    // Keep the accepted remote basis even when a deployment override hides a change.
    private string? _acceptedRemote;
    private bool _requiresRevalidation;
    private DateTimeOffset? _lastCached;
    private DateTimeOffset _lastRejection;
    private string? _lastRejectionCode;
    private int _suppressedRejections;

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
        if (_options is { Mode: FeatBitMode.Online, CacheDirectory: not null })
        {
            _cache = new RemoteDocumentCache(registration, _options, section, flagKey, typeof(T));
        }

        _initial = new Lazy<Snapshot>(LoadInitial);
    }

    public string Section { get; }
    public string FlagKey { get; }
    public T Value
    {
        get
        {
            if (Volatile.Read(ref _current) is { } current)
            {
                return current.Value;
            }

            if (_options.Mode != FeatBitMode.Online)
            {
                return _initial.Value.Value;
            }

            throw new InvalidOperationException(
                $"FeatBit options for '{Section}' (flag '{FlagKey}') are not initialized. "
                    + "Call and await InitializeFeatBitAsync before starting the host when options are read during startup validation or service construction."
            );
        }
    }

    public FeatBitSectionStatus? Status => Volatile.Read(ref _current)?.Status;

    public void Initialize() => _ = _initial.Value;

    public IReadOnlyList<string> CompleteOnlineStartup()
    {
        var rejection = _startupRejection
            ?? new OptionsRejection("Synchronize", "StartupTimeout", [new("StartupWait", Section)]);
        var fallbackFailures = Array.Empty<string>();
        if (_options.StartupFallback == FeatBitStartupFallback.CacheThenLocal)
        {
            try
            {
                Initialize();
                return [];
            }
            catch (OptionsValidationException error)
            {
                fallbackFailures = [.. error.Failures];
            }
        }

        LogRejection(
            rejection.Code,
            _clock.GetUtcNow(),
            rejection,
            inputChanged: true,
            startupFailed: true
        );
        return
        [
            .. rejection.Issues.Select(issue =>
                $"Initial FeatBit options for '{Section}' (flag '{FlagKey}') failed at '{rejection.Stage}' "
                + $"({rejection.Code}) within StartupWait {_options.StartupWait}: rule '{issue.Rule}', key '{issue.Key}'."
            ),
            .. fallbackFailures,
        ];
    }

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
            _log.LogError(
                new EventId(104, "OptionsSubscriberFailed"),
                new SafeRemoteException(error),
                "{Stage} failed for {ServiceKey} {Section} {FlagKey} at revision {Revision}. Subscriber {Rule}; the accepted snapshot remains active.",
                "NotifyOptions",
                _options.ServiceKey,
                Section,
                FlagKey,
                Status?.Revision,
                $"{listener.Method.DeclaringType?.FullName}.{listener.Method.Name}"
            );
        }
    }

    public bool Reconcile(
        FlagEvaluation evaluation,
        bool configurationChanged,
        bool useLocal,
        DateTimeOffset? transportUpdate
    )
    {
        var now = _clock.GetUtcNow();
        var current = Volatile.Read(ref _current);
        var previous = current?.Status;
        var next = current;
        var json = evaluation.Json;
        var errorCode = evaluation.ErrorCode;
        FeatBitOptionsSource? candidateSource = null;
        OptionsRejection? rejection = null;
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
                    || previous?.Source != source
                )
                {
                    candidateSource = source;
                    next = PrepareCandidate(current, json, source, now);
                    _acceptedRemote = json;
                    _requiresRevalidation = false;
                }
            }
            else if (
                previous is not null
                && (
                    configurationChanged
                    || (useLocal && previous.Source != FeatBitOptionsSource.Local)
                )
            )
            {
                var source = useLocal ? FeatBitOptionsSource.Local : previous.Source;
                var document = source == FeatBitOptionsSource.Local ? null : _acceptedRemote;
                candidateSource = source;
                next = PrepareCandidate(current, document, source, now);
            }
        }
        catch (OptionsRejection error)
        {
            _requiresRevalidation = true;
            rejection = error;
            errorCode = error.Code;
        }

        if (rejection is null && evaluation.IsConfigurationError)
        {
            rejection = new(
                "EvaluateFlag",
                errorCode!,
                [new(errorCode!, Section, evaluation.Error)]
            );
        }

        if (next is null)
        {
            if (rejection is not null)
            {
                _startupRejection = rejection;
                LogRejection(rejection.Code, now, rejection, candidateSource, evaluation);
            }

            return false;
        }

        _startupRejection = null;
        Publish(
            current,
            next with
            {
                Status = next.Status with
                {
                    CheckedUtc = now,
                    TransportUpdateUtc = transportUpdate ?? previous?.TransportUpdateUtc,
                    DegradedSinceUtc = errorCode is null ? null : previous?.DegradedSinceUtc ?? now,
                    ErrorCode = errorCode,
                },
            }
        );

        var changed = next.Status.Revision != previous?.Revision;
        if (errorCode is not null)
        {
            LogRejection(
                errorCode,
                now,
                rejection,
                candidateSource,
                evaluation,
                configurationChanged
                    || (
                        transportUpdate is not null
                        && transportUpdate != previous?.TransportUpdateUtc
                    )
            );
            if (previous?.DegradedSinceUtc is null)
            {
                RemoteMetrics.Fallback.Add(
                    1,
                    new KeyValuePair<string, object?>("section", Section)
                );
            }

            return changed;
        }

        if (previous?.DegradedSinceUtc is { } since)
        {
            _log.LogInformation(
                new EventId(103, "OptionsRecovered"),
                "Options recovered for {ServiceKey} {Section} {FlagKey} after {DurationMs} ms.",
                _options.ServiceKey,
                Section,
                FlagKey,
                (now - since).TotalMilliseconds
            );
            _lastRejectionCode = null;
            _suppressedRejections = 0;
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
                LogRejection(
                    "CacheWrite",
                    now,
                    new("WriteCache", "CacheWrite", [new("WriteCache", Section, error)])
                );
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
                    return PublishInitial(cached);
                }
            }
            catch (OptionsRejection error)
            {
                LogRejection(error.Code, now, error, FeatBitOptionsSource.DiskCache);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                LogRejection(
                    "CacheRead",
                    now,
                    new("ReadCache", "CacheRead", [new("ReadCache", Section, error)]),
                    FeatBitOptionsSource.DiskCache
                );
            }
        }

        try
        {
            var local = PrepareCandidate(null, null, FeatBitOptionsSource.Local, now);
            return PublishInitial(local);
        }
        catch (OptionsRejection error)
        {
            LogRejection(
                error.Code,
                now,
                error,
                FeatBitOptionsSource.Local,
                inputChanged: true,
                startupFailed: true
            );
            throw new OptionsValidationException(
                Section,
                typeof(T),
                error.Issues.Select(issue =>
                    $"Initial options for '{Section}' and flag '{FlagKey}' failed at '{error.Stage}': rule '{issue.Rule}', key '{issue.Key}'."
                )
            );
        }
    }

    private Snapshot PublishInitial(Snapshot snapshot)
    {
        if (_options.Mode == FeatBitMode.Online)
        {
            snapshot = snapshot with
            {
                Status = snapshot.Status with
                {
                    ErrorCode = _startupRejection?.Code ?? "StartupTimeout",
                },
            };
            _startupRejection = null;
        }

        Publish(null, snapshot);
        return snapshot;
    }

    private Snapshot PrepareCandidate(
        Snapshot? current,
        string? json,
        FeatBitOptionsSource source,
        DateTimeOffset now
    )
    {
        var stage = json is null ? "BindLocal" : "ReadJson";
        T value;
        JsonNode document;
        IReadOnlyDictionary<string, PublishedValue> configuration;
        try
        {
            if (json is null)
            {
                using var bootstrap = _configuration.ReadLocal();
                value = Activator.CreateInstance<T>();
                bootstrap.GetSection(Section).Bind(value);
            }
            else
            {
                value = OptionsDocument.Read<T>(json);
            }

            stage = "ApplyOverrides";
            using var overrides = _configuration.ReadOverrides();
            value = OptionsDocument.ApplyOverrides(value, overrides.GetSection(Section));

            stage = "ConfigureOptions";
            var factory = new CandidateOptionsFactory(
                value,
                _services.GetServices<IConfigureOptions<T>>(),
                _services.GetServices<IPostConfigureOptions<T>>()
            );
            value = factory.Create(Microsoft.Extensions.Options.Options.DefaultName);

            stage = "Validate";
            Validate(value);

            stage = "SerializeOptions";
            document = JsonSerializer.SerializeToNode(value, OptionsDocument.Serializer)!;
            if (current is not null && JsonNode.DeepEquals(current.Document, document))
            {
                return current with { Status = current.Status with { Source = source } };
            }

            stage = "FlattenOptions";
            configuration = OptionsDocument.Flatten<T>(Section, document);
        }
        catch (Exception error) when (error is not (OptionsRejection or OutOfMemoryException))
        {
            var code =
                stage == "Validate" ? "ValidationFailed"
                : error is JsonException ? "InvalidJsonOrContract"
                : error is InvalidOperationException ? "OptionsConfigurationFailed"
                : "CandidateFailed";
            var jsonError = error as JsonException;
            var key = jsonError?.Path ?? (stage == "ReadJson" ? "$" : Section);
            var detail = jsonError?.LineNumber is { } line
                ? $"JSON line {line}, byte {jsonError.BytePositionInLine} (zero-based)."
                : null;
            var rule = code;
            if (stage == "ConfigureOptions" && error.TargetSite is { } method)
            {
                rule = $"{method.DeclaringType?.FullName}.{method.Name}";
            }

            throw new OptionsRejection(stage, code, [new(rule, key, error, detail)]);
        }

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
        return new Snapshot(
            value,
            document,
            configuration,
            status with
            {
                Source = source,
                Revision = status.Revision + 1,
                AcceptedUtc = now,
            }
        );
    }

    private void Validate(T value)
    {
        List<OptionsIssue>? issues = null;
        foreach (var validator in _services.GetServices<IValidateOptions<T>>())
        {
            var (rule, key) = validator switch
            {
                NamedOptionsRule<T> named => (
                    named.Rule,
                    ConfigurationPath.Combine(Section, named.ConfigurationKey)
                ),
                ValidateOptions<T> predicate => (
                    $"{predicate.Validation.Method.DeclaringType?.FullName}.{predicate.Validation.Method.Name}",
                    Section
                ),
                _ => (validator.GetType().FullName ?? validator.GetType().Name, Section),
            };

            try
            {
                var result = validator.Validate(
                    Microsoft.Extensions.Options.Options.DefaultName,
                    value
                );
                if (result.Failed)
                {
                    var detail = validator is NamedOptionsRule<T> or ITrustedOptionsValidator<T>
                        ? result.FailureMessage
                        : null;
                    (issues ??= []).Add(new(rule, key, Detail: detail));
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                (issues ??= []).Add(new(rule, key, error));
                break;
            }
        }

        if (issues is not null)
        {
            throw new OptionsRejection("Validate", "ValidationFailed", issues);
        }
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

    private void LogRejection(
        string code,
        DateTimeOffset now,
        OptionsRejection? rejection,
        FeatBitOptionsSource? candidateSource = null,
        FlagEvaluation evaluation = default,
        bool inputChanged = false,
        bool startupFailed = false
    )
    {
        if (
            !inputChanged
            && code == _lastRejectionCode
            && now - _lastRejection < _options.WarningInterval
        )
        {
            _suppressedRejections++;
            return;
        }

        var status = Status;
        RemoteMetrics.Rejected.Add(1, new KeyValuePair<string, object?>("section", Section));
        foreach (var issue in rejection?.Issues ?? [new(code, Section)])
        {
            _log.Log(
                rejection is null ? LogLevel.Warning : LogLevel.Error,
                startupFailed
                    ? new EventId(105, "InvalidStartupOptions")
                    : new EventId(102, "OptionsRejected"),
                issue.Error is { } error ? new SafeRemoteException(error) : null,
                "{Mode} options for {ServiceKey} {Section} flag {FlagKey}: {Stage} rejected {ConfigurationKey} by {Rule} ({ErrorCode}). Details: {FailureDetail}. Candidate source {CandidateSource}, FeatBit evaluation {EvaluationKind}, variation {VariationId}. Active source {Source}, revision {Revision}, accepted at {LastAcceptedUtc}. Refresh interval {RetryIn}; suppressed {Suppressed}.",
                _options.Mode,
                _options.ServiceKey,
                Section,
                FlagKey,
                rejection?.Stage ?? "EvaluateFlag",
                issue.Key,
                issue.Rule,
                code,
                issue.Detail,
                candidateSource,
                evaluation.Kind,
                evaluation.VariationId,
                status?.Source,
                status?.Revision,
                status?.AcceptedUtc,
                !startupFailed && _options.Mode == FeatBitMode.Online
                    ? _options.RefreshInterval
                    : (TimeSpan?)null,
                _suppressedRejections
            );
        }

        _lastRejectionCode = code;
        _lastRejection = now;
        _suppressedRejections = 0;
    }

    private sealed record Snapshot(
        T Value,
        JsonNode Document,
        IReadOnlyDictionary<string, PublishedValue> Configuration,
        FeatBitSectionStatus Status
    );

    private sealed class CandidateOptionsFactory(
        T candidate,
        IEnumerable<IConfigureOptions<T>> configure,
        IEnumerable<IPostConfigureOptions<T>> postConfigure
    ) : OptionsFactory<T>(configure, postConfigure)
    {
        protected override T CreateInstance(string name) => candidate;
    }
}
