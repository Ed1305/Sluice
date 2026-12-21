namespace Sluice.Spider;

/// <summary>
/// A small robots.txt reader: the Disallow and Allow rules for our user-agent, falling back
/// to the "*" group. Not the whole spec, but the part that says "do not crawl this".
/// </summary>
public sealed class RobotsTxt
{
    private readonly List<(string Path, bool Allow)> _rules = new();
    public bool FetchFailed { get; private init; }

    public static RobotsTxt Permissive() => new() { FetchFailed = true };

    public static RobotsTxt Parse(string text, string userAgent)
    {
        var robots = new RobotsTxt();
        var agentToken = userAgent.Split('/')[0].Trim().ToLowerInvariant();

        bool inStar = false, inUs = false;
        var starRules = new List<(string, bool)>();
        var ourRules = new List<(string, bool)>();

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Split('#')[0].Trim();
            if (line.Length == 0) continue;

            int colon = line.IndexOf(':');
            if (colon < 0) continue;

            var field = line[..colon].Trim().ToLowerInvariant();
            var value = line[(colon + 1)..].Trim();

            if (field == "user-agent")
            {
                var agent = value.ToLowerInvariant();
                inStar = agent == "*";
                inUs = agent.Contains(agentToken, StringComparison.Ordinal) && agentToken.Length > 0;
                continue;
            }

            if (field is not ("disallow" or "allow")) continue;
            bool allow = field == "allow";

            if (inUs) ourRules.Add((value, allow));
            else if (inStar) starRules.Add((value, allow));
        }

        // A group naming us wins outright over the catch-all group.
        robots._rules.AddRange(ourRules.Count > 0 ? ourRules : starRules);
        return robots;
    }

    public bool IsAllowed(string path)
    {
        if (FetchFailed || _rules.Count == 0) return true;

        // Longest matching rule wins, which is how the de-facto standard resolves conflicts.
        (string Path, bool Allow)? best = null;
        foreach (var rule in _rules)
        {
            if (rule.Path.Length == 0) continue;
            if (!path.StartsWith(rule.Path, StringComparison.OrdinalIgnoreCase)) continue;
            if (best is null || rule.Path.Length > best.Value.Path.Length) best = rule;
        }
        return best?.Allow ?? true;
    }
}
