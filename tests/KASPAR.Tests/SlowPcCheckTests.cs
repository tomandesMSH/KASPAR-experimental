using System.Runtime.InteropServices;
using KASPAR.Services.Tweaks;
using Microsoft.Win32;
using Xunit;

namespace KASPAR.Tests;

public sealed class SlowPcCheckTests
{
    private const long GB = 1024L * 1024 * 1024;

    private static readonly PhysicalDrive Ssd = new("Disk", "C", 500 * GB, 4, 17, 0, null, null, null);

    /// <summary>A PC that has nothing to do and enough of everything.</summary>
    private static SlowPcFacts Facts() => new()
    {
        Cores = 8,
        Load = 6,
        Programs = [new("chrome.exe", 4, GB, 0, Title: "Google Chrome"), new("notepad.exe", 0, GB / 100, 0)],
        Memory = new(16 * GB, 9 * GB, 8 * GB, 20 * GB, GB / 2),
        Counters = new(Speed: 40, Interrupts: 1, DriveBusy: 3, DriveDelay: 0.4),
        Power = new(OnBattery: false, IsSaving: false),
        Space = (200 * GB, 500 * GB),
        Disk = Ssd,
        Uptime = TimeSpan.FromHours(5),
        StartupApps = 4,
    };

    private static SecurityFinding Find(SlowPcReport report, string part, string name) =>
        Assert.Single(Assert.Single(report.Parts, p => p.Title == part).Findings, f => f.Name == name);

    private static List<string> Problems(SlowPcReport report) =>
        report.Parts.SelectMany(p => p.Findings).Where(f => f.Level == SecurityLevel.Problem).Select(f => f.Name).ToList();

    // ─── What the measurements mean ─────────────────────────────────────────

    [Fact]
    public void A_PC_with_nothing_to_do_is_fine()
    {
        var report = SlowPcCheck.Judge(Facts());
        Assert.Equal("Nothing slows this PC down right now. Check again while it is slow.", report.Summary);
        Assert.All(report.Parts.SelectMany(p => p.Findings), f => Assert.Equal(SecurityLevel.Good, f.Level));
        // The processor runs slowly to save energy, which is no news.
        Assert.DoesNotContain(report.Parts[0].Findings, f => f.Name == "Speed");
    }

    [Fact]
    public void Names_the_program_that_keeps_the_processor_busy()
    {
        var report = SlowPcCheck.Judge(Facts() with
        {
            Load = 97,
            Programs = [new("a.exe", 10, 0, 0), new("game.exe", 80, 0, 0, Title: "The Game")],
            Counters = new(Speed: 110),
        });
        Assert.StartsWith("The processor is fully busy, most of all with The Game (game.exe).", report.Summary);
        Assert.Equal(["All programs together"], Problems(report));
        Assert.StartsWith("80 %, which keeps 6 of 8 cores busy.", Find(report, "Processor", "The Game (game.exe)").Detail);
    }

    [Fact]
    public void Says_what_a_part_of_Windows_does_instead_of_to_end_it()
    {
        var report = SlowPcCheck.Judge(Facts() with { Load = 95, Programs = [new("MsMpEng.exe", 90, 0, 0)], Counters = new() });
        Assert.Contains("Microsoft Defender", report.Summary);
        Assert.DoesNotContain("Task Manager", report.Summary);
    }

    [Fact]
    public void A_program_that_is_stuck_on_one_core_stands_out()
    {
        var report = SlowPcCheck.Judge(Facts() with { Cores = 32, Programs = [new("stuck.exe", 3.1, 0, 0)] });
        var stuck = Find(report, "Processor", "stuck.exe");
        Assert.Equal(SecurityLevel.Note, stuck.Level);
        Assert.Contains("keeps 1 of 32 cores busy", stuck.Detail);
    }

