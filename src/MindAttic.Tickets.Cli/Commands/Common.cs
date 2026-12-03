using System.ComponentModel;
using MindAttic.Vault.Credentials;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using MindAttic.Tickets.Repos;
using Spectre.Console;
using Spectre.Console.Cli;

namespace MindAttic.Tickets.Cli.Commands;

/// <summary>Options every command takes.</summary>
public class WorkspaceSettings : CommandSettings
{
    [CommandOption("--root <DIR>")]
    [Description("Workspace root holding every repo. Default: MINDATTIC_WORKSPACE, then setup.json's Workspace, then D:\\Projects\\MindAttic.")]
    public string Root { get; init; } = Workspace.DefaultRoot;

    public Workspace Workspace => new(Root);
}

/// <summary>Options for commands that act on one repo.</summary>
public class RepoSettings : WorkspaceSettings
{
    [CommandOption("--repo <NAME>")]
    [Description("Repo folder name. Default: the repo containing the current directory.")]
    public string? Repo { get; init; }

    public Repo ResolveRepo()
    {
        var ws = Workspace;
        if (!string.IsNullOrWhiteSpace(Repo))
            return ws.Find(Repo) ?? throw new InvalidOperationException($"No repo named '{Repo}' under {ws.Root}.");
        return ws.Containing(Environment.CurrentDirectory)
            ?? throw new InvalidOperationException($"The current directory isn't inside a repo under {ws.Root}; pass --repo.");
    }
}

internal static class Output
{
    public static string Esc(string? s) => Markup.Escape(s ?? "");

    /// <summary>A ticket's friendly name (M.TIX-T313), or, while it has none, its summary cut short and greyed.</summary>
    public static string Name(string? name, string summary) =>
        name is { Length: > 0 } ? Esc(name) : $"[grey]{Esc(TicketsDb.Label(null, summary))}[/]";

    /// <summary>Whether Spectre will actually render color (it already skips colored markup under NO_COLOR or a
    /// redirected/non-terminal output). Spectre's own decoration styles like [bold] keep emitting raw ANSI even then,
    /// so a heading needs this check itself rather than relying on Spectre to no-op it (M.TIX-T153).</summary>
    public static bool ColorsEnabled => AnsiConsole.Profile.Capabilities.ColorSystem != ColorSystem.NoColors;

    /// <summary>A section heading, bold only when colors are enabled, so plain-text output isn't split by ANSI
    /// codes around the word (M.TIX-T153).</summary>
    public static string Heading(string text) => ColorsEnabled ? $"[bold]{text}[/]" : text;

    /// <summary>One link as seen from <paramref name="id"/>: outgoing as "kind → to", incoming by its derived inverse as
    /// "inverse → from" (M.TIX-T314: "required-by", "parent-of", …).</summary>
    public static string LinkLine(Link l, string id) => l.From.Equals(id, StringComparison.OrdinalIgnoreCase)
        ? $"  [cyan]{Esc(l.Kind)}[/] → {Esc(l.To)}"
        : $"  [cyan]{Esc(TicketsDb.InverseKind(l.Kind))}[/] → {Esc(l.From)}";

    /// <summary>A neighbour group's heading in <c>ticket show</c> (M.TIX-T314).</summary>
    public static string RoleHeading(string role) => role switch
    {
        "parent" => "Parents (part of)",
        "child" => "Children",
        "requires" => "Prerequisites (requires)",
        "required-by" => "Required by",
        "related" => "Related",
        _ => char.ToUpperInvariant(role[0]) + role[1..],
    };

    /// <summary>One of a ticket's commits (M.TIX-T85): short hash, when, who and the subject, then its GitHub page when it has one.</summary>
    public static string CommitLine(TicketCommit c) =>
        $"  [yellow]{Esc(c.ShortHash)}[/] [grey]{Esc(c.Date)} {Esc(c.Author)}[/]  {Esc(c.Subject)}" +
        (c.Url is { } url ? $"{Environment.NewLine}    [link={Esc(url)}]{Esc(url)}[/]" : "");

    /// <summary>The GitHub index, or null (with a printed reason) when there's no token or the call fails.</summary>
    public static IReadOnlyDictionary<string, GitHubRepoInfo>? TryGitHub(bool required, IEnumerable<string>? localSlugs = null)
    {
        if (Environment.GetEnvironmentVariable(GitHubRepoIndex.FileEnvVar) is { Length: > 0 } file)
            return GitHubRepoIndex.Load(file);
        var token = TokenStore.ForBucket(GitHubRepoIndex.VaultBucket).Get(GitHubRepoIndex.VaultTokenName);
        if (string.IsNullOrWhiteSpace(token))
        {
            var msg = "No GitHub token in Vault (bucket 'GitHub', key 'github'); set it from the Launcher's Settings menu.";
            if (required) throw new InvalidOperationException(msg);
            AnsiConsole.MarkupLine($"[yellow]{Esc(msg)}[/] GitHub columns are blank.");
            return null;
        }
        try
        {
            var client = new GitHubRepoIndex();
            var index = client.FetchAsync(token).GetAwaiter().GetResult();
            // Local origins that predate a repo rename still resolve through GitHub's redirect.
            return localSlugs is null ? index : client.WithRenamesAsync(token, index, localSlugs).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (!required && ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            AnsiConsole.MarkupLine($"[yellow]Couldn't read GitHub ({Esc(ex.Message)}).[/] GitHub columns are blank.");
            return null;
        }
    }
}
