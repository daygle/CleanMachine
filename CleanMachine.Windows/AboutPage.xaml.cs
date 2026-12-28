using System.Diagnostics;
using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel;

namespace CleanMachine.Windows;

public sealed partial class AboutPage : Page
{
    private static readonly Brush IdleBrush = BrushFromHex("#000000", alpha: 0);
    private static readonly Brush HoverBrush = BrushFromHex("#F3F8F5");
    private static readonly Brush PressedBrush = BrushFromHex("#EAF4EE");

    private bool _rowFeedbackAttached;

    public AboutPage()
    {
        InitializeComponent();
        VersionText.Text = "Version " + ResolveVersion();
        DescribeDataFolder();
        Loaded += (_, _) => AttachRowFeedback();
    }

    /// <summary>Shows where the user's settings, statistics and history actually
    /// live, and whether that folder survives an uninstall. Only the package-local
    /// %LOCALAPPDATA% folder is inside the package (Windows deletes it on removal);
    /// the durable profile folder and the non-package %LOCALAPPDATA% folder used by
    /// unpackaged runs are outside it. Surfacing the path makes the uninstall
    /// warning checkable instead of something the user has to take on trust.</summary>
    private void DescribeDataFolder()
    {
        var root = AppDataPaths.Root;
        DataFolderPath.Text = root;
        // "Your settings, statistics, activity history and registry backups live in
        // the folder below." is deliberately a complete sentence before the clause
        // about the package: the previous wording led with "Outside the app
        // package, so uninstalling CleanMachine keeps it:", where "it" had no
        // clear antecedent (the folder, or the user's data?) and the contents of
        // the folder were never named.
        DataFolderStatus.Text =
            "Your settings, statistics, activity history and registry backups live in the folder below. ";
        if (IsInsideThePackageFolder(root))
        {
            DataFolderStatus.Text +=
                "This one is inside the app package, so uninstalling CleanMachine from Windows deletes it:";
            DataFolderStatus.Foreground = BrushFromHex("#9A3412");
        }
        else
        {
            DataFolderStatus.Text +=
                "It sits outside the app package, so uninstalling CleanMachine leaves it in place:";
        }
    }

    private static bool IsInsideThePackageFolder(string root)
    {
        // Only the package-local folder is inside the package. RealRoot is the
        // literal %LOCALAPPDATA%\CleanMachine folder - a legacy fallback under MSIX
        // and the data root of unpackaged runs - so Windows leaves it alone on
        // uninstall. In an unpackaged run the two paths coincide and no package
        // folder exists at all.
        var packageLocal = AppDataPaths.PackageLocalRoot.TrimEnd('\\');
        if (packageLocal.Equals(AppDataPaths.RealRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return false;
        return root.TrimEnd('\\').Equals(packageLocal, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The version shown in Settings > About, i.e. the one the user can
    /// quote in a bug report. The MSIX package version is authoritative for a
    /// Store install because the release workflow stamps it per submission; the
    /// assembly version is the fallback for an unpackaged run off the repo.</summary>
    private static string ResolveVersion()
    {
        try
        {
            var v = Package.Current.Id.Version;
            return $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
        }
        catch
        {
            // Not running as a packaged app, so Package.Current throws.
        }

        var informational = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            // Strip the "+<commit sha>" build metadata the SDK appends.
            var plus = informational.IndexOf('+');
            return plus >= 0 ? informational[..plus] : informational;
        }

        return Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "unknown";
    }

    private static SolidColorBrush BrushFromHex(string hex, byte alpha = 255)
        => new(ColorFromHex(hex, alpha));

    /// <summary>Mirrors MainWindow.ColorFromHex, which builds the color with an
    /// object initializer because FromArgb has no three-argument overload - it
    /// always takes alpha as the first argument.</summary>
    private static global::Windows.UI.Color ColorFromHex(string hex, byte alpha) => new()
    {
        A = alpha,
        R = Convert.ToByte(hex.Substring(1, 2), 16),
        G = Convert.ToByte(hex.Substring(3, 2), 16),
        B = Convert.ToByte(hex.Substring(5, 2), 16),
    };

    /// <summary>Hover/press tint for the link rows. Attached on Loaded rather than
    /// in the constructor because the buttons are named in markup and only exist
    /// after InitializeComponent.</summary>
    private void AttachRowFeedback()
    {
        // Loaded fires again if the frame recycles this page, which would stack a
        // second set of handlers and double-apply the hover tint.
        if (_rowFeedbackAttached) return;
        _rowFeedbackAttached = true;

        foreach (var button in new[] { SponsorsRow, SourceRow, PrivacyRow, IssueRow })
        {
            button.PointerEntered += (s, _) => { var b = (Button)s; b.Background = HoverBrush; };
            button.PointerExited += (s, _) => { var b = (Button)s; b.Background = IdleBrush; };
            button.PointerPressed += (s, _) => { var b = (Button)s; b.Background = PressedBrush; };
            button.PointerReleased += (s, _) => { var b = (Button)s; b.Background = HoverBrush; };
        }
    }

    /// <summary>Opens a project link in the user's browser. CleanMachine itself
    /// makes no network connections - it hands the URL to the shell and the
    /// browser does the talking - which is what keeps the no-network privacy
    /// claim true while still offering the links.</summary>
    private void OpenLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string url } || string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // No browser, or the shell refused the URL. The link is decorative
            // here, so a silent no-op beats a crash on a cosmetic action.
        }
    }
}
