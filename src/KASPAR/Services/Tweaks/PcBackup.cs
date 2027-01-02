using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using KASPAR.Models;
using Microsoft.Win32;

namespace KASPAR.Services.Tweaks;

/// <summary>One thing the backup tool can save or put back.</summary>
/// <param name="Suggested">Ticked from the start.</param>
/// <param name="Run">
/// Gets the folder of the backup and something that shows a line of progress. Returns what it did, throws if it did not work.
/// </param>
internal sealed record BackupPart(string Name, string Description, bool Suggested, Func<string, Action<string>, BackupOutcome> Run);

/// <param name="Profile">Tweaks and settings the user can still look through and turn on, or null.</param>
internal sealed record BackupOutcome(string Message, bool NeedsRestart = false, TweakProfile? Profile = null);

/// <summary>
/// Saves what is tedious to find again after installing Windows anew, and puts it back.
/// Everything is a plain file that Windows can also read without KASPAR.
/// </summary>
internal static partial class PcBackup
{
    /// <summary>Runs a command line tool of Windows and returns its exit code.</summary>
    internal delegate int Runner(string tool, string arguments);

    private const string FolderName = "KASPAR backup";
    private const string DriversFolder = "Drivers";
    private const string WifiFolder = "Wi-Fi";
    private const string PowerPlansFolder = "Power plans";
    private const string ActivePlanFile = "active.txt";
    private const string FeaturesFile = "Windows features.txt";
    private const string NetworkDrivesFile = "Network drives.txt";
    private const string StartupFile = "Startup apps that are off.txt";
    private const string BlockedFile = "Programs that may not go online.txt";
    private const string ProgramsFile = "Programs.txt";
    private const string WingetFile = "winget.json";
    private const string RecoveryKeysFile = "BitLocker recovery keys.txt";
    private const string ProfileFile = "kaspar-profile.json";

    // Exit codes of pnputil.exe.
    private const int NothingToDo = 259; // ERROR_NO_MORE_ITEMS
    private const int RestartRequired = 3010;
    private const int RestartStarted = 1641;

    private static int RunTool(string tool, string arguments) => SystemCommand.Run(tool, arguments, TimeSpan.FromMinutes(30));

    /// <summary>What a new backup can hold.</summary>
    public static IReadOnlyList<BackupPart> ToSave(IRegistry registry) =>
    [
        new("Drivers", "All drivers that did not come with Windows. Can take a few minutes and some gigabytes", true,
            (folder, _) => SaveDrivers(folder, RunTool)),
        new("List of programs", "Restore can install the ones again that winget knows. The programs themselves are not saved", true,
            (folder, _) => SavePrograms(folder, registry, StoreApps, file => Winget.Export(file, Winget.FindTool(), RunTool).Count)),
        new("KASPAR tweaks and settings", "The tweaks that are on, services and app permissions that are off, and the DNS provider", true,
            (folder, _) => SaveProfile(folder, [.. ScriptCatalog.Categories.SelectMany(c => c.Scripts), .. ToolSettings.All], registry)),
        new("Power plans", "The ones that did not come with Windows, and which of them is in use", true,
            (folder, _) => SavePowerPlans(folder, PowerPlanManager.List(), RunTool)),
        new("Windows features", "Which optional parts are on, such as .NET Framework 3.5 or WSL. Unsafe ones are left out", true,
            (folder, _) => SaveFeatures(folder, OptionalFeatures.List())),
        new("Network drives", "Folders of a NAS or another PC that have a drive letter here. Without their passwords", true,
            (folder, _) => SaveNetworkDrives(folder, registry)),
        new("Startup apps", "Which programs do not start with Windows because they were turned off", true,
            (folder, _) => SaveStartupApps(folder, StartupApps.List())),
        new("Blocked programs", "Which programs may not go online because of Block Internet Access", true,
            (folder, _) => SaveBlocked(folder, BlockedPrograms.List(registry))),
        new("Wi-Fi networks and passwords", "Not encrypted: anyone who can open the folder can read the passwords", false,
            (folder, _) => SaveWifi(folder, RunTool)),
        new("BitLocker recovery keys", "Open encrypted drives if Windows asks for a key. Anyone who can open the folder can read them", false,
            (folder, _) => SaveRecoveryKeys(folder, Drives.Read().Volumes)),
    ];

