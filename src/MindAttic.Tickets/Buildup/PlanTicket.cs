using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;

namespace MindAttic.Tickets.Buildup;

/// <summary>
/// One ticket as the build-up tools read the plan (MAT-T484): the row <c>tickets ticket list --json</c> prints, with its
/// labels, level and first part-of parent.
/// </summary>
public sealed record PlanTicket(string Repo, string Id, string? Name, string Status, string Summary, string Ref,
    IReadOnlyList<string> Labels, string? Level, string? Parent, string? ParentRepo = null)
{
    public bool IsOpen => Status == TicketRules.Open;

    /// <summary>Its friendly name, else its summary.</summary>
    public string Title => Name is { Length: > 0 } ? Name : Summary;

    public bool HasLabel(string label) => Labels.Contains(label, StringComparer.OrdinalIgnoreCase);

    /// <summary>Seated: it has a level and sits in its repo's tree (an epic, or a ticket with a parent).</summary>
    public bool Seated => Level is not null && (Level == TicketsDb.LevelEpic || Parent is not null);

    /// <summary>Cross-repo-seated (M.TIX-T673): seated (it has a parent), but that parent belongs to a different repo,
    /// so it actually sits in that repo's rollout tree, not its own - a distinct warning from being fully unseated.</summary>
    public bool CrossRepoSeated => Parent is not null && ParentRepo is not null && !string.Equals(ParentRepo, Repo, StringComparison.OrdinalIgnoreCase);

    /// <summary>Every ticket (of one repo, or of the workspace) with its labels, level and first parent.</summary>
    public static IReadOnlyList<PlanTicket> Load(TicketsDb db, string? repo = null)
    {
        var graph = db.Graph();
        var labels = db.AllLabels();
        var names = db.Names();
        return [.. db.Tickets(repo).Select(x =>
        {
            var l = labels.TryGetValue(x.Ticket.Id, out var found) ? found : [];
            var parent = graph.Parents(x.Ticket.Id).FirstOrDefault();
            return new PlanTicket(x.Repo, x.Ticket.Id, names.GetValueOrDefault(x.Ticket.Id), x.Ticket.Status, x.Ticket.Summary,
                x.Ticket.Ref, l, TicketsDb.LevelOf(l), parent?.Id, parent?.Repo);
        })];
    }
}

/// <summary>
/// The source files the comb accounts for: tracked code, not vendored, generated or built (MAT-T484). What counts (file
/// extensions and extensionless hook names, vendor-looking paths, and the product exceptions that override them, build-up
/// R16/R20) is one shared, documented setting (M.TIX-T627) read here, not regex text duplicated across the ledger, the
/// build order and the plan check: <c>Buildup/source-patterns.json</c>, embedded into this library at build time.
/// </summary>
public static class SourceFiles
{
    private sealed record Patterns(string[] Extensions, string[] ExtensionlessNames, string[] VendorPatterns, string[] ProductPatterns);

    private const string ResourceName = "buildup/source-patterns.json";

    private static readonly Patterns Loaded = Load();

    private static Patterns Load()
    {
        using var stream = typeof(SourceFiles).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"{ResourceName} isn't embedded in MindAttic.Tickets.dll.");
        return System.Text.Json.JsonSerializer.Deserialize<Patterns>(stream, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException($"{ResourceName} is empty or malformed.");
    }

    private static readonly System.Text.RegularExpressions.Regex Source = new(
        @"\.(" + string.Join('|', Loaded.Extensions.Select(System.Text.RegularExpressions.Regex.Escape)) + ")$|(^|/)(" +
        string.Join('|', Loaded.ExtensionlessNames.Select(System.Text.RegularExpressions.Regex.Escape)) + ")$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static readonly System.Text.RegularExpressions.Regex Vendor = new(
        string.Join('|', Loaded.VendorPatterns), System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>A game's install layout is the product, not vendor, though it sits under bin/ and plugins/ (build-up R16),
    /// and so is a MindAttic-named Unreal plugin under Plugins/ (R20).</summary>
    private static readonly System.Text.RegularExpressions.Regex Product = new(
        string.Join('|', Loaded.ProductPatterns), System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public static bool IsSource(string path) => Source.IsMatch(path) && (!Vendor.IsMatch(path) || Product.IsMatch(path));

    /// <summary>The repo's tracked source files, repo-relative with forward slashes.</summary>
    public static IReadOnlyList<string> Tracked(string repoDir) =>
        [.. Git.Run(repoDir, "ls-files").Lines.Where(IsSource)];

    /// <summary>Writes text with LF line ends, UTF-8 without a BOM, creating the folder.</summary>
    public static void WriteLf(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text.Replace("\r\n", "\n", StringComparison.Ordinal), new System.Text.UTF8Encoding(false));
    }
}
