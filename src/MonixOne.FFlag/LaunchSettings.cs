using FeatBit.Sdk.Server.Model;
using FeatBit.Sdk.Server.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace MonixOne.FFlag;

internal sealed class LaunchSettings
{
    public FeatBitOptions Package { get; }
    public FbOptions? Native { get; }
    public FbUser? Context { get; }

    public LaunchSettings(FeatBitRemoteConfigurationBuilder registration)
    {
        if (!registration.Configuration.IsLastProvider())
        {
            throw new InvalidOperationException(
                "Register all host configuration sources before AddFeatBitRemoteConfiguration. For custom overrides use AddOverrideConfiguration."
            );
        }

        using var configuration = registration.Configuration.ReadBootstrap();
        Package = configuration.GetSection(registration.SectionName).Get<FeatBitOptions>() ?? new();
        registration.Configure?.Invoke(Package);
        if (!Package.Enabled)
        {
            Package.Mode = FeatBitMode.LocalOnly;
        }

        var fields = new List<string>();
        Require(Enum.IsDefined(Package.Mode), nameof(Package.Mode));
        Require(Enum.IsDefined(Package.StalePolicy), nameof(Package.StalePolicy));
        Require(Enum.IsDefined(Package.StartupFallback), nameof(Package.StartupFallback));
        Require(
            Package.StartupWait >= TimeSpan.Zero && Package.StartupWait <= TimeSpan.FromMinutes(5),
            nameof(Package.StartupWait)
        );
        Require(
            Package.RefreshInterval >= TimeSpan.FromMilliseconds(10)
                && Package.RefreshInterval <= TimeSpan.FromHours(1),
            nameof(Package.RefreshInterval)
        );
        Require(
            Package.StaleAfter > TimeSpan.Zero && Package.StaleAfter <= TimeSpan.FromDays(30),
            nameof(Package.StaleAfter)
        );
        Require(
            Package.WarningInterval >= TimeSpan.FromSeconds(1)
                && Package.WarningInterval <= TimeSpan.FromDays(1),
            nameof(Package.WarningInterval)
        );
        Require(
            Package.Attributes.All(pair =>
                !string.IsNullOrWhiteSpace(pair.Key) && pair.Value is not null
            ),
            nameof(Package.Attributes)
        );
        if (Package is { Mode: FeatBitMode.Online, CacheDirectory: not null })
        {
            Require(
                Path.IsPathFullyQualified(Package.CacheDirectory),
                nameof(Package.CacheDirectory)
            );
            Require(
                !string.IsNullOrWhiteSpace(Package.CacheEnvironmentKey),
                nameof(Package.CacheEnvironmentKey)
            );
            Require(
                !string.IsNullOrWhiteSpace(Package.CacheSchemaVersion),
                nameof(Package.CacheSchemaVersion)
            );
            Require(Package.CacheMaxAge > TimeSpan.Zero, nameof(Package.CacheMaxAge));
        }

        if (Package.Mode != FeatBitMode.LocalOnly)
        {
            Require(
                Package.Mode != FeatBitMode.Online
                    || !string.IsNullOrWhiteSpace(Package.ServiceKey),
                nameof(Package.ServiceKey)
            );
            try
            {
                Native = registration.NativeOptions ?? BuildNative(registration);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                throw new OptionsValidationException(
                    registration.SectionName,
                    typeof(FeatBitOptions),
                    [
                        $"ConfigureSdk failed ({error.GetType().Name}). Review the FeatBit native startup options.",
                    ]
                );
            }

            Require(
                Native.Offline == (Package.Mode == FeatBitMode.Offline),
                $"{nameof(Package.Mode)}/{nameof(Native.Offline)}"
            );
            if (Package.Mode == FeatBitMode.Online)
            {
                Require(!string.IsNullOrWhiteSpace(Native.EnvSecret), nameof(Package.EnvSecret));
                Require(IsEndpoint(Native.StreamingUri, "ws", "wss"), nameof(Package.StreamingUri));
                Require(IsEndpoint(Native.EventUri, "http", "https"), nameof(Package.EventUri));
            }

            Require(
                Native.StartWaitTime >= TimeSpan.Zero
                    && Native.StartWaitTime <= TimeSpan.FromMinutes(5),
                nameof(Native.StartWaitTime)
            );
            Require(Native.LoggerFactory is not null, nameof(Native.LoggerFactory));
        }

        if (fields.Count != 0)
        {
            throw new OptionsValidationException(
                registration.SectionName,
                typeof(FeatBitOptions),
                fields.Select(field =>
                    $"Invalid {registration.SectionName}:{field}. Review the startup configuration."
                )
            );
        }

        if (Native is not null)
        {
            var context = FbUser.Builder(Package.ServiceKey ?? registration.EnvironmentName);
            foreach (var attribute in Package.Attributes!)
            {
                context.Custom(attribute.Key, attribute.Value);
            }

            Context = context.Build();
        }

        void Require(bool condition, string field)
        {
            if (!condition)
            {
                fields.Add(field);
            }
        }
    }

    private FbOptions BuildNative(FeatBitRemoteConfigurationBuilder registration)
    {
        var builder = new FbOptionsBuilder(Package.EnvSecret ?? "")
            .Offline(Package.Mode == FeatBitMode.Offline)
            .Streaming(Package.StreamingUri)
            .Event(Package.EventUri);
        registration.SdkConfiguration?.Invoke(builder);
        var native = builder.Build();
        // Online startup has one deadline owned by the worker.
        if (Package.Mode == FeatBitMode.Online)
        {
            native.StartWaitTime = TimeSpan.Zero;
        }

        return native;
    }

    private static bool IsEndpoint(Uri? uri, string plain, string secure) =>
        uri is { IsAbsoluteUri: true, Host.Length: > 0, UserInfo.Length: 0 }
        && (uri.Scheme == plain || uri.Scheme == secure);
}
