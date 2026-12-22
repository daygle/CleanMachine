using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace CleanMachine.Windows;

public enum CleanupRisk { Safe, Review, Advanced }
public enum CleanupKind { Files, RegistryValues, RecycleBin, DnsCache, ClipboardHistory, BrokenShortcuts }

public static class CleanupKindExtensions
{
    /// <summary>True for a category that performs an action (flush the DNS cache,
    /// clear clipboard history) rather than removing a measurable set of files or
    /// values. Its scan size is always zero, so the UI keeps it visible and
    /// selectable regardless.</summary>
    public static bool IsAction(this CleanupKind kind)
        => kind is CleanupKind.DnsCache or CleanupKind.ClipboardHistory;
}

public sealed record CleanupCategory(
    string Id,
    string Group,
    string Name,
    string Description,
    CleanupRisk Risk,
    bool EnabledByDefault,
    CleanupKind Kind,
    string? Path = null,
    string? Pattern = null,
    string[]? Extensions = null);

public sealed record CleanupItem(CleanupCategory Category, long Bytes);
public sealed record CleanupFileDetail(string Path, long Bytes);
public sealed record CleanupPreviewItem(string Category, string Description, long Bytes);
public sealed record CleanupPreview(IReadOnlyList<CleanupPreviewItem> Items, int TotalItems);

public sealed record WindowsCleanupOptions(bool ConfirmReviewCategories = false, IReadOnlySet<string>? ExcludedPaths = null);

public sealed class WindowsCleanupService
{
    private const int MaxFiles = 10_000;
    private static readonly string UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    // Known-folder resolution does not trust TEMP/TMP environment overrides.
    private static readonly string Temp = TrustedTemp.Root;
    private static readonly string Downloads = Path.Combine(UserProfile, "Downloads");

    /// <summary>Well-known, recreatable locations the app is allowed to clean.</summary>
    private static readonly string[] TrustedCleanupRoots =
    [
        // Per-user locations only. Anything under the Windows folder needs
        // administrator rights, which the Store build can never have.
        LocalAppData, AppData, Temp, Downloads
    ];

