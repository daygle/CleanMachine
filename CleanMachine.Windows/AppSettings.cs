using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;

namespace CleanMachine.Windows;

/// <summary>What should happen automatically when a monitored event fires
/// (a monitored browser closes, or free disk space crosses the threshold).</summary>
public enum ExitAction
{
    DoNothing = 0,
    CleanSilently = 1,
    CleanAndNotify = 2
}

/// <summary>Per-browser monitoring preferences: whether exit cleanup runs for
/// this browser, which action it takes, and which items the exit-clean covers.
/// <see cref="Items"/> holds explicit item ids; the safe-item resolver in
/// <see cref="AppSettings.EffectiveExitItems"/> decides what actually runs.</summary>
public sealed class BrowserMonitorSetting
{
    public string Browser { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public ExitAction AfterExit { get; set; } = ExitAction.CleanAndNotify;
    /// <summary>Item ids (from <see cref="BrowserCatalog"/>) the after-exit clean
    /// covers when explicitly configured. Null means "not configured yet" - the
    /// safe-item fallback applies. An empty set means the exit-clean does nothing
    /// for this browser.</summary>
    public HashSet<string>? Items { get; set; }
}

public sealed class AppSettings
{
    // Whether browser-exit cleanup runs at all. This is the "Monitor browsers"
    // switch on the Browser Cleaner page; the per-browser entries below refine it.
    public bool CleanOnBrowserExit { get; set; } = true;
    // Browser Cleaner page: when true, "Clean selected" closes running browsers
    // itself instead of refusing while any are open (graceful close first, then
    // leave any remaining processes alone after a 5s wait). Off by default,
    // which keeps the ask-first behavior of listing what must be closed.
    public bool CloseOpenBrowsersAutomatically { get; set; }
    // Explicit "start with Windows" preference, independent of background services.
    // The app is registered for logon startup when this is set OR a background
    // service (browser-exit cleaning / low-disk monitoring) needs it.
    public bool StartWithWindows { get; set; }
    // When false the main window is hidden from the taskbar and, when minimized,
    // it collapses to a system-tray icon instead.
    public bool ShowInTaskbar { get; set; } = true;
    // Tray behavior: four independent options.
    // Keep the tray icon visible for the whole app session - even while the window
    // is open - instead of only showing it while the window sits in the tray.
    public bool AlwaysShowTray { get; set; } = true;
    // Start minimized to tray on launch.
    public bool StartMinimizedToTray { get; set; }
    // Close button minimizes to tray instead of exiting.
    public bool CloseToTray { get; set; }
    // Minimize button sends to tray (keeps taskbar button).
    public bool MinimizeToTray { get; set; } = true;
    // While anything is cleaning, the tray icon spins (an amber comet arc) and
    // its tooltip reads "cleaning...". Off leaves the icon static; the tooltip
    // still flags the run so the tray stays an honest indicator.
    public bool TrayCleaningAnimation { get; set; } = true;
    // Application Cleanup page: when true, detected apps with nothing to clean
    // are shown in the list (greyed out) instead of being hidden.
    public bool ShowCleanApps { get; set; }
    public HashSet<string> ProtectedBrowsers { get; set; } = ["chrome", "edge", "firefox"];
    public HashSet<string> ExcludedPaths { get; set; } = [];
    // Per-item Windows cleanup enable/disable overrides. A category is enabled when it is
    // listed here as enabled, or when it is enabled by default and not explicitly disabled.
    public HashSet<string> DisabledCleanupCategories { get; set; } = [];
    public HashSet<string> EnabledCleanupCategories { get; set; } = [];

    // Overview "Quick Clean" per-area item selections. Each area's gear button edits
    // its list; the Quick Clean button then cleans exactly those items immediately.
    // A null list means "not configured yet" - Quick Clean falls back to a safe
    // default (all currently-enabled Safe Windows categories, all registry
    // categories, all installed apps). Browsers default to the three supported ones.
    public HashSet<string> QuickCleanBrowsers { get; set; } = ["chrome", "edge", "firefox"];
    public HashSet<string>? QuickCleanWindowsCategories { get; set; }
    public HashSet<string>? QuickCleanRegistryCategories { get; set; }
    public HashSet<string>? QuickCleanApps { get; set; }

