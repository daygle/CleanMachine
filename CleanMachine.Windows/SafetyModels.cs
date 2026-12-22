namespace CleanMachine.Windows;

public sealed record CleanupProgress(string Phase, int Completed, int Total, long BytesProcessed);
/// <summary>Something a clean left behind. <paramref name="InUse"/> marks an entry
/// that was only busy (open in a program, just modified, or already gone) rather
/// than one that failed; a schedule's shutdown/sleep action ignores those.</summary>
public sealed record CleanupIssue(string Path, string Reason, bool InUse = false);

/// <summary>Serializes destructive operations across manual, scheduled, and
/// background cleanup paths. Scanning may remain concurrent, but only one operation
/// may mutate files, registry state, recycle-bin contents, or free space at a time.</summary>
internal static class CleanupCoordinator
{
    internal static readonly ProcessGate Gate = new("cleanup");
}
/// <summary>Per-category (or per-item) contribution to a clean, used to build the
/// Activity page's drill-down breakdown. <see cref="Skipped"/> counts the files in
/// the category that could not be removed (locked, access denied).</summary>
public sealed record CleanupCategoryResult(string Category, int Removed, long Bytes, int Skipped = 0);
public sealed record CleanupReport(
    CleanupResult Result,
    IReadOnlyList<CleanupIssue> Skipped,
    IReadOnlyList<CleanupCategoryResult>? Breakdown = null,
    IReadOnlySet<string>? CleanedPaths = null);
