using CleanMachine.Windows;
using Microsoft.Win32;
using Xunit;

namespace CleanMachine.Windows.Tests;

/// <summary>Regression tests for the second repository-wide audit.</summary>
[Collection("Cleaning")]
public sealed class RepositoryAuditTests
{
    [Fact]
    public void RestorePointsKeptUnderTempAreNeverCleaned()
    {
        // The last-resort backup folder sits inside the default-on Temp category.
        var fallback = RegistryCareService.BackupDirectories.Last();
        Assert.True(NativeSafety.IsWithin(fallback, TrustedTemp.Root));
        Assert.True(WindowsCleanupService.IsProtectedFile(Path.Combine(fallback, "registry.reg")));
        Assert.False(WindowsCleanupService.IsProtectedFile(Path.Combine(TrustedTemp.Root, "registry.reg")));
    }

    [Fact]
    public void WorkOnAnEntryDoesNotUseUpTheScanTimeLimit()
    {
        var budget = new WorkBudget(maxTime: TimeSpan.FromSeconds(2));
        budget.Pause();
        Thread.Sleep(2200); // a consumer deleting the entry
        budget.Resume();
        budget.Check();

        var running = new WorkBudget(maxTime: TimeSpan.Zero);
        Thread.Sleep(20);
        Assert.Throws<IOException>(() => running.Check());
    }

    [Fact]
    public void TheWalkerSeparatesFilesFromFoldersAtEveryLevel()
    {
        using var scratch = new AuditFollowupTests.Scratch();
        var nested = Directory.CreateDirectory(Path.Combine(scratch.Root, "a", "b")).FullName;
        var top = Path.Combine(scratch.Root, "top.tmp");
        var deep = Path.Combine(nested, "deep.tmp");
        File.WriteAllText(top, "1");
        File.WriteAllText(deep, "22");

        Assert.Equal(new[] { top, deep }.Order(), FileEnumeration.Files(scratch.Root, TestContext.Current.CancellationToken).Order());
        Assert.Equal(new[] { Path.GetDirectoryName(nested)!, nested }.Order(),
            FileEnumeration.Directories(scratch.Root, TestContext.Current.CancellationToken).Order());
    }

