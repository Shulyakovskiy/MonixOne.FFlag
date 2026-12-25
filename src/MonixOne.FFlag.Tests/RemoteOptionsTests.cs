using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using FeatBit.Sdk.Server;
using FeatBit.Sdk.Server.Evaluation;
using FeatBit.Sdk.Server.Model;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MonixOne.FFlag;
using Xunit;

namespace MonixOne.FFlag.Tests;

public sealed class RemoteOptionsTests
{
    [Fact]
    public async Task DisabledUsesLocalOptionsAndNeverCreatesClient()
    {
        var builder = CreateHost();
        builder.Configuration["FFlagConfiguration:Enabled"] = "false";
        var remote = builder.AddFeatBitRemoteConfiguration();
        Assert.Same(remote, builder.AddFeatBitRemoteConfiguration());
        var calls = 0;
        remote.UseClientFactory(
            (_, _, _) =>
            {
                Interlocked.Increment(ref calls);
                throw new InvalidOperationException();
            }
        );
        Register(builder);
        var ordinaryConfiguration = new ConfigurationManager();
        ordinaryConfiguration["Ordinary:Enabled"] = "true";
        ordinaryConfiguration["Named:MaxResults"] = "80";
        builder
            .Services.AddOptions<OtherOptions>()
            .Bind(ordinaryConfiguration.GetSection("Ordinary"));
        builder
            .Services.AddOptions<SearchOptions>("named")
            .Bind(ordinaryConfiguration.GetSection("Named"));

        var host = builder.Build();
        await using var hostLifetime = (IAsyncDisposable)host;
        await host.StartAsync();
        var services = host.Services;
        Assert.Equal(0, calls);
        Assert.Equal(20, services.GetRequiredService<IOptions<SearchOptions>>().Value.MaxResults);
        Assert.Equal(
            80,
            services.GetRequiredService<IOptionsMonitor<SearchOptions>>().Get("named").MaxResults
        );
        Assert.True(services.GetRequiredService<IOptions<OtherOptions>>().Value.Enabled);
        var status = services.GetRequiredService<FeatBitRemoteStatus>();
        Assert.Null(status.Client);
        Assert.Equal(FeatBitOptionsSource.Local, Assert.Single(status.GetSections()).Source);
        Assert.Equal(
            HealthStatus.Healthy,
            (await new FeatBitRemoteReadiness(status).CheckHealthAsync(new())).Status
        );
        await host.StopAsync();
    }

    [Fact]
    public void ConflictingRegistrationsFailImmediately()
    {
        var builder = CreateHost();
        var remote = builder.AddFeatBitRemoteConfiguration("FeatureDelivery");
        Assert.IsType<OptionsBuilder<SearchOptions>>(
            builder.AddFeatBitOptions<SearchOptions>("Search", "one")
        );
        builder.AddFeatBitOptions<SearchOptions>("search", "one");
        Assert.Throws<InvalidOperationException>(() =>
            remote.AddOptions<SearchOptions>("Search", "two")
        );
        Assert.Throws<InvalidOperationException>(() =>
            remote.AddOptions<OtherOptions>("Search:Part", "two")
        );
        Assert.Throws<InvalidOperationException>(() =>
            remote.AddOptions<OtherOptions>("FeatureDelivery:Key", "two")
        );
    }

    [Fact]
    public async Task StartupErrorsIdentifySettingsWithoutValues()
    {
        var builder = CreateHost();
        builder.Configuration["FFlagConfiguration:StreamingUri"] = "https://invalid.test";
        Register(builder);
        var host = builder.Build();
        await using var hostLifetime = (IAsyncDisposable)host;
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Contains("EnvSecret", error.Message);
        Assert.Contains("StreamingUri", error.Message);

        var fallback = CreateHost();
        fallback.Configuration["FFlagConfiguration:Enabled"] = "false";
        fallback.Configuration["Search:MaxResults"] = "-1";
        Register(fallback);
        var invalid = fallback.Build();
        await using var invalidLifetime = (IAsyncDisposable)invalid;
        error = await Assert.ThrowsAsync<OptionsValidationException>(() => invalid.StartAsync());
        Assert.Contains("Search", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeClientFactoryIsSharedAndHonorsOwnership(bool ownsClient)
    {
        var builder = CreateHost();
        builder.Configuration["FFlagConfiguration:Mode"] = "Offline";
        var calls = 0;
        builder
            .AddFeatBitRemoteConfiguration()
            .UseClientFactory(
                (services, options, cancellationToken) =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Assert.NotNull(services.GetRequiredService<ILoggerFactory>());
                    Assert.True(options.Offline);
                    Interlocked.Increment(ref calls);
                    return ValueTask.FromResult<IFbClient>(new FbClient(options));
                },
                ownsClient
            );
        Register(builder);
        builder.AddFeatBitOptions<OtherOptions>("Other", "other");

        var host = builder.Build();
        await using var lifetime = (IAsyncDisposable)host;
        await host.StartAsync();
        var status = host.Services.GetRequiredService<FeatBitRemoteStatus>();
        var native = Assert.IsType<FbClient>(status.Client);
        try
        {
            Assert.Equal(1, calls);
            Assert.Equal(2, status.GetSections().Count);
            Assert.Same(native, status.NativeClient);
            await host.StopAsync();
            Assert.Equal(ownsClient ? FbClientStatus.Closed : FbClientStatus.Ready, native.Status);
            Assert.Null(status.Client);
        }
        finally
        {
            if (!ownsClient)
            {
                await native.CloseAsync();
            }
        }
    }

    [Theory]
    [InlineData(true, "search", ReasonKind.Fallthrough, 50)]
    [InlineData(false, "search", ReasonKind.Off, 60)]
    [InlineData(true, "missing-in-prod", ReasonKind.Error, 20)]
    public async Task WebHostUsesRealSdkOfflineBootstrap(
        bool enabled,
        string flagKey,
        ReasonKind reason,
        int expected
    )
    {
        var builder = WebApplication.CreateBuilder();
        var errors = new ConfigurationErrors();
        builder.Logging.AddProvider(errors);
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["FFlagConfiguration:Mode"] = "Offline",
                ["Search:MaxResults"] = "20",
                ["Search:TimeoutMs"] = "2000",
            }
        );
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        builder
            .AddFeatBitRemoteConfiguration()
            .ConfigureSdk(options =>
                options
                    .DisableEvents(true)
                    .UseJsonBootstrapProvider(
                        Envelope("""{"maxResults":50,"timeoutMs":1500}""", enabled)
                    )
            );
        Register(builder, flagKey);

