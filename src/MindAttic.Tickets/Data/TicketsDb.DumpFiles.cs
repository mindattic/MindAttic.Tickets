using System.Text;

namespace MindAttic.Tickets.Data;

/// <summary>One file of the readable dump (M.TIX-T1041): its name inside <see cref="TicketsDb.DumpFolderRelativePath"/> and its text.</summary>
public sealed record DumpPart(string Name, string Text);

public sealed partial class TicketsDb
{
    /// <summary>
    /// Writes <paramref name="parts"/> into <paramref name="repoPath"/>'s dump folder, deletes any dump file a smaller dump no
    /// longer has and the retired single-file dump (M.TIX-T1041), and returns the paths a commit of the dump stages: the
    /// folder, and the retired file too while git still tracks it there, so its removal lands in the same commit.
    /// </summary>
    public static IReadOnlyList<string> WriteDumpFiles(string repoPath, IReadOnlyList<DumpPart> parts)
    {
        var folder = System.IO.Path.Combine(repoPath, DumpFolderRelativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
        Directory.CreateDirectory(folder);
        var keep = new HashSet<string>(parts.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var part in parts)
            File.WriteAllText(System.IO.Path.Combine(folder, part.Name), part.Text, new UTF8Encoding(false));
        foreach (var stale in Directory.EnumerateFiles(folder, "*.sql"))
            if (!keep.Contains(System.IO.Path.GetFileName(stale))) File.Delete(stale);

        var paths = new List<string> { DumpFolderRelativePath };
        var legacy = System.IO.Path.Combine(repoPath, DumpRelativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
        if (Git.Run(repoPath, "ls-files", "--", DumpRelativePath).Lines.Count > 0) paths.Add(DumpRelativePath);
        if (File.Exists(legacy)) File.Delete(legacy);
        return paths;
    }

    /// <summary>
    /// The dump as <paramref name="rev"/> holds it: its dump files concatenated in name order, or the retired single file
    /// for a commit from before the split (M.TIX-T1041); null when it has neither.
    /// </summary>
    public static string? CommittedDump(string repoPath, string rev = "HEAD")
    {
        var listed = Git.Run(repoPath, "ls-tree", "--name-only", rev, DumpFolderRelativePath + "/");
        var names = listed.Ok ? listed.Lines.Where(n => n.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal).ToList() : [];
        if (names.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var name in names)
            {
                var shown = Git.Run(repoPath, "show", rev + ":" + name);
                if (!shown.Ok) return null;
                sb.Append(shown.Output);
            }
            return sb.ToString();
        }
        var single = Git.Run(repoPath, "show", rev + ":" + DumpRelativePath);
        return single.Ok ? single.Output : null;
    }
}
