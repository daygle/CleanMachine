namespace CleanMachine.Windows;

/// <summary>When a cleanup schedule fires. "AtLogon" is the practical, admin-free
/// equivalent of "on PC startup" for a per-user app - a true machine-startup task
/// runs without a user session and cannot touch per-user data.</summary>
public enum ScheduleTrigger
{
    Daily = 0,
    Weekly = 1,
    Monthly = 2,
    AtLogon = 3
}

/// <summary>What happens after a scheduled cleanup completes successfully.</summary>
public enum ScheduleAction
{
    Nothing = 0,
    Notify = 1,
    Shutdown = 2,
    Restart = 3,
    Sleep = 4
}

/// <summary>A user-defined cleanup that runs on a Windows Scheduled Task, even when
/// the app is closed. The task launches this executable with
/// <c>--run-schedule &lt;id&gt;</c>; the app then runs headless.</summary>
public sealed class CleanupSchedule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Scheduled cleanup";
    public bool Enabled { get; set; } = true;
    public ScheduleTrigger Trigger { get; set; } = ScheduleTrigger.Weekly;
    public int Hour { get; set; } = 3;
    public int Minute { get; set; }
    public DayOfWeek DayOfWeek { get; set; } = DayOfWeek.Sunday;
    public int DayOfMonth { get; set; } = 1;

    /// <summary>Windows cleanup category ids (see <see cref="WindowsCleanupService.Catalog"/>).</summary>
    public List<string> WindowsCategoryIds { get; set; } = [];

    /// <summary>Clean browser caches (Browser Cleaner's Internet Cache item only).</summary>
    public bool CleanBrowserCache { get; set; }

    /// <summary>Which browsers' caches <see cref="CleanBrowserCache"/> clears
    /// (<see cref="BrowserCatalog"/> ids). Null on schedules saved before browsers
    /// could be chosen; those keep their old behaviour (Chrome, Edge and Firefox,
    /// via <see cref="AppSettings.ProtectedBrowsers"/>).</summary>
    public List<string>? BrowserIds { get; set; }

    /// <summary>Clean application temp files (Application Cleanup).</summary>
    public bool CleanAppTempFiles { get; set; }

    /// <summary>Which apps <see cref="CleanAppTempFiles"/> cleans (<see cref="AppCatalog"/>
    /// ids). Null on schedules saved before apps could be chosen; those keep their
    /// old behaviour of cleaning every detected app.</summary>
    public List<string>? AppIds { get; set; }

    /// <summary>Registry Care category names (e.g. "Shell Cache", "Windows Startup").</summary>
    public List<string> RegistryCategories { get; set; } = [];

    public ScheduleAction AfterClean { get; set; } = ScheduleAction.Nothing;

    /// <summary>When true, Windows wakes the computer from sleep to run this task
    /// (timed triggers only). Depends on the machine's power settings allowing wake
    /// timers; Windows ignores it otherwise.</summary>
    public bool WakeToRun { get; set; }

    /// <summary>A short human-readable trigger summary for lists.</summary>
    public string TriggerSummary() => Trigger switch
    {
        ScheduleTrigger.Daily => $"Daily at {Hour:00}:{Minute:00}",
        ScheduleTrigger.Weekly => $"Weekly on {DayOfWeek} at {Hour:00}:{Minute:00}",
        ScheduleTrigger.Monthly => $"Monthly on day {DayOfMonth} at {Hour:00}:{Minute:00}",
        _ => "At logon"
    };
}

/// <summary>Builds Windows Scheduled Task (schtasks.exe) command lines. Kept pure so
/// the argument shape can be unit-tested without touching the machine's task store.</summary>
public static class ScheduledTask
{
    /// <summary>All CleanMachine tasks live under this folder, so they are easy to
    /// find (and clean up) in Task Scheduler.</summary>
    public const string Folder = "CleanMachine";

    public static string TaskName(string scheduleId)
    {
        ValidateScheduleId(scheduleId);
        return $@"{Folder}\Cleanup-{scheduleId}";
    }

