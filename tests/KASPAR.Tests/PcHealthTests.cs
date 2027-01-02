using KASPAR.Services;
using KASPAR.Services.Tweaks;
using Xunit;

namespace KASPAR.Tests;

public sealed class PcHealthTests
{
    private const long GB = 1024L * 1024 * 1024;
    private const string Key = "111111-222222-333333-444444-555555-666666-777777-888888";

    private static readonly PhysicalDrive Healthy = new("Good disk ", "C", 500 * GB, 4, 17, 0, 38, 3, 100);
    private static readonly CrashReport NoCrashes = new([], [], [], false);

    private static IReadOnlyList<SecurityPart> Read(
        DriveReport? drives = null, CrashReport? crashes = null, bool isElevated = true,
        IReadOnlyList<DeviceProblem>? devices = null, params Battery[] batteries) =>
        PcHealth.Read(() => drives ?? new([Healthy], []), () => [PcHealth.Space("C:", 200 * GB, 500 * GB, isWindows: true)],
            () => batteries, () => devices ?? [], () => crashes ?? NoCrashes, isElevated);

    private static IReadOnlyList<SecurityFinding> Part(IReadOnlyList<SecurityPart> parts, string title) =>
        parts.Single(p => p.Title.StartsWith(title, StringComparison.Ordinal)).Findings;

    private static CrashEntry Crash(string title, string? advice = null) => new(title, "Crashed once", new DateTime(2026, 5, 4), advice);

    [Fact]
    public void A_healthy_PC_has_no_problem_and_no_battery_it_does_not_have()
    {
        var parts = Read(new([Healthy], [new("C:", 1, 1, 100, 0, [new("{A}", Key)])]));
        Assert.Equal(["Drives", "Free space", "Encryption", "Devices", "Crashes of the last 30 days"], parts.Select(p => p.Title));
        Assert.All(parts.SelectMany(p => p.Findings), f => Assert.Equal((SecurityLevel.Good, true), (f.Level, f.WasChecked)));
        Assert.Equal("Good disk", Part(parts, "Drives")[0].Name);
    }

    [Fact]
    public void A_drive_that_fails_or_is_worn_out_is_a_problem()
    {
        var found = Part(Read(new([Healthy with { Health = 2 }, Healthy with { Wear = 95 }, Healthy with { Health = null }], [])), "Drives");
        Assert.Equal([SecurityLevel.Problem, SecurityLevel.Problem, SecurityLevel.Note], found.Select(f => f.Level));
        Assert.StartsWith("This drive is failing", found[0].Detail);
    }

    [Theory]
    [InlineData(9, 500, true, "Problem")]
    [InlineData(9, 500, false, "Note")]
    [InlineData(20, 500, true, "Note")]
    [InlineData(30, 500, true, "Good")]
    [InlineData(1, 8, false, "Good")]
    public void Only_a_full_Windows_drive_is_a_problem(long free, long total, bool isWindows, string expected) =>
        Assert.Equal(expected, PcHealth.Space("C:", free * GB, total * GB, isWindows).Level.ToString());

    [Fact]
    public void Encryption_without_a_recovery_key_is_a_problem_and_a_key_is_never_shown()
    {
        var parts = Read(new([Healthy], [new("C:", 1, 1, 100, 0, [new("{A}", Key)]), new("D:", 1, 1, 100, 0, []), new("E:", 0, 0, 0, 0, [])]));
        Assert.Equal([SecurityLevel.Good, SecurityLevel.Problem, SecurityLevel.Note], Part(parts, "Encryption").Select(f => f.Level));
        Assert.DoesNotContain("111111", string.Join(' ', parts.SelectMany(p => p.Findings).Select(f => f.Name + f.Detail)));
    }

    [Fact]
    public void Encryption_that_Windows_only_tells_administrators_is_not_checked_without_these_rights()
    {
        Assert.False(Assert.Single(Part(Read(new([Healthy], null), isElevated: false), "Encryption")).WasChecked);
        Assert.True(Assert.Single(Part(Read(new([Healthy], null)), "Encryption")).WasChecked);
    }

    [Fact]
    public void A_battery_counts_by_what_it_still_holds()
    {
        var found = Part(Read(batteries: [new(50000, 48000, 10, false), new(50000, 35000, 10, false), new(50000, 20000, 10, false)]), "Battery");
        Assert.Equal([SecurityLevel.Good, SecurityLevel.Note, SecurityLevel.Problem], found.Select(f => f.Level));
    }

    [Fact]
    public void A_missing_driver_is_a_problem_and_a_device_that_is_turned_off_is_a_note()
    {
        static DeviceFacts Device(string name, uint code) => new($@"PCI\{name}\3&1", code, null, name, null, null, [@"PCI\VEN_8086&DEV_2725"], []);
        var found = Part(Read(devices: Devices.Describe([Device("Camera", 22), Device("Network Controller", 28)])), "Devices");
        Assert.Equal([("Network Controller", SecurityLevel.Problem), ("Camera", SecurityLevel.Note)], found.Select(f => (f.Name, f.Level)));
        Assert.StartsWith("Made by Intel. Has no driver (code 28). ", found[0].Detail);
        Assert.EndsWith(@"PCI\VEN_8086&DEV_2725", found[0].Detail);
        Assert.DoesNotContain("VEN_", found[1].Detail);
    }

    [Fact]
    public void Crashes_of_Windows_are_problems_and_those_of_programs_are_notes()
    {
        var programs = Enumerable.Range(1, 7).Select(i => Crash($"app{i}.exe")).ToList();
        var found = Part(Read(crashes: new([Crash("Blue screen", "Usually a driver.")], [Crash("Bad block")], programs, true)), "Crashes");
        Assert.Equal(["Blue screen", "Bad block"], found.Where(f => f.Level == SecurityLevel.Problem).Select(f => f.Name));
        Assert.Equal("Crashed once, last on 2026-05-04 00:00. Usually a driver.", found[0].Detail);
        Assert.Equal(5, found.Count(f => f.Name.StartsWith("app", StringComparison.Ordinal)));
        Assert.StartsWith("2 more", found.Single(f => f.Name == "Other programs").Detail);
        Assert.Contains(found, f => f.Name == "Older crashes");
    }

    [Fact]
    public void A_part_that_fails_is_reported_and_does_not_hide_the_others()
    {
        var asked = 0;
        var parts = PcHealth.Read(() => { asked++; throw new TimeoutException("too slow"); }, () => [], () => [], () => [], () => NoCrashes, true);
        Assert.Equal(1, asked);
        Assert.False(Assert.Single(Part(parts, "Drives")).WasChecked);
        Assert.Contains("too slow", Assert.Single(Part(parts, "Encryption")).Detail);
        Assert.Equal(SecurityLevel.Good, Assert.Single(Part(parts, "Crashes")).Level);
    }

    /// <summary>The machine of the workflow answers all of it, whatever its condition is.</summary>
    [SystemFact]
    public void Real_Windows_answers()
    {
        var parts = PcHealth.Read();
        Assert.All(parts.SelectMany(p => p.Findings), f => Assert.True(f.WasChecked, $"{f.Name}: {f.Detail}"));
        Assert.Contains(Part(parts, "Free space"), f => f.Name == "C:");
    }
}
