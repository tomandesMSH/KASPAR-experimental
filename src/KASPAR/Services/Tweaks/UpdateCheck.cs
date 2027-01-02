using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace KASPAR.Services.Tweaks;

/// <summary>One line of the update history of Windows. The numbers are the ones of Windows.</summary>
/// <param name="Date">In UTC.</param>
/// <param name="Unmapped">The error of the installer itself, where <paramref name="HResult"/> only says that it failed.</param>
internal sealed record UpdateAttempt(string? Title, DateTime Date, int Result, int Operation, int HResult, int Unmapped)
{
    private const int Install = 1, Succeeded = 2, SucceededWithErrors = 3, FailedResult = 4;

    public bool Failed => Operation == Install && Result == FailedResult;

    public bool Worked => Operation == Install && Result is Succeeded or SucceededWithErrors;
}

internal sealed record UpdateHistory(IReadOnlyList<UpdateAttempt>? Entries);

/// <summary>An update that is installed and that Windows can probably uninstall.</summary>
/// <param name="Id">The name DISM uses.</param>
/// <param name="Key">The short name for the command line, for example "KB5044033" or, for a monthly update, "26100.2033".</param>
/// <param name="Installed">Null if Windows does not tell.</param>
internal sealed record InstalledUpdate(string Id, string Key, string Name, DateTime? Installed, bool IsMonthly);

/// <param name="Installed">The newest first. Null if Windows did not list them, for example without administrator rights.</param>
internal sealed record UpdateReport(string Summary, IReadOnlyList<SecurityPart> Parts, IReadOnlyList<InstalledUpdate>? Installed);

/// <summary>Finds out why updates of Windows fail or do not come, and uninstalls an update that causes trouble.</summary>
internal static partial class UpdateCheck
{
    /// <summary>Failures from before that say nothing about now.</summary>
    internal const int Days = 90;

    private const int RecentDays = 30;

    /// <summary>They come every month, so this is at least one that was missed.</summary>
    private const int TooOldDays = 60;

    private const int RestartRequired = 3010;
    private const string Pause = "Pause";
    private const int MaxAttempts = 1000;

    private const string PowerShell = @"WindowsPowerShell\v1.0\powershell.exe";
    private const string AutoUpdate = @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update";
    private const string Servicing = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing";
    private const string VersionPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";

    /// <summary>Stopping DISM halfway is worse than a long wait.</summary>
    private static readonly TimeSpan Long = TimeSpan.FromHours(2);

    /// <summary>No double quotes in here, because all of it is one argument in double quotes.</summary>
    private static readonly string Script =
        "$ErrorActionPreference = 'Stop'; [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false; "
        // Named with its folder, because KASPAR started from PowerShell 7 would look for modules in other places first.
        + @"Import-Module $PSHOME\Modules\Microsoft.PowerShell.Utility; "
        + "$searcher = (New-Object -ComObject Microsoft.Update.Session).CreateUpdateSearcher(); "
        + "$count = $searcher.GetTotalHistoryCount(); $entries = @(); "
        + $"if ($count -gt 0) {{ $entries = @($searcher.QueryHistory(0, [Math]::Min($count, {MaxAttempts})) | ForEach-Object {{ "
        + "[pscustomobject]@{ Title = $_.Title; Date = $_.Date.ToString('s', [Globalization.CultureInfo]::InvariantCulture); "
        + "Result = [int]$_.ResultCode; Operation = [int]$_.Operation; HResult = $_.HResult; Unmapped = $_.UnmappedResultCode } }) }; "
        + "[pscustomobject]@{ Entries = $entries } | ConvertTo-Json -Depth 3 -Compress";

    /// <summary>Takes up to a minute.</summary>
    public static UpdateReport Read() =>
        Read(new SystemRegistry(), ReadHistory, ListInstalled, FreeSpace, DateTimeOffset.Now);

