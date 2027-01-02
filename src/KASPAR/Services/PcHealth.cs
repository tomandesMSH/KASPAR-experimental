using KASPAR.Services.Tweaks;

namespace KASPAR.Services;

/// <summary>
/// The condition of the drives, the battery, the devices and Windows in one list, for the command line. The window shows the same
/// in Drives &amp; BitLocker, Sleep &amp; Battery, Device Problems and Crash History. Changes nothing and never contains a recovery key.
/// </summary>
internal static class PcHealth
{
    /// <summary>With less than this, updates of Windows can fail.</summary>
    internal const long WindowsNeeds = 10L * 1024 * 1024 * 1024;

    private const int MaxPrograms = 5;

    /// <summary>Takes some seconds.</summary>
    public static IReadOnlyList<SecurityPart> Read() =>
        Read(Drives.Read, FreeSpace, Batteries.List, Devices.Read, CrashHistory.Read, AdminService.IsElevated());

    internal static IReadOnlyList<SecurityPart> Read(
        Func<DriveReport> drives, Func<IReadOnlyList<SecurityFinding>> freeSpace, Func<IReadOnlyList<Battery>> batteries,
        Func<IReadOnlyList<DeviceProblem>> devices, Func<CrashReport> crashes, bool isElevated)
    {
        // Asked once for two parts, because PowerShell has to start for it.
        var report = new Lazy<DriveReport>(drives);
        return new SecurityPart[]
        {
            new("Drives", Try("Drives", () => Disks(report.Value))),
            new("Free space", Try("Free space", freeSpace)),
            new("Encryption", Try("Encryption", () => Encryption(report.Value, isElevated))),
            new("Battery", Try("Battery", () => batteries().Select(Describe).ToList())),
            new("Devices", Try("Devices", () => Describe(devices()))),
            new($"Crashes of the last {CrashHistory.Days} days", Try("Crashes", () => Crashes(crashes()))),
        }
        .Where(p => p.Findings.Count > 0) // a desktop PC has no battery
        .ToList();
    }

    /// <summary>One thing that cannot be read must not hide the others, and must not look as if it were fine.</summary>
    private static IReadOnlyList<SecurityFinding> Try(string name, Func<IReadOnlyList<SecurityFinding>> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex)
        {
            return [SecurityFinding.NotChecked(name, ex.Message)];
        }
    }

    private static IReadOnlyList<SecurityFinding> Disks(DriveReport report) =>
        report.Disks is not { Count: > 0 } disks
            ? [SecurityFinding.NotChecked("Drives", "Windows did not list any.")]
            : disks.Select(d => new SecurityFinding(
                d.Name?.Trim() is { Length: > 0 } name ? name : "Drive",
                // Many USB drives do not tell, and nobody can do anything about that.
                d.NeedsAttention ? SecurityLevel.Problem : d.Health == 0 ? SecurityLevel.Good : SecurityLevel.Note,
                d.Details.Length > 0 ? $"{d.Condition} ({d.Details})" : d.Condition)).ToList();

    private static IReadOnlyList<SecurityFinding> FreeSpace()
    {
        var windows = Path.GetPathRoot(Environment.SystemDirectory);
        var found = new List<SecurityFinding>();
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
        {
            try
            {
                found.Add(Space(drive.Name.TrimEnd('\\'), drive.AvailableFreeSpace, drive.TotalSize,
                    drive.Name.Equals(windows, StringComparison.OrdinalIgnoreCase)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not formatted, or locked by BitLocker, which the encryption says.
            }
        }
        return found;
    }

    internal static SecurityFinding Space(string name, long free, long total, bool isWindows)
    {
        var text = $"{DiskCleanup.FormatSize(free)} free of {DiskCleanup.FormatSize(total)}";
        return isWindows && free < WindowsNeeds
            ? new(name, SecurityLevel.Problem, $"{text}. Too little for the updates of Windows, Free Up Space or --clean can help")
            // A drive for data may be full on purpose, for example with a backup.
            : new(name, free < total / 20 ? SecurityLevel.Note : SecurityLevel.Good, text);
    }

    private static IReadOnlyList<SecurityFinding> Encryption(DriveReport report, bool isElevated) => report.Volumes switch
    {
        // Without these rights Windows refuses to answer.
        null or { Count: 0 } when !isElevated => [SecurityFinding.NotChecked("Encryption", "this needs administrator rights.")],
        null => [new("Encryption", SecurityLevel.Note, "Windows did not say whether the drives are encrypted. Not every version has BitLocker")],
        var volumes => volumes.Select(v => new SecurityFinding(v.Name, v switch
        {
            { IsLocked: true } => SecurityLevel.Note,
            // A new mainboard or a forgotten password would mean that all files are lost.
            { Protection: 1, UsableKeys.Count: 0 } => SecurityLevel.Problem,
            { Protection: 1, Conversion: 1 } => SecurityLevel.Good,
            _ => SecurityLevel.Note,
        }, v.State)).ToList(),
    };

    private static SecurityFinding Describe(Battery battery) => new("Battery", battery.Percent switch
    {
        null => SecurityLevel.Note,
        < 50 => SecurityLevel.Problem,
        < 80 => SecurityLevel.Note,
        _ => SecurityLevel.Good,
    }, battery.Condition);

    private static IReadOnlyList<SecurityFinding> Describe(IReadOnlyList<DeviceProblem> devices) => devices.Count == 0
        ? [new("All devices", SecurityLevel.Good, "Windows reports no problem")]
        : devices.Select(d => new SecurityFinding(d.Name, d.Level, string.Join(". ", new[]
        {
            d.About, d.State, d.NeedsDriver ? d.HardwareId ?? "" : "",
        }.Where(t => t.Length > 0)))).ToList();

    private static IReadOnlyList<SecurityFinding> Crashes(CrashReport report)
    {
        static SecurityFinding Describe(CrashEntry entry, SecurityLevel level) =>
            new(entry.Title, level, entry.Advice is { } advice ? $"{entry.When}. {advice}" : entry.When);

        var found = report.Windows.Concat(report.Hardware).Select(e => Describe(e, SecurityLevel.Problem)).ToList();
        if (found.Count == 0)
        {
            found.Add(new("Windows and hardware", SecurityLevel.Good, "Nothing recorded"));
        }
        // A program that crashes says little about the PC.
        found.AddRange(report.Programs.Take(MaxPrograms).Select(e => Describe(e, SecurityLevel.Note)));
        if (report.Programs.Count > MaxPrograms)
        {
            found.Add(new("Other programs", SecurityLevel.Note,
                $"{report.Programs.Count - MaxPrograms} more crashed or stopped responding. Crash History in the window shows them"));
        }
        if (report.IsCut)
        {
            found.Add(new("Older crashes", SecurityLevel.Note, CrashHistory.CutNote));
        }
        return found;
    }
}
