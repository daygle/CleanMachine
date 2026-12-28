using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CleanMachine.Windows;

public sealed partial class SettingsPage : Page
{
    private AppSettings _settings = new();
    // Suppresses instant-save while settings are being loaded into the controls
    // (or reset by Restore Defaults), so populating them does not save. Starts
    // true so SelectionChanged events fired during InitializeComponent (from XAML
    // SelectedIndex) cannot save default values over the real settings file before
    // LoadAsync has run.
    private bool _loading = true;

    public SettingsPage()
    {
        InitializeComponent();
        // Every install is MSIX now that the Store is the only channel, so this
        // section always shows. The guard is kept because it is what makes the
        // section's behaviour honest: the flow below cleans up package-external
        // state (shortcut, scheduled tasks, startup entry) and asks about the
        // data folder, none of which Windows' own uninstall does.
        if (ScheduleService.IsMsix) UninstallSection.Visibility = Visibility.Visible;
        Loaded += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        _loading = true;
        _settings = await AppSettings.LoadAsync();

        StartWithWindowsToggle.IsChecked = _settings.StartWithWindows;
        ShowInTaskbarToggle.IsChecked = _settings.ShowInTaskbar;
        StartMinimizedToTrayToggle.IsChecked = _settings.StartMinimizedToTray;
        CloseToTrayToggle.IsChecked = _settings.CloseToTray;
        MinimizeToTrayToggle.IsChecked = _settings.MinimizeToTray;
        AlwaysShowTrayToggle.IsChecked = _settings.AlwaysShowTray;
        TrayCleaningAnimationToggle.IsChecked = _settings.TrayCleaningAnimation;
        ExclusionsBox.Text = string.Join("\n", _settings.ExcludedPaths);
        _loading = false;
        ShowStartupState(await StartupRegistration.GetStateAsync());
    }

    /// <summary>Explains when startup is wanted but Windows has the app's startup
    /// task switched off - a state only the user (or their administrator) can
    /// change, so the checkbox alone would claim something that is not
    /// happening.</summary>
    private void ShowStartupState(global::Windows.ApplicationModel.StartupTaskState? state)
    {
        if (_settings.ShouldStartWithWindows && StartupRegistration.IsBlocked(state))
        {
            StartupBlockedHint.Text =
                state == global::Windows.ApplicationModel.StartupTaskState.DisabledByPolicy
                    ? "Starting with Windows is turned off for CleanMachine by your organisation's policy, so it will not start when you sign in."
                    : "Windows has CleanMachine's startup switched off, so it will not start when you sign in. Turn it on in Settings > Apps > Startup (or Task Manager > Startup apps).";
            StartupBlockedHint.Visibility = Visibility.Visible;
        }
        else
        {
            StartupBlockedHint.Visibility = Visibility.Collapsed;
        }
    }

    // Instant-save handlers: every control persists on change, so there is no
    // Save button. Populating the controls (load / restore defaults) sets _loading
    // to suppress these.
    private void Setting_Changed(object sender, RoutedEventArgs e) { if (!_loading) _ = PersistAsync(); }
    private void Setting_LostFocus(object sender, RoutedEventArgs e) { if (!_loading) _ = PersistAsync(); }

