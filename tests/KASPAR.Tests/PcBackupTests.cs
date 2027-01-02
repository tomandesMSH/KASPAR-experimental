using KASPAR.Models;
using KASPAR.Services;
using KASPAR.Services.Tweaks;
using Microsoft.Win32;
using Xunit;

namespace KASPAR.Tests;

public sealed class PcBackupTests : IDisposable
{
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())).FullName;
    private readonly List<string> _commands = [];

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>Stands in for the tool of Windows: creates these files in the backup and ends with this exit code.</summary>
    private PcBackup.Runner Tool(int exitCode, params string[] files) => (tool, arguments) =>
    {
        _commands.Add($"{tool} {arguments}");
        files.ToList().ForEach(Create);
        return exitCode;
    };

    private void Create(string file)
    {
        var path = Path.Combine([_dir, .. file.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
    }

    [Fact]
    public void Drivers_are_exported_and_counted()
    {
        var outcome = PcBackup.SaveDrivers(_dir, Tool(0, "Drivers/a.inf_1/a.inf", "Drivers/a.inf_1/a.sys", "Drivers/b.inf_1/b.inf"));

        Assert.Equal("2 driver(s) saved", outcome.Message);
        Assert.Equal([$"pnputil.exe /export-driver * \"{Path.Combine(_dir, "Drivers")}\""], _commands);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(259)]
    public void A_PC_without_own_drivers_is_no_error_and_leaves_no_folder(int exitCode)
    {
        Assert.Contains("come with Windows", PcBackup.SaveDrivers(_dir, Tool(exitCode)).Message);
        Assert.Empty(Directory.GetDirectories(_dir));
    }

    [Fact]
    public void An_incomplete_export_is_an_error()
    {
        var error = Assert.Throws<InvalidOperationException>(() => PcBackup.SaveDrivers(_dir, Tool(112, "Drivers/a/a.inf")));
        Assert.Contains("1 were saved", error.Message);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(259, false)]
    [InlineData(3010, true)]
    public void Restoring_drivers_tells_when_a_restart_is_needed(int exitCode, bool needsRestart)
    {
        Assert.Equal(needsRestart, PcBackup.RestoreDrivers(_dir, Tool(exitCode), () => 0).NeedsRestart);
        Assert.Equal([$"pnputil.exe /add-driver \"{Path.Combine(_dir, "Drivers", "*.inf")}\" /subdirs /install"], _commands);
    }

    [Fact]
    public void A_driver_that_Windows_refuses_is_an_error() =>
        Assert.Throws<InvalidOperationException>(() => PcBackup.RestoreDrivers(_dir, Tool(2), () => 0));

    [Theory]
    [InlineData(0, 2, "drivers added, 2 device(s) still have none. Device Problems shows them")]
    [InlineData(0, 0, "drivers added")]
    [InlineData(3010, 2, "drivers added")]
    public void Restoring_drivers_tells_how_many_devices_still_have_none(int exitCode, int without, string expected) =>
        Assert.Equal(expected, PcBackup.RestoreDrivers(_dir, Tool(exitCode), () => without).Message);

    [Fact]
    public void Drivers_are_restored_even_if_the_devices_cannot_be_counted() =>
        Assert.Equal("drivers added", PcBackup.RestoreDrivers(_dir, Tool(0), () => throw new InvalidOperationException()).Message);

    [Fact]
    public void Wifi_networks_are_saved_and_added_one_by_one()
    {
        Assert.Equal("2 Wi-Fi network(s) saved", PcBackup.SaveWifi(_dir, Tool(0, "Wi-Fi/Home.xml", "Wi-Fi/Work.xml")).Message);
        _commands.Clear();

        Assert.Equal("2 Wi-Fi network(s) added", PcBackup.RestoreWifi(_dir, Tool(0)).Message);
        Assert.Contains($"netsh.exe wlan add profile filename=\"{Path.Combine(_dir, "Wi-Fi", "Home.xml")}\" user=all", _commands);
        Assert.Equal(2, _commands.Count);

        var error = Assert.Throws<InvalidOperationException>(() => PcBackup.RestoreWifi(_dir, Tool(1)));
        Assert.StartsWith("0 of 2", error.Message);
    }

    [Fact]
    public void Without_saved_networks_no_folder_is_left()
    {
        Assert.Throws<InvalidOperationException>(() => PcBackup.SaveWifi(_dir, Tool(1)));
        Assert.Empty(Directory.GetDirectories(_dir));
    }

    [Fact]
    public void Programs_are_listed_once_without_parts_of_others()
    {
        var registry = new FakeRegistry();
        void Add(RegistryHive hive, string key, string name, object value) => registry.Values[(hive, key, name)] = value;
        Add(RegistryHive.LocalMachine, $@"{Uninstall}\b", "DisplayName", "Beta");
        Add(RegistryHive.LocalMachine, $@"{Uninstall}\b", "DisplayVersion", "2.0");
        Add(RegistryHive.LocalMachine, $@"{Uninstall}\part", "DisplayName", "Part of Beta");
        Add(RegistryHive.LocalMachine, $@"{Uninstall}\part", "SystemComponent", 1);
        Add(RegistryHive.LocalMachine, $@"{Uninstall}\update", "DisplayName", "Update for Beta");
        Add(RegistryHive.LocalMachine, $@"{Uninstall}\update", "ParentKeyName", "b");
        Add(RegistryHive.LocalMachine, $@"{Uninstall}\nameless", "DisplayVersion", "1");
        Add(RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\b", "DisplayName", "Beta (2.0)");
        Add(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall\a", "DisplayName", "Alpha 1.5");
        Add(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall\a", "DisplayVersion", "1.5");

        Assert.Equal(["Alpha 1.5", "Beta (2.0)"], PcBackup.Programs(registry));

        Assert.Equal("3 program(s) listed, Restore can install 2 again", PcBackup.SavePrograms(_dir, registry, () => ["Store app"], _ => 2).Message);
        var text = File.ReadAllText(Path.Combine(_dir, "Programs.txt"));
        Assert.Contains("Beta (2.0)", text);
        Assert.Contains("Store app", text);

        // The programs are still saved if Windows does not list its apps.
        Assert.StartsWith("2 program(s) listed", PcBackup.SavePrograms(_dir, registry, () => throw new IOException("broken"), _ => 0).Message);
        Assert.Contains("Could not be read: broken", File.ReadAllText(Path.Combine(_dir, "Programs.txt")));

        // The same without winget, which older versions of Windows do not have.
        Assert.Equal("3 program(s) listed, but Restore cannot install them again (no winget)", PcBackup.SavePrograms(
            _dir, registry, () => ["Store app"], _ => throw new InvalidOperationException("no winget")).Message);
        Assert.Contains("Store app", File.ReadAllText(Path.Combine(_dir, "Programs.txt")));
    }

    [Fact]
    public void A_new_backup_never_goes_into_an_old_one()
    {
        var day = new DateTime(2026, 12, 30);
        var first = PcBackup.NewFolder(_dir, day);
        Assert.Equal("KASPAR backup 2026-12-30", Path.GetFileName(first));
        Directory.CreateDirectory(first);
        Assert.Equal("KASPAR backup 2026-12-30 (2)", Path.GetFileName(PcBackup.NewFolder(_dir, day)));
    }

    [Fact]
    public void A_backup_is_found_by_its_folder_or_the_one_above()
    {
        Assert.Null(PcBackup.Find(_dir));
        Assert.Null(PcBackup.Find(Path.Combine(_dir, "missing")));

        Create("KASPAR backup 2026-12-29/Programs.txt"); // nothing to put back
        Assert.Null(PcBackup.Find(_dir));

        Create("KASPAR backup 2026-12-30/Wi-Fi/Home.xml");
        var backup = Path.Combine(_dir, "KASPAR backup 2026-12-30");
        Assert.Equal(backup, PcBackup.Find(_dir));
        Assert.Equal(backup, PcBackup.Find(backup));
        Assert.Equal(["Wi-Fi networks and passwords"], PcBackup.ToRestore(backup).Select(p => p.Name));

        Create("KASPAR backup 2026-12-30/Drivers/a/a.inf");
        Assert.Equal(2, PcBackup.ToRestore(backup).Count);
    }

    /// <summary>Copying a backup to a USB stick gives its folder a new time, so only the name tells its age.</summary>
    [Fact]
    public void The_newest_backup_is_the_one_with_the_latest_name()
    {
        // Created in the wrong order, like by a copy.
        foreach (var name in new[] { "2026-12-30 (10)", "2026-12-30 (2)", "2026-12-30", "2026-11-01", "of my old PC" })
        {
            Create($"KASPAR backup {name}/Wi-Fi/Home.xml");
        }
        Assert.Equal("KASPAR backup 2026-12-30 (10)", Path.GetFileName(PcBackup.Find(_dir)));
    }

    [Fact]
    public void Programs_are_offered_after_the_rest_and_only_on_request()
    {
        Create("Wi-Fi/Home.xml");
        File.WriteAllText(Path.Combine(_dir, "winget.json"), WingetTests.Exported);
        var parts = PcBackup.ToRestore(_dir);
        Assert.Equal(["Wi-Fi networks and passwords", "Programs"], parts.Select(p => p.Name));
        Assert.Contains(" 3 program(s)", parts[1].Description);
        Assert.False(parts[1].Suggested);
    }

    private static readonly PowerPlanInfo Balanced = new(new Guid("381b4222-f694-41f0-9685-ff5bb260df2e"), "Balanced", IsActive: false);
    private static readonly PowerPlanInfo Gaming = new(new Guid("11111111-2222-3333-4444-555555555555"), "Gaming", IsActive: true);
    private static readonly PowerPlanInfo Quiet = new(new Guid("66666666-2222-3333-4444-555555555555"), "Quiet", IsActive: false);

    private string PlanFile(PowerPlanInfo plan) => Path.Combine(_dir, "Power plans", $"{plan.Guid}.pow");

    /// <summary>Stands in for powercfg.exe, which writes the plan to the file in quotes.</summary>
    private int Export(string tool, string arguments)
    {
        _commands.Add($"{tool} {arguments}");
        File.WriteAllText(arguments.Split('"')[1], "");
        return 0;
    }

    [Fact]
    public void Own_power_plans_are_saved_added_and_switched_to()
    {
        Assert.Equal("2 power plan(s) saved", PcBackup.SavePowerPlans(_dir, [Balanced, Gaming, Quiet], Export).Message);
        Assert.Equal([Gaming, Quiet], new[] { Gaming, Quiet }.Where(p => File.Exists(PlanFile(p))));
        Assert.Equal($"powercfg.exe /export \"{PlanFile(Gaming)}\" {Gaming.Guid}", _commands[0]);
        Assert.Equal(["Power plans"], PcBackup.ToRestore(_dir).Select(p => p.Name));
        _commands.Clear();

        var switched = new List<Guid>();
        var outcome = PcBackup.RestorePowerPlans(_dir, [Balanced with { IsActive = true }, Quiet], Tool(0), switched.Add);
        Assert.Equal("1 power plan(s) added, 1 already there, switched to the one that was in use", outcome.Message);
        Assert.Equal([$"powercfg.exe /import \"{PlanFile(Gaming)}\" {Gaming.Guid}"], _commands);
        Assert.Equal([Gaming.Guid], switched);

        // A second time there is nothing left to do.
        Assert.Equal("0 power plan(s) added, 2 already there", PcBackup.RestorePowerPlans(_dir, [Gaming, Quiet], Tool(0), switched.Add).Message);
        Assert.Single(switched);
    }

    [Fact]
    public void A_power_plan_that_Windows_refuses_is_an_error_and_not_switched_to()
    {
        PcBackup.SavePowerPlans(_dir, [Gaming], Export);
        var error = Assert.Throws<InvalidOperationException>(() => PcBackup.RestorePowerPlans(_dir, [Balanced], Tool(1), _ => Assert.Fail("switched")));
        Assert.Contains("1 not accepted", error.Message);
    }

    [Fact]
    public void Power_plans_that_cannot_be_saved_are_named_and_leave_no_folder()
    {
        var error = Assert.Throws<InvalidOperationException>(() => PcBackup.SavePowerPlans(_dir, [Balanced, Gaming], Tool(1)));
        Assert.Contains("Gaming", error.Message);
        Assert.Empty(Directory.GetDirectories(_dir));

        Assert.Contains("only has the power plans of Windows", PcBackup.SavePowerPlans(_dir, [Balanced], Tool(1)).Message);
        Assert.Empty(Directory.GetDirectories(_dir));
    }

    [Fact]
    public void A_file_that_is_not_named_after_a_power_plan_is_left_out()
    {
        Create("Power plans/x & calc.pow"); // without a quote, which Windows does not allow in a file name
        Assert.Empty(PcBackup.ToRestore(_dir));
    }

    [Fact]
    public void Tweaks_and_settings_of_the_tools_come_back_as_a_choice()
    {
        ScriptDefinition Script(string id, TweakState state, bool ofTool = false) => new()
        {
            Id = id, Name = id, Description = "", Tag = ScriptTag.Safe, IsToolSetting = ofTool,
            Apply = () => Assert.Fail("changed without asking"), Detect = _ => state,
        };
        var outcome = PcBackup.SaveProfile(
            _dir, [Script("tweak", TweakState.On), Script("off", TweakState.Off), Script("service-off-x", TweakState.On, ofTool: true)], new FakeRegistry());
        Assert.Equal("2 tweak(s) and setting(s) saved", outcome.Message);

        var part = Assert.Single(PcBackup.ToRestore(_dir));
        Assert.Equal(["tweak", "service-off-x"], part.Run(_dir, _ => { }).Profile?.Tweaks);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not JSON")]
    [InlineData("""{"format":"kaspar-profile","version":1,"tweaks":[]}""")]
    [InlineData("""{"format":"kaspar-profile","version":99,"tweaks":["darkmode"]}""")]
    public void A_profile_without_anything_to_turn_on_is_not_offered(string json)
    {
        File.WriteAllText(Path.Combine(_dir, "kaspar-profile.json"), json);
        Assert.Empty(PcBackup.ToRestore(_dir));
    }

    /// <summary>The backup saved only the tweaks at first, so what the tools changed was lost with the old Windows.</summary>
    [SystemFact]
    public void The_backup_holds_everything_a_profile_can_hold()
    {
        var registry = new FakeRegistry();
        registry.Values[(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\Fax", "Start")] = 4;
        PcBackup.ToSave(registry).Single(p => p.Name == "KASPAR tweaks and settings").Run(_dir, _ => { });
        Assert.Contains("service-off-fax", TweakProfile.Parse(File.ReadAllText(Path.Combine(_dir, "kaspar-profile.json"))).Tweaks!);
    }

    private static FeatureState Feature(string id, bool isOn) => new(OptionalFeatures.Known.Single(f => f.Id == id), isOn, false);

    private OriginalValueStore Originals => new(Path.Combine(_dir, "originals.json"));

    [Fact]
    public void Features_that_were_on_are_turned_on_again()
    {
        var saved = PcBackup.SaveFeatures(_dir,
            [Feature("NetFx3", true), Feature("VirtualMachinePlatform", true), Feature("Recall", true), Feature("TelnetClient", false), Feature("WindowsMediaPlayer", true)]);
        Assert.Equal("4 Windows feature(s) saved", saved.Message);
        Assert.Equal(["Windows features"], PcBackup.ToRestore(_dir).Where(p => p.Suggested).Select(p => p.Name));

        List<(string, bool)> changed = [];
        var outcome = PcBackup.RestoreFeatures(_dir,
            [Feature("NetFx3", false), Feature("VirtualMachinePlatform", false), Feature("TelnetClient", true), Feature("WindowsMediaPlayer", true)],
            Originals, (feature, on) =>
            {
                changed.Add((feature.Id, on));
                return feature.Id == "VirtualMachinePlatform";
            }, _ => { });

        Assert.Equal([("NetFx3", true), ("VirtualMachinePlatform", true)], changed);
        Assert.True(outcome.NeedsRestart);
        Assert.Equal("2 Windows feature(s) turned on, 1 already on, not part of this Windows: Recall", outcome.Message);
        // Undo in the window knows them.
        Assert.Equal(2, OptionalFeatures.Changed(Originals, () => [Feature("NetFx3", true), Feature("VirtualMachinePlatform", true)]).Count);
    }

    [Fact]
    public void A_feature_that_fails_does_not_stop_the_others_and_the_restart_is_still_named()
    {
        PcBackup.SaveFeatures(_dir, [Feature("NetFx3", true), Feature("VirtualMachinePlatform", true)]);
        var error = Assert.Throws<InvalidOperationException>(() => PcBackup.RestoreFeatures(_dir,
            [Feature("NetFx3", false), Feature("VirtualMachinePlatform", false)], Originals,
            (feature, _) => feature.Id == "NetFx3" ? throw new InvalidOperationException("no internet") : true, _ => { }));
        Assert.Equal("1 Windows feature(s) turned on, restart the PC to finish; could not turn on .NET Framework 3.5: no internet", error.Message);
    }

    /// <summary>The file can be changed by anyone who can write to the folder.</summary>
    [Fact]
    public void Unsafe_and_unknown_features_are_neither_saved_nor_restored()
    {
        var saved = PcBackup.SaveFeatures(_dir, [Feature("SMB1Protocol", true), Feature("MicrosoftWindowsPowerShellV2Root", true)]);
        Assert.Equal("0 Windows feature(s) saved, without SMB 1.0 and PowerShell 2.0, which are unsafe", saved.Message);
        Assert.Empty(Directory.GetFiles(_dir));

        File.WriteAllLines(Path.Combine(_dir, "Windows features.txt"), ["SMB1Protocol", "IIS-WebServer", "NetFx3 /Source:x", ""]);
        Assert.Contains("Turns on .NET Framework 3.5. ", Assert.Single(PcBackup.ToRestore(_dir)).Description);
    }

    private static FakeRegistry WithDrive(string letter, string path, object user, string provider = "Microsoft Windows Network")
    {
        var registry = new FakeRegistry();
        registry.Values[(RegistryHive.CurrentUser, $@"Network\{letter}", "RemotePath")] = path;
        registry.Values[(RegistryHive.CurrentUser, $@"Network\{letter}", "UserName")] = user;
        registry.Values[(RegistryHive.CurrentUser, $@"Network\{letter}", "ProviderName")] = provider;
        return registry;
    }

    [Fact]
    public void Network_drives_are_saved_and_added_again()
    {
        var old = WithDrive("z", @"\\nas\My files\sub", @"NAS\anna");
        old.Values[(RegistryHive.CurrentUser, @"Network\M", "RemotePath")] = @"\\192.168.1.5\music$";
        old.Values[(RegistryHive.CurrentUser, @"Network\M", "UserName")] = 0;
        Assert.Equal("2 network drive(s) saved", PcBackup.SaveNetworkDrives(_dir, old).Message);
        var part = Assert.Single(PcBackup.ToRestore(_dir));
        Assert.True(part.Suggested);
        // Shown before anything is added, so a path nobody knows can be noticed.
        Assert.Contains(@"M: (\\192.168.1.5\music$), Z: (\\nas\My files\sub)", part.Description);

        var registry = new FakeRegistry();
        Assert.StartsWith("2 network drive(s) added. Sign out", PcBackup.RestoreNetworkDrives(_dir, registry, [@"C:\"]).Message);
        Assert.Equal([new("M:", @"\\192.168.1.5\music$", ""), new("Z:", @"\\nas\My files\sub", @"NAS\anna")], NetworkDrives.Read(registry).Drives);
        Assert.Equal(0x20000, registry.Values[(RegistryHive.CurrentUser, @"Network\Z", "ProviderType")]);

        // A second time there is nothing left to do.
        Assert.Equal("0 network drive(s) added, 2 already there", PcBackup.RestoreNetworkDrives(_dir, registry, [@"C:\", @"Z:\"]).Message);
    }

    [Fact]
    public void A_letter_that_is_taken_is_named_and_left_alone()
    {
        PcBackup.SaveNetworkDrives(_dir, WithDrive("D", @"\\nas\files", ""));
        foreach (var (registry, used) in new[] { (new FakeRegistry(), @"D:\"), (WithDrive("D", @"\\other\files", ""), @"C:\") })
        {
            var before = registry.Values.Count;
            var error = Assert.Throws<InvalidOperationException>(() => PcBackup.RestoreNetworkDrives(_dir, registry, [used]));
            Assert.Equal(@"could not add \\nas\files, because D: is another drive now; 0 network drive(s) added", error.Message);
            Assert.Equal(before, registry.Values.Count);
        }
    }

    [Fact]
    public void A_drive_of_another_kind_is_not_saved_but_named()
    {
        var outcome = PcBackup.SaveNetworkDrives(_dir, WithDrive("W", @"\\example.com@SSL\DavWWWRoot", "", "Web Client Network"));
        Assert.Equal("0 network drive(s) saved, without W:, which KASPAR cannot add again", outcome.Message);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Theory]
    [InlineData("Z:\tC:\\Windows")]
    [InlineData("Z:\t\\\\server")]
    [InlineData("ZZ:\t\\\\server\\share")]
    [InlineData("..\t\\\\server\\share")]
    [InlineData("\\\\server\\share")]
    public void A_line_that_is_no_network_drive_is_left_out(string line)
    {
        File.WriteAllText(Path.Combine(_dir, "Network drives.txt"), line);
        Assert.Empty(PcBackup.ToRestore(_dir));
    }

    private static StartupApp Startup(string name, bool enabled, RegistryHive hive = RegistryHive.CurrentUser, string key = "Run") =>
        new(name, $"{name}.exe", enabled, hive, $@"Approved\{key}", name);

    private static StartupApp StartupTask(string path, bool enabled) =>
        new(StartupTasks.DisplayName(path), "a.exe", enabled, RegistryHive.LocalMachine, "", "") { TaskPath = path };

    [Fact]
    public void Startup_apps_that_were_off_are_turned_off_again()
    {
        var saved = PcBackup.SaveStartupApps(_dir,
        [
            Startup("Chat", false), Startup("Steam", true), Startup("Gone", false), Startup("Link.lnk", false, key: "StartupFolder"),
            Startup("Both", false), Startup("Both", true, RegistryHive.LocalMachine),
            StartupTask(@"\Cloud\Report-S-1-5-21-1-2-3-1001", false),
        ]);
        Assert.Equal("4 startup app(s) that are off saved", saved.Message);
        Assert.Equal(["Startup apps"], PcBackup.ToRestore(_dir).Where(p => p.Suggested).Select(p => p.Name));

        // On the new Windows the user has another id, and one program is installed for all accounts now.
        List<string> off = [];
        var outcome = PcBackup.RestoreStartupApps(_dir,
        [
            Startup("chat", true, RegistryHive.LocalMachine, "Run32"), Startup("Steam", true), Startup("Both", true),
            Startup("Link.lnk", false, key: "StartupFolder"), Startup("Report", true),
            StartupTask(@"\Cloud\Report-S-1-5-21-7-8-9-1002", true),
        ], app => off.Add(app.TaskPath ?? app.Name));

        Assert.Equal(["chat", @"\Cloud\Report-S-1-5-21-7-8-9-1002"], off);
        Assert.StartsWith("2 startup app(s) turned off, 1 already off, 1 not on this PC. ", outcome.Message);
    }

    [Fact]
    public void A_startup_app_that_cannot_be_turned_off_does_not_stop_the_others()
    {
        PcBackup.SaveStartupApps(_dir, [Startup("a", false), Startup("b", false)]);
        var error = Assert.Throws<InvalidOperationException>(() => PcBackup.RestoreStartupApps(_dir, [Startup("a", true), Startup("b", true)],
            app => { if (app.Name == "a") throw new InvalidOperationException("no luck"); }));
        Assert.Equal("could not turn off a: no luck; 1 startup app(s) turned off", error.Message);
    }

    [Fact]
    public void Without_a_startup_app_that_is_off_there_is_no_file()
    {
        PcBackup.SaveStartupApps(_dir, [Startup("a", true)]);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Passwords_are_only_saved_when_asked_for()
    {
        var secrets = PcBackup.ToSave(new FakeRegistry()).Where(p => !p.Suggested).Select(p => p.Name);
        Assert.Equal(["Wi-Fi networks and passwords", "BitLocker recovery keys"], secrets);
    }
}
