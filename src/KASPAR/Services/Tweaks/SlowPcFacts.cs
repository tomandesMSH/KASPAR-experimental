using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace KASPAR.Services.Tweaks;

/// <summary>A process at one moment. The times and the bytes count from its start.</summary>
/// <param name="Created">Together with the id this is unique, because Windows uses ids again.</param>
/// <param name="Parent">The id of the one that started it, which may have ended already.</param>
internal sealed record ProcessSample(
    int Id, long Created, string Name, TimeSpan Processor, long Memory, long Transferred, int Session = 0, int Parent = 0);

/// <summary>What all processes with the same name used together while KASPAR measured.</summary>
/// <param name="Processor">In percent of the whole processor, with all its cores.</param>
/// <param name="Memory">Only what no other program shares.</param>
/// <param name="BytesPerSecond">Read and written, mostly on drives.</param>
/// <param name="Title">What the program calls itself; null if it does not tell.</param>
internal sealed record ProgramUse(string Name, double Processor, long Memory, double BytesPerSecond, int Id = 0, string? Title = null);

/// <param name="Committed">What Windows has promised to programs, which may be in the page file.</param>
/// <param name="Drivers">What drivers and Windows itself hold, and what can never go to the page file.</param>
internal sealed record MemoryUse(long Total, long Available, long Committed, long CommitLimit, long Drivers);

/// <summary>The counters that Windows also shows in its Performance Monitor; null if it does not tell.</summary>
/// <param name="Speed">Of the processor while it worked, in percent of its normal speed. More than 100 with turbo.</param>
/// <param name="Interrupts">How much of the processor the drivers took, in percent.</param>
/// <param name="DriveBusy">How much of the time the Windows drive worked, in percent.</param>
/// <param name="DriveDelay">How long one access took, in milliseconds.</param>
internal sealed record PerformanceCounters(double? Speed = null, double? Interrupts = null, double? DriveBusy = null, double? DriveDelay = null);

/// <param name="IsSaving">The battery saver is on.</param>
internal sealed record PowerState(bool OnBattery, bool IsSaving);

/// <summary>What was measured, without a judgement. Null is for what Windows did not tell.</summary>
internal sealed record SlowPcFacts
{
    public int Cores { get; init; } = 1;
    /// <summary>In percent of all cores.</summary>
    public double Load { get; init; }
    public IReadOnlyList<ProgramUse> Programs { get; init; } = [];
    public MemoryUse? Memory { get; init; }
    public PerformanceCounters Counters { get; init; } = new();
    public PowerState? Power { get; init; }
    public Guid? PowerPlan { get; init; }
    /// <summary>The one Windows is on, for example "C:".</summary>
    public string WindowsDrive { get; init; } = "C:";
    public (long Free, long Total)? Space { get; init; }
    public PhysicalDrive? Disk { get; init; }
    /// <summary>Why Windows did not say anything about the drive; null if it did.</summary>
    public string? DiskError { get; init; }
    public TimeSpan Uptime { get; init; }
    public bool WaitsForRestart { get; init; }
    public int? StartupApps { get; init; }

    private const string AutoUpdate = @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update";

    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(5);

    /// <summary>Takes about ten seconds.</summary>
    public static SlowPcFacts Measure()
    {
        var drive = Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\');
        using var counters = new CounterQuery(
            @"\Processor Information(_Total)\% Processor Performance",
            @"\Processor Information(_Total)\% DPC Time",
            @"\Processor Information(_Total)\% Interrupt Time",
            $@"\LogicalDisk({drive})\% Idle Time",
            $@"\LogicalDisk({drive})\Avg. Disk sec/Transfer");

        counters.Collect();
        var before = Processes();
        var clock = Stopwatch.StartNew();
        Thread.Sleep(Duration);
        var after = Processes();
        var elapsed = clock.Elapsed;
        counters.Collect();

        var cores = Environment.ProcessorCount;
        var (load, programs) = Compare(before, after, elapsed, cores);
        var registry = new SystemRegistry();
        // Only now, because PowerShell has to start for it and would be one of the busy programs.
        var (disk, diskError) = FindDisk(Drives.Read, drive);
        return new()
        {
            Cores = cores,
            Load = load,
            Programs = programs.Select(p => p with { Title = TitleOf(p.Id) }).ToList(),
            Memory = ReadMemory(),
            Counters = new(
                counters.Value(0),
                counters.Value(1) is { } delayed && counters.Value(2) is { } direct ? delayed + direct : null,
                counters.Value(3) is { } idle ? Math.Clamp(100 - idle, 0, 100) : null,
                counters.Value(4) * 1000),
            Power = ReadPower(),
            PowerPlan = Try(() => (Guid?)PowerPlanManager.GetActiveScheme()),
            WindowsDrive = drive,
            Space = Try(() => new DriveInfo(drive) is var info ? ((long, long)?)(info.AvailableFreeSpace, info.TotalSize) : null),
            Disk = disk,
            DiskError = diskError,
            Uptime = TimeSpan.FromMilliseconds(Environment.TickCount64),
            WaitsForRestart = Try(() => (bool?)NeedsRestart(registry)) == true,
            // The startup apps of another account would be misleading.
            StartupApps = SignedInUser.Other is { Sid: null } ? null : Try(() => (int?)Tweaks.StartupApps.List().Count(a => a.Enabled)),
        };
    }