    public static IReadOnlyList<CleanupCategory> Catalog { get; } =
    (CleanupCategory[])[
        // ---- Windows Explorer ----
        new("explorer-recent", "Windows Explorer", "Recent Items", "Recently opened documents and files", CleanupRisk.Safe, true, CleanupKind.Files, Path: Path.Combine(AppData, "Microsoft", "Windows", "Recent"), Pattern: "*.lnk"),
        new("explorer-run-history", "Windows Explorer", "Start Menu Run History", "Commands typed into the Run dialog", CleanupRisk.Safe, true, CleanupKind.RegistryValues, Path: @"Software\Microsoft\Windows\CurrentVersion\Explorer\RunMRU"),
        new("explorer-search-history", "Windows Explorer", "Windows Search History", "Searches typed into the Start menu / search box", CleanupRisk.Safe, true, CleanupKind.RegistryValues, Path: @"Software\Microsoft\Windows\CurrentVersion\Explorer\WordWheelQuery"),
        new("explorer-open-save-history", "Windows Explorer", "Open & Save Dialog History", "Recent locations in open/save dialogs", CleanupRisk.Safe, true, CleanupKind.RegistryValues, Path: @"Software\Microsoft\Windows\CurrentVersion\Explorer\ComDlg32"),
        new("explorer-jump-lists", "Windows Explorer", "Taskbar Jump Lists", "Recent-file jump lists for taskbar apps (Quick Access pins are preserved)", CleanupRisk.Safe, true, CleanupKind.Files, Path: Path.Combine(AppData, "Microsoft", "Windows", "Recent", "AutomaticDestinations"), Pattern: "*"),
        new("explorer-thumbnails", "Windows Explorer", "Thumbnail Cache", "Cached image previews Windows can recreate", CleanupRisk.Safe, true, CleanupKind.Files, Path: Path.Combine(LocalAppData, "Microsoft", "Windows", "Explorer"), Pattern: "thumbcache*.db"),
        new("explorer-typed-paths", "Windows Explorer", "Other Explorer MRUs", "Typed paths and other Explorer history", CleanupRisk.Safe, true, CleanupKind.RegistryValues, Path: @"Software\Microsoft\Windows\CurrentVersion\Explorer\TypedPaths"),
        new("explorer-recent-docs", "Windows Explorer", "Recent Documents History", "The recent-documents list (per file type)", CleanupRisk.Safe, true, CleanupKind.RegistryValues, Path: @"Software\Microsoft\Windows\CurrentVersion\Explorer\RecentDocs"),
        new("explorer-map-drive-mru", "Windows Explorer", "Mapped Drive History", "Remembered 'Map network drive' paths", CleanupRisk.Safe, true, CleanupKind.RegistryValues, Path: @"Software\Microsoft\Windows\CurrentVersion\Explorer\Map Network Drive MRU"),
        new("explorer-icon-cache", "Windows Explorer", "Icon Cache", "Cached icons Windows can recreate", CleanupRisk.Safe, true, CleanupKind.Files, Path: Path.Combine(LocalAppData, "Microsoft", "Windows", "Explorer"), Pattern: "iconcache*.db"),
        new("explorer-broken-shortcuts", "Windows Explorer", "Broken Shortcuts", "Desktop and Start menu shortcuts whose target no longer exists on this PC (network and removable drives are never judged)", CleanupRisk.Review, false, CleanupKind.BrokenShortcuts),
        new("explorer-jump-lists-custom", "Windows Explorer", "Custom Jump Lists", "App-defined recent-item jump lists", CleanupRisk.Safe, true, CleanupKind.Files, Path: Path.Combine(AppData, "Microsoft", "Windows", "Recent", "CustomDestinations"), Pattern: "*"),

        // ---- Windows System ----
        new("system-temp", "Windows System", "Temporary Files", "Old temporary files no longer in use", CleanupRisk.Safe, true, CleanupKind.Files, Path: Temp, Pattern: "*"),
        new("system-crash-dumps", "Windows System", "Memory Dumps", "Crash dump files from failed processes", CleanupRisk.Safe, true, CleanupKind.Files, Path: Path.Combine(LocalAppData, "CrashDumps"), Pattern: "*.dmp"),
        new("system-error-reports", "Windows System", "Windows Error Reporting", "Old application crash reports and diagnostics", CleanupRisk.Safe, true, CleanupKind.Files, Path: Path.Combine(LocalAppData, "Microsoft", "Windows", "WER"), Pattern: "*"),
        new("system-web-cache", "Windows System", "Windows Web Cache", "Cached web content used by Windows apps", CleanupRisk.Safe, true, CleanupKind.Files, Path: Path.Combine(LocalAppData, "Microsoft", "Windows", "WebCache"), Pattern: "*"),
        new("system-inet-cache", "Windows System", "Internet Cache", "Temporary internet files cached by Windows (WinINet)", CleanupRisk.Safe, true, CleanupKind.Files, Path: Path.Combine(LocalAppData, "Microsoft", "Windows", "INetCache"), Pattern: "*"),
        new("system-rdp-cache", "Windows System", "Remote Desktop Cache", "Cached bitmaps from Remote Desktop sessions", CleanupRisk.Safe, true, CleanupKind.Files, Path: Path.Combine(LocalAppData, "Microsoft", "Terminal Server Client", "Cache"), Pattern: "*"),
        new("system-store-cache", "Windows System", "Microsoft Store Cache", "Store download/image cache (what WSReset clears)", CleanupRisk.Safe, true, CleanupKind.Files, Path: Path.Combine(LocalAppData, "Packages", "Microsoft.WindowsStore_8wekyb3d8bbwe", "LocalCache"), Pattern: "*"),
        new("system-cryptnet-cache", "Windows System", "Certificate Revocation Cache", "Cached certificate revocation lists (CryptnetUrlCache), rebuilt on demand", CleanupRisk.Safe, true, CleanupKind.Files, Path: Path.Combine(LocalAppData, "Microsoft", "CryptnetUrlCache"), Pattern: "*"),
        new("system-spotlight-cache", "Windows System", "Windows Spotlight Cache", "Cached lock-screen/Spotlight images Windows re-downloads", CleanupRisk.Safe, true, CleanupKind.Files, Path: Path.Combine(LocalAppData, "Packages", "Microsoft.Windows.ContentDeliveryManager_cw5n1h2txyewy", "LocalState", "Assets"), Pattern: "*"),
        new("system-powershell-history", "Windows System", "PowerShell Command History", "Saved history of commands typed in PowerShell", CleanupRisk.Safe, true, CleanupKind.Files, Path: Path.Combine(AppData, "Microsoft", "Windows", "PowerShell", "PSReadLine"), Pattern: "ConsoleHost_history.txt"),
        new("system-gpu-nvidia-dx", "Windows System", "NVIDIA DirectX Shader Cache", "Compiled DirectX shaders NVIDIA drivers recreate", CleanupRisk.Safe, true, CleanupKind.Files, Path: Path.Combine(LocalAppData, "NVIDIA", "DXCache"), Pattern: "*"),
        new("system-gpu-nvidia-gl", "Windows System", "NVIDIA OpenGL Shader Cache", "Compiled OpenGL shaders NVIDIA drivers recreate", CleanupRisk.Safe, true, CleanupKind.Files, Path: Path.Combine(LocalAppData, "NVIDIA", "GLCache"), Pattern: "*"),
        new("system-gpu-amd", "Windows System", "AMD Shader Cache", "Compiled shaders AMD drivers recreate", CleanupRisk.Safe, true, CleanupKind.Files, Path: Path.Combine(LocalAppData, "AMD", "DxCache"), Pattern: "*"),
        new("system-gpu-intel", "Windows System", "Intel Shader Cache", "Compiled shaders Intel drivers recreate", CleanupRisk.Safe, true, CleanupKind.Files, Path: Path.Combine(LocalAppData, "Intel", "ShaderCache"), Pattern: "*"),
        new("system-shell-caches", "Windows System", "Windows Shell Caches", "Explorer and Start menu lookup caches Windows rebuilds on demand (files in use are skipped)", CleanupRisk.Safe, false, CleanupKind.Files, Path: Path.Combine(LocalAppData, "Microsoft", "Windows", "Caches"), Pattern: "*.db"),
        new("system-legacy-history", "Windows System", "Legacy Internet History", "Old Internet Explorer / WinINet browsing history kept by Windows", CleanupRisk.Safe, false, CleanupKind.Files, Path: Path.Combine(LocalAppData, "Microsoft", "Windows", "History"), Pattern: "*"),
        new("system-dns-cache", "Windows System", "DNS Cache", "Cached DNS resolver entries", CleanupRisk.Safe, true, CleanupKind.DnsCache),
        // Review, not Safe: clipboard history is something the user may still want
        // (copied text they have not pasted yet), so it is never cleared unattended.
        new("system-clipboard-history", "Windows System", "Clipboard History", "Past items in the Win+V clipboard history", CleanupRisk.Review, false, CleanupKind.ClipboardHistory),
        // Review: these cookies keep some Windows components and older apps signed
        // in, so clearing them can sign the user out.
        new("system-inet-cookies", "Windows System", "Internet Cookies", "Cookies stored by Windows components and older apps (may sign some apps out)", CleanupRisk.Review, false, CleanupKind.Files, Path: Path.Combine(LocalAppData, "Microsoft", "Windows", "INetCookies"), Pattern: "*"),
        new("system-notification-cache", "Windows System", "Notification History", "Action Center notification database (clears past notifications)", CleanupRisk.Review, false, CleanupKind.Files, Path: Path.Combine(LocalAppData, "Microsoft", "Windows", "Notifications"), Pattern: "wpndatabase*"),
        new("system-burn-staging", "Windows System", "Files Waiting to Be Burned", "Files copied to a CD/DVD drive but never written to a disc - these may be the only copy, so review first", CleanupRisk.Review, false, CleanupKind.Files, Path: Path.Combine(LocalAppData, "Microsoft", "Windows", "Burn", "Burn"), Pattern: "*"),
        new("system-recycle-bin", "Windows System", "Recycle Bin", "Deleted items awaiting permanent removal", CleanupRisk.Review, false, CleanupKind.RecycleBin),

        // ---- Windows Advanced Options ----
        new("advanced-shader-cache", "Windows Advanced Options", "DirectX Shader Cache", "Compiled shaders for games and apps", CleanupRisk.Safe, true, CleanupKind.Files, Path: Path.Combine(LocalAppData, "D3DSCache"), Pattern: "*"),
        new("advanced-user-assist", "Windows Advanced Options", "User Assist History", "Tracked program-launch history", CleanupRisk.Advanced, false, CleanupKind.RegistryValues, Path: @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist"),

        // ---- Windows Downloads (user files: disabled by default, require confirmation) ----
        new("downloads-apps", "Windows Downloads", "Apps/Programs", "Downloaded installers (exe/msi) - user data, confirm before cleaning", CleanupRisk.Review, false, CleanupKind.Files, Path: Downloads, Extensions: [".exe", ".msi", ".msix", ".appx"]),
        new("downloads-archives", "Windows Downloads", "Compressed Files", "Downloaded archives (zip/rar/7z) - user data, confirm before cleaning", CleanupRisk.Review, false, CleanupKind.Files, Path: Downloads, Extensions: [".zip", ".rar", ".7z", ".tar", ".gz", ".iso"]),
        new("downloads-images", "Windows Downloads", "Pictures/Images", "Downloaded images - user data, confirm before cleaning", CleanupRisk.Review, false, CleanupKind.Files, Path: Downloads, Extensions: [".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".svg"]),
        new("downloads-media", "Windows Downloads", "Audio/Video", "Downloaded media - user data, confirm before cleaning", CleanupRisk.Review, false, CleanupKind.Files, Path: Downloads, Extensions: [".mp3", ".mp4", ".wav", ".flac", ".mov", ".mkv", ".avi"]),
        new("downloads-docs", "Windows Downloads", "Documents", "Downloaded documents - user data, confirm before cleaning", CleanupRisk.Review, false, CleanupKind.Files, Path: Downloads, Extensions: [".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt"]),
        new("downloads-other", "Windows Downloads", "Others", "Other downloaded files - user data, confirm before cleaning", CleanupRisk.Review, false, CleanupKind.Files, Path: Downloads, Extensions: [".dll", ".bin", ".dat", ".tmp"])
    ];

    /// <summary>Whether a category is included in cleaning. An explicit tick or
    /// untick always wins; otherwise the category's own default applies, widened to
    /// "everything" when <see cref="AppSettings.AutoSelectAllCategories"/> is on -
    /// the Windows Cleanup area's own switch, so it is independent of the Browser
    /// and Registry areas. That is what lets a category stay selected while it is
    /// still empty, and lets a category added by a future version be picked up
    /// without the user revisiting the page.</summary>
    public static bool IsEnabled(CleanupCategory category, AppSettings settings)
        // Matched case-insensitively so an id that was hand-edited (or written by an
        // older build) with different casing still counts. The sets are rebuilt with
        // OrdinalIgnoreCase by Sanitize(), but a set can reach here before that, or
        // with the default ordinal comparer, and an ordinal lookup would silently
        // ignore the user's explicit tick or untick.
        => settings.EnabledCleanupCategories.Contains(category.Id, StringComparer.OrdinalIgnoreCase)
           || (!settings.DisabledCleanupCategories.Contains(category.Id, StringComparer.OrdinalIgnoreCase)
               && (category.EnabledByDefault || settings.AutoSelectAllCategories));

    public IReadOnlyList<CleanupItem> Scan(IReadOnlySet<string>? excludedPaths = null, CancellationToken token = default)
    {
        var items = new List<CleanupItem>(Catalog.Count);
        foreach (var category in Catalog)
            items.Add(new CleanupItem(category, MeasureCategory(category, excludedPaths, preview: null, measureBytes: true, token)));
        return items;
    }

    /// <summary>Scans every catalog category and, in the same walk, builds the
    /// preview for <paramref name="previewCategories"/>. The Windows Cleanup page
    /// used to call <see cref="Scan"/> and then <see cref="BuildPreview"/>, walking
    /// every enabled file category's tree twice; this folds the two passes into one.
    /// Item sizes and preview rows are identical to those two calls.</summary>
    public (IReadOnlyList<CleanupItem> Items, CleanupPreview Preview) ScanAndPreview(
        IEnumerable<CleanupCategory> previewCategories,
        IReadOnlySet<string>? excludedPaths = null,
        int maxFileItems = 100,
        CancellationToken token = default)
    {
        var previewed = previewCategories.Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var preview = new PreviewCollector(maxFileItems);
        var items = new List<CleanupItem>(Catalog.Count);
        foreach (var category in Catalog)
        {
            var collector = previewed.Contains(category.Id) ? preview : null;
            items.Add(new CleanupItem(category, MeasureCategory(category, excludedPaths, collector, measureBytes: true, token)));
        }
        return (items, preview.Build());
    }

    /// <summary>Splits scan results into file bytes and history entries: a registry
    /// category carries its entry count in <see cref="CleanupItem.Bytes"/>, which
    /// must never be added to a size.</summary>
    internal static (long Bytes, long RegistryEntries) Totals(IEnumerable<CleanupItem> items)
    {
        long bytes = 0, entries = 0;
        foreach (var item in items)
        {
            if (item.Category.Kind == CleanupKind.RegistryValues) entries += item.Bytes;
            else bytes += item.Bytes;
        }
        return (bytes, entries);
    }

    /// <summary>Returns the individual cleanable files for a file-based category,
    /// with their sizes. Used by the UI to show a detailed file list when a
    /// category is clicked after analysis.</summary>
    public IReadOnlyList<CleanupFileDetail> ScanFiles(CleanupCategory category, IReadOnlySet<string>? excludedPaths = null)
    {
        if (category.Kind == CleanupKind.BrokenShortcuts)
            return BrokenShortcuts.Find(excludedPaths).Select(f => new CleanupFileDetail(f, GetLength(f))).ToList();
        if (category.Kind != CleanupKind.Files) return [];
        return CollectCleanableFiles(category, excludedPaths).Files
            .Select(f => new CleanupFileDetail(f, GetLength(f)))
            .ToList();
    }

    public async Task<CleanupReport> CleanSelectedAsync(IEnumerable<CleanupCategory> categories, WindowsCleanupOptions options, IProgress<CleanupProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        using var cleaning = CleaningActivity.Begin();
        await CleanupCoordinator.Gate.WaitAsync(cancellationToken);
        try
        {
            // Deleting thousands of files (and registry values) is long-running disk
            // work; the UI pages await this directly, so run the whole pass on a
            // worker thread and only the progress callbacks hop back to the UI.
            return await CleanupJournal.RunAsync("Windows Cleanup", () =>
                Task.Run(() => CleanSelectedCore(categories, options, progress, cancellationToken), cancellationToken));
        }
        finally
        {
            CleanupCoordinator.Gate.Release();
        }
    }

    private CleanupReport CleanSelectedCore(IEnumerable<CleanupCategory> categories, WindowsCleanupOptions options, IProgress<CleanupProgress>? progress, CancellationToken cancellationToken)
    {
        var requested = categories.ToArray();
        var catalogById = Catalog.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var selected = requested
            .Where(category => catalogById.ContainsKey(category.Id))
            .Select(category => catalogById[category.Id])
            .DistinctBy(category => category.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var issues = requested
            .Where(category => !catalogById.ContainsKey(category.Id))
            .Select(category => new CleanupIssue(category.Id, "Unknown cleanup category was rejected by the safety catalog."))
            .ToList();
        var breakdown = new List<CleanupCategoryResult>();
        var removed = 0;
        long recovered = 0;
        var requiresConfirmation = selected.Any(c => c.Risk != CleanupRisk.Safe);
        if (requiresConfirmation && !options.ConfirmReviewCategories)
        {
            var names = string.Join(", ", selected.Where(c => c.Risk != CleanupRisk.Safe).Select(c => c.Name));
            issues.Add(new CleanupIssue("review-confirmation", $"Explicit review confirmation required for: {names}"));
            return new CleanupReport(new CleanupResult(0, 0), issues);
        }

        foreach (var category in selected.Where(c => c.Kind is CleanupKind.Files or CleanupKind.BrokenShortcuts))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // File discovery can itself take noticeable time in large temp/cache
            // trees. Report the phase before materializing the list so the UI does
            // not appear frozen at the generic "Cleaning..." message.
            progress?.Report(new CleanupProgress($"Preparing {category.Name}", 0, 0, recovered));
            IReadOnlyList<string> files;
            if (category.Kind == CleanupKind.BrokenShortcuts)
            {
                // Re-checked at clean time (a target may have come back since the
                // scan) and confined to the shortcut folders.
                files = BrokenShortcuts.Find(options.ExcludedPaths).Where(BrokenShortcuts.IsInLocations).ToArray();
            }
            else
            {
                (files, var incomplete) = CollectCleanableFiles(category, options.ExcludedPaths, cancellationToken);
                // The files found before the walk stopped are still cleaned below;
                // the rest must be reported, not passed off as a complete clean.
                if (incomplete is not null) issues.Add(new(category.Path!, incomplete));
            }
            var categoryRemoved = 0;
            var categorySkipped = 0;
            long categoryBytes = 0;
            for (var index = 0; index < files.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = files[index];
                try
                {
                    // Discovery is not authorization: inspect again immediately
                    // before deleting, including every ancestor and exclusions.
                    // Links are not re-checked here by path: SafeDeletion refuses a
                    // reparse point in any component atomically, by handle, which a
                    // path check made a moment earlier cannot do.
                    if (NativeSafety.IsProtectedPath(file) || NativeSafety.IsExcluded(file, options.ExcludedPaths)
                        || IsProtectedFile(file) || IsRecentlyModified(file))
                    {
                        issues.Add(new(file, "Safety check changed since discovery"));
                        categorySkipped++;
                        continue;
                    }
                    var allowed = category.Kind == CleanupKind.BrokenShortcuts
                        ? BrokenShortcuts.Locations().First(l => NativeSafety.IsWithin(file, l.Root)).Root
                        : category.Path!;
                    var length = SafeDeletion.DeleteFile(file, allowed, DateTime.UtcNow.AddHours(-2));
                    CleanupJournal.Record(1, length);
                    removed++;
                    recovered += length;
                    categoryRemoved++;
                    categoryBytes += length;
                }
                catch (IOException) { issues.Add(new(file, "Locked or unavailable")); categorySkipped++; }
                catch (UnauthorizedAccessException) { issues.Add(new(file, "Access denied (administrator may be required)")); categorySkipped++; }
                progress?.Report(new CleanupProgress(category.Name, index + 1, files.Count, recovered));
            }
            if (categoryRemoved > 0) breakdown.Add(new CleanupCategoryResult(category.Name, categoryRemoved, categoryBytes, categorySkipped));
        }

        foreach (var category in selected.Where(c => c.Kind == CleanupKind.RegistryValues))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(category.Path!, writable: true);
                // A history list that is empty (or was never created) is already
                // clean. Reporting it as an issue counted it as skipped, and any
                // issue stops a schedule's shutdown/sleep action.
                if (key is null) continue;
                // Recurse sub-keys: many history MRUs (ComDlg32, RecentDocs) store
                // their entries as values inside sub-keys, so clearing only the top
                // level would leave the actual history behind. Sub-keys are kept;
                // only their values are removed.
                var cleared = 0;
                try { DeleteValuesRecursive(key, new WorkBudget(cancellationToken), 0, ref cleared); }
                finally
                {
                    // Also when it stops partway: values already removed are gone,
                    // so the report has to include them next to the failure.
                    removed += cleared;
                    if (cleared > 0) breakdown.Add(new CleanupCategoryResult(category.Name, cleared, 0));
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                issues.Add(new(category.Path!, $"Registry cleanup failed: {ex.Message}"));
            }
        }

        foreach (var category in selected.Where(c => c.Kind is CleanupKind.RecycleBin || c.Kind.IsAction()))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (category.Kind == CleanupKind.RecycleBin)
                {
                    // Measure before emptying: the report, Overview stats, and
                    // activity entry should credit the bytes actually freed
                    // instead of always showing 0 B recovered.
                    var bin = QueryRecycleBin();
                    // The shell reports emptying an empty bin as an error, so an
                    // already-empty bin is recognized here instead.
                    if (bin is { ItemCount: 0 }) continue;
                    var binBytes = bin?.TotalSize ?? 0;
                    EmptyRecycleBin();
                    CleanupJournal.Record(1, binBytes);
                    removed++;
                    recovered += binBytes;
                    breakdown.Add(new CleanupCategoryResult(category.Name, 1, binBytes));
                }
                else if (category.Kind == CleanupKind.ClipboardHistory)
                {
                    ClearClipboardHistory();
                    CleanupJournal.Record(1, 0);
                    removed++;
                    breakdown.Add(new CleanupCategoryResult(category.Name, 1, 0));
                }
                else
                {
                    FlushDnsCache();
                    CleanupJournal.Record(1, 0);
                    removed++;
                    breakdown.Add(new CleanupCategoryResult(category.Name, 1, 0));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or InvalidOperationException)
            {
                issues.Add(new(category.Name, $"Cleanup failed: {ex.Message}"));
            }
        }

        return new CleanupReport(new CleanupResult(removed, recovered), issues, breakdown);
    }

    public CleanupPreview BuildPreview(IEnumerable<CleanupCategory> categories, IReadOnlySet<string>? excludedPaths = null, int maxFileItems = 100)
    {
        var preview = new PreviewCollector(maxFileItems);
        foreach (var category in categories)
            MeasureCategory(category, excludedPaths, preview, measureBytes: false, CancellationToken.None);
        return preview.Build();
    }

    /// <summary>Measures one category in a single walk, optionally collecting its
    /// preview rows as it goes. <paramref name="measureBytes"/> separates the two
    /// callers: a scan needs every file's length for its size total, while a preview
    /// on its own only stats the few rows it will show.</summary>
    private static long MeasureCategory(CleanupCategory category, IReadOnlySet<string>? excludedPaths,
        PreviewCollector? preview, bool measureBytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        switch (category.Kind)
        {
            case CleanupKind.Files:
            {
                long bytes = 0;
                foreach (var file in CollectCleanableFiles(category, excludedPaths, token).Files)
                {
                    var length = measureBytes || preview is { WantsRow: true } ? GetLength(file) : 0;
                    bytes += length;
                    preview?.AddFile(category.Name, file, length);
                }
                return bytes;
            }
            case CleanupKind.RegistryValues:
            {
                var count = CountRegistryValues(category.Path!);
                preview?.AddCount(category.Name, count);
                return count;
            }
            case CleanupKind.BrokenShortcuts:
            {
                long bytes = 0;
                foreach (var shortcut in BrokenShortcuts.Find(excludedPaths))
                {
                    var length = measureBytes || preview is { WantsRow: true } ? GetLength(shortcut) : 0;
                    bytes += length;
                    preview?.AddFile(category.Name, shortcut, length);
                }
                return bytes;
            }
            case CleanupKind.RecycleBin:
                preview?.AddItem(category.Name, "Empty the Recycle Bin", 0);
                // The shell query is only needed for a size total, not for a row.
                return measureBytes ? GetRecycleBinSize() : 0;
            case CleanupKind.DnsCache:
                preview?.AddItem(category.Name, "Flush the DNS cache", 0);
                return 0;
            case CleanupKind.ClipboardHistory:
                preview?.AddItem(category.Name, "Clear the clipboard history", 0);
                return 0;
            default:
                return 0;
        }
    }

    /// <summary>Collects preview rows while a category is measured, so building a
    /// preview does not require a second walk of files that were already counted.</summary>
    private sealed class PreviewCollector(int maxFileItems)
    {
        private readonly List<CleanupPreviewItem> _shown = [];
        private int _total;
        private int _fileShown;

        public bool WantsRow => _fileShown < maxFileItems;

        public void AddFile(string categoryName, string path, long bytes)
        {
            _total++;
            if (!WantsRow) return;
            _shown.Add(new CleanupPreviewItem(categoryName, path, bytes));
            _fileShown++;
        }

        public void AddCount(string categoryName, long count)
        {
            _total += (int)count;
            if (count > 0) _shown.Add(new CleanupPreviewItem(categoryName, $"{count:N0} registry value(s) to clear", 0));
        }

        public void AddItem(string categoryName, string description, long bytes)
        {
            _total++;
            _shown.Add(new CleanupPreviewItem(categoryName, description, bytes));
        }

        public CleanupPreview Build() => new(_shown, _total);
    }

    /// <summary>The category's cleanable files, plus why the list is incomplete
    /// (null when it is not). The walk is fail-closed on its work budget and on
    /// I/O errors; both used to be swallowed into an empty list, so a large Temp
    /// folder read as "0 B, nothing to clean" and its clean silently did nothing.
    /// Files found before the walk stopped are kept, so a clean still makes
    /// progress, and the reason is surfaced to the caller. A walk that reaches
    /// <see cref="MaxFiles"/> is reported the same way.</summary>
    internal static (IReadOnlyList<string> Files, string? Incomplete) CollectCleanableFiles(
        CleanupCategory category, IReadOnlySet<string>? excludedPaths, CancellationToken token = default)
    {
        var files = new List<string>();
        string? incomplete = null;
        try
        {
            foreach (var file in EnumerateCleanableFiles(category.Path!, category.Pattern, category.Extensions, excludedPaths, token))
            {
                if (files.Count == MaxFiles)
                {
                    incomplete = $"Only the first {MaxFiles:N0} files were handled; run the clean again for the rest.";
                    break;
                }
                files.Add(file);
            }
        }
        catch (IOException ex) { incomplete = $"Scan stopped early: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { incomplete = $"Scan stopped early: {ex.Message}"; }
        return (files, incomplete);
    }

    /// <summary>True when the file was written in the last two hours, i.e. something
    /// is probably still using it. FAILS CLOSED: an unreadable timestamp counts as
    /// recently modified and the file is skipped. Returning false on error would
    /// make a file we cannot even stat a deletion candidate. Internal (not private)
    /// so the fail-closed contract is directly testable.</summary>
    internal static bool IsRecentlyModified(string path)
    {
        try { return File.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddHours(-2); }
        catch { return true; }
    }

    private static IEnumerable<string> EnumerateCleanableFiles(string directory, string? pattern, string[]? extensions, IReadOnlySet<string>? exclusions, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory) || !IsTrustedRoot(directory) || NativeSafety.IsProtectedPath(directory) || NativeSafety.IsReparsePoint(directory) || NativeSafety.IsExcluded(directory, exclusions)) return [];
        // Lazy: callers decide how many they need and how to treat a walk that
        // stops early (see CollectCleanableFiles). No per-file link check:
        // FileEnumeration already skips links and checks every folder it enters,
        // and the delete itself refuses links by handle - re-walking each file's
        // ancestors here cost a syscall per path component for every file.
        return FileEnumeration.Files(directory, token)
            .Where(f => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern ?? "*", Path.GetFileName(f), ignoreCase: true))
            .Where(f => !NativeSafety.IsExcluded(f, exclusions) && MatchesExtensions(f, extensions) && !IsProtectedFile(f) && !IsRecentlyModified(f));
    }

    // The Quick Access pinned-links list is stored as one of the AutomaticDestinations
    // jump-list files. Deleting it wipes the user's pinned Quick Access folders, so it is
    // never cleaned or counted; per-app/taskbar jump lists in the same folder still are.
    // desktop.ini holds a folder's own display settings (special folders such as
    // History use one); it is never junk, so it is never cleaned either.
    private static readonly string[] ProtectedFileNames =
    [
        "f01b4d95cf55d32a.automaticDestinations-ms", // Windows Explorer / Quick Access
        "desktop.ini"
    ];

    // Registry Care falls back to a folder under Temp when it cannot write a restore
    // point anywhere better (see RegistryCareService.BackupDirectories). The Temp
    // category covers that folder, so without this the default clean deleted the
    // user's only undo for a registry clean two hours after it was made.
    private static readonly string TempAppFolder = Path.Combine(TrustedTemp.Root, AppDataPaths.FolderName);

    internal static bool IsProtectedFile(string path)
        => ProtectedFileNames.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
           || NativeSafety.IsWithin(path, TempAppFolder);

    private static bool MatchesExtensions(string path, string[]? extensions)
        => extensions is null || extensions.Length == 0
           || extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private static bool IsTrustedRoot(string directory)
    {
        try { return TrustedCleanupRoots.Any(root => NativeSafety.IsWithin(directory, root)); }
        catch { return false; }
    }

    private static long CountRegistryValues(string keyPath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(keyPath);
            return key is null ? 0 : CountValuesRecursive(key);
        }
        catch { return 0; }
    }

    /// <summary>Counts values in a key and all of its sub-keys, matching what the
    /// recursive cleaner will remove.</summary>
    private static long CountValuesRecursive(RegistryKey key, WorkBudget? budget = null, int depth = 0)
    {
        budget ??= new WorkBudget();
        budget.Check(depth);
        if (key.ValueCount > 100000 || key.SubKeyCount > 10000) throw new IOException("Registry key exceeds work limits.");
        long count = key.ValueCount;
        foreach (var subName in key.GetSubKeyNames())
        {
            try { using var child = key.OpenSubKey(subName); if (child is not null) count += CountValuesRecursive(child, budget, depth + 1); }
            catch (UnauthorizedAccessException) { /* skip inaccessible sub-keys */ }
            catch (System.Security.SecurityException) { /* skip inaccessible sub-keys */ }
        }
        return count;
    }

    /// <summary>Deletes every value in a key and, recursively, in its sub-keys,
    /// leaving the key structure intact. <paramref name="removed"/> is counted up as
    /// it goes, so it is right even when the pass throws partway.</summary>
    private static void DeleteValuesRecursive(RegistryKey key, WorkBudget budget, int depth, ref int removed)
    {
        budget.Check(depth);
        if (key.ValueCount > 100000 || key.SubKeyCount > 10000) throw new IOException("Registry key exceeds work limits.");
        foreach (var name in key.GetValueNames())
        {
            budget.Check(depth);
            key.DeleteValue(name, throwOnMissingValue: false);
            CleanupJournal.Record(1, 0);
            removed++;
        }
        foreach (var subName in key.GetSubKeyNames())
        {
            try
            {
                using var child = key.OpenSubKey(subName, writable: true);
                if (child is not null) DeleteValuesRecursive(child, budget, depth + 1, ref removed);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
            {
                /* skip sub-keys we cannot open for writing */
            }
        }
    }

    private static long GetLength(string path) { try { return new FileInfo(path).Length; } catch { return 0; } }

    internal static long GetRecycleBinSize()
        => QueryRecycleBin() is { ItemCount: > 0 } bin ? Math.Max(0, bin.TotalSize) : 0;

    /// <summary>The total size and item count of all Recycle Bins, or null when
    /// Windows cannot say. The shell API understands the per-drive $Recycle.Bin
    /// layout and avoids treating the hidden metadata files as ordinary cleanup
    /// files.</summary>
    private static (long TotalSize, long ItemCount)? QueryRecycleBin()
    {
        if (!OperatingSystem.IsWindows()) return null;
        long totalSize, itemCount;
        int result;
        // shellapi.h packs its structs to 1 byte on 32-bit Windows, so SHQUERYRBINFO
        // is 20 bytes there and 24 on 64-bit. Passing the 64-bit layout on x86 made
        // the call fail with E_INVALIDARG and the bin always read as empty.
        if (IntPtr.Size == 4)
        {
            var info = new SHQueryRecycleBinInfo32 { Size = (uint)Marshal.SizeOf<SHQueryRecycleBinInfo32>() };
            result = SHQueryRecycleBin32(null, ref info);
            (totalSize, itemCount) = (info.TotalSize, info.ItemCount);
        }
        else
        {
            var info = new SHQueryRecycleBinInfo { Size = (uint)Marshal.SizeOf<SHQueryRecycleBinInfo>() };
            result = SHQueryRecycleBin(null, ref info);
            (totalSize, itemCount) = (info.TotalSize, info.ItemCount);
        }
        return result == 0 ? (totalSize, itemCount) : null;
    }

    private static void EmptyRecycleBin()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Recycle Bin cleanup is supported on Windows only.");
        var result = SHEmptyRecycleBin(IntPtr.Zero, null, 0x00000001 | 0x00000002 | 0x00000004);
        if (result != 0) throw new IOException($"Windows returned error code {result}.");
    }

    private static void FlushDnsCache()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("DNS cache flush is supported on Windows only.");
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ipconfig.exe"), "/flushdns")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        process.Start();
        // Drain the redirected streams: an undrained pipe fills after ~64 KB and the
        // child would then block forever, hanging WaitForExit with it.
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        // Bounded: this runs while the cross-process cleanup gate is held, so an
        // ipconfig that never returns would block every other clean - manual,
        // scheduled and background - until the app was killed.
        if (!process.WaitForExit(TimeSpan.FromSeconds(30)))
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* exited in the meantime */ }
            catch (System.ComponentModel.Win32Exception) { /* not killable */ }
            throw new IOException("ipconfig /flushdns did not finish within 30 seconds.");
        }
        if (process.ExitCode != 0) throw new IOException($"ipconfig /flushdns returned exit code {process.ExitCode}.");
    }

    /// <summary>Clears the Win+V clipboard history through the WinRT clipboard API,
    /// the same call Settings' "Clear clipboard data" uses. The clipboard is an
    /// STA-bound OLE resource and cleaning runs on a thread-pool (MTA) thread, so
    /// the call is made on a short-lived STA thread of its own.</summary>
    private static void ClearClipboardHistory()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Clipboard history is supported on Windows only.");
        Exception? failure = null;
        var cleared = false;
        var thread = new Thread(() =>
        {
            try
            {
                if (!global::Windows.ApplicationModel.DataTransfer.Clipboard.IsHistoryEnabled())
                    throw new InvalidOperationException("Clipboard history is turned off in Windows Settings, so there is nothing to clear.");
                cleared = global::Windows.ApplicationModel.DataTransfer.Clipboard.ClearHistory();
            }
            catch (Exception ex) { failure = ex; }
        })
        {
            IsBackground = true,
            Name = "CleanMachine.ClipboardHistory"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(10)))
            throw new InvalidOperationException("Windows did not respond to the clipboard history request.");
        if (failure is InvalidOperationException) throw failure;
        if (failure is not null) throw new InvalidOperationException(failure.Message, failure);
        if (!cleared) throw new InvalidOperationException("Windows declined to clear the clipboard history.");
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SHQueryRecycleBinInfo
    {
        public uint Size;
        public long TotalSize;
        public long ItemCount;
    }

    [DllImport("Shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? rootPath, ref SHQueryRecycleBinInfo info);

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct SHQueryRecycleBinInfo32
    {
        public uint Size;
        public long TotalSize;
        public long ItemCount;
    }

    [DllImport("Shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHQueryRecycleBinW")]
    private static extern int SHQueryRecycleBin32(string? rootPath, ref SHQueryRecycleBinInfo32 info);

    [DllImport("Shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? rootPath, uint flags);
}
