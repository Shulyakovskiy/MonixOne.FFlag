using Microsoft.Extensions.Options;

namespace MonixOne.FFlag;

/// <summary>
/// Opts this validator into logging its failure messages in FeatBit diagnostics.
/// Return only safe messages. Never include option values, user input, or exception text.
/// Thrown exceptions remain redacted.
/// </summary>
public interface ITrustedOptionsValidator<T> : IValidateOptions<T>
    where T : class;
