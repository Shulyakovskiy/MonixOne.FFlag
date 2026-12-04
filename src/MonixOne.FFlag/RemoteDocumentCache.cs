using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MonixOne.FFlag;

internal sealed class RemoteDocumentCache
{
    private const int MaxFileLength = 2 * 1024 * 1024;
    private readonly string _identity;
    private readonly string _path;
    private readonly TimeSpan _maxAge;

    public RemoteDocumentCache(
        FeatBitRemoteConfigurationBuilder registration,
        FeatBitOptions options,
        string section,
        string flag,
        Type type
    )
    {
        _identity = Hash(
            JsonSerializer.Serialize(
                new
                {
                    registration.EnvironmentName,
                    options.CacheEnvironmentKey,
                    options.CacheSchemaVersion,
                    options.ServiceKey,
                    Attributes = options.Attributes.OrderBy(
                        pair => pair.Key,
                        StringComparer.Ordinal
                    ),
                    Section = section.ToUpperInvariant(),
                    Flag = flag,
                    Type = type.FullName,
                }
            )
        );
        _path = Path.Combine(options.CacheDirectory!, _identity + ".json");
        _maxAge = options.CacheMaxAge;
    }

    public string? Read(DateTimeOffset now)
    {
        FileStream stream;
        try
        {
            stream = File.OpenRead(_path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }

        using (stream)
        {
            if (stream.Length is <= 0 or > MaxFileLength)
            {
                throw new InvalidDataException("CacheSize");
            }

            var entry = JsonSerializer.Deserialize<Entry>(stream);
            if (
                entry?.Json is null
                || entry.Json.Length > OptionsDocument.MaxLength
                || entry.Identity != _identity
                || entry.Digest != Digest(entry.ConfirmedUtc, entry.Json)
            )
            {
                throw new InvalidDataException("CacheIdentityOrIntegrity");
            }

            if (entry.ConfirmedUtc > now || now - entry.ConfirmedUtc > _maxAge)
            {
                throw new InvalidDataException("CacheExpired");
            }

            return entry.Json;
        }
    }

    public void Write(string json, DateTimeOffset confirmedUtc)
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            var mode = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
            };
            if (!OperatingSystem.IsWindows())
            {
                mode.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var stream = new FileStream(temporary, mode))
            {
                JsonSerializer.Serialize(
                    stream,
                    new Entry(_identity, confirmedUtc, json, Digest(confirmedUtc, json))
                );
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private string Digest(DateTimeOffset confirmedUtc, string json) =>
        Hash(
            JsonSerializer.Serialize(
                new
                {
                    _identity,
                    confirmedUtc,
                    json,
                }
            )
        );

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed record Entry(
        string Identity,
        DateTimeOffset ConfirmedUtc,
        string Json,
        string Digest
    );
}