    // Remembered per-item tick state on the Browser Cleaner page, keyed by
    // "browserId:itemId". A key that is absent falls back to the default (safe
    // items ticked, destructive items unticked); a present key overrides it with
    // the user's last choice, so selections survive navigation and restarts.
    public Dictionary<string, bool> BrowserCleanupSelection { get; set; } = [];

    // "Select everything, and keep selecting it", one switch per cleanup area so
    // the user can opt in area by area. When an area's switch is on, that page
    // defaults every item to selected - including the ones with nothing to clean
    // right now, and any item or category a future version adds - so the user
    // does not have to revisit the page each time something new is detected.
    // An individual untick still wins over the switch (it is written to the
    // area's own selection dictionary), so opting one item back out stays
    // possible. Automatic and background cleans remain limited to Safe-risk
    // categories regardless of these switches, so turning one on can never make
    // a background run delete user data.
    // Application Cleanup has no switch: its default is already "everything
    // selected", so a clean app is covered the day it gains temp files.
    public bool AutoSelectAllCategories { get; set; }
    public bool AutoSelectAllBrowsers { get; set; }
    public bool AutoSelectAllRegistry { get; set; }

    // Application Cleanup page: remembered per-item tick state keyed
    // "appId|itemPath" - the same identity AppCleanupService.CleanAsync takes.
    // An absent key falls back to the default (selected). Older versions keyed
    // it "appId:itemIndex"; the page migrates such a key the first time it
    // renders that item.
    public Dictionary<string, bool> AppCleanupSelection { get; set; } = [];

    // Registry Care page: remembered per-finding tick state keyed
    // "Hive|Path|ValueName". An absent key falls back to whether the finding is
    // eligible for automatic cleaning (or to AutoSelectAllRegistry, which includes
    // the ineligible ones the user can only ever have skipped).
    public Dictionary<string, bool> RegistryCareSelection { get; set; } = [];

    // Per-browser monitoring: entries use canonical ids (chrome, edge, firefox).
    public List<BrowserMonitorSetting> BrowserMonitors { get; set; } =
    [
        new() { Browser = "chrome" },
        new() { Browser = "edge" },
        new() { Browser = "firefox" }
    ];

    // System monitoring: clean safe categories when free disk space on the
    // Windows drive drops below the threshold. Opt-in; never fires more than
    // once per hour and only re-arms after free space recovers.
    public bool SystemMonitoringEnabled { get; set; }
    public double SystemMonitorFreeSpaceGb { get; set; } = 1.0;
    // Display unit for the threshold above, "GB" or "MB". The value itself is always
    // stored in GB; this is only which unit the Settings UI shows and edits in.
    public string SystemMonitorFreeSpaceUnit { get; set; } = "GB";
    // What the low-disk trigger does when it fires. Clean-and-notify on a fresh
    // install: every automatic trigger reports what it did by default.
    public ExitAction SystemMonitorAction { get; set; } = ExitAction.CleanAndNotify;

