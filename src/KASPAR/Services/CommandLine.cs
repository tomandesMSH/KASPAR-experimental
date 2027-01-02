using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using KASPAR.Models;
using KASPAR.Services.Tweaks;

namespace KASPAR.Services;

/// <summary>
/// Turns the tweaks of a profile on or off, makes and restores backups, checks the security and the condition,
/// looks why the PC is slow or the internet or Windows Update does not work, finds and closes the programs that use a file,
/// repairs common problems, deletes leftover files, updates programs,
/// uninstalls apps, turns Windows features and startup apps on or off, keeps programs from going online, pauses Windows Update and uninstalls updates without a window,
/// for scripts that set up or look after a PC.
/// A profile holds known ids only, so this can do nothing the window could not do.
/// </summary>
internal sealed class CommandLine(
    IReadOnlyList<ScriptDefinition> scripts, IRegistry registry, int windowsBuild, TextWriter output,
    Func<AppliedTweakStore> applied, Func<HistoryStore> history, Func<OriginalValueStore> originals, Func<string?> findObstacle,
    Func<IReadOnlyList<ScriptDefinition>> findToolChanges, IReadOnlyList<ScriptDefinition> toolSettings,
    Func<IReadOnlyList<BackupPart>> partsToSave, Func<string, IReadOnlyList<BackupPart>> partsToRestore,
    Func<IReadOnlyList<SecurityPart>> checkSecurity,
    Func<IReadOnlyList<CleanupArea>> cleanupAreas, Func<IReadOnlyList<ProgramUpdate>> findUpdates, Func<ProgramUpdate, bool> update,
    Func<IReadOnlyList<SecurityPart>> checkHealth, IReadOnlyList<Repair> repairs,
    Func<IReadOnlyList<AppPackage>> findApps, Action<AppPackage, bool> uninstall,
    Func<IReadOnlyList<FeatureState>> findFeatures, Func<OptionalFeature, bool, Action<int>, bool> setFeature,
    Func<IReadOnlyList<StartupApp>> findStartupApps, Action<StartupApp, bool> setStartupApp,
    Func<ConnectionReport> checkConnection, Func<SlowPcReport> checkSpeed,
    Func<UpdateReport> checkUpdates, Func<InstalledUpdate, Action<int>, bool> uninstallUpdate,
    Func<string, FilesInUseReport> findFileUsers, Func<FileUser, bool> endFileUser,
    Func<string, (string Path, bool Changed)> blockProgram, Action<string> allowProgram,
    Func<IReadOnlyList<ConnectedProgram>> findConnected)
{
    /// <summary>Exit codes. A tweak that this PC does not have is no failure, so one profile fits different PCs.</summary>
    public const int Done = 0, SomeFailed = 1, NotStarted = 2;

    private const string Usage = """
        KASPAR.exe                       Opens the window
        KASPAR.exe --apply <profile>     Turns on the tweaks of a profile
        KASPAR.exe --revert <profile>    Turns off the tweaks of a profile
        KASPAR.exe --reapply             Turns on again what Windows turned off, for example in an update, and
                                         turns off the services and telemetry tasks that it turned on again
        KASPAR.exe --revert-all          Turns off the tweaks that were turned on with KASPAR, and puts back
                                         services, DNS servers, region, update pause, Windows version lock,
                                         power plan, wake settings, Windows features, startup apps, blocked
                                         programs, app permissions and right-click menu items
        KASPAR.exe --export <file>       Saves the tweaks that are on as a profile, with the services and
                                         app permissions that are off and the DNS provider
        KASPAR.exe --backup <folder>     Saves what Back Up for Reinstall ticks from the start in a new folder
                                         in this one. With --all after it also the Wi-Fi passwords and
                                         BitLocker recovery keys, which everybody can read there
        KASPAR.exe --restore <folder>    Puts back the backup in this folder, or else the newest one directly
                                         inside it, and turns on the tweaks and settings in it. With --all
                                         after it also installs the programs. Only use a backup of your own
        KASPAR.exe --check               Shows what Security Check finds and changes nothing. The exit code is 1
                                         if there is a problem or something could not be checked
        KASPAR.exe --health              Shows the condition of the drives and the battery, the free space, the
                                         encryption, devices without a driver or with an error and recent
                                         crashes, and changes nothing. The exit code is 1 if there is a problem
                                         or something could not be checked
        KASPAR.exe --slow                Measures for five seconds what makes the PC slow right now: programs, the
                                         processor, the memory, the Windows drive or drivers, and changes
                                         nothing. The exit code is 1 if there is a problem or something could
                                         not be checked
        KASPAR.exe --connection          Shows where the way to the internet ends or loses data: at the adapter,
                                         the router, the provider, the DNS servers or a proxy, and changes
                                         nothing. The exit code is 1 if there is a problem
        KASPAR.exe --in-use <path>       Shows which programs and services use a file, a folder with everything in
                                         it, or a drive such as E:, and changes nothing. The exit code is 1 if
                                         something uses it. With --end after it closes the programs, and ends
                                         those that stay open, so what is not saved there is lost
        KASPAR.exe --fix <problem> ...   Runs repairs of Fix Problems one after another. Without a problem it
                                         lists the ones it knows
        KASPAR.exe --clean               Deletes what Free Up Space ticks from the start: temporary files and old
                                         update downloads. With --all after it also the browser and graphics
                                         caches, the crash reports and everything in the Recycle Bin
        KASPAR.exe --update-programs     Updates the programs that Update Programs ticks from the start. An open
                                         program may be closed for it. With --all after it also the ones that
                                         usually update themselves
        KASPAR.exe --uninstall-apps      Lists the apps that can be uninstalled, and changes nothing
        KASPAR.exe --uninstall-apps <app> ...
                                         Uninstalls these apps with their settings and data. Apps that are not
                                         installed are skipped. often-removed stands for all apps that the list
                                         marks that way. With --everyone after it for all accounts of this PC
                                         and for new ones, but only the apps that this account has too
        KASPAR.exe --features            Lists the Windows features this PC has, such as WSL or .NET Framework 3.5,
                                         with their state, and changes nothing. Needs administrator rights too
        KASPAR.exe --features on <feature> ...
                                         Turns these on. Some are downloaded from Microsoft
        KASPAR.exe --features off <feature> ...
                                         Turns these off
        KASPAR.exe --startup             Lists the programs that start with Windows, with their state, and changes
                                         nothing. Without administrator rights scheduled tasks can be missing
        KASPAR.exe --startup off <name> ...
                                         These no longer start with Windows. Put a name with spaces in quotes.
                                         Names that are not in the list are skipped
        KASPAR.exe --startup on <name> ...
                                         These start with Windows again
        KASPAR.exe --internet            Lists the programs that were blocked with KASPAR and the ones that are
                                         connected right now, and changes nothing
        KASPAR.exe --internet block <program> ...
                                         Keeps these from going online, with rules in Windows Firewall. Each is
                                         the path of an .exe file. Not for parts of Windows and Store apps
        KASPAR.exe --internet allow <program> ...
                                         These can go online again. The name alone, such as game.exe, is enough.
                                         Programs that are not blocked are skipped
        KASPAR.exe --updates             Shows whether Windows Update is paused and whether Windows stays on a
                                         version, and changes nothing
        KASPAR.exe --updates pause <days>
                                         Pauses Windows Update, security fixes too, for up to 92 days
        KASPAR.exe --updates resume      Ends the pause
        KASPAR.exe --updates stay        Keeps Windows on the installed version, such as 24H2. Monthly updates
                                         still come. Windows Home may ignore it
        KASPAR.exe --updates move-on     Lets Windows move to newer versions again
        KASPAR.exe --updates check       Shows why updates fail or do not come and lists the installed ones, and
                                         changes nothing. The exit code is 1 if there is a problem or something
                                         could not be checked. Needs administrator rights for the list
        KASPAR.exe --updates uninstall <update>
                                         Uninstalls an update from that list, such as KB5044033 or 26100.2033.
                                         Its security fixes are gone too, and Windows installs it again unless
                                         updates are paused
        KASPAR.exe --list                Lists all tweaks with their state

        <profile> is a file from Export Profile, or the name of a preset:
        """;

    private static readonly string[] Commands =
    [
        "--apply", "--revert", "--revert-all", "--reapply", "--export", "--backup", "--restore", "--check",
        "--health", "--slow", "--connection", "--in-use", "--fix", "--clean", "--update-programs", "--uninstall-apps", "--features", "--startup", "--internet",
        "--updates", "--list", "--help",
    ];

    private const string All = "--all", Everyone = "--everyone", End = "--end", OftenRemoved = "often-removed";

    /// <summary>Three months, the longest pause the window offers. The help names it too.</summary>
    internal const int MaxPauseDays = 92;

    /// <summary>Windows itself offers no longer pause.</summary>
    private const int UsualPauseDays = 35;

    // The names of the tools in the window, for the history.
    private const string BackupTool = "Back Up for Reinstall", CleanupTool = "Free Up Space", UpdateTool = "Update Programs",
        RepairTool = "Fix Problems", AppsTool = "Uninstall Apps", UpdatesTool = "Windows Updates",
        UpdateProblemsTool = "Update Problems", FilesInUseTool = "File in Use",
        FeaturesTool = "Windows Features", StartupTool = "Startup Apps", InternetTool = "Block Internet Access";

    /// <summary>False for anything unknown, such as the arguments of the updater; the window opens then as always.</summary>
    public static bool IsCommand(IReadOnlyList<string> args) =>
        args.Count > 0 && Commands.Contains(args[0], StringComparer.OrdinalIgnoreCase);

    /// <summary>Runs a command on this PC and returns the exit code.</summary>
    public static int Run(IReadOnlyList<string> args)
    {
        UseConsoleOfCaller();
        return new CommandLine(
            ScriptCatalog.Categories.SelectMany(c => c.Scripts).ToList(), new SystemRegistry(), WindowsBuild.Number, Console.Out,
            () => new AppliedTweakStore(AppliedTweakStore.DefaultPath), () => new HistoryStore(HistoryStore.DefaultPath),
            () => OriginalValueStore.Default, FindObstacle, ToolChanges.Find, ToolSettings.All,
            () => PcBackup.ToSave(new SystemRegistry()), PcBackup.ToRestore, CheckSecurity,
            DiskCleanup.Areas, Winget.FindUpdates, Winget.Update, PcHealth.Read, Repairs.All,
            () => OfThisUser(() => AppPackages.ListAsync().GetAwaiter().GetResult()),
            (app, everyone) => (everyone ? AppPackages.RemoveForEveryoneAsync(app) : AppPackages.RemoveAsync(app)).GetAwaiter().GetResult(),
            OptionalFeatures.List, OptionalFeatures.Set, () => OfThisUser(StartupApps.List), StartupApps.SetEnabled,
            ConnectionCheck.Read, SlowPcCheck.Read, UpdateCheck.Read, UpdateCheck.Uninstall,
            path => FilesInUse.Read(path), user => FilesInUse.Close(user, end: true),
            BlockedPrograms.Block, BlockedPrograms.Allow, BlockedPrograms.Connected).Execute(args);
    }

    /// <summary>Listing does not ask for an obstacle first, and the apps of another account would be misleading.</summary>
    private static T OfThisUser<T>(Func<T> list) =>
        FindUserObstacle() is { } obstacle ? throw new InvalidOperationException(obstacle) : list();

    internal int Execute(IReadOnlyList<string> args)
    {
        var command = args[0].ToLowerInvariant();
        try
        {
            switch (command, args.Count)
            {
                case ("--help", _):
                    WriteUsage();
                    return Done;
                case ("--list", 1):
                    List();
                    return Done;
                case ("--check", 1):
                    return Check();
                case ("--health", 1):
                    return Health();
                case ("--slow", 1):
                    return Slow();
                case ("--connection", 1):
                    return Connection();
                case ("--in-use", 2) when !args[1].StartsWith("--", StringComparison.Ordinal):
                    return InUse(args[1], end: false);
                case ("--in-use", 3) when Is(args[2], End):
                    return InUse(args[1], end: true);
                case ("--fix", _):
                    return Fix(args.Skip(1).ToList());
                case ("--reapply", 1):
                    return IsBlocked() ? NotStarted : Reapply();
                case ("--revert-all", 1):
                    return IsBlocked() ? NotStarted : RevertAll();
                case ("--export", 2):
                    return Export(args[1]);
                case ("--backup", 2):
                    return Backup(args[1], all: false);
                case ("--backup", 3) when IsAll(args[2]):
                    return Backup(args[1], all: true);
                case ("--restore", 2):
                    return Restore(args[1], all: false);
                case ("--restore", 3) when IsAll(args[2]):
                    return Restore(args[1], all: true);
                case ("--clean", 1):
                    return Clean(all: false);
                case ("--clean", 2) when IsAll(args[1]):
                    return Clean(all: true);
                case ("--update-programs", 1):
                    return UpdatePrograms(all: false);
                case ("--update-programs", 2) when IsAll(args[1]):
                    return UpdatePrograms(all: true);
                case ("--uninstall-apps", 1):
                    return ListApps();
                case ("--uninstall-apps", _):
                    return UninstallApps(args.Skip(1).ToList());
                case ("--features", 1):
                    return ListFeatures();
                case ("--features", > 2) when Is(args[1], "on") || Is(args[1], "off"):
                    return ChangeFeatures(Is(args[1], "on"), args.Skip(2).ToList());
                case ("--startup", 1):
                    return ListStartupApps();
                case ("--startup", > 2) when Is(args[1], "on") || Is(args[1], "off"):
                    return ChangeStartupApps(Is(args[1], "on"), args.Skip(2).ToList());
                case ("--internet", 1):
                    return ListInternet();
                case ("--internet", > 2) when Is(args[1], "block") || Is(args[1], "allow"):
                    return ChangeInternet(Is(args[1], "block"), args.Skip(2).ToList());
                case ("--updates", 1):
                    return ShowUpdates();
                case ("--updates", 2) when Is(args[1], "check"):
                    return CheckUpdates();
                case ("--updates", 3) when Is(args[1], "uninstall"):
                    return UninstallUpdate(args[2]);
                case ("--updates", 3) when Is(args[1], "pause") && DaysOf(args[2]) is { } days:
                    return ChangeUpdates("Pause", () => PauseUpdates(days));
                case ("--updates", 2) when Is(args[1], "resume"):
                    return ChangeUpdates("Resume", ResumeUpdates);
                case ("--updates", 2) when Is(args[1], "stay"):
                    return ChangeUpdates("Stay on this version", StayOnVersion);
                case ("--updates", 2) when Is(args[1], "move-on"):
                    return ChangeUpdates("Allow newer versions", MoveOn);
                case ("--apply", 2):
                    return Change(args[1], Apply);
                case ("--revert", 2):
                    return Change(args[1], Revert);
                default:
                    output.WriteLine($"Wrong arguments for {command}. Put a name with spaces in quotes.");
                    output.WriteLine();
                    WriteUsage();
                    return NotStarted;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException or NotSupportedException)
        {
            output.WriteLine(ex.Message);
            return NotStarted;
        }
    }

    private static bool IsAll(string argument) => Is(argument, All);

    private static bool Is(string argument, string expected) => argument.Equals(expected, StringComparison.OrdinalIgnoreCase);

    private void WriteUsage()
    {
        output.WriteLine(Usage);
        foreach (var preset in TweakPreset.All)
        {
            output.WriteLine($"  \"{preset.Name}\"");
        }
    }

    private void List()
    {
        foreach (var s in scripts.Where(s => s.Detect is not null))
        {
            var state = s.GetState(registry);
            var shown = state != TweakState.On && !s.IsSupportedOn(windowsBuild) ? "N/A" : state.ToString();
            output.WriteLine($"{shown,-8} {s.Id,-18} {s.Name}");
        }
    }

    /// <summary>Only reads, so it also runs while KASPAR is open and needs no administrator rights for most of it.</summary>
    private int Check()
    {
        var all = Show(checkSecurity());
        var code = CountProblems(all, "This does not replace a virus scan.");
        if (all.Any(f => f.Fix is not null))
        {
            output.WriteLine("Open Security Check in the window to change what it can turn off or on.");
        }
        return code;
    }

    /// <summary>Only reads, like <see cref="Check"/>.</summary>
    private int Health()
    {
        output.WriteLine("Asking the drives, the devices and the event log. This can take a minute...");
        return CountProblems(Show(checkHealth()), "A drive can also fail without a warning, so keep a backup of your files.");
    }

    /// <summary>Only reads, like <see cref="Check"/>.</summary>
    private int Slow()
    {
        output.WriteLine("Measuring what the programs, the memory and the drive do. This takes about ten seconds...");
        SlowPcReport report;
        try
        {
            report = checkSpeed();
        }
        catch (Exception ex)
        {
            output.WriteLine($"The PC could not be checked: {ex.Message}");
            return NotStarted;
        }
        return CountProblems(Show(report.Parts), OnOneLine(report.Summary));
    }

    /// <summary>Only reads, like <see cref="Check"/>.</summary>
    private int Connection()
    {
        output.WriteLine("Asking the router, public servers and two websites of Microsoft. This can take half a minute...");
        ConnectionReport report;
        try
        {
            report = checkConnection();
        }
        catch (Exception ex)
        {
            output.WriteLine($"The connection could not be checked: {ex.Message}");
            return NotStarted;
        }
        return CountProblems(Show(report.Parts), OnOneLine(report.Summary));
    }

    // ─── Files in use ───────────────────────────────────────────────────────

    /// <param name="end">Also closes the programs that use it. Without this it only reads, like <see cref="Check"/>.</param>
    private int InUse(string path, bool end)
    {
        // "E:" alone is the current folder on that drive for Windows.
        var full = FullPath(path is [_, ':'] ? path + Path.DirectorySeparatorChar : path);
        if (end && IsBlocked())
        {
            return NotStarted;
        }
        output.WriteLine("Asking Windows who uses it. This can take a minute for a large folder...");
        if (FindFileUsers(full) is not { } report)
        {
            return NotStarted;
        }
        if (!end || report.Closable.Count == 0)
        {
            return report.Users.Count + report.Unreadable == 0 ? Done : SomeFailed;
        }

        var parts = report.Closable.Select(u =>
        {
            var name = OnOneLine(u.FullName);
            return new BackupPart(name, "", true, (_, _) => endFileUser(u)
                ? new BackupOutcome($"closed {name}")
                : throw new InvalidOperationException("It is still open."));
        }).ToList();
        var failed = RunParts(parts, all: false, "", FilesInUseTool, "Run").Failed;
        // Closing one can close others or start them again, so only a second look tells.
        output.WriteLine("Looking again...");
        return FindFileUsers(full) is { } left && left.Users.Count + left.Unreadable + failed == 0 ? Done : SomeFailed;
    }

    /// <summary>Also writes them. Null if Windows does not tell; the reason is written then.</summary>
    private FilesInUseReport? FindFileUsers(string path)
    {
        FilesInUseReport report;
        try
        {
            report = findFileUsers(path);
        }
        catch (Exception ex)
        {
            output.WriteLine($"Could not find out who uses it: {ex.Message}");
            return null;
        }
        foreach (var user in report.Users)
        {
            output.WriteLine($"  {user.Id,-7} {OnOneLine(user.FullName)}: {OnOneLine(user.Uses)}"
                + (user.Advice is { } advice ? $". {OnOneLine(advice)}" : ""));
        }
        output.WriteLine(report.Summary);
        return report;
    }

    private List<SecurityFinding> Show(IReadOnlyList<SecurityPart> parts)
    {
        foreach (var part in parts)
        {
            output.WriteLine(part.Title);
            foreach (var finding in part.Findings)
            {
                var level = !finding.WasChecked ? "UNKNOWN" : finding.Level switch
                {
                    SecurityLevel.Problem => "PROBLEM",
                    SecurityLevel.Note => "Note",
                    _ => "OK",
                };
                output.WriteLine($"  {level,-8} {OnOneLine(finding.Name).TrimEnd(':')}: {OnOneLine(finding.Detail)}");
            }
        }
        return parts.SelectMany(p => p.Findings).ToList();
    }

    /// <summary>Returns the exit code.</summary>
    private int CountProblems(List<SecurityFinding> all, string note)
    {
        var problems = all.Count(f => f.Level == SecurityLevel.Problem);
        var unknown = all.Count(f => !f.WasChecked);
        output.WriteLine($"Done: {problems} problem(s), {unknown} not checked. {note}");
        return problems + unknown == 0 ? Done : SomeFailed;
    }

    /// <summary>Parts of the text come from whoever changed the PC, and must not look like lines of KASPAR or control the terminal.</summary>
    private static string OnOneLine(string text) => string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c));

    private int Export(string path)
    {
        var profile = TweakProfile.FromCurrentState(scripts.Concat(toolSettings), registry);
        File.WriteAllText(path, profile.ToJson());
        output.WriteLine($"Exported {profile.Tweaks!.Count} tweak(s) and setting(s) to {path}");
        return Done;
    }

    private int Change(string source, Func<TweakProfile, int> change)
    {
        var profile = TweakPreset.All.FirstOrDefault(p => p.Name.Equals(source, StringComparison.OrdinalIgnoreCase))?.ToProfile()
            ?? TweakProfile.Parse(File.ReadAllText(source));
        // After reading the profile, so a mistake in the command is reported first.
        return IsBlocked() ? NotStarted : change(profile);
    }

    private bool IsBlocked()
    {
        if (findObstacle() is not { } obstacle)
        {
            return false;
        }
        output.WriteLine(obstacle);
        return true;
    }

    /// <summary>The same as the banner in the window: only what was turned on with KASPAR and is no longer in place.</summary>
    private int Reapply()
    {
        var reverted = applied().FindReverted(scripts.Concat(toolSettings), registry, originals()).Select(r => r.Script).ToList();
        if (reverted.Count == 0)
        {
            output.WriteLine("Every tweak that was turned on with KASPAR is still in place.");
            return Done;
        }
        return TurnOn(reverted, "turned on again");
    }

    private int Apply(TweakProfile profile)
    {
        var plan = profile.Plan(scripts.Concat(toolSettings), registry, windowsBuild);
        foreach (var t in plan.AlreadyOn)
        {
            output.WriteLine($"{t.Script.Name}: {(t.Script.IsToolSetting ? "already done" : "already on")}");
        }
        foreach (var t in plan.NeedNewerWindows)
        {
            output.WriteLine($"{t.Script.Name}: skipped, needs {t.Script.RequiredWindows}");
        }
        foreach (var t in plan.NotOnThisPc)
        {
            output.WriteLine($"{t.Script.Name}: skipped, missing on this PC or decided by a policy");
        }
        WriteUnknown(plan.Unsupported);

        return TurnOn(plan.ToTurnOn.Select(t => t.Script).ToList(), "turned on");
    }

    private int TurnOn(List<ScriptDefinition> toRun, string doneText)
    {
        var succeeded = RunAll(toRun, s => s.Apply!, "Run", doneText);
        Remember(store => store.AddConfirmed(succeeded, registry));
        return Finish(succeeded, toRun.Count - succeeded.Count);
    }

    private int Revert(TweakProfile profile)
    {
        var known = scripts.Where(s => s.Detect is not null && s.Revert is not null && profile.Tweaks!.Contains(s.Id))
            .Select(s => (Script: s, State: s.GetState(registry))).ToList();
        var ofTools = toolSettings.Where(s => profile.Tweaks!.Contains(s.Id)).ToList();
        WriteUnknown(profile.Tweaks!.Distinct().Except(known.Select(k => k.Script.Id)).Except(ofTools.Select(s => s.Id)));

        // What is only partly on may be the user's own choice, for example dark apps but light Windows.
        var unclear = known.Where(k => k.State is TweakState.Partial or TweakState.Unknown).ToList();
        foreach (var (script, state) in known.Where(k => k.State != TweakState.On))
        {
            output.WriteLine($"{script.Name}: " + state switch
            {
                TweakState.Off => "already off",
                TweakState.Partial => "left as it is, because only some of its settings are on. Use the window to revert it.",
                _ => "left as it is, because its state cannot be read",
            });
        }

        var toRevert = known.Where(k => k.State == TweakState.On).Select(k => k.Script).ToList();
        // Many PCs never had some of the services on, for example Remote Registry, and nobody wants those turned on.
        var saved = originals();
        var toPutBack = ofTools.Where(s => s.HasSavedChange!(saved)).ToList();
        var onAgain = applied().FindReverted(ofTools.Except(toPutBack), registry, saved);
        foreach (var s in onAgain)
        {
            output.WriteLine($"{s.Script.Name}: already undone, for example by Windows");
        }
        foreach (var s in ofTools.Except(toPutBack).Except(onAgain.Select(r => r.Script)))
        {
            output.WriteLine($"{s.Name}: left as it is, because KASPAR did not change it");
        }

        var succeeded = RunAll(toRevert, s => s.Revert!, "Revert", "turned off");
        succeeded.AddRange(RunAll(toPutBack, s => s.Revert!, "Revert", "put back"));
        // Even after a failed revert the user no longer wants the tweak, so stop watching it.
        Remember(store =>
        {
            store.Accept(onAgain, saved);
            store.Remove(known.Select(k => k.Script.Id));
        });
        return Finish(succeeded, toRevert.Count + toPutBack.Count - succeeded.Count + unclear.Count);
    }

    /// <summary>The same as in the menu of the window. What was on before KASPAR stays on.</summary>
    private int RevertAll()
    {
        var store = applied();
        var saved = originals();
        var toRevert = store.FindToUndo(scripts, registry, saved).ToList();
        // Windows turned these off already. They must not be reported as missing from now on.
        var undone = store.FindReverted(scripts.Concat(toolSettings), registry, saved).Where(r => !toRevert.Contains(r.Script)).ToList();
        var toolChanges = findToolChanges().ToList();
        var succeeded = RunAll(toRevert, s => s.Revert!, "Revert", "turned off");
        Remember(s =>
        {
            s.Accept(undone, saved);
            s.Remove(toRevert.Select(t => t.Id));
        });
        succeeded.AddRange(RunAll(toolChanges, s => s.Revert!, "Revert", "put back"));
        var count = toRevert.Count + toolChanges.Count;
        if (count == 0)
        {
            output.WriteLine("Nothing that was changed with KASPAR is left to undo.");
            return Done;
        }
        return Finish(succeeded, count - succeeded.Count);
    }

    // ─── Backup ─────────────────────────────────────────────────────────────

    /// <param name="all">Also the parts that are not ticked from the start in the window.</param>
    private int Backup(string path, bool all)
    {
        var parent = FullPath(path);
        if (IsBlocked())
        {
            return NotStarted;
        }
        // Here and not in each part, so that a missing drive is one clear message.
        Directory.CreateDirectory(parent);
        var folder = PcBackup.NewFolder(parent, DateTime.Now);
        var (_, failed) = RunParts(partsToSave(), all, folder, BackupTool, "Back up");

        // A part with nothing to save leaves no folder.
        output.WriteLine(Directory.Exists(folder) ? $"Saved in {folder}" : "There was nothing to save.");
        if (PcBackup.IsOnWindowsDrive(folder))
        {
            output.WriteLine("This is the Windows drive, which is usually erased. Copy the backup to another one.");
        }
        return failed == 0 ? Done : SomeFailed;
    }

    /// <param name="all">Also the parts that are not ticked from the start in the window.</param>
    private int Restore(string path, bool all)
    {
        var searched = FullPath(path);
        if (PcBackup.Find(searched) is not { } folder)
        {
            output.WriteLine($"No backup with something to restore in {searched}");
            return NotStarted;
        }
        if (IsBlocked())
        {
            return NotStarted;
        }
        output.WriteLine($"Backup: {folder}");
        var (profile, failed) = RunParts(partsToRestore(folder), all, folder, BackupTool, "Restore");
        // There is nobody to choose from the tweaks, and whoever wants only some can use --apply with another profile.
        var applied = profile is null ? Done : Apply(profile);
        return failed == 0 ? applied : SomeFailed;
    }

    /// <summary>Runs the parts one after another. One that fails does not stop the others.</summary>
    private (TweakProfile? Profile, int Failed) RunParts(
        IReadOnlyList<BackupPart> parts, bool all, string folder, string tool, string historyAction)
    {
        TweakProfile? profile = null;
        List<string> done = [], failed = [];
        var needsRestart = false;
        foreach (var part in parts)
        {
            if (!part.Suggested && !all)
            {
                output.WriteLine($"{part.Name}: left out, add {All} to include it");
                continue;
            }
            // Drivers and programs can take long, so this shows what it is busy with.
            output.WriteLine($"{part.Name}...");
            try
            {
                var outcome = part.Run(folder, line => output.WriteLine($"  {line}"));
                output.WriteLine($"  {outcome.Message}");
                done.Add(outcome.Message);
                needsRestart |= outcome.NeedsRestart;
                profile ??= outcome.Profile;
            }
            catch (Exception ex)
            {
                output.WriteLine($"  failed: {ex.Message}");
                failed.Add($"{part.Name} ({ex.Message})");
            }
        }
        if (needsRestart)
        {
            output.WriteLine("Restart the PC to finish.");
            done.Add("restart the PC to finish");
        }
        if (done.Count + failed.Count > 0)
        {
            history().Add(tool, historyAction, new ScriptResult(failed.Count == 0, string.Join("; ", failed.Concat(done))));
        }
        return (profile, failed.Count);
    }

    // ─── Looking after a PC ─────────────────────────────────────────────────

    private int Fix(List<string> names)
    {
        var chosen = names.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(n => (Name: n, Repair: repairs.FirstOrDefault(r => r.Id.Equals(n, StringComparison.OrdinalIgnoreCase)))).ToList();
        // All names first, so a typing mistake does not show after an hour of repairing something else.
        if (chosen.Count == 0 || chosen.Any(c => c.Repair is null))
        {
            foreach (var (name, _) in chosen.Where(c => c.Repair is null))
            {
                output.WriteLine($"{name}: KASPAR does not know this problem.");
            }
            output.WriteLine("Choose one or more of these:");
            foreach (var r in repairs)
            {
                output.WriteLine($"  {r.Id,-16} {r.Name}. {r.Description}");
            }
            return NotStarted;
        }
        if (IsBlocked())
        {
            return NotStarted;
        }
        var parts = chosen.Select(c => c.Repair!).Select(r => new BackupPart(r.Name, r.Description, true, (_, log) =>
        {
            r.Run(PcBackup.EveryTenth(log));
            return new BackupOutcome($"repaired {r.Name}", r.NeedsRestart);
        })).ToList();
        return RunParts(parts, all: false, "", RepairTool, "Run").Failed == 0 ? Done : SomeFailed;
    }

    /// <param name="all">Also the kinds that are not ticked from the start in the window.</param>
    private int Clean(bool all)
    {
        if (IsBlocked())
        {
            return NotStarted;
        }
        var parts = cleanupAreas().Select(a => new BackupPart(a.Name, a.Description, a.Suggested, (_, _) =>
        {
            var result = a.Clean();
            return new BackupOutcome($"{a.Name}: freed {DiskCleanup.FormatSize(result.Bytes)}"
                + (result.Skipped > 0 ? $", {result.Skipped} file(s) in use were left" : ""));
        })).ToList();
        var (_, failed) = RunParts(parts, all, "", CleanupTool, "Run");
        output.WriteLine(DiskCleanup.FreeSpace());
        return failed == 0 ? Done : SomeFailed;
    }

    /// <param name="all">Also the programs that are not ticked from the start in the window.</param>
    private int UpdatePrograms(bool all)
    {
        if (IsBlocked())
        {
            return NotStarted;
        }
        output.WriteLine("Looking for updates. This can take a minute...");
        IReadOnlyList<ProgramUpdate> updates;
        try
        {
            updates = findUpdates();
        }
        catch (Exception ex)
        {
            output.WriteLine($"Could not look for updates: {ex.Message}");
            return NotStarted;
        }
        if (updates.Count == 0)
        {
            output.WriteLine("No updates found. winget, the package manager of Windows, does not know every program.");
            return Done;
        }

        var parts = updates.Select(u =>
        {
            // The name is the one the program gave itself.
            var name = OnOneLine($"{u.Name} {u.Installed} to {u.Available}");
            return new BackupPart(name, "", u.Suggested, (_, _) => new BackupOutcome($"updated {name}", NeedsRestart: update(u)));
        }).ToList();
        return RunParts(parts, all, "", UpdateTool, "Run").Failed == 0 ? Done : SomeFailed;
    }

    // ─── Apps ───────────────────────────────────────────────────────────────

    /// <summary>Only reads, like <see cref="Check"/>.</summary>
    private int ListApps()
    {
        if (FindApps() is not { } apps)
        {
            return NotStarted;
        }
        foreach (var app in apps)
        {
            output.WriteLine($"{(app.OftenRemoved ? OftenRemoved : ""),-14} {app.Id,-45} {OnOneLine(app.Name)}");
        }
        output.WriteLine($"{apps.Count} app(s) can be uninstalled. Parts of Windows and programs with their own uninstaller are not listed.");
        return Done;
    }

    private int UninstallApps(List<string> arguments)
    {
        var everyone = arguments.RemoveAll(a => Is(a, Everyone)) > 0;
        var names = arguments.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // A misspelled option must not be skipped like an app that is not installed: it may have limited what happens.
        if (names.Count == 0 || names.Any(n => n.StartsWith('-') || n.Length == 0))
        {
            output.WriteLine($"Name the apps to uninstall, or {OftenRemoved}. Only {Everyone} can be added. --uninstall-apps alone lists the names.");
            return NotStarted;
        }
        if (IsBlocked() || FindApps() is not { } apps)
        {
            return NotStarted;
        }

        foreach (var name in names.Where(n => !Is(n, OftenRemoved) && !apps.Any(a => Is(a.Id, n))))
        {
            output.WriteLine($"{OnOneLine(name)}: skipped, not installed for this account or not possible to uninstall");
        }
        var chosen = apps.Where(a => names.Any(n => Is(a.Id, n) || (a.OftenRemoved && Is(n, OftenRemoved)))).ToList();
        if (chosen.Count == 0)
        {
            output.WriteLine("There is nothing to uninstall.");
            return Done;
        }
        var parts = chosen.Select(a =>
        {
            var name = OnOneLine(a.Name);
            return new BackupPart(name, "", true, (_, _) =>
            {
                uninstall(a, everyone);
                return new BackupOutcome($"uninstalled {name}{(everyone ? " for all accounts" : "")}");
            });
        }).ToList();
        return RunParts(parts, all: false, "", AppsTool, "Run").Failed == 0 ? Done : SomeFailed;
    }

    /// <summary>Null if Windows does not tell; the reason is written then.</summary>
    private IReadOnlyList<AppPackage>? FindApps()
    {
        try
        {
            return findApps();
        }
        catch (Exception ex)
        {
            output.WriteLine($"Could not read the list of apps: {ex.Message}");
            return null;
        }
    }

    // ─── Windows features ───────────────────────────────────────────────────

    /// <summary>Only reads, like <see cref="Check"/>.</summary>
    private int ListFeatures()
    {
        if (FindFeatures() is not { } features)
        {
            return NotStarted;
        }
        foreach (var (feature, isOn, isPending) in features)
        {
            output.WriteLine($"{(isOn ? "On" : "Off"),-4} {feature.Id,-40} {feature.Name}{(isPending ? " (after the next restart)" : "")}");
        }
        return Done;
    }

    private int ChangeFeatures(bool on, List<string> names)
    {
        var chosen = names.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(n => (Name: n, Feature: OptionalFeatures.Known.FirstOrDefault(f => Is(f.Id, n)))).ToList();
        // All names first, like in Fix: a change can take many minutes.
        if (chosen.Any(c => c.Feature is null))
        {
            foreach (var (name, _) in chosen.Where(c => c.Feature is null))
            {
                output.WriteLine($"{OnOneLine(name)}: KASPAR does not know this feature.");
            }
            output.WriteLine("--features alone lists the names.");
            return NotStarted;
        }
        if (IsBlocked() || FindFeatures() is not { } present)
        {
            return NotStarted;
        }

        var (word, parts) = (on ? "on" : "off", new List<BackupPart>());
        foreach (var feature in chosen.Select(c => c.Feature!))
        {
            if (present.FirstOrDefault(p => p.Feature == feature) is not { } state)
            {
                output.WriteLine($"{feature.Name}: skipped, not part of this Windows");
            }
            else if (state.IsOn == on)
            {
                output.WriteLine($"{feature.Name}: already {word}{(state.IsPending ? " after the next restart" : "")}");
            }
            else
            {
                parts.Add(new(feature.Name, feature.Description, true, (_, log) =>
                {
                    var percent = PcBackup.EveryTenth(log);
                    var needsRestart = OptionalFeatures.Set(state, on, originals(), (f, turnOn) => setFeature(f, turnOn, percent));
                    return new BackupOutcome($"turned {word} {feature.Name}", needsRestart);
                }));
            }
        }
        return RunParts(parts, all: false, "", FeaturesTool, "Run").Failed == 0 ? Done : SomeFailed;
    }

    /// <summary>Null if Windows does not tell; the reason is written then.</summary>
    private IReadOnlyList<FeatureState>? FindFeatures()
    {
        try
        {
            return findFeatures();
        }
        catch (Exception ex)
        {
            output.WriteLine(ex.Message);
            return null;
        }
    }

    // ─── Startup apps ───────────────────────────────────────────────────────

    /// <summary>Only reads, like <see cref="Check"/>.</summary>
    private int ListStartupApps()
    {
        if (FindStartupApps() is not { } apps)
        {
            return NotStarted;
        }
        foreach (var app in apps)
        {
            output.WriteLine($"{(app.Enabled ? "On" : "Off"),-4} {OnOneLine(app.Name),-40} {OnOneLine(app.Command)}");
        }
        output.WriteLine($"{apps.Count(a => a.Enabled)} of {apps.Count} program(s) start with Windows.");
        return Done;
    }

    private int ChangeStartupApps(bool on, List<string> arguments)
    {
        var names = arguments.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Any(n => n.Length == 0 || n.StartsWith("--", StringComparison.Ordinal)))
        {
            output.WriteLine("Only names can follow. --startup alone lists them.");
            return NotStarted;
        }
        if (IsBlocked() || FindStartupApps() is not { } present)
        {
            return NotStarted;
        }

        var (word, parts) = (on ? "on" : "off", new List<BackupPart>());
        foreach (var name in names)
        {
            // The same program can be there twice, for this account and for all.
            var found = present.Where(a => Is(OnOneLine(a.Name), name)).ToList();
            if (found.Count == 0)
            {
                output.WriteLine($"{OnOneLine(name)}: skipped, not in the list of startup apps");
            }
            else if (found.All(a => a.Enabled == on))
            {
                output.WriteLine($"{OnOneLine(name)}: already {word}");
            }
            parts.AddRange(found.Where(a => a.Enabled != on).Select(a => new BackupPart(OnOneLine(a.Name), "", true, (_, _) =>
            {
                setStartupApp(a, on);
                return new BackupOutcome($"turned {word} {OnOneLine(a.Name)}");
            })));
        }
        return RunParts(parts, all: false, "", StartupTool, "Run").Failed == 0 ? Done : SomeFailed;
    }

    /// <summary>Null if Windows does not tell; the reason is written then.</summary>
    private IReadOnlyList<StartupApp>? FindStartupApps()
    {
        try
        {
            return findStartupApps();
        }
        catch (Exception ex)
        {
            output.WriteLine($"Could not read the startup apps: {ex.Message}");
            return null;
        }
    }

    // ─── Programs that may not go online ────────────────────────────────────

    /// <summary>Only reads, like <see cref="Check"/>.</summary>
    private int ListInternet()
    {
        var blocked = BlockedPrograms.List(registry);
        foreach (var program in blocked)
        {
            output.WriteLine($"{(program.IsActive ? "Blocked" : "Off"),-10} {OnOneLine(program.Path)}");
        }
        try
        {
            foreach (var program in findConnected().Where(c => !blocked.Any(b => b.IsActive && Is(b.Path, c.Path))))
            {
                output.WriteLine($"{"Connected",-10} {OnOneLine(program.Path)}");
            }
        }
        catch (InvalidOperationException ex)
        {
            output.WriteLine(ex.Message);
            return NotStarted;
        }
        output.WriteLine($"{blocked.Count(b => b.IsActive)} program(s) blocked.");
        WriteFirewallWarning();
        return Done;
    }

    private int ChangeInternet(bool block, List<string> arguments)
    {
        var programs = arguments.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (programs.Any(p => p.Length == 0 || p.StartsWith("--", StringComparison.Ordinal)))
        {
            output.WriteLine("Only programs can follow. --internet alone lists them.");
            return NotStarted;
        }
        if (IsBlocked())
        {
            return NotStarted;
        }

        var parts = new List<BackupPart>();
        if (block)
        {
            parts.AddRange(programs.Select(p => new BackupPart(OnOneLine(p), "", true, (_, _) =>
            {
                var (path, changed) = blockProgram(FullPath(p));
                return new BackupOutcome($"{(changed ? "blocked" : "already blocked:")} {path}");
            })));
        }
        else
        {
            var present = BlockedPrograms.List(registry);
            foreach (var program in programs)
            {
                var found = present.Where(b => Is(b.Path, program) || Is(BlockedPrograms.NameOf(b.Path), program)).ToList();
                if (found.Count == 0)
                {
                    output.WriteLine($"{OnOneLine(program)}: skipped, not blocked with KASPAR");
                }
                parts.AddRange(found.Select(b => new BackupPart(OnOneLine(b.Path), "", true, (_, _) =>
                {
                    allowProgram(b.Path);
                    return new BackupOutcome($"allowed {OnOneLine(b.Path)}");
                })));
            }
            parts = parts.DistinctBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
        var failed = RunParts(parts, all: false, "", InternetTool, "Run").Failed;
        if (block)
        {
            WriteFirewallWarning();
        }
        return failed == 0 ? Done : SomeFailed;
    }

    private void WriteFirewallWarning()
    {
        if (BlockedPrograms.Warning(registry) is { } warning)
        {
            output.WriteLine(warning);
        }
    }

    // ─── Windows Update ─────────────────────────────────────────────────────

    /// <summary>Only reads, like <see cref="Check"/>.</summary>
    private int ShowUpdates()
    {
        output.WriteLine(WindowsUpdates.PausedUntil(registry, DateTimeOffset.Now) is { } until
            ? $"Updates are paused until {WindowsUpdates.DayOf(until)}."
            : "Updates are not paused.");
        output.WriteLine(WindowsUpdates.Locked(registry) is { } locked
            ? $"Windows stays on {locked}."
            : "Windows may move to a newer version.");
        if (WindowsUpdates.Installed(registry, windowsBuild) is { } installed)
        {
            output.WriteLine($"Installed: {installed}");
        }
        return Done;
    }

    /// <summary>Only reads, like <see cref="Check"/>.</summary>
    private int CheckUpdates()
    {
        output.WriteLine("Reading the update history and the installed updates. This can take a minute...");
        UpdateReport report;
        try
        {
            report = checkUpdates();
        }
        catch (Exception ex)
        {
            output.WriteLine($"The updates could not be checked: {ex.Message}");
            return NotStarted;
        }
        var all = Show(report.Parts);
        if (report.Installed is { Count: > 0 } installed)
        {
            output.WriteLine("Updates that --updates uninstall can name");
            foreach (var update in installed)
            {
                var date = update.Installed?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                output.WriteLine($"  {update.Key,-20} {date,-10} {OnOneLine(update.Name)}");
            }
        }
        return CountProblems(all, OnOneLine(report.Summary));
    }

    private int UninstallUpdate(string name)
    {
        if (IsBlocked())
        {
            return NotStarted;
        }
        output.WriteLine("Reading the installed updates. This can take a minute...");
        IReadOnlyList<InstalledUpdate>? installed;
        try
        {
            installed = checkUpdates().Installed;
        }
        catch (Exception ex)
        {
            output.WriteLine($"The updates could not be read: {ex.Message}");
            return NotStarted;
        }
        if (installed is null)
        {
            output.WriteLine("Windows did not list its updates. --updates check says why.");
            return NotStarted;
        }
        if (installed.FirstOrDefault(u => Is(u.Key, name)) is not { } update)
        {
            // One script for several PCs, and not all of them have the update.
            output.WriteLine($"{OnOneLine(name)}: skipped, not in the list of installed updates. --updates check shows it.");
            return Done;
        }

        var title = OnOneLine(update.Name);
        var part = new BackupPart(title, "", true, (_, log) =>
            new BackupOutcome($"uninstalled {title}", uninstallUpdate(update, PcBackup.EveryTenth(log))));
        if (RunParts([part], all: false, "", UpdateProblemsTool, "Run").Failed > 0)
        {
            return SomeFailed;
        }
        if (WindowsUpdates.PausedUntil(registry, DateTimeOffset.Now) is null)
        {
            output.WriteLine("Windows will install it again. --updates pause 7 gives you time until a better one comes.");
        }
        return Done;
    }

    private static int? DaysOf(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var days) && days is >= 1 and <= MaxPauseDays ? days : null;

    /// <param name="change">Returns what it did, for the user to read.</param>
    private int ChangeUpdates(string name, Func<string> change) =>
        IsBlocked() ? NotStarted
        : RunParts([new BackupPart(name, "", true, (_, _) => new BackupOutcome(change()))], all: false, "", UpdatesTool, "Run").Failed == 0
            ? Done : SomeFailed;

    private string PauseUpdates(int days)
    {
        var now = DateTimeOffset.Now;
        WindowsUpdates.Pause(registry, originals(), now, now.AddDays(days));
        return $"updates are paused until {WindowsUpdates.DayOf(now.AddDays(days))}"
            + (days > UsualPauseDays ? ", longer than Windows offers, so it may shorten or end it" : "");
    }

    private string ResumeUpdates()
    {
        WindowsUpdates.Resume(registry, originals());
        return "updates are no longer paused";
    }

    private string StayOnVersion()
    {
        var installed = WindowsUpdates.Installed(registry, windowsBuild)
            ?? throw new InvalidOperationException("This version of Windows is too old for it.");
        if (WindowsUpdates.Locked(registry) is not { } locked || !WindowsUpdates.IsFor(locked, installed))
        {
            WindowsUpdates.Lock(installed, registry, originals());
        }
        return $"Windows stays on {installed}";
    }

    private string MoveOn()
    {
        if (WindowsUpdates.Locked(registry) is { } locked)
        {
            WindowsUpdates.Unlock(locked, registry, originals());
        }
        return WindowsUpdates.AfterUnlock(registry);
    }

    /// <summary>The tools of Windows that save and restore do not know the folder this was started in.</summary>
    private static string FullPath(string path) =>
        // In "E:\" the backslash belongs to the quote for Windows, and the rest of the line ends up in the name.
        path.Contains('"') ? throw new ArgumentException("A folder in quotes must not end with a backslash.")
        : Path.GetFullPath(path);

    private void WriteUnknown(IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            output.WriteLine($"{id}: skipped, not supported by this version of KASPAR");
        }
    }

    private List<ScriptDefinition> RunAll(
        List<ScriptDefinition> toRun, Func<ScriptDefinition, Action> action, string historyAction, string doneText)
    {
        var succeeded = new List<ScriptDefinition>();
        if (toRun.Count == 0)
        {
            return succeeded;
        }
        var log = history();
        foreach (var s in toRun)
        {
            // Waits here: there is no window to keep alive.
            var result = ScriptRunner.RunTweakAsync(action(s)).GetAwaiter().GetResult();
            log.Add(s.Name, historyAction, result);
            if (result.Success)
            {
                succeeded.Add(s);
            }
            output.WriteLine($"{s.Name}: " + (result.Success
                ? (s.IsToolSetting && historyAction == "Run" ? "done" : doneText) + (result.Note is { } note ? $". {note}" : "")
                : $"failed: {result.Message}"));
        }
        return succeeded;
    }

    /// <summary>The tweaks have run already, so a list that cannot be saved is only worth a warning.</summary>
    private void Remember(Action<AppliedTweakStore> change)
    {
        try
        {
            change(applied());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            output.WriteLine($"Could not save the list of enabled tweaks: {ex.Message}");
        }
    }

    private int Finish(List<ScriptDefinition> changed, int failed)
    {
        output.WriteLine($"Done: {changed.Count} changed, {failed} failed or left.");
        var restart = changed.Where(s => s.NeedsRestart).Select(s => s.Name).ToList();
        if (restart.Count > 0)
        {
            output.WriteLine($"Windows picks these changes up after a restart: {string.Join(", ", restart)}.");
        }
        return failed == 0 ? Done : SomeFailed;
    }

    // ─── Windows ────────────────────────────────────────────────────────────

    /// <summary>Why no tweak can be changed now, or null. Nobody may be there to read a warning, so doubtful cases stop.</summary>
    private static string? FindObstacle()
    {
        if (!AdminService.IsElevated())
        {
            return "This needs administrator rights. Run it from a terminal that was started as administrator.";
        }
        // Both would write the values saved for Revert.
        return FindUserObstacle() ?? (SingleInstance.ClaimWithoutWindow() ? null : "KASPAR is open. Close it and try again.");
    }

    /// <summary>Why the settings of the user are not those of the person at this PC, or null.</summary>
    private static string? FindUserObstacle()
    {
        using var self = WindowsIdentity.GetCurrent();
        if (SignedInUser.Other is { Sid: null } user)
        {
            return $"KASPAR cannot reach the settings of {user.Name}, who is signed in, and would use those of {self.Name}.";
        }
        return self.IsSystem && SignedInUser.Other is null
            ? "Nobody is signed in to this session, so there are no user settings. Run it as the user."
            : null;
    }

    private static IReadOnlyList<SecurityPart> CheckSecurity() =>
        FindUserObstacle() is { } obstacle
            ? [.. SecurityCheck.Read(), new("This user", [SecurityFinding.NotChecked("Settings of the user", obstacle)])]
            : SecurityCheck.Read();

    /// <summary>A program with windows has no console of its own. Output that goes to a file or another program works anyway.</summary>
    private static void UseConsoleOfCaller()
    {
        const int standardOutput = -11, parentProcess = -1;
        const uint disk = 1, pipe = 3; // FILE_TYPE_DISK, FILE_TYPE_PIPE
        if (GetFileType(GetStdHandle(standardOutput)) is not (disk or pipe))
        {
            AttachConsole(parentProcess);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int handle);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(nint file);

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);
}