    [Fact]
    public void Work_that_no_program_did_is_not_kept_quiet()
    {
        var report = SlowPcCheck.Judge(Facts() with { Load = 60, Counters = new(Speed: 100, Interrupts: 5) });
        Assert.StartsWith("About 51 %", Find(report, "Processor", "Programs that start and end at once").Detail);
    }

    [Theory]
    [InlineData(false, false, SecurityLevel.Problem, "too hot")]
    [InlineData(true, false, SecurityLevel.Note, "saves energy")]
    [InlineData(false, true, SecurityLevel.Note, "saves energy")]
    internal void A_slow_processor_is_only_a_problem_without_a_reason(bool onBattery, bool saving, SecurityLevel expected, string reason)
    {
        var report = SlowPcCheck.Judge(Facts() with { Load = 60, Counters = new(Speed: 35), Power = new(onBattery, saving) });
        Assert.Equal(expected, Find(report, "Processor", "Speed").Level);
        Assert.Contains(reason, report.Summary);
    }

    [Fact]
    public void Drivers_that_take_the_processor_are_a_problem()
    {
        var report = SlowPcCheck.Judge(Facts() with { Counters = new(Interrupts: 14) });
        Assert.Equal(["Drivers"], Problems(report));
        Assert.StartsWith("Drivers take 14 % of the processor", report.Summary);
    }

    [Theory]
    [InlineData(1, 10)] // nothing is free
    [InlineData(6, 19)] // the page file is full too
    public void Full_memory_names_the_biggest_program(long availableGb, long committedGb)
    {
        var report = SlowPcCheck.Judge(Facts() with
        {
            Memory = new(16 * GB, availableGb * GB, committedGb * GB, 20 * GB, GB / 2),
            Programs = [new("Memory Compression", 0, 6 * GB, 0), new("chrome.exe", 0, 5 * GB, 0), new("small.exe", 0, GB / 10, 0)],
        });
        Assert.Equal(["In use"], Problems(report));
        // Nobody can close the first one.
        Assert.Contains("first chrome.exe with 5", report.Summary);
        Assert.DoesNotContain(report.Parts.Single(p => p.Title == "Memory").Findings, f => f.Name == "small.exe");
    }

    [Fact]
    public void A_driver_that_keeps_the_memory_is_the_reason_and_not_the_programs()
    {
        var report = SlowPcCheck.Judge(Facts() with { Memory = new(16 * GB, GB, 15 * GB, 20 * GB, 7 * GB) });
        Assert.StartsWith("Drivers hold 7", report.Summary);
        Assert.Equal(["In use", "Drivers"], Problems(report));
    }

    [Fact]
    public void A_failing_drive_comes_first()
    {
        var report = SlowPcCheck.Judge(Facts() with { Load = 100, Counters = new(), Disk = Ssd with { Health = 1 } });
        Assert.StartsWith("The drive with Windows may fail soon", report.Summary);
        Assert.EndsWith("1 more thing(s) below also slow it down.", report.Summary);
    }

    [Theory]
    [InlineData(99, 5, 4, "fully busy", "Wait until")]
    [InlineData(99, 30, 3, "fully busy", "An SSD in its place")]
    [InlineData(60, 400, 4, "needs 400 ms", "may be failing")]
    public void A_busy_drive_names_who_uses_it(double busy, double delay, int media, string what, string advice)
    {
        var report = SlowPcCheck.Judge(Facts() with
        {
            Counters = new(DriveBusy: busy, DriveDelay: delay),
            Disk = Ssd with { MediaType = media, BusType = 11 },
            Programs = [new("backup.exe", 1, 0, 50 * 1024 * 1024)],
        });
        Assert.Contains(what, report.Summary);
        Assert.Contains("backup.exe reads and writes the most.", report.Summary);
        Assert.Contains(advice, report.Summary);
        Assert.Equal("Reads and writes 50 MB per second", Find(report, "Drive C:", "backup.exe").Detail);
    }

