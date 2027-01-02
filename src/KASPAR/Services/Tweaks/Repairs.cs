using System.Diagnostics;
using Microsoft.Win32;

namespace KASPAR.Services.Tweaks;

/// <summary>One thing the Fix Problems tool can do.</summary>
/// <param name="Id">For the command line, so it must stay the same.</param>
/// <param name="Run">Throws if it did not work. Gets a callback for its progress in percent.</param>
internal sealed record Repair(string Id, string Name, string Description, Action<Action<int>> Run, bool NeedsRestart = false);

/// <summary>Well-known repairs that need no choices. They only use tools and folders that belong to Windows.</summary>
internal static class Repairs
{
    private static readonly TimeSpan Short = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Long = TimeSpan.FromHours(2);

    public static IReadOnlyList<Repair> All { get; } =
    [
        new("taskbar", "Taskbar, Start or desktop hangs", "Restarts Explorer. Open folder windows are closed",
            _ => TweakLibrary.RestartExplorer()),
        new("icons", "Icons or previews are wrong", "Deletes the saved icons and previews, which Windows makes again. Restarts Explorer",
            _ => ResetIcons()),
        new("folder-views", "Folders look different each time", "Forgets the view, sorting and column widths of every folder. Restarts Explorer",
            _ => ResetFolderViews()),
        new("search", "Search finds nothing or stays empty", "Makes the search index again. Until that is done, which can take hours, search finds less",
            _ => RebuildSearchIndex()),
        new("sound", "No sound", "Restarts the sound services. Programs that play something may have to be restarted",
            _ => RestartSound()),
        new("store", "Microsoft Store does not open", "Closes it, empties its cache and checks what it needs. Your apps stay",
            _ => ResetStore()),
        new("printer", "Printer does not print", "Deletes all waiting print jobs and restarts the print service",
            _ => ClearPrintQueue()),
        new("network", "Websites do not open", "Clears saved DNS answers and resets Winsock. A VPN program may have to be installed again",
            _ => ResetNetwork(), NeedsRestart: true),
        new("windows-update", "Windows Update fails", "Deletes its downloads and its list of past updates. Installed updates stay",
            _ => ResetWindowsUpdate()),
        new("clock", "Clock is wrong", "Gets the time from the internet again",
            _ => SyncClock()),
        new("system-files", "Windows files are damaged", "Checks and repairs them with DISM and SFC. Takes 10 to 60 minutes and needs the internet",
            RepairSystemFiles),
    ];

    private static void ResetIcons()
    {
        ThrowIfOtherAccount();
        string[] kinds = ["iconcache_", "thumbcache_"];
        var left = 0;
        TweakLibrary.RestartExplorer(() =>
        {
            // What the new Explorer writes from now on is fine, and it has those files open.
            var closed = DateTime.UtcNow;
            for (var attempt = 1; attempt <= 5; attempt++)
            {
                left = DiskCleanup.Clean([DiskCleanup.Local("Microsoft", "Windows", "Explorer")], closed, keepSubfolders: true,
                    name => kinds.Any(k => name.StartsWith(k, StringComparison.OrdinalIgnoreCase))).Skipped;
                if (left == 0)
                {
                    return;
                }
                Thread.Sleep(200); // a program that shows previews may still have them open
            }
        });
        if (left > 0)
        {
            throw new IOException($"{left} file(s) with saved icons are in use. Restart the PC and try again before you open a folder.");
        }
    }

    /// <summary>Only the folders. The places of the icons on the desktop are in another key.</summary>
    private static void ResetFolderViews()
    {
        const string shell = @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell";
        ThrowIfOtherAccount();
        // While Explorer is closed, because it saves the views of its open windows.
        TweakLibrary.RestartExplorer(() =>
        {
            var registry = new SystemRegistry();
            registry.DeleteTree(RegistryHive.CurrentUser, $@"{shell}\Bags");
            registry.DeleteTree(RegistryHive.CurrentUser, $@"{shell}\BagMRU");
        });
    }

