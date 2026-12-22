namespace CleanMachine.Windows;

public sealed class AppCleanupService
{
    private static readonly string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string RoamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static readonly string ProgramFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static readonly string ProgramFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    private static readonly string UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string WindowsTemp = TrustedTemp.Root;
    private static readonly string LocalLowAppData = Path.Combine(UserProfile, "AppData", "LocalLow");

    /// <summary>Detects all catalog apps and scans their temp files.</summary>
    public Task<IReadOnlyList<AppScan>> ScanAllAsync(CancellationToken token = default)
        => Task.Run<IReadOnlyList<AppScan>>(() => AppCatalog.Definitions.Select(def => ScanApp(def, token)).ToArray(), token);

    /// <summary>Catalog apps detected on this PC, without sizing their files - cheap
    /// enough to fill a picker.</summary>
    internal static IReadOnlyList<AppDefinition> InstalledApps()
        => AppCatalog.Definitions.Where(IsInstalled).ToList();

    /// <summary>Scans a single app by its catalog id.</summary>
    public Task<AppScan?> ScanAsync(string appId, CancellationToken token = default)
        => Task.Run(() =>
        {
            var def = AppCatalog.Find(appId);
            return def is null ? null : ScanApp(def, token);
        }, token);

    /// <summary>Every item of every installed app in <paramref name="scans"/>, in the
    /// shape <see cref="CleanAsync"/> takes. Used by the unattended runs (Quick
    /// Clean, schedules) that clean everything an app currently has.</summary>
    internal static IReadOnlyList<(string AppId, string ItemPath)> AllItems(IEnumerable<AppScan> scans)
        => scans
            .Where(s => s.Installed)
            .SelectMany(s => s.Items.Select(i => (AppId: s.Id, ItemPath: i.FullPath)))
            .ToList();