    [Fact]
    public void A_drive_that_is_slow_once_while_idle_is_fine()
    {
        Assert.Empty(Problems(SlowPcCheck.Judge(Facts() with { Counters = new(DriveBusy: 2, DriveDelay: 300) })));
    }

    [Fact]
    public void A_hard_disk_is_no_reason_right_now_but_worth_knowing()
    {
        var report = SlowPcCheck.Judge(Facts() with { Disk = Ssd with { MediaType = 3, BusType = 11 } });
        Assert.StartsWith("Nothing slows this PC down right now.", report.Summary);
        Assert.Contains("an SSD in its place", report.Summary);
        Assert.Empty(Problems(report));
    }

    [Fact]
    public void Too_little_free_space_is_a_problem()
    {
        var report = SlowPcCheck.Judge(Facts() with { Space = (2 * GB, 500 * GB) });
        Assert.Equal(["Free space"], Problems(report));
        Assert.Contains("free on C:", report.Summary);
    }

    [Fact]
    public void What_Windows_does_not_tell_is_not_called_fine()
    {
        var report = SlowPcCheck.Judge(new() { DiskError = "no answer" });
        Assert.Equal(["Memory", "Condition", "Work"], report.Parts.SelectMany(p => p.Findings).Where(f => !f.WasChecked).Select(f => f.Name));
    }

    [Fact]
    public void Windows_that_runs_for_weeks_needs_a_real_restart()
    {
        var report = SlowPcCheck.Judge(Facts() with { Uptime = TimeSpan.FromDays(20), WaitsForRestart = true, StartupApps = 30 });
        Assert.Contains("Shut down is not enough", Find(report, "Windows", "Running for").Detail);
        Assert.Equal(SecurityLevel.Note, Find(report, "Windows", "Updates").Level);
        Assert.Contains("Turn off the ones", Find(report, "Windows", "Startup apps").Detail);
        Assert.Empty(Problems(report));
    }

    // ─── Measuring ──────────────────────────────────────────────────────────

    private static ProcessSample Sample(int id, string name, double seconds, long memory = 0, long bytes = 0, long created = 1) =>
        new(id, created, name, TimeSpan.FromSeconds(seconds), memory, bytes);

    [Fact]
    public void Adds_up_what_processes_of_one_program_used_in_between()
    {
        var (load, programs) = SlowPcFacts.Compare(
            [Sample(0, "System", 100), Sample(8, "chrome.exe", 50, 1, 1000), Sample(9, "Chrome.exe", 7), Sample(10, "gone.exe", 5)],
            [Sample(0, "System", 110), Sample(8, "chrome.exe", 54, 10, 6000), Sample(9, "Chrome.exe", 8, 20), Sample(11, "new.exe", 2)],
            TimeSpan.FromSeconds(5), cores: 4);
        Assert.Equal(50, load, 3);
        Assert.Equal(["chrome.exe", "new.exe"], programs.Select(p => p.Name));
        Assert.Equal((25, 30, 1000, 8), (programs[0].Processor, programs[0].Memory, programs[0].BytesPerSecond, programs[0].Id));
        Assert.Equal(10, programs[1].Processor, 3);
    }

    [Fact]
    public void An_id_that_Windows_used_again_is_another_process()
    {
        var (_, programs) = SlowPcFacts.Compare(
            [Sample(8, "old.exe", 500, bytes: 9000)], [Sample(8, "new.exe", 1, bytes: 500, created: 2)], TimeSpan.FromSeconds(5), cores: 1);
        Assert.Equal((20, 100), (Assert.Single(programs).Processor, programs[0].BytesPerSecond));
    }

