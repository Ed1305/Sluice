using System.Text.RegularExpressions;

namespace Sluice.Spider;

/// <summary>
/// Shell-style wildcards (* and ?) for URL filters, because that is what users expect from
/// a filter box and a full regex is a trap for anyone who has not written one before.
/// </summary>
public static class Wildcard
{
    private static readonly Dictionary<string, Regex> Cache = new();
    private static readonly object Sync = new();

    public static bool Matches(string input, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return true;

        Regex regex;
        lock (Sync)
        {
            if (!Cache.TryGetValue(pattern, out regex!))
            {
                var escaped = Regex.Escape(pattern)
                    .Replace("\\*", ".*", StringComparison.Ordinal)
                    .Replace("\\?", ".", StringComparison.Ordinal);
                regex = new Regex("^" + escaped + "$",
                    RegexOptions.IgnoreCase | RegexOptions.Compiled);
                Cache[pattern] = regex;
            }
        }
        return regex.IsMatch(input);
    }

    public static bool MatchesAny(string input, IEnumerable<string> patterns) =>
        patterns.Any(p => Matches(input, p));
}