    /// <summary>Reads every control into settings, persists, and applies side
    /// effects. Called on any change (instant save) and by Restore Defaults.
    /// Returns false when the settings file could not be written.</summary>
    private async Task<bool> PersistAsync()
    {
        try { await PersistCoreAsync(); return true; }
        // InvalidDataException: an oversized settings.json is refused rather than
        // overwritten. Without it here the failure escaped this fire-and-forget
        // task unobserved and the page simply never said it had not saved.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            StatusText.Text = $"Settings could not be saved: {ex.Message}";
            return false;
        }
    }

    private async Task PersistCoreAsync()
    {
        _settings.StartWithWindows = StartWithWindowsToggle.IsChecked == true;
        _settings.ShowInTaskbar = ShowInTaskbarToggle.IsChecked == true;
        _settings.StartMinimizedToTray = StartMinimizedToTrayToggle.IsChecked == true;
        _settings.CloseToTray = CloseToTrayToggle.IsChecked == true;
        _settings.MinimizeToTray = MinimizeToTrayToggle.IsChecked == true;
        _settings.AlwaysShowTray = AlwaysShowTrayToggle.IsChecked == true;
        _settings.TrayCleaningAnimation = TrayCleaningAnimationToggle.IsChecked == true;
        _settings.ExcludedPaths = AppSettings.ParseExcludedPaths(ExclusionsBox.Text);
        await _settings.SaveAsync();

        if (App.MainWindow is MainWindow mainWindow)
        {
            mainWindow.ApplyShowInTaskbar(_settings.ShowInTaskbar);
            mainWindow.ApplyMinimizeToTray(_settings.MinimizeToTray);
            mainWindow.ApplyCloseToTray(_settings.CloseToTray);
            mainWindow.ApplyAlwaysShowTray(_settings.AlwaysShowTray);
            mainWindow.ApplyTrayCleaningAnimation(_settings.TrayCleaningAnimation);
        }

        StatusText.Text = "Saved.";

        // Keep Windows startup registration (and the background agent) in step with
        // the "Start with Windows" preference set here.
        if (App.Current is App app)
            ShowStartupState(await app.ApplyBackgroundServices(_settings));
    }

    private async void RestoreDefaults_Click(object sender, RoutedEventArgs e)
    {
        var defaults = new AppSettings();
        // Populate the controls with defaults without firing a save per control,
        // then persist once at the end.
        _loading = true;
        StartWithWindowsToggle.IsChecked = defaults.StartWithWindows;
        ShowInTaskbarToggle.IsChecked = defaults.ShowInTaskbar;
        StartMinimizedToTrayToggle.IsChecked = defaults.StartMinimizedToTray;
        CloseToTrayToggle.IsChecked = defaults.CloseToTray;
        MinimizeToTrayToggle.IsChecked = defaults.MinimizeToTray;
        AlwaysShowTrayToggle.IsChecked = defaults.AlwaysShowTray;
        TrayCleaningAnimationToggle.IsChecked = defaults.TrayCleaningAnimation;
        ExclusionsBox.Text = "";
        _loading = false;

        // Only claim success when the defaults were actually written; a failed save
        // leaves its error message in StatusText.
        if (await PersistAsync()) StatusText.Text = "Defaults restored.";
    }

    /// <summary>MSIX uninstall flow: confirm, ask about the data folder (keeping
    /// it is the default), let
    /// <see cref="MsixUninstallService"/> clean everything outside the package
    /// and start the deferred package removal, then exit so the helper can run.</summary>
    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        var confirm = new ContentDialog
        {
            Title = "Uninstall CleanMachine?",
            Content = "The app will close and the package will be removed for this user. " +
                      "Windows' own removal leaves some of our work behind, so this also " +
                      "clears the desktop shortcut, the startup entry, and any scheduled " +
                      "cleanup tasks.",
            PrimaryButtonText = "Uninstall",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        var data = new ContentDialog
        {
            Title = "Also delete your CleanMachine data?",
            Content = "Settings, cleanup statistics, activity history, and registry backup files, " +
                      $"stored in:\n{AppDataPaths.Root}\n\n" +
                      "Keep them and a future reinstall picks up where you left off.",
            PrimaryButtonText = "Delete data",
            SecondaryButtonText = "Keep data",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Secondary,
            XamlRoot = XamlRoot
        };
        var dataChoice = await data.ShowAsync();
        if (dataChoice == ContentDialogResult.None) return; // Cancel aborts the uninstall
        var removeData = dataChoice == ContentDialogResult.Primary;

        UninstallButton.IsEnabled = false;
        var (started, error) = await Task.Run(() =>
        {
            var success = MsixUninstallService.Start(removeData, out var failure);
            return (success, failure);
        });
        if (!started)
        {
            UninstallButton.IsEnabled = true;
            var failed = new ContentDialog
            {
                Title = "Could not start the removal",
                Content = (error ?? "The uninstall could not be started.") +
                          " Uninstall through Windows Settings > Apps instead. Your original data has not been removed.",
                CloseButtonText = "OK",
                XamlRoot = XamlRoot
            };
            await failed.ShowAsync();
            return;
        }

        // The package removal runs in the deferred helper once this process exits.
        if (App.MainWindow is MainWindow mainWindow) mainWindow.RequestExit();
        else Application.Current.Exit();
    }
}