    // Automatic cleanup: run a safe clean once each time CleanMachine starts (paired
    // with "Start with Windows" this cleans at every logon).
    public bool CleanAtStartup { get; set; }
    // Completion toast for the startup clean; on by default (the browser-exit and
    // low-disk triggers choose this via their ExitAction instead).
    public bool StartupCleanNotify { get; set; } = true;
    // Automatic cleanup: run a safe clean after the machine has been idle this many
    // minutes (fires once per idle period; re-arms after the next activity).
    public bool IdleCleanEnabled { get; set; }
    public int IdleCleanMinutes { get; set; } = 15;
    // Completion toast for the idle clean; on by default (the browser-exit and
    // low-disk triggers choose this via their ExitAction instead).
    public bool IdleCleanNotify { get; set; } = true;
    // Automatic cleanup: empty Recycle Bin items older than this many days.
    public bool RecycleBinAutoEmptyEnabled { get; set; }
    public int RecycleBinAutoEmptyDays { get; set; } = 30;
    public bool RecycleBinAutoEmptyNotify { get; set; } = true;
    // Which categories the startup and idle cleans remove. Each is independent; null
    // means every enabled category on the Windows Cleanup page. Automatic runs only
    // ever offer/clean Safe-risk categories (Review/Advanced are never included).
    public HashSet<string>? StartupCleanCategories { get; set; }
    public HashSet<string>? IdleCleanCategories { get; set; }
    // Browser Cleaner and Application Cleanup items the startup and idle cleans also
    // remove: browser ids whose Internet Cache is cleared (never history, cookies or
    // other saved data) and AppCatalog ids whose temp files are cleared. Empty by
    // default, so existing setups keep cleaning only their Windows categories.
    public HashSet<string> StartupCleanBrowsers { get; set; } = [];
    public HashSet<string> StartupCleanApps { get; set; } = [];
    public HashSet<string> IdleCleanBrowsers { get; set; } = [];
    public HashSet<string> IdleCleanApps { get; set; } = [];
    // Which Safe Windows categories the low-disk-space monitor cleans. A null set
    // means "not configured" - it falls back to every Safe category enabled on the
    // Windows Cleanup page. An empty set means the user deselected everything, so
    // the monitor cleans nothing.
    public HashSet<string>? SystemMonitorCategories { get; set; }
    // Browser caches and application temp files the low-disk-space monitor also
    // clears, like the startup and idle selections above. Empty by default.
    public HashSet<string> SystemMonitorBrowsers { get; set; } = [];
    public HashSet<string> SystemMonitorApps { get; set; } = [];

    // The background agent has no standalone switch: it runs whenever a service
    // that needs it is enabled (automatic cleanup).
    // Windows startup registration follows the same rule, so the app is present
    // while the window is closed. Derived, so it is never persisted.
    [JsonIgnore]
    public bool RequiresBackgroundAgent =>
        CleanOnBrowserExit
        || SystemMonitoringEnabled
        || IdleCleanEnabled
        || RecycleBinAutoEmptyEnabled;

    // The app is registered to launch at logon when the user asked for it, when a
    // background service needs it running while the window is closed, or when a
    // startup clean is set (which only makes sense if the app starts at logon).
    // Derived, never persisted.
    [JsonIgnore]
    public bool ShouldStartWithWindows => StartWithWindows || RequiresBackgroundAgent || CleanAtStartup;

    // User-defined cleanup schedules, executed by Windows Task Scheduler so they run
    // even when the app is closed. An optional action (shutdown/restart/sleep) can
    // follow a successful run.
    public List<CleanupSchedule> Schedules { get; set; } = [];