    /// <summary>Cleans the selected app temp items. Returns files removed and bytes recovered.
    /// <para>Items are identified by their path, not by their position in a scan:
    /// a scan lists only the items that currently hold files, so positions shift
    /// whenever one empties or a new one appears, and a position taken from the
    /// scan the user looked at could name a different item in the fresh scan made
    /// here. A selected path that the fresh scan no longer offers is simply not
    /// cleaned. Anything under <paramref name="excludedPaths"/> is never deleted.</para></summary>
    public async Task<CleanupReport> CleanAsync(
        IEnumerable<(string AppId, string ItemPath)> selection,
        CancellationToken token = default,
        IProgress<CleanupProgress>? progress = null,
        IReadOnlySet<string>? excludedPaths = null)
    {
        using var cleaning = CleaningActivity.Begin();
        await CleanupCoordinator.Gate.WaitAsync(token);
        try
        {
        var removed = 0;
        long bytes = 0;
        var skipped = new List<CleanupIssue>();
        var cleanedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Group by app to avoid rescanning.
        var byApp = selection
            .GroupBy(s => s.AppId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(s => s.ItemPath).ToHashSet(StringComparer.OrdinalIgnoreCase));

        // Deleting every temp file is long-running disk work; keep it off the
        // caller's (UI) thread. The page awaits this directly, so the deletion
        // loop must not run synchronously.
        await CleanupJournal.RunAsync("Application Cleanup", async () =>
        {
        await Task.Run(() =>
        {
        foreach (var (appId, paths) in byApp)
        {
            token.ThrowIfCancellationRequested();
            var def = AppCatalog.Find(appId);
            if (def is null) continue;

            var scan = ScanApp(def, token);
            var items = scan.Items.Where(item => paths.Contains(item.FullPath)).ToList();
            var totalFiles = items.Sum(item => item.FileCount);
            var completedFiles = 0;
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                var isDirectory = Directory.Exists(item.FullPath);
                try
                {
                    if (NativeSafety.IsExcluded(item.FullPath, excludedPaths)) continue;
                    // Never delete through a junction/symlink. The recursive walker skips
                    // reparse points inside the tree, but the item's own root is not covered
                    // by that, so prove it is a real entry before removing anything under (or
                    // at) it. Fails closed: an uninspectable path counts as a link.
                    if ((isDirectory || File.Exists(item.FullPath)) && NativeSafety.IsReparsePoint(item.FullPath))
                    {
                        skipped.Add(new(item.FullPath, "Reparse point (junction/symlink) - skipped"));
                        continue;
                    }
                    if (isDirectory)
                    {
                        foreach (var file in FileEnumeration.Files(item.FullPath, token))
                        {
                            token.ThrowIfCancellationRequested();
                            try
                            {
                                if (NativeSafety.IsExcluded(file, excludedPaths)) continue;
                                // No per-file link check: the walker skips links and
                                // SafeDeletion refuses one by handle at delete time.
                                var info = new FileInfo(file);
                                if (info.IsReadOnly) { skipped.Add(new(file, "Read-only")); continue; }
                                var len = SafeDeletion.DeleteFile(file, item.FullPath);
                                CleanupJournal.Record(1, len);
                                removed++;
                                bytes += len;
                                cleanedPaths.Add(file);
                            }
                            catch (IOException ex) { skipped.Add(new(file, "Locked", SafeDeletion.IsInUse(ex))); }
                            catch (UnauthorizedAccessException) { skipped.Add(new(file, "Access denied")); }
                            finally
                            {
                                completedFiles++;
                                progress?.Report(new CleanupProgress($"{def.Name}: removing temporary files", completedFiles, totalFiles, bytes));
                            }
                        }
                        // Remove empty subdirectories bottom-up.
                        RemoveEmptyDirs(item.FullPath, excludedPaths, token);
                    }
                    else if (File.Exists(item.FullPath))
                    {
                        var info = new FileInfo(item.FullPath);
                        if (info.IsReadOnly) { skipped.Add(new(item.FullPath, "Read-only")); continue; }
                        var len = SafeDeletion.DeleteFile(item.FullPath, item.FullPath);
                        CleanupJournal.Record(1, len);
                        removed++;
                        bytes += len;
                        cleanedPaths.Add(item.FullPath);
                    }
                }
                // For a folder, a failure reaching here came from the walk itself
                // (its work limit, or the folder vanishing) - per-file failures are
                // caught inside - so say so instead of calling the folder "Locked".
                catch (IOException ex) { skipped.Add(new(item.FullPath, isDirectory ? $"Scan stopped early: {ex.Message}" : "Locked", !isDirectory && SafeDeletion.IsInUse(ex))); }
                catch (UnauthorizedAccessException) { skipped.Add(new(item.FullPath, "Access denied")); }
                finally
                {
                    if (!isDirectory)
                    {
                        completedFiles++;
                        progress?.Report(new CleanupProgress($"{def.Name}: removing temporary files", completedFiles, totalFiles, bytes));
                    }
                }
            }
        }
        }, token);
        return true;
        });

        return new CleanupReport(new CleanupResult(removed, bytes), skipped, CleanedPaths: cleanedPaths);
        }
        finally
        {
            CleanupCoordinator.Gate.Release();
        }
    }

    private static AppScan ScanApp(AppDefinition def, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var installed = IsInstalled(def);
        var items = new List<AppTempItem>();

        if (!installed) return new AppScan(def.Id, def.Name, def.Group, def.IsStoreApp, false, items);

        foreach (var (root, entries) in def.TempLocations)
        {
            var rootPath = ResolveRoot(root);
            if (string.IsNullOrEmpty(rootPath) || !Directory.Exists(rootPath)) continue;

            foreach (var entry in entries)
            {
                // A relative path may contain wildcard segments (e.g. a browser's random
                // per-profile directory, "Profiles\*\cache2"), so expand it to every
                // concrete file/directory that matches before sizing.
                foreach (var fullPath in ExpandPaths(rootPath, entry.RelativePath))
                {
                    try
                    {
                        if (NativeSafety.IsReparsePoint(fullPath) || !IsAllowedLocation(root, fullPath)) continue;
                        if (Directory.Exists(fullPath))
                        {
                            var item = SizeDirectory(fullPath, entry.Description, token);
                            if (item.FileCount > 0) items.Add(item);
                        }
                        else if (File.Exists(fullPath))
                        {
                            var info = new FileInfo(fullPath);
                            if (info.Length > 0)
                                items.Add(new AppTempItem(entry.Description, info.Length, 1, fullPath));
                        }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        return new AppScan(def.Id, def.Name, def.Group, def.IsStoreApp, true, items);
    }

    internal static IReadOnlyList<CleanupFileDetail> ListItemFiles(string path, int max = 200)
    {
        var details = new List<CleanupFileDetail>();
        foreach (var file in FileEnumeration.Files(path).Take(Math.Clamp(max, 0, 500)))
        {
            try { details.Add(new CleanupFileDetail(file, new FileInfo(file).Length)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return details.OrderBy(d => d.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Totals a folder's files. A folder past the walker's work limit (an
    /// npm cache can hold several hundred thousand files) keeps the count reached so
    /// far: dropping it left the largest caches off the page, with no way to clean
    /// them. The clean itself reports when it stops early.</summary>
    internal static AppTempItem SizeDirectory(string path, string description, CancellationToken token = default)
    {
        long totalBytes = 0;
        var fileCount = 0;
        try
        {
            foreach (var file in FileEnumeration.Files(path, token))
            {
                try { totalBytes += new FileInfo(file).Length; fileCount++; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return new AppTempItem(description, totalBytes, fileCount, path);
    }

    /// <summary>Expands a relative path that may contain wildcard segments into the set
    /// of existing files/directories under <paramref name="root"/>. Literal segments are
    /// matched exactly; a wildcard segment ("*"/"?") matches sub-directories for
    /// intermediate segments, and any file-or-directory entry for the final segment (so
    /// both "Profiles\*\cache2" and "logs\*.log" resolve). Returned paths are always
    /// concrete - never wildcards - so the cleaner's re-scan matches items by the same
    /// FullPaths it would delete.</summary>
    private static IEnumerable<string> ExpandPaths(string root, string relativePath)
    {
        var segments = relativePath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        IEnumerable<string> current = (string[])[root];

        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            var isLast = i == segments.Length - 1;
            var hasWildcard = segment.Contains('*') || segment.Contains('?');
            var next = new List<string>();

            foreach (var dir in current)
            {
                if (!Directory.Exists(dir) || NativeSafety.IsReparsePoint(dir)) continue;
                try
                {
                    if (hasWildcard)
                    {
                        next.AddRange(isLast
                            ? Directory.EnumerateFileSystemEntries(dir, segment)
                            : Directory.EnumerateDirectories(dir, segment));
                    }
                    else
                    {
                        var combined = Path.Combine(dir, segment);
                        if (isLast)
                        {
                            if (Directory.Exists(combined) || File.Exists(combined)) next.Add(combined);
                        }
                        else if (Directory.Exists(combined))
                        {
                            next.Add(combined);
                        }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            current = next.Where(p => !NativeSafety.IsReparsePoint(p)).ToArray();
            if (next.Count == 0) break;
        }

        return current;
    }

    /// <summary>Whether an app temp location may be offered (and therefore cleaned:
    /// CleanAsync only cleans what a fresh scan offers).
    /// <para>
    /// <see cref="NativeSafety.IsProtectedPath"/> covers Windows, Program Files and
    /// ProgramData. Catalog entries declared under a Program Files root are the one
    /// deliberate exception: some desktop apps (Steam) keep caches and logs inside
    /// their own install folder, which they make user-writable, and those are only
    /// reachable through that root. Everything else - including any catalog entry
    /// whose path resolves into Windows or ProgramData - stays refused. Before this
    /// check App Cleanup never consulted the protected-path rule at all, so the
    /// exception was an accident rather than a decision.
    /// </para></summary>
    internal static bool IsAllowedLocation(AppDataRoot root, string fullPath)
    {
        if (!NativeSafety.IsProtectedPath(fullPath)) return true;
        if (root is not (AppDataRoot.ProgramFiles or AppDataRoot.ProgramFilesX86)) return false;
        var rootPath = ResolveRoot(root);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        // Strictly inside the Program Files root (never the root itself), and not
        // somewhere a Program Files root could overlap the OS folders.
        return !string.IsNullOrEmpty(rootPath)
               && NativeSafety.IsWithin(fullPath, rootPath)
               && !Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath))
                   .Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath)), StringComparison.OrdinalIgnoreCase)
               && (string.IsNullOrEmpty(windows) || !NativeSafety.IsWithin(fullPath, windows));
    }

    internal static bool IsInstalled(AppDefinition def)
    {
        // For Store apps, check if the package folder exists.
        if (def.IsStoreApp)
        {
            foreach (var (root, entries) in def.TempLocations)
            {
                if (root != AppDataRoot.LocalAppData) continue;
                var rootPath = ResolveRoot(root);
                if (string.IsNullOrEmpty(rootPath)) continue;
                foreach (var entry in entries)
                {
                    var packageRoot = StorePackageRoot(rootPath, entry.RelativePath);
                    if (packageRoot is not null && Directory.Exists(packageRoot)) return true;
                }
            }
            return false;
        }

        // For desktop apps, check common install locations.
        return def.Id switch
        {
            "7zip" => DirExists(ProgramFiles, "7-Zip") || DirExists(ProgramFilesX86, "7-Zip"),
            "github-desktop" => DirExists(LocalAppData, "GitHub Desktop"),
            "notepadpp" => DirExists(ProgramFilesX86, "Notepad++") || DirExists(ProgramFiles, "Notepad++"),
            "nodejs" => DirExists(ProgramFiles, "nodejs") || DirExists(ProgramFilesX86, "nodejs"),
            "steam" => DirExists(ProgramFilesX86, "Steam"),
            "vlc" => DirExists(ProgramFiles, "VideoLAN") || DirExists(ProgramFilesX86, "VideoLAN"),
            "zoom" => DirExists(LocalAppData, "Zoom"),
            "microsoft-office" => DirExists(ProgramFiles, "Microsoft Office") || DirExists(ProgramFilesX86, "Microsoft Office"),
            "onedrive" => DirExists(LocalAppData, "OneDrive"),
            "discord" => DirExists(RoamingAppData, "discord") || DirExists(LocalAppData, "Discord"),
            "slack" => DirExists(RoamingAppData, "Slack"),
            "spotify" => DirExists(LocalAppData, "Spotify"),
            "teams-classic" => DirExists(RoamingAppData, "Microsoft\\Teams"),
            "vscode" => DirExists(RoamingAppData, "Code") || DirExists(LocalAppData, "Programs\\Microsoft VS Code"),
            "adobe-acrobat" => DirExists(LocalAppData, "Adobe\\Acrobat"),
            "adobe-media-cache" => DirExists(RoamingAppData, "Adobe\\Common"),
            "signal" => DirExists(RoamingAppData, "Signal") || DirExists(LocalAppData, "Programs\\signal-desktop"),
            "postman" => DirExists(RoamingAppData, "Postman") || DirExists(LocalAppData, "Postman"),
            "epic-games" => DirExists(ProgramFilesX86, "Epic Games") || DirExists(LocalAppData, "EpicGamesLauncher"),
            "thunderbird" => DirExists(RoamingAppData, "Thunderbird") || DirExists(LocalAppData, "Thunderbird"),
            "jetbrains" => DirExists(LocalAppData, "JetBrains") || DirExists(RoamingAppData, "JetBrains"),
            "activity-history" => DirExists(LocalAppData, "ConnectedDevicesPlatform"),
            // The catalog cleans Defender's logs from the per-user Temp root
            // (WindowsTemp resolves to TrustedTemp.Root). Detection used to probe
            // C:\Windows\Temp instead - a folder the unelevated app never cleans -
            // so Defender read as "not installed" unless an unrelated SYSTEM-owned
            // log happened to exist. Its own program folder is the install signal.
            "defender" => DirExists(ProgramFiles, "Windows Defender"),
            "mediaplayer" => DirExists(RoamingAppData, "Microsoft\\Media Player"),
            "autoplay" => DirExists(LocalAppData, "Microsoft\\Windows\\Autoplay"),
            "search" => DirExists(LocalAppData, "Microsoft\\Search"),
            "battlenet" => DirExists(LocalAppData, "Battle.net") || DirExists(ProgramFilesX86, "Battle.net"),
            "ea-app" => DirExists(LocalAppData, "Electronic Arts\\EA Desktop") || DirExists(ProgramFiles, "Electronic Arts\\EA Desktop"),
            "telegram" => DirExists(RoamingAppData, "Telegram Desktop"),
            "notion" => DirExists(RoamingAppData, "Notion") || DirExists(LocalAppData, "Programs\\Notion"),
            "figma" => DirExists(RoamingAppData, "Figma") || DirExists(LocalAppData, "Figma"),
            "obsidian" => DirExists(RoamingAppData, "obsidian"),
            "obs-studio" => DirExists(RoamingAppData, "obs-studio") || DirExists(ProgramFiles, "obs-studio"),
            "java" => DirExists(LocalLowAppData, "Sun\\Java"),
            "webview2" => DirExists(ProgramFilesX86, "Microsoft\\EdgeWebView") || DirExists(ProgramFiles, "Microsoft\\EdgeWebView"),
            "python-pip" => DirExists(LocalAppData, "pip"),
            "nuget" => DirExists(LocalAppData, "NuGet"),
            "go" => DirExists(LocalAppData, "go-build"),
            "rust-cargo" => DirExists(UserProfile, ".cargo"),
            "gradle" => DirExists(UserProfile, ".gradle"),
            "python-poetry" => DirExists(LocalAppData, "pypoetry"),
            "python-uv" => DirExists(LocalAppData, "uv"),
            "composer" => DirExists(LocalAppData, "Composer"),
            "bun" => DirExists(UserProfile, ".bun"),
            "visual-studio" => DirExists(LocalAppData, "Microsoft\\VisualStudio"),
            "canva" => DirExists(RoamingAppData, "Canva"),
            "element" => DirExists(RoamingAppData, "Element"),
            "mattermost" => DirExists(RoamingAppData, "Mattermost"),
            "insomnia" => DirExists(RoamingAppData, "Insomnia"),
            "docker-desktop" => DirExists(RoamingAppData, "Docker Desktop"),
            "unity-hub" => DirExists(RoamingAppData, "UnityHub"),
            "riot-client" => DirExists(LocalAppData, "Riot Games"),
            "google-drive" => DirExists(LocalAppData, "Google\\DriveFS"),
            "minecraft-launcher" => DirExists(RoamingAppData, ".minecraft"),
            _ => false
        };
    }

    /// <summary>The package folder a Store app's temp entry lives in: the entry's
    /// relative path up to (not including) its "AC" or "TempState" segment, under
    /// <paramref name="rootPath"/>. Null when the entry names no such segment.
    /// <para>Only the catalog's relative path is split, and segments are compared
    /// whole. Splitting the absolute path and matching substrings meant any profile
    /// folder containing "AC" (C:\Users\ISAAC) cut the path short at the profile,
    /// which exists on every machine - so every Store app in the catalog was
    /// reported as installed for that user.</para></summary>
    internal static string? StorePackageRoot(string rootPath, string relativePath)
    {
        var segments = relativePath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        var stop = Array.FindIndex(segments, s =>
            s.Equals("AC", StringComparison.OrdinalIgnoreCase)
            || s.Equals("TempState", StringComparison.OrdinalIgnoreCase));
        if (stop <= 0) return null;
        return Path.Combine(segments[..stop].Prepend(rootPath).ToArray());
    }

    private static string ResolveRoot(AppDataRoot root) => root switch
    {
        AppDataRoot.LocalAppData => LocalAppData,
        AppDataRoot.RoamingAppData => RoamingAppData,
        AppDataRoot.ProgramFiles => ProgramFiles,
        AppDataRoot.ProgramFilesX86 => ProgramFilesX86,
        AppDataRoot.UserProfile => UserProfile,
        AppDataRoot.WindowsTemp => WindowsTemp,
        AppDataRoot.LocalLowAppData => LocalLowAppData,
        _ => ""
    };

    private static bool DirExists(string root, string relative)
        => Directory.Exists(Path.Combine(root, relative));

    private static void RemoveEmptyDirs(string root, IReadOnlySet<string>? excludedPaths, CancellationToken token)
    {
        try
        {
            foreach (var dir in FileEnumeration.Directories(root, token).OrderByDescending(d => d.Length))
            {
                token.ThrowIfCancellationRequested();
                if (NativeSafety.IsExcluded(dir, excludedPaths) || NativeSafety.IsReparsePoint(dir)) continue;
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                        SafeDeletion.DeleteEmptyDirectory(dir, root);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
