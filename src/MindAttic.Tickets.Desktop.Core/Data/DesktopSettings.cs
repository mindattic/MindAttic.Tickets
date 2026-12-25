using System.IO;
using System.Text.Json;
using MindAttic.Vault.Paths;
using MindAttic.Vault.Settings;
using MindAttic.Vault.Settings.Manifest;

namespace MindAttic.Tickets.Desktop.Data;

/// <summary>
/// Per-user conveniences only (never ticket state): the last view, zoom and new-ticket choices (3.3.7 Redundant Entry).
/// A per-machine MindAttic Vault settings app in <c>%LOCALAPPDATA%\MindAttic\Tickets\settings.json</c>, so the
/// defaults can be set in MindAttic.Vault.Desktop; the app keeps remembering your last choices into it.
/// </summary>
[SettingsApp(AppId, "MindAttic.Tickets", Local = true, Icon = "ticket",
    Description = "Where Tickets Desktop starts and what a new ticket defaults to. It also remembers your last choices here.")]
public sealed class DesktopSettings
{
    public const string AppId = "Tickets";

    /// <summary>The pre-Vault file, imported once.</summary>
    public static string LegacyPath => System.IO.Path.Combine(VaultPaths.LocalApp(AppId), "desktop.json");

    // Where the settings lived before the rename to MindAttic.Tickets (M.TIX-T120).
    private static string OlderLegacyPath => System.IO.Path.Combine(VaultPaths.LocalApp("Workflow"), "desktop.json");

    [Setting("Start in view", Group = "Window", Order = 1, Help = "The view Tickets Desktop opens on. It updates to the last view you used.")]
    [SettingChoices("Queue", "Repos", "Board", "Stories", "Activity", "Stats", "Audit")]
    public string View { get; set; } = "Queue";

    [Setting("Zoom", Group = "Window", Order = 2, Help = "Text and layout scale, 1 = 100%.")]
    [SettingRange(0.5, 3)]
    public double Zoom { get; set; } = 1;

    [Setting("Group tickets by repo", Group = "Lists", Order = 1)]
    public bool GroupByRepo { get; set; } = true;

    [Setting("Group stories by epic", Group = "Lists", Order = 2)]
    public bool GroupStoriesByEpic { get; set; } = true;

    [Setting("New ticket repo", Group = "New tickets", Order = 1, Help = "Repo a new ticket starts on. It updates to the last one you used.")]
    public string? LastRepo { get; set; }

    [Setting("New ticket type", Group = "New tickets", Order = 2, Help = "Type a new ticket starts as. It updates to the last one you used.")]
    [SettingChoices("feature", "fix", "chore", "docs", "interview")]
    public string LastType { get; set; } = "feature";

    [Setting("Column width", Group = "Roadmap", Order = 1, Help = "The width of each Roadmap column: the repo list, then one per opened row.")]
    [SettingRange(200, 1200)]
    public double RoadmapColumnWidthPx { get; set; } = 420;

    [Setting("Description lines", Group = "Roadmap", Order = 2, Help = "How many lines of a ticket's description each Roadmap row shows before the rest is trimmed.")]
    [SettingRange(0, 40)]
    public int RoadmapDescriptionLines { get; set; } = 6;

    [Setting("Closed epic days", Group = "Roadmap", Order = 3, Help = "How many days a closed epic stays on the Roadmap after it closed.")]
    [SettingRange(0, 365)]
    public int RoadmapClosedEpicDays { get; set; } = 14;

    [Setting("Working credit", Group = "Roadmap", Order = 4, Help = "What an open task someone is working on counts toward its parents' percent; a closed task counts 1 and an untouched one 0.")]
    [SettingRange(0, 1)]
    public double RoadmapWorkingCredit { get; set; } = 0.5;

    [Setting("Live refresh delay (ms)", Group = "Roadmap", Order = 5, Help = "How long the open Roadmap waits after tickets stop changing before it reads itself again.")]
    [SettingRange(100, 60000)]
    public int RoadmapRefreshDebounceMs { get; set; } = 2000;

    [Setting("Live refresh poll (s)", Group = "Roadmap", Order = 6, Help = "How often the open Roadmap reads itself again anyway, in case a change went unnoticed.")]
    [SettingRange(10, 3600)]
    public int RoadmapRefreshPollSeconds { get; set; } = 120;

    [Setting("Database settle (ms)", Group = "UI host", Order = 1, Help = "How long the Electron app's host waits after the ticket database file stops changing before it reads the changes.")]
    [SettingRange(100, 60000)]
    public int UiHostWatchSettleMs { get; set; } = 1000;

    [Setting("Poll (s)", Group = "UI host", Order = 2, Help = "How often the Electron app's host looks for ticket changes anyway, in case one went unnoticed.")]
    [SettingRange(5, 3600)]
    public int UiHostPollSeconds { get; set; } = 30;

    [Setting("Bus settle (ms)", Group = "UI host", Order = 3, Help = "How long the Electron app's host waits after the Orchestrator's last ticket event before it reads the changes.")]
    [SettingRange(50, 60000)]
    public int UiHostBusSettleMs { get; set; } = 400;

    [Setting("Bus longest wait (ms)", Group = "UI host", Order = 4, Help = "The longest a steady stream of ticket events can put that off.")]
    [SettingRange(100, 60000)]
    public int UiHostBusMaxWaitMs { get; set; } = 3000;

    /// <summary>Where the Roadmap was left: the repo, then the opened ticket of each level under it.</summary>
    [SettingIgnore]
    public List<string> RoadmapSelection { get; set; } = [];

    /// <summary>Epic group keys ("Repo|Key", upper-invariant) collapsed in the Stories view (M.TIX-T182); absent means expanded.</summary>
    [SettingIgnore]
    public HashSet<string> CollapsedEpics { get; set; } = [];

    [System.Text.Json.Serialization.JsonIgnore]
    public string? Path => store?.FilePath;

    private JsonSettingsStore<DesktopSettings>? store;

    /// <summary>
    /// The settings. With no <paramref name="path"/>: the Vault file, importing <c>desktop.json</c> once (from the
    /// old Workflow folder if that's all there is). With a path: that file (tests, portable runs).
    /// </summary>
    public static DesktopSettings Load(string? path = null)
    {
        var target = path is null
            ? JsonSettingsStore<DesktopSettings>.ForSettingsApp()
            : new JsonSettingsStore<DesktopSettings>(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!, System.IO.Path.GetFileName(path));
        if (path is null && !target.Exists())
        {
            var legacy = File.Exists(LegacyPath) ? LegacyPath : File.Exists(OlderLegacyPath) ? OlderLegacyPath : null;
            if (ReadLegacy(legacy) is { } imported)
            {
                try { target.Save(imported); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        var settings = path is null ? target.LoadOrSeed() : target.Load();
        settings.store = target;
        return settings;
    }

    private static DesktopSettings? ReadLegacy(string? path)
    {
        if (path is null) return null;
        try { return JsonSerializer.Deserialize<DesktopSettings>(File.ReadAllText(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public void Save()
    {
        if (store is null) return;
        try { store.Save(this); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
