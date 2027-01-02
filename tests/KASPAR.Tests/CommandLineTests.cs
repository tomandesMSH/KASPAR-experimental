using KASPAR.Models;
using KASPAR.Services;
using KASPAR.Services.Tweaks;
using Microsoft.Win32;
using Xunit;

namespace KASPAR.Tests;

public sealed class CommandLineTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly StringWriter _output = new();
    private readonly Dictionary<string, TweakState> _states = [];
    private readonly List<ScriptDefinition> _scripts = [];
    private readonly List<ScriptDefinition> _toolChanges = [];
    private readonly List<ScriptDefinition> _toolSettings = [];
    private readonly List<BackupPart> _parts = [];
    private IReadOnlyList<SecurityPart> _security = [];
    private string? _obstacle;
    private readonly List<CleanupArea> _areas = [];
    private IReadOnlyList<SecurityPart> _health = [];
    private readonly List<Repair> _repairs = [];
    private Func<IReadOnlyList<ProgramUpdate>> _findUpdates = () => [];
    private Func<ProgramUpdate, bool> _update = _ => false;
    private readonly FakeRegistry _registry = new();
    private Func<IReadOnlyList<AppPackage>> _findApps = () => [];
    private Action<AppPackage, bool> _uninstall = (_, _) => { };
    private Func<IReadOnlyList<FeatureState>> _findFeatures = () => [];
    private Func<OptionalFeature, bool, Action<int>, bool> _setFeature = (_, _, _) => false;
    private Func<IReadOnlyList<StartupApp>> _findStartupApps = () => [];
    private Action<StartupApp, bool> _setStartupApp = (_, _) => { };
    private Func<ConnectionReport> _connection = () => new("The internet works.", ConnectionHelp.None, []);
    private Func<SlowPcReport> _slow = () => new("Nothing slows this PC down right now.", []);
    private Func<UpdateReport> _updates = () => new("Windows gets its updates.", [], []);
    private Func<InstalledUpdate, Action<int>, bool> _uninstallUpdate = (_, _) => false;
    private Func<string, FilesInUseReport> _fileUsers = path => new(path, [], 1, 0);
    private Func<FileUser, bool> _endFileUser = _ => true;
    private Func<IReadOnlyList<ConnectedProgram>> _findConnected = () => [];

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private AppliedTweakStore Applied => new(Path.Combine(_dir, "applied.json"));
    private OriginalValueStore Originals => new(Path.Combine(_dir, "originals.json"));
    private HistoryStore History => new(Path.Combine(_dir, "history.json"));

    private void Add(string id, TweakState state, int minBuild = 0, Exception? error = null, bool needsRestart = false)
    {
        void Set(TweakState to)
        {
            if (error is not null) throw error;
            _states[id] = to;
        }
        _states[id] = state;
        _scripts.Add(new ScriptDefinition
        {
            Id = id, Name = $"Tweak {id}", Description = "", Tag = ScriptTag.Safe, MinBuild = minBuild, NeedsRestart = needsRestart,
            Apply = () => Set(TweakState.On), Revert = () => Set(TweakState.Off), Detect = _ => _states[id],
        });
    }

    private int Run(params string[] args) => new CommandLine(
        _scripts, _registry, 19045, _output, () => Applied, () => History, () => Originals, () => _obstacle,
        () => _toolChanges, _toolSettings, () => _parts, _ => _parts, () => _security,
        () => _areas, () => _findUpdates(), u => _update(u), () => _health, _repairs,
        () => _findApps(), (app, everyone) => _uninstall(app, everyone),
        () => _findFeatures(), (feature, on, percent) => _setFeature(feature, on, percent),
        () => _findStartupApps(), (app, on) => _setStartupApp(app, on),
        () => _connection(), () => _slow(), () => _updates(), (u, percent) => _uninstallUpdate(u, percent),
        path => _fileUsers(path), user => _endFileUser(user),
        path => (path, BlockedPrograms.Block(path, _registry, Firewall.Run)), path => BlockedPrograms.Allow(path, _registry, Firewall.Run),
        () => _findConnected()).Execute(args);

    private string Profile(params string[] ids)
    {
        var path = Path.Combine(_dir, "profile.json");
        File.WriteAllText(path, TweakProfile.FromIds(ids).ToJson());
        return path;
    }

    [Theory]
    [InlineData(true, "--apply", "x")]
    [InlineData(true, "--LIST")]
    [InlineData(false)]
    [InlineData(false, "--veloapp-updated", "1.2.3")]
    [InlineData(false, "profile.json")]
    public void Only_known_commands_keep_the_window_closed(bool expected, params string[] args) =>
        Assert.Equal(expected, CommandLine.IsCommand(args));

    [Fact]
    public void Apply_turns_on_what_is_off_and_remembers_it()
    {
        Add("off", TweakState.Off, needsRestart: true);
        Add("on", TweakState.On);
        Add("newer", TweakState.Off, minBuild: WindowsBuild.Windows11);
        Add("other", TweakState.Off);

        Assert.Equal(CommandLine.Done, Run("--apply", Profile("off", "on", "newer", "future")));

        Assert.Equal(TweakState.On, _states["off"]);
        Assert.Equal(TweakState.Off, _states["newer"]);
        Assert.Equal(TweakState.Off, _states["other"]);
        Assert.Contains("Tweak on: already on", _output.ToString());
        Assert.Contains("Tweak newer: skipped, needs Windows 11", _output.ToString());
        Assert.Contains("future: skipped", _output.ToString());
        Assert.Contains("after a restart: Tweak off.", _output.ToString());
        Assert.Equal(["Tweak off"], History.Entries.Select(e => e.Name));
        _states["off"] = _states["on"] = TweakState.Off;
        Assert.Equal(["off"], Applied.FindReverted(_scripts, new FakeRegistry(), Originals).Select(r => r.Script.Id));
    }

    [Fact]
    public void A_failed_tweak_does_not_stop_the_others_but_shows_in_the_exit_code()
    {
        Add("bad", TweakState.Off, error: new InvalidOperationException("no luck"));
        Add("good", TweakState.Off);

        Assert.Equal(CommandLine.SomeFailed, Run("--apply", Profile("bad", "good")));

        Assert.Equal(TweakState.On, _states["good"]);
        Assert.Contains("Tweak bad: failed: no luck", _output.ToString());
        Assert.Contains("1 changed, 1 failed", _output.ToString());
    }

    [Fact]
    public void Revert_turns_off_only_what_is_on_and_forgets_it()
    {
        Add("on", TweakState.On);
        Add("off", TweakState.Off);
        Add("other", TweakState.On);
        Applied.Add(["on"], "1");

        Assert.Equal(CommandLine.Done, Run("--revert", Profile("on", "off")));

        Assert.Equal(TweakState.Off, _states["on"]);
        Assert.Equal(TweakState.On, _states["other"]);
        Assert.Equal(["Tweak on"], History.Entries.Select(e => e.Name));
        Assert.Empty(Applied.FindReverted(_scripts, new FakeRegistry(), Originals));
    }

    [Fact]
    public void Revert_leaves_a_tweak_that_is_partly_on_and_says_so()
    {
        Add("partial", TweakState.Partial);
        Assert.Equal(CommandLine.SomeFailed, Run("--revert", Profile("partial")));
        Assert.Equal(TweakState.Partial, _states["partial"]);
        Assert.Contains("Tweak partial: left as it is", _output.ToString());
    }

    [Fact]
    public void Reapply_turns_on_only_what_was_turned_on_with_KASPAR()
    {
        Add("reverted", TweakState.Off);
        Add("partial", TweakState.Partial);
        Add("still", TweakState.On);
        Add("never", TweakState.Off);
        Applied.Add(["reverted", "partial", "still"], "1");

        Assert.Equal(CommandLine.Done, Run("--reapply"));

        Assert.Equal(TweakState.On, _states["reverted"]);
        Assert.Equal(TweakState.On, _states["partial"]);
        Assert.Equal(TweakState.Off, _states["never"]);
        Assert.Contains("Tweak reverted: turned on again", _output.ToString());
        Assert.Contains("2 changed, 0 failed", _output.ToString());
        Assert.Equal(["Tweak partial", "Tweak reverted"], History.Entries.Select(e => e.Name).Order());

        Assert.Equal(CommandLine.Done, Run("--reapply"));
        Assert.Contains("still in place", _output.ToString());
    }

    /// <summary>A service that KASPAR turned off and Windows turned on again.</summary>
    private Func<(TweakState State, bool Undone)> AddUndoneService()
    {
        var (state, undone) = (TweakState.Off, true);
        _toolSettings.Add(new ScriptDefinition
        {
            Id = "service", Name = "Tool: turn off service", Description = "", Tag = ScriptTag.Safe, IsToolSetting = true,
            Detect = _ => state,
            Apply = () => (state, undone) = (TweakState.On, false),
            HasSavedChange = _ => state == TweakState.On,
            IsUndoneElsewhere = _ => undone, AcceptUndone = _ => undone = false,
            Revert = () => state = TweakState.Off,
        });
        return () => (state, undone);
    }

    [Fact]
    public void Reapply_turns_off_again_the_services_that_Windows_turned_on()
    {
        var service = AddUndoneService();
        Assert.Equal(CommandLine.Done, Run("--reapply"));
        Assert.Equal((TweakState.On, false), service());
        Assert.Contains("Tool: turn off service: done", _output.ToString());
    }

    [Theory]
    [InlineData("--revert")]
    [InlineData("--revert-all")]
    public void Reverting_accepts_that_Windows_turned_a_service_on_again(string command)
    {
        var service = AddUndoneService();
        string[] args = command == "--revert" ? [command, Profile("service")] : [command];
        Assert.Equal(CommandLine.Done, Run(args));
        Assert.Equal((TweakState.Off, false), service());
        Assert.Empty(History.Entries);
        Assert.Equal(command == "--revert", _output.ToString().Contains("Tool: turn off service: already undone"));
    }

    [Fact]
    public void Reapply_changes_nothing_when_there_is_an_obstacle()
    {
        Add("reverted", TweakState.Off);
        Applied.Add(["reverted"], "1");
        _obstacle = "KASPAR is open.";
        Assert.Equal(CommandLine.NotStarted, Run("--reapply"));
        Assert.Equal(TweakState.Off, _states["reverted"]);
    }

    [Fact]
    public void Revert_all_turns_off_only_what_was_turned_on_with_KASPAR()
    {
        Add("on", TweakState.On);
        Add("partial", TweakState.Partial);
        Add("already-off", TweakState.Off);
        Add("own", TweakState.On);
        Applied.Add(["on", "partial", "already-off"], "1");

        Assert.Equal(CommandLine.Done, Run("--revert-all"));

        Assert.Equal(TweakState.Off, _states["on"]);
        Assert.Equal(TweakState.Off, _states["partial"]);
        Assert.Equal(TweakState.On, _states["own"]);
        Assert.Contains("2 changed, 0 failed", _output.ToString());
        Assert.Equal(["Tweak on", "Tweak partial"], History.Entries.Select(e => e.Name).Order());
        Assert.Empty(Applied.FindReverted(_scripts, new FakeRegistry(), Originals));

        Assert.Equal(CommandLine.Done, Run("--revert-all"));
        Assert.Contains("Nothing that was changed with KASPAR is left to undo.", _output.ToString());
    }

    [Fact]
    public void Revert_all_also_takes_back_what_the_tools_changed()
    {
        var undone = new List<string>();
        ScriptDefinition Change(string name, Action undo) =>
            new() { Id = name, Name = name, Description = "", Tag = ScriptTag.Safe, Revert = undo };
        _toolChanges.Add(Change("DNS", () => throw new InvalidOperationException("no luck")));
        _toolChanges.Add(Change("Service", () => undone.Add("Service")));

        Assert.Equal(CommandLine.SomeFailed, Run("--revert-all"));

        Assert.Equal(["Service"], undone);
        Assert.Contains("DNS: failed: no luck", _output.ToString());
        Assert.Contains("Service: put back", _output.ToString());
        Assert.Contains("1 changed, 1 failed", _output.ToString());
    }

    [Fact]
    public void Revert_all_goes_on_after_a_failure_and_shows_it_in_the_exit_code()
    {
        Add("bad", TweakState.On, error: new InvalidOperationException("no luck"));
        Add("good", TweakState.On);
        Applied.Add(["bad", "good"], "1");
        Assert.Equal(CommandLine.SomeFailed, Run("--revert-all"));
        Assert.Equal(TweakState.Off, _states["good"]);
        Assert.Contains("Tweak bad: failed: no luck", _output.ToString());
    }

    [Fact]
    public void Revert_all_changes_nothing_when_there_is_an_obstacle()
    {
        Add("on", TweakState.On);
        Applied.Add(["on"], "1");
        _obstacle = "KASPAR is open.";
        Assert.Equal(CommandLine.NotStarted, Run("--revert-all"));
        Assert.Equal(TweakState.On, _states["on"]);
    }

    [Fact]
    public void Nothing_changes_when_there_is_an_obstacle()
    {
        Add("off", TweakState.Off);
        _obstacle = "KASPAR is open.";
        Assert.Equal(CommandLine.NotStarted, Run("--apply", Profile("off")));
        Assert.Equal(TweakState.Off, _states["off"]);
        Assert.Contains(_obstacle, _output.ToString());
    }

    [Fact]
    public void A_preset_works_in_place_of_a_file()
    {
        Add("mouseaccel", TweakState.Off);
        Assert.Equal(CommandLine.Done, Run("--apply", "gaming"));
        Assert.Equal(TweakState.On, _states["mouseaccel"]);
    }

    [Fact]
    public void An_exported_profile_can_be_applied()
    {
        Add("a", TweakState.On);
        Add("b", TweakState.Off);
        var path = Path.Combine(_dir, "export.json");
        Assert.Equal(CommandLine.Done, Run("--export", path));
        _states["a"] = TweakState.Off;
        Assert.Equal(CommandLine.Done, Run("--apply", path));
        Assert.Equal(TweakState.On, _states["a"]);
        Assert.Equal(TweakState.Off, _states["b"]);
    }

    [Fact]
    public void A_profile_also_sets_what_the_tools_can_change()
    {
        var states = new Dictionary<string, TweakState> { ["fax"] = TweakState.Off, ["own"] = TweakState.On, ["missing"] = TweakState.Unknown };
        var changed = new HashSet<string>();
        _toolSettings.AddRange(states.Keys.ToList().Select(id => new ScriptDefinition
        {
            Id = id, Name = $"Tool: turn off {id}", Description = "", Tag = ScriptTag.Safe, IsToolSetting = true,
            Detect = _ => states[id],
            Apply = () => { states[id] = TweakState.On; changed.Add(id); },
            HasSavedChange = _ => changed.Contains(id),
            Revert = () => { states[id] = TweakState.Off; changed.Remove(id); },
        }));

        Assert.Equal(CommandLine.Done, Run("--apply", Profile("fax", "own", "missing")));

        Assert.Equal(["fax"], changed);
        Assert.Contains("Tool: turn off fax: done", _output.ToString());
        Assert.Contains("Tool: turn off own: already done", _output.ToString());
        Assert.Contains("Tool: turn off missing: skipped, missing on this PC", _output.ToString());
        // The undo list of the tools looks after them, not the list of tweaks.
        states["fax"] = TweakState.Off;
        Assert.Empty(Applied.FindReverted(_toolSettings, new FakeRegistry(), Originals));
        states["fax"] = TweakState.On;

        var path = Path.Combine(_dir, "export.json");
        Assert.Equal(CommandLine.Done, Run("--export", path));
        Assert.Equal(["fax", "own"], TweakProfile.Parse(File.ReadAllText(path)).Tweaks);

        Assert.Equal(CommandLine.Done, Run("--revert", path));

        Assert.Equal(TweakState.Off, states["fax"]);
        Assert.Equal(TweakState.On, states["own"]);
        Assert.Contains("Tool: turn off fax: put back", _output.ToString());
        Assert.Contains("Tool: turn off own: left as it is", _output.ToString());
        Assert.DoesNotContain("not supported", _output.ToString());
    }

    /// <summary>A part of a backup that writes a file, or fails.</summary>
    private void AddPart(string name, bool suggested = true, bool fails = false, TweakProfile? profile = null) =>
        _parts.Add(new(name, "", suggested, (folder, log) =>
        {
            log($"busy with {name}");
            if (fails) throw new InvalidOperationException("no luck");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, name), "");
            return new BackupOutcome($"{name} done", NeedsRestart: name == "Drivers", Profile: profile);
        }));

    private string[] BackupFolders => Directory.GetDirectories(_dir, "KASPAR backup *");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_backup_holds_passwords_only_when_asked_for(bool all)
    {
        AddPart("Drivers");
        AddPart("Passwords", suggested: false);

        Assert.Equal(CommandLine.Done, all ? Run("--backup", _dir, "--ALL") : Run("--backup", _dir));

        var folder = Assert.Single(BackupFolders);
        Assert.Equal(all ? ["Drivers", "Passwords"] : ["Drivers"], Directory.GetFiles(folder).Select(Path.GetFileName).Order());
        Assert.Contains($"Saved in {folder}", _output.ToString());
        Assert.Contains("busy with Drivers", _output.ToString());
        Assert.Contains("Restart the PC", _output.ToString());
        Assert.Equal(!all, _output.ToString().Contains("Passwords: left out, add --all"));
        Assert.Equal("Back up", Assert.Single(History.Entries).Action);
    }

    [Fact]
    public void A_part_that_cannot_be_saved_does_not_stop_the_others_but_shows_in_the_exit_code()
    {
        AddPart("bad", fails: true);
        AddPart("good");
        Assert.Equal(CommandLine.SomeFailed, Run("--backup", _dir));
        Assert.True(File.Exists(Path.Combine(Assert.Single(BackupFolders), "good")));
        Assert.Contains("failed: no luck", _output.ToString());
        Assert.False(Assert.Single(History.Entries).Success);
    }

    [Fact]
    public void A_backup_goes_into_a_new_folder_each_time()
    {
        AddPart("a");
        var parent = Path.Combine(_dir, "new");
        Run("--backup", parent);
        Run("--backup", parent);
        Assert.Equal(2, Directory.GetDirectories(parent).Length);
    }

    [Fact]
    public void A_folder_that_cannot_be_created_starts_no_backup()
    {
        AddPart("a");
        var file = Path.Combine(_dir, "file");
        File.WriteAllText(file, "");
        Assert.Equal(CommandLine.NotStarted, Run("--backup", Path.Combine(file, "x")));
        Assert.DoesNotContain("busy with", _output.ToString());
        Assert.Empty(History.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Restore_finds_the_backup_and_turns_on_its_tweaks(bool inside)
    {
        Add("tweak", TweakState.Off);
        Add("other", TweakState.Off);
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "KASPAR backup 2027-01-01")).FullName;
        File.Move(Profile("tweak"), Path.Combine(folder, "kaspar-profile.json"));
        AddPart("Programs", suggested: false);
        AddPart("Settings", profile: TweakProfile.FromIds(["tweak"]));

        Assert.Equal(CommandLine.Done, Run("--restore", inside ? folder : _dir));

        Assert.Contains($"Backup: {folder}", _output.ToString());
        Assert.Contains("Programs: left out", _output.ToString());
        Assert.False(File.Exists(Path.Combine(folder, "Programs")));
        Assert.True(File.Exists(Path.Combine(folder, "Settings")));
        Assert.Equal(TweakState.On, _states["tweak"]);
        Assert.Equal(TweakState.Off, _states["other"]);
        Assert.Equal(["Tweak tweak", "Back Up for Reinstall"], History.Entries.Select(e => e.Name));
        // Like after --apply, KASPAR notices when Windows turns it off.
        _states["tweak"] = TweakState.Off;
        Assert.Single(Applied.FindReverted(_scripts, new FakeRegistry(), Originals));
    }

    [Fact]
    public void A_part_that_cannot_be_restored_does_not_stop_the_tweaks()
    {
        Add("tweak", TweakState.Off);
        File.Move(Profile("tweak"), Path.Combine(_dir, "kaspar-profile.json"));
        AddPart("Drivers", fails: true);
        AddPart("Settings", profile: TweakProfile.FromIds(["tweak"]));
        Assert.Equal(CommandLine.SomeFailed, Run("--restore", _dir));
        Assert.Equal(TweakState.On, _states["tweak"]);
    }

    [Fact]
    public void Nothing_is_saved_or_restored_when_there_is_an_obstacle()
    {
        File.Move(Profile("tweak"), Path.Combine(_dir, "kaspar-profile.json"));
        AddPart("a");
        _obstacle = "KASPAR is open.";
        Assert.Equal(CommandLine.NotStarted, Run("--backup", _dir));
        Assert.Equal(CommandLine.NotStarted, Run("--restore", _dir));
        Assert.Empty(BackupFolders);
        Assert.False(File.Exists(Path.Combine(_dir, "a")));
    }

    [Fact]
    public void Check_shows_every_finding_and_changes_nothing()
    {
        // Somebody who looks does not have to close KASPAR.
        _obstacle = "KASPAR is open.";
        _security =
        [
            new("Protection", [new("Firewall", SecurityLevel.Good, "On"), new("Remote Desktop", SecurityLevel.Note, "On")]),
            new("Changed", [new("bad\u001b[2J", SecurityLevel.Problem, "runs\r\n  OK  x", new(true, () => Assert.Fail("It must only look.")))]),
        ];
        Assert.Equal(CommandLine.SomeFailed, Run("--check"));
        var lines = _output.ToString().Split(Environment.NewLine);
        Assert.Equal(
            ["Protection", "  OK       Firewall: On", "  Note     Remote Desktop: On", "Changed", "  PROBLEM  bad [2J: runs    OK  x"], lines[..5]);
        Assert.StartsWith("Done: 1 problem(s), 0 not checked.", lines[5]);
        Assert.Empty(History.Entries);
    }

    [Fact]
    public void Check_fails_only_for_problems_and_for_what_it_could_not_look_at()
    {
        _security = [new("a", [new("b", SecurityLevel.Note, "c")])];
        Assert.Equal(CommandLine.Done, Run("--check"));
        _security = [new("a", [SecurityFinding.NotChecked("Exclusions", "no access")])];
        Assert.Equal(CommandLine.SomeFailed, Run("--check"));
        Assert.Contains("UNKNOWN  Exclusions: Could not be checked: no access", _output.ToString());
    }

    private void AddArea(string name, bool suggested, List<string> cleaned, int skipped = 0, bool fails = false) =>
        _areas.Add(new(name, "", suggested, _ => throw new InvalidOperationException("It must not be measured."), () =>
        {
            if (fails) throw new InvalidOperationException("no luck");
            cleaned.Add(name);
            return new CleanupResult(3 * 1024 * 1024, skipped);
        }));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Clean_empties_the_Recycle_Bin_only_when_asked_for(bool all)
    {
        var cleaned = new List<string>();
        AddArea("Temporary files", true, cleaned, skipped: 2);
        AddArea("Recycle Bin", false, cleaned);

        Assert.Equal(CommandLine.Done, all ? Run("--clean", "--ALL") : Run("--clean"));

        Assert.Equal(all ? ["Temporary files", "Recycle Bin"] : ["Temporary files"], cleaned);
        Assert.Contains("Temporary files: freed 3.0 MB, 2 file(s) in use were left", _output.ToString());
        Assert.Equal(!all, _output.ToString().Contains("Recycle Bin: left out, add --all"));
        Assert.Equal("Free Up Space", Assert.Single(History.Entries).Name);
    }

    [Fact]
    public void A_folder_that_cannot_be_cleaned_does_not_stop_the_others_but_shows_in_the_exit_code()
    {
        var cleaned = new List<string>();
        AddArea("bad", true, cleaned, fails: true);
        AddArea("good", true, cleaned);
        Assert.Equal(CommandLine.SomeFailed, Run("--clean"));
        Assert.Equal(["good"], cleaned);
        Assert.Contains("failed: no luck", _output.ToString());
        Assert.False(Assert.Single(History.Entries).Success);
    }

    private static ProgramUpdate Update(string id, bool suggested = true, string? name = null) =>
        new(new WingetProgram(id, "winget"), name ?? id, "1.0", "2.0", suggested);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Programs_that_update_themselves_are_updated_only_when_asked_for(bool all)
    {
        var updated = new List<string>();
        _findUpdates = () => [Update("a.a", name: "A\u001b[2J"), Update("b.b", suggested: false)];
        _update = u => { updated.Add(u.Program.Id); return u.Program.Id == "a.a"; };

        Assert.Equal(CommandLine.Done, all ? Run("--update-programs", "--all") : Run("--update-programs"));

        Assert.Equal(all ? ["a.a", "b.b"] : ["a.a"], updated);
        Assert.Contains("updated A [2J 1.0 to 2.0", _output.ToString());
        Assert.Contains("Restart the PC to finish.", _output.ToString());
        Assert.Equal(!all, _output.ToString().Contains("b.b 1.0 to 2.0: left out, add --all"));
        Assert.Equal("Update Programs", Assert.Single(History.Entries).Name);
    }

    [Fact]
    public void A_program_that_cannot_be_updated_does_not_stop_the_others_but_shows_in_the_exit_code()
    {
        var updated = new List<string>();
        _findUpdates = () => [Update("bad"), Update("good")];
        _update = u =>
        {
            if (u.Program.Id == "bad") throw new InvalidOperationException("is open, close it first");
            updated.Add(u.Program.Id);
            return false;
        };
        Assert.Equal(CommandLine.SomeFailed, Run("--update-programs"));
        Assert.Equal(["good"], updated);
        Assert.Contains("failed: is open, close it first", _output.ToString());
    }

    [Fact]
    public void Without_updates_or_without_winget_nothing_is_written_to_the_history()
    {
        Assert.Equal(CommandLine.Done, Run("--update-programs"));
        Assert.Contains("No updates found.", _output.ToString());
        _findUpdates = () => throw new InvalidOperationException("winget is missing");
        Assert.Equal(CommandLine.NotStarted, Run("--update-programs"));
        Assert.Contains("winget is missing", _output.ToString());
        Assert.Empty(History.Entries);
    }

    [Fact]
    public void Nothing_is_deleted_or_updated_when_there_is_an_obstacle()
    {
        AddArea("bad", true, [], fails: true);
        _findUpdates = () => throw new InvalidOperationException("It must not look.");
        _obstacle = "KASPAR is open.";
        Assert.Equal(CommandLine.NotStarted, Run("--clean"));
        Assert.Equal(CommandLine.NotStarted, Run("--update-programs"));
        Assert.DoesNotContain("failed", _output.ToString());
        Assert.DoesNotContain("It must not look.", _output.ToString());
    }

    // ─── Health and repairs ─────────────────────────────────────────────────

    [Theory]
    [InlineData((int)SecurityLevel.Good, CommandLine.Done, "  OK       Disk: fine")]
    [InlineData((int)SecurityLevel.Note, CommandLine.Done, "  Note     Disk: fine")]
    [InlineData((int)SecurityLevel.Problem, CommandLine.SomeFailed, "  PROBLEM  Disk: fine")]
    public void Health_runs_while_KASPAR_is_open_and_shows_problems_in_the_exit_code(int level, int expected, string line)
    {
        _obstacle = "KASPAR is open.";
        _health = [new("Drives", [new("Disk", (SecurityLevel)level, "fine")])];
        Assert.Equal(expected, Run("--health"));
        Assert.Contains(line, _output.ToString());
        Assert.Empty(History.Entries);
    }

    [Theory]
    [InlineData((int)SecurityLevel.Note, CommandLine.Done, "  Note     Wi-Fi: weak")]
    [InlineData((int)SecurityLevel.Problem, CommandLine.SomeFailed, "  PROBLEM  Wi-Fi: weak")]
    public void Connection_says_what_is_wrong_and_shows_problems_in_the_exit_code(int level, int expected, string line)
    {
        _obstacle = "KASPAR is open.";
        _connection = () => new("Move closer to the router.", ConnectionHelp.None, [new("Network", [new("Wi-Fi", (SecurityLevel)level, "weak")])]);
        Assert.Equal(expected, Run("--connection"));
        Assert.Contains(line, _output.ToString());
        Assert.Contains("Move closer to the router.", _output.ToString());
    }

    [Fact]
    public void A_connection_that_cannot_be_checked_is_not_reported_as_fine()
    {
        _connection = () => throw new System.Net.NetworkInformation.NetworkInformationException(5);
        Assert.Equal(CommandLine.NotStarted, Run("--connection"));
        Assert.Contains("could not be checked", _output.ToString());
    }

    [Theory]
    [InlineData((int)SecurityLevel.Note, CommandLine.Done)]
    [InlineData((int)SecurityLevel.Problem, CommandLine.SomeFailed)]
    public void Slow_says_what_is_busy_and_shows_problems_in_the_exit_code(int level, int expected)
    {
        _obstacle = "KASPAR is open.";
        _slow = () => new("The memory is full.", [new("Memory", [new("In use", (SecurityLevel)level, "15 GB of 16 GB")])]);
        Assert.Equal(expected, Run("--slow"));
        Assert.Contains("In use: 15 GB of 16 GB", _output.ToString());
        Assert.Contains("The memory is full.", _output.ToString());
        Assert.Empty(History.Entries);
    }

    [Fact]
    public void A_PC_that_cannot_be_measured_is_not_reported_as_fine()
    {
        _slow = () => throw new InvalidOperationException("no answer");
        Assert.Equal(CommandLine.NotStarted, Run("--slow"));
        Assert.Contains("could not be checked: no answer", _output.ToString());
    }

    [Fact]
    public void Health_shows_the_letter_of_a_drive_with_one_colon()
    {
        _health = [new("Free space", [new("C:", SecurityLevel.Good, "9 GB free")])];
        Run("--health");
        Assert.Contains(" C: 9 GB free", _output.ToString());
    }

    [Fact]
    public void Health_that_is_not_known_is_not_reported_as_fine()
    {
        _health = [new("Drives", [SecurityFinding.NotChecked("Drives", "no answer")])];
        Assert.Equal(CommandLine.SomeFailed, Run("--health"));
        Assert.Contains("0 problem(s), 1 not checked", _output.ToString());
    }

    private readonly List<string> _repaired = [];

    private void AddRepair(string id, Exception? error = null, bool needsRestart = false) =>
        _repairs.Add(new Repair(id, $"Problem {id}", "What it does", percent =>
        {
            if (error is not null) throw error;
            foreach (var p in new[] { 3, 12, 15, 20, 100 }) percent(p);
            _repaired.Add(id);
        }, needsRestart));

    [Fact]
    public void Fix_repairs_only_what_was_asked_for_and_goes_on_after_a_failure()
    {
        AddRepair("bad", new InvalidOperationException("no luck"));
        AddRepair("good", needsRestart: true);
        AddRepair("other");

        Assert.Equal(CommandLine.SomeFailed, Run("--fix", "bad", "GOOD", "good"));

        Assert.Equal(["good"], _repaired);
        Assert.Contains("failed: no luck", _output.ToString());
        Assert.Contains("Restart the PC to finish.", _output.ToString());
        Assert.Equal(["12%", "20%", "100%"], _output.ToString().Split('\n').Select(l => l.Trim()).Where(l => l.EndsWith('%')));
        Assert.Equal("Fix Problems", Assert.Single(History.Entries).Name);
    }

    [Fact]
    public void Fix_starts_nothing_if_one_name_is_wrong()
    {
        AddRepair("good");
        Assert.Equal(CommandLine.NotStarted, Run("--fix", "good", "godo"));
        Assert.Empty(_repaired);
        Assert.Contains("godo: KASPAR does not know", _output.ToString());
        Assert.Contains("Problem good. What it does", _output.ToString());
    }

    [Fact]
    public void Fix_needs_the_same_as_the_window()
    {
        AddRepair("good");
        _obstacle = "This needs administrator rights.";
        Assert.Equal(CommandLine.NotStarted, Run("--fix", "good"));
        Assert.Empty(_repaired);
    }

    [Fact]
    public void Every_repair_has_a_name_for_the_command_line()
    {
        Assert.All(Repairs.All, r => Assert.Matches("^[a-z]+(-[a-z]+)*$", r.Id));
        Assert.Distinct(Repairs.All.Select(r => r.Id));
    }

    private readonly List<(string Id, bool Everyone)> _uninstalled = [];

    private void AddApps(params string[] ids)
    {
        _findApps = () => ids.Select(id => new AppPackage($"{id}_1_x64__abc", id, $"{id}_abc", $"Name of {id}", "", false, true)).ToList();
        _uninstall = (app, everyone) =>
        {
            if (app.Id == "Some.Broken") throw new InvalidOperationException("no luck");
            _uninstalled.Add((app.Id, everyone));
        };
    }

    [Fact]
    public void Apps_are_listed_while_KASPAR_is_open_and_stay()
    {
        AddApps("Microsoft.BingNews", "Some.Editor");
        _obstacle = "KASPAR is open.";
        Assert.Equal(CommandLine.Done, Run("--uninstall-apps"));
        Assert.Matches(@"(?m)^often-removed +Microsoft\.BingNews +Name of Microsoft\.BingNews", _output.ToString());
        Assert.Matches(@"(?m)^ +Some\.Editor +Name of Some\.Editor", _output.ToString());
        Assert.Empty(_uninstalled);
        Assert.Empty(History.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_the_named_apps_are_uninstalled_and_a_missing_one_is_skipped(bool everyone)
    {
        AddApps("Microsoft.BingNews", "Some.Editor", "Some.Editor.Extra");
        string[] args = ["--uninstall-apps", "some.editor", "Not.There", "Some.Editor"];
        Assert.Equal(CommandLine.Done, Run(everyone ? [.. args, "--everyone"] : args));
        Assert.Equal([("Some.Editor", everyone)], _uninstalled);
        Assert.Contains("Not.There: skipped", _output.ToString());
        var entry = Assert.Single(History.Entries);
        Assert.Equal("Uninstall Apps", entry.Name);
        Assert.Equal("uninstalled Name of Some.Editor" + (everyone ? " for all accounts" : ""), entry.Message);
    }

    [Fact]
    public void Often_removed_apps_can_be_uninstalled_together_with_others()
    {
        AddApps("Microsoft.BingNews", "king.com.CandyCrushSaga", "Some.Broken", "Some.Editor", "Some.Player");
        Assert.Equal(CommandLine.SomeFailed, Run("--uninstall-apps", "often-removed", "Some.Broken", "Some.Player", "Microsoft.BingNews"));
        Assert.Equal(["Microsoft.BingNews", "king.com.CandyCrushSaga", "Some.Player"], _uninstalled.Select(u => u.Id));
        Assert.Contains("failed: no luck", _output.ToString());
        Assert.False(Assert.Single(History.Entries).Success);
    }

    [Fact]
    public void Without_a_list_or_with_an_obstacle_no_app_is_uninstalled()
    {
        AddApps("Some.Editor");
        _obstacle = "This needs administrator rights.";
        Assert.Equal(CommandLine.NotStarted, Run("--uninstall-apps", "Some.Editor"));
        _obstacle = null;
        _findApps = () => throw new InvalidOperationException("no answer");
        Assert.Equal(CommandLine.NotStarted, Run("--uninstall-apps", "Some.Editor"));
        Assert.Equal(CommandLine.NotStarted, Run("--uninstall-apps"));
        Assert.Contains("no answer", _output.ToString());
        Assert.Empty(_uninstalled);
        Assert.Empty(History.Entries);
    }

    private static InstalledUpdate Installed(string key, string name) => new($"Package_for_{key}", key, name, new DateTime(2024, 12, 11), false);

    [Fact]
    public void Shows_why_updates_fail_and_which_can_be_uninstalled()
    {
        _obstacle = "KASPAR is open.";
        _updates = () => new("One thing needs your attention.",
            [new("Failed", [new("KB1\n  OK", SecurityLevel.Problem, "Failed once")])], [Installed("KB2", "Update\u001b[2J")]);

        Assert.Equal(CommandLine.SomeFailed, Run("--updates", "check"));

        Assert.Contains("PROBLEM  KB1   OK: Failed once", _output.ToString());
        Assert.Contains("KB2                  2024-12-11 Update [2J", _output.ToString());
        Assert.Contains("1 problem(s), 0 not checked. One thing needs your attention.", _output.ToString());
        Assert.Empty(History.Entries);

        _updates = () => new("Windows gets its updates.", [], null);
        Assert.Equal(CommandLine.Done, Run("--updates", "check"));
        _updates = () => throw new InvalidOperationException("no answer");
        Assert.Equal(CommandLine.NotStarted, Run("--updates", "check"));
    }

    [Fact]
    public void Uninstalls_only_the_named_update_and_warns_that_it_comes_back()
    {
        var removed = new List<string>();
        _updates = () => new("", [], [Installed("KB1", "First"), Installed("KB12", "Second")]);
        _uninstallUpdate = (u, _) => { removed.Add(u.Key); return true; };

        Assert.Equal(CommandLine.Done, Run("--updates", "uninstall", "kb12"));

        Assert.Equal(["KB12"], removed);
        Assert.Contains("uninstalled Second", _output.ToString());
        Assert.Contains("Restart the PC to finish.", _output.ToString());
        Assert.Contains("Windows will install it again.", _output.ToString());
        Assert.Equal(["Update Problems"], History.Entries.Select(e => e.Name));

        Assert.Equal(CommandLine.Done, Run("--updates", "uninstall", "KB3"));
        Assert.Contains("KB3: skipped", _output.ToString());
        Assert.Single(removed);
    }

    [Fact]
    public void An_update_that_cannot_be_uninstalled_shows_in_the_exit_code()
    {
        _updates = () => new("", [], [Installed("KB1", "First")]);
        _uninstallUpdate = (_, _) => throw new InvalidOperationException("It is permanent.");
        Assert.Equal(CommandLine.SomeFailed, Run("--updates", "uninstall", "KB1"));
        Assert.Contains("failed: It is permanent.", _output.ToString());
        Assert.DoesNotContain("install it again", _output.ToString());

        _updates = () => new("", [], null);
        Assert.Equal(CommandLine.NotStarted, Run("--updates", "uninstall", "KB1"));
        _obstacle = "KASPAR is open.";
        _updates = () => throw new InvalidOperationException("It must not look.");
        Assert.Equal(CommandLine.NotStarted, Run("--updates", "uninstall", "KB1"));
    }

    private static FileUser FileUser(int id, string name, FileUserKind kind = FileUserKind.Program) =>
        new(id, 1, name, null, kind, kind == FileUserKind.Service ? ["Backup"] : [], ["a.txt"], 1);

    [Fact]
    public void Shows_who_uses_a_file_and_closes_nothing()
    {
        _obstacle = "KASPAR is open.";
        var asked = "";
        _fileUsers = path => { asked = path; return new(path, [FileUser(7, "a\n.exe"), FileUser(8, "b.exe", FileUserKind.Service)], 1, 0); };
        _endFileUser = _ => throw new InvalidOperationException("It must not close anything.");

        Assert.Equal(CommandLine.SomeFailed, Run("--in-use", "a.txt"));

        Assert.Equal(Path.GetFullPath("a.txt"), asked);
        Assert.Contains("7       a .exe: Uses a.txt", _output.ToString());
        Assert.Contains("Background service: Backup.", _output.ToString());
        Assert.Contains("2 programs use this.", _output.ToString());
        Assert.Empty(History.Entries);

        _fileUsers = path => new(path, [], 1, 0);
        Assert.Equal(CommandLine.Done, Run("--in-use", "a.txt"));
        _fileUsers = path => new(path, [], 2, 1);
        Assert.Equal(CommandLine.SomeFailed, Run("--in-use", "a.txt"));
        _fileUsers = _ => throw new InvalidOperationException("no answer");
        Assert.Equal(CommandLine.NotStarted, Run("--in-use", "a.txt"));
    }

    [Fact]
    public void Ends_the_programs_that_use_a_file_and_looks_again()
    {
        var left = new List<FileUser> { FileUser(7, "a.exe"), FileUser(8, "b.exe") };
        _fileUsers = path => new(path, left.ToList(), 1, 0);
        _endFileUser = user => left.Remove(user);

        Assert.Equal(CommandLine.Done, Run("--in-use", "a.txt", "--end"));
        Assert.Empty(left);
        Assert.Contains("No program uses this.", _output.ToString());
        Assert.Equal(["File in Use"], History.Entries.Select(e => e.Name));

        // A service stays, and the exit code says that the file is still not free.
        left.AddRange([FileUser(7, "a.exe"), FileUser(9, "c.exe", FileUserKind.Service)]);
        Assert.Equal(CommandLine.SomeFailed, Run("--in-use", "a.txt", "--end"));
        Assert.Equal([9], left.Select(u => u.Id));
    }

    [Fact]
    public void Ends_no_program_for_a_file_of_Windows_or_while_KASPAR_is_open()
    {
        _fileUsers = path => new(path, [FileUser(7, "a.exe")], 1, 0, OnlyShow: true);
        _endFileUser = _ => throw new InvalidOperationException("It must not close anything.");
        Assert.Equal(CommandLine.SomeFailed, Run("--in-use", "a.txt", "--end"));
        Assert.Empty(History.Entries);

        _obstacle = "KASPAR is open.";
        _fileUsers = _ => throw new InvalidOperationException("It must not look.");
        Assert.Equal(CommandLine.NotStarted, Run("--in-use", "a.txt", "--end"));
    }

    private FakeFirewall Firewall => new(_registry);

    private IEnumerable<string> Blocked => BlockedPrograms.List(_registry).Select(p => p.Path);

    [Fact]
    public void Lists_the_programs_that_are_blocked_or_connected()
    {
        _obstacle = "KASPAR is open.";
        BlockedPrograms.Block(@"C:\Games\game.exe", _registry, Firewall.Run);
        _findConnected = () => [new(@"C:\Games\Game.exe", 1, null), new(@"C:\chat.exe", 2, null)];

        Assert.Equal(CommandLine.Done, Run("--internet"));

        Assert.Equal([@"Blocked    C:\Games\game.exe", @"Connected  C:\chat.exe", "1 program(s) blocked."],
            _output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.Empty(History.Entries);

        _findConnected = () => throw new InvalidOperationException("no answer");
        Assert.Equal(CommandLine.NotStarted, Run("--internet"));
    }

    [Fact]
    public void Allows_programs_by_name_or_path_and_skips_the_others()
    {
        foreach (var path in new[] { @"C:\Games\game.exe", @"D:\game.exe", @"C:\chat.exe", @"C:\mail.exe" })
        {
            BlockedPrograms.Block(path, _registry, Firewall.Run);
        }

        Assert.Equal(CommandLine.Done, Run("--internet", "allow", "GAME.exe", @"D:\game.exe", @"c:\chat.exe", "other.exe"));

        Assert.Equal([@"C:\mail.exe"], Blocked);
        Assert.Contains("other.exe: skipped, not blocked with KASPAR", _output.ToString());
        Assert.Equal(["Block Internet Access"], History.Entries.Select(e => e.Name));
        Assert.DoesNotContain("failed", _output.ToString());
    }

    [Fact]
    public void A_program_that_cannot_be_blocked_shows_in_the_exit_code()
    {
        Assert.Equal(CommandLine.SomeFailed, Run("--internet", "block", "notes.txt"));
        Assert.Contains("failed: ", _output.ToString());
        Assert.Empty(Blocked);

        _obstacle = "KASPAR is open.";
        Assert.Equal(CommandLine.NotStarted, Run("--internet", "block", "game.exe"));
        Assert.Equal(CommandLine.NotStarted, Run("--internet", "allow", "game.exe"));
    }

    private DateTimeOffset? PausedUntil => WindowsUpdates.PausedUntil(_registry, DateTimeOffset.Now);

    [Theory]
    [InlineData("14", 14, false)]
    [InlineData("92", 92, true)]
    public void Updates_can_be_paused_and_resumed(string days, int expected, bool isLong)
    {
        Assert.Equal(CommandLine.Done, Run("--updates", "pause", days));
        Assert.InRange((PausedUntil!.Value - DateTimeOffset.Now).TotalDays, expected - 0.1, expected);
        Assert.Equal(isLong, _output.ToString().Contains("longer than Windows offers"));
        // Revert everything has to find it, like a pause from the window.
        Assert.NotNull(WindowsUpdates.PausedByKaspar(_registry, Originals, DateTimeOffset.Now));

        Run("--updates");
        Assert.Contains("Updates are paused until ", _output.ToString());
        Assert.Equal(CommandLine.Done, Run("--updates", "RESUME"));
        Assert.Empty(_registry.Values);
        Assert.Equal(["Windows Updates", "Windows Updates"], History.Entries.Select(e => e.Name));
    }

    private void Install(string release) =>
        _registry.Values[(Microsoft.Win32.RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DisplayVersion")] = release;

    [Fact]
    public void Windows_can_be_kept_on_its_version_and_let_go()
    {
        Install("22H2");
        Assert.Equal(CommandLine.Done, Run("--updates", "stay"));
        Assert.Equal(CommandLine.Done, Run("--updates", "stay"));
        Assert.Equal(new WindowsVersion("Windows 10", "22H2"), WindowsUpdates.LockedByKaspar(_registry, Originals));
        Run("--updates");
        Assert.Contains("Windows stays on Windows 10 22H2.", _output.ToString());

        Assert.Equal(CommandLine.Done, Run("--updates", "move-on"));
        Assert.Null(WindowsUpdates.Locked(_registry));
        Assert.Contains("may move to a newer version again", _output.ToString());
    }

    [Fact]
    public void A_policy_for_another_version_comes_back_and_the_output_says_so()
    {
        var other = new WindowsVersion("Windows 10", "21H2");
        WindowsUpdates.Lock(other, _registry, new OriginalValueStore(Path.Combine(_dir, "of-somebody-else.json")));
        Install("22H2");
        Run("--updates", "stay");
        Assert.Equal(CommandLine.Done, Run("--updates", "move-on"));
        Assert.Equal(other, WindowsUpdates.Locked(_registry));
        Assert.Contains("the policy for Windows 10 21H2 from before is back", _output.ToString());
    }

    [Fact]
    public void Updates_that_cannot_be_changed_show_in_the_exit_code()
    {
        // Without an installed version: a Windows 10 from before 20H2.
        Assert.Equal(CommandLine.SomeFailed, Run("--updates", "stay"));
        _registry.Refuses = (_, _) => true;
        Assert.Equal(CommandLine.SomeFailed, Run("--updates", "pause", "7"));
        Assert.All(History.Entries, e => Assert.False(e.Success));
        _registry.Refuses = (_, _) => false;
        _obstacle = "This needs administrator rights.";
        Assert.Equal(CommandLine.NotStarted, Run("--updates", "pause", "7"));
        Assert.Empty(_registry.Values);
    }

    [Fact]
    public void The_help_names_the_longest_pause()
    {
        Run("--help");
        Assert.Contains($"for up to {CommandLine.MaxPauseDays} days", _output.ToString());
    }

    // ─── Windows features ───────────────────────────────────────────────────

    private static FeatureState Feature(string id, bool isOn, bool isPending = false) =>
        new(OptionalFeatures.Known.Single(f => f.Id == id), isOn, isPending);

    [Fact]
    public void Features_are_listed_while_KASPAR_is_open()
    {
        _obstacle = "KASPAR is open.";
        _findFeatures = () => [Feature("NetFx3", true), Feature("TelnetClient", false, isPending: true)];
        Assert.Equal(CommandLine.Done, Run("--features"));
        Assert.Matches(@"On +NetFx3 +\.NET Framework 3\.5\r?\nOff +TelnetClient +Telnet Client \(after the next restart\)", _output.ToString());
        Assert.Empty(History.Entries);
    }

    [Fact]
    public void Only_the_named_features_change_and_what_they_were_is_remembered()
    {
        List<(string, bool)> changed = [];
        _findFeatures = () => [Feature("NetFx3", true), Feature("TelnetClient", false), Feature("WorkFolders-Client", false)];
        _setFeature = (feature, on, percent) =>
        {
            changed.Add((feature.Id, on));
            percent(4);
            percent(52);
            percent(55);
            return true;
        };

        Assert.Equal(CommandLine.Done, Run("--features", "ON", "telnetclient", "NetFx3", "Recall", "TelnetClient"));

        Assert.Equal([("TelnetClient", true)], changed);
        var output = _output.ToString();
        Assert.Contains(".NET Framework 3.5: already on", output);
        Assert.Contains("Recall: skipped, not part of this Windows", output);
        Assert.Contains("turned on Telnet Client", output);
        Assert.Contains("52%", output);
        Assert.DoesNotContain("55%", output);
        Assert.Contains("Restart the PC to finish.", output);
        Assert.Equal(["Windows Features"], History.Entries.Select(e => e.Name));
        // For Undo in the window and for --revert-all.
        Assert.Equal("TelnetClient", Assert.Single(OptionalFeatures.Changed(Originals, () => [Feature("TelnetClient", true)])).Feature.Id);
    }

    [Fact]
    public void A_feature_that_cannot_be_changed_does_not_stop_the_others_but_shows_in_the_exit_code()
    {
        _findFeatures = () => [Feature("NetFx3", true), Feature("TelnetClient", true)];
        _setFeature = (feature, _, _) => feature.Id == "NetFx3" ? throw new InvalidOperationException("no luck") : false;
        Assert.Equal(CommandLine.SomeFailed, Run("--features", "off", "NetFx3", "TelnetClient"));
        Assert.Contains("failed: no luck", _output.ToString());
        Assert.Contains("turned off Telnet Client", _output.ToString());
    }

    [Fact]
    public void A_wrong_name_an_obstacle_or_a_missing_list_changes_no_feature()
    {
        _findFeatures = () => [Feature("TelnetClient", false)];
        _setFeature = (_, _, _) => throw new InvalidOperationException("It must not be changed.");
        Assert.Equal(CommandLine.NotStarted, Run("--features", "on", "TelnetClient", "Telnet"));
        Assert.Contains("Telnet: KASPAR does not know this feature.", _output.ToString());

        _obstacle = "KASPAR is open.";
        Assert.Equal(CommandLine.NotStarted, Run("--features", "on", "TelnetClient"));

        _obstacle = null;
        _findFeatures = () => throw new InvalidOperationException("no access");
        Assert.Equal(CommandLine.NotStarted, Run("--features", "on", "TelnetClient"));
        Assert.Equal(CommandLine.NotStarted, Run("--features"));
        Assert.Contains("no access", _output.ToString());
        Assert.Empty(History.Entries);
    }

    // ─── Startup apps ───────────────────────────────────────────────────────

    private static StartupApp Startup(string name, bool enabled, RegistryHive hive = RegistryHive.CurrentUser) =>
        new(name, $"{name}.exe", enabled, hive, @"Approved\Run", name);

    [Fact]
    public void Startup_apps_are_listed_while_KASPAR_is_open()
    {
        _obstacle = "KASPAR is open.";
        _findStartupApps = () => [Startup("Steam", true), Startup("Two\nlines", false)];
        Assert.Equal(CommandLine.Done, Run("--startup"));
        Assert.Matches(@"On +Steam +Steam\.exe\r?\nOff +Two lines +Two lines\.exe\r?\n1 of 2 program", _output.ToString());
        Assert.Empty(History.Entries);
    }

    [Fact]
    public void Only_the_named_startup_apps_change()
    {
        List<(string, RegistryHive, bool)> changed = [];
        _findStartupApps = () =>
        [
            Startup("My Chat", true), Startup("My Chat", true, RegistryHive.LocalMachine), Startup("Steam", false), Startup("Other", true),
        ];
        _setStartupApp = (app, on) => changed.Add((app.Name, app.Hive, on));

        Assert.Equal(CommandLine.Done, Run("--startup", "OFF", "my chat", "Steam", "Gone", "My Chat"));

        Assert.Equal([("My Chat", RegistryHive.CurrentUser, false), ("My Chat", RegistryHive.LocalMachine, false)], changed);
        Assert.Contains("Steam: already off", _output.ToString());
        Assert.Contains("Gone: skipped, not in the list", _output.ToString());
        Assert.Contains("turned off My Chat", _output.ToString());
        Assert.Equal(["Startup Apps"], History.Entries.Select(e => e.Name));
    }

    [Fact]
    public void A_startup_app_that_cannot_be_changed_does_not_stop_the_others_but_shows_in_the_exit_code()
    {
        _findStartupApps = () => [Startup("bad", false), Startup("good", false)];
        _setStartupApp = (app, _) => { if (app.Name == "bad") throw new InvalidOperationException("no luck"); };
        Assert.Equal(CommandLine.SomeFailed, Run("--startup", "on", "bad", "good"));
        Assert.Contains("failed: no luck", _output.ToString());
        Assert.Contains("turned on good", _output.ToString());
    }

    [Fact]
    public void An_obstacle_or_a_missing_list_changes_no_startup_app()
    {
        _findStartupApps = () => [Startup("Steam", true)];
        _setStartupApp = (_, _) => Assert.Fail("It must not be changed.");
        _obstacle = "KASPAR is open.";
        Assert.Equal(CommandLine.NotStarted, Run("--startup", "off", "Steam"));

        _obstacle = null;
        _findStartupApps = () => throw new InvalidOperationException("no access");
        Assert.Equal(CommandLine.NotStarted, Run("--startup", "off", "Steam"));
        Assert.Equal(CommandLine.NotStarted, Run("--startup"));
        Assert.Contains("no access", _output.ToString());
    }

    [Fact]
    public void List_shows_ids_and_states()
    {
        Add("a", TweakState.On);
        Add("b", TweakState.Off, minBuild: WindowsBuild.Windows11);
        Assert.Equal(CommandLine.Done, Run("--list"));
        Assert.Matches(@"On +a +Tweak a\r?\nN/A +b +Tweak b", _output.ToString());
    }

    [Theory]
    [InlineData("--apply")]
    [InlineData("--apply", "Power", "user")]
    [InlineData("--apply", "no-such-file.json")]
    [InlineData("--apply", "")]
    [InlineData("--list", "x")]
    [InlineData("--check", "x")]
    [InlineData("--health", "x")]
    [InlineData("--connection", "x")]
    [InlineData("--slow", "x")]
    [InlineData("--in-use")]
    [InlineData("--in-use", "--end")]
    [InlineData("--in-use", "")]
    [InlineData("--in-use", "a.txt", "b.txt")]
    [InlineData("--in-use", "E:\" --end")]
    [InlineData("--fix")]
    [InlineData("--clean", "x")]
    [InlineData("--clean", "--all", "x")]
    [InlineData("--update-programs", "x")]
    [InlineData("--uninstall-apps", "--everyone")]
    [InlineData("--uninstall-apps", "often-removed", "--evryone")]
    [InlineData("--uninstall-apps", "")]
    [InlineData("--features", "x")]
    [InlineData("--features", "on")]
    [InlineData("--features", "TelnetClient", "on")]
    [InlineData("--startup", "x")]
    [InlineData("--startup", "off")]
    [InlineData("--startup", "off", "")]
    [InlineData("--startup", "off", "Steam", "--all")]
    [InlineData("--internet", "x")]
    [InlineData("--internet", "block")]
    [InlineData("--internet", "allow", "")]
    [InlineData("--internet", "block", "a.exe", "--all")]
    [InlineData("--updates", "check", "x")]
    [InlineData("--updates", "uninstall")]
    [InlineData("--updates", "x")]
    [InlineData("--updates", "pause")]
    [InlineData("--updates", "pause", "0")]
    [InlineData("--updates", "pause", "-7")]
    [InlineData("--updates", "pause", "93")]
    [InlineData("--updates", "resume", "7")]
    [InlineData("--reapply", "x")]
    [InlineData("--revert-all", "x")]
    [InlineData("--backup")]
    [InlineData("--backup", "folder", "--everything")]
    [InlineData("--backup", "E:\" --all")]
    [InlineData("--backup", "")]
    [InlineData("--restore")]
    [InlineData("--restore", "no-such-folder")]
    [InlineData("--restore", "no-such-folder", "--all", "x")]
    public void Wrong_use_starts_nothing(params string[] args)
    {
        Assert.Equal(CommandLine.NotStarted, Run(args));
        Assert.NotEmpty(_output.ToString());
    }

    [Fact]
    public void A_file_that_is_no_profile_starts_nothing()
    {
        var path = Path.Combine(_dir, "other.json");
        File.WriteAllText(path, "{}");
        Assert.Equal(CommandLine.NotStarted, Run("--revert", path));
        Assert.Contains("not a KASPAR profile", _output.ToString());
    }
}
