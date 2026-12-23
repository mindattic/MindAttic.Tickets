using System.Text.Json;
using System.Text.RegularExpressions;

namespace MindAttic.Tickets.Log;

/// <summary>A commit on origin/main and the ticket IDs its subject names.</summary>
public sealed record MainCommit(string Hash, DateTime AtUtc, string Subject, IReadOnlyList<string> Names)
{
    public string ShortHash => Hash.Length > 9 ? Hash[..9] : Hash;

    /// <summary>Whether the subject ends in <paramref name="id"/> and no other: "... (ID)", as the commit rule has it.</summary>
    public bool EndsIn(string id) => Regex.IsMatch(Subject, $@"(^|[\s(]){Regex.Escape(id)}\)?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
        && !Regex.IsMatch(Subject, $@"\([^()]*,\s*{Regex.Escape(id)}\)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}

/// <summary>What the review reads from a repo's checkout (M.TIX-T1057): the commits on origin/main as last fetched, and which tickets
/// have uncommitted work there. Only reads.</summary>
public static partial class ReviewWork
{
    [GeneratedRegex(@"(?<![A-Za-z0-9.])(?:[A-Za-z]\.)?[A-Za-z][A-Za-z0-9]*-T\d+(?![A-Za-z0-9])")]
    private static partial Regex TicketIds();

    /// <summary>Every commit on origin/main that names a ticket in its subject; empty when there is no such branch, repo or git.</summary>
    public static IReadOnlyList<MainCommit> OnMain(string? repoPath)
    {
        if (repoPath is null || !Directory.Exists(repoPath)) return [];
        try
        {
            var r = Git.Run(repoPath, "log", "refs/remotes/origin/main", "--format=%H%x1f%cI%x1f%s%x1e");
            return r.Ok ? Parse(r.Output) : [];
        }
        catch (System.ComponentModel.Win32Exception) { return []; } // no git on the PATH
    }

    /// <summary>Reads <c>git log --format=%H%x1f%cI%x1f%s%x1e</c> output, keeping the commits whose subject names a ticket.</summary>
    public static IReadOnlyList<MainCommit> Parse(string log)
    {
        var found = new List<MainCommit>();
        foreach (var record in log.Split('\x1e'))
        {
            var f = record.Trim('\r', '\n').Split('\x1f');
            if (f.Length < 3 || !DateTimeOffset.TryParse(f[1], System.Globalization.CultureInfo.InvariantCulture, out var at)) continue;
            var ids = TicketIds().Matches(f[2]).Select(m => m.Value.ToUpperInvariant()).Distinct().ToList();
            if (ids.Count > 0) found.Add(new(f[0], at.UtcDateTime, f[2], ids));
        }
        return found;
    }

    /// <summary>
    /// The tickets with uncommitted work in <paramref name="repoPath"/>, each with the file that says so: those the commit gate's
    /// journal has editing a file, since its last commit, that is still changed, and those among <paramref name="commits"/> whose commits
    /// changed a file that is changed again. Null when git can't say, so nothing may be concluded.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? Uncommitted(string? repoPath, IReadOnlyList<MainCommit> commits, IReadOnlySet<string> openIds, string? journalFolder = null)
    {
        var held = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (repoPath is null || !Directory.Exists(repoPath)) return held;
        try
        {
            var status = Git.Run(repoPath, "status", "--porcelain", "-z", "--untracked-files=all", "--no-renames");
            if (!status.Ok) return null;
            var changed = status.Output.Split('\0').Where(l => l.Length > 3).Select(l => l[3..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (changed.Count == 0) return held;
            foreach (var (path, ids) in Touched(Path.GetFileName(Path.TrimEndingDirectorySeparator(repoPath)), journalFolder))
                if (changed.Contains(path)) foreach (var id in ids) held.TryAdd(id, $"uncommitted work in {path}");
            // The generated view changes with every ticket write, so it says nothing about whose work is open.
            changed.RemoveWhere(p => p.Equals("docs/USER_STORIES.md", StringComparison.OrdinalIgnoreCase));
            var theirs = commits.Where(c => c.Names.Any(openIds.Contains)).ToList();
            if (changed.Count == 0 || theirs.Count == 0) return held;
            foreach (var chunk in theirs.Chunk(200)) // hashes on one command line
            {
                var files = Git.Run(repoPath, ["show", "--name-only", "--format=%x1e%H", .. chunk.Select(c => c.Hash)]);
                if (!files.Ok) return null;
                var byHash = chunk.ToDictionary(c => c.Hash);
                foreach (var block in files.Output.Split('\x1e', StringSplitOptions.RemoveEmptyEntries))
                {
                    var lines = block.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (lines.Length > 1 && byHash.TryGetValue(lines[0], out var c) && lines.Skip(1).FirstOrDefault(changed.Contains) is { } again)
                        foreach (var id in c.Names.Where(openIds.Contains)) held.TryAdd(id, $"{again}, which its commit changed, has uncommitted changes");
                }
            }
            return held;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    /// <summary>The commit gate's journals of <paramref name="repo"/> (<c>touch-&lt;repo&gt;-&lt;hash&gt;.jsonl</c>, a line an edit or, as
    /// <c>clear</c>, a commit of the file): each file → the tickets it was edited for since it was last committed.</summary>
    private static IEnumerable<(string Path, IEnumerable<string> Ids)> Touched(string repo, string? folder)
    {
        folder ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "session-context", "commit-gate");
        var edits = new Dictionary<string, List<(double At, string Id)>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!Directory.Exists(folder)) return [];
            foreach (var file in Directory.EnumerateFiles(folder, $"touch-{repo.ToLowerInvariant()}-*.jsonl"))
            {
                using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                while (reader.ReadLine() is { } line)
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var e = doc.RootElement;
                        if (!e.TryGetProperty("p", out var p) || p.GetString() is not { } path || !e.TryGetProperty("at", out var a)) continue;
                        var at = a.GetDouble();
                        if (!edits.TryGetValue(path, out var list)) edits[path] = list = [];
                        if (e.TryGetProperty("k", out var k) && k.GetString() == "clear") list.RemoveAll(x => x.At <= at);
                        else if (e.TryGetProperty("t", out var t) && t.GetString() is { Length: > 0 } id) list.Add((at, id));
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidOperationException) { } // a line being written
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return edits.Select(x => (x.Key, x.Value.Select(v => v.Id)));
    }
}