    [Fact]
    public void AFolderDeletedDuringTheWalkIsSkippedNotFatal()
    {
        using var scratch = new AuditFollowupTests.Scratch();
        foreach (var name in new[] { "one", "two" })
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(scratch.Root, name)).FullName, "f"), "x");

        var seen = 0;
        foreach (var file in FileEnumeration.Files(scratch.Root, TestContext.Current.CancellationToken))
        {
            seen++;
            foreach (var other in Directory.GetDirectories(scratch.Root))
                if (!NativeSafety.IsWithin(file, other)) Directory.Delete(other, recursive: true);
        }
        Assert.Equal(1, seen);
    }

    [Fact]
    public void AnAppFolderPastTheWorkLimitIsStillOfferedWithWhatWasCounted()
    {
        using var scratch = new AuditFollowupTests.Scratch();
        File.WriteAllText(Path.Combine(scratch.Root, "counted.tmp"), "12345");
        // Deeper than the walker goes, so the walk stops with an IOException.
        var deep = scratch.Root;
        for (var i = 0; i < 70; i++) deep = Path.Combine(deep, "d");
        Directory.CreateDirectory(deep);
        Assert.Throws<IOException>(() => FileEnumeration.Files(scratch.Root, TestContext.Current.CancellationToken).Count());

        var item = AppCleanupService.SizeDirectory(scratch.Root, "Cache", TestContext.Current.CancellationToken);

        Assert.Equal(1, item.FileCount);
        Assert.Equal(5, item.Bytes);
    }

    [Fact]
    public void ACancelledWindowsScanStops()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => new WindowsCleanupService().Scan(token: cts.Token));
    }

    [Fact]
    public void HistoryEntryCountsAreNeverAddedToASize()
    {
        CleanupCategory Category(string id, CleanupKind kind)
            => new(id, "Test", id, "", CleanupRisk.Safe, true, kind);

        var (bytes, entries) = WindowsCleanupService.Totals(
        (CleanupItem[])[
            new CleanupItem(Category("files", CleanupKind.Files), 1000),
            new CleanupItem(Category("history", CleanupKind.RegistryValues), 7),
            new CleanupItem(Category("bin", CleanupKind.RecycleBin), 24)
        ]);

        Assert.Equal(1024, bytes);
        Assert.Equal(7, entries);
    }

    [Fact]
    public void AnExportTooLargeToHashIsLeftUnrecordedWithoutThrowing()
    {
        using var scratch = new AuditFollowupTests.Scratch();
        var manifest = Path.Combine(scratch.Root, "manifest.json");
        var export = Path.Combine(scratch.Root, "large.reg");
        using (var stream = File.Create(export)) stream.SetLength(RegistryPayload.MaxBytes + 1L);

        BackupProvenance.Record(manifest, export, @"Software\Test", DateTimeOffset.UtcNow);

        Assert.False(File.Exists(manifest));
        Assert.Null(BackupProvenance.Match(export,
            (BackupProvenanceEntry[])[new BackupProvenanceEntry { FileName = "large.reg", KeyRoot = @"Software\Test", Sha256 = "00" }]));
    }

    [Fact]
    public void ExcludedPathsPastedWithQuotesStillMatch()
    {
        var paths = AppSettings.ParseExcludedPaths("\"C:\\One Two\"\r \"C:\\Three\" \r\"\"");
        Assert.Equal(new[] { @"C:\One Two", @"C:\Three" }, paths.Order());
    }

    [Theory]
    [InlineData("CN=Foo, O=\"Foo, Inc.\", L=Redmond, C=US", "Foo, Inc. (Redmond)")]
    [InlineData("CN=Microsoft Windows, O=Microsoft Corporation, C=US", "Microsoft Corporation")]
    [InlineData("CN=Only Name", "Only Name")]
    [InlineData("Contoso, Ltd.", "Contoso, Ltd.")]
    [InlineData("CN=\"A \"\"B\"\" C\"", "A \"B\" C")]
    public void PublisherNamesKeepTheirCommas(string raw, string expected)
        => Assert.Equal(expected, InstalledAppsService.CleanPublisher(raw));

    [Fact]
    public void AnAllUsersStartupFileKeepsItsStateInTheMachineHive()
    {
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);
        var user = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        if (string.IsNullOrEmpty(common) || string.IsNullOrEmpty(user)) return; // Windows only

        static StartupEntry Entry(string folder) => new("Tool", Path.Combine(folder, "Tool.lnk"), null,
            StartupSource.StartupFolder, true, "Startup Folder", FilePath: Path.Combine(folder, "Tool.lnk"));

        Assert.Equal(RegistryHive.LocalMachine, StartupAppsService.ApprovalFor(Entry(common)).Hive);
        Assert.Equal(RegistryHive.CurrentUser, StartupAppsService.ApprovalFor(Entry(user)).Hive);
        Assert.Equal("Tool.lnk", StartupAppsService.ApprovalFor(Entry(user)).ValueName);
        Assert.False(StartupAppsService.IsWithinFolder(@"C:\anything.lnk", ""));
    }

    [Fact]
    public async Task AnOrphanedSoundEventIsFoundCleanedAndRestorable()
    {
        var app = "CleanMachineTest" + Guid.NewGuid().ToString("N");
        var appPath = $@"AppEvents\Schemes\Apps\{app}";
        var current = $@"{appPath}\Event\.Current";
        var missing = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), app + ".wav");
        using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default);
        using (var key = root.CreateSubKey(current)) key.SetValue("", missing);
        IReadOnlyList<RegistryBackup> backups = [];
        try
        {
            var findings = await new CleanupService().ScanRegistrySafelyAsync(TestContext.Current.CancellationToken);
            var finding = Assert.Single(findings, f => f.Path == current);
            Assert.Equal("", finding.ValueName);
            Assert.True(RegistryCareService.IsCleanable(finding));

            var service = new RegistryCareService();
            var review = await service.PrepareReviewAsync((RegistryFinding[])[finding], TestContext.Current.CancellationToken);
            backups = review.Backups;
            var result = await service.CleanAsync(review, TestContext.Current.CancellationToken);

            Assert.Equal(1, result.Removed);
            using (var cleaned = root.OpenSubKey(current))
            {
                Assert.NotNull(cleaned); // only the value goes, never the event itself
                Assert.Null(cleaned!.GetValue(""));
            }

            await RegistryCareService.RestoreBackupAsync(Assert.Single(backups), TestContext.Current.CancellationToken);
            using var restored = root.OpenSubKey(current);
            Assert.Equal(missing, restored!.GetValue("") as string);
        }
        finally
        {
            foreach (var backup in backups) RegistryCareService.DeleteBackup(backup);
            root.DeleteSubKeyTree(appPath, throwOnMissingSubKey: false);
        }
    }

    [Theory]
    [InlineData(2, true)]    // already gone
    [InlineData(32, true)]   // sharing violation
    [InlineData(33, true)]   // lock violation
    [InlineData(1224, true)] // mapped by a program
    [InlineData(5, false)]   // access denied
    [InlineData(19, false)]  // write-protected
    public void OnlyBusyErrorsCountAsInUse(int code, bool expected)
    {
        Assert.Equal(expected, SafeDeletion.IsInUse(
            new IOException("native", new System.ComponentModel.Win32Exception(code))));
        Assert.Equal(expected, SafeDeletion.IsInUse(new IOException("runtime", unchecked((int)0x80070000) | code)));
        Assert.False(SafeDeletion.IsInUse(new IOException("Hard-linked file is not a cleanup candidate.")));
    }
}
