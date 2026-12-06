using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Configuration;

namespace MonixOne.FFlag;

internal static class OptionsDocument
{
    internal const int MaxLength = 256 * 1024;

    internal static readonly JsonSerializerOptions Serializer = new()
    {
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    public static T Read<T>(string json)
        where T : class
    {
        if (json.Length > MaxLength)
        {
            throw new JsonException("Remote document is too large.");
        }

        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("The remote document must be a JSON object.");
        }

        CheckKeys(document.RootElement);
        // Deserialize before overrides to enforce the remote contract, including required members.
        return document.RootElement.Deserialize<T>(Serializer)!;
    }

    public static T ApplyOverrides<T>(T value, IConfigurationSection overrides)
        where T : class
    {
        if (!overrides.GetChildren().Any())
        {
            return value;
        }

        var normalized = JsonSerializer.SerializeToNode(value, Serializer);
        var effective = Overlay(normalized, overrides, typeof(T));
        return effective.Deserialize<T>(Serializer)!;
    }

    public static IReadOnlyDictionary<string, PublishedValue> Flatten<T>(
        string section,
        JsonNode node
    )
    {
        var values = new Dictionary<string, PublishedValue>(StringComparer.OrdinalIgnoreCase);
        Flatten(node, section, values, Serializer.GetTypeInfo(typeof(T)), isSection: true);
        return values;
    }

    private static void CheckKeys(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                if (
                    property.Name.Length == 0
                    || property.Name.Contains(':')
                    || !keys.Add(property.Name)
                )
                {
                    throw new JsonException(
                        "JSON object keys must be unique and valid configuration path segments."
                    );
                }

                CheckKeys(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                CheckKeys(item);
            }
        }
    }

    private static JsonNode? Overlay(JsonNode? value, IConfigurationSection overrides, Type type)
    {
        if (overrides.Value is not null)
        {
            try
            {
                return JsonSerializer.SerializeToNode(overrides.Get(type), type, Serializer);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                throw new OptionsRejection(
                    "ApplyOverrides",
                    "OptionsConfigurationFailed",
                    [new("ConvertOverrideValue", overrides.Path, error)]
                );
            }
        }

        type = Nullable.GetUnderlyingType(type) ?? type;
        var metadata = Serializer.GetTypeInfo(type);
        var children = overrides.GetChildren();
        switch (metadata.Kind)
        {
            case JsonTypeInfoKind.Object:
                var obj = value as JsonObject ?? [];
                foreach (var child in children)
                {
                    var property = metadata.Properties.FirstOrDefault(candidate =>
                        candidate.Set is not null
                        && candidate.Name.Equals(child.Key, StringComparison.OrdinalIgnoreCase)
                    );
                    if (property is not null)
                    {
                        obj[property.Name] = Overlay(
                            obj[property.Name],
                            child,
                            property.PropertyType
                        );
                    }
                }
                return obj;

            case JsonTypeInfoKind.Dictionary:
                var dictionary = value as JsonObject ?? [];
                var dictionaryShape = type.GetInterfaces()
                    .Prepend(type)
                    .FirstOrDefault(candidate =>
                        candidate.IsGenericType
                        && (
                            candidate.GetGenericTypeDefinition() == typeof(IDictionary<,>)
                            || candidate.GetGenericTypeDefinition()
                                == typeof(IReadOnlyDictionary<,>)
                        )
                    );
                var valueType = dictionaryShape?.GetGenericArguments()[1]
                    ?? throw new InvalidOperationException(
                        "Dictionary overrides require a typed dictionary."
                    );

                foreach (var child in children)
                {
                    var key = dictionary
                        .Select(pair => pair.Key)
                        .FirstOrDefault(item =>
                            item.Equals(child.Key, StringComparison.OrdinalIgnoreCase)
                        )
                        ?? child.Key;
                    dictionary[key] = Overlay(dictionary[key], child, valueType);
                }
                return dictionary;

            case JsonTypeInfoKind.Enumerable:
                var array = value as JsonArray ?? [];
                var elementType = (
                    type.IsArray
                        ? type.GetElementType()
                        : type.GetInterfaces()
                            .Prepend(type)
                            .FirstOrDefault(candidate =>
                                candidate.IsGenericType
                                && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                            )
                            ?.GetGenericArguments()[0]
                )
                    ?? throw new InvalidOperationException(
                        "Collection overrides require a typed collection."
                    );

                foreach (var child in children)
                {
                    if (
                        !int.TryParse(
                            child.Key,
                            NumberStyles.None,
                            CultureInfo.InvariantCulture,
                            out var index
                        )
                        || index > array.Count
                    )
                    {
                        throw new OptionsRejection(
                            "ApplyOverrides",
                            "OptionsConfigurationFailed",
                            [new("ConsecutiveZeroBasedIndices", child.Path)]
                        );
                    }

                    if (index == array.Count)
                    {
                        array.Add(Overlay(null, child, elementType));
                    }
                    else
                    {
                        array[index] = Overlay(array[index], child, elementType);
                    }
                }
                return array;

            default:
                return value;
        }
    }

    private static void Flatten(
        JsonNode? node,
        string key,
        Dictionary<string, PublishedValue> values,
        JsonTypeInfo? metadata = null,
        bool isSection = false
    )
    {
        if (node is JsonValue scalar)
        {
            values.Add(
                key,
                new(scalar.TryGetValue<string>(out var text) ? text : scalar.ToJsonString(), true)
            );
            return;
        }

        // A typed object contributes its own properties. Collections and opaque values replace
        // the branch, including children that disappeared from the new snapshot.
        var properties = metadata?.Kind == JsonTypeInfoKind.Object ? metadata.Properties : null;
        var mergeChildren = node is JsonObject && (isSection || properties is not null);
        values.Add(key, new(null, ReplaceChildren: !mergeChildren));
        if (node is JsonObject obj)
        {
            foreach (var (name, value) in obj)
            {
                if (name.Length == 0 || name.Contains(':'))
                {
                    throw new JsonException("Invalid configuration path segment.");
                }

                var property = properties?.FirstOrDefault(property => property.Name == name);
                var childMetadata =
                    value is JsonObject && property is { CustomConverter: null }
                        ? Serializer.GetTypeInfo(
                            Nullable.GetUnderlyingType(property.PropertyType)
                                ?? property.PropertyType
                        )
                        : null;
                Flatten(value, ConfigurationPath.Combine(key, name), values, childMetadata);
            }
        }
        else if (node is JsonArray array)
        {
            for (var index = 0; index < array.Count; index++)
            {
                Flatten(
                    array[index],
                    ConfigurationPath.Combine(key, index.ToString(CultureInfo.InvariantCulture)),
                    values
                );
            }
        }
    }
}
