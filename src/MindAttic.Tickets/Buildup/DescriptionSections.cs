namespace MindAttic.Tickets.Buildup;

/// <summary>
/// The "## Heading" sections of a ticket's markdown description, each running to the next "## " heading: "## Design"
/// (tickets reason, M.TIX-T549) and "## Why" (tickets ticket why, M.TIX-T548).
/// </summary>
public static class DescriptionSections
{
    public const string WhyHeading = "## Why";

    /// <summary>The body of <paramref name="description"/>'s <paramref name="heading"/> section, trimmed; null when it has none or it is empty.</summary>
    public static string? Read(string? description, string heading)
    {
        if (string.IsNullOrWhiteSpace(description)) return null;
        var lines = description.Replace("\r\n", "\n").Split('\n');
        var start = Array.FindIndex(lines, l => l.TrimEnd().Equals(heading, StringComparison.OrdinalIgnoreCase));
        if (start < 0) return null;
        var body = string.Join('\n', lines.Skip(start + 1).TakeWhile(l => !l.StartsWith("## ", StringComparison.Ordinal))).Trim();
        return body.Length == 0 ? null : body;
    }

    /// <summary>
    /// <paramref name="description"/> with its section under <paramref name="section"/>'s first line (its heading) replaced
    /// by <paramref name="section"/>, or <paramref name="section"/> appended when it has none.
    /// </summary>
    public static string Merge(string? description, string section)
    {
        if (string.IsNullOrWhiteSpace(description)) return section;
        var heading = section.Replace("\r\n", "\n").Split('\n')[0].TrimEnd();
        var lines = description.Replace("\r\n", "\n").TrimEnd().Split('\n').ToList();
        var start = lines.FindIndex(l => l.TrimEnd().Equals(heading, StringComparison.OrdinalIgnoreCase));
        if (start < 0) return string.Join('\n', lines) + "\n\n" + section;
        var end = start + 1;
        while (end < lines.Count && !lines[end].StartsWith("## ", StringComparison.Ordinal)) end++;
        var before = string.Join('\n', lines.Take(start)).TrimEnd();
        var after = string.Join('\n', lines.Skip(end)).Trim();
        return (before.Length > 0 ? before + "\n\n" : "") + section.TrimEnd() + (after.Length > 0 ? "\n\n" + after : "") + "\n";
    }

    /// <summary>The "## Why" section for <paramref name="why"/>.</summary>
    public static string WhySection(string why) => WhyHeading + "\n\n" + why.Trim() + "\n";
}
