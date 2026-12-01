using System.Text.Json;

namespace MindAttic.Tickets.Cli.Reasoning;

/// <summary>A requires link the model says should exist between two existing tickets.</summary>
public sealed record LinkProposal(string From, string Requires, string Reason);

/// <summary>A story the model says is missing: a membrane (joining work) or one the container's acceptance needs.</summary>
public sealed record StoryProposal(string Kind, string? Name, string Summary, string Reason, IReadOnlyList<string> Requires);

/// <summary>What <c>tickets gaps</c> proposes, plus what it threw away and why (an unknown ID, a bad kind).</summary>
public sealed record GapsResult(IReadOnlyList<LinkProposal> Links, IReadOnlyList<StoryProposal> Stories, IReadOnlyList<string> Dropped);

/// <summary>
/// Turns model replies into plan changes (M.TIX-T549, M.TIX-T550). Deterministic: the same reply always gives the same
/// result, and nothing the model says reaches the database unless it names tickets the prompt showed.
/// </summary>
public static class PlanResponses
{
    public const string DesignHeading = "## Design";
    public const string MembraneKind = "membrane";
    public const string AcceptanceKind = "acceptance";

    /// <summary>The reply as a "## Design" section: code fences and any heading the model added on its own are stripped.</summary>
    public static string DesignSection(string reply)
    {
        var lines = StripFences(reply).Replace("\r\n", "\n").Split('\n').ToList();
        while (lines.Count > 0 && (string.IsNullOrWhiteSpace(lines[0]) || IsTopHeading(lines[0]))) lines.RemoveAt(0);
        var body = string.Join('\n', lines).Trim();
        if (body.Length == 0) throw new InvalidOperationException("The model returned no design.");
        return DesignHeading + "\n\n" + body + "\n";
    }

    /// <summary>
    /// <paramref name="description"/> with its "## Design" section (up to the next "## " heading) replaced by
    /// <paramref name="design"/>, or <paramref name="design"/> appended when it has none.
    /// </summary>
    public static string MergeDesign(string? description, string design) => MindAttic.Tickets.Buildup.DescriptionSections.Merge(description, design);

    /// <summary>Parses the gaps reply's JSON; proposals that name an ID outside <paramref name="known"/> are dropped with a reason.</summary>
    public static GapsResult ParseGaps(string reply, IReadOnlySet<string> known)
    {
        var text = StripFences(reply);
        int open = text.IndexOf('{'), close = text.LastIndexOf('}');
        if (open < 0 || close < open) throw new InvalidOperationException("The model's reply has no JSON object.");
        using var doc = JsonDocument.Parse(text[open..(close + 1)]);
        var root = doc.RootElement;
        var links = new List<LinkProposal>();
        var stories = new List<StoryProposal>();
        var dropped = new List<string>();

        foreach (var l in Array(root, "links"))
        {
            string from = Str(l, "from"), requires = Str(l, "requires"), reason = Str(l, "reason");
            if (!known.Contains(from) || !known.Contains(requires)) dropped.Add($"link {from} requires {requires}: names a ticket outside the container");
            else if (from.Equals(requires, StringComparison.OrdinalIgnoreCase)) dropped.Add($"link {from} requires itself");
            else if (links.Any(x => x.From.Equals(from, StringComparison.OrdinalIgnoreCase) && x.Requires.Equals(requires, StringComparison.OrdinalIgnoreCase))) continue;
            else links.Add(new(Canon(from, known), Canon(requires, known), reason));
        }

        foreach (var s in Array(root, "stories"))
        {
            string kind = Str(s, "kind").ToLowerInvariant(), reason = Str(s, "reason");
            // A one-line summary and a 2-4 word name, enforced here rather than left to the model (M.TIX-T613): a
            // multi-line or oddly-counted reply is normalized, not trusted as given.
            var summary = OneLine(Str(s, "summary"));
            var name = StoryName(Str(s, "name"), summary);
            var requires = Array(s, "requires").Select(r => r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : "").ToList();
            var unknown = requires.Where(r => !known.Contains(r)).ToList();
            if (kind is not (MembraneKind or AcceptanceKind)) dropped.Add($"story '{summary}': unknown kind '{kind}'");
            else if (summary.Length == 0) dropped.Add($"a {kind} story with no summary");
            else if (unknown.Count > 0) dropped.Add($"story '{summary}': requires {string.Join(", ", unknown)}, outside the container");
            else stories.Add(new(kind, name, summary, reason,
                [.. requires.Select(r => Canon(r, known)).Distinct(StringComparer.OrdinalIgnoreCase)]));
        }
        return new(links, stories, dropped);
    }

    /// <summary>A story's name, enforced at 2 to 4 words (M.TIX-T613): <paramref name="proposed"/> when it already counts
    /// that many, else one derived from <paramref name="summary"/> the same way <c>tickets ticket names</c> does, capped
    /// at 4 instead of 6. Null only when neither has a usable word in it.</summary>
    internal static string? StoryName(string proposed, string summary)
    {
        var words = proposed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is >= 2 and <= 4) return proposed;
        var derived = MindAttic.Tickets.Data.TicketsDb.ProposeName(summary, maxWords: 4);
        return derived.Length == 0 ? null : derived;
    }

    /// <summary>Collapses any whitespace (newlines included) to single spaces: a summary is always one line (M.TIX-T613),
    /// whatever line breaks a model's reply put in it.</summary>
    internal static string OneLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    internal static IEnumerable<JsonElement> Array(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray() : [];

    internal static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";

    /// <summary>The ID as the container spells it.</summary>
    private static string Canon(string id, IReadOnlySet<string> known) => known.First(k => k.Equals(id, StringComparison.OrdinalIgnoreCase));

    private static bool IsTopHeading(string line) => line.StartsWith("# ", StringComparison.Ordinal) || line.StartsWith("## ", StringComparison.Ordinal);

    internal static string StripFences(string reply)
    {
        var t = reply.Trim();
        if (!t.StartsWith("```", StringComparison.Ordinal)) return t;
        var firstNewline = t.IndexOf('\n');
        var lastFence = t.LastIndexOf("```", StringComparison.Ordinal);
        return firstNewline > 0 && lastFence > firstNewline ? t[(firstNewline + 1)..lastFence].Trim() : t;
    }
}
