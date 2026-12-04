using Microsoft.UI.Xaml;

namespace CleanMachine.Windows;

public partial class App : Application
{
    private BackgroundAgent? _agent;
    private CancellationTokenSource? _agentCts;
    private Task? _agentTask;
    private int _agentGeneration;
    private readonly object _agentLock = new();
    private Mutex? _instanceMutex;
    private InstanceEvents? _instanceEvents;
    private Thread? _instanceEventsThread;
    private Microsoft.UI.Dispatching.DispatcherQueue? _uiDispatcher;

    public static Window? MainWindow { get; private set; }

    /// <summary>True when this instance was launched by the logon startup entry or
    /// restarted after a Store update (<c>--background</c>), so the window should
    /// open straight to the tray instead of onto the desktop.</summary>
    public static bool LaunchedInBackground { get; private set; }

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    /// <summary>Last-chance handler for exceptions escaping UI event handlers. Most
    /// of the app's handlers are <c>async void</c>, so a transient failure in one
    /// (a settings file briefly locked by an antivirus scan, say) would otherwise
    /// take the whole process - tray icon, background agent and all - down with
    /// it. The failure is recorded in the activity log instead, so it stays
    /// visible without costing the user the running app.</summary>
    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        try
        {
            _ = new ActivityStore().AddAsync(new ActivityEntry(
                DateTimeOffset.UtcNow,
                "Unexpected Error",
                e.Exception?.Message ?? e.Message));
        }
        catch { /* logging the failure is best-effort */ }
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Headless entry point used by Windows Scheduled Tasks. No window is created;
        // the process runs the cleanup, records activity, and exits.
        if (TryReadScheduledRun(Environment.GetCommandLineArgs(), out var scheduleId))
        {
            await RunScheduledCleanupAsync(scheduleId);
            Exit();
            return;
        }

        // The in-app uninstaller launches the app with --shutdown to ask a running
        // copy to exit before its package is removed. This process never becomes a
        // GUI instance; it just delivers the request and force-kills as a last
        // resort, so the removal can immediately proceed.
        if (HasShutdownArgument(Environment.GetCommandLineArgs()))
        {
            SingleInstance.HandleShutdownArgument();
            Exit();
            return;
        }

        // Single GUI instance: a second launch signals the running copy to show its
        // window (out of the tray if needed) and exits instead of forking a process.
        if (SingleInstance.TryAcquire() is not { } instanceMutex)
        {
            SingleInstance.RequestOtherInstanceActivate();
            Exit();
            return;
        }
        _instanceMutex = instanceMutex;
        // Come back (to the tray) when a Store update closes this instance.
        UpdateRestart.Register();
        // A logon autostart opens to the tray, not the desktop. The packaged startup
        // task passes no arguments, so it is recognised by its activation kind; the
        // unpackaged Run value and the post-update restart pass --background.
        LaunchedInBackground = IsStartupTaskActivation() || Environment.GetCommandLineArgs()
            .Any(a => a.Equals("--background", StringComparison.OrdinalIgnoreCase));
        // The listener runs on its own thread; UI work it triggers is posted through
        // the dispatcher captured here on the UI thread.
        _uiDispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

        MainWindow = new MainWindow();
        MainWindow.Activate();
        AppNotifications.Register();
        StartInstanceEventsListener();

