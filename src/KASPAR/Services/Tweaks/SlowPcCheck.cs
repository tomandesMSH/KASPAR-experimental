using System.Globalization;

namespace KASPAR.Services.Tweaks;

/// <param name="Summary">What slows the PC down and what helps, in a few sentences.</param>
internal sealed record SlowPcReport(string Summary, IReadOnlyList<SecurityPart> Parts);

/// <summary>Measures what is busy or full right now and says what makes the PC slow. Changes nothing.</summary>
internal static class SlowPcCheck
{
    // In percent. Below them a program still gets what it asks for most of the time.
    private const double FullLoad = 90, HighLoad = 70, NotableProgram = 5, BusyDrive = 90, HighInterrupts = 10;

    /// <summary>A processor without work saves energy, so its speed only says something from this load on.</summary>
    private const double LoadToJudgeSpeed = 50, SlowSpeed = 70;

    /// <summary>In milliseconds. A hard disk needs 10 to 20, an SSD less than 1.</summary>
    private const double SlowAccess = 100;

    private const int MaxPrograms = 5, ManyStartupApps = 12, LongUptimeDays = 14;
    private const double Megabyte = 1024 * 1024;
    private const long Gigabyte = 1024L * 1024 * 1024;

    private static readonly Guid PowerSaver = new("a1841308-3541-4fab-bc81-f71556f20b4a");