        await using var app = builder.Build();
        await app.StartAsync();
        var applied = app.Services.GetRequiredService<IOptions<SearchOptions>>().Value;
        Assert.Equal(expected, applied.MaxResults);
        var status = app.Services.GetRequiredService<FeatBitRemoteStatus>();
        var native = Assert.IsType<FbClient>(status.Client);
        Assert.Same(native, status.NativeClient);
        Assert.Equal(
            reason,
            native.StringVariationDetail(flagKey, FbUser.Builder("another-user").Build(), "").Kind
        );
        native.Track(FbUser.Builder("another-user").Build(), "external", 2);
        Assert.Same(applied, app.Services.GetRequiredService<IOptions<SearchOptions>>().Value);
        var section = Assert.Single(status.GetSections());
        if (reason == ReasonKind.Error)
        {
            Assert.Equal(FeatBitOptionsSource.Local, section.Source);
            Assert.Equal("FlagNotFound", section.ErrorCode);
            var rejection = Assert.Single(errors.Entries);
            Assert.Equal("EvaluateFlag", rejection.Fields["Stage"]);
            Assert.Equal(flagKey, rejection.Fields["FlagKey"]);
            Assert.Equal("FlagNotFound", rejection.Fields["ErrorCode"]);
        }
        else
        {
            Assert.Equal(FeatBitOptionsSource.OfflineBootstrap, section.Source);
            Assert.Empty(errors.Entries);
        }
        await app.StopAsync();
        Assert.Equal(FbClientStatus.Closed, native.Status);
    }

    [Fact]
    public async Task RemoteOptionsOnlyReplaceModeledConfigurationKeys()
    {
        var hostConfiguration = new ConfigurationManager();
        hostConfiguration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Search:MaxResults"] = "20",
                ["Search:Filter:limit"] = "5",
                ["Search:Filter:HostOnly"] = "local-filter",
                ["Search:Tags:Stale"] = "local-tag",
                ["Search:Provider"] = "local-provider",
                ["Search:Region"] = "local-region",
                ["Search:Host"] = "local-host",
                ["Search:Port"] = "80",
                ["Search:Path"] = "/search",
                ["Search:Scheme"] = "https",
                ["Search:RetryCount"] = "2",
            }
        );
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddConfiguration(hostConfiguration);
        builder.Configuration["FFlagConfiguration:ServiceKey"] = "search-service";
        builder.Configuration["FFlagConfiguration:Mode"] = "Offline";
        builder
            .AddFeatBitRemoteConfiguration()
            .ConfigureSdk(options =>
                options
                    .DisableEvents(true)
                    .UseJsonBootstrapProvider(
                        Envelope(
                            """{"maxResults":50,"filter":{"limit":8,"hostOnly":"remote"},"tags":{},"provider":"remote"}"""
                        )
                    )
            )
            .AddOptions<SearchFlagOptions>("Search", "search");

        var host = builder.Build();
        await using var lifetime = (IAsyncDisposable)host;
        await host.StartAsync();
        var configuration = host.Services.GetRequiredService<IConfiguration>();
        var options = host.Services.GetRequiredService<IOptions<SearchFlagOptions>>().Value;
        Assert.Equal(50, options.MaxResults);
        Assert.Equal(8, options.Filter.Limit);
        Assert.Empty(options.Tags);
        Assert.Equal("50", configuration["Search:MaxResults"]);
        Assert.Equal("8", configuration["Search:Filter:LIMIT"]);
        Assert.Equal("local-filter", configuration["Search:Filter:HostOnly"]);
        Assert.Equal(
            ["HostOnly", "limit"],
            configuration.GetSection("Search:Filter").GetChildren().Select(child => child.Key)
        );
        Assert.Null(configuration["Search:Tags:Stale"]);
        Assert.Empty(configuration.GetSection("Search:Tags").GetChildren());
        Assert.Equal("local-provider", configuration["Search:Provider"]);
        Assert.Equal(
            [
                "Filter",
                "Host",
                "MaxResults",
                "Path",
                "Port",
                "Provider",
                "Region",
                "RetryCount",
                "Scheme",
                "Tags",
            ],
            configuration.GetSection("Search").GetChildren().Select(child => child.Key)
        );

        hostConfiguration["Search:Provider"] = "reloaded-provider";
        hostConfiguration["Search:Filter:HostOnly"] = "reloaded-filter";
        hostConfiguration["Search:MaxResults"] = "30";
        ((IConfigurationRoot)hostConfiguration).Reload();
        Assert.Equal("reloaded-provider", configuration["Search:Provider"]);
        Assert.Equal("reloaded-filter", configuration["Search:Filter:HostOnly"]);
        Assert.Equal("50", configuration["Search:MaxResults"]);
        await host.StopAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlineWaitsForEveryFlagBeforeStartingConsumers(bool validateOnStart)
    {
        await using var upstream = await StreamServer.StartAsync();
        var builder = OnlineHost(upstream);
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Search:MaxResults"] = "-1",
                ["ProcessingClient:ApiToken"] = "infisical-token",
            }
        );
        builder.Services.Configure<HostOptions>(options =>
            options.ServicesStartConcurrently = true
        );
        var started = new TaskCompletionSource<Uri?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        builder.Services.AddHostedService(services => new ProcessingConsumer(
            services.GetRequiredService<IHttpClientFactory>(),
            started
        ));
        builder.Services.AddHttpClient("processing", (services, client) =>
            client.BaseAddress = services
                .GetRequiredService<IOptions<ProcessingOptions>>()
                .Value.BaseAddress
        );
        var remote = builder
            .AddFeatBitRemoteConfiguration()
            .ConfigureSdk(sdk => sdk.DisableEvents(true));
        var calls = 0;
        remote.UseClientFactory(
            (_, options, _) =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromResult<IFbClient>(new FbClient(options));
            },
            ownsClient: true
        );
        Register(builder, validateOnStart: validateOnStart);
        var processing = remote
            .AddOptions<ProcessingOptions>("ProcessingClient", "processing-client")
            .ValidateRule("AbsoluteHttpAddress", nameof(ProcessingOptions.BaseAddress), options =>
                options.BaseAddress is { IsAbsoluteUri: true, Scheme: "https" or "http" }
            );
        if (validateOnStart)
        {
            processing.ValidateOnStart();
        }

        var host = builder.Build();
        await using var lifetime = (IAsyncDisposable)host;
        var status = host.Services.GetRequiredService<FeatBitRemoteStatus>();
        Assert.Null(builder.Configuration["ProcessingClient:BaseAddress"]);
        var start = validateOnStart ? host.InitializeFeatBitAsync() : host.StartAsync();
        await upstream.Send(Envelope("""{"maxResults":50,"timeoutMs":1500}"""));
        await Eventually(() => status.GetSections().Any(section => section.Section == "Search"));
        Assert.False(start.IsCompleted);
        Assert.False(started.Task.IsCompleted);

        await upstream.Send(
            Envelope(
                """{"maxResults":50,"timeoutMs":1500}""",
                processingAddress: "https://processing.example.test/"
            )
        );
        await start;
        if (validateOnStart)
        {
            await host.StartAsync();
        }

        Assert.Equal(1, calls);
        Assert.Equal(
            50,
            host.Services.GetRequiredService<IOptions<SearchOptions>>().Value.MaxResults
        );
        Assert.Equal(new Uri("https://processing.example.test/"), await started.Task);
        Assert.Equal("infisical-token", builder.Configuration["ProcessingClient:ApiToken"]);
        Assert.All(status.GetSections(), section =>
            Assert.Equal(FeatBitOptionsSource.FeatBit, section.Source)
        );
        await host.StopAsync();
    }

    [Theory]
    [InlineData("outside-prod", "FlagNotFound", "EvaluateFlag")]
    [InlineData("search", "ValidationFailed", "SearchTimeoutBudget")]
    public async Task OnlineFailsWithActualFlagRejectionEvenWhenLocalSettingsAreValid(
        string sentFlag,
        string expectedCode,
        string expectedDetail
    )
    {
        await using var upstream = await StreamServer.StartAsync();
        var builder = OnlineHost(upstream, "00:00:01.5");
        var logs = new ConfigurationErrors();
        builder.Logging.AddProvider(logs);
        builder.AddFeatBitRemoteConfiguration().ConfigureSdk(sdk => sdk.DisableEvents(true));
        Register(builder, validateOnStart: false);
        builder
            .Services.AddOptions<SearchOptions>()
            .Validate(_ => false, "private-validation-payload");
        var host = builder.Build();
        await using var lifetime = (IAsyncDisposable)host;
        await upstream.Send(Envelope("""{"maxResults":150,"timeoutMs":1000}""", flagKey: sentFlag));

        var failure = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("'Search' (flag 'search')", failure.Message);
        Assert.Contains(expectedCode, failure.Message);
        Assert.Contains(expectedDetail, failure.Message);
        Assert.DoesNotContain("private-validation-payload", failure.Message);
        Assert.Contains(logs.Entries, entry =>
            entry.EventId.Name == "InvalidStartupOptions"
            && Equals(expectedCode, entry.Fields["ErrorCode"])
        );
        Assert.DoesNotContain(logs.Entries, entry =>
            entry.Fields.Values.Any(value => value?.ToString() == "private-validation-payload")
        );
        Assert.Empty(host.Services.GetRequiredService<FeatBitRemoteStatus>().GetSections());
    }

    [Fact]
    public async Task OnlineStartupTimeoutUsesOneBudgetAndCancelsClientCreation()
    {
        await using var upstream = await StreamServer.StartAsync();
        var builder = OnlineHost(upstream, "00:00:00.250");
        var cancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        builder
            .AddFeatBitRemoteConfiguration()
            .UseClientFactory(
                async (_, _, cancellation) =>
                {
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
                        throw new InvalidOperationException("The fixture waits for cancellation.");
                    }
                    finally
                    {
                        cancelled.TrySetResult();
                    }
                }
            );
        Register(builder, validateOnStart: false);
        builder.AddFeatBitOptions<OtherOptions>("Other", "other");
        var host = builder.Build();
        await using var lifetime = (IAsyncDisposable)host;

        var failure = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Collection(
            failure.Failures,
            error =>
                Assert.Contains(
                    "'Search' (flag 'search') failed at 'Synchronize' (StartupTimeout)",
                    error
                ),
            error =>
                Assert.Contains(
                    "'Other' (flag 'other') failed at 'Synchronize' (StartupTimeout)",
                    error
                )
        );
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task OnlineFallbackPreservesAlreadyAcceptedRemoteSectionsAndRecoversMissingFlag()
    {
        await using var upstream = await StreamServer.StartAsync();
        var builder = OnlineHost(upstream, "00:00:01.5");
        builder.Configuration["FFlagConfiguration:StartupFallback"] = "CacheThenLocal";
        builder.AddFeatBitRemoteConfiguration().ConfigureSdk(sdk => sdk.DisableEvents(true));
        Register(builder, validateOnStart: false);
        builder.AddFeatBitOptions<OtherOptions>("Other", "other");
        var host = builder.Build();
        await using var lifetime = (IAsyncDisposable)host;
        var status = host.Services.GetRequiredService<FeatBitRemoteStatus>();
        await upstream.Send(
            Envelope(
                """{"maxResults":50,"timeoutMs":1500}""",
                processingAddress: "https://processing.example.test/"
            )
        );

        await host.StartAsync();

        var sections = status.GetSections();
        Assert.Equal(
            FeatBitOptionsSource.FeatBit,
            sections.Single(section => section.Section == "Search").Source
        );
        var fallback = sections.Single(section => section.Section == "Other");
        Assert.Equal(FeatBitOptionsSource.Local, fallback.Source);
        Assert.Equal("FlagNotFound", fallback.ErrorCode);
        Assert.Equal(
            HealthStatus.Degraded,
            (
                await new FeatBitRemoteReadiness(status).CheckHealthAsync(new HealthCheckContext())
            ).Status
        );
        await upstream.Send(Envelope("""{"maxResults":50,"timeoutMs":1500}"""));
        await Eventually(() =>
            status.GetSections().All(section => section.Source == FeatBitOptionsSource.FeatBit)
        );
        Assert.True(host.Services.GetRequiredService<IOptions<OtherOptions>>().Value.Enabled);
        await host.StopAsync();
    }

    [Fact]
    public async Task OnlineRejectsInvalidLocalFallback()
    {
        await using var upstream = await StreamServer.StartAsync();
        var builder = OnlineHost(upstream, "00:00:00");
        builder.Configuration["FFlagConfiguration:StartupFallback"] = "CacheThenLocal";
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Search:MaxResults"] = "-1" }
        );
        builder.AddFeatBitRemoteConfiguration().ConfigureSdk(sdk => sdk.DisableEvents(true));
        Register(builder, validateOnStart: false);
        var host = builder.Build();
        await using var lifetime = (IAsyncDisposable)host;

        var failure = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("StartupTimeout", failure.Message);
        Assert.Contains("failed at 'Validate'", failure.Message);
        Assert.Empty(host.Services.GetRequiredService<FeatBitRemoteStatus>().GetSections());
    }

    [Fact]
    public async Task DisposeAfterExplicitInitializationClosesTheClientBeforeHostStart()
    {
        await using var upstream = await StreamServer.StartAsync();
        var builder = OnlineHost(upstream);
        builder.AddFeatBitRemoteConfiguration().ConfigureSdk(sdk => sdk.DisableEvents(true));
        Register(builder);
        var host = builder.Build();
        FbClient client;
        await using ((IAsyncDisposable)host)
        {
            await upstream.Send(Envelope("""{"maxResults":50,"timeoutMs":1500}"""));
            await host.InitializeFeatBitAsync();
            client = Assert.IsType<FbClient>(
                host.Services.GetRequiredService<FeatBitRemoteStatus>().Client
            );
        }

        Assert.Equal(FbClientStatus.Closed, client.Status);
    }

    [Fact]
    public async Task RealSdkStreamPublishesAtomicSnapshotsAndRetainsLastGoodOnInvalidData()
    {
        await using var upstream = await StreamServer.StartAsync();
        var builder = CreateHost(["--Search:TimeoutMs=2500"]);
        var errors = new ConfigurationErrors();
        builder.Logging.AddProvider(errors);
        builder.Configuration["FFlagConfiguration:EnvSecret"] = "fixture-secret";
        builder.Configuration["FFlagConfiguration:StreamingUri"] = upstream.StreamingUri;
        builder.Configuration["FFlagConfiguration:EventUri"] = upstream.EventUri;
        builder.Configuration["FFlagConfiguration:StartupWait"] = "00:00:00";
        builder.Configuration["FFlagConfiguration:StartupFallback"] = "CacheThenLocal";
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Search:Values:0"] = "3",
                ["Search:Values:1"] = "4",
                ["Search:Note"] = "local",
            }
        );
        var independent = new ConfigurationManager();
        independent["Search:MaxResults"] = "80";
        builder
            .AddFeatBitRemoteConfiguration()
            .AddOverrideConfiguration(independent)
            .ConfigureSdk(sdk => sdk.DisableEvents(true));
        Register(builder);
        builder
            .AddFeatBitOptions<OtherOptions>("Other", "other")
            .Configure(options => options.Stages.Add("configure"))
            .PostConfigure(options => options.Stages.Add("post-configure"))
            .Validate(options => options.Stages.SequenceEqual(["configure", "post-configure"]));
        builder.Services.AddSingleton<SearchConsumer>();
        builder.Services.AddSingleton<IValidateOptions<SearchOptions>, TrustedSearchValidator>();
        builder
            .Services.AddOptions<SearchOptions>()
            .Validate(o => o.MaxResults != 74, "private-payload");

        var host = builder.Build();
        await using var hostLifetime = (IAsyncDisposable)host;
        await host.InitializeFeatBitAsync();
        await host.StartAsync();
        var options = host.Services.GetRequiredService<IOptionsMonitor<SearchOptions>>();
        var status = host.Services.GetRequiredService<FeatBitRemoteStatus>();
        var singleton = host.Services.GetRequiredService<SearchConsumer>();
        await using var scope = host.Services.CreateAsyncScope();
        var old = scope.ServiceProvider.GetRequiredService<IOptionsSnapshot<SearchOptions>>();
        Assert.Equal(80, old.Value.MaxResults);
        Assert.Equal([3, 4], old.Value.Values);

        using var brokenSubscriber = options.OnChange(
            (_, _) => throw new InvalidOperationException("private-payload")
        );
        var received = Channel.CreateUnbounded<SearchOptions>();
        using var subscription = options.OnChange((value, _) => received.Writer.TryWrite(value));
        await upstream.Send(
            Envelope("""{"maxResults":50,"timeoutMs":1500,"values":[1,2],"note":"remote"}""")
        );
        var first = await received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Same(first, options.CurrentValue);
        Assert.Same(first, singleton.Current);
        Assert.Equal(80, first.MaxResults);
        Assert.Equal(2500, first.TimeoutMs);
        Assert.Equal([1, 2], first.Values);
        Assert.Contains(errors.Entries, entry =>
            entry.EventId.Name == "OptionsSubscriberFailed"
            && Equals(entry.Fields["FlagKey"], "search")
            && entry.Error is not null
        );
        var other = host.Services.GetRequiredService<IOptions<OtherOptions>>().Value;
        Assert.True(other.Enabled);
        Assert.Equal(["configure", "post-configure"], other.Stages);

        var firstTransport = status
            .GetSections()
            .Single(section => section.Section == "Search")
            .TransportUpdateUtc;
        await upstream.Send(
            Envelope("""{"maxResults":55,"timeoutMs":1500,"values":[1,2],"note":"remote"}""")
        );
        await Eventually(() =>
            status
                .GetSections()
                .Any(section =>
                    section.Section == "Search" && section.TransportUpdateUtc != firstTransport
                )
        );
        independent["Search:MaxResults"] = null;
        ((IConfigurationRoot)independent).Reload();
        var exposed = await received
            .Reader.ReadAsync()
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(55, exposed.MaxResults);

        foreach (
            var (invalid, stage, key, detail) in new[]
            {
                ("{bad", "ReadJson", "$", ""),
                ("""{"timeoutMs":1500}""", "ReadJson", "$", ""),
                ("""{"maxResults":"55","timeoutMs":1500}""", "ReadJson", "$.maxResults", ""),
                ("""{"maxResults":-1,"timeoutMs":1500}""", "Validate", "Search", ""),
                (
                    """{"maxResults":200,"timeoutMs":1500}""",
                    "Validate",
                    "Search:MaxResults",
                    "SearchTimeoutBudget"
                ),
                ("""{"maxResults":74,"timeoutMs":1500}""", "Validate", "Search", ""),
                ("""{"maxResults":75,"timeoutMs":1500}""", "Validate", "Search", "safe-a; safe-b"),
                ("""{"maxResults":76,"timeoutMs":1500}""", "Validate", "Search", ""),
                ("""{"maxResults":77,"timeoutMs":1500}""", "Validate", "Search:MaxResults", ""),
            }
        )
        {
            var before = status
                .GetSections()
                .Single(section => section.Section == "Search")
                .TransportUpdateUtc;
            var logged = errors.Entries.Count;
            await upstream.Send(Envelope(invalid));
            await Eventually(() =>
                status
                    .GetSections()
                    .Any(section =>
                        section.Section == "Search"
                        && section.TransportUpdateUtc != before
                        && section.DegradedSinceUtc is not null
                    )
            );
            await Eventually(() => errors.Entries.Count > logged);
            var rejection = errors.Entries.Skip(logged).First();
            Assert.Equal("OptionsRejected", rejection.EventId.Name);
            Assert.Equal("search-service", rejection.Fields["ServiceKey"]);
            Assert.Equal("Search", rejection.Fields["Section"]);
            Assert.Equal("search", rejection.Fields["FlagKey"]);
            Assert.Equal(stage, rejection.Fields["Stage"]);
            Assert.Equal(key, rejection.Fields["ConfigurationKey"]);
            Assert.Equal(FeatBitOptionsSource.FeatBit, rejection.Fields["Source"]);
            Assert.Equal(ReasonKind.Fallthrough, rejection.Fields["EvaluationKind"]);
            Assert.Equal("on", rejection.Fields["VariationId"]);
            if (stage == "Validate" && detail.Length == 0)
                Assert.Null(rejection.Fields["FailureDetail"]);
            else if (detail.Length > 0)
                Assert.Contains(detail, rejection.Fields["FailureDetail"]?.ToString());
            Assert.Same(exposed, options.CurrentValue);
            Assert.False(received.Reader.TryRead(out _));
        }

        await upstream.Send(
            Envelope("""{"maxResults":51,"timeoutMs":1500,"values":[9]}""", enabled: false)
        );
        var off = await received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(60, off.MaxResults);
        Assert.Empty(off.Values);
        Assert.Null(off.Note);
        Assert.Empty(builder.Configuration.GetSection("Search:Values").GetChildren());
        Assert.Null(builder.Configuration["Search:Values:1"]);
        Assert.Null(builder.Configuration["Search:Note"]);
        Assert.Equal(80, old.Value.MaxResults);
        await using var newScope = host.Services.CreateAsyncScope();
        Assert.Same(
            off,
            newScope.ServiceProvider.GetRequiredService<IOptionsSnapshot<SearchOptions>>().Value
        );

        subscription!.Dispose();
        await upstream.Send(Envelope("""{"maxResults":51,"timeoutMs":1500,"values":[9]}"""));
        await Eventually(() => singleton.Current.MaxResults == 51);
        Assert.False(received.Reader.TryRead(out _));
        Assert.Equal("9", builder.Configuration["Search:Values:0"]);

        var accepted = options.CurrentValue;
        await upstream.Send(
            Envelope("""{"maxResults":52,"timeoutMs":1500}""", flagKey: "outside-prod")
        );
        await Eventually(() =>
            errors.Entries.Any(entry =>
                Equals(entry.Fields.GetValueOrDefault("ErrorCode"), "FlagNotFound")
                && Equals(entry.Fields["FlagKey"], "search")
            )
        );
        Assert.Same(accepted, options.CurrentValue);
        await upstream.Send(Envelope("""{"maxResults":52,"timeoutMs":1500}"""));
        await Eventually(() => singleton.Current.MaxResults == 52);
        Assert.False(
            host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested
        );
        Assert.DoesNotContain(errors.Entries, entry =>
            (entry.Error?.ToString() ?? "").Contains("private-payload", StringComparison.Ordinal)
        );
        await host.StopAsync();
    }

    [Fact]
    public async Task LocalReloadLogsRejectedOverrideAndConfigureFailureAndAppliesCorrection()
    {
        var builder = CreateHost();
        builder.Configuration["FFlagConfiguration:Enabled"] = "false";
        var overrides = new ConfigurationManager();
        var errors = new ConfigurationErrors();
        builder.Logging.AddProvider(errors);
        builder.AddFeatBitRemoteConfiguration().AddOverrideConfiguration(overrides);
        Register(builder);
        builder.Services.PostConfigure<SearchOptions>(options =>
        {
            if (options.MaxResults == 88)
            {
                throw new InvalidOperationException("private-configurator-payload");
            }
        });

        var host = builder.Build();
        await using var lifetime = (IAsyncDisposable)host;
        await host.StartAsync();
        var options = host.Services.GetRequiredService<IOptionsMonitor<SearchOptions>>();
        var initial = options.CurrentValue;

        overrides["Search:MaxResults"] = "bad integer";
        ((IConfigurationRoot)overrides).Reload();
        await Eventually(() => errors.Entries.Count == 1);
        var invalidOverride = Assert.Single(errors.Entries);
        Assert.Equal("ApplyOverrides", invalidOverride.Fields["Stage"]);
        Assert.Equal("ConvertOverrideValue", invalidOverride.Fields["Rule"]);
        Assert.Equal("Search:MaxResults", invalidOverride.Fields["ConfigurationKey"]);
        Assert.Equal("search", invalidOverride.Fields["FlagKey"]);
        Assert.Same(initial, options.CurrentValue);

        overrides["Search:MaxResults"] = "88";
        ((IConfigurationRoot)overrides).Reload();
        await Eventually(() => errors.Entries.Count == 2);
        var configuratorFailure = errors.Entries.Last();
        Assert.Equal("ConfigureOptions", configuratorFailure.Fields["Stage"]);
        Assert.NotNull(configuratorFailure.Error);
        Assert.DoesNotContain("private-configurator-payload", configuratorFailure.Error.ToString());
        Assert.Same(initial, options.CurrentValue);

        overrides["Search:MaxResults"] = "25";
        ((IConfigurationRoot)overrides).Reload();
        await Eventually(() => options.CurrentValue.MaxResults == 25);
        Assert.Equal("25", builder.Configuration["Search:MaxResults"]);
        await host.StopAsync();
    }

    [Fact]
    public async Task CacheRestoresValidatedRemoteDocumentAndRejectsOtherEnvironmentOrCorruption()
    {
        await using var upstream = await StreamServer.StartAsync();
        var directory = Directory.CreateTempSubdirectory("fflag-test-");
        try
        {
            var builder = CacheHost(directory.FullName, upstream);
            var host = builder.Build();
            await using ((IAsyncDisposable)host)
            {
                await host.InitializeFeatBitAsync();
                await host.StartAsync();
                await upstream.Send(Envelope("""{"maxResults":50,"timeoutMs":1500}"""));
                var status = host.Services.GetRequiredService<FeatBitRemoteStatus>();
                await Eventually(() =>
                    status
                        .GetSections()
                        .Any(section => section.Source == FeatBitOptionsSource.FeatBit)
                    && Directory.GetFiles(directory.FullName, "*.json").Length == 1
                );
                await host.StopAsync();
            }

            var file = Assert.Single(Directory.GetFiles(directory.FullName, "*.json"));
            Assert.DoesNotContain("fixture-secret", File.ReadAllText(file));
            var restored = CacheHost(directory.FullName, upstream).Build();
            await using ((IAsyncDisposable)restored)
            {
                await restored.InitializeFeatBitAsync();
                await restored.StartAsync();
                var value = restored.Services.GetRequiredService<IOptions<SearchOptions>>().Value;
                Assert.Equal(50, value.MaxResults);
                Assert.Equal(
                    FeatBitOptionsSource.DiskCache,
                    Assert
                        .Single(
                            restored
                                .Services.GetRequiredService<FeatBitRemoteStatus>()
                                .GetSections()
                        )
                        .Source
                );
                await restored.StopAsync();
            }

            var different = CacheHost(directory.FullName, upstream);
            different.Configuration["FFlagConfiguration:CacheEnvironmentKey"] = "other-environment";
            var otherEnvironment = different.Build();
            await using ((IAsyncDisposable)otherEnvironment)
            {
                await otherEnvironment.InitializeFeatBitAsync();
                await otherEnvironment.StartAsync();
                Assert.Equal(
                    20,
                    otherEnvironment
                        .Services.GetRequiredService<IOptions<SearchOptions>>()
                        .Value.MaxResults
                );
                await otherEnvironment.StopAsync();
            }

            File.WriteAllText(file, "{}");
            var broken = CacheHost(directory.FullName, upstream).Build();
            await using var brokenLifetime = (IAsyncDisposable)broken;
            await broken.InitializeFeatBitAsync();
            await broken.StartAsync();
            Assert.Equal(
                20,
                broken.Services.GetRequiredService<IOptions<SearchOptions>>().Value.MaxResults
            );
            await broken.StopAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static HostApplicationBuilder CacheHost(string directory, StreamServer upstream)
    {
        var builder = OnlineHost(upstream, "00:00:00");
        builder.Configuration["FFlagConfiguration:StartupFallback"] = "CacheThenLocal";
        builder.Configuration["FFlagConfiguration:CacheDirectory"] = directory;
        builder.Configuration["FFlagConfiguration:CacheEnvironmentKey"] = "loopback-test";
        builder.AddFeatBitRemoteConfiguration().ConfigureSdk(sdk => sdk.DisableEvents(true));
        Register(builder);
        return builder;
    }

    private static HostApplicationBuilder OnlineHost(
        StreamServer upstream,
        string startupWait = "00:00:10"
    )
    {
        var builder = CreateHost();
        builder.Configuration["FFlagConfiguration:EnvSecret"] = "fixture-secret";
        builder.Configuration["FFlagConfiguration:StreamingUri"] = upstream.StreamingUri;
        builder.Configuration["FFlagConfiguration:EventUri"] = upstream.EventUri;
        builder.Configuration["FFlagConfiguration:StartupWait"] = startupWait;
        return builder;
    }

    private static HostApplicationBuilder CreateHost(string[]? args = null)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Search:MaxResults"] = "20",
                ["Search:TimeoutMs"] = "2000",
                ["FFlagConfiguration:ServiceKey"] = "search-service",
                ["FFlagConfiguration:RefreshInterval"] = "00:00:00.050",
            }
        );
        return builder;
    }

    private static void Register(
        IHostApplicationBuilder builder,
        string flagKey = "search",
        bool validateOnStart = true
    )
    {
        var options = builder
            .AddFeatBitOptions<SearchOptions>("Search", flagKey)
            .ValidateDataAnnotations()
            .ValidateRule("SearchTimeoutBudget", nameof(SearchOptions.MaxResults), options =>
                options.MaxResults * 15 < options.TimeoutMs
            )
            .ValidateRule("SearchSafety", nameof(SearchOptions.MaxResults), options =>
                options.MaxResults == 77
                    ? throw new InvalidOperationException("private-payload")
                    : true
            );
        if (validateOnStart)
        {
            options.ValidateOnStart();
        }
    }

    private static async Task Eventually(Func<bool> ready)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!ready())
        {
            await Task.Delay(20, deadline.Token);
        }
    }

    private static string Envelope(
        string json,
        bool enabled = true,
        string flagKey = "search",
        string? processingAddress = null
    ) =>
        JsonSerializer.Serialize(
            new
            {
                messageType = "data-sync",
                data = new
                {
                    eventType = "full",
                    featureFlags = new[]
                    {
                        new
                        {
                            key = flagKey,
                            variationType = "json",
                            variations = new[]
                            {
                                new { id = "on", value = json },
                                new
                                {
                                    id = "off",
                                    value = """{"maxResults":60,"timeoutMs":1600,"values":[]}""",
                                },
                            },
                            targetUsers = Array.Empty<object>(),
                            rules = Array.Empty<object>(),
                            isEnabled = enabled,
                            disabledVariationId = "off",
                            fallthrough = new
                            {
                                variations = new[] { new { id = "on", rollout = new[] { 0, 1 } } },
                            },
                            isArchived = false,
                            updatedAt = DateTimeOffset.UtcNow,
                        },
                        new
                        {
                            key = processingAddress is null ? "other" : "processing-client",
                            variationType = "json",
                            variations = new[]
                            {
                                new
                                {
                                    id = "on",
                                    value = processingAddress is null
                                        ? """{"enabled":true}"""
                                        : JsonSerializer.Serialize(
                                            new { baseAddress = processingAddress }
                                        ),
                                },
                            },
                            targetUsers = Array.Empty<object>(),
                            rules = Array.Empty<object>(),
                            isEnabled = true,
                            disabledVariationId = "on",
                            fallthrough = new
                            {
                                variations = new[] { new { id = "on", rollout = new[] { 0, 1 } } },
                            },
                            isArchived = false,
                            updatedAt = DateTimeOffset.UtcNow,
                        },
                    },
                    segments = Array.Empty<object>(),
                },
            }
        );

    private sealed class TrustedSearchValidator : ITrustedOptionsValidator<SearchOptions>
    {
        public ValidateOptionsResult Validate(string? name, SearchOptions options) =>
            options.MaxResults switch
            {
                75 => ValidateOptionsResult.Fail(["safe-a", "safe-b"]),
                76 => throw new InvalidOperationException("private-payload"),
                _ => ValidateOptionsResult.Success,
            };
    }

    public sealed class SearchOptions
    {
        [Range(1, 200)]
        public required int MaxResults { get; init; }
        public required int TimeoutMs { get; init; }
        public int[] Values { get; init; } = [];
        public string? Note { get; init; }
    }

    public sealed class SearchFlagOptions
    {
        public int MaxResults { get; init; }
        public SearchFilter Filter { get; init; } = new();
        public Dictionary<string, string> Tags { get; init; } = [];
    }

    public sealed class SearchFilter
    {
        [JsonPropertyName("limit")]
        public int Limit { get; init; }
    }

    public sealed class OtherOptions
    {
        public bool Enabled { get; init; }
        public List<string> Stages { get; init; } = [];
    }

    public sealed class ProcessingOptions
    {
        public required Uri BaseAddress { get; init; }
    }

    private sealed class ProcessingConsumer(
        IHttpClientFactory clients,
        TaskCompletionSource<Uri?> started
    ) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            using var client = clients.CreateClient("processing");
            started.SetResult(client.BaseAddress);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class SearchConsumer(IOptions<SearchOptions> settings)
    {
        public SearchOptions Current => settings.Value;
    }

    private sealed class ConfigurationErrors : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<ConfigurationError> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) =>
            categoryName == "MonixOne.FFlag"
                ? this
                : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Error;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (IsEnabled(logLevel) && state is IEnumerable<KeyValuePair<string, object?>> fields)
            {
                Entries.Enqueue(new(eventId, fields.ToDictionary(), exception));
            }
        }

        public void Dispose() { }
    }

    private sealed record ConfigurationError(
        EventId EventId,
        IReadOnlyDictionary<string, object?> Fields,
        Exception? Error
    );

    private sealed class StreamServer(WebApplication app, string endpoint, Channel<string> messages)
        : IAsyncDisposable
    {
        public string EventUri => endpoint;
        public string StreamingUri => "ws" + endpoint["http".Length..];

        public ValueTask Send(string message) => messages.Writer.WriteAsync(message);

        public static async Task<StreamServer> StartAsync()
        {
            var messages = Channel.CreateUnbounded<string>();
            var builder = WebApplication.CreateBuilder();
            builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            app.UseWebSockets();
            app.Run(async context =>
            {
                if (!context.WebSockets.IsWebSocketRequest)
                {
                    context.Response.StatusCode = 404;
                    return;
                }

                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                var cancellation = context.RequestAborted;
                var buffer = new byte[2048];
                try
                {
                    await socket.ReceiveAsync(buffer.AsMemory(), cancellation);
                    var close = socket.ReceiveAsync(buffer.AsMemory(), cancellation).AsTask();
                    while (!close.IsCompleted)
                    {
                        var next = messages.Reader.WaitToReadAsync(cancellation).AsTask();
                        if (await Task.WhenAny(next, close) == close || !await next)
                        {
                            break;
                        }

                        if (messages.Reader.TryRead(out var message))
                        {
                            await socket.SendAsync(
                                Encoding.UTF8.GetBytes(message).AsMemory(),
                                WebSocketMessageType.Text,
                                true,
                                cancellation
                            );
                        }
                    }

                    if (socket.State == WebSocketState.CloseReceived)
                    {
                        await socket.CloseOutputAsync(
                            WebSocketCloseStatus.NormalClosure,
                            null,
                            cancellation
                        );
                    }
                }
                catch (Exception error)
                    when (error is OperationCanceledException or WebSocketException)
                {
                    // The client may terminate the connection during host shutdown.
                }
            });
            await app.StartAsync();
            var addresses = app
                .Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!;
            return new StreamServer(app, Assert.Single(addresses.Addresses), messages);
        }

        public async ValueTask DisposeAsync()
        {
            messages.Writer.TryComplete();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
