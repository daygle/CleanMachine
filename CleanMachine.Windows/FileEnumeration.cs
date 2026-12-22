using System.IO.Enumeration;

namespace CleanMachine.Windows;

/// <summary>Lazy, cancellation-aware bounded walkers. No reparse roots or nested
/// links are followed. Inaccessible and vanished folders are skipped; excessive
/// breadth, depth or elapsed work is an explicit failure rather than an
/// understated total. Only the walk's own time counts towards the limit, not what
/// the consumer does with each entry.</summary>
internal static class FileEnumeration
{
    private static readonly EnumerationOptions Options = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    public static IEnumerable<string> Files(string path, CancellationToken token = default)
        => Walk(path, directories: false, token);
    public static IEnumerable<string> Directories(string path, CancellationToken token = default)
        => Walk(path, directories: true, token);

    private static IEnumerable<string> Walk(string path, bool directories, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (NativeSafety.IsReparsePoint(path)) yield break;
        if (File.Exists(path)) { if (!directories) yield return path; yield break; }
        if (!Directory.Exists(path)) yield break;
        var budget = new WorkBudget(token);
        var pending = new Stack<(string Path, int Depth)>();
        pending.Push((path, 0));
        while (pending.TryPop(out var folder))
        {
            budget.Check(folder.Depth);
            if (NativeSafety.IsReparsePoint(folder.Path)) continue;
            using var entries = OpenFolder(folder.Path);
            while (entries is not null && entries.MoveNext())
            {
                budget.Check(folder.Depth);
                var (entry, isDirectory) = entries.Current;
                if (isDirectory) pending.Push((entry, folder.Depth + 1));
                if (isDirectory != directories) continue;
                // Deleting files can take far longer than finding them. With the
                // clock left running, a long clean hit the scan's time limit and
                // stopped partway.
                budget.Pause();
                yield return entry;
                budget.Resume();
            }
        }
    }

    /// <summary>Opens one folder's listing, or null when it disappeared after its
    /// parent was listed (caches are rewritten while they are being scanned). The
    /// folder flag comes from the listing itself, so no entry needs a second
    /// attribute query.</summary>
    private static IEnumerator<(string Path, bool IsDirectory)>? OpenFolder(string folder)
    {
        try
        {
            return new FileSystemEnumerable<(string, bool)>(folder,
                (ref FileSystemEntry entry) => (entry.ToSpecifiedFullPath(), entry.IsDirectory),
                Options).GetEnumerator();
        }
        catch (DirectoryNotFoundException) { return null; }
    }
}
