using System.Threading.Channels;
using FeatBit.Sdk.Server;
using FeatBit.Sdk.Server.DataSynchronizer;
using FeatBit.Sdk.Server.Evaluation;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MonixOne.FFlag;

internal readonly record struct FlagEvaluation(
    string? Json,
    string? ErrorCode,
    ReasonKind? Kind = null,
    string? VariationId = null,
    Exception? Error = null
)
{
    public bool IsConfigurationError =>
        ErrorCode
            is "FlagNotFound"
                or "WrongType"
                or "Error"
                or "MissingDocument"
                or "EvaluationFailed";
}

internal sealed class RemoteOptionsWorker(
    IServiceProvider services,
    FeatBitRemoteConfigurationBuilder registration,
    LaunchSettings launch,
    IEnumerable<IRemoteSection> sections,
    TimeProvider clock,
    ILoggerFactory logging
) : IHostedLifecycleService, IDisposable, IAsyncDisposable
{
    private readonly FeatBitOptions _options = launch.Package;
    private readonly IRemoteSection[] _sections = [.. sections];
    private readonly ILogger _log = logging.CreateLogger("MonixOne.FFlag");
    private readonly CancellationTokenSource _stop = new();
    private readonly object _startGate = new();
    private readonly object _reconcileGate = new();
    private readonly TaskCompletionSource _initialReconciliation = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    // SDK, reload and timer callbacks wake one serialized reconciliation loop.
    private readonly Channel<bool> _signals = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropWrite,
        }
    );
    private IFbClient? _client;
    private Task? _start;
    private Task? _run;
    private int _configurationChanged;

    // A cached SDK evaluation never advances this transport watermark.
    private long _transportTicks;
    private int _disposed;
    private DateTimeOffset? _unavailableSince;

    public IFbClient? Client => Volatile.Read(ref _client);

    public Task StartingAsync(CancellationToken cancellationToken) => StartAsync(cancellationToken);

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_startGate)
        {
            _start ??= StartCoreAsync(cancellationToken);
            return _start.WaitAsync(cancellationToken);
        }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        if (_options.Mode != FeatBitMode.Online)
        {
            foreach (var section in _sections)
            {
                cancellationToken.ThrowIfCancellationRequested();
                section.Initialize();
            }
        }

        var stopping = _stop.Token;
        if (_options.Mode == FeatBitMode.LocalOnly)
        {
            // Install reload subscriptions before the host reports that it has started.
            _run = RunAsync(stopping);
            return;
        }

        _run = Task.Run(() => RunAsync(stopping), CancellationToken.None);
        try
        {
            try
            {
                await _initialReconciliation.Task.WaitAsync(
                    _options.StartupWait,
                    clock,
                    cancellationToken
                );
            }
            catch (TimeoutException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_options.Mode == FeatBitMode.Online)
                {
                    CompleteOnlineStartup();
                }
                else
                {
                    _log.LogWarning(
                        new EventId(106, "StartupDeadline"),
                        "Initial FeatBit synchronization for {ServiceKey} exceeded {StartupWait}. Accepted fallback remains active; synchronization continues.",
                        _options.ServiceKey,
                        _options.StartupWait
                    );
                }
            }
        }
        catch
        {
            await _stop.CancelAsync();
            throw;
        }
    }

    private void CompleteOnlineStartup()
    {
        lock (_reconcileGate)
        {
            var failures = new List<string>();
            var changed = new List<IRemoteSection>();
            foreach (var section in _sections)
            {
                if (section.Status is not null)
                {
                    continue;
                }

                failures.AddRange(section.CompleteOnlineStartup());
                if (section.Status is not null)
                {
                    changed.Add(section);
                }
            }

            if (failures.Count != 0)
            {
                throw new OptionsValidationException(
                    registration.SectionName,
                    typeof(FeatBitOptions),
                    failures
                );
            }

            if (changed.Count > 0)
            {
                _log.LogWarning(
                    new EventId(106, "StartupDeadline"),
                    "FeatBit used startup fallback for {SectionCount} sections after {StartupWait} for {ServiceKey}; synchronization continues.",
                    changed.Count,
                    _options.StartupWait,
                    _options.ServiceKey
                );
                Notify(changed);
            }

            _initialReconciliation.TrySetResult();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_run is not null && Volatile.Read(ref _disposed) == 0)
        {
            await _stop.CancelAsync().WaitAsync(cancellationToken);
            await _run.WaitAsync(cancellationToken);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _stop.Cancel();
            _stop.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        if (_run is not null)
        {
            await _run;
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var subscriptions = registration.Configuration.Watch(OnConfigurationChanged).ToArray();
        await using var timer =
            _options.Mode == FeatBitMode.Online
                ? clock.CreateTimer(
                    _ => Signal(),
                    null,
                    _options.RefreshInterval,
                    _options.RefreshInterval
                )
                : null;
        IFbClient? client = null;
        try
        {
            if (_options.Mode != FeatBitMode.LocalOnly)
            {
                client = await CreateClientAsync(cancellationToken);
                client.DataChanged += OnSdkChanged;
                if (
                    _options.Mode == FeatBitMode.Online
                    && registration.ClientFactory is null
                    && client is { Initialized: true, Status: FbClientStatus.Ready }
                )
                {
                    // The native constructor can complete its first full sync before subscription.
                    Interlocked.CompareExchange(ref _transportTicks, clock.GetUtcNow().UtcTicks, 0);
                }

                cancellationToken.ThrowIfCancellationRequested();
                Volatile.Write(ref _client, client);
            }

            Signal();
            await foreach (var _ in _signals.Reader.ReadAllAsync(cancellationToken))
            {
                Reconcile(client, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _log.LogError(
                new EventId(107, "WorkerFailed"),
                new SafeRemoteException(error),
                "FeatBit synchronization stopped for {ServiceKey}; review the exception and restart the host.",
                _options.ServiceKey
            );
            Reconcile(null, CancellationToken.None);
        }
        finally
        {
            foreach (var subscription in subscriptions)
            {
                subscription.Dispose();
            }

            Volatile.Write(ref _client, null);
            if (client is not null)
            {
                client.DataChanged -= OnSdkChanged;
                if (registration.OwnsClient)
                {
                    try
                    {
                        await client.CloseAsync();
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        _log.LogWarning(
                            new EventId(108, "ClientCloseFailed"),
                            new SafeRemoteException(error),
                            "FeatBit client shutdown failed for {ServiceKey}.",
                            _options.ServiceKey
                        );
                    }
                }
            }

            _log.LogInformation(
                new EventId(109, "WorkerStopped"),
                "{Mode} configuration worker stopped for {ServiceKey}.",
                _options.Mode,
                _options.ServiceKey
            );
        }
    }

    private async ValueTask<IFbClient> CreateClientAsync(CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return registration.ClientFactory is { } factory
                    ? await factory(services, launch.Native!, cancellationToken)
                        ?? throw new InvalidOperationException(
                            "The FeatBit client factory returned null."
                        )
                    : new FbClient(launch.Native!);
            }
            catch (Exception error)
                when (error is not OutOfMemoryException
                    && !cancellationToken.IsCancellationRequested
                )
            {
                if (_options.Mode == FeatBitMode.Offline)
                {
                    _initialReconciliation.TrySetException(
                        new InvalidOperationException(
                            "Cannot initialize the offline FeatBit client. Check the configured bootstrap provider.",
                            new SafeRemoteException(error)
                        )
                    );
                    throw;
                }

                var ceiling = Math.Min(30, 1 << Math.Min(attempt++, 5));
                var retry = TimeSpan.FromSeconds(
                    ceiling * (0.75 + Random.Shared.NextDouble() * 0.25)
                );
                _log.LogWarning(
                    new EventId(110, "ClientCreationFailed"),
                    new SafeRemoteException(error),
                    "FeatBit client creation failed for {ServiceKey}. Retry in {RetryIn}; accepted fallback remains active.",
                    _options.ServiceKey,
                    retry
                );
                Reconcile(null, cancellationToken);
                await Task.Delay(retry, clock, cancellationToken);
            }
        }
    }

    private void Reconcile(IFbClient? client, CancellationToken cancellationToken)
    {
        lock (_reconcileGate)
        {
            ReconcileSections(client, cancellationToken);
        }
    }

    private void ReconcileSections(IFbClient? client, CancellationToken cancellationToken)
    {
        var configurationChanged = Interlocked.Exchange(ref _configurationChanged, 0) != 0;
        var now = clock.GetUtcNow();
        var lastSignal = Volatile.Read(ref _transportTicks);
        DateTimeOffset? transport =
            lastSignal == 0 ? null : new DateTimeOffset(lastSignal, TimeSpan.Zero);
        var ready = client is { Initialized: true, Status: FbClientStatus.Ready };
        if (ready)
        {
            _unavailableSince = null;
        }
        else
        {
            _unavailableSince ??= now;
        }

        var online = _options.Mode == FeatBitMode.Online;
        var localOnly = _options.Mode == FeatBitMode.LocalOnly;
        var stale =
            online && !ready && now - (transport ?? _unavailableSince) >= _options.StaleAfter;
        var useLocal =
            localOnly
            || (
                stale
                && _initialReconciliation.Task.IsCompletedSuccessfully
                && _options.StalePolicy == StaleOptionsPolicy.UseLocal
            );
        var changed = new List<IRemoteSection>();
        foreach (var section in _sections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var evaluation = new FlagEvaluation(
                null,
                localOnly ? null
                    : stale ? "Stale"
                    : client?.Status.ToString() ?? "ClientUnavailable"
            );
            if (ready)
            {
                try
                {
                    var detail = client!.StringVariationDetail(
                        section.FlagKey,
                        launch.Context,
                        string.Empty
                    );
                    evaluation = detail.Kind switch
                    {
                        ReasonKind.Off
                        or ReasonKind.Fallthrough
                        or ReasonKind.TargetMatch
                        or ReasonKind.RuleMatch => new(
                            detail.Value,
                            detail.Value is null ? "MissingDocument" : null,
                            detail.Kind,
                            detail.ValueId
                        ),
                        ReasonKind.Error when detail.Reason == "flag not found" => new(
                            null,
                            "FlagNotFound",
                            detail.Kind
                        ),
                        _ => new(null, detail.Kind.ToString(), detail.Kind),
                    };
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    evaluation = new(null, "EvaluationFailed", Error: error);
                }
            }

            if (section.Reconcile(evaluation, configurationChanged, useLocal, transport))
            {
                changed.Add(section);
            }
        }

        Notify(changed);

        var initialized =
            online && _sections.Length > 0
                ? _sections.All(section => section.Status is not null)
                : ready || localOnly;
        if (initialized)
        {
            _initialReconciliation.TrySetResult();
        }
    }

    private void Notify(List<IRemoteSection> changed)
    {
        if (changed.Count == 0)
        {
            return;
        }

        try
        {
            registration.Configuration.Notify();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            foreach (var section in changed)
            {
                _log.LogError(
                    new EventId(112, "ReloadSubscriberFailed"),
                    new SafeRemoteException(error),
                    "{Stage} failed while notifying subscribers after updating {ServiceKey} {Section} {FlagKey} to revision {Revision}. Accepted options remain active.",
                    "NotifyConfiguration",
                    _options.ServiceKey,
                    section.Section,
                    section.FlagKey,
                    section.Status?.Revision
                );
            }
        }

        foreach (var section in changed)
        {
            section.Notify();
        }
    }

    private void OnSdkChanged(object? sender, DataChangeEventArgs args)
    {
        Interlocked.Exchange(ref _transportTicks, clock.GetUtcNow().UtcTicks);
        Signal();
    }

    private void OnConfigurationChanged()
    {
        Interlocked.Exchange(ref _configurationChanged, 1);
        Signal();
    }

    private void Signal() => _signals.Writer.TryWrite(true);
}
