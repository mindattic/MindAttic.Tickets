using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using MindAttic.Tickets.Data;

namespace MindAttic.Tickets.Cli.Commands;

/// <summary>
/// The owner-unblock digest (M.TIX-T727): <c>tickets ticket queue --owner-blocked</c> as a short text, sent to the owner by
/// text and email through <c>psst test</c>, and pushed weekly by a MindAttic.Scheduler runtime job that runs the same command
/// with <c>--psst</c> and then books itself for the next week, so the day and time stay whatever the owner gave.
/// </summary>
internal static class OwnerDigest
{
    /// <summary>Set to the Psst CLI's exe to use instead of the one found on PATH.</summary>
    public const string PsstExeEnvVar = "MINDATTIC_PSST_EXE";

    /// <summary>Points at <c>scheduler.ps1</c> (or the folder holding it), as Psst reads it.</summary>
    public const string SchedulerEnvVar = "MINDATTIC_SCHEDULER";

    public const string JobOwner = "Tickets";
    public const string JobName = "owner-unblock-digest";
    public const string Off = "off";

    public static string Text(IReadOnlyList<OwnerBlockedItem> items, int max, int width)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"{items.Count} item(s) wait on you.");
        foreach (var g in items.GroupBy(x => x.Reason))
        {
            sb.Append('\n').Append('\n').Append(CultureInfo.InvariantCulture, $"{g.Key} ({g.Count()}):");
            foreach (var x in g.Take(max))
                sb.Append('\n').Append("- ").Append(x.Caption.Length > width ? x.Caption[..Math.Max(1, width - 1)].TrimEnd() + "…" : x.Caption);
            if (g.Count() > max)
                sb.Append('\n').Append(CultureInfo.InvariantCulture, $"+{g.Count() - max} more");
        }
        sb.Append('\n').Append('\n').Append("tickets ticket queue --owner-blocked lists them all.");
        return sb.ToString();
    }

    /// <summary>Announce <paramref name="text"/> to the owner by text and email (<c>psst --silent test</c>).</summary>
    public static void Send(string text)
    {
        var exe = Environment.GetEnvironmentVariable(PsstExeEnvVar) is { Length: > 0 } env ? env : "psst";
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        psi.ArgumentList.Add("--silent");
        psi.ArgumentList.Add("test");
        psi.ArgumentList.Add(text);
        Run(psi, "psst");
    }

    /// <summary>Parses <c>DAY@TIME</c> (<c>mon@09:00</c>, <c>friday@4:30 PM</c>).</summary>
    public static bool TryParseWeekly(string spec, out DayOfWeek day, out TimeOnly time)
    {
        day = default;
        time = default;
        var at = spec.IndexOf('@');
        if (at <= 0) return false;
        var d = spec[..at].Trim();
        var found = Enum.GetValues<DayOfWeek>().Where(x => d.Length >= 2 && x.ToString().StartsWith(d, StringComparison.OrdinalIgnoreCase)).ToList();
        if (found.Count != 1) return false;
        day = found[0];
        return TimeOnly.TryParse(spec[(at + 1)..].Trim(), CultureInfo.InvariantCulture, out time);
    }

    /// <summary>The first <paramref name="day"/> at <paramref name="time"/> after <paramref name="now"/> (a run that has just
    /// fired books next week's, not the one under way).</summary>
    public static DateTime Next(DateTime now, DayOfWeek day, TimeOnly time)
    {
        var next = now.Date + time.ToTimeSpan();
        while (next.DayOfWeek != day || next <= now.AddMinutes(1)) next = next.AddDays(1);
        return next;
    }

    /// <summary>Books the Scheduler job for the next <paramref name="day"/> at <paramref name="time"/>; returns when it fires.</summary>
    public static DateTime Schedule(string root, string spec, DayOfWeek day, TimeOnly time, string? repo)
    {
        var next = Next(DateTime.Now, day, time);
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Couldn't tell where the tickets exe is.");
        var run = new StringBuilder($"{Quote(exe)} ticket queue --owner-blocked --psst --weekly {Quote(spec)} --root {Quote(root)}");
        if (repo is not null) run.Append(" --repo ").Append(Quote(repo));
        Scheduler(root, "job", "add", JobName, "--owner", JobOwner,
            "--at", next.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture),
            "--run", run.ToString(),
            "--description", "Weekly owner-unblock digest by text and email (tickets ticket queue --owner-blocked --weekly)");
        return next;
    }

    public static void Unschedule(string root) => Scheduler(root, "job", "cancel", JobName, "--owner", JobOwner);

    private static void Scheduler(string root, params string[] args)
    {
        var configured = Environment.GetEnvironmentVariable(SchedulerEnvVar);
        var script = !string.IsNullOrWhiteSpace(configured)
            ? Directory.Exists(configured) ? Path.Combine(configured, "scheduler.ps1") : configured
            : Path.Combine(root, "MindAttic.Scheduler", "scheduler.ps1");
        if (!File.Exists(script))
            throw new FileNotFoundException($"No MindAttic.Scheduler at {script}; set {SchedulerEnvVar} to its scheduler.ps1.");
        var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script }.Concat(args))
            psi.ArgumentList.Add(a);
        Run(psi, "scheduler");
    }

    private static void Run(ProcessStartInfo psi, string what)
    {
        psi.RedirectStandardError = true;
        try
        {
            using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Couldn't start {what}.");
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0)
                throw new InvalidOperationException($"{what} failed (exit {p.ExitCode}): {err.Trim()}");
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"Couldn't start {what}: {ex.Message}", ex);
        }
    }

    private static string Quote(string s) => s.Contains(' ') || s.Contains('"') ? $"\"{s.Replace("\"", "\\\"")}\"" : s;
}