    /// <summary>What is often busy but does not explain itself. Without the .exe at the end.</summary>
    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MsMpEng"] = "Microsoft Defender, which looks through files. It ends by itself, so leave the PC on for a while",
        ["TiWorker"] = "Windows installs updates or tidies up after them. It ends by itself, so leave the PC on for a while",
        ["TrustedInstaller"] = "Windows installs updates or tidies up after them. It ends by itself, so leave the PC on for a while",
        ["SearchIndexer"] = "Windows makes a list of your files for its search. It ends by itself, so leave the PC on for a while. If it never does, Fix Problems makes the list again",
        ["CompatTelRunner"] = "Telemetry of Windows. Background Services can turn off its tasks",
        ["WmiPrvSE"] = "It answers programs that ask about this PC. If it stays busy, restart the PC",
        ["vmmem"] = "A virtual machine, for example of WSL, Docker or Windows Sandbox",
        ["vmmemWSL"] = "The virtual machine of WSL. The command wsl --shutdown ends it",
        ["explorer"] = "The taskbar and File Explorer. The repair for the taskbar in Fix Problems restarts it",
        ["dwm"] = "It draws the windows of all programs. A game or video in a window makes it busy, and so does an old graphics driver",
        ["svchost"] = "Services of Windows and of programs",
        ["System"] = "Windows itself and its drivers",
        ["Memory Compression"] = "Memory of other programs that Windows has packed together to make room",
    };

    /// <summary>Takes about ten seconds.</summary>
    public static SlowPcReport Read() => Judge(SlowPcFacts.Measure());

    internal static SlowPcReport Judge(SlowPcFacts facts)
    {
        // What to tell first. The order is by how sure it is and how much it matters.
        var reasons = new List<(int Order, string Text)>();
        var parts = new SecurityPart[]
        {
            new("Processor", Processor(facts, reasons)),
            new("Memory", Memory(facts, reasons)),
            new($"Drive {facts.WindowsDrive}", Drive(facts, reasons)),
            new("Windows", Windows(facts, reasons)),
        };
        return new(Summary(facts, reasons.OrderBy(r => r.Order).Select(r => r.Text).ToList()),
            parts.Where(p => p.Findings.Count > 0).ToList());
    }

    private static string Summary(SlowPcFacts facts, IReadOnlyList<string> reasons)
    {
        if (reasons.Count > 0)
        {
            return reasons[0] + (reasons.Count > 1 ? $" {reasons.Count - 1} more thing(s) below also slow it down." : "");
        }
        var always = facts.Disk?.MediaType == 3
            ? " If it is always slow: Windows is on a hard disk, and an SSD in its place helps more than anything else."
            : facts.Memory?.Total < 7 * Gigabyte
                ? " If it is always slow: it has little memory, and more of it may help if this PC has room for it."
                : "";
        return "Nothing slows this PC down right now. Check again while it is slow." + always;
    }

    // ─── Processor ──────────────────────────────────────────────────────────

    private static List<SecurityFinding> Processor(SlowPcFacts facts, List<(int, string)> reasons)
    {
        var found = new List<SecurityFinding>();
        var busiest = facts.Programs.Where(p => p.Processor > 0).OrderByDescending(p => p.Processor).ToList();
        var isFull = facts.Load >= FullLoad;
        found.Add(new("All programs together", isFull ? SecurityLevel.Problem : facts.Load >= HighLoad ? SecurityLevel.Note : SecurityLevel.Good,
            $"{Percent(facts.Load)} busy"));
        if (isFull)
        {
            reasons.Add((3, busiest is [{ Processor: >= 25 } first, ..]
                ? $"The processor is fully busy, most of all with {NameOf(first)}. {Advice(first)}."
                : "The processor is fully busy with many programs at once. Close the ones you do not need."));
        }

        foreach (var program in busiest.Take(MaxPrograms))
        {
            // Most work of a program runs on one core only, so a stuck one looks harmless in percent of all cores.
            var fillsCore = program.Processor * facts.Cores >= 90;
            if (program.Processor >= NotableProgram || fillsCore)
            {
                found.Add(new(NameOf(program), fillsCore ? SecurityLevel.Note : SecurityLevel.Good,
                    $"{Percent(program.Processor)}{(fillsCore ? Cores(program.Processor, facts.Cores) : "")}. {Advice(program)}"));
            }
        }

        // Programs that were gone at the second look are in the load, but not in the list.
        var unseen = facts.Load - facts.Programs.Sum(p => p.Processor) - (facts.Counters.Interrupts ?? 0);
        if (unseen >= 20)
        {
            found.Add(new("Programs that start and end at once", SecurityLevel.Note,
                $"About {Percent(unseen)}. An installation or a script does that, or a program that crashes and starts again and again"));
        }

        if (facts.Counters.Speed is > 0 and var speed && facts.Load >= LoadToJudgeSpeed)
        {
            var isSlow = speed < SlowSpeed;
            // Less speed is what a battery is meant to cause.
            var isMeant = facts.Power is { OnBattery: true } or { IsSaving: true } || facts.PowerPlan == PowerSaver;
            found.Add(new("Speed", !isSlow ? SecurityLevel.Good : isMeant ? SecurityLevel.Note : SecurityLevel.Problem,
                $"{Percent(speed)} of the normal speed" + (!isSlow ? "" : isMeant
                    ? ". Windows saves energy. Plug the PC in, and turn off the battery saver"
                    : ". Something holds the processor back although it has work, mostly heat or a charger that is too weak")));
            if (isSlow)
            {
                reasons.Add((isMeant ? 7 : 2, isMeant
                    ? "Windows saves energy, so the processor runs slower. Plug the PC in, turn off the battery saver, or choose another plan in Power Plan Manager."
                    : $"The processor only runs at {Percent(speed)} of its normal speed although it has work. It is probably too hot: "
                        + "clean the fans and keep the openings free. On a laptop, also use its original charger."));
            }
        }

        if (facts.Counters.Interrupts is { } interrupts)
        {
            var isHigh = interrupts >= HighInterrupts;
            found.Add(new("Drivers", isHigh ? SecurityLevel.Problem : SecurityLevel.Good, isHigh
                ? $"{Percent(interrupts)} of the processor. A driver or a device does not work right, which also makes sound crackle"
                : $"{Percent(interrupts)} of the processor"));
            if (isHigh)
            {
                reasons.Add((4, $"Drivers take {Percent(interrupts)} of the processor, so one of them or a device does not work right. "
                    + "Unplug USB devices one after another, and install new drivers for the network and the graphics."));
            }
        }
        return found;
    }

    private static string Cores(double percent, int cores) =>
        Math.Max(1, (int)Math.Round(percent * cores / 100)) is var used && used >= cores ? "" : $", which keeps {used} of {cores} cores busy";

    // ─── Memory ─────────────────────────────────────────────────────────────

    private static List<SecurityFinding> Memory(SlowPcFacts facts, List<(int, string)> reasons)
    {
        if (facts.Memory is not { Total: > 0 } memory)
        {
            return [SecurityFinding.NotChecked("Memory", "Windows did not say how full it is.")];
        }

        var found = new List<SecurityFinding>();
        var biggest = facts.Programs.Where(p => p.Memory >= memory.Total / 20).OrderByDescending(p => p.Memory).Take(MaxPrograms).ToList();
        var available = 100.0 * memory.Available / memory.Total;
        // Windows can also run out of what it may promise, while some memory is still free.
        var promised = memory.CommitLimit > 0 ? 100.0 * memory.Committed / memory.CommitLimit : 0;
        var isFull = available < 10 || promised >= 90;
        found.Add(new("In use", isFull ? SecurityLevel.Problem : available < 20 ? SecurityLevel.Note : SecurityLevel.Good,
            $"{DiskCleanup.FormatSize(memory.Total - memory.Available)} of {DiskCleanup.FormatSize(memory.Total)}"
            + (promised >= 90 ? $". With the page file {Percent(promised)} are taken, and programs crash when nothing is left" : "")));
        // A driver that never gives memory back. Restarting is the only way to get it.
        var isLeaking = memory.Drivers >= 2 * Gigabyte && memory.Drivers >= memory.Total / 8;
        if (isLeaking)
        {
            found.Add(new("Drivers", SecurityLevel.Problem,
                $"{DiskCleanup.FormatSize(memory.Drivers)}. That is a lot. A driver probably does not give memory back"));
            reasons.Add((isFull ? 1 : 6, $"Drivers hold {DiskCleanup.FormatSize(memory.Drivers)} of the memory. Restart the PC. If it happens again, "
                + "install new drivers, first for the network."));
        }
        else if (isFull)
        {
            reasons.Add((1, "The memory is full, so Windows has to use the much slower drive instead. "
                + (biggest.FirstOrDefault(p => !IsPacked(p)) is { } first
                    ? $"Close what you do not need, first {NameOf(first)} with {DiskCleanup.FormatSize(first.Memory)}."
                    : "Close programs and browser tabs you do not need, or restart the PC.")));
        }
        found.AddRange(biggest.Select(p => new SecurityFinding(NameOf(p), SecurityLevel.Good,
            DiskCleanup.FormatSize(p.Memory) + (Explain(p) is { } about ? $". {about}" : ""))));
        return found;
    }

    private static bool IsPacked(ProgramUse program) => program.Name == "Memory Compression";

    // ─── Drive ──────────────────────────────────────────────────────────────

    private static List<SecurityFinding> Drive(SlowPcFacts facts, List<(int, string)> reasons)
    {
        var found = new List<SecurityFinding>();
        var isHardDisk = facts.Disk?.MediaType == 3;
        if (facts.Disk is { } disk)
        {
            found.Add(new("Condition", disk.NeedsAttention ? SecurityLevel.Problem : isHardDisk ? SecurityLevel.Note : SecurityLevel.Good,
                string.Join(", ", new[] { disk.Details, disk.Condition }.Where(t => t.Length > 0))
                + (isHardDisk ? ". Windows is made for an SSD, which answers about 100 times faster" : "")));
            if (disk.NeedsAttention)
            {
                reasons.Add((0, "The drive with Windows may fail soon, which can also make it slow. Back up your files now and plan a new drive."));
            }
        }
        else if (facts.DiskError is { } error)
        {
            found.Add(SecurityFinding.NotChecked("Condition", error));
        }

        if (facts.Counters.DriveBusy is { } busy)
        {
            var delay = facts.Counters.DriveDelay;
            // A short delay means that the drive does a lot and keeps up with it.
            var isSlow = busy >= LoadToJudgeSpeed && delay >= SlowAccess;
            var isBusy = busy >= BusyDrive;
            var user = facts.Programs.Where(p => p.BytesPerSecond >= Megabyte).MaxBy(p => p.BytesPerSecond);
            found.Add(new("Work", isSlow || isBusy ? SecurityLevel.Problem : SecurityLevel.Good,
                $"{Percent(busy)} busy" + (delay is > 0 ? $", answers in {Milliseconds(delay.Value)}" : "")));
            if (isSlow || isBusy)
            {
                reasons.Add((5, (isSlow ? $"The drive with Windows needs {Milliseconds(delay!.Value)} for one answer, so everything waits for it. "
                        : "The drive with Windows is fully busy, so everything waits for it. ")
                    + (user is null ? "" : $"{NameOf(user)} reads and writes the most. ")
                    + (isHardDisk ? "An SSD in its place helps more than anything else."
                        : isSlow ? "If it stays like this, back up your files, because the drive may be failing." : "Wait until that is done.")));
            }
        }
        else
        {
            found.Add(SecurityFinding.NotChecked("Work", "Windows did not say how busy the drive is."));
        }
        found.AddRange(facts.Programs.Where(p => p.BytesPerSecond >= Megabyte).OrderByDescending(p => p.BytesPerSecond).Take(3)
            .Select(p => new SecurityFinding(NameOf(p), SecurityLevel.Good,
                string.Create(CultureInfo.InvariantCulture, $"Reads and writes {p.BytesPerSecond / Megabyte:0} MB per second"))));

        if (facts.Space is { } space)
        {
            var finding = PcHealth.Space("Free space", space.Free, space.Total, isWindows: true);
            found.Add(finding);
            if (finding.Level == SecurityLevel.Problem)
            {
                reasons.Add((6, $"Only {DiskCleanup.FormatSize(space.Free)} are free on {facts.WindowsDrive}, and Windows needs room to work. Free Up Space can help."));
            }
        }
        return found;
    }

    // ─── Windows ────────────────────────────────────────────────────────────

    private static List<SecurityFinding> Windows(SlowPcFacts facts, List<(int, string)> reasons)
    {
        var found = new List<SecurityFinding>();
        var isLong = facts.Uptime.TotalDays >= LongUptimeDays;
        found.Add(new("Running for", isLong ? SecurityLevel.Note : SecurityLevel.Good, PcInfo.FormatUptime(facts.Uptime)
            + (isLong ? ". Choose Restart once. Shut down is not enough, because Fast Startup keeps a part of Windows" : "")));
        if (facts.WaitsForRestart)
        {
            found.Add(new("Updates", SecurityLevel.Note, "Windows waits for a restart to finish updates"));
        }
        if (facts.Power is { IsSaving: true })
        {
            found.Add(new("Battery saver", SecurityLevel.Note, "On. Windows holds programs back to save energy"));
        }
        if (facts.PowerPlan == PowerSaver)
        {
            found.Add(new("Power plan", SecurityLevel.Note, "Power saver. Programs run slower with it. Power Plan Manager can change it"));
        }
        if (facts.StartupApps is { } count)
        {
            found.Add(new("Startup apps", count >= ManyStartupApps ? SecurityLevel.Note : SecurityLevel.Good,
                $"{count} start with Windows" + (count >= ManyStartupApps ? ". Turn off the ones you do not need in Startup Apps" : "")));
        }
        return found;
    }

    // ─── Texts ──────────────────────────────────────────────────────────────

    private static string Key(ProgramUse program) =>
        program.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? program.Name[..^4] : program.Name;

    private static string NameOf(ProgramUse program) =>
        program.Title is { } title && !title.Equals(program.Name, StringComparison.OrdinalIgnoreCase) ? $"{title} ({program.Name})" : program.Name;

    private static string? Explain(ProgramUse program) => Known.GetValueOrDefault(Key(program));

    private static string Advice(ProgramUse program) =>
        Explain(program) ?? "If it has nothing to do right now, close it, or end it in Task Manager";

    private static string Percent(double value) => string.Create(CultureInfo.InvariantCulture, $"{value:0} %");

    private static string Milliseconds(double value) => value < 1 ? "less than 1 ms" : string.Create(CultureInfo.InvariantCulture, $"{value:0} ms");

    internal static string ToText(SlowPcReport report, DateTime now) =>
        ConnectionCheck.ToText("Slow PC Check", report.Summary, report.Parts, now);
}