    internal const string SearchKey = @"SOFTWARE\Microsoft\Windows Search", SearchIsSetUp = "SetupCompletedSuccessfully";

    private static void RebuildSearchIndex()
    {
        const string service = "WSearch";
        var registry = new SystemRegistry();
        if (WindowsServices.CurrentStart(registry, service) is null)
        {
            throw new InvalidOperationException("This Windows has no search index.");
        }
        if (WindowsServices.IsDisabled(service))
        {
            throw new InvalidOperationException("The search index is turned off. Turn on Search Index in Background Services first.");
        }
        Stop(service);
        try
        {
            // The service looks at this when it starts, and makes a new index if it is 0.
            registry.WriteValue(RegistryHive.LocalMachine, SearchKey, SearchIsSetUp, 0);
        }
        finally
        {
            Start(service);
        }
        // The window of the search can be the part that hangs. Windows opens it again when it is needed.
        Close("SearchHost", "SearchApp");
    }

    private static void RestartSound()
    {
        try
        {
            Stop("AudioEndpointBuilder"); // also stops Audiosrv, which needs it
        }
        finally
        {
            Start("Audiosrv"); // also starts the other one
        }
    }

    private static void ResetStore()
    {
        ThrowIfOtherAccount();
        var folder = DiskCleanup.Local("Packages", "Microsoft.WindowsStore_8wekyb3d8bbwe");
        if (!Directory.Exists(folder.Path))
        {
            throw new InvalidOperationException("The Microsoft Store is not installed for this account.");
        }
        Close("WinStore.App");
        // Its settings and the sign-in are in the folders next to it.
        DiskCleanup.Clean([folder with { Below = Path.Combine(folder.Below, "LocalCache") }], DateTime.UtcNow, keepSubfolders: true);
        if (StoreObstacle(new SystemRegistry()) is { } obstacle)
        {
            throw new InvalidOperationException(obstacle);
        }
    }

    /// <summary>What keeps the Store from working although nothing is broken; null if there is nothing.</summary>
    internal static string? StoreObstacle(IRegistryReader registry)
    {
        const string policies = @"SOFTWARE\Policies\Microsoft\WindowsStore";
        if (registry.ReadValue(RegistryHive.LocalMachine, policies, "RemoveWindowsStore") is 1
            || registry.ReadValue(RegistryHive.CurrentUser, policies, "RemoveWindowsStore") is 1)
        {
            return "A policy turns the Microsoft Store off. Your company or another tweaking program set it.";
        }
        // Programs that turn off updates or telemetry often turn these off too. KASPAR cannot know whether that was on purpose.
        string[] needed = ["wuauserv", "BITS", "InstallService", "ClipSVC", "AppXSvc", "LicenseManager"];
        var off = needed.Where(s => registry.ReadValue(RegistryHive.LocalMachine, $@"SYSTEM\CurrentControlSet\Services\{s}", "Start") is 4).ToList();
        return off.Count == 0 ? null
            : $"The Microsoft Store needs services that are turned off: {string.Join(", ", off)}. Set them to Manual in services.msc.";
    }

    private static void ClearPrintQueue()
    {
        Stop("Spooler");
        int left;
        try
        {
            left = DeleteFiles(Path.Combine(Environment.SystemDirectory, "spool", "PRINTERS"));
        }
        finally
        {
            // Also if it was stopped before, because then nothing can be printed.
            Start("Spooler");
        }
        if (left > 0)
        {
            throw new IOException($"{left} file(s) of the print queue could not be deleted.");
        }
    }

    private static void ResetNetwork()
    {
        Check("ipconfig.exe", "/flushdns");
        Check("netsh.exe", "winsock reset");
    }