    /// <summary>What can be put back from this folder; none if it is not a backup.</summary>
    public static IReadOnlyList<BackupPart> ToRestore(string folder)
    {
        var parts = new List<BackupPart>();
        if (HasFiles(Path.Combine(folder, DriversFolder), "*.inf"))
        {
            parts.Add(new("Drivers", "Windows only uses those that fit this PC and are better than what it has", true,
                (f, _) => RestoreDrivers(f, RunTool, () => Devices.Read().Count(d => d.NeedsDriver))));
        }
        if (HasFiles(Path.Combine(folder, WifiFolder), "*.xml"))
        {
            parts.Add(new("Wi-Fi networks and passwords", "Replaces saved networks of the same name", true,
                (f, _) => RestoreWifi(f, RunTool)));
        }
        if (PowerPlans(folder) is { Count: > 0 } plans)
        {
            parts.Add(new("Power plans", $"Adds {plans.Count} power plan(s) and switches to the one that was in use", true,
                (f, _) => RestorePowerPlans(f, PowerPlanManager.List(), RunTool, PowerPlanManager.Switch)));
        }
        if (SavedNetworkDrives(folder) is { Count: > 0 } drives)
        {
            parts.Add(new("Network drives", $"Adds {string.Join(", ", drives.Select(d => $"{d.Letter} ({d.Path})"))}", true,
                (f, _) => RestoreNetworkDrives(f, new SystemRegistry(), Environment.GetLogicalDrives())));
        }
        // After Wi-Fi, because both need the internet. The features first, because some programs need them.
        if (SavedFeatures(folder) is { Count: > 0 } features)
        {
            parts.Add(new("Windows features", $"Turns on {string.Join(", ", features.Select(f => f.Name))}. Some are downloaded from Microsoft", true,
                (f, log) => RestoreFeatures(f, OptionalFeatures.List(), OriginalValueStore.Default,
                    (feature, on) => OptionalFeatures.Set(feature, on, EveryTenth(log)), log)));
        }
        if (Winget.Read(Path.Combine(folder, WingetFile)) is { Count: > 0 } programs)
        {
            parts.Add(new("Programs", $"Downloads and installs the newest version of {programs.Count} program(s) with winget. Can take a long time", false,
                (_, log) => Winget.Install(programs, Winget.FindTool(), RunTool, log)));
        }
        // After the programs, because each of them adds itself when it is installed.
        if (SavedStartupApps(folder) is { Count: > 0 } startup)
        {
            parts.Add(new("Startup apps", $"Turns off again up to {startup.Count} program(s) that start with Windows. Install your programs first", true,
                (f, _) => RestoreStartupApps(f, StartupApps.List(), app => StartupApps.SetEnabled(app, false))));
        }
        if (SavedBlocked(folder) is { Count: > 0 } blocked)
        {
            parts.Add(new("Blocked programs", $"Keeps {string.Join(", ", blocked.Select(BlockedPrograms.NameOf))} from going online", true,
                (f, _) => RestoreBlocked(f, path => BlockedPrograms.Block(path, new SystemRegistry(), RunTool), File.Exists)));
        }
        if (ReadProfile(folder) is { } profile)
        {
            parts.Add(new("KASPAR tweaks and settings", $"{profile.Tweaks!.Count} in the backup. You choose from them after the rest is restored", true,
                (_, _) => new BackupOutcome($"{profile.Tweaks.Count} tweak(s) and setting(s) found", Profile: profile)));
        }
        return parts;
    }

    // ─── Folders ────────────────────────────────────────────────────────────

