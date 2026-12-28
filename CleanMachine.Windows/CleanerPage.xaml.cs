using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace CleanMachine.Windows;

public sealed partial class CleanerPage : Page
{
    private readonly BrowserCleanupService _service = new();
    private readonly List<(string BrowserId, string ItemId, bool Destructive, CheckBox Box)> _itemBoxes = [];
    private AppSettings _settings = new();
    // Guards the change handlers while the page loads settings into the controls.
    private bool _ready;
    // Detected browsers and the one whose detail is currently shown on the right.
    private IReadOnlyList<BrowserScan> _scans = [];
    private BrowserScan? _detailScan;
    // Set while the sticky mode is being applied to the boxes, so the ticks it
    // produces are treated as derived state rather than as the user having
    // chosen them - otherwise switching Auto-Select All off would not take
    // effect until each item was unticked by hand.
    private bool _applyingDefaults;
    // Suppresses the per-box save while Select All applies one change to many boxes;
    // the handler then saves once.
    private bool _bulkSelectionChange;

    public CleanerPage()
    {
        InitializeComponent();
        // Load monitoring settings, then scan browsers automatically when opened.
        Loaded += async (_, _) =>
        {
            _settings = await AppSettings.LoadAsync();
            CloseBrowsersCheck.IsChecked = _settings.CloseOpenBrowsersAutomatically;
            // Restore the sticky mode before _ready so the assignment does not
            // write the file straight back.
            AutoSelectAllCheck.IsChecked = _settings.AutoSelectAllBrowsers;
            _ready = true;
            await ScanAsync();
        };
    }