    [Fact]
    public void Knows_where_Windows_puts_what_it_tells_about_a_process()
    {
        // The offsets of SYSTEM_PROCESS_INFORMATION in 64-bit Windows.
        Assert.Equal(8, nint.Size);
        static int Offset(string field) => (int)Marshal.OffsetOf<SlowPcFacts.SystemProcess>(field);
        Assert.Equal((56, 80, 144, 200, 232, 256), (Offset("NameLength"), Offset("Id"), Offset("WorkingSet"), Offset("PrivatePages"),
            Offset("ReadBytes"), Marshal.SizeOf<SlowPcFacts.SystemProcess>()));
    }

    [Fact]
    public void Follows_the_list_of_processes_to_its_end()
    {
        // Threads follow each process, so the next one is further away than the size.
        const int distance = 512;
        var name = Marshal.StringToHGlobalUni("a.exe and what comes after it");
        var buffer = Marshal.AllocHGlobal(2 * distance);
        try
        {
            Marshal.StructureToPtr(new SlowPcFacts.SystemProcess { NextOffset = distance, KernelTime = 30 }, buffer, false);
            Marshal.StructureToPtr(new SlowPcFacts.SystemProcess
            {
                Id = 12, Created = 5, NameLength = 10, NameBuffer = name, UserTime = 1, KernelTime = 2, PrivateWorkingSet = 7, ReadBytes = 3, WrittenBytes = 4,
            }, buffer + distance, false);
            Assert.Equal([new(0, 0, "System", TimeSpan.FromTicks(30), 0, 0), new(12, 5, "a.exe", TimeSpan.FromTicks(3), 7, 7)],
                SlowPcFacts.ParseProcesses(buffer));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(name);
        }
    }

    [Fact]
    public void Finds_the_disk_of_the_Windows_drive()
    {
        var other = Ssd with { Name = "Other", Letters = null };
        Assert.Equal((Ssd with { Letters = "DC" }, null), SlowPcFacts.FindDisk(() => new([other, Ssd with { Letters = "DC" }], null), "C:"));
        Assert.Equal((null, null), SlowPcFacts.FindDisk(() => new([other], null), "C:"));
        Assert.Equal((null, "no"), SlowPcFacts.FindDisk(() => throw new TimeoutException("no"), "C:"));
    }

    [Fact]
    public void Sees_that_updates_wait_for_a_restart()
    {
        const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update";
        var registry = new FakeRegistry();
        registry.Values[(RegistryHive.LocalMachine, key, "x")] = 1;
        Assert.False(SlowPcFacts.NeedsRestart(registry));
        registry.Values[(RegistryHive.LocalMachine, key + @"\RebootRequired", "id")] = 1;
        Assert.True(SlowPcFacts.NeedsRestart(registry));
    }

    /// <summary>This process keeps one core busy, and the real Windows has to say so.</summary>
    [SystemFact]
    public void Measures_a_busy_program_on_this_PC()
    {
        using var stop = new CancellationTokenSource();
        var work = new Thread(() => { while (!stop.IsCancellationRequested) { } });
        work.Start();
        SlowPcFacts facts;
        try
        {
            facts = SlowPcFacts.Measure();
        }
        finally
        {
            stop.Cancel();
            work.Join();
        }
        var text = SlowPcCheck.ToText(SlowPcCheck.Judge(facts), DateTime.Now);

        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var found = facts.Programs.SingleOrDefault(p => p.Name.StartsWith(self.ProcessName, StringComparison.OrdinalIgnoreCase));
        Assert.True(found?.Processor * facts.Cores > 50, text);
        Assert.True(found!.Memory > 10 * 1024 * 1024, text);
        Assert.True(facts.Load >= found.Processor - 5, text);
        Assert.True(facts.Memory is { } memory && memory.Total > GB && memory.Available < memory.Total && memory.Committed <= memory.CommitLimit, text);
        // A virtual machine may not know the speed of its processor.
        Assert.True(facts.Counters is { Interrupts: >= 0, DriveBusy: >= 0 and <= 100 }, text);
        Assert.NotNull(facts.Power);
        Assert.NotNull(facts.Space);
        Assert.Null(facts.DiskError);
    }
}
