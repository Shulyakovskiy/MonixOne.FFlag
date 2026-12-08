using FeatBit.Sdk.Server;
using FeatBit.Sdk.Server.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace MonixOne.FFlag;

/// <summary>
/// Режим получения конфигурации при запуске хоста.
/// </summary>
public enum FeatBitMode
{
    /// <summary>
    /// Использовать серверный SDK со streaming-соединением.
    /// </summary>
    Online,

    /// <summary>
    /// Вычислять варианты из bootstrap-данных офлайн-клиента SDK.
    /// </summary>
    Offline,

    /// <summary>
    /// Использовать локальные настройки хоста и явные overrides.
    /// </summary>
    LocalOnly,
}

/// <summary>
/// Источники, разрешённые для запуска Online без валидного флага.
/// </summary>
public enum FeatBitStartupFallback
{
    /// <summary>
    /// Требовать валидный вариант из FeatBit для каждой секции.
    /// </summary>
    None,

    /// <summary>
    /// После истечения StartupWait проверить дисковый кэш, затем локальные настройки.
    /// </summary>
    CacheThenLocal,
}

/// <summary>
/// Поведение при длительном отсутствии соединения с FeatBit.
/// </summary>
public enum StaleOptionsPolicy
{
    /// <summary>
    /// Сохранять последний валидный снимок.
    /// </summary>
    KeepLastKnownGood,

    /// <summary>
    /// Перейти на локальный снимок, если он проходит текущую валидацию.
    /// </summary>
    UseLocal,
}

/// <summary>
/// Настройки интеграции, читаемые при запуске из секции FFlagConfiguration.
/// </summary>
public sealed class FeatBitOptions
{
    /// <summary>
    /// По умолчанию true. Значение false переводит интеграцию в режим LocalOnly.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Источник обновлений. По умолчанию Online.
    /// </summary>
    public FeatBitMode Mode { get; set; }

    /// <summary>
    /// Стабильный FeatBit key сервиса, обязательный в режиме Online.
    /// </summary>
    public string? ServiceKey { get; set; }

    /// <summary>
    /// Серверный секрет проекта и окружения FeatBit. Передавайте через источник секретов хоста.
    /// </summary>
    public string? EnvSecret { get; set; }

    /// <summary>
    /// Абсолютный адрес streaming с протоколом ws или wss.
    /// </summary>
    public Uri? StreamingUri { get; set; }

    /// <summary>
    /// Абсолютный адрес приёма событий с протоколом http или https.
    /// </summary>
    public Uri? EventUri { get; set; }

