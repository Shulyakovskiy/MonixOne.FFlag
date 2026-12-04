using System.Diagnostics.Metrics;
using FeatBit.Sdk.Server;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace MonixOne.FFlag;

/// <summary>
/// Происхождение принятой конфигурации секции.
/// </summary>
public enum FeatBitOptionsSource
{
    /// <summary>
    /// Локальные настройки хоста.
    /// </summary>
    Local,

    /// <summary>
    /// Ранее сохранённый удалённый документ.
    /// </summary>
    DiskCache,

    /// <summary>
    /// Вариант, вычисленный офлайн-клиентом SDK.
    /// </summary>
    OfflineBootstrap,

    /// <summary>
    /// Вариант, вычисленный онлайн-клиентом SDK.
    /// </summary>
    FeatBit,
}

/// <summary>
/// Согласованный диагностический снимок одной секции.
/// </summary>
/// <param name="Section">
/// Имя секции конфигурации хоста.
/// </param>
/// <param name="FlagKey">
/// Ключ JSON-флага.
/// </param>
/// <param name="Source">
/// Источник принятой конфигурации.
/// </param>
/// <param name="Revision">
/// Ревизия эффективного значения в текущем процессе.
/// </param>
/// <param name="AcceptedUtc">
/// Время последнего изменения эффективного значения.
/// </param>
/// <param name="CheckedUtc">
/// Время последней фоновой проверки SDK или локальной конфигурации.
/// </param>
/// <param name="TransportUpdateUtc">
/// Время последнего наблюдавшегося события синхронизации SDK.
/// </param>
/// <param name="DegradedSinceUtc">
/// Начало текущей деградации, если она обнаружена.
/// </param>
/// <param name="ErrorCode">
/// Безопасная категория последнего отказа секции.
/// </param>
public sealed record FeatBitSectionStatus(
    string Section,
    string FlagKey,
    FeatBitOptionsSource Source,
    long Revision,
    DateTimeOffset AcceptedUtc,
    DateTimeOffset? CheckedUtc,
    DateTimeOffset? TransportUpdateUtc,
    DateTimeOffset? DegradedSinceUtc,
    string? ErrorCode
);

/// <summary>
/// Диагностика принятых настроек и доступ к тому же SDK-клиенту.
/// </summary>
public sealed class FeatBitRemoteStatus
{
    private readonly IRemoteSection[] _sections;
    private readonly RemoteOptionsWorker _worker;

    internal FeatBitRemoteStatus(IEnumerable<IRemoteSection> sections, RemoteOptionsWorker worker)
    {
        _sections = [.. sections];
        _worker = worker;
    }

    /// <summary>
    /// Клиент SDK после создания. Приложение использует установленный контракт владения клиентом.
    /// </summary>
    public IFbClient? Client => _worker.Client;

    /// <summary>
    /// Конкретный клиент SDK, если интеграция использует FbClient.
    /// </summary>
    public FbClient? NativeClient => Client as FbClient;

    /// <summary>
    /// Возвращает последнюю опубликованную диагностику секций без I/O.
    /// </summary>
    public IReadOnlyList<FeatBitSectionStatus> GetSections() =>
        [.. _sections.Select(section => section.Status).OfType<FeatBitSectionStatus>()];
}

/// <summary>
/// Проверка готовности, сообщающая Degraded при использовании fallback.
/// </summary>
public sealed class FeatBitRemoteReadiness(FeatBitRemoteStatus status) : IHealthCheck
{
    /// <summary>
    /// Читает опубликованную диагностику без обращения к FeatBit.
    /// </summary>
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default
    ) =>
        Task.FromResult(
            status.GetSections().Any(section => section.DegradedSinceUtc is not null)
                ? HealthCheckResult.Degraded(
                    "FeatBit is using a fallback or retaining the last accepted options."
                )
                : HealthCheckResult.Healthy()
        );
}

internal static class RemoteMetrics
{
    private static readonly Meter _meter = new("MonixOne.FFlag", "0.1.0");
    public static readonly Counter<long> Accepted = _meter.CreateCounter<long>(
        "fflag.options.accepted"
    );
    public static readonly Counter<long> Rejected = _meter.CreateCounter<long>(
        "fflag.options.rejected"
    );
    public static readonly Counter<long> Fallback = _meter.CreateCounter<long>(
        "fflag.options.fallback"
    );
}

internal sealed class SafeRemoteException(Exception error)
    : Exception($"FeatBit operation failed ({error.GetType().FullName}).")
{
    public override string? StackTrace { get; } = error.StackTrace;
}