        var settings = await AppSettings.LoadAsync();
        BrowserCleanupService.RemoveLegacyStateFile();
        // Run startup cleanup before enabling periodic/background cleanup so the two
        // paths cannot mutate the same files concurrently on first launch. A failed
        // startup clean must not stop the background services below from starting.
        if (settings.CleanAtStartup)
        {
            try
            {
                await RunSafeCleanAsync(settings, "Startup Cleanup", "At startup", settings.StartupCleanCategories, settings.StartupCleanNotify, CancellationToken.None,
                    settings.StartupCleanBrowsers, settings.StartupCleanApps);
            }
            catch { /* the startup clean is best-effort, like every automatic run */ }
        }
        if (settings.RequiresBackgroundAgent)
            StartBackgroundAgent();
        // Bring logon startup in line with the saved choice: the packaged startup
        // task (which also retires the Run value older versions wrote), or on an
        // unpackaged build a repair of a Run value left pointing at a deleted
        // folder. Mirrors SyncAllAsync for the OS task store below.
        await StartupRegistration.SyncAsync(settings.ShouldStartWithWindows, Environment.ProcessPath);
        // Keep the OS task store in step with whatever schedules are saved.
        _ = ScheduleService.SyncAllAsync(settings);
    }

    private static bool IsStartupTaskActivation()
    {
        try
        {
            return Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs().Kind
                == Microsoft.Windows.AppLifecycle.ExtendedActivationKind.StartupTask;
        }
        catch { return false; } // unpackaged, or activation info unavailable
    }

    private static bool HasShutdownArgument(string[] arguments) =>
        arguments.Any(a => a.Equals("--shutdown", StringComparison.OrdinalIgnoreCase));

    /// <summary>Starts the background thread that waits on the named shutdown and
    /// activate events (owned by this instance) so the uninstaller - or a second app
    /// launch - can reach a running copy that is sitting in the tray with no window.</summary>
    private void StartInstanceEventsListener()
    {
        if (_instanceEvents is not null) return;
        _instanceEvents = SingleInstance.TryCreateEvents();
        if (_instanceEvents is null) return; // signalling unavailable; the app still runs
        _instanceEventsThread = new Thread(RunInstanceEventListener)
        {
            IsBackground = true, // never keep the process alive on its own
            Name = "CleanMachine.InstanceEvents"
        };
        _instanceEventsThread.Start();
    }

    private void RunInstanceEventListener()
    {
        try
        {
            var events = _instanceEvents!;
            var handles = new WaitHandle[] { events.Shutdown, events.Activate };
            while (true)
            {
                switch (WaitHandle.WaitAny(handles))
                {
                    case 0: // Shutdown: quit exactly like the tray menu's Exit.
                        // RequestExit alone: it sets the tray flag and then calls Exit()
                        // inside its own dispatcher callback, so the close-to-tray
                        // interception can never cancel the shutdown. Calling Exit()
                        // directly here would race the pending dispatcher work.
                        if (MainWindow is MainWindow window)
                            _uiDispatcher?.TryEnqueue(window.RequestExit);
                        else
                            Exit();
                        return;
                    case 1: // Activate: show and foreground the window.
                        _uiDispatcher?.TryEnqueue(() => (MainWindow as MainWindow)?.RequestShowFromTray());
                        break;
                    default:
                        return; // events disposed: stopping
                }
            }
        }
        catch { /* signalling is best-effort; never crash the listener */ }
    }

    /// <summary>Stops the IPC listener and releases the single-instance mutex; used
    /// when the app is asked to exit so a new instance can start immediately.</summary>
    public void StopInstanceEvents()
    {
        var thread = _instanceEventsThread;
        _instanceEventsThread = null;
        _instanceEvents?.Dispose(); // unblocks the listener's WaitAny
        _instanceEvents = null;
        thread?.Join(TimeSpan.FromSeconds(2));
        _instanceMutex?.Dispose();
        _instanceMutex = null;
    }

    private static bool TryReadScheduledRun(string[] arguments, out string scheduleId)
    {
        scheduleId = string.Empty;
        for (var i = 0; i < arguments.Length - 1; i++)
        {
            if (!arguments[i].Equals("--run-schedule", StringComparison.OrdinalIgnoreCase)) continue;
            scheduleId = arguments[i + 1];
            return !string.IsNullOrWhiteSpace(scheduleId);
        }
        return false;
    }

    private static async Task RunScheduledCleanupAsync(string scheduleId)
    {
        try
        {
            var settings = await AppSettings.LoadAsync();
            var schedule = settings.Schedules.FirstOrDefault(s =>
                s.Id.Equals(scheduleId, StringComparison.OrdinalIgnoreCase));
            if (schedule is null || !schedule.Enabled || !ScheduledTask.HasWork(schedule, settings.ProtectedBrowsers)) return;
            await ScheduleService.RunAsync(schedule, settings);
        }
        catch { /* a headless run must never surface a dialog or crash the process */ }
    }

    /// <summary>Starts or stops the background agent to match the enabled services,
    /// and keeps Windows startup registration in step so the app is present to run
    /// them while the window is closed. Call this after any change to a service that
    /// the agent powers (browser-exit cleaning or the low-disk-space monitor).
    /// Returns the packaged startup task's resulting state (see
    /// <see cref="StartupRegistration.SetEnabledAsync"/>) so a caller can tell the
    /// user when Windows has startup switched off for the app.</summary>
    public Task<global::Windows.ApplicationModel.StartupTaskState?> ApplyBackgroundServices(AppSettings settings)
    {
        if (settings.RequiresBackgroundAgent)
            StartBackgroundAgent();
        else
            StopBackgroundAgent();

        return StartupRegistration.SetEnabledAsync(settings.ShouldStartWithWindows, Environment.ProcessPath);
    }

    public void StartBackgroundAgent()
    {
        Task? previous;
        int generation;
        lock (_agentLock)
        {
            generation = ++_agentGeneration;
            previous = StopBackgroundAgentCore();
        }
        if (previous is { IsCompleted: false })
        {
            // Cancellation stops the timer immediately, but an in-flight cleanup may
            // still be finishing. Do not start the replacement agent until that work
            // has completed, otherwise settings changes can create overlapping agents.
            _ = StartAgentAfterAsync(previous, generation);
            return;
        }

        lock (_agentLock)
        {
            if (generation == _agentGeneration)
                CreateBackgroundAgent();
        }
    }

    private async Task StartAgentAfterAsync(Task previous, int generation)
    {
        try { await previous.ConfigureAwait(false); }
        catch { /* the old agent is already being replaced */ }
        lock (_agentLock)
        {
            if (generation == _agentGeneration)
                CreateBackgroundAgent();
        }
    }

    private void CreateBackgroundAgent()
    {
        _agentCts = new CancellationTokenSource();
        _agent = new BackgroundAgent(
            onBrowserExit: OnBrowserExitAsync,
            onTick: OnAgentTickAsync);
        // Start the loop on the thread pool: RunAsync captures the caller's
        // synchronization context at its first await, and starting it from the UI
        // thread made every tick - the 5-second process poll, browser-exit cleans,
        // monitors - run on the WinUI dispatcher, where any slow
        // synchronous stretch froze the window and fed WER's hang reports.
        var agent = _agent;
        var cts = _agentCts;
        _agentTask = Task.Run(async () =>
        {
            try { await agent.RunAsync(cts.Token); }
            finally
            {
                lock (_agentLock)
                {
                    if (ReferenceEquals(_agentCts, cts)) _agentCts = null;
                    cts.Dispose();
                }
            }
        });
    }

    /// <summary>Runs the configured after-exit action for one specific browser.
    /// Only that browser's targets are cleaned, and only if monitoring for it
    /// is enabled and an action is selected.</summary>
    private static async Task OnBrowserExitAsync(string browser, CancellationToken token)
    {
        try
        {
            var settings = await AppSettings.LoadAsync(token);
            if (!settings.CleanOnBrowserExit) return;
            var monitor = settings.FindBrowserMonitor(browser);
            if (monitor is null || !monitor.Enabled || monitor.AfterExit == ExitAction.DoNothing) return;

            var cleanup = new BrowserCleanupService();
            // Clean exactly the items the user picked for this browser (see
            // EffectiveExitItems): the catalog's safe items unless configured
            // otherwise. The browser that just closed is gone, but other browsers
            // may still be open - their files are never part of this browser's
            // item paths. Recheck only this browser after the delay, so a reopened
            // browser cannot have its saved data removed while running.
            var itemIds = settings.EffectiveExitItems(browser).ToArray();
            if (itemIds.Length == 0) return;

            // Give the OS a moment to release the cache files the browser had open.
            // Cleaning the instant the last process disappears often finds them still
            // locked - every file is skipped, so the pass reports nothing removed and
            // the "clean and notify" toast never fires. Wait, then retry once if the
            // first pass only hit locked files (no point retrying when there was
            // simply nothing to clean).
            CleanupReport report;
            var attempt = 0;
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), token);
                report = await cleanup.CleanItemsAsync(
                    itemIds.Select(id => (browser, id)),
                    token, requireBrowsersClosed: true,
                    excludedPaths: settings.ExcludedPaths);
                if (report.Result.ItemsRemoved > 0 || report.Skipped.Count == 0 || ++attempt >= 2) break;
            }
            await new CleanupStatsStore().RecordAsync(report.Result.ItemsRemoved, report.Result.BytesRecovered, CancellationToken.None);

            var displayName = BrowserCatalog.Find(browser)?.Name ?? browser;
            if (monitor.AfterExit == ExitAction.CleanAndNotify && report.Result.ItemsRemoved > 0)
                AppNotifications.ShowCleanupComplete("Browser cleanup complete", report.Result);
            await new ActivityStore().AddAsync(new ActivityEntry(
                DateTimeOffset.UtcNow,
                "Browser Monitoring",
                $"{displayName} closed - cleaned {report.Result.ItemsRemoved:N0} item(s), {AppNotifications.FormatBytes(report.Result.BytesRecovered)} recovered"),
                token);
        }
        catch { /* monitoring is best-effort; never let it kill the agent loop */ }
    }

    private static DateTimeOffset? _systemMonitorLastRun;
    private static bool _systemMonitorArmed = true;
    private static bool _idleCleanArmed = true;
    private static DateTimeOffset? _recycleBinLastRun;

    /// <summary>Runs every agent tick: the independent automatic-cleanup checks each
    /// decide for themselves whether to act, so one being off never blocks another.</summary>
    private static async Task OnAgentTickAsync(CancellationToken token)
    {
        AppSettings settings;
        try { settings = await LoadTickSettingsAsync(token); }
        catch { return; }
        await SystemMonitorTickAsync(settings, token);
        await IdleCleanTickAsync(settings, token);
        await RecycleBinTickAsync(settings, token);
    }

    // The agent ticks every 5 seconds for the life of the app. Re-reading and
    // re-parsing settings.json (and building its merge baseline) on every tick was
    // constant background I/O for a file that changes only when the user edits a
    // setting, so the last load is reused until the file's stamp moves. Ticks run
    // one at a time on the agent loop, so these need no locking.
    private static AppSettings? _tickSettings;
    private static (DateTime LastWriteUtc, long Length)? _tickSettingsStamp;

    private static async Task<AppSettings> LoadTickSettingsAsync(CancellationToken token)
    {
        var stamp = AppSettings.FileStamp();
        if (_tickSettings is { } cached && stamp is not null && stamp == _tickSettingsStamp)
            return cached;
        var settings = await AppSettings.LoadAsync(token);
        _tickSettings = settings;
        _tickSettingsStamp = stamp;
        return settings;
    }

    /// <summary>The Safe-risk categories an automatic clean removes: the given chosen
    /// set when configured, otherwise every Safe category enabled on the Windows
    /// Cleanup page. Review/Advanced categories are never included, so an unattended
    /// run can never touch them.</summary>
    private static List<CleanupCategory> SelectedSafeCategories(AppSettings settings, IReadOnlySet<string>? categoryIds) =>
        WindowsCleanupService.Catalog
            .Where(c => c.Risk == CleanupRisk.Safe
                && (categoryIds is { } set
                    ? set.Contains(c.Id)
                    : WindowsCleanupService.IsEnabled(c, settings)))
            .ToList();

    /// <summary>Cleans the given category selection - plus the trigger's chosen
    /// browsers' Internet Cache and applications' temp files - and
    /// logs the result (with a per-area breakdown) when anything was removed. Shared by
    /// the startup, idle and low-disk triggers; shows a toast only when the trigger's
    /// notify option is on (on by default, so every automatic run reports what it did).
    /// <para>Browser caches follow the Quick Clean rules: cache only, never history,
    /// cookies or passwords, and without requiring the browser to be closed (recently
    /// written cache files are left alone). One area failing never stops the others.</para></summary>
    private static async Task RunSafeCleanAsync(
        AppSettings settings,
        string activityTitle,
        string reason,
        IReadOnlySet<string>? categoryIds,
        bool notify,
        CancellationToken token,
        IReadOnlyCollection<string>? browserIds = null,
        IReadOnlyCollection<string>? appIds = null)
    {
        var selected = SelectedSafeCategories(settings, categoryIds);
        var browsers = browserIds is { Count: > 0 }
            ? QuickCleanService.BrowserCacheSelection(browserIds)
            : [];
        var apps = appIds is { Count: > 0 }
            ? appIds.Select(AppCatalog.Find).OfType<AppDefinition>().DistinctBy(a => a.Id).ToList()
            : [];
        if (selected.Count == 0 && browsers.Count == 0 && apps.Count == 0) return;

        var removed = 0;
        long bytes = 0;
        var details = new List<string>();

        try
        {
        if (selected.Count > 0)
        {
            try
            {
                var report = await new WindowsCleanupService().CleanSelectedAsync(
                    selected,
                    new WindowsCleanupOptions(ConfirmReviewCategories: false, ExcludedPaths: settings.ExcludedPaths),
                    cancellationToken: token);
                removed += report.Result.ItemsRemoved;
                bytes += report.Result.BytesRecovered;
                details.AddRange(ActivityStore.BreakdownLines(report.Breakdown) ?? []);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* best-effort; still run the other areas */ }
        }

        // One browser at a time so the activity entry can say which browser
        // each cache total came from.
        foreach (var browser in browsers)
        {
            try
            {
                var report = await new BrowserCleanupService().CleanItemsAsync(
                    ((string BrowserId, string ItemId)[])[browser], token, requireBrowsersClosed: false,
                    excludedPaths: settings.ExcludedPaths,
                    skipModifiedWithin: QuickCleanService.BrowserCacheRecentWindow);
                removed += report.Result.ItemsRemoved;
                bytes += report.Result.BytesRecovered;
                if (report.Result.ItemsRemoved > 0)
                    details.Add($"{BrowserCatalog.Find(browser.BrowserId)?.Name ?? browser.BrowserId} cache - {report.Result.ItemsRemoved:N0} item(s), {AppNotifications.FormatBytes(report.Result.BytesRecovered)}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* best-effort per browser */ }
        }

        if (apps.Count > 0)
        {
            var appService = new AppCleanupService();
            foreach (var app in apps)
            {
                try
                {
                    var scan = await appService.ScanAsync(app.Id, token);
                    var selection = scan is null ? [] : AppCleanupService.AllItems((AppScan[])[scan]);
                    if (selection.Count == 0) continue;
                    var report = await appService.CleanAsync(selection, token, excludedPaths: settings.ExcludedPaths);
                    removed += report.Result.ItemsRemoved;
                    bytes += report.Result.BytesRecovered;
                    if (report.Result.ItemsRemoved > 0)
                        details.Add($"{app.Name} temp files - {report.Result.ItemsRemoved:N0} item(s), {AppNotifications.FormatBytes(report.Result.BytesRecovered)}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* best-effort per app */ }
            }
        }

        var result = new CleanupResult(removed, bytes);
        await new CleanupStatsStore().RecordAsync(result.ItemsRemoved, result.BytesRecovered, CancellationToken.None);
        if (result.ItemsRemoved > 0)
        {
            if (notify)
                AppNotifications.ShowAutomaticCleanupComplete(activityTitle, result);
            await new ActivityStore().AddAsync(new ActivityEntry(
                DateTimeOffset.UtcNow,
                activityTitle,
                $"{reason} - cleaned {result.ItemsRemoved:N0} item(s), {AppNotifications.FormatBytes(result.BytesRecovered)} recovered",
                details.Count > 0 ? details : null), CancellationToken.None);
        }
        }
        catch (OperationCanceledException)
        {
            await CleanupJournal.RecordInterruptedAsync(activityTitle + " (completed areas)", removed, bytes);
            throw;
        }
    }

    /// <summary>Run a safe clean after the machine has been idle for the configured
    /// time. Fires once per idle period and re-arms after the next activity.</summary>
    private static async Task IdleCleanTickAsync(AppSettings settings, CancellationToken token)
    {
        try
        {
            if (!settings.IdleCleanEnabled) { _idleCleanArmed = true; return; }
            if (IdleTime().TotalMinutes < Math.Max(1, settings.IdleCleanMinutes)) { _idleCleanArmed = true; return; }
            if (!_idleCleanArmed) return;
            _idleCleanArmed = false; // one clean per idle period
            await RunSafeCleanAsync(settings, "Idle Cleanup", $"Idle {Math.Max(1, settings.IdleCleanMinutes)}+ min", settings.IdleCleanCategories, settings.IdleCleanNotify, token,
                settings.IdleCleanBrowsers, settings.IdleCleanApps);
        }
        catch { /* best-effort; never kill the agent loop */ }
    }

    /// <summary>Empty Recycle Bin items older than the configured age, at most once
    /// per hour.</summary>
    private static async Task RecycleBinTickAsync(AppSettings settings, CancellationToken token)
    {
        try
        {
            if (!settings.RecycleBinAutoEmptyEnabled) return;
            if (_recycleBinLastRun is { } last && DateTimeOffset.UtcNow - last < TimeSpan.FromHours(1)) return;
            _recycleBinLastRun = DateTimeOffset.UtcNow;
            using var cleaning = CleaningActivity.Begin();
            await CleanupCoordinator.Gate.WaitAsync(token);
            int removed;
            long bytes;
            try
            {
                (removed, bytes) = await CleanupJournal.RunAsync("Recycle Bin", () => Task.Run(
                    () => RecycleBinService.EmptyOlderThan(settings.RecycleBinAutoEmptyDays, token), token));
            }
            finally
            {
                CleanupCoordinator.Gate.Release();
            }
            if (removed > 0)
            {
                await new CleanupStatsStore().RecordAsync(removed, bytes, CancellationToken.None);
                if (settings.RecycleBinAutoEmptyNotify)
                    AppNotifications.ShowAutomaticCleanupComplete("Recycle Bin", removed, bytes);
                await new ActivityStore().AddAsync(new ActivityEntry(
                    DateTimeOffset.UtcNow,
                    "Recycle Bin",
                    $"Emptied {removed:N0} item(s) older than {settings.RecycleBinAutoEmptyDays} day(s), {AppNotifications.FormatBytes(bytes)} recovered"),
                    token);
            }
        }
        catch { /* best-effort */ }
    }

    // Idle time since the last keyboard/mouse input, used to gate automatic
    // cleanups until the user has been away long enough.
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct LastInputInfo { public uint Size; public uint Time; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    internal static TimeSpan IdleTime()
    {
        var info = new LastInputInfo { Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
        return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time));
    }

    /// <summary>System monitoring: when free space on the Windows drive is below
    /// the threshold, clean the enabled safe categories. Fires at most once per
    /// hour and re-arms only after free space recovers above the threshold.</summary>
    private static async Task SystemMonitorTickAsync(AppSettings settings, CancellationToken token)
    {
        try
        {
            // "Then: Do nothing" is a real choice on the Automatic Cleanup page; it
            // used to fall through to a silent clean.
            if (!settings.SystemMonitoringEnabled || settings.SystemMonitorAction == ExitAction.DoNothing)
            {
                _systemMonitorArmed = true;
                return;
            }

            var drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!);
            var freeGb = drive.AvailableFreeSpace / (1024.0 * 1024 * 1024);
            var thresholdGb = Math.Max(settings.SystemMonitorFreeSpaceGb, 0.01);

            if (freeGb >= thresholdGb)
            {
                _systemMonitorArmed = true; // recovered: allow the next dip to fire
                return;
            }
            if (!_systemMonitorArmed) return;
            if (_systemMonitorLastRun is { } last && DateTimeOffset.UtcNow - last < TimeSpan.FromHours(1))
                return;

            // Nothing selected means nothing to do, so leave the trigger armed: the
            // user may enable a category later while the drive is still full.
            if (SelectedSafeCategories(settings, settings.SystemMonitorCategories).Count == 0
                && settings.SystemMonitorBrowsers.Count == 0
                && settings.SystemMonitorApps.Count == 0) return;

            // Consume the trigger BEFORE the clean. Doing it afterwards meant a
            // failing clean (a locked-file storm, a vanished drive) left both flags
            // untouched, so the next 5-second tick started the whole pass again -
            // an unattended retry loop hammering the disk exactly when it was
            // already full.
            _systemMonitorLastRun = DateTimeOffset.UtcNow;
            _systemMonitorArmed = false; // wait for recovery before firing again

            var usingMb = string.Equals(settings.SystemMonitorFreeSpaceUnit, "MB", StringComparison.OrdinalIgnoreCase);
            var thresholdLabel = usingMb ? $"{thresholdGb * 1024.0:0.#} MB" : $"{thresholdGb:0.#} GB";
            await RunSafeCleanAsync(
                settings,
                "System Monitoring",
                $"Free space below {thresholdLabel}",
                settings.SystemMonitorCategories,
                settings.SystemMonitorAction == ExitAction.CleanAndNotify,
                token,
                settings.SystemMonitorBrowsers,
                settings.SystemMonitorApps);
        }
        catch { /* monitoring is best-effort; never let it kill the agent loop */ }
    }

    public void StopBackgroundAgent()
    {
        Task? task;
        lock (_agentLock)
        {
            ++_agentGeneration;
            task = StopBackgroundAgentCore();
        }
        // Observe (don't block on) the loop's completion: it swallows cancellation,
        // and this is called from the UI thread, which must not wait out an
        // in-flight background clean.
        _ = task?.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    private Task? StopBackgroundAgentCore()
    {
        _agentCts?.Cancel();
        // Retain the task until it completes so every replacement waits for the
        // same outgoing run, even when several settings changes arrive in a row.
        var task = _agentTask;
        _agent?.Dispose();
        _agent = null;
        _agentCts = null;
        return task;
    }
}