    internal static UpdateReport Read(
        IRegistry registry, Func<IReadOnlyList<UpdateAttempt>> readHistory, Func<string> listPackages, Func<long?> freeSpace, DateTimeOffset now)
    {
        // One thing that cannot be read must not hide the others, and must not look as if it were fine.
        var (history, historyError) = Try(readHistory);
        var (installed, installedError) = Try(() => ParseInstalled(listPackages(), history ?? []));

        var (settings, settingsError) = Try(() => Settings(registry, freeSpace(), now));
        var failures = history is null
            ? [SecurityFinding.NotChecked("Update history", historyError!)]
            : Failures(history, CurrentBuild(registry), now);
        var monthly = installed is null
            ? SecurityFinding.NotChecked("Installed updates", installedError!)
            : Newest(installed, isPaused: settings?.Any(f => f.Name == Pause) == true, now);

        SecurityPart[] parts =
        [
            new("Windows Update", settings ?? [SecurityFinding.NotChecked("Settings", settingsError!)]),
            new($"Updates that failed in the last {Days} days", failures),
            new("Monthly updates", [monthly]),
        ];
        return new UpdateReport(Summarize(parts), parts, installed);
    }

    private static (T? Value, string? Error) Try<T>(Func<T> read) where T : class
    {
        try
        {
            return (read(), null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    private static string Summarize(IReadOnlyList<SecurityPart> parts)
    {
        var all = parts.SelectMany(p => p.Findings).ToList();
        return (all.Count(f => f.Level == SecurityLevel.Problem), all.Any(f => !f.WasChecked)) switch
        {
            (0, false) => "Windows gets its updates.",
            (0, true) => "No problem was found, but not everything could be checked.",
            (1, _) => "One thing needs your attention.",
            var (problems, _) => $"{problems} things need your attention. Start with the first one.",
        };
    }

    // ─── What keeps Windows from updating ───────────────────────────────────

    internal static IReadOnlyList<SecurityFinding> Settings(IRegistry registry, long? freeSpace, DateTimeOffset now)
    {
        object? Policy(string name, string below = "") =>
            registry.ReadValue(RegistryHive.LocalMachine, WindowsUpdates.PolicyPath + below, name);

        var found = new List<SecurityFinding>();
        // Programs that turn off updates do it with these. KASPAR cannot know whether that was on purpose.
        string[] needed = ["wuauserv", "UsoSvc", "BITS", "CryptSvc", "TrustedInstaller"];
        var off = needed.Where(s => registry.ReadValue(RegistryHive.LocalMachine, $@"SYSTEM\CurrentControlSet\Services\{s}", "Start") is 4).ToList();
        if (off.Count > 0)
        {
            found.Add(new("Services", SecurityLevel.Problem,
                $"Updates need services that are turned off: {string.Join(", ", off)}. Set them to Manual in services.msc"));
        }
        if (Policy("DisableWindowsUpdateAccess") is 1 || Policy("DoNotConnectToWindowsUpdateInternetLocations") is 1)
        {
            found.Add(new("Policy", SecurityLevel.Problem,
                "A policy keeps Windows away from the update servers of Microsoft. Your company or another tweaking program set it"));
        }
        if (Policy("UseWUServer", @"\AU") is 1)
        {
            found.Add(new("Update server", SecurityLevel.Note,
                $"Windows gets its updates from {Policy("WUServer") as string ?? "another server"} and not from Microsoft. Normal for a PC of a company"));
        }
        if (Policy("NoAutoUpdate", @"\AU") is 1)
        {
            found.Add(new("Automatic updates", SecurityLevel.Note, "A policy turns them off, so updates only come when you look for them in Settings"));
        }
        if (freeSpace < PcHealth.WindowsNeeds)
        {
            found.Add(new("Free space", SecurityLevel.Problem,
                $"Only {DiskCleanup.FormatSize(freeSpace.Value)} are free on the Windows drive, which can be too little for updates. Free Up Space can help"));
        }
        if (WindowsUpdates.PausedUntil(registry, now) is { } until)
        {
            found.Add(new(Pause, SecurityLevel.Note, $"Updates are paused until {WindowsUpdates.DayOf(until)}. Windows Updates in KASPAR can resume them"));
        }
        if (NeedsRestart(registry))
        {
            found.Add(new("Restart", SecurityLevel.Note, "Windows waits for a restart to finish an update. Others may fail until then"));
        }
        return found.Count > 0 ? found : [new("Settings", SecurityLevel.Good, "Nothing keeps Windows from updating")];
    }

    private static bool NeedsRestart(IRegistry registry) =>
        // These keys are only there while Windows waits.
        registry.SubKeyNames(RegistryHive.LocalMachine, AutoUpdate).Contains("RebootRequired", StringComparer.OrdinalIgnoreCase)
        || registry.SubKeyNames(RegistryHive.LocalMachine, Servicing).Contains("RebootPending", StringComparer.OrdinalIgnoreCase);

    private static long? FreeSpace()
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ─── History ────────────────────────────────────────────────────────────

    private static IReadOnlyList<UpdateAttempt> ReadHistory()
    {
        var (code, output) = SystemCommand.Read(PowerShell,
            $"-NoProfile -NonInteractive -Command \"{Script}\"", TimeSpan.FromMinutes(2), Encoding.UTF8);
        return code == 0
            ? ParseHistory(output)
            : throw new InvalidOperationException("Windows Update did not answer.");
    }

    internal static IReadOnlyList<UpdateAttempt> ParseHistory(string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, UpdateJson.Default.UpdateHistory)?.Entries
                ?? throw new JsonException();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Windows gave an answer about its updates that KASPAR does not understand.", ex);
        }
    }

    /// <summary>The updates that failed and did not work later, the latest first.</summary>
    /// <param name="current">The build of Windows, to leave out what a later monthly update brought anyway.</param>
    internal static IReadOnlyList<SecurityFinding> Failures(IReadOnlyList<UpdateAttempt> history, (int Build, int Revision)? current, DateTimeOffset now)
    {
        var found = history.Where(a => !string.IsNullOrWhiteSpace(a.Title))
            .GroupBy(a => KindOf(a.Title!), StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var worked = g.Where(a => a.Worked).Select(a => a.Date).DefaultIfEmpty(DateTime.MinValue).Max();
                return g.Where(a => a.Failed && a.Date > worked && a.Date > now.UtcDateTime.AddDays(-Days)).OrderByDescending(a => a.Date).ToList();
            })
            .Where(failed => failed.Count > 0 && !IsIncluded(failed[0].Title!, current))
            .OrderByDescending(failed => failed[0].Date)
            .Select(failed =>
            {
                var last = failed[0];
                var app = StoreApp().Match(last.Title!);
                var isOld = last.Date < now.UtcDateTime.AddDays(-RecentDays);
                return new SecurityFinding(
                    app.Success ? last.Title![app.Length..] : last.Title!,
                    // The Store tries again by itself, and an app that is open cannot be updated.
                    app.Success || isOld ? SecurityLevel.Note : SecurityLevel.Problem,
                    $"Failed {CrashHistory.Times(failed.Count)}, last on "
                    + $"{last.Date.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}. {Explain(last)}");
            }).ToList();
        return found.Count > 0 ? found : [new("Updates", SecurityLevel.Good, "No update failed without working later")];
    }

