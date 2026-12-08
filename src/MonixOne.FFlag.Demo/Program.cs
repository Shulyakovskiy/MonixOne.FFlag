using System.ComponentModel.DataAnnotations;
using FeatBit.Sdk.Server.Model;
using Microsoft.Extensions.Options;
using MonixOne.FFlag;

var builder = WebApplication.CreateBuilder(args);
var remote = builder.AddFeatBitRemoteConfiguration();
remote.ConfigureSdk(sdk => sdk.DisableEvents(true));
if (builder.Configuration["FFlagConfiguration:OfflineBootstrapFile"] is { Length: > 0 } bootstrap)
{
    remote.ConfigureSdk(sdk => sdk.UseJsonBootstrapProvider(File.ReadAllText(bootstrap)));
}

builder
    .AddFeatBitOptions<SearchOptions>("Search", "location-search-settings")
    .ValidateDataAnnotations()
    .ValidateRule("SearchTimeoutBudget", nameof(SearchOptions.MaxResults), options =>
        options.MaxResults * 5 < options.TimeoutMs
    )
    .ValidateOnStart();

builder.Services.AddSingleton<SearchPolicy>();
builder.Services.AddHealthChecks().AddCheck<FeatBitRemoteReadiness>("featbit-options");
var app = builder.Build();
app.MapGet("/search/options", (SearchPolicy policy) => policy.Current);
app.MapGet("/diagnostics/featbit", (FeatBitRemoteStatus status) => status.GetSections());
app.MapGet("/feature/{key}", (FeatBitRemoteStatus status, string key) =>
    status.NativeClient is { } client
        ? Results.Ok(client.BoolVariationDetail(key, FbUser.Builder("demo-user").Build()))
        : Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
);
app.MapHealthChecks("/ready");
await app.InitializeFeatBitAsync();
await app.RunAsync();

public sealed class SearchPolicy(IOptions<SearchOptions> settings)
{
    public SearchOptions Current => settings.Value;
}

public sealed class SearchOptions
{
    [Range(1, 200)]
    public required int MaxResults { get; init; } = 20;

    [Range(100, 10_000)]
    public required int TimeoutMs { get; init; } = 2_000;
}
