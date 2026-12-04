using Microsoft.Extensions.Options;

namespace MonixOne.FFlag;

internal sealed class NamedOptionsRule<T>(
    string name,
    string rule,
    string configurationKey,
    Func<T, bool> predicate
) : ValidateOptions<T>(name, predicate, $"Rule '{rule}' failed for '{configurationKey}'.")
    where T : class
{
    public string Rule { get; } = rule;
    public string ConfigurationKey { get; } = configurationKey;
}

internal sealed record OptionsIssue(
    string Rule,
    string Key,
    Exception? Error = null,
    string? Detail = null
);

internal sealed class OptionsRejection(
    string stage,
    string code,
    IReadOnlyList<OptionsIssue> issues
) : Exception(code)
{
    public string Stage { get; } = stage;
    public string Code { get; } = code;
    public IReadOnlyList<OptionsIssue> Issues { get; } = issues;
}