    /// <summary>
    /// The title without what changes each month, so that the update of this month also counts for the one that failed before.
    /// Works in every language, because it only looks at numbers.
    /// </summary>
    internal static string KindOf(string title)
    {
        // Different drivers of one maker can differ in the number only.
        if (Driver().IsMatch(title) || StoreApp().IsMatch(title))
        {
            return title;
        }
        var kind = Spaces().Replace(Changing().Replace(title, " "), " ").Trim();
        return kind.Length > 0 ? kind : title;
    }

    private static bool IsIncluded(string title, (int Build, int Revision)? current) =>
        current is { } now && BuildInTitle().Matches(title)
            .Select(m => (Build: int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), Revision: int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)))
            .Any(b => b.Build < now.Build || (b.Build == now.Build && b.Revision <= now.Revision));

    private static (int Build, int Revision)? CurrentBuild(IRegistryReader registry)
    {
        try
        {
            return registry.ReadValue(RegistryHive.LocalMachine, VersionPath, "UBR") is int revision
                && int.TryParse(registry.ReadValue(RegistryHive.LocalMachine, VersionPath, "CurrentBuildNumber") as string,
                    NumberStyles.None, CultureInfo.InvariantCulture, out var build) ? (build, revision) : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return null;
        }
    }

    // ─── Errors ─────────────────────────────────────────────────────────────

    private const string SystemFiles = "Files of Windows are damaged. Run \"Windows files are damaged\" in Fix Problems, restart and try again";
    private const string Downloads = "The download is damaged or incomplete. Run \"Windows Update fails\" in Fix Problems and try again";
    private const string Connection = "Windows could not reach the update servers. Connection Check can find out why";
    private const string Server = "The update server refused or was busy. Try again later, and turn off a VPN or proxy";
    private const string Space = "There was not enough free space. Free Up Space can help";
    private const string Restart = "Something else was being installed or needed a restart. Restart the PC and try again";
    private const string Blocked = "Another program had a file open or blocked it, often a virus scanner. Restart the PC and try again";

    private static string Explain(UpdateAttempt attempt)
    {
        // The first number often only says that something failed.
        var (code, meaning) = Meaning(attempt.HResult) is { } known ? (attempt.HResult, known)
            : Meaning(attempt.Unmapped) is { } inner ? (attempt.Unmapped, inner)
            : (attempt.HResult != 0 ? attempt.HResult : attempt.Unmapped, "Run \"Windows Update fails\" in Fix Problems. If that does not help, search the internet for this code");
        return $"{meaning} (error 0x{code:X8})";
    }

    /// <summary>What an error means and what helps, or null. From the lists of Microsoft.</summary>
    internal static string? Meaning(int code) => unchecked((uint)code) switch
    {
        0x800F081F or 0x800F0831 or 0x80073701 or 0x80073712 or 0x8007371B or 0x80070570 => SystemFiles,
        0x8007000D or 0x80246007 or 0x80248007 or 0x80242006 or 0x80240034 or 0x80200053 => Downloads,
        0x8024402C or 0x80072EE2 or 0x80072EE7 or 0x80072EFD or 0x80072EFE or 0x80D02002 => Connection,
        0x80244017 or 0x80244018 or 0x80244019 or 0x8024401B or 0x80244022 => Server,
        0x80072F8F => "The secure connection failed, often because the clock is wrong. Run \"Clock is wrong\" in Fix Problems",
        0x80070070 or 0xC190020E => Space,
        0x80240016 or 0x80242014 or 0x80070BC9 => Restart,
        0x80070020 => Blocked,
        0x80070005 => "Windows was not allowed to change a file or setting, often because of a virus scanner or changed permissions. "
            + "Run \"Windows files are damaged\" in Fix Problems",
        0x800F0922 => "A step of the installation failed. Often the system partition is full or a VPN is on. Turn off the VPN and try again",
        0x80070643 => "The installer of the update failed. If it is for the recovery environment, the recovery partition is often too small, "
            + "which does no harm in daily use",
        0x80070422 or 0x8024002E => "Windows Update is turned off by a service or a policy",
        0x8024000B or 0x8024001E or 0x80240020 or 0x8024A10A => "It was interrupted, for example because the PC was turned off. Windows tries again",
        0x8024200B => "The installer of the update failed. For a driver, get the newest one from the maker of the device",
        0x800F0821 or 0x800F0920 => "It took too long. Close other programs, restart the PC and try again",
        0xC1900101 => "A driver stopped the new version of Windows. Update the drivers and unplug devices you do not need",
        0xC1900208 => "An old program or driver stops the new version of Windows. Update or uninstall it first",
        0xC1900200 => "This PC does not meet what the new version of Windows needs",
        0x80073D02 => "The app was open. Close it and look for updates in the Microsoft Store",
        _ => null,
    };

    // ─── Installed updates ──────────────────────────────────────────────────

    private static string ListInstalled()
    {
        var (code, text) = SystemCommand.Read("dism.exe", "/Online /English /Get-Packages /Format:List", TimeSpan.FromMinutes(5));
        return code == 0 ? text : throw new InvalidOperationException(DescribeError(code));
    }

    /// <summary>Without the servicing stack, which cannot be uninstalled, and without the parts of Windows itself.</summary>
    internal static IReadOnlyList<InstalledUpdate> ParseInstalled(string text, IReadOnlyList<UpdateAttempt> history)
    {
        var found = new List<InstalledUpdate>();
        string? id = null, state = null;
        foreach (var line in text.Split('\n'))
        {
            if (line.Split(':', 2) is not [var label, var after])
            {
                continue;
            }
            var value = after.Trim();
            switch (label.Trim())
            {
                case "Package Identity":
                    (id, state) = (value, null);
                    break;
                case "State":
                    state = value;
                    break;
                // The last line of a package.
                case "Install Time" when state == "Installed" && id is not null && PackageId().Match(id) is { Success: true } match:
                    DateTime? installed = DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;
                    found.Add(Describe(id, match.Groups[1].Value, match.Groups[2].Value, installed, history));
                    break;
            }
        }
        return found.OrderByDescending(u => u.Installed ?? DateTime.MinValue).ToList();
    }

    private static InstalledUpdate Describe(string id, string package, string version, DateTime? installed, IReadOnlyList<UpdateAttempt> history)
    {
        var isMonthly = package == "RollupFix";
        // For example 26100.2033.1.7, where the first two are the build of Windows that winver shows.
        var key = isMonthly ? string.Join('.', version.Split('.').Take(2)) : package;
        var inTitle = new Regex($@"\b{Regex.Escape(key)}\b", RegexOptions.IgnoreCase);
        var title = history.FirstOrDefault(a => a.Title is not null && a.Worked && inTitle.IsMatch(a.Title))?.Title;
        return new(id, key, title ?? (isMonthly ? $"Monthly update of Windows ({key})"
            : package.StartsWith("DotNet", StringComparison.Ordinal) ? $"Update of .NET Framework ({package})"
            : $"Update {package}"), installed, isMonthly);
    }

    private static SecurityFinding Newest(IReadOnlyList<InstalledUpdate> installed, bool isPaused, DateTimeOffset now)
    {
        if (installed.FirstOrDefault(u => u.IsMonthly) is not { Installed: { } date } newest)
        {
            return new("Newest one", SecurityLevel.Note, "Windows does not list any");
        }
        var days = (int)(now.LocalDateTime.Date - date.Date).TotalDays;
        var text = $"Installed on {date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        return days <= TooOldDays ? new(newest.Name, SecurityLevel.Good, text)
            : isPaused ? new(newest.Name, SecurityLevel.Note, $"{text}, {days} days ago, because updates are paused")
            : new(newest.Name, SecurityLevel.Problem, $"{text}, {days} days ago. Look for updates in Settings. "
                + "If there are none, this version of Windows may no longer get security fixes");
    }

    /// <summary>Returns true if the change is finished only after a restart. Windows Update may install the update again.</summary>
    public static bool Uninstall(InstalledUpdate update, Action<int> percent)
    {
        var code = SystemCommand.Run("dism.exe", Arguments(update), Long, percent);
        return code switch
        {
            0 => false,
            RestartRequired => true,
            _ => throw new InvalidOperationException(DescribeError(code)),
        };
    }

    internal static string Arguments(InstalledUpdate update) =>
        $"/Online /Remove-Package /PackageName:{update.Id} /NoRestart";

    internal static string DescribeError(int code) => unchecked((uint)code) switch
    {
        0x800F0825 => "Windows cannot uninstall this update. Some are permanent, and a cleanup of old updates makes the others permanent too.",
        0x800F0805 or 0x80070490 => "This update is no longer installed.",
        _ => OptionalFeatures.DescribeError(code),
    };

    // ─── Text ───────────────────────────────────────────────────────────────

    /// <summary>To ask somebody for help with.</summary>
    internal static string ToText(UpdateReport report, DateTime now) =>
        ConnectionCheck.ToText("Update Problems", report.Summary, report.Parts, now);

    /// <summary>For example "Package_for_KB5044033~31bf3856ad364e35~amd64~~10.0.1.2". Nothing else gets into the command of DISM.</summary>
    [GeneratedRegex(@"^Package_for_(RollupFix|KB[0-9]+|DotNetRollup[A-Za-z0-9_]*)~[0-9a-f]+~[A-Za-z0-9]+~[A-Za-z-]*~([0-9.]+)$")]
    private static partial Regex PackageId();

    /// <summary>What is in brackets, the number of the article, the month and the version.</summary>
    [GeneratedRegex(@"\([^)]*\)|\bKB[0-9]+\b|\b20[0-9]{2}-[0-9]{2}\b|\b[0-9]+(\.[0-9]+)+\b", RegexOptions.IgnoreCase)]
    private static partial Regex Changing();

    /// <summary>For example "Intel - net - 12.19.1.37".</summary>
    [GeneratedRegex(@" - [0-9][0-9./]*( [0-9:]+ [AP]M)?( - [0-9.]+)?$")]
    private static partial Regex Driver();

    /// <summary>The number of an app in the Store, which is in front of its name.</summary>
    [GeneratedRegex("^9[A-Z0-9]{11}-")]
    private static partial Regex StoreApp();

    /// <summary>In brackets, because the version of a driver can look the same.</summary>
    [GeneratedRegex(@"\(([0-9]{5})\.([0-9]{1,6})\)")]
    private static partial Regex BuildInTitle();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}

[JsonSerializable(typeof(UpdateHistory))]
internal sealed partial class UpdateJson : JsonSerializerContext;
