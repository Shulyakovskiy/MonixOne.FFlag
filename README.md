# MonixOne.FFlag

NuGet-пакет для ASP.NET Core и .NET Worker на .NET 8+. Доставляет типизированные настройки через JSON-флаги FeatBit. Закреплённая зависимость — [FeatBit.ServerSdk 2.1.1](https://www.nuget.org/packages/FeatBit.ServerSdk/2.1.1).

## Подключение

```sh
dotnet add package MonixOne.FFlag
```

```csharp
using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using MonixOne.FFlag;

var builder = WebApplication.CreateBuilder(args);
builder.AddFeatBitOptions<SearchOptions>("Search", "location-search-settings")
    .ValidateDataAnnotations()
    .Validate(x => x.MaxResults * 5 < x.TimeoutMs, "Search exceeds the timeout budget.")
    .ValidateOnStart();

var app = builder.Build();
app.MapGet("/search/options", (IOptions<SearchOptions> settings) => settings.Value);
app.Run();

public sealed class SearchOptions
{
    [Range(1, 200)]
    public required int MaxResults { get; init; }
    [Range(100, 10_000)]
    public required int TimeoutMs { get; init; }
}
```

Метод возвращает штатный `OptionsBuilder<T>`. Та же регистрация работает на `Host.CreateApplicationBuilder(args)`. Регистрируйте источники конфигурации хоста до вызова метода. Тип должен быть классом с публичным конструктором без аргументов и сериализуемыми свойствами.

```json
{
  "FFlagConfiguration": {
    "Enabled": true,
    "Mode": "Online",
    "ServiceKey": "location-service",
    "StreamingUri": "wss://eval.example.org",
    "EventUri": "https://eval.example.org"
  },
  "Search": {
    "MaxResults": 20,
    "TimeoutMs": 2000
  }
}
```

Передайте server secret через `FFlagConfiguration__EnvSecret`. Адреса выше демонстрационные. `FFlagConfiguration__Enabled=false` включает локальную конфигурацию без FeatBit. Это параметр запуска, его изменение применяется после перезапуска.

В FeatBit создайте JSON-флаг с ключом `location-search-settings` и значением `{"maxResults":50,"timeoutMs":1500}`. Валидный вариант OFF тоже применяется. `IOptions<T>.Value` и `IOptionsMonitor<T>.CurrentValue` возвращают актуальный снимок. Сохраняйте его один раз на операцию и считайте объект и его вложенные коллекции доступными только для чтения. Snapshot по умолчанию фиксирует версию при первом чтении в scope. Именованные options обслуживает штатный .NET Options. `IConfiguration` получает те же значения и reload после публикации, но серия отдельных чтений строковых ключей может пересечь обновление.

## Приоритет и проверка

| От низшего к высшему | Источник |
|---|---|
| 1 | Локальные настройки хоста и значения инициализаторов |
| 2 | Полный удалённый документ или допустимый дисковый снимок |
| 3 | Переменные окружения, затем CLI, затем независимые конфигурации из `AddOverrideConfiguration` в порядке регистрации |

При полном удалённом документе отсутствующий необязательный ключ получает значение по умолчанию типа. Массив приходит целиком. Override конкретного индекса применяется после этого. `required` и `[JsonRequired]` проверяются по исходному удалённому документу. Имена JSON-свойств сравниваются без учёта регистра. Поддерживаются словари с ключами, пригодными для путей `IConfiguration`; двоеточие, пустые и неоднозначные по регистру ключи отклоняются. Публичные свойства должны представлять читаемую и сериализуемую конфигурацию, пользовательские конвертеры и валидаторы должны быть детерминированными и потокобезопасными. Для bind-путей используйте имена сериализуемых свойств. Вложенная форма с custom JSON-конвертером заменяется явным scalar override, если этот тип поддерживает .NET Binder.

| Отказ | Реакция |
|---|---|
| Неверные параметры подключения или отсутствует валидный начальный снимок | Ошибка запуска с именем секции или параметра |
| Сервер недоступен при старте | Локальные данные или валидный кэш. Работа SDK продолжается после истечения бюджета старта |
| Флаг отсутствует, сменил тип или документ не прошёл валидацию | Секция сохраняет принятый снимок. Другие секции обновляются независимо |
| Разрыв связи | Сохраняется последний принятый снимок. С `UseLocal` после `StaleAfter` применяется заново проверенный локальный снимок |
| Повреждение, просрочка или отказ записи кэша | Предупреждение и продолжение с доступным валидным снимком |

## Параметры запуска

| Ключ в `FFlagConfiguration` | Значение по умолчанию и назначение |
|---|---|
| `Enabled` | `true`. `false` переводит интеграцию в `LocalOnly` |
| `Mode` | `Online`. Доступны `Offline` для SDK bootstrap и `LocalOnly` для локальных значений |
| `ServiceKey`, `Attributes` | Ключ обязателен для Online. Атрибуты контекста сервиса по умолчанию пусты |
| `EnvSecret`, `StreamingUri`, `EventUri` | Обязательны для Online. URI абсолютные, соответственно `ws/wss` и `http/https` |
| `StartupWait` | 3 секунды. Единый бюджет начального ожидания хостом, 0 запускает хост сразу |
| `RefreshInterval` | 5 секунд. Интервал проверки статуса и локальных данных SDK в Online. `DataChanged` запускает сверку сразу |
| `StaleAfter`, `StalePolicy` | 5 минут, `KeepLastKnownGood`. Альтернативная политика `UseLocal` |
| `CacheDirectory`, `CacheEnvironmentKey` | Без каталога кэш выключен. Для включения задайте абсолютный каталог, отдельный на реплику, и стабильный идентификатор окружения FeatBit |
| `CacheMaxAge`, `CacheSchemaVersion` | 24 часа, `1`. При несовместимом изменении схемы увеличьте версию |
| `WarningInterval`, `LogUnchanged` | 1 минута для повторов ошибок, `false` для Debug-сообщений об отсутствии изменений |

Длительности задаются строками `TimeSpan`, например `00:00:03`. Кэш содержит удалённый документ без deployment overrides, секретов подключения и служебных токенов. Используйте кэш для флагов с несекретным содержимым. Целостность проверяется по SHA-256, файл заменяется атомарно. Время проверки SDK может обновляться без подтверждения транспорта. Поле `TransportUpdateUtc` отмечает последнее полученное событие SDK. Метрики публикуются через Meter `MonixOne.FFlag`, причину и источник можно получить через `FeatBitRemoteStatus.GetSections()`. При необходимости добавьте `AddHealthChecks().AddCheck<FeatBitRemoteReadiness>("featbit-options")`.

## Нативный SDK

```csharp
var remote = builder.AddFeatBitRemoteConfiguration();
remote.ConfigureSdk(sdk => sdk.DisableEvents(true));
remote.AddOptions<SearchOptions>("Search", "location-search-settings");
```

| Возможность SDK 2.1.1 | Как использовать и где проверено |
|---|---|
| Streaming, events, логирование, ожидание и retry SDK | `ConfigureSdk(Action<FbOptionsBuilder>)`. Локальные WebSocket-тесты проходят через реальный SDK |
| Offline bootstrap | `sdk.UseJsonBootstrapProvider(json)` в режиме Offline. Тесты проверяют ON и OFF |
| Публичные свойства native options | `UseSdkOptions(FbOptions)` |
| Собственный способ создания | `UseClientFactory((services, nativeOptions, cancellationToken) => ...)`. Фабрика проверяет собственные параметры, использует отмену. Внешний клиент по умолчанию закрывает владелец, для передачи владения задайте `ownsClient: true` |
| Evaluation, детализация, tracking, flush | `FeatBitRemoteStatus.Client` и `NativeClient`. Свойства возвращают тот же клиент, пока он существует. Потребитель может привести `Client` к типу собственной фабрики |
| Завершение | Владелец вызывает штатный `CloseAsync`. Offline-тест проверяет состояние Closed после остановки хоста |

Native logging по умолчанию выключено. При передаче `LoggerFactory` безопасность вывода SDK зависит от настройки логирования приложения. `Off`, `Fallthrough`, `TargetMatch` и `RuleMatch` считаются успешной evaluation. `ClientNotReady`, `WrongType` и `Error` сохраняют последний принятый снимок. Отсутствующий флаг диагностируется отдельно. Пакет не читает FeatBit по сети из request path.

## Проверки и сборка

```sh
dotnet build MonixOne.FFlag.sln -c Release
dotnet test MonixOne.FFlag.sln -c Release
dotnet pack src/MonixOne.FFlag/MonixOne.FFlag.csproj -c Release -o artifacts
```

`make hooks-install` включает `.githooks` в текущем Git-клоне и восстанавливает CSharpier. Pre-commit проверяет whitespace diff и форматирование staged-снимка. Исправление — `make format` с последующим добавлением исправленных файлов в индекс.

```sh
dotnet run --project src/MonixOne.FFlag.Demo
```

Для проверки с тестовым FeatBit установите `FFlagConfiguration__Mode=Online`, `FFlagConfiguration__ServiceKey`, `FFlagConfiguration__EnvSecret`, `FFlagConfiguration__StreamingUri` и `FFlagConfiguration__EventUri` в окружении запуска demo. Откройте `/search/options` и `/diagnostics/featbit`. Включите JSON-флаг, поменяйте значение, выключите с валидным OFF-вариантом и повторите запросы. Некорректный вариант должен оставить предыдущий снимок, а диагностика — показать отказ.

## GitHub Actions

`CI` на push и pull request проверяет форматирование, собирает решение, запускает тесты и упаковывает NuGet. `Publish package` повторно запускает тесты на коммите, полученном при слиянии PR в `main`, и только после успеха публикует пакет на nuget.org. Оба workflow завершаются ошибкой, если найдено ноль тестов.

Перед первой публикацией создайте GitHub environment `production` и добавьте в него секрет `NUGET_USER` с именем профиля nuget.org. В политике [NuGet Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing) укажите владельца `Shulyakovskiy`, репозиторий `MonixOne.FFlag`, файл `publish.yml` и environment `production`. Для первой публикации политика должна разрешать создание пакета `MonixOne.FFlag`. Для следующих релизов меняйте `Version` в `MonixOne.FFlag.csproj`.