    /// <summary>Builds schtasks /Create arguments using the full launch command
    /// (e.g. the exe path or a shell:AppsFolder identity for MSIX).</summary>
    public static string BuildCreateArguments(CleanupSchedule schedule, string launchCommand)
    {
        // The launch command already contains its own quotes (around the exe path, or
        // the shell:AppsFolder identity for MSIX). schtasks wraps /TR in quotes, so the
        // inner quotes must be escaped as \" - otherwise the doubled quotes make schtasks
        // reject the task ("could not register"), especially when the path has spaces
        // (e.g. C:\Program Files\...).
        var action = $"/TR \"{launchCommand.Replace("\"", "\\\"")}\"";
        var trigger = schedule.Trigger switch
        {
            ScheduleTrigger.Daily => $"/SC DAILY /ST {Clock(schedule)}",
            ScheduleTrigger.Weekly => $"/SC WEEKLY /D {DayToken(schedule.DayOfWeek)} /ST {Clock(schedule)}",
            ScheduleTrigger.Monthly => $"/SC MONTHLY /D {Math.Clamp(schedule.DayOfMonth, 1, 31)} /ST {Clock(schedule)}",
            _ => "/SC ONLOGON"
        };
        // /RL LIMITED: least privilege, so creating and running the task never needs admin.
        // /F: overwrite any existing task with the same name.
        return $"/Create /TN \"{TaskName(schedule.Id)}\" {action} {trigger} /RL LIMITED /F";
    }

    public static string BuildDeleteArguments(string scheduleId)
        => $"/Delete /TN \"{TaskName(scheduleId)}\" /F";

    /// <summary>Builds powershell.exe arguments that enable "Wake the computer to run
    /// this task" on an already-created task. schtasks.exe cannot set this flag, so it
    /// is applied as a best-effort second step. Only the WakeToRun setting is changed;
    /// the task's other settings, triggers, and principal are preserved.</summary>
    public static string BuildWakeToRunArguments(string scheduleId)
    {
        ValidateScheduleId(scheduleId);
        var name = $"Cleanup-{scheduleId}";
        var script =
            "$ErrorActionPreference='Stop';" +
            $"$t=Get-ScheduledTask -TaskPath '\\{Folder}\\' -TaskName '{name}';" +
            "$t.Settings.WakeToRun=$true;" +
            $"Set-ScheduledTask -TaskPath '\\{Folder}\\' -TaskName '{name}' -Settings $t.Settings | Out-Null";
        return $"-NoProfile -NonInteractive -Command \"{script}\"";
    }

    /// <summary>When a timed schedule next fires after <paramref name="now"/>, matching
    /// the trigger schtasks registers; null for an at-logon schedule. A monthly day
    /// the month does not have (the 31st in April) is skipped that month, as Task
    /// Scheduler does.</summary>
    public static DateTime? NextRun(CleanupSchedule schedule, DateTime now)
    {
        var hour = Math.Clamp(schedule.Hour, 0, 23);
        var minute = Math.Clamp(schedule.Minute, 0, 59);
        DateTime At(DateTime day) => day.Date.AddHours(hour).AddMinutes(minute);

        switch (schedule.Trigger)
        {
            case ScheduleTrigger.Daily:
            {
                var today = At(now);
                return today > now ? today : today.AddDays(1);
            }
            case ScheduleTrigger.Weekly:
            {
                var days = ((int)schedule.DayOfWeek - (int)now.DayOfWeek + 7) % 7;
                var candidate = At(now.AddDays(days));
                return candidate > now ? candidate : candidate.AddDays(7);
            }
            case ScheduleTrigger.Monthly:
            {
                var day = Math.Clamp(schedule.DayOfMonth, 1, 31);
                var month = new DateTime(now.Year, now.Month, 1);
                // Every day 1-31 occurs at least once in any 12 consecutive months.
                for (var i = 0; i <= 12; i++, month = month.AddMonths(1))
                {
                    if (day > DateTime.DaysInMonth(month.Year, month.Month)) continue;
                    var candidate = At(new DateTime(month.Year, month.Month, day));
                    if (candidate > now) return candidate;
                }
                return null;
            }
            default:
                return null;
        }
    }

    /// <summary>"Next run: ..." for the save confirmation, in the user's own date and
    /// time format.</summary>
    public static string DescribeNextRun(CleanupSchedule schedule, DateTime now)
        => NextRun(schedule, now) is { } next
            ? $"Next run: {next:dddd d MMMM} at {next:t}."
            : "It will run the next time you sign in to Windows.";

    /// <summary>True when the schedule actually has something to clean. An id left
    /// behind by a category a later build removed does not count: otherwise a
    /// schedule whose only picks no longer exist would stay registered (and could
    /// still apply its after-clean power action) while cleaning nothing.</summary>
    public static bool HasWork(CleanupSchedule schedule)
        => HasWork(schedule, legacyBrowserIds: null);

    internal static bool HasWork(CleanupSchedule schedule, IEnumerable<string>? legacyBrowserIds)
    {
        var browserIds = (IEnumerable<string>?)schedule.BrowserIds ?? legacyBrowserIds;
        return schedule.WindowsCategoryIds.Any(id =>
               WindowsCleanupService.Catalog.Any(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)))
           || (schedule.CleanBrowserCache && (browserIds is null
               || browserIds.Any(id => BrowserCatalog.Find(id) is { Family: not BrowserFamily.InternetExplorer })))
           || (schedule.CleanAppTempFiles && (schedule.AppIds is null
               || schedule.AppIds.Any(id => AppCatalog.Find(id) is not null)))
           || schedule.RegistryCategories.Any(id =>
               QuickCleanService.RegistryCategories.Contains(id, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Whether a schedule id is built only from characters that are safe
    /// to embed in a task name and in a <c>cmd.exe</c> command line.
    /// <para>
    /// Exposed so that settings loaded from disk can be filtered with exactly the
    /// rule the command builders enforce, rather than a second, looser copy of it
    /// that could drift.</para></summary>
    internal static bool IsValidScheduleId(string? scheduleId)
        => !string.IsNullOrWhiteSpace(scheduleId)
           && scheduleId.Length <= 64
           // ASCII only: char.IsLetterOrDigit also admits non-ASCII letters and
           // digits, which have no business in a cmd.exe command line (some are
           // "best fit" mapped to other characters on the way to the ANSI code page).
           && scheduleId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static void ValidateScheduleId(string scheduleId)
    {
        if (!IsValidScheduleId(scheduleId))
            throw new ArgumentException("Schedule id contains unsupported characters.", nameof(scheduleId));
    }

    private static string Clock(CleanupSchedule schedule)
        => $"{Math.Clamp(schedule.Hour, 0, 23):00}:{Math.Clamp(schedule.Minute, 0, 59):00}";

    private static string DayToken(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => "MON",
        DayOfWeek.Tuesday => "TUE",
        DayOfWeek.Wednesday => "WED",
        DayOfWeek.Thursday => "THU",
        DayOfWeek.Friday => "FRI",
        DayOfWeek.Saturday => "SAT",
        _ => "SUN"
    };
}

public sealed record ScheduleRunResult(int ItemsRemoved, long BytesRecovered, IReadOnlyList<string> Issues);