    internal static bool NeedsRestart(IRegistry registry) =>
        registry.SubKeyNames(RegistryHive.LocalMachine, AutoUpdate).Contains("RebootRequired", StringComparer.OrdinalIgnoreCase);

    /// <summary>One thing that cannot be read must not hide the others.</summary>
    private static T? Try<T>(Func<T?> read)
    {
        try
        {
            return read();
        }
        catch (Exception)
        {
            return default;
        }
    }

    /// <summary>The disk that holds the Windows drive. Recovery keys, which Windows tells too, are dropped here.</summary>
    internal static (PhysicalDrive? Disk, string? Error) FindDisk(Func<DriveReport> read, string windowsDrive)
    {
        try
        {
            return (read().Disks?.FirstOrDefault(d => d.Letters?.Contains(windowsDrive[0], StringComparison.OrdinalIgnoreCase) == true), null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    // ─── Processes ──────────────────────────────────────────────────────────

    /// <summary>How busy the processor was, and what each program used between the two moments.</summary>
    internal static (double Load, IReadOnlyList<ProgramUse> Programs) Compare(
        IReadOnlyList<ProcessSample> before, IReadOnlyList<ProcessSample> after, TimeSpan elapsed, int cores)
    {
        var earlier = before.ToDictionary(p => (p.Id, p.Created));
        var possible = elapsed * cores;
        // What was not there before has done everything since then.
        var used = after.Select(p => (Process: p, Before: earlier.GetValueOrDefault((p.Id, p.Created)))).Select(p => (
            p.Process,
            Processor: Math.Max(0, (p.Process.Processor - (p.Before?.Processor ?? TimeSpan.Zero)) / possible * 100),
            Speed: Math.Max(0, (p.Process.Transferred - (p.Before?.Transferred ?? 0)) / elapsed.TotalSeconds))).ToList();

        // Windows counts the time without work as a process with the id 0.
        var idle = used.Where(u => u.Process.Id == 0).Sum(u => u.Processor);
        var programs = used.Where(u => u.Process.Id != 0)
            .GroupBy(u => u.Process.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ProgramUse(g.Key, g.Sum(u => u.Processor), g.Sum(u => u.Process.Memory), g.Sum(u => u.Speed),
                g.MaxBy(u => u.Processor).Process.Id))
            .ToList();
        return (Math.Clamp(100 - idle, 0, 100), programs);
    }

    /// <summary>
    /// All processes at once. The Process class would have to open each one for this, which Windows refuses for
    /// virus scanners and parts of its own.
    /// </summary>
    internal static List<ProcessSample> Processes()
    {
        const int processInformation = 5, tooSmall = unchecked((int)0xC0000004);
        var size = 1024 * 1024;
        while (true)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = NtQuerySystemInformation(processInformation, buffer, size, out var needed);
                if (status == 0)
                {
                    return ParseProcesses(buffer);
                }
                if (status != tooSmall)
                {
                    throw new InvalidOperationException($"Windows did not say which programs are running (error 0x{status:X8}).");
                }
                // More can start until the next try.
                size = Math.Max(size, needed) + 256 * 1024;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    internal static List<ProcessSample> ParseProcesses(nint buffer)
    {
        var found = new List<ProcessSample>();
        while (true)
        {
            var process = Marshal.PtrToStructure<SystemProcess>(buffer);
            var name = process.NameBuffer == 0 ? "" : Marshal.PtrToStringUni(process.NameBuffer, process.NameLength / 2);
            found.Add(new((int)process.Id, process.Created, name.Length > 0 ? name : "System",
                TimeSpan.FromTicks(process.UserTime + process.KernelTime), process.PrivateWorkingSet,
                process.ReadBytes + process.WrittenBytes, (int)process.Session, (int)process.ParentId));
            if (process.NextOffset == 0)
            {
                return found;
            }
            buffer += (int)process.NextOffset;
        }
    }

    /// <summary>For example "Google Chrome" for chrome.exe.</summary>
    internal static string? TitleOf(int id) => PathOf(id) is { } path ? TitleOf(path) : null;

    internal static string? TitleOf(string path)
    {
        try
        {
            // Reading from a network path could take a long time.
            return !path.StartsWith(@"\\", StringComparison.Ordinal)
                && FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim() is { Length: > 0 } title ? title : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The file a process was started from; null if Windows does not tell.</summary>
    internal static string? PathOf(int id)
    {
        const uint limitedInformation = 0x1000;
        var process = OpenProcess(limitedInformation, false, id);
        if (process == 0)
        {
            return null;
        }
        try
        {
            var path = new StringBuilder(1024);
            var length = path.Capacity;
            return QueryFullProcessImageName(process, 0, path, ref length) ? path.ToString() : null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    // ─── Memory and power ───────────────────────────────────────────────────

    private static MemoryUse? ReadMemory()
    {
        if (!GetPerformanceInfo(out var info, Marshal.SizeOf<PerformanceInformation>()))
        {
            return null;
        }
        long Bytes(nint pages) => (long)pages * info.PageSize;
        return new(Bytes(info.PhysicalTotal), Bytes(info.PhysicalAvailable), Bytes(info.CommitTotal), Bytes(info.CommitLimit),
            Bytes(info.KernelNonpaged));
    }

    private static PowerState? ReadPower() =>
        // 255 means that Windows does not know.
        GetSystemPowerStatus(out var status) ? new(status.OnMains == 0, status.Saver == 1) : null;

    /// <summary>SYSTEM_PROCESS_INFORMATION. The numbers that depend on 32 or 64 bit are the ones of type nint.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct SystemProcess
    {
        public uint NextOffset;
        public uint Threads;
        public long PrivateWorkingSet;
        public uint HardFaults;
        public uint MostThreads;
        public long Cycles;
        public long Created;
        public long UserTime;
        public long KernelTime;
        public ushort NameLength;
        public ushort NameCapacity;
        public nint NameBuffer;
        public int BasePriority;
        public nint Id;
        public nint ParentId;
        public uint Handles;
        public uint Session;
        public nint Key;
        public nint PeakVirtualSize;
        public nint VirtualSize;
        public uint PageFaults;
        public nint PeakWorkingSet;
        public nint WorkingSet;
        public nint PeakPagedPool;
        public nint PagedPool;
        public nint PeakNonPagedPool;
        public nint NonPagedPool;
        public nint PageFile;
        public nint PeakPageFile;
        public nint PrivatePages;
        public long Reads;
        public long Writes;
        public long Others;
        public long ReadBytes;
        public long WrittenBytes;
        public long OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        public int Size;
        public nint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public int Handles, Processes, Threads;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte OnMains, Battery, Percent, Saver;
        public int SecondsLeft, SecondsFull;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int what, nint buffer, int size, out int needed);

    [DllImport("kernel32.dll")]
    private static extern nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int id);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(nint process, uint flags, StringBuilder path, ref int length);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", EntryPoint = "K32GetPerformanceInfo")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPerformanceInfo(out PerformanceInformation info, int size);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}

/// <summary>Reads performance counters by their English names, in every language of Windows.</summary>
internal sealed class CounterQuery : IDisposable
{
    private readonly nint _query;
    /// <summary>0 for a counter that this PC does not have.</summary>
    private readonly nint[] _counters;

    public CounterQuery(params string[] paths)
    {
        _counters = new nint[paths.Length];
        if (PdhOpenQuery(null, 0, out _query) != 0)
        {
            _query = 0;
            return;
        }
        for (var i = 0; i < paths.Length; i++)
        {
            if (PdhAddEnglishCounter(_query, paths[i], 0, out _counters[i]) != 0)
            {
                _counters[i] = 0;
            }
        }
    }

    /// <summary>The values are the average between the last two calls.</summary>
    public void Collect()
    {
        if (_query != 0)
        {
            PdhCollectQueryData(_query);
        }
    }

    /// <summary>Null if there is no such counter, or if nothing happened that it could measure.</summary>
    public double? Value(int index)
    {
        const uint asDouble = 0x200, notCappedAt100 = 0x8000;
        return _counters[index] != 0
            && PdhGetFormattedCounterValue(_counters[index], asDouble | notCappedAt100, 0, out var value) == 0
            && value.Status is 0 or 1 && double.IsFinite(value.Number)
            ? value.Number : null;
    }

    public void Dispose()
    {
        if (_query != 0)
        {
            PdhCloseQuery(_query);
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct CounterValue
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public double Number;
    }

    [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? source, nint user, out nint query);

    [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(nint query, string path, nint user, out nint counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(nint query);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(nint counter, uint format, nint type, out CounterValue value);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(nint query);
}
