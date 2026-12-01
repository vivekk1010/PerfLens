using System.Text.RegularExpressions;

namespace PerfLens.Browser.Internal;

/// <summary>Expands {{name}} placeholders (captured at login) in page paths, journey start paths and Goto values.</summary>
internal static partial class UrlVariables
{
    public const string FinalUrl = "login.finalUrl";

    [GeneratedRegex(@"\{\{\s*([A-Za-z_][A-Za-z0-9_.]*)\s*\}\}")]
    private static partial Regex Placeholder();

    public static bool HasPlaceholders(string? value) => value is not null && Placeholder().IsMatch(value);

    /// <summary>Replaces known placeholders; unknown ones are left as-is and reported through <paramref name="missing"/>.</summary>
    public static string Expand(string value, IReadOnlyDictionary<string, string> variables, ICollection<string>? missing = null) =>
        Placeholder().Replace(value, m =>
        {
            if (variables.TryGetValue(m.Groups[1].Value, out var v)) return v;
            missing?.Add(m.Groups[1].Value);
            return m.Value;
        });
}
