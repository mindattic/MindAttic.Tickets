using System.Text.Json;

namespace MindAttic.Tickets;

/// <summary>
/// The folders the machine's setup chose (M.TIX-T747): the user environment variables <c>MINDATTIC_WORKSPACE</c> /
/// <c>MINDATTIC_TEMP</c> / <c>MINDATTIC_RELEASE</c>, then <c>%LOCALAPPDATA%\MindAttic\Setup\setup.json</c>
/// <c>{Workspace, TempFolder, ReleaseFolder}</c>, then <c>D:\Projects\MindAttic</c> / <c>R:\</c> / <c>&lt;TempFolder&gt;\Apps</c>; the same order as mindattic-agent-standard's <c>shared\paths.ps1</c>, the
/// Launcher's and the Orchestrator's SetupConfig. Folders come back without a trailing separator, except a drive root.
/// </summary>
public sealed record SetupConfig(string Workspace, string TempFolder)
{
    public const string DefaultWorkspace = @"D:\Projects\MindAttic";
    public const string DefaultTempFolder = @"R:\";
    public const string WorkspaceVariable = "MINDATTIC_WORKSPACE";
    public const string TempVariable = "MINDATTIC_TEMP";
    public const string ReleaseVariable = "MINDATTIC_RELEASE";

    /// <summary><c>%LOCALAPPDATA%\MindAttic\Setup\setup.json</c>.</summary>
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MindAttic", "Setup", "setup.json");

    private static readonly Lazy<SetupConfig> current = new(() => Load());

    /// <summary>This machine's setup, read once per process.</summary>
    public static SetupConfig Current => current.Value;

    /// <summary>
    /// Where deployed apps lived before MAT-T550: <c>&lt;TempFolder&gt;\MindAttic\Apps\&lt;repo&gt;\{Debug,Release}</c>.
    /// Superseded by <see cref="ReleaseFolder"/>; kept until the apps are migrated.
    /// </summary>
    public string AppsRoot => Path.Combine(TempFolder, "MindAttic", "Apps");

    /// <summary>The Release build of <paramref name="repo"/>'s <paramref name="exe"/> under <see cref="AppsRoot"/>.</summary>
    public string ReleaseExe(string repo, string exe) => Path.Combine(AppsRoot, repo, "Release", exe);

    private string? releaseFolder;

    /// <summary>
    /// The Release folder: every app's one deployed Release build, flat, as <c>&lt;ReleaseFolder&gt;\&lt;repo&gt;</c>
    /// (MAT-T550). <c>MINDATTIC_RELEASE</c>, then setup.json <c>ReleaseFolder</c>, then <c>&lt;TempFolder&gt;\Apps</c>.
    /// </summary>
    public string ReleaseFolder
    {
        get => releaseFolder ?? DefaultReleaseFolder(TempFolder);
        init => releaseFolder = value;
    }

    /// <summary>One app's deployed folder, <c>&lt;ReleaseFolder&gt;\&lt;repo&gt;</c>.</summary>
    public string ReleaseAppFolder(string repo)
    {
        if (string.IsNullOrWhiteSpace(repo))
            throw new ArgumentException("Repo name is required.", nameof(repo));
        return Path.Combine(ReleaseFolder, repo);
    }

    /// <summary>The Release folder when neither the environment nor setup.json names one: <c>&lt;TempFolder&gt;\Apps</c>.</summary>
    public static string DefaultReleaseFolder(string tempFolder) => Path.Combine(tempFolder, "Apps");

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private sealed record Raw(string? Workspace, string? TempFolder, string? ReleaseFolder);

    /// <summary>Reads <paramref name="path"/> (default <see cref="DefaultPath"/>); an unreadable or malformed file is the defaults.
    /// <paramref name="environment"/> looks up the environment variables (default: the process environment).</summary>
    public static SetupConfig Load(string? path = null, Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        Raw? raw = null;
        try
        {
            var file = path ?? DefaultPath;
            if (File.Exists(file)) raw = JsonSerializer.Deserialize<Raw>(File.ReadAllText(file), JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }

        return new SetupConfig(
            NormalizeFolder(FirstSet(environment(WorkspaceVariable), raw?.Workspace) ?? DefaultWorkspace),
            NormalizeFolder(FirstSet(environment(TempVariable), raw?.TempFolder) ?? DefaultTempFolder))
        {
            releaseFolder = FirstSet(environment(ReleaseVariable), raw?.ReleaseFolder) is { } release ? NormalizeFolder(release) : null
        };
    }

    /// <summary>Trims and drops the trailing separator, except on a drive root (<c>R:\</c>).</summary>
    public static string NormalizeFolder(string folder)
    {
        var trimmed = folder.Trim().TrimEnd('\\', '/');
        return trimmed.Length == 2 && trimmed[1] == ':' ? trimmed + @"\" : trimmed;
    }

    private static string? FirstSet(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}
