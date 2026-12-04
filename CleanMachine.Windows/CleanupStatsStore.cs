using System.Text.Json;

namespace CleanMachine.Windows;

/// <summary>One recorded cleanup run.</summary>
public sealed record CleanupRun(DateTimeOffset Time, long ItemsRemoved, long BytesRecovered);

public sealed record CleanupStatsFile(long ItemsRemoved, long BytesRecovered, DateTimeOffset LastCleanup, List<CleanupRun> Runs);

/// <summary>Persistent cleanup totals, shown on the Overview page. Holds lifetime
/// totals plus a capped list of individual runs so "recent" (30-day) totals can be
/// computed without parsing activity text. Every cleanup path (manual pages,
/// background agent, scheduled runs) records into this store; stats survive restarts.</summary>
public sealed class CleanupStatsStore
{
    private const int RecentWindowDays = 30;
    private const int MaxRuns = 200;
    private static string FilePath => Path.Combine(
        AppDataPaths.Root, "stats.json");

    private static readonly CleanupStatsFile Empty = new(0, 0, DateTimeOffset.MinValue, []);

    // RecordAsync is a read-modify-write of stats.json and can be called
    // concurrently (background agent + UI runs); without this gate two overlapping
    // records would load the same baseline and one run's totals would be lost.
    private static readonly ProcessGate RecordGate = new("stats");

    public async Task<CleanupStatsFile> LoadAsync(CancellationToken token = default)
    {
        try
        {
            await RecordGate.WaitAsync(token);
            try { return await LoadCoreAsync(token); }
            finally { RecordGate.Release(); }
        }
        catch (IOException) { return Empty; }
        catch (UnauthorizedAccessException) { return Empty; }
    }

    private static async Task<CleanupStatsFile> LoadCoreAsync(CancellationToken token)
    {
        try
        {
            if (!File.Exists(FilePath)) return Empty;
            await using var stream = File.OpenRead(FilePath);
            if (stream.Length > 4L * 1024 * 1024) return Empty;
            var stats = await JsonSerializer.DeserializeAsync<CleanupStatsFile>(stream, cancellationToken: token);
            if (stats is null) return Empty;
            // A file with "Runs": null (hand-edited or truncated) must not break every
            // later RecordAsync, which appends to this list.
            return stats with
            {
                ItemsRemoved = Math.Max(0, stats.ItemsRemoved),
                BytesRecovered = Math.Max(0, stats.BytesRecovered),
                Runs = (stats.Runs ?? []).Where(r => r is not null)
                    .OrderByDescending(r => r.Time).Take(MaxRuns)
                    .Select(r => r with { ItemsRemoved = Math.Max(0, r.ItemsRemoved), BytesRecovered = Math.Max(0, r.BytesRecovered) })
                    .ToList()
            };
        }
        catch (IOException) { return Empty; }
        catch (UnauthorizedAccessException) { return Empty; }
        catch (JsonException) { return Empty; }
    }

    /// <summary>Adds one cleanup run to the totals. Failures are swallowed:
    /// stats are best-effort and must never break a cleanup.</summary>
    public async Task RecordAsync(long itemsRemoved, long bytesRecovered, CancellationToken token = default)
    {
        if (itemsRemoved <= 0 && bytesRecovered <= 0) return;
        try
        {
            await RecordGate.WaitAsync(token);
            try
            {
                // Cleanup changed what could be cleaned: drop the Overview availability
                // cache so its cards never show pre-clean numbers. Best-effort, cheap.
                OverviewScanService.InvalidateCache();

                var current = await LoadCoreAsync(token);
                var runs = current.Runs.Append(new CleanupRun(DateTimeOffset.UtcNow, Math.Max(itemsRemoved, 0), Math.Max(bytesRecovered, 0)))
                    .OrderByDescending(r => r.Time)
                    .Take(MaxRuns)
                    .ToList();
                var updated = new CleanupStatsFile(
                    AddNonNegative(current.ItemsRemoved, itemsRemoved),
                    AddNonNegative(current.BytesRecovered, bytesRecovered),
                    DateTimeOffset.UtcNow,
                    runs);
                await SaveAsync(updated, token);
            }
            finally { RecordGate.Release(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { /* stats are best-effort; cancellation still propagates */ }
    }

    /// <summary>Items and bytes cleaned within the recent window of an already-loaded
    /// stats file, so callers that just loaded stats do not read the file twice.</summary>
    public static (long Items, long Bytes) RecentTotals(CleanupStatsFile stats)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-RecentWindowDays);
        long items = 0, bytes = 0;
        foreach (var run in stats.Runs)
        {
            if (run.Time < cutoff) continue;
            items = AddNonNegative(items, run.ItemsRemoved);
            bytes = AddNonNegative(bytes, run.BytesRecovered);
        }
        return (items, bytes);
    }

    internal static long AddNonNegative(long current, long addition)
    {
        current = Math.Max(0, current);
        addition = Math.Max(0, addition);
        return addition > long.MaxValue - current ? long.MaxValue : current + addition;
    }

    private static async Task SaveAsync(CleanupStatsFile stats, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(directory);
        // Unique per write: the gate serializes cooperating processes, and a headless
        // scheduled run can record at the same moment as the open app.
        var temp = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = File.Create(temp))
                await JsonSerializer.SerializeAsync(stream, stats, AppSettings.IndentedJson, token);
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