    /// <summary>Microsoft's own steps: stop the service and delete its folder, which Windows then creates again.</summary>
    private static void ResetWindowsUpdate()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SoftwareDistribution");
        var transfersRan = Stop("bits");
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                // Every time, because Windows may start it again at any moment. It also comes back by itself afterwards.
                Stop("wuauserv");
                try
                {
                    MoveAwayAndDelete(folder);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt == 5)
                    {
                        throw new IOException("Windows Update is busy. Restart the PC and try again.", ex);
                    }
                    Thread.Sleep(1000);
                }
            }
        }
        finally
        {
            if (transfersRan)
            {
                Start("bits");
            }
        }
    }

    private static void SyncClock()
    {
        // Off by default on many PCs. The exit code says nothing, it is also an error if the service runs already.
        SystemCommand.Run("net.exe", "start w32time", Short);
        Check("w32tm.exe", "/resync /rediscover");
    }

    private static void RepairSystemFiles(Action<int> percent)
    {
        const int restartRequired = 3010;
        // DISM first, because SFC takes its replacements from the files DISM repairs.
        var dism = SystemCommand.Run("dism.exe", "/Online /Cleanup-Image /RestoreHealth /NoRestart", Long, p => percent(p / 2));
        // Even if DISM failed, for example without internet: SFC may still have what it needs.
        var sfc = SystemCommand.Run("sfc.exe", "/scannow", Long, p => percent(50 + p / 2));

        var problems = new List<string>();
        if (dism is not (0 or restartRequired))
        {
            problems.Add($"DISM reported error 0x{dism:X8}, see Logs\\DISM\\dism.log in the Windows folder.");
        }
        if (sfc != 0)
        {
            problems.Add($"SFC reported error {sfc}, see Logs\\CBS\\CBS.log in the Windows folder.");
        }
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", problems));
        }
    }

    // ─── Helpers ────────────────────────────────────────────────────────────

    /// <summary>Returns whether the service was running. One that is stopped already is fine.</summary>
    private static bool Stop(string service) => SystemCommand.Run("net.exe", $"stop {service} /y", Short) == 0;

    private static void Start(string service)
    {
        if (SystemCommand.Run("net.exe", $"start {service}", Short) != 0)
        {
            throw new InvalidOperationException(WindowsServices.IsDisabled(service)
                ? $"The service {service} is turned off. If KASPAR did that, turn it on in Background Services."
                : $"The service {service} could not be started.");
        }
    }

    /// <summary>Closes the programs with these names, but not those of other users who are signed in.</summary>
    private static void Close(params string[] names)
    {
        using var self = Process.GetCurrentProcess();
        foreach (var process in names.SelectMany(Process.GetProcessesByName))
        {
            using (process)
            {
                try
                {
                    if (process.SessionId == self.SessionId)
                    {
                        process.Kill();
                        process.WaitForExit(5000);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // closed by itself, or Windows protects it
                }
            }
        }
    }

    /// <summary>For repairs of files and settings that each user has. Those of the account KASPAR runs as would be the wrong ones.</summary>
    private static void ThrowIfOtherAccount()
    {
        if (SignedInUser.Other is { Sid: null } user)
        {
            throw new InvalidOperationException($"KASPAR runs as another account and cannot repair this for {user.Name}.");
        }
    }

    private static void Check(string tool, string arguments)
    {
        if (SystemCommand.Run(tool, arguments, Short) is var code && code != 0)
        {
            throw new InvalidOperationException($"{tool} {arguments} failed (error {code}).");
        }
    }

    /// <summary>Deletes the files directly in a folder and returns how many are still there.</summary>
    internal static int DeleteFiles(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return 0;
        }
        var left = 0;
        foreach (var file in Directory.GetFiles(folder))
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                left++;
            }
        }
        return left;
    }

    /// <summary>
    /// Renames the folder before deleting it, so it is either gone as a whole or, if a file in it is in use, untouched.
    /// </summary>
    internal static void MoveAwayAndDelete(string folder)
    {
        var old = folder + ".kaspar-old";
        if (Directory.Exists(old))
        {
            Directory.Delete(old, recursive: true); // left over from last time
        }
        if (!Directory.Exists(folder))
        {
            return;
        }
        Directory.Move(folder, old);
        try
        {
            Directory.Delete(old, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Windows no longer uses it; the next run deletes the rest.
        }
    }
}