    private async void CloseBrowsers_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _settings.CloseOpenBrowsersAutomatically = CloseBrowsersCheck.IsChecked == true;
        try { await _settings.SaveAsync(); }
        catch { /* the switch still applies for this session; saving is best-effort */ }
    }

    /// <summary>Ticks or clears every item box currently shown (all browsers, all
    /// items), then saves the resulting selection once.</summary>
    private async void SelectAll_Changed(object sender, RoutedEventArgs e)
    {
        var value = SelectAllCheck.IsChecked == true;
        _bulkSelectionChange = true;
        try
        {
            foreach (var entry in _itemBoxes)
                entry.Box.IsChecked = value;
        }
        finally { _bulkSelectionChange = false; }
        try { await _settings.SaveAsync(); }
        catch { /* remembering the selection is best-effort */ }
    }

    /// <summary>Sticky "select everything" mode. Items the user has never touched
    /// follow the flag - so an item a future version adds, or one that was
    /// destructive and therefore unticked by default, is included without coming
    /// back here. An explicit past choice still wins. Cleaning a destructive item
    /// is still confirmed by the "Delete user data?" prompt, and the browser-exit
    /// automatic clean uses its own item list, so this cannot quietly delete
    /// personal data in the background.</summary>
    private async void AutoSelectAll_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _settings.AutoSelectAllBrowsers = AutoSelectAllCheck.IsChecked == true;
        ApplyStickyDefaults();
        try { await _settings.SaveAsync(); }
        catch { /* remembering the mode is best-effort */ }
    }

    /// <summary>Re-applies the remembered-or-default tick to every shown box, used
    /// when the sticky mode is switched on or off.</summary>
    private void ApplyStickyDefaults()
    {
        _applyingDefaults = true;
        try
        {
            foreach (var entry in _itemBoxes)
                entry.Box.IsChecked = DefaultIsChecked(entry.BrowserId, entry.ItemId, entry.Destructive);
        }
        finally { _applyingDefaults = false; }
    }

    /// <summary>The remembered choice if there is one, otherwise the default: safe
    /// items are ticked, destructive ones are not - unless Auto-Select All is on,
    /// which opts them in as well.</summary>
    private bool DefaultIsChecked(string browserId, string itemId, bool destructive)
        => _settings.BrowserCleanupSelection.TryGetValue($"{browserId}:{itemId}", out var saved)
            ? saved
            : (!destructive || _settings.AutoSelectAllBrowsers);


    /// <summary>Persists one item's tick state so the Browser Cleaner page restores
    /// the user's selection next time. Best-effort - a failed save just means the
    /// default is used next time.</summary>
    private async void RememberSelection(string key, bool value)
    {
        if (_applyingDefaults) return;
        try
        {
            _settings.BrowserCleanupSelection[key] = value;
            if (_bulkSelectionChange) return;
            await _settings.SaveAsync();
        }
        catch { /* remembering the selection is best-effort */ }
    }

    private async void Scan_Click(object sender, RoutedEventArgs e) => await ScanAsync();

    /// <summary>Detects browsers, builds the left list, and shows the first browser's
    /// detail. <paramref name="statusOverride"/> preserves a caller's message (e.g. a
    /// post-clean summary) instead of the detection summary.</summary>
    private async Task ScanAsync(string? statusOverride = null)
    {
        ScanButton.IsEnabled = false;
        CleanButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        StatusText.Text = "Detecting browsers and measuring items...";
        BrowserPanel.Children.Clear();
        _itemBoxes.Clear();
        _detailScan = null;
        DetailBackButton.Visibility = Visibility.Collapsed;
        try
        {
            _scans = await _service.DetectAndScanAsync();
            var installed = _scans.Where(s => s.Installed).ToList();
            foreach (var scan in installed)
                BrowserPanel.Children.Add(BuildCard(scan));

            StatusText.Text = statusOverride ?? (installed.Count == 0
                ? "No supported browsers were detected on this PC."
                : $"{installed.Count} browser(s) detected. Tick items to clean, then choose Clean Selected.");
            CleanButton.IsEnabled = installed.Count > 0;

            var first = installed.FirstOrDefault();
            if (first is not null) ShowBrowserDetail(first);
            else ShowDetailPlaceholder();
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
        finally
        {
            ScanButton.IsEnabled = true;
            Progress.Visibility = Visibility.Collapsed;
        }
    }

    private Expander BuildCard(BrowserScan scan)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        header.Children.Add(new FontIcon
        {
            Glyph = "",
            FontSize = 16,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0x28, 0x6E, 0x58))
        });
        header.Children.Add(new TextBlock
        {
            Text = scan.Name,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0x27, 0x36, 0x30))
        });
        var totalBytes = scan.Items.Sum(i => i.Bytes);
        header.Children.Add(new TextBlock
        {
            Text = scan.Items.Count > 0 ? AppNotifications.FormatBytes(totalBytes) : "Clean",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0x4B, 0x77, 0x69))
        });

        var expander = new Expander
        {
            Header = header,
            IsExpanded = scan.Items.Count > 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };

        var content = new StackPanel { Spacing = 2 };
        foreach (var item in scan.Items)
        {
            var current = item;
            // Remember the user's tick choice across navigation/restarts; fall back
            // to the safe default (destructive items start unticked). Set IsChecked
            // before wiring the handlers so restoring state does not itself save.
            var key = $"{scan.Id}:{item.Id}";
            var box = new CheckBox
            {
                IsChecked = DefaultIsChecked(scan.Id, item.Id, item.Destructive),
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center
            };
            box.Checked += (_, _) => RememberSelection(key, true);
            box.Unchecked += (_, _) => RememberSelection(key, false);
            _itemBoxes.Add((scan.Id, item.Id, item.Destructive, box));

            var text = new StackPanel { Spacing = 0 };
            text.Children.Add(new TextBlock
            {
                Text = item.Name,
                FontSize = 12,
                Foreground = new SolidColorBrush(item.Destructive
                    ? global::Windows.UI.Color.FromArgb(255, 0xC7, 0x77, 0x5D)
                    : global::Windows.UI.Color.FromArgb(255, 0x27, 0x36, 0x30))
            });
            var detail = item.Bytes > 0
                ? $"{AppNotifications.FormatBytes(item.Bytes)} - {item.FileCount:N0} files"
                : "nothing to clean";
            text.Children.Add(new TextBlock
            {
                Text = detail,
                FontSize = 10,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0x89, 0x95, 0x8F))
            });

            var detailsButton = new Button
            {
                Content = text,
                Background = new SolidColorBrush(global::Windows.UI.Color.FromArgb(0, 0, 0, 0)),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(6, 2, 6, 2),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            detailsButton.Click += async (_, _) => await ShowItemDetailAsync(scan, current);
            ToolTipService.SetToolTip(detailsButton, item.Description);

            var row = new Grid { MinHeight = 30 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(box, 0);
            Grid.SetColumn(detailsButton, 1);
            row.Children.Add(box);
            row.Children.Add(detailsButton);
            content.Children.Add(row);
        }

        expander.Content = content;
        expander.Expanding += (_, _) => ShowBrowserDetail(scan);
        return expander;
    }

    /// <summary>Browser-level detail: summary chips plus one read-only framed row per
    /// item (size and file count), each drilling into that item's files on click.
    /// Selection lives only in the left list, so the right card never duplicates the
    /// checkboxes.</summary>
    private void ShowBrowserDetail(BrowserScan scan)
    {
        _detailScan = scan;
        DetailBackButton.Visibility = Visibility.Collapsed;
        DetailGroupBadge.Visibility = Visibility.Visible;
        DetailGroupBadgeText.Text = "BROWSER";
        DetailHeadline.Text = scan.Name;
        DetailSubHeadline.Text = "Click an item to see the files it will clean. Tick items in the list on the left.";
        DetailPanel.Children.Clear();

        // Only surface items that actually have something to clean; items with no
        // files/bytes are noise on the right card (the left list still shows them).
        var cleanable = scan.Items.Where(i => i.Bytes > 0 || i.FileCount > 0).ToList();
        if (cleanable.Count == 0)
        {
            SetChips(null, null, null);
            DetailPanel.Children.Add(BuildDetailPlaceholder("Nothing to clean for this browser."));
            return;
        }

        SetChips(AppNotifications.FormatBytes(cleanable.Sum(i => i.Bytes)),
            cleanable.Sum(i => i.FileCount).ToString("N0"),
            cleanable.Count.ToString());

        foreach (var item in cleanable)
        {
            var current = item;

            // The right card is a read-only breakdown: it shows each item and drills
            // into its files. Selection lives only in the left list, so there is no
            // duplicate checkbox here.
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var body = new Button
            {
                Background = new SolidColorBrush(global::Windows.UI.Color.FromArgb(0, 0, 0, 0)),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(10, 8, 10, 8),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                CornerRadius = new CornerRadius(8)
            };
            var label = new StackPanel { Spacing = 1 };
            label.Children.Add(new TextBlock
            {
                Text = item.Name,
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(item.Destructive
                    ? global::Windows.UI.Color.FromArgb(255, 0xC7, 0x77, 0x5D)
                    : global::Windows.UI.Color.FromArgb(255, 0x27, 0x36, 0x30))
            });
            label.Children.Add(new TextBlock
            {
                Text = item.Description,
                FontSize = 10,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0x89, 0x95, 0x8F))
            });
            body.Content = label;
            body.Click += async (_, _) => await ShowItemDetailAsync(scan, current);
            ToolTipService.SetToolTip(body, item.Description);
            Grid.SetColumn(body, 0);
            row.Children.Add(body);

            var side = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            side.Children.Add(new TextBlock
            {
                Text = item.Bytes > 0 ? AppNotifications.FormatBytes(item.Bytes) : "-",
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextAlignment = TextAlignment.Right,
                Foreground = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0x28, 0x6E, 0x58))
            });
            side.Children.Add(new TextBlock
            {
                Text = $"{item.FileCount:N0} file(s)",
                FontSize = 10,
                TextAlignment = TextAlignment.Right,
                Foreground = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0x89, 0x95, 0x8F))
            });
            Grid.SetColumn(side, 1);
            row.Children.Add(side);

            DetailPanel.Children.Add(new Border
            {
                Background = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0xFB, 0xFD, 0xFC)),
                BorderBrush = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0xE5, 0xEB, 0xE7)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 10, 6),
                Child = row
            });
        }
    }

    /// <summary>Item-level detail: the actual files the item would clean (with sizes),
    /// plus a caution for destructive items. The Back button returns to the browser's
    /// item list.</summary>
    private async Task ShowItemDetailAsync(BrowserScan scan, BrowserItemInfo item)
    {
        _detailScan = scan;
        DetailBackButton.Visibility = Visibility.Visible;
        DetailGroupBadge.Visibility = Visibility.Visible;
        DetailGroupBadgeText.Text = "BROWSER";
        DetailHeadline.Text = $"{scan.Name} - {item.Name}";
        DetailSubHeadline.Text = item.Description;
        SetChips(item.Bytes > 0 ? AppNotifications.FormatBytes(item.Bytes) : "-", item.FileCount.ToString("N0"), "1");
        DetailPanel.Children.Clear();

        if (item.Destructive)
            DetailPanel.Children.Add(DetailRow("Caution",
                "Deletes personal data such as cookies, history or saved passwords. Cleaned automatically only if you opt this item in on the close-monitor; ticking it here removes it permanently."));

        const int shown = 200;
        var loading = BuildDetailPlaceholder("Reading files…");
        DetailPanel.Children.Add(loading);
        List<CleanupFileDetail> files;
        try
        {
            files = await Task.Run(() => _service.ListItemFiles(scan.Id, item.Id, shown)
                .OrderByDescending(f => f.Bytes).ToList());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (DetailPanel.Children.Contains(loading))
            {
                DetailPanel.Children.Remove(loading);
                DetailPanel.Children.Add(BuildDetailPlaceholder($"Could not read the files: {ex.Message}"));
            }
            return;
        }

        if (!DetailPanel.Children.Contains(loading)) return;
        DetailPanel.Children.Remove(loading);
        if (files.Count == 0)
        {
            DetailPanel.Children.Add(BuildDetailPlaceholder("No files in this location right now."));
            return;
        }

        foreach (var file in files)
            DetailPanel.Children.Add(FileRow(file.Path, file.Bytes));

        if (item.FileCount > shown)
            DetailPanel.Children.Add(new TextBlock
            {
                Text = $"+ {item.FileCount - shown:N0} more file(s)",
                FontSize = 10,
                Margin = new Thickness(4, 4, 0, 0),
                Foreground = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0x89, 0x95, 0x8F))
            });
    }

    private static Border FileRow(string path, long bytes)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var name = new TextBlock
        {
            Text = path,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0x27, 0x36, 0x30)),
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(name, path);
        Grid.SetColumn(name, 0);
        grid.Children.Add(name);
        var size = new TextBlock
        {
            Text = AppNotifications.FormatBytes(bytes),
            FontSize = 10,
            Foreground = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0x89, 0x95, 0x8F)),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(size, 1);
        grid.Children.Add(size);
        return new Border
        {
            Background = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0xFB, 0xFD, 0xFC)),
            BorderBrush = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0xE5, 0xEB, 0xE7)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 5, 10, 5),
            Child = grid
        };
    }

    private static Border DetailRow(string label, string value) => new()
    {
        Background = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0xFB, 0xFD, 0xFC)),
        BorderBrush = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0xE5, 0xEB, 0xE7)),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(10, 6, 10, 6),
        Child = new StackPanel
        {
            Spacing = 1,
            Children =
            {
                new TextBlock { Text = label.ToUpperInvariant(), FontSize = 9, CharacterSpacing = 40,
                    Foreground = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0x7F, 0x91, 0x89)) },
                new TextBlock { Text = value, FontSize = 12, TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0x27, 0x36, 0x30)) }
            }
        }
    };

    private static Border BuildDetailPlaceholder(string message) => new()
    {
        BorderBrush = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0xE5, 0xEB, 0xE7)),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(16),
        Child = new TextBlock
        {
            Text = message,
            FontSize = 11,
            Foreground = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0x89, 0x95, 0x8F)),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        }
    };

    private void ShowDetailPlaceholder()
    {
        DetailHeadline.Text = "Browser details";
        DetailSubHeadline.Text = "No supported browsers were detected.";
        DetailGroupBadge.Visibility = Visibility.Collapsed;
        DetailBackButton.Visibility = Visibility.Collapsed;
        SetChips(null, null, null);
        DetailPanel.Children.Clear();
    }

    private void SetChips(string? size, string? files, string? items)
    {
        ChipSizeValue.Text = size ?? "-";
        ChipFilesValue.Text = files ?? "-";
        ChipItemsValue.Text = items ?? "-";
    }

    private void DetailBack_Click(object sender, RoutedEventArgs e)
    {
        if (_detailScan is { } scan) ShowBrowserDetail(scan);
    }

    /// <summary>Shows only browser items for which the cleanup service reported at
    /// least one successful removal. The refreshed browser list may still contain
    /// items that were skipped or not selected.</summary>
    private void RenderCleanedResults(
        IReadOnlyList<(string BrowserId, string ItemId)> selected,
        IReadOnlyList<BrowserScan> beforeScan,
        CleanupReport report)
    {
        var cleanedItems = report.CleanedPaths ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleaned = selected
            .Select(selection =>
            {
                var scan = beforeScan.FirstOrDefault(s => s.Id.Equals(selection.BrowserId, StringComparison.OrdinalIgnoreCase));
                var item = scan?.Items.FirstOrDefault(i => i.Id.Equals(selection.ItemId, StringComparison.OrdinalIgnoreCase));
                return (Scan: scan, Item: item, Key: $"{selection.BrowserId}:{selection.ItemId}");
            })
            .Where(result => result.Scan is not null
                && result.Item is not null
                && cleanedItems.Contains(result.Key))
            .ToArray();

        DetailPanel.Children.Clear();
        DetailBackButton.Visibility = Visibility.Collapsed;
        DetailGroupBadge.Visibility = Visibility.Collapsed;
        DetailHeadline.Text = "Cleaning complete";
        DetailSubHeadline.Text = cleaned.Length == 0
            ? "No browser items were cleaned. Skipped items are not shown."
            : "Only browser items with files actually removed are shown below.";

        foreach (var result in cleaned)
        {
            var scan = result.Scan!;
            var item = result.Item!;
            DetailPanel.Children.Add(new Border
            {
                Background = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0xFB, 0xFD, 0xFC)),
                BorderBrush = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0xE5, 0xEB, 0xE7)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 7, 10, 7),
                Child = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = $"{scan.Name} - {item.Name}",
                            FontSize = 12,
                            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                            Foreground = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0x27, 0x36, 0x30))
                        },
                        new TextBlock
                        {
                            Text = $"{AppNotifications.FormatBytes(item.Bytes)} - {item.FileCount:N0} file(s)",
                            FontSize = 10,
                            Foreground = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0x89, 0x95, 0x8F))
                        }
                    }
                }
            });
        }

        if (cleaned.Length == 0)
            DetailPanel.Children.Add(BuildDetailPlaceholder("No browser items were cleaned. Skipped items are not shown."));
    }

    private async void Clean_Click(object sender, RoutedEventArgs e)
    {
        var selected = _itemBoxes
            .Where(x => x.Box.IsChecked == true)
            .Select(x => (x.BrowserId, x.ItemId))
            .ToArray();
        if (selected.Length == 0) { StatusText.Text = "Nothing is ticked. Tick at least one item to clean."; return; }

        var destructive = _itemBoxes.Count(x => x.Box.IsChecked == true && x.Destructive);
        if (destructive > 0)
        {
            var confirm = new ContentDialog
            {
                Title = "Delete user data?",
                Content = $"{destructive} destructive item(s) are ticked (cookies, history, saved passwords, or similar). " +
                          "That data is permanently deleted and cannot be undone. Continue?",
                PrimaryButtonText = "Delete",
                CloseButtonText = "Cancel",
                XamlRoot = XamlRoot
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        }

        // Close-assist: when enabled, offer to close the browsers being cleaned
        // instead of refusing. Only those browsers - another one can stay open -
        // and only politely: a browser still showing a window afterwards (e.g. a
        // "Leave site?" prompt) is never forced closed. Declining here falls back to
        // the default behavior (the clean below refuses).
        if (_settings.CloseOpenBrowsersAutomatically)
        {
            var cleaning = selected.Select(s => s.BrowserId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var running = BrowserCleanupService.GetRunningBrowsers(BrowserCleanupService.ProcessNamesFor(cleaning));
            if (running.Count > 0)
            {
                var names = string.Join(", ", running.Select(p => BrowserCleanupService.DisplayNameForProcess(p, cleaning)).Distinct());
                var confirm = new ContentDialog
                {
                    Title = "Close running browsers?",
                    Content = $"Still running: {names}. CleanMachine will ask them to close, just like clicking the window's X. " +
                              "If a browser asks you to save something or stays open, it is left open and the clean stops - " +
                              "a browser window is never force-closed. Save anything you are working on first. Continue?",
                    PrimaryButtonText = "Close and clean",
                    CloseButtonText = "Cancel",
                    XamlRoot = XamlRoot
                };
                if (await confirm.ShowAsync() != ContentDialogResult.Primary)
                {
                    StatusText.Text = $"Close these browsers before cleaning: {names}.";
                    return;
                }

                Progress.Visibility = Visibility.Visible;
                StatusText.Text = $"Closing {names}...";
                var stillRunning = await BrowserCleanupService.CloseRunningBrowsersAsync(running);
                if (stillRunning.Count > 0)
                {
                    var remaining = string.Join(", ", stillRunning.Select(p => BrowserCleanupService.DisplayNameForProcess(p, cleaning)));
                    await ActivityStore.TryAddAsync("Browser Cleanup",
                        $"Manual clean could not start because these browsers remained open: {remaining}.");
                    Progress.Visibility = Visibility.Collapsed;
                    StatusText.Text = $"{remaining} is still open, so nothing was cleaned. CleanMachine never force-closes a browser window - save your work, close it yourself, then try again.";
                    return;
                }
            }
        }

        CleanButton.IsEnabled = false;
        ScanButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        StatusText.Text = "Cleaning...";
        // Preserve the pre-clean scan because successfully removed items disappear
        // from the refreshed scan.
        var beforeScan = _scans;
        try
        {
            var report = await _service.CleanItemsAsync(selected, excludedPaths: _settings.ExcludedPaths);
            await new CleanupStatsStore().RecordAsync(report.Result.ItemsRemoved, report.Result.BytesRecovered);
            var details = selected
                .Where(selection => report.CleanedPaths?.Contains($"{selection.BrowserId}:{selection.ItemId}") == true)
                .Select(selection =>
                {
                    // Activity drill-downs show display names everywhere else, so map
                    // the internal ids here instead of exposing them to the user.
                    var browser = BrowserCatalog.Find(selection.BrowserId);
                    BrowserItemDefinition? item = browser is null
                        ? null
                        : BrowserCatalog.ItemsFor(browser.Family)
                            .FirstOrDefault(i => i.Id.Equals(selection.ItemId, StringComparison.OrdinalIgnoreCase));
                    return $"{browser?.Name ?? selection.BrowserId} - {item?.Name ?? selection.ItemId}";
                })
                .ToList();
            await ActivityStore.TryAddAsync("Browser Cleanup",
                $"Manual clean - removed {report.Result.ItemsRemoved:N0} item(s), {AppNotifications.FormatBytes(report.Result.BytesRecovered)} recovered, {report.Skipped.Count:N0} skipped.",
                details.Count > 0 ? details : null);
            var completion = $"Complete: {report.Result.ItemsRemoved:N0} file(s) removed, " +
                             $"{AppNotifications.FormatBytes(report.Result.BytesRecovered)} recovered, " +
                             $"{report.Skipped.Count:N0} skipped.";
            // Re-scan so the list and sizes reflect what was just cleaned, keeping the
            // completion message as the status.
            await ScanAsync(completion);
            RenderCleanedResults(selected, beforeScan, report);
        }
        catch (Exception ex)
        {
            await ActivityStore.TryAddAsync("Browser Cleanup", $"Manual clean failed: {ex.Message}");
            // Includes the InvalidOperationException thrown when browsers are open.
            StatusText.Text = ex.Message;
        }
        finally
        {
            CleanButton.IsEnabled = _itemBoxes.Count > 0;
            ScanButton.IsEnabled = true;
            Progress.Visibility = Visibility.Collapsed;
        }
    }
}
