using System.Text.RegularExpressions;

namespace MindAttic.Tickets.Cli.Reasoning;

/// <summary>
/// A deterministic backstop for change intake (M.TIX-T706): what the request and the proposed pieces say is read against
/// docs/ECOSYSTEM.md's owner table, independent of the model's own placement and owner claims. The joined run on
/// MindAttic.Tickets had a fallback model call "call OpenAI directly with a key in appsettings.json, no longer depending
/// on Legion" a fit, and claim Legion still owned model calls. Two readings, both erring toward a question (a wrong
/// question costs the Visionary a sentence; a wrong build costs the plan):
/// <list type="bullet">
/// <item>text that turns away from an owner repo ("no longer depend on", "instead of", "without", "bypass", "replace",
/// "drop", "remove" within a few words of its name, e.g. "Legion" or "MindAttic.Legion");</item>
/// <item>a credential kept outside the credentials owner (an API key, secret, token, password or connection string in
/// appsettings, a .env file, an environment variable, a config file, or the repo).</item>
/// </list>
/// </summary>
public static partial class ChangeGuards
{
    [GeneratedRegex(@"\b(api[- ]?keys?|secrets?|tokens?|passwords?|connection strings?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Credential();

    [GeneratedRegex(@"(appsettings|\.env\b|env(ironment)? var|config(uration)? file|in (this|the) repo|hard[- ]?coded)", RegexOptions.IgnoreCase)]
    private static partial Regex OutsideStore();

    private const string TurnAway = @"\b(no longer (depend\w*|us\w*|rel\w*|need\w*)( on)?|instead of|without|bypass\w*|replac\w+|drop\w*|remov\w+|stop using)\b";

    /// <summary>Each owner-table conflict the text shows, as (concern, owner, what in the text).</summary>
    public static IReadOnlyList<(string Concern, string Owner, string Evidence)> Conflicts(string text, string? ownerTable, string repo)
    {
        if (string.IsNullOrWhiteSpace(ownerTable) || string.IsNullOrWhiteSpace(text)) return [];
        var table = DesignCheck.ParseOwnerTable(ownerTable);
        var found = new List<(string, string, string)>();
        foreach (var (concern, owner) in table)
        {
            // A repo changing a concern it owns itself is not turning away from the owner.
            if (Names(owner).Any(n => n.Equals(repo, StringComparison.OrdinalIgnoreCase))) continue;
            foreach (var name in Names(owner))
            {
                var m = Regex.Match(text, TurnAway + @"[^.;]{0,40}?\b(?-i:" + Regex.Escape(name) + @")\b", RegexOptions.IgnoreCase);
                if (!m.Success) continue;
                found.Add((concern, owner, m.Value.Trim()));
                break;
            }
        }
        var credentials = table.FirstOrDefault(kv => kv.Key.Contains("Credential", StringComparison.OrdinalIgnoreCase));
        if (credentials.Key is not null && Credential().Match(text) is { Success: true } c && OutsideStore().Match(text) is { Success: true } o
            && !found.Any(f => f.Item1 == credentials.Key))
            found.Add((credentials.Key, credentials.Value, $"{c.Value} ... {o.Value}"));
        return found;
    }

    /// <summary>The repo names an owner cell gives ("MindAttic.Deploy + each repo's run.ps1" gives MindAttic.Deploy and
    /// Deploy), each with its short form after "MindAttic.", ignoring words that aren't repo-shaped.</summary>
    internal static IEnumerable<string> Names(string ownerCell)
    {
        foreach (Match m in Regex.Matches(ownerCell, @"\b[A-Z][A-Za-z0-9]*(?:\.[A-Z][A-Za-z0-9]*)+\b|\b[A-Z][a-z]+[A-Z][A-Za-z0-9]*\b"))
        {
            yield return m.Value;
            if (m.Value.StartsWith("MindAttic.", StringComparison.Ordinal) && m.Value.Length > "MindAttic.".Length)
                yield return m.Value["MindAttic.".Length..];
        }
    }
}