    /// <summary>A folder that does not exist yet, so a backup never mixes with an earlier one.</summary>
    internal static string NewFolder(string parent, DateTime now)
    {
        var name = $"{FolderName} {now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        var folder = Path.Combine(parent, name);
        for (var i = 2; Directory.Exists(folder); i++)
        {
            folder = Path.Combine(parent, $"{name} ({i})");
        }
        return folder;
    }

    /// <summary>
    /// The backup the user means: the folder itself, or else the newest one directly inside it. Null if there is none.
    /// </summary>
    internal static string? Find(string folder)
    {
        try
        {
            if (ToRestore(folder).Count > 0)
            {
                return folder;
            }
            return !Directory.Exists(folder) ? null : new DirectoryInfo(folder).EnumerateDirectories(FolderName + "*")
                .OrderByDescending(d => Age(d.Name))
                .ThenByDescending(d => d.CreationTimeUtc)
                .Select(d => d.FullName)
                .FirstOrDefault(f => ToRestore(f).Count > 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The day in the name of a backup, and its number on that day. The times of the folder say nothing: they are new after
    /// it was copied to a USB stick. A name the user changed counts as the oldest.
    /// </summary>
    private static (string Day, int Number) Age(string name) =>
        NameOfBackup().Match(name) is { Success: true } match
            ? (match.Groups[1].Value, int.TryParse(match.Groups[2].Value, out var number) ? number : 1)
            : ("", 0);

    [GeneratedRegex($@"^{FolderName} ([0-9]{{4}}-[0-9]{{2}}-[0-9]{{2}})(?: \(([0-9]+)\))?$")]
    private static partial Regex NameOfBackup();

    /// <summary>Installing Windows again usually erases this drive.</summary>
    public static bool IsOnWindowsDrive(string folder) => string.Equals(
        Path.GetPathRoot(folder), Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase);

    private static bool HasFiles(string folder, string pattern) => Count(folder, pattern) > 0;

    private static int Count(string folder, string pattern) =>
        Directory.Exists(folder) ? Directory.EnumerateFiles(folder, pattern, SearchOption.AllDirectories).Count() : 0;

    // ─── Drivers ────────────────────────────────────────────────────────────

    internal static BackupOutcome SaveDrivers(string folder, Runner run)
    {
        var target = Directory.CreateDirectory(Path.Combine(folder, DriversFolder)).FullName;
        var code = run("pnputil.exe", $"/export-driver * \"{target}\"");
        var saved = Count(target, "*.inf");
        if (code != 0 && !(code == NothingToDo && saved == 0))
        {
            throw new InvalidOperationException($"Windows could not save all drivers (error {code}), {saved} were saved");
        }
        if (saved == 0)
        {
            Directory.Delete(target, recursive: true);
            return new BackupOutcome("this PC only uses drivers that come with Windows");
        }
        return new BackupOutcome($"{saved} driver(s) saved");
    }

    /// <param name="countWithoutDriver">How many devices have no driver now.</param>
    internal static BackupOutcome RestoreDrivers(string folder, Runner run, Func<int> countWithoutDriver)
    {
        // Windows checks the signature of each driver itself.
        var code = run("pnputil.exe", $"/add-driver \"{Path.Combine(folder, DriversFolder, "*.inf")}\" /subdirs /install");
        return code switch
        {
            0 => new BackupOutcome("drivers added" + StillWithoutDriver(countWithoutDriver)),
            NothingToDo => new BackupOutcome("Windows found none that is better than what this PC has" + StillWithoutDriver(countWithoutDriver)),
            // Too early to count: some devices only get their driver in the restart.
            RestartRequired or RestartStarted => new BackupOutcome("drivers added", NeedsRestart: true),
            _ => throw new InvalidOperationException($"Windows did not accept all drivers (error {code})"),
        };
    }

    private static string StillWithoutDriver(Func<int> count)
    {
        try
        {
            return count() is > 0 and var devices ? $", {devices} device(s) still have none. Device Problems shows them" : "";
        }
        catch (InvalidOperationException)
        {
            return ""; // the drivers were added all the same
        }
    }

    // ─── Wi-Fi ──────────────────────────────────────────────────────────────

    internal static BackupOutcome SaveWifi(string folder, Runner run)
    {
        var target = Directory.CreateDirectory(Path.Combine(folder, WifiFolder)).FullName;
        var code = run("netsh.exe", $"wlan export profile key=clear folder=\"{target}\"");
        var saved = Count(target, "*.xml");
        if (saved == 0)
        {
            Directory.Delete(target, recursive: true);
            // Also an error on a PC without Wi-Fi, and the exit code does not tell the two apart.
            throw new InvalidOperationException("Windows found no saved Wi-Fi networks");
        }
        return code == 0
            ? new BackupOutcome($"{saved} Wi-Fi network(s) saved")
            : throw new InvalidOperationException($"Windows could not save all Wi-Fi networks (error {code}), {saved} were saved");
    }

    internal static BackupOutcome RestoreWifi(string folder, Runner run)
    {
        var files = Directory.GetFiles(Path.Combine(folder, WifiFolder), "*.xml", SearchOption.AllDirectories);
        var added = files.Count(f => run("netsh.exe", $"wlan add profile filename=\"{f}\" user=all") == 0);
        return added == files.Length
            ? new BackupOutcome($"{added} Wi-Fi network(s) added")
            : throw new InvalidOperationException($"{added} of {files.Length} Wi-Fi networks were added. Is Wi-Fi turned on?");
    }

    // ─── Power plans ────────────────────────────────────────────────────────

    /// <summary>The files are named after the ids of the plans, so a plan that is still there is not added twice.</summary>
    internal static BackupOutcome SavePowerPlans(string folder, IReadOnlyList<PowerPlanInfo> plans, Runner run)
    {
        var own = plans.Where(p => !PowerPlanManager.IsBuiltIn(p.Guid)).ToList();
        if (own.Count == 0)
        {
            return new BackupOutcome("this PC only has the power plans of Windows");
        }
        var target = Directory.CreateDirectory(Path.Combine(folder, PowerPlansFolder)).FullName;
        var failed = own.Where(p => run("powercfg.exe", $"/export \"{Path.Combine(target, $"{p.Guid}.pow")}\" {p.Guid}") != 0).ToList();
        foreach (var active in own.Except(failed).Where(p => p.IsActive))
        {
            File.WriteAllText(Path.Combine(target, ActivePlanFile), active.Guid.ToString());
        }
        if (failed.Count == own.Count)
        {
            Directory.Delete(target, recursive: true);
        }
        return failed.Count == 0
            ? new BackupOutcome($"{own.Count} power plan(s) saved")
            : throw new InvalidOperationException(
                $"Windows could not save {string.Join(", ", failed.Select(p => p.Name))}; {own.Count - failed.Count} power plan(s) were saved");
    }

    /// <summary>The ids become part of a command line, so a file with any other name is left out.</summary>
    private static IReadOnlyList<Guid> PowerPlans(string folder)
    {
        var source = Path.Combine(folder, PowerPlansFolder);
        return !Directory.Exists(source) ? [] : Directory.EnumerateFiles(source, "*.pow")
            .Select(f => Guid.TryParseExact(Path.GetFileNameWithoutExtension(f), "D", out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty).ToList();
    }

    /// <param name="activate">Makes a plan active and remembers the one from before, so it can be undone.</param>
    internal static BackupOutcome RestorePowerPlans(
        string folder, IReadOnlyList<PowerPlanInfo> present, Runner run, Action<Guid> activate)
    {
        var source = Path.Combine(folder, PowerPlansFolder);
        var saved = PowerPlans(folder);
        // Windows refuses an id it has already, and the plan on this PC may have been changed since.
        var missing = saved.Except(present.Select(p => p.Guid)).ToList();
        var failed = missing.Where(id => run("powercfg.exe", $"/import \"{Path.Combine(source, $"{id}.pow")}\" {id}") != 0).ToList();

        var file = Path.Combine(source, ActivePlanFile);
        _ = Guid.TryParse(File.Exists(file) ? File.ReadAllText(file) : null, out var active);
        var switched = saved.Except(failed).Contains(active) && !present.Any(p => p.IsActive && p.Guid == active);
        if (switched)
        {
            activate(active);
        }

        var added = missing.Count - failed.Count;
        var done = $"{added} power plan(s) added" + (saved.Count > missing.Count ? $", {saved.Count - missing.Count} already there" : "")
            + (switched ? ", switched to the one that was in use" : "");
        return failed.Count == 0
            ? new BackupOutcome(done)
            : throw new InvalidOperationException($"{done}, {failed.Count} not accepted by Windows");
    }

    // ─── Windows features ───────────────────────────────────────────────────

    /// <summary>One line for each feature that is on, with the name DISM uses first.</summary>
    internal static BackupOutcome SaveFeatures(string folder, IReadOnlyList<FeatureState> features)
    {
        var on = features.Where(f => f.IsOn).Select(f => f.Feature).ToList();
        var saved = on.Where(f => !f.IsUnsafe).ToList();
        if (saved.Count > 0)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllLines(Path.Combine(folder, FeaturesFile), saved.Select(f => $"{f.Id,-40} {f.Name}"));
        }
        var left = on.Except(saved).Select(f => f.Name).ToList();
        return new BackupOutcome($"{saved.Count} Windows feature(s) saved"
            + (left.Count > 0 ? $", without {string.Join(" and ", left)}, which {(left.Count == 1 ? "is" : "are")} unsafe" : ""));
    }

    /// <summary>Only the features KASPAR knows, because their ids become part of a command line.</summary>
    private static IReadOnlyList<OptionalFeature> SavedFeatures(string folder)
    {
        var ids = ReadLines(Path.Combine(folder, FeaturesFile)).Select(line => line.Split(' ')[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return OptionalFeatures.Known.Where(f => !f.IsUnsafe && ids.Contains(f.Id)).ToList();
    }

    /// <summary>Only turns features on. One that is on here but was not in the backup may be new in this Windows.</summary>
    internal static BackupOutcome RestoreFeatures(
        string folder, IReadOnlyList<FeatureState> present, OriginalValueStore originals, Func<OptionalFeature, bool, bool> set, Action<string> log)
    {
        int added = 0, alreadyOn = 0;
        List<string> missing = [], failed = [];
        var needsRestart = false;
        foreach (var feature in SavedFeatures(folder))
        {
            if (present.FirstOrDefault(p => p.Feature == feature) is not { } state)
            {
                missing.Add(feature.Name);
                continue;
            }
            if (state.IsOn)
            {
                alreadyOn++;
                continue;
            }
            log($"Turning on: {feature.Name}...");
            try
            {
                needsRestart |= OptionalFeatures.Set(state, true, originals, set);
                added++;
            }
            catch (Exception ex)
            {
                failed.Add($"{feature.Name}: {ex.Message}");
            }
        }
        var done = $"{added} Windows feature(s) turned on" + (alreadyOn > 0 ? $", {alreadyOn} already on" : "")
            + (missing.Count > 0 ? $", not part of this Windows: {string.Join(", ", missing)}" : "");
        return failed.Count == 0
            ? new BackupOutcome(done, needsRestart)
            : throw new InvalidOperationException(
                $"{done}{(needsRestart ? ", restart the PC to finish" : "")}; could not turn on {string.Join("; ", failed)}");
    }

    /// <summary>The tools report every tenth of a percent, and the output may go to a file.</summary>
    internal static Action<int> EveryTenth(Action<string> log)
    {
        var shown = 0;
        return percent =>
        {
            if (percent / 10 > shown / 10)
            {
                shown = percent;
                log($"{percent}%");
            }
        };
    }

    // ─── Network drives ─────────────────────────────────────────────────────

    internal static BackupOutcome SaveNetworkDrives(string folder, IRegistry registry)
    {
        var (drives, others) = NetworkDrives.Read(registry);
        if (drives.Count > 0)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllLines(Path.Combine(folder, NetworkDrivesFile), drives.Select(NetworkDrives.Format));
        }
        return new BackupOutcome($"{drives.Count} network drive(s) saved"
            + (others.Count > 0 ? $", without {string.Join(", ", others)}, which KASPAR cannot add again" : ""));
    }

    private static IReadOnlyList<NetworkDrive> SavedNetworkDrives(string folder) =>
        ReadLines(Path.Combine(folder, NetworkDrivesFile)).Select(NetworkDrives.Parse).OfType<NetworkDrive>().DistinctBy(d => d.Letter).ToList();

    /// <param name="used">The drives of this PC, like C:\</param>
    internal static BackupOutcome RestoreNetworkDrives(string folder, IRegistry registry, IReadOnlyList<string> used)
    {
        var (present, others) = NetworkDrives.Read(registry);
        int added = 0, alreadyThere = 0;
        List<string> failed = [];
        foreach (var drive in SavedNetworkDrives(folder))
        {
            if (present.Any(p => p.Letter == drive.Letter && p.Path.Equals(drive.Path, StringComparison.OrdinalIgnoreCase)))
            {
                alreadyThere++;
            }
            else if (others.Concat(present.Select(p => p.Letter)).Concat(used.Select(u => u.TrimEnd('\\')))
                .Contains(drive.Letter, StringComparer.OrdinalIgnoreCase))
            {
                failed.Add($"{drive.Path}, because {drive.Letter} is another drive now");
            }
            else
            {
                NetworkDrives.Add(registry, drive);
                added++;
            }
        }
        var done = $"{added} network drive(s) added" + (alreadyThere > 0 ? $", {alreadyThere} already there" : "")
            + (added > 0 ? ". Sign out and in again to see them. Windows may ask for the password when you open one" : "");
        return failed.Count == 0
            ? new BackupOutcome(done)
            : throw new InvalidOperationException($"could not add {string.Join("; ", failed)}; {done}");
    }

    // ─── Startup apps ───────────────────────────────────────────────────────

    /// <summary>One line for each program that is off. The ones that are on turn themselves on again when they are installed.</summary>
    internal static BackupOutcome SaveStartupApps(string folder, IReadOnlyList<StartupApp> apps)
    {
        // Two entries can share a name, for example one for all accounts. If one of them is on, the name says nothing.
        var off = apps.GroupBy(StartupApps.LastingId, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.All(a => !a.Enabled) && !g.Key.Any(char.IsControl))
            .Select(g => g.Key).ToList();
        if (off.Count > 0)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllLines(Path.Combine(folder, StartupFile), off);
        }
        return new BackupOutcome($"{off.Count} startup app(s) that are off saved");
    }

    private static IReadOnlyList<string> SavedStartupApps(string folder) =>
        ReadLines(Path.Combine(folder, StartupFile)).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Only turns programs off that this PC has, so nothing from the file ends up in a command line.</summary>
    internal static BackupOutcome RestoreStartupApps(string folder, IReadOnlyList<StartupApp> present, Action<StartupApp> turnOff)
    {
        var saved = SavedStartupApps(folder);
        int changed = 0, alreadyOff = 0;
        List<string> failed = [];
        foreach (var app in present.Where(a => saved.Contains(StartupApps.LastingId(a), StringComparer.OrdinalIgnoreCase)))
        {
            if (!app.Enabled)
            {
                alreadyOff++;
                continue;
            }
            try
            {
                turnOff(app);
                changed++;
            }
            catch (Exception ex)
            {
                failed.Add($"{app.Name}: {ex.Message}");
            }
        }
        var missing = saved.Except(present.Select(StartupApps.LastingId), StringComparer.OrdinalIgnoreCase).Count();
        var done = $"{changed} startup app(s) turned off" + (alreadyOff > 0 ? $", {alreadyOff} already off" : "")
            + (missing > 0 ? $", {missing} not on this PC. Restore them once more when your programs are installed" : "");
        return failed.Count == 0
            ? new BackupOutcome(done)
            : throw new InvalidOperationException($"could not turn off {string.Join("; ", failed)}; {done}");
    }

    // ─── Blocked programs ───────────────────────────────────────────────────

    /// <summary>One line with the path of each.</summary>
    internal static BackupOutcome SaveBlocked(string folder, IReadOnlyList<BlockedProgram> programs)
    {
        var blocked = programs.Where(p => p.IsActive).Select(p => p.Path).ToList();
        if (blocked.Count > 0)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllLines(Path.Combine(folder, BlockedFile), blocked);
        }
        return new BackupOutcome($"{blocked.Count} blocked program(s) saved");
    }

    /// <summary>Without lines KASPAR would not block, because the paths become part of a command line.</summary>
    private static IReadOnlyList<string> SavedBlocked(string folder) =>
        ReadLines(Path.Combine(folder, BlockedFile)).Where(l => BlockedPrograms.Refusal(l) is null)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <param name="block">Returns false if the program is blocked already.</param>
    internal static BackupOutcome RestoreBlocked(string folder, Func<string, bool> block, Func<string, bool> exists)
    {
        int added = 0, missing = 0, alreadyBlocked = 0;
        List<string> failed = [];
        foreach (var path in SavedBlocked(folder))
        {
            try
            {
                if (block(path))
                {
                    added++;
                }
                else
                {
                    alreadyBlocked++;
                }
                missing += exists(path) ? 0 : 1;
            }
            catch (Exception ex)
            {
                failed.Add($"{BlockedPrograms.NameOf(path)}: {ex.Message}");
            }
        }
        var done = $"{added} program(s) blocked" + (alreadyBlocked > 0 ? $", {alreadyBlocked} already blocked" : "")
            + (missing > 0 ? $". {missing} of them are not installed yet and stay blocked if they are installed in the same folder again" : "");
        return failed.Count == 0
            ? new BackupOutcome(done)
            : throw new InvalidOperationException($"could not block {string.Join("; ", failed)}; {done}");
    }

    /// <summary>None if there is no such file or it cannot be read.</summary>
    private static string[] ReadLines(string file)
    {
        try
        {
            return File.ReadAllLines(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // ─── BitLocker ──────────────────────────────────────────────────────────

    /// <summary>Not for Restore: Windows asks for a key itself, and the user types it in.</summary>
    internal static BackupOutcome SaveRecoveryKeys(string folder, IReadOnlyList<EncryptedVolume>? volumes)
    {
        if (volumes is null)
        {
            throw new InvalidOperationException("Windows did not say whether the drives are encrypted");
        }
        if (Drives.KeysToText(volumes, DateTime.Now) is { } text)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, RecoveryKeysFile), text);
        }
        var saved = volumes.Sum(v => v.UsableKeys.Count);
        // Somebody who relies on this file has to know which drive it does not open.
        var missing = volumes.Where(v => v.NeedsKey && v.UsableKeys.Count == 0)
            .Select(v => $"{v.Name} {(v.IsLocked ? "is locked" : "has no recovery key")}").ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException($"{string.Join(", ", missing)}; {saved} recovery key(s) were saved");
        }
        return new BackupOutcome(saved == 0 ? "no drive needs a recovery key" : $"{saved} recovery key(s) saved");
    }

    // ─── Lists ──────────────────────────────────────────────────────────────

    /// <param name="scripts">Everything a profile can hold.</param>
    internal static BackupOutcome SaveProfile(string folder, IReadOnlyList<ScriptDefinition> scripts, IRegistryReader registry)
    {
        var profile = TweakProfile.FromCurrentState(scripts, registry);
        if (profile.Tweaks!.Count == 0)
        {
            return new BackupOutcome("no tweaks or settings of KASPAR are on");
        }
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, ProfileFile), profile.ToJson());
        return new BackupOutcome($"{profile.Tweaks.Count} tweak(s) and setting(s) saved");
    }

    /// <summary>Null if there is none, or nothing in it that this version can read.</summary>
    private static TweakProfile? ReadProfile(string folder)
    {
        try
        {
            return TweakProfile.Parse(File.ReadAllText(Path.Combine(folder, ProfileFile))) is { Tweaks.Count: > 0 } profile ? profile : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }

    /// <param name="saveForWinget">Writes the file for <see cref="Winget.Install"/> and returns how many programs are in it.</param>
    internal static BackupOutcome SavePrograms(
        string folder, IRegistry registry, Func<IReadOnlyList<string>> storeApps, Func<string, int> saveForWinget)
    {
        var programs = Programs(registry);
        IReadOnlyList<string> apps;
        string? problem = null;
        try
        {
            apps = storeApps();
        }
        catch (Exception ex)
        {
            // The programs are the more important half.
            apps = [];
            problem = $"Could not be read: {ex.Message}";
        }

        var text = new StringBuilder().AppendLine("Programs").AppendLine("--------");
        foreach (var program in programs)
        {
            text.AppendLine(program);
        }
        text.AppendLine().AppendLine("Apps from the Microsoft Store or that came with Windows")
            .AppendLine("-------------------------------------------------------");
        foreach (var app in problem is null ? apps : [problem])
        {
            text.AppendLine(app);
        }
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, ProgramsFile), text.ToString());
        var listed = $"{programs.Count + apps.Count} program(s) listed";
        try
        {
            return new BackupOutcome($"{listed}, Restore can install {saveForWinget(Path.Combine(folder, WingetFile))} again");
        }
        catch (Exception ex)
        {
            // The list to read is saved, and older versions of Windows come without winget.
            return new BackupOutcome($"{listed}, but Restore cannot install them again ({ex.Message})");
        }
    }

    /// <summary>The programs that Settings lists too, each with its version.</summary>
    internal static IReadOnlyList<string> Programs(IRegistry registry)
    {
        const string uninstall = @"Microsoft\Windows\CurrentVersion\Uninstall";
        (RegistryHive Hive, string Path)[] lists =
        [
            (RegistryHive.LocalMachine, $@"SOFTWARE\{uninstall}"),
            (RegistryHive.LocalMachine, $@"SOFTWARE\WOW6432Node\{uninstall}"), // 32-bit programs
            (RegistryHive.CurrentUser, $@"Software\{uninstall}"),
        ];
        var found = new SortedSet<string>(StringComparer.CurrentCultureIgnoreCase);
        foreach (var (hive, path) in lists)
        {
            foreach (var key in registry.SubKeyNames(hive, path))
            {
                string? Text(string name) => (registry.ReadValue(hive, $@"{path}\{key}", name) as string)?.Trim();

                // Parts and updates of other programs; Windows hides them as well.
                var isHidden = registry.ReadValue(hive, $@"{path}\{key}", "SystemComponent") is 1
                    || Text("ParentKeyName") is { Length: > 0 };
                if (isHidden || Text("DisplayName") is not { Length: > 0 } name)
                {
                    continue;
                }
                var version = Text("DisplayVersion");
                found.Add(string.IsNullOrEmpty(version) || name.Contains(version) ? name : $"{name} ({version})");
            }
        }
        return found.ToList();
    }

    private static IReadOnlyList<string> StoreApps() =>
        // Without the SID, Windows would list those of the account KASPAR runs as.
        SignedInUser.Other is { Sid: null } other
            ? throw new InvalidOperationException($"KASPAR cannot look up the account {other.Name}.")
            : AppPackages.ListAsync().GetAwaiter().GetResult()
                .Select(a => a.Name).Order(StringComparer.CurrentCultureIgnoreCase).ToList();
}
