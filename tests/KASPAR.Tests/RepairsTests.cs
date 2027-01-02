using System.Diagnostics;
using KASPAR.Services.Tweaks;
using Microsoft.Win32;
using Xunit;

namespace KASPAR.Tests;

[Collection(ChangesWindows.Name)]
public sealed class RepairsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("kaspar").FullName;
    private string Folder => Path.Combine(_root, "SoftwareDistribution");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Percentages_are_found_across_pieces()
    {
        var parser = new PercentParser();
        Assert.Null(parser.Read("Deployment Image Servicing\r\n[====   4"));
        Assert.Equal(40, parser.Read("0.5%   ]"));
        Assert.Null(parser.Read("\r\n"));
        Assert.Equal(62, parser.Read("[== 55,0% ][== 62.3 % ]"));
        Assert.Equal(100, parser.Read("100%"));
    }

    [Fact]
    public void Percentages_are_found_in_the_output_of_sfc() =>
        Assert.Equal(7, new PercentParser().Read("V\0e\0r\0i\0f\0i\0c\0a\0t\0i\0o\0n\0 \07\0%\0"));

    [Fact]
    public void Deletes_the_files_of_the_print_queue_and_nothing_below()
    {
        Directory.CreateDirectory(Path.Combine(Folder, "sub"));
        File.WriteAllText(Path.Combine(Folder, "00002.SPL"), "x");
        File.WriteAllText(Path.Combine(Folder, "sub", "keep"), "x");

        Assert.Equal(0, Repairs.DeleteFiles(Folder));

        Assert.Empty(Directory.GetFiles(Folder));
        Assert.True(File.Exists(Path.Combine(Folder, "sub", "keep")));
        Assert.Equal(0, Repairs.DeleteFiles(Path.Combine(_root, "missing")));
    }

    [Fact]
    public void Folder_is_gone_with_what_an_earlier_run_left()
    {
        Directory.CreateDirectory(Path.Combine(Folder, "Download"));
        File.WriteAllText(Path.Combine(Folder, "Download", "update.cab"), "x");
        Directory.CreateDirectory(Folder + ".kaspar-old");

        Repairs.MoveAwayAndDelete(Folder);
        Assert.Empty(Directory.GetFileSystemEntries(_root));

        Repairs.MoveAwayAndDelete(Folder); // nothing there is fine too
    }

    [Theory]
    [InlineData(null, null, 3, null)]
    [InlineData("RemoveWindowsStore", 0, 3, null)]
    [InlineData("RemoveWindowsStore", 1, 3, "policy")]
    [InlineData(null, null, 4, "turned off: wuauserv, ClipSVC.")]
    public void The_store_says_what_keeps_it_from_working(string? policy, int? value, int start, string? expected)
    {
        var registry = new FakeRegistry();
        foreach (var service in new[] { "wuauserv", "ClipSVC" })
        {
            registry.Values[(RegistryHive.LocalMachine, $@"SYSTEM\CurrentControlSet\Services\{service}", "Start")] = start;
        }
        if (policy is not null)
        {
            registry.Values[(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\WindowsStore", policy)] = value!;
        }
        var obstacle = Repairs.StoreObstacle(registry);
        if (expected is null)
        {
            Assert.Null(obstacle);
        }
        else
        {
            Assert.Contains(expected, obstacle);
        }
    }

    // ─── Real Windows ───────────────────────────────────────────────────────

    private static void Run(string name) => Repairs.All.Single(r => r.Name == name).Run(_ => { });

    [SystemFact]
    public void Print_queue_is_emptied_and_the_service_runs_again()
    {
        SystemCommand.Run("sc.exe", "config Spooler start= demand", TimeSpan.FromMinutes(1)); // may be off on a server
        var job = Path.Combine(Environment.SystemDirectory, "spool", "PRINTERS", "99999.SPL");
        File.WriteAllText(job, "x");

        Run("Printer does not print");

        Assert.False(File.Exists(job));
        Assert.NotEmpty(Process.GetProcessesByName("spoolsv"));
    }

    private static void AssertRuns(string service) =>
        // 1056: it is running already.
        Assert.Equal(1056, SystemCommand.Run("sc.exe", $"start {service}", TimeSpan.FromMinutes(1)));

    [SystemFact]
    public void The_sound_services_run_afterwards()
    {
        SystemCommand.Run("sc.exe", "config AudioEndpointBuilder start= demand", TimeSpan.FromMinutes(1)); // may be off on a server
        SystemCommand.Run("sc.exe", "config Audiosrv start= demand", TimeSpan.FromMinutes(1));
        Run("No sound");
        AssertRuns("AudioEndpointBuilder");
        AssertRuns("Audiosrv");
        Run("No sound"); // now that they ran before
        AssertRuns("Audiosrv");
    }

    [SystemFact]
    public void The_search_index_is_made_again()
    {
        const string name = "Search finds nothing or stays empty";
        var registry = new SystemRegistry();
        if (WindowsServices.CurrentStart(registry, "WSearch") is null)
        {
            Assert.Contains("no search index", Assert.Throws<InvalidOperationException>(() => Run(name)).Message);
            return;
        }
        SystemCommand.Run("sc.exe", "config WSearch start= disabled", TimeSpan.FromMinutes(1));
        Assert.Contains("Background Services", Assert.Throws<InvalidOperationException>(() => Run(name)).Message);

        SystemCommand.Run("sc.exe", "config WSearch start= demand", TimeSpan.FromMinutes(1));
        Run(name);
        AssertRuns("WSearch");
        // The service sets it again as soon as the new index is there.
        var clock = Stopwatch.StartNew();
        while (registry.ReadValue(RegistryHive.LocalMachine, Repairs.SearchKey, Repairs.SearchIsSetUp) is not 1)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromMinutes(1), "Windows did not make a new index.");
            Thread.Sleep(500);
        }
    }

    [SystemFact]
    public void Saved_icons_are_deleted_and_nothing_next_to_them()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Explorer");
        Directory.CreateDirectory(folder);
        var icons = Path.Combine(folder, "iconcache_kaspar.db");
        var other = Path.Combine(folder, "kaspar-test.txt");
        File.WriteAllText(icons, "x");
        File.WriteAllText(other, "x");
        try
        {
            Run("Icons or previews are wrong");
            Assert.False(File.Exists(icons));
            Assert.True(File.Exists(other));
        }
        finally
        {
            File.Delete(other);
        }
    }

    [SystemFact]
    public void Folder_views_are_forgotten_and_the_desktop_stays()
    {
        const string folders = @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\Bags\99999\Shell";
        const string desktop = @"Software\Microsoft\Windows\Shell\Bags\99999";
        var registry = new SystemRegistry();
        registry.WriteValue(RegistryHive.CurrentUser, folders, "Mode", 1);
        registry.WriteValue(RegistryHive.CurrentUser, desktop, "Mode", 1);
        try
        {
            Run("Folders look different each time");
            Assert.Null(registry.ReadValue(RegistryHive.CurrentUser, folders, "Mode"));
            Assert.Equal(1, registry.ReadValue(RegistryHive.CurrentUser, desktop, "Mode"));
        }
        finally
        {
            registry.DeleteKey(RegistryHive.CurrentUser, desktop);
        }
    }

    [SystemFact]
    public void The_cache_of_the_store_is_emptied_and_its_settings_stay()
    {
        var store = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages", "Microsoft.WindowsStore_8wekyb3d8bbwe");
        var hadStore = Directory.Exists(store);
        var cache = Path.Combine(store, "LocalCache", "kaspar-test.txt");
        var setting = Path.Combine(store, "Settings", "kaspar-test.txt");
        foreach (var file in new[] { cache, setting })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "x");
        }
        try
        {
            // A service can be off on the build machine, which is an error with its name.
            var error = Record.Exception(() => Run("Microsoft Store does not open"));
            Assert.Equal(Repairs.StoreObstacle(new SystemRegistry()), error?.Message);
            Assert.False(File.Exists(cache));
            Assert.True(File.Exists(setting));
        }
        finally
        {
            File.Delete(setting);
            if (!hadStore)
            {
                Directory.Delete(store, recursive: true);
            }
        }
    }

    [SystemFact]
    public void Windows_Update_starts_over()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SoftwareDistribution");
        var marker = Path.Combine(folder, "kaspar-test.txt");
        Directory.CreateDirectory(folder);
        File.WriteAllText(marker, "x");

        Run("Windows Update fails");

        Assert.False(File.Exists(marker));
    }

    [SystemFact]
    public void A_failing_tool_reports_its_exit_code()
    {
        Assert.Equal(0, SystemCommand.Run("ipconfig.exe", "/flushdns", TimeSpan.FromMinutes(1)));
        Assert.NotEqual(0, SystemCommand.Run("net.exe", "start kaspar-no-such-service", TimeSpan.FromMinutes(1)));
        Assert.Throws<TimeoutException>(() => SystemCommand.Run("ping.exe", "-n 30 127.0.0.1", TimeSpan.FromSeconds(1)));
    }
}
