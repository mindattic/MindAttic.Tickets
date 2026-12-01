namespace MindAttic.Tickets.Data;

/// <summary>What happened when a close tried to fold its repo's regenerated ticket view into its own commit (M.TIX-T635,
/// refinements R21/R33 from Auto.MidjourneyNav).</summary>
public enum CloseCommitOutcome
{
    /// <summary>Nothing to do: the view didn't change, or there's no repo folder to touch.</summary>
    Unchanged,

    /// <summary>Staged (git add) for the caller's own, not-yet-made commit to pick up (<c>--ref staged</c>): no view-only
    /// commit is needed once that commit lands.</summary>
    Staged,

    /// <summary>Staged, then folded into HEAD by amending it (<c>--ref HEAD</c>): the view and the change it documents
    /// are one commit, not two.</summary>
    Amended,

    /// <summary>Couldn't be folded in (not a git repo, <c>git add</c>/<c>commit --amend</c> failed, or HEAD is already on
    /// its remote tracking branch - amending it would rewrite shared history): left as an ordinary uncommitted change,
    /// same as before this story. <see cref="CloseCommitFold.Reason"/> says why.</summary>
    Refused,
}

/// <summary>What <see cref="CloseCommitFold.Apply"/> did, and why when it couldn't.</summary>
public sealed record CloseCommitFold(CloseCommitOutcome Outcome, string? Reason = null)
{
    /// <summary>
    /// Folds <paramref name="repoRelativePaths"/> (already written to disk under <paramref name="repoDir"/>, e.g. a
    /// repo's just-regenerated <c>docs/USER_STORIES.md</c>) into the repo's own commit, per <paramref name="reference"/>
    /// (M.TIX-T635): <c>"staged"</c> stages them for whatever commit the caller makes next; <c>"HEAD"</c> stages them
    /// and amends the current commit, unless it's already on its remote tracking branch. Any other
    /// <paramref name="reference"/> does nothing (<see cref="CloseCommitOutcome.Unchanged"/>): this is opt-in.
    /// </summary>
    public static CloseCommitFold Apply(string repoDir, string reference, IReadOnlyList<string> repoRelativePaths)
    {
        var mode = reference.Trim();
        if (!mode.Equals("staged", StringComparison.OrdinalIgnoreCase) && !mode.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
            return new(CloseCommitOutcome.Unchanged);

        var existing = repoRelativePaths.Where(p => File.Exists(Path.Combine(repoDir, p))).ToList();
        if (existing.Count == 0) return new(CloseCommitOutcome.Unchanged);

        var add = Git.Run(repoDir, ["add", .. existing]);
        if (!add.Ok) return new(CloseCommitOutcome.Refused, $"git add failed: {FirstLine(add.Error)}");
        if (mode.Equals("staged", StringComparison.OrdinalIgnoreCase)) return new(CloseCommitOutcome.Staged);

        // --ref HEAD: fold into the current commit, unless the remote already has it (amending that would rewrite
        // history other clones and CI have already seen).
        var head = Git.Run(repoDir, "rev-parse", "HEAD");
        if (!head.Ok) return new(CloseCommitOutcome.Refused, "not a git repo, or it has no commits yet");
        var upstream = Git.Run(repoDir, "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}");
        if (upstream.Ok)
        {
            var remote = Git.Run(repoDir, "rev-parse", upstream.Output.Trim());
            if (remote.Ok && remote.Output.Trim().Equals(head.Output.Trim(), StringComparison.Ordinal))
                return new(CloseCommitOutcome.Refused, $"HEAD ({head.Output.Trim()[..7]}) is already on {upstream.Output.Trim()}; amending it would rewrite pushed history");
        }
        var amend = Git.Run(repoDir, "commit", "--amend", "--no-edit");
        return amend.Ok ? new(CloseCommitOutcome.Amended) : new(CloseCommitOutcome.Refused, $"git commit --amend failed: {FirstLine(amend.Error)}");
    }

    /// <summary>Resolves <paramref name="reference"/> to a ticket's stored Ref: "HEAD" (any case) becomes the repo's
    /// actual commit hash (so the ticket cites a real commit, not the word "HEAD"); anything else (including "staged")
    /// passes through unchanged.</summary>
    public static string ResolveReference(string repoDir, string reference) =>
        reference.Trim().Equals("HEAD", StringComparison.OrdinalIgnoreCase) && Git.Run(repoDir, "rev-parse", "HEAD") is { Ok: true } r
            ? r.Output.Trim() : reference;

    private static string FirstLine(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? text.Trim();
}
