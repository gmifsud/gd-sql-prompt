using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using SqlCompanion.Engine.Analysis;

namespace SqlCompanion.Cli;

/// <summary>
/// The rule configuration (ANA-007) for each analysed file: the one given with <c>--config</c>, else the nearest
/// project file. Strict, unlike the editor: a file with a mistake in it stops the run, so a build never passes because
/// a rule id was misspelt.
/// </summary>
public sealed class RuleConfigurationFiles(string? explicitFile)
{
    private readonly Dictionary<string, (RuleConfiguration? Configuration, string? Problem)> _read = new(StringComparer.Ordinal);

    public bool TryGetFor(string script, [NotNullWhen(true)] out RuleConfiguration? configuration, [NotNullWhen(false)] out string? problem)
    {
        var path = explicitFile is null ? RuleConfiguration.FindProjectFile(Path.GetDirectoryName(Path.GetFullPath(script))) : Path.GetFullPath(explicitFile);
        if (path is null)
        {
            (configuration, problem) = (RuleConfiguration.Default, null);
            return true;
        }

        if (!_read.TryGetValue(path, out var result))
        {
            result = Read(path);
            _read[path] = result;
        }

        (configuration, problem) = result;
        return configuration is not null;
    }

    private static (RuleConfiguration? Configuration, string? Problem) Read(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var configuration = RuleConfiguration.Parse(stream, Path.GetDirectoryName(path));
            return configuration.Problems.IsEmpty ? (configuration, null) : (null, $"'{path}': {string.Join("; ", configuration.Problems)}.");
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return (null, $"cannot read '{path}': {exception.Message}");
        }
    }
}