    /// <summary>
    /// Постоянные атрибуты сервиса для таргетинга. По умолчанию словарь пуст.
    /// </summary>
    public Dictionary<string, string> Attributes { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Общий бюджет начальной синхронизации, по умолчанию три секунды.
    /// </summary>
    public TimeSpan StartupWait { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Политика запуска Online для секций без валидного варианта к концу StartupWait.
    /// </summary>
    public FeatBitStartupFallback StartupFallback { get; set; }

    /// <summary>
    /// Интервал фоновой проверки состояния SDK, по умолчанию пять секунд.
    /// </summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Порог устаревания при недоступном SDK, по умолчанию пять минут.
    /// </summary>
    public TimeSpan StaleAfter { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Политика устаревания. По умолчанию сохраняется последний валидный снимок.
    /// </summary>
    public StaleOptionsPolicy StalePolicy { get; set; }

    /// <summary>
    /// Абсолютный каталог дискового кэша для данной реплики. По умолчанию кэш выключен.
    /// </summary>
    public string? CacheDirectory { get; set; }

    /// <summary>
    /// Стабильный идентификатор окружения FeatBit для изоляции кэша.
    /// </summary>
    public string? CacheEnvironmentKey { get; set; }

    /// <summary>
    /// Версия контракта кэша. Увеличьте при несовместимом изменении схемы.
    /// </summary>
    public string CacheSchemaVersion { get; set; } = "1";

    /// <summary>
    /// Предельный возраст записи от подтверждения транспорта, по умолчанию 24 часа.
    /// </summary>
    public TimeSpan CacheMaxAge { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Минимальный интервал между повторными сообщениями об одном сбое при фоновой проверке.
    /// </summary>
    public TimeSpan WarningInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Включает Debug-сообщения при сверке без изменения эффективного значения.
    /// </summary>
    public bool LogUnchanged { get; set; }
}

/// <summary>
/// Точки входа интеграции для ASP.NET Core и .NET Worker.
/// </summary>
public static class FeatBitOptionsExtensions
{
    /// <summary>
    /// Регистрирует проверку с идентификатором правила и ключом для диагностики.
    /// </summary>
    /// <param name="builder">Builder опций.</param>
    /// <param name="rule">Стабильный идентификатор правила без значений настроек.</param>
    /// <param name="configurationKey">Путь к ключу относительно секции без значения ключа.</param>
    /// <param name="predicate">Проверка эффективных опций.</param>
    public static OptionsBuilder<T> ValidateRule<T>(
        this OptionsBuilder<T> builder,
        string rule,
        string configurationKey,
        Func<T, bool> predicate
    )
        where T : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule);
        ArgumentException.ThrowIfNullOrWhiteSpace(configurationKey);
        ArgumentNullException.ThrowIfNull(predicate);

        builder.Services.AddSingleton<IValidateOptions<T>>(
            new NamedOptionsRule<T>(builder.Name, rule, configurationKey, predicate)
        );
        return builder;
    }

    /// <summary>
    /// Связывает тип настроек, секцию хоста и FeatBit JSON-флаг.
    /// </summary>
    /// <returns>
    /// Штатный OptionsBuilder для Validate, ValidateDataAnnotations и ValidateOnStart.
    /// </returns>
    public static OptionsBuilder<T> AddFeatBitOptions<T>(
        this IHostApplicationBuilder host,
        string sectionName,
        string flagKey
    )
        where T : class =>
        (FindRegistration(host) ?? host.AddFeatBitRemoteConfiguration()).AddOptions<T>(
            sectionName,
            flagKey
        );

    /// <summary>
    /// Регистрирует одну интеграцию FeatBit на хост и возвращает её builder.
    /// </summary>
    public static FeatBitRemoteConfigurationBuilder AddFeatBitRemoteConfiguration(
        this IHostApplicationBuilder host,
        string sectionName = "FFlagConfiguration",
        Action<FeatBitOptions>? configure = null
    )
    {
        ArgumentNullException.ThrowIfNull(host);
        FeatBitRemoteConfigurationBuilder.CheckSectionName(sectionName);

        var existing = FindRegistration(host);
        if (existing is not null)
        {
            if (
                !StringComparer.OrdinalIgnoreCase.Equals(existing.SectionName, sectionName)
                || (configure is not null && configure != existing.Configure)
            )
            {
                throw new InvalidOperationException(
                    "Conflicting FeatBit registration. Configure the integration once before registering options."
                );
            }

            return existing;
        }

        var registration = new FeatBitRemoteConfigurationBuilder(host, sectionName, configure);
        host.Services.AddSingleton(registration);
        host.Services.TryAddSingleton(TimeProvider.System);
        host.Services.AddSingleton<LaunchSettings>();
        host.Services.AddSingleton<RemoteOptionsWorker>();
        host.Services.AddHostedService(services =>
            services.GetRequiredService<RemoteOptionsWorker>()
        );
        host.Services.AddSingleton(provider => new FeatBitRemoteStatus(
            provider.GetServices<IRemoteSection>(),
            provider.GetRequiredService<RemoteOptionsWorker>()
        ));
        return registration;
    }

    /// <summary>
    /// Готовит конфигурацию до запуска хоста. Вызывайте после Build и до StartAsync или RunAsync,
    /// если удалённые опции используются в ValidateOnStart или конструкторах hosted services.
    /// </summary>
    public static Task InitializeFeatBitAsync(
        this IHost host,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(host);
        return host
            .Services.GetRequiredService<RemoteOptionsWorker>()
            .StartAsync(cancellationToken);
    }

    private static FeatBitRemoteConfigurationBuilder? FindRegistration(IHostApplicationBuilder host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.Services.LastOrDefault(service =>
                service.ServiceType == typeof(FeatBitRemoteConfigurationBuilder)
            )?.ImplementationInstance as FeatBitRemoteConfigurationBuilder;
    }
}

/// <summary>
/// Регистрирует типизированные секции и настраивает нативный клиент до запуска хоста.
/// </summary>
public sealed class FeatBitRemoteConfigurationBuilder
{
    private readonly IHostApplicationBuilder _host;
    private readonly List<IConfiguration> _overrides = [];
    private readonly List<(Type Type, string Section, string Flag)> _registrations = [];

    internal FeatBitRemoteConfigurationBuilder(
        IHostApplicationBuilder host,
        string sectionName,
        Action<FeatBitOptions>? configure
    )
    {
        _host = host;
        SectionName = sectionName;
        Configure = configure;
        Configuration = new PublishedConfiguration(host.Configuration, _overrides);
        host.Configuration.Add(Configuration);
    }

    internal string SectionName { get; }
    internal Action<FeatBitOptions>? Configure { get; }
    internal PublishedConfiguration Configuration { get; }
    internal string EnvironmentName => _host.Environment.EnvironmentName;
    internal Action<FbOptionsBuilder>? SdkConfiguration { get; private set; }
    internal FbOptions? NativeOptions { get; private set; }
    internal Func<
        IServiceProvider,
        FbOptions,
        CancellationToken,
        ValueTask<IFbClient>
    >? ClientFactory { get; private set; }
    internal bool OwnsClient { get; private set; } = true;

    /// <summary>
    /// Регистрирует секцию и возвращает штатный OptionsBuilder для валидации и конфигураторов.
    /// </summary>
    public OptionsBuilder<T> AddOptions<T>(string sectionName, string flagKey)
        where T : class
    {
        CheckSectionName(sectionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(flagKey);
        if (Overlaps(sectionName, SectionName))
        {
            throw new InvalidOperationException(
                $"Options section '{sectionName}' overlaps FeatBit bootstrap '{SectionName}'."
            );
        }

        foreach (var registration in _registrations)
        {
            if (
                registration.Type == typeof(T)
                && registration.Section.Equals(sectionName, StringComparison.OrdinalIgnoreCase)
                && registration.Flag == flagKey
            )
            {
                return _host.Services.AddOptions<T>();
            }

            if (registration.Type == typeof(T) || Overlaps(sectionName, registration.Section))
            {
                throw new InvalidOperationException(
                    $"Options type '{typeof(T).Name}' or section '{sectionName}' conflicts with '{registration.Type.Name}' in '{registration.Section}'."
                );
            }
        }

        if (typeof(T).IsAbstract || typeof(T).GetConstructor(Type.EmptyTypes) is null)
        {
            throw new ArgumentException(
                $"Options type '{typeof(T).Name}' requires a public parameterless constructor."
            );
        }

        _registrations.Add((typeof(T), sectionName, flagKey));
        var services = _host.Services;
        services.AddSingleton(provider => new RemoteSection<T>(
            provider,
            this,
            sectionName,
            flagKey
        ));
        services.AddSingleton<IRemoteSection>(provider =>
            provider.GetRequiredService<RemoteSection<T>>()
        );
        services.AddSingleton(provider => new OptionsMonitor<T>(
            provider.GetRequiredService<IOptionsFactory<T>>(),
            provider
                .GetServices<IOptionsChangeTokenSource<T>>()
                .Where(source => !string.IsNullOrEmpty(source.Name)),
            provider.GetRequiredService<IOptionsMonitorCache<T>>()
        ));
        services.AddSingleton<RemoteOptionsView<T>>();
        services.AddSingleton<IOptions<T>>(provider =>
            provider.GetRequiredService<RemoteOptionsView<T>>()
        );
        services.AddSingleton<IOptionsMonitor<T>>(provider =>
            provider.GetRequiredService<RemoteOptionsView<T>>()
        );
        services.AddScoped<IOptionsSnapshot<T>, RemoteOptionsSnapshot<T>>();
        return services.AddOptions<T>();
    }

    /// <summary>
    /// Добавляет независимый источник overrides с приоритетом выше стандартных env и CLI.
    /// </summary>
    public FeatBitRemoteConfigurationBuilder AddOverrideConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (ReferenceEquals(configuration, _host.Configuration))
        {
            throw new ArgumentException(
                "Supply an independent override configuration.",
                nameof(configuration)
            );
        }

        _overrides.Add(configuration);
        return this;
    }

    /// <summary>
    /// Настраивает штатный FbOptionsBuilder после применения параметров пакета.
    /// </summary>
    public FeatBitRemoteConfigurationBuilder ConfigureSdk(Action<FbOptionsBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        if (NativeOptions is not null)
        {
            throw new InvalidOperationException(
                "ConfigureSdk and UseSdkOptions are mutually exclusive."
            );
        }

        SdkConfiguration += configure;
        return this;
    }

    /// <summary>
    /// Использует готовые FbOptions для создания клиента, принадлежащего пакету.
    /// </summary>
    public FeatBitRemoteConfigurationBuilder UseSdkOptions(FbOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (NativeOptions is not null || SdkConfiguration is not null || ClientFactory is not null)
        {
            throw new InvalidOperationException("Choose one FeatBit SDK creation method.");
        }

        NativeOptions = options;
        return this;
    }

    /// <summary>
    /// Создаёт клиент через фабрику с доступом к DI, итоговым параметрам и токену остановки.
    /// </summary>
    /// <remarks>
    /// При ownsClient=false закрытие клиента остаётся ответственностью владельца фабрики.
    /// </remarks>
    public FeatBitRemoteConfigurationBuilder UseClientFactory(
        Func<IServiceProvider, FbOptions, CancellationToken, ValueTask<IFbClient>> factory,
        bool ownsClient = false
    )
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (ClientFactory is not null || NativeOptions is not null)
        {
            throw new InvalidOperationException("Choose one FeatBit SDK creation method.");
        }

        ClientFactory = factory;
        OwnsClient = ownsClient;
        return this;
    }

    internal static void CheckSectionName(string sectionName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);
        if (sectionName.Split(ConfigurationPath.KeyDelimiter).Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException(
                "Each configuration path segment must have a name.",
                nameof(sectionName)
            );
        }
    }

    internal static bool Overlaps(string left, string right) =>
        left.Equals(right, StringComparison.OrdinalIgnoreCase)
        || left.StartsWith(
            right + ConfigurationPath.KeyDelimiter,
            StringComparison.OrdinalIgnoreCase
        )
        || right.StartsWith(
            left + ConfigurationPath.KeyDelimiter,
            StringComparison.OrdinalIgnoreCase
        );
}
