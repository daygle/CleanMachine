using System.Diagnostics;

namespace CleanMachine.Windows;

public sealed class BackgroundAgent : IDisposable
{
    // Canonical browser ids keyed by process name, for every browser Browser Cleaner
    // supports (Internet Explorer aside: it has no profile of its own to clean).
    // Derived from the catalog so a browser added there is monitored too - a
    // hand-kept list of three left Brave, Vivaldi and Opera without exit cleaning.
    // One process name can belong to several browsers (chrome.exe is Google Chrome
    // and Chromium; opera.exe is Opera and Opera GX). They cannot be told apart by
    // name, so when that process is gone every browser using it has exited and
    // each one's exit action runs.
    internal static readonly Dictionary<string, string[]> ProcessToBrowsers = BrowserCatalog.Browsers
        .Where(b => b.Family != BrowserFamily.InternetExplorer)
        .SelectMany(b => b.ProcessNames.Select(process => (Process: process, Browser: b.Id)))
        .GroupBy(p => p.Process, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.Select(p => p.Browser).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), StringComparer.OrdinalIgnoreCase);

    private static readonly string[] BrowserProcessNames = [.. ProcessToBrowsers.Keys];

    private readonly Func<string, CancellationToken, Task> _onBrowserExit;
    private readonly Func<CancellationToken, Task>? _onTick;
    private readonly PeriodicTimer _timer;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly HashSet<string> _runningProcesses = new(StringComparer.OrdinalIgnoreCase);

    public BackgroundAgent(
        TimeSpan? pollInterval = null,
        Func<string, CancellationToken, Task>? onBrowserExit = null,
        Func<CancellationToken, Task>? onTick = null)
    {
        // Real callers always pass a handler (see App.OnBrowserExitAsync); the default
        // is an explicit no-op so an agent constructed without one does nothing rather
        // than silently invoking a placeholder that never cleaned anything.
        _onBrowserExit = onBrowserExit ?? ((_, _) => Task.CompletedTask);
        _onTick = onTick;
        _timer = new PeriodicTimer(pollInterval ?? TimeSpan.FromSeconds(5));
    }

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        try
        {
            while (await _timer.WaitForNextTickAsync(linked.Token))
            {
                var exited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in BrowserProcessNames)
                {
                    linked.Token.ThrowIfCancellationRequested();
                    Process[] processes;
                    try { processes = Process.GetProcessesByName(name); }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                        // An unknown state must not be interpreted as an exit.
                        continue;
                    }

                    if (processes.Length > 0) _runningProcesses.Add(name);
                    else if (_runningProcesses.Remove(name)) exited.UnionWith(ProcessToBrowsers[name]);
                    foreach (var process in processes) process.Dispose();
                }

                foreach (var browser in exited)
                    await _onBrowserExit(browser, linked.Token);

                if (_onTick is not null)
                    await _onTick(linked.Token);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        catch (ObjectDisposedException)
        {
            // Benign shutdown race: StopBackgroundAgent disposes the timer/CTS while
            // WaitForNextTickAsync may still be pending on them.
        }
        finally
        {
            // Owned by the loop, not by Dispose: the thread that awaited the timer is
            // the only one guaranteed not to race a concurrent Dispose call.
            _timer.Dispose();
        }
    }

    /// <summary>Stops the loop. Cancellation only - deliberately no Dispose of the
    /// timer or the CTS. Dispose is called from the UI thread while RunAsync may not
    /// have started yet (the loop is started via Task.Run), and disposing either one
    /// out from under it throws ObjectDisposedException at
    /// <c>CreateLinkedTokenSource</c>/<c>WaitForNextTickAsync</c>, before the loop's
    /// own try/catch can absorb it. The timer is disposed by RunAsync's finally on
    /// the loop's own thread instead.</summary>
    public void Dispose() => _shutdown.Cancel();
}
