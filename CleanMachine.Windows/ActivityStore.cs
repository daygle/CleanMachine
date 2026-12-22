using System.Text.Json;

namespace CleanMachine.Windows;

/// <summary>One activity log entry. <see cref="Details"/> is an optional per-category
/// breakdown (e.g. "Temporary Files - 812 files, 140.2 MB") shown when the card is
/// expanded on the Activity page; null/empty for events with no drill-down.</summary>
public sealed record ActivityEntry(DateTimeOffset Time, string Title, string Detail, IReadOnlyList<string>? Details = null);
public sealed class ActivityStore
{
    private const int MaxEntries = 100;
    private static string FilePath => Path.Combine(AppDataPaths.Root, "activity.json");

    // AddAsync is a read-modify-write and can be called concurrently (background
    // agent, scheduled runs, quick cleans); serialize it so entries are not lost.
    private static readonly ProcessGate AddGate = new("activity");

    public async Task<IReadOnlyList<ActivityEntry>> LoadAsync(CancellationToken token = default)
    {
        try
        {
            await AddGate.WaitAsync(token);
            try { return await LoadCoreAsync(token); }
            finally { AddGate.Release(); }
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private static async Task<IReadOnlyList<ActivityEntry>> LoadCoreAsync(CancellationToken token)
    {
        try
        {
            if (!File.Exists(FilePath)) return [];
            await using var stream = File.OpenRead(FilePath);
            if (stream.Length > 4L * 1024 * 1024) return [];
            var entries = await JsonSerializer.DeserializeAsync<List<ActivityEntry>>(stream, cancellationToken: token) ?? [];
            return entries.Where(e => e is not null).Take(MaxEntries).ToArray();
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
        catch (JsonException) { return []; }
    }
    public async Task AddAsync(ActivityEntry entry, CancellationToken token = default)
    {
        await AddGate.WaitAsync(token);
        try
        {
            var items = (await LoadCoreAsync(token)).Prepend(entry).Take(MaxEntries).ToList();
            await SaveCoreAsync(items, token);
        }
        finally { AddGate.Release(); }
    }

    /// <summary>Logs an entry without ever failing the caller. Activity history is
    /// diagnostic: an action that already happened must not be shown as failed
    /// because the history file could not be written.</summary>
    internal static async Task TryAddAsync(string title, string message, IReadOnlyList<string>? details = null)
    {
        try { await new ActivityStore().AddAsync(new ActivityEntry(DateTimeOffset.UtcNow, title, message, details)); }
        catch { /* best-effort by design */ }
    }

    public async Task ClearAsync(CancellationToken token = default)
    {
        await AddGate.WaitAsync(token);
        try { await SaveCoreAsync([], token); }
        finally { AddGate.Release(); }
    }

    /// <summary>Turns a clean's per-category breakdown into human-readable drill-down
    /// lines for an <see cref="ActivityEntry"/>, largest first. Returns null when there
    /// is nothing to show, so the Activity card stays un-expandable.</summary>
    public static IReadOnlyList<string>? BreakdownLines(IReadOnlyList<CleanupCategoryResult>? breakdown)
        => breakdown is { Count: > 0 }
            ? breakdown
                .OrderByDescending(b => b.Bytes).ThenByDescending(b => b.Removed)
                .Select(b => b.Bytes > 0
                    ? $"{b.Category} - {b.Removed:N0} item(s), {AppNotifications.FormatBytes(b.Bytes)}"
                    : $"{b.Category} - {b.Removed:N0} item(s)")
                .ToList()
            : null;
    private static async Task SaveCoreAsync(IReadOnlyList<ActivityEntry> items, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        // Unique per write: the gate above serializes cooperating processes, and a
        // headless scheduled run can log at the same moment as the open app.
        var temp = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = File.Create(temp))
                await JsonSerializer.SerializeAsync(stream, items, AppSettings.IndentedJson, token);
            File.Move(temp, FilePath, true);
        }
        finally
        {
            // A failed or interrupted write must not leave a stray .tmp to accumulate;
            // on the success path the Move above already consumed it.
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