    /// <summary>The Settings page's exclusion box: one path per line. A multi-line
    /// WinUI TextBox separates lines with a bare '\r' (not "\r\n" or "\n"), so
    /// splitting on '\n' alone turned every list the user typed into ONE path
    /// ("C:\a\rC:\b") that matched nothing - the exclusions were saved, shown
    /// back, and silently never applied. Both separators are accepted so text
    /// pasted in either form works too. Explorer's "Copy as path" wraps the path in
    /// quotes, which are not part of it and would keep it from ever matching.</summary>
    public static HashSet<string> ParseExcludedPaths(string text)
        => text
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim().Trim('"').Trim())
            .Where(line => line.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public BrowserMonitorSetting? FindBrowserMonitor(string browser) =>
        BrowserMonitors.FirstOrDefault(m => m.Browser.Equals(browser, StringComparison.OrdinalIgnoreCase));

    /// <summary>The item ids a browser's after-exit clean covers: the monitor's
    /// explicit selection when configured, otherwise every non-destructive catalog
    /// item for that browser's family (the safe "caches and similar" default).
    /// Destructive items are excluded from the default. An explicit per-browser
    /// opt-in may include them, but only while that browser is still closed.
    /// Unknown ids (items the catalog no longer offers) are ignored; an explicit empty set means the
    /// exit-clean does nothing for that browser.</summary>
    public IReadOnlySet<string> EffectiveExitItems(string browser)
    {
        var browserDefinition = BrowserCatalog.Find(browser);
        if (browserDefinition is null) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var catalogItems = BrowserCatalog.ItemsFor(browserDefinition.Family);
        if (FindBrowserMonitor(browser)?.Items is { } chosen)
            // An explicit selection is honored as-is, including any destructive items
            // the user opted in to (they are unticked by default in the picker).
            // Project back to the catalog's canonical ids: BrowserCleanupService
            // matches item ids with ordinal comparisons, so a stored "CACHE" must
            // come out as "cache" or it would silently clean nothing.
            return catalogItems
                .Where(item => chosen.Any(id => id.Equals(item.Id, StringComparison.OrdinalIgnoreCase)))
                .Select(item => item.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // No explicit selection: the safe default excludes destructive items, so a
        // background clean never wipes user data unless it was deliberately enabled.
        return catalogItems
            .Where(item => !item.Destructive)
            .Select(item => item.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static string FilePath => Path.Combine(
        AppDataPaths.Root, "settings.json");

    /// <summary>Cheap change detector for settings.json: its last-write time and
    /// length, or null when it is missing or unreadable. Lets a frequent poller
    /// (the background agent's 5-second tick) skip re-reading and re-parsing a
    /// file that has not changed. Every save replaces the file through a fresh
    /// temp file, so a save always moves the stamp.</summary>
    internal static (DateTime LastWriteUtc, long Length)? FileStamp()
    {
        try
        {
            var info = new FileInfo(FilePath);
            return info.Exists ? (info.LastWriteTimeUtc, info.Length) : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    // settings.json decides what this app is allowed to delete: which categories
    // run, which paths are excluded, which browsers are monitored, and whether a
    // schedule shuts the machine down afterwards. It is a plain file in the user's
    // own profile, so it is not a secret and cannot be made one - anything running
    // as this user could edit it directly. What can be done is to stop a bad or
    // hostile file from doing anything the user never configured: the values below
    // bound what is read, and Sanitize clamps every value that later reaches a
    // deletion, a command line, or a task scheduler call.
    private const long MaxSettingsBytes = 4L * 1024 * 1024;
    private const int MaxCollectionEntries = 4096;
    private const int MaxEntryLength = 1024;
    private const int MaxSchedules = 64;

    public static async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await SaveGate.WaitAsync(cancellationToken);
            try
            {
                // Read under the same gate as replacement: an open Windows
                // destination handle can prevent File.Move from overwriting it.
                var path = FilePath;
                if (File.Exists(path))
                {
                    await using var stream = File.OpenRead(path);
                    if (stream.Length <= MaxSettingsBytes)
                    {
                        var loaded = await JsonSerializer.DeserializeAsync<AppSettings>(
                            stream, cancellationToken: cancellationToken);
                        if (loaded is not null)
                        {
                            loaded.Sanitize();
                            loaded._baseline = JsonSerializer.SerializeToNode(loaded)!.AsObject();
                            return loaded;
                        }
                    }
                }
            }
            finally { SaveGate.Release(); }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        var defaults = new AppSettings();
        defaults._baseline = JsonSerializer.SerializeToNode(defaults)!.AsObject();
        return defaults;
    }

    /// <summary>Puts everything read from disk back into the range the app can
    /// actually act on, and replaces anything structurally wrong with the
    /// default. Called on every load, so a hand-edited or corrupted file degrades
    /// to "settings were not understood" rather than to an out-of-range hour, an
    /// unbounded exclusion list, or a schedule id that would be rejected - or
    /// worse, accepted - by the command-line builders.
    /// <para>
    /// This is hardening, not authentication: it does not stop a process already
    /// running as this user from choosing what gets cleaned. It makes the file
    /// unremarkable input to the rest of the app instead of a channel into it.
    /// </para></summary>
    internal AppSettings Sanitize()
    {
        ProtectedBrowsers = CapSet(ProtectedBrowsers, ["chrome", "edge", "firefox"]);
        ExcludedPaths = CapSet(ExcludedPaths, []);
        DisabledCleanupCategories = KnownCategories(CapSet(DisabledCleanupCategories, []), WindowsCleanupCategoryIds);
        EnabledCleanupCategories = KnownCategories(CapSet(EnabledCleanupCategories, []), WindowsCleanupCategoryIds);
        QuickCleanBrowsers = CapSet(QuickCleanBrowsers, ["chrome", "edge", "firefox"]);
        QuickCleanWindowsCategories = KnownCategoriesOrNull(CapSetOrNull(QuickCleanWindowsCategories), WindowsCleanupCategoryIds);
        QuickCleanRegistryCategories = KnownCategoriesOrNull(CapSetOrNull(QuickCleanRegistryCategories), RegistryCleanupCategoryIds);
        QuickCleanApps = CapSetOrNull(QuickCleanApps);
        StartupCleanCategories = KnownCategoriesOrNull(CapSetOrNull(StartupCleanCategories), WindowsCleanupCategoryIds);
        IdleCleanCategories = KnownCategoriesOrNull(CapSetOrNull(IdleCleanCategories), WindowsCleanupCategoryIds);
        StartupCleanBrowsers = CapSet(StartupCleanBrowsers, []);
        StartupCleanApps = CapSet(StartupCleanApps, []);
        IdleCleanBrowsers = CapSet(IdleCleanBrowsers, []);
        IdleCleanApps = CapSet(IdleCleanApps, []);
        SystemMonitorCategories = KnownCategoriesOrNull(CapSetOrNull(SystemMonitorCategories), WindowsCleanupCategoryIds);
        SystemMonitorBrowsers = CapSet(SystemMonitorBrowsers, []);
        SystemMonitorApps = CapSet(SystemMonitorApps, []);

        if (BrowserCleanupSelection is null || BrowserCleanupSelection.Count > MaxCollectionEntries)
            BrowserCleanupSelection = [];
        if (AppCleanupSelection is null || AppCleanupSelection.Count > MaxCollectionEntries)
            AppCleanupSelection = [];
        if (RegistryCareSelection is null || RegistryCareSelection.Count > MaxCollectionEntries)
            RegistryCareSelection = [];

        // Thresholds and intervals. Each has a real bound: a negative or absurd
        // free-space value would make the low-disk monitor fire constantly or
        // never, and an absurd interval would leave a scheduled task unusable.
        if (double.IsNaN(SystemMonitorFreeSpaceGb) || double.IsInfinity(SystemMonitorFreeSpaceGb))
            SystemMonitorFreeSpaceGb = 1.0;
        SystemMonitorFreeSpaceGb = Math.Clamp(SystemMonitorFreeSpaceGb, 0.01, 1_000_000);
        if (SystemMonitorFreeSpaceUnit is not ("MB" or "GB")) SystemMonitorFreeSpaceUnit = "GB";
        if (!Enum.IsDefined(SystemMonitorAction)) SystemMonitorAction = ExitAction.CleanAndNotify;
        if (IdleCleanMinutes <= 0) IdleCleanMinutes = 15;
        else IdleCleanMinutes = Math.Clamp(IdleCleanMinutes, 1, 1440);
        if (RecycleBinAutoEmptyDays <= 0) RecycleBinAutoEmptyDays = 30;
        else RecycleBinAutoEmptyDays = Math.Clamp(RecycleBinAutoEmptyDays, 1, 3650);

        if (BrowserMonitors is null)
        {
            BrowserMonitors = [];
        }
        else
        {
            BrowserMonitors = BrowserMonitors
                .Where(m => m is not null && !string.IsNullOrWhiteSpace(m.Browser))
                .Take(MaxCollectionEntries)
                .ToList();
            foreach (var monitor in BrowserMonitors)
            {
                if (!Enum.IsDefined(monitor.AfterExit)) monitor.AfterExit = ExitAction.CleanAndNotify;
                monitor.Items = monitor.Items is null
                    ? null
                    : monitor.Items.Where(id => !string.IsNullOrWhiteSpace(id) && id.Length <= MaxEntryLength)
                        .Take(MaxCollectionEntries)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }

        if (Schedules is null)
        {
            Schedules = [];
        }
        else
        {
            // A schedule id is embedded in a task name and in a cmd.exe command
            // line, so it is filtered with the same rule the builders enforce
            // rather than trusted from the file.
            Schedules = Schedules
                .Where(s => s is not null && ScheduledTask.IsValidScheduleId(s.Id))
                .DistinctBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
                .Take(MaxSchedules)
                .Select(s =>
                {
                    s.Hour = Math.Clamp(s.Hour, 0, 23);
                    s.Minute = Math.Clamp(s.Minute, 0, 59);
                    s.DayOfMonth = Math.Clamp(s.DayOfMonth, 1, 31);
                    if (!Enum.IsDefined(s.Trigger)) s.Trigger = ScheduleTrigger.Weekly;
                    if (!Enum.IsDefined(s.DayOfWeek)) s.DayOfWeek = DayOfWeek.Sunday;
                    if (!Enum.IsDefined(s.AfterClean)) s.AfterClean = ScheduleAction.Nothing;
                    s.WindowsCategoryIds = KnownCategories(CapList(s.WindowsCategoryIds), WindowsCleanupCategoryIds);
                    s.RegistryCategories = KnownCategories(CapList(s.RegistryCategories), RegistryCleanupCategoryIds);
                    // Null stays null: it marks a schedule saved before browsers and
                    // apps could be chosen, which keeps its old "all" behaviour.
                    if (s.BrowserIds is not null) s.BrowserIds = CapList(s.BrowserIds);
                    if (s.AppIds is not null) s.AppIds = CapList(s.AppIds);
                    if (string.IsNullOrWhiteSpace(s.Name) || s.Name.Length > 200) s.Name = "Scheduled cleanup";
                    return s;
                })
                .ToList();
        }

        return this;
    }

    // Categories a later build removed stay behind in an already-saved file (the
    // phantom "MUI Cache" registry category is one). Pruning every stored category
    // list against the current catalogs on load keeps those ids out of the pickers
    // and out of ScheduledTask.HasWork, which would otherwise count a schedule that
    // can only clean nothing as live and keep its task registered.
    private static readonly Dictionary<string, string> WindowsCleanupCategoryIds =
        WindowsCleanupService.Catalog.ToDictionary(c => c.Id, c => c.Id, StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> RegistryCleanupCategoryIds =
        QuickCleanService.RegistryCategories.ToDictionary(id => id, StringComparer.OrdinalIgnoreCase);

    /// <summary>Keeps only entries the current catalog still offers, projected back
    /// to the catalog's canonical spelling so a stored id that differs only in case
    /// cannot survive into an ordinal comparison elsewhere.</summary>
    private static HashSet<string> KnownCategories(HashSet<string> stored, Dictionary<string, string> known)
        => stored.Where(known.ContainsKey)
            .Select(id => known[id])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static HashSet<string>? KnownCategoriesOrNull(HashSet<string>? stored, Dictionary<string, string> known)
        => stored is null ? null : KnownCategories(stored, known);

    private static List<string> KnownCategories(List<string> stored, Dictionary<string, string> known)
        => stored.Where(known.ContainsKey)
            .Select(id => known[id])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Bounds a set of ids, falling back to the default when the stored
    /// one is absent or implausibly large. Entries are capped in length because
    /// they end up compared against and matched to catalog ids and paths.</summary>
    private static HashSet<string> CapSet(HashSet<string>? stored, HashSet<string> fallback)
        => stored is null || stored.Count > MaxCollectionEntries
            ? fallback
            : stored
                .Where(value => !string.IsNullOrWhiteSpace(value) && value.Length <= MaxEntryLength)
                .Take(MaxCollectionEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The nullable-property form of <see cref="CapSet"/>. Null has to
    /// stay null here: to the callers a null set means "not configured, use the
    /// default", while an empty set means "the user chose nothing", and those
    /// are different decisions that must not collapse into each other.</summary>
    private static HashSet<string>? CapSetOrNull(HashSet<string>? stored)
        => stored is null ? null : stored.Count > MaxCollectionEntries
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : stored
                .Where(value => !string.IsNullOrWhiteSpace(value) && value.Length <= MaxEntryLength)
                .Take(MaxCollectionEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static List<string> CapList(List<string>? stored)
        => stored is null || stored.Count > MaxCollectionEntries
            ? []
            : stored.Where(value => !string.IsNullOrWhiteSpace(value) && value.Length <= MaxEntryLength)
                    .Take(MaxCollectionEntries)
                    .ToList();

    private JsonObject? _baseline;
    private readonly SemaphoreSlim _instanceSaveGate = new(1, 1);

    public Task SaveAsync(CancellationToken cancellationToken = default)
        => SaveToAsync(FilePath, cancellationToken);

    // Test seam uses scratch storage; production callers cannot change the path.
    internal async Task SaveToAsync(string path, CancellationToken token = default)
    {
        await _instanceSaveGate.WaitAsync(token);
        try
        {
            var snapshot = JsonSerializer.SerializeToNode(this)!.AsObject();
            var baseline = _baseline ?? JsonSerializer.SerializeToNode(new AppSettings())!.AsObject();
            await SaveGate.WaitAsync(token);
            try
            {
                var latest = await ReadLatestAsync(path, token) ?? baseline.DeepClone().AsObject();
                var merged = MergeChanges(baseline, snapshot, latest);
                PruneMergedCategories(merged);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temp = path + $".{Guid.NewGuid():N}.tmp";
                try
                {
                    await File.WriteAllTextAsync(temp, merged.ToJsonString(IndentedJson), token);
                    token.ThrowIfCancellationRequested();
                    File.Move(temp, path, true);
                    // Retain the local snapshot baseline, NOT merged external values:
                    // a stale page must not turn unrelated values into local edits.
                    _baseline = snapshot;
                }
                finally
                {
                    // A failed or interrupted write must not leave a stray temp file;
                    // ignore cleanup errors so the real save failure is not hidden.
                    try { if (File.Exists(temp)) File.Delete(temp); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            finally { SaveGate.Release(); }
        }
        finally { _instanceSaveGate.Release(); }
    }

    /// <summary>Shared by every JSON file the app writes (settings, stats, activity,
    /// backup provenance): options instances cache serialization metadata, so one
    /// per write was a needless allocation (CA1869).</summary>
    internal static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    /// <summary>The settings currently on disk, as the base the merge writes over.
    /// Null when there is no file, or when it is not a readable JSON object: that is
    /// exactly the case <see cref="LoadAsync"/> already treated as "use defaults", so
    /// the save replaces it. Throwing here instead left a corrupt file unsaveable
    /// forever - every change the user made failed until they deleted it by hand.
    /// An oversized file still throws: it is refused, not silently overwritten.</summary>
    private static async Task<JsonObject?> ReadLatestAsync(string path, CancellationToken token)
    {
        if (!File.Exists(path)) return null;
        await using var input = File.OpenRead(path);
        if (input.Length > MaxSettingsBytes) throw new InvalidDataException("Settings file exceeds the size limit.");
        try { return await JsonNode.ParseAsync(input, cancellationToken: token) as JsonObject; }
        catch (JsonException) { return null; }
    }

    internal static JsonObject MergeChanges(JsonObject baseline, JsonObject edited, JsonObject latest)
    {
        var result = latest.DeepClone().AsObject();
        foreach (var (key, value) in edited)
        {
            var old = baseline[key];
            if (JsonNode.DeepEquals(old, value)) continue;
            if (old is JsonObject oldMap && value is JsonObject newMap && result[key] is JsonObject currentMap)
            {
                var updated = MergeChanges(oldMap, newMap, currentMap);
                foreach (var removed in oldMap.Select(p => p.Key).Except(newMap.Select(p => p.Key))) updated.Remove(removed);
                result[key] = updated;
            }
            else if (old is JsonArray oldArray && value is JsonArray newArray && result[key] is JsonArray currentArray)
            {
                if (key is "Schedules" or "BrowserMonitors")
                {
                    var identity = key == "Schedules" ? "Id" : "Browser";
                    // Entries keyed by identity. The file on disk is untrusted input:
                    // an entry without a string identity is dropped, and a duplicate
                    // identity keeps its first entry (as Sanitize does on load). The
                    // JsonObject constructor throws on either, which made the save fail.
                    JsonObject Map(JsonArray array)
                    {
                        var map = new JsonObject();
                        foreach (var node in array.OfType<JsonObject>())
                        {
                            if (node[identity] is not JsonValue id || !id.TryGetValue<string>(out var name)) continue;
                            map.TryAdd(name.ToUpperInvariant(), node.DeepClone());
                        }
                        return map;
                    }
                    var oldEntries = Map(oldArray);
                    var newEntries = Map(newArray);
                    var entries = MergeChanges(oldEntries, newEntries, Map(currentArray));
                    foreach (var removed in oldEntries.Select(p => p.Key).Except(newEntries.Select(p => p.Key))) entries.Remove(removed);
                    result[key] = new JsonArray(entries.Select(p => p.Value?.DeepClone()).ToArray());
                }
                else if (oldArray.All(n => n is JsonValue) && newArray.All(n => n is JsonValue))
                {
                    var removed = oldArray.Where(n => !newArray.Any(v => JsonNode.DeepEquals(v, n))).ToArray();
                    var added = newArray.Where(n => !oldArray.Any(v => JsonNode.DeepEquals(v, n))).ToArray();
                    var array = new JsonArray(currentArray.Where(n => !removed.Any(v => JsonNode.DeepEquals(v, n)))
                        .Select(n => n?.DeepClone()).ToArray());
                    foreach (var n in added) if (!array.Any(v => JsonNode.DeepEquals(v, n))) array.Add(n?.DeepClone());
                    result[key] = array;
                }
                else result[key] = value.DeepClone();
            }
            else result[key] = value?.DeepClone();
        }
        return result;
    }

    /// <summary>Drops category ids the current catalogs no longer offer from the
    /// merged settings before they are written. Sanitize() prunes what this process
    /// loads, but the merge deliberately keeps values other windows wrote, so a
    /// category removed by a later build (the phantom "MUI Cache", for example)
    /// would otherwise stay in settings.json forever.</summary>
    internal static void PruneMergedCategories(JsonObject settings)
    {
        PruneCategoryArray(settings, "EnabledCleanupCategories", WindowsCleanupCategoryIds);
        PruneCategoryArray(settings, "DisabledCleanupCategories", WindowsCleanupCategoryIds);
        PruneCategoryArray(settings, "QuickCleanWindowsCategories", WindowsCleanupCategoryIds);
        PruneCategoryArray(settings, "QuickCleanRegistryCategories", RegistryCleanupCategoryIds);
        PruneCategoryArray(settings, "StartupCleanCategories", WindowsCleanupCategoryIds);
        PruneCategoryArray(settings, "IdleCleanCategories", WindowsCleanupCategoryIds);
        PruneCategoryArray(settings, "SystemMonitorCategories", WindowsCleanupCategoryIds);
        if (settings["Schedules"] is not JsonArray schedules) return;
        foreach (var schedule in schedules.OfType<JsonObject>())
        {
            PruneCategoryArray(schedule, "WindowsCategoryIds", WindowsCleanupCategoryIds);
            PruneCategoryArray(schedule, "RegistryCategories", RegistryCleanupCategoryIds);
        }
    }

    /// <summary>Rewrites one stored id array to its known entries in catalog
    /// spelling, keeping the stored order and dropping anything a catalog no longer
    /// offers. A missing or null value is left alone: null stores "not configured".</summary>
    private static void PruneCategoryArray(JsonObject owner, string key, Dictionary<string, string> known)
    {
        if (owner[key] is not JsonArray stored) return;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kept = new List<JsonNode?>();
        foreach (var node in stored)
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out var id)) continue;
            if (!known.TryGetValue(id, out var canonical) || !seen.Add(canonical)) continue;
            kept.Add(JsonValue.Create(canonical));
        }
        owner[key] = new JsonArray(kept.ToArray());
    }

    private static readonly ProcessGate SaveGate = new("settings");
}
