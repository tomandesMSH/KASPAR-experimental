using System.ComponentModel;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace KASPAR.Services.Tweaks;

internal enum FileUserKind
{
    /// <summary>A program of the user, which can be closed.</summary>
    Program,
    /// <summary>File Explorer with the taskbar, which has to come back.</summary>
    Explorer,
    Service,
    Windows,
    /// <summary>Runs for somebody else, or in the background without a service.</summary>
    OtherAccount,
    /// <summary>KASPAR was started from it, for example the terminal with the command.</summary>
    Starter,
}

/// <summary>A program that has files open.</summary>
/// <param name="Created">Together with the id this is unique, because Windows uses ids again.</param>
/// <param name="Title">What the program calls itself; null if it does not tell.</param>
/// <param name="Services">The names of the services that run in it.</param>
/// <param name="Paths">The first ones it has open, seen from the chosen folder.</param>
/// <param name="Count">How many it has open.</param>
internal sealed record FileUser(
    int Id, long Created, string Name, string? Title, FileUserKind Kind, IReadOnlyList<string> Services, IReadOnlyList<string> Paths, int Count)
{
    public string FullName => Title is null || Title.Equals(Name, StringComparison.OrdinalIgnoreCase) ? Name : $"{Title} ({Name})";

    public bool CanClose => Kind is FileUserKind.Program or FileUserKind.Explorer;

    /// <summary>For example "Uses a.docx, b.docx and 3 more".</summary>
    public string Uses => "Uses " + string.Join(", ", Paths) + (Count > Paths.Count ? $" and {Count - Paths.Count} more" : "");

    /// <summary>What to do if KASPAR does not close it; null if it can.</summary>
    public string? Advice => Kind switch
    {
        FileUserKind.Service => $"Background service: {string.Join(", ", Services)}. Stop it in services.msc, or restart the PC",
        FileUserKind.Windows => "Part of Windows. It can be a file that another PC has open over the network, a mounted ISO or VHD file, "
            + "the page file or a driver, for example of a virus scanner",
        FileUserKind.OtherAccount => "Runs for another account or in the background, so KASPAR leaves it alone",
        FileUserKind.Starter => "KASPAR was started from it. Close it yourself, or go to another folder in it",
        _ => null,
    };
}

/// <param name="Path">Where the chosen file or folder really is.</param>
/// <param name="Looked">How many files and folders were looked at.</param>
/// <param name="Unreadable">For how many Windows did not tell who uses them.</param>
/// <param name="OnlyShow">It belongs to Windows, and nearly every program uses files of Windows.</param>
internal sealed record FilesInUseReport(string Path, IReadOnlyList<FileUser> Users, int Looked, int Unreadable, bool OnlyShow = false)
{
    public IReadOnlyList<FileUser> Closable => OnlyShow ? [] : Users.Where(u => u.CanClose).ToList();

    public string Summary => (Users.Count switch
    {
        0 => "No program uses this.",
        1 => "One program uses this.",
        _ => $"{Users.Count} programs use this.",
    }) + (Unreadable > 0 ? $" Windows did not tell it for {Unreadable} of {Looked} files and folders." : "")
        + (OnlyShow && Users.Count > 0 ? " It is a part of Windows, so KASPAR closes none of them." : "");
}

/// <summary>Finds out which programs keep a file, a folder or a drive from being deleted, moved or ejected, and closes them.</summary>
internal static class FilesInUse
{
    /// <summary>More would not help to recognize what it is.</summary>
    private const int ShownPaths = 3;

    private static readonly TimeSpan TimeToClose = TimeSpan.FromSeconds(10);

    /// <summary>These belong to the session of the user, and without them the session ends or shows nothing.</summary>
    private static readonly HashSet<string> PartsOfWindows = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Registry", "Memory Compression", "Secure System", "smss.exe", "csrss.exe", "wininit.exe", "winlogon.exe", "services.exe",
        "lsass.exe", "LsaIso.exe", "svchost.exe", "dwm.exe", "fontdrvhost.exe", "LogonUI.exe", "sihost.exe",
    };

    // Nothing is skipped here: hidden and system files can be in use too.
    private static readonly EnumerationOptions Everything = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    /// <summary>What one program has open.</summary>
    internal sealed class Use
    {
        public List<string> Paths { get; } = [];
        public int Count { get; set; }
    }

    internal sealed record ScanResult(IReadOnlyDictionary<int, Use> Uses, int Looked, int Unreadable);

    /// <summary>Takes some seconds for a folder with many files.</summary>
    /// <param name="progress">Gets the number of files and folders so far, a few times per second.</param>
    public static FilesInUseReport Read(string path, Action<int>? progress = null, CancellationToken stop = default)
    {
        var real = FindReal(path);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        ThrowIfTooMuch(real, windows);

        var scan = Scan(real, IdsOf, progress, stop);
        if (scan.Unreadable == scan.Looked)
        {
            throw new InvalidOperationException("Windows does not tell who uses this. "
                + (AdminService.IsElevated() ? "Maybe it is protected or already being deleted." : "Run KASPAR as administrator."));
        }
        var users = Users(scan.Uses, SlowPcFacts.Processes(), ServicesById(), Environment.ProcessId, SlowPcFacts.TitleOf);
        return new(real, users, scan.Looked, scan.Unreadable, OnlyShow: IsSameOrInside(real, windows));
    }

    /// <summary>The path somebody typed or pasted. "Copy as path" in File Explorer puts it in quotes.</summary>
    internal static string FullPath(string text)
    {
        var path = text.Trim().Trim('"').Trim();
        if (path is [_, ':'])
        {
            path += @"\"; // or it would be the current folder on this drive
        }
        return Path.IsPathFullyQualified(path) ? Path.GetFullPath(path)
            : throw new ArgumentException(@"Enter the whole path, for example C:\Games\Save.");
    }

    /// <summary>Follows links, because a program uses the file behind it.</summary>
    private static string FindReal(string path)
    {
        const string prefix = @"\\?\", network = @"\\?\UNC\";
        const string onlyHere = "Only the PC that holds the files knows who uses them, so this does not work for a network drive.";
        // Before anything asks the network, which can take long.
        if (path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(onlyHere);
        }
        if (!Path.Exists(path))
        {
            throw new InvalidOperationException($"There is no file or folder {path}");
        }
        var real = SafeDelete.FinalPath(path) ?? path;
        return real.StartsWith(network, StringComparison.OrdinalIgnoreCase) ? throw new InvalidOperationException(onlyHere)
            : real.StartsWith(prefix, StringComparison.Ordinal) ? real[prefix.Length..]
            : real;
    }

    /// <summary>Every program uses something on the drive of Windows, and looking at all of it would take very long.</summary>
    internal static void ThrowIfTooMuch(string path, string windows)
    {
        if (!IsSame(path, windows) && IsSameOrInside(windows, path))
        {
            throw new InvalidOperationException("Every program uses something on the drive of Windows. Choose a folder or a file on it.");
        }
    }

    private static bool IsSame(string a, string b) =>
        Path.TrimEndingDirectorySeparator(a).Equals(Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);

    internal static bool IsSameOrInside(string path, string folder) => IsSame(path, folder)
        || path.StartsWith(Path.TrimEndingDirectorySeparator(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    // ─── Files ──────────────────────────────────────────────────────────────

    /// <summary>Looks at a file, or at a folder and everything below it. Does not follow links in it.</summary>
    /// <param name="idsOf">The processes that use a file or folder; null if Windows does not tell.</param>
    internal static ScanResult Scan(
        string root, Func<string, IReadOnlyList<int>?> idsOf, Action<int>? progress = null, CancellationToken stop = default)
    {
        var uses = new Dictionary<int, Use>();
        int looked = 0, unreadable = 0;
        var lastReport = Environment.TickCount64;

        void Look(string path)
        {
            stop.ThrowIfCancellationRequested();
            looked++;
            if (idsOf(path) is { } ids)
            {
                foreach (var id in ids.Distinct())
                {
                    if (!uses.TryGetValue(id, out var use))
                    {
                        uses[id] = use = new();
                    }
                    use.Count++;
                    if (use.Paths.Count < ShownPaths)
                    {
                        use.Paths.Add(path == root ? NameOf(root) : Path.GetRelativePath(root, path));
                    }
                }
            }
            else
            {
                unreadable++;
            }
            if (progress is not null && Environment.TickCount64 - lastReport >= 250)
            {
                lastReport = Environment.TickCount64;
                progress(looked);
            }
        }

        Look(root);
        // A stack instead of a method that calls itself, because folders can be nested thousands deep.
        var open = new Stack<string>();
        if (Directory.Exists(root))
        {
            open.Push(root);
        }
        while (open.TryPop(out var folder))
        {
            try
            {
                foreach (var (name, attributes, isFolder) in new FileSystemEnumerable<(string, FileAttributes, bool)>(
                    folder, (ref FileSystemEntry e) => (e.FileName.ToString(), e.Attributes, e.IsDirectory), Everything))
                {
                    var path = Path.Combine(folder, name);
                    Look(path);
                    if (isFolder && !SpaceUsage.IsElsewhere(path, attributes))
                    {
                        open.Push(path);
                    }
                }
            }
            catch (DirectoryNotFoundException)
            {
                // deleted in the meantime
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                looked++;
                unreadable++; // what is in it
            }
        }
        return new(uses, looked, unreadable);
    }

    /// <summary>A drive has no name, only its path.</summary>
    private static string NameOf(string path) => Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path;

    // ─── Programs ───────────────────────────────────────────────────────────

    /// <summary>Who they are, the ones that can be closed first. Without KASPAR itself.</summary>
    internal static IReadOnlyList<FileUser> Users(
        IReadOnlyDictionary<int, Use> uses, IReadOnlyList<ProcessSample> processes, ILookup<int, string> services, int self,
        Func<int, string?> titleOf)
    {
        var byId = processes.ToDictionary(p => p.Id);
        var session = byId.GetValueOrDefault(self)?.Session;
        var starters = Starters(byId, self);
        return uses.Where(u => u.Key != self && byId.ContainsKey(u.Key)) // the others have ended since then
            .Select(u =>
            {
                var process = byId[u.Key];
                var own = services[u.Key].Order(StringComparer.OrdinalIgnoreCase).ToList();
                var kind = own.Count > 0 ? FileUserKind.Service
                    : process.Id <= 4 || PartsOfWindows.Contains(process.Name) ? FileUserKind.Windows
                    : process.Session != session ? FileUserKind.OtherAccount
                    : process.Name.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) ? FileUserKind.Explorer
                    : starters.Contains(process.Id) ? FileUserKind.Starter
                    : FileUserKind.Program;
                return new FileUser(process.Id, process.Created, process.Name, titleOf(process.Id), kind, own, u.Value.Paths, u.Value.Count);
            })
            .OrderByDescending(u => u.CanClose).ThenBy(u => u.Name, StringComparer.OrdinalIgnoreCase).ThenBy(u => u.Id)
            .ToList();
    }

    /// <summary>The program that started KASPAR, the one that started that, and so on.</summary>
    private static HashSet<int> Starters(Dictionary<int, ProcessSample> byId, int self)
    {
        var found = new HashSet<int>();
        var current = byId.GetValueOrDefault(self);
        while (current is not null && byId.TryGetValue(current.Parent, out var parent)
            // A later one only got the id of a parent that has ended.
            && parent.Created <= current.Created && parent.Id != self && found.Add(parent.Id))
        {
            current = parent;
        }
        return found;
    }

    /// <summary>
    /// Closes a program the way its X does, so it can ask whether to save. Returns false if it is still open after some
    /// seconds or has no window. Explorer is restarted, because it is also the taskbar.
    /// </summary>
    /// <param name="end">If it does not close by itself, ends it. What is not saved is lost then.</param>
    public static bool Close(FileUser user, bool end)
    {
        if (!user.CanClose)
        {
            throw new InvalidOperationException(user.Advice);
        }
        if (user.Kind == FileUserKind.Explorer)
        {
            TweakLibrary.RestartExplorer();
            return true;
        }
        try
        {
            using var process = Process.GetProcessById(user.Id);
            if (process.StartTime.ToFileTimeUtc() != user.Created)
            {
                return true; // another program has its id now
            }
            if (process.CloseMainWindow() && process.WaitForExit(TimeToClose))
            {
                return true;
            }
            if (!end)
            {
                return process.HasExited;
            }
            // Windows would stop with a blue screen.
            if (!IsProcessCritical(process.SafeHandle, out var critical) || critical)
            {
                throw new InvalidOperationException("Windows needs it, so it cannot be ended.");
            }
            process.Kill();
            return process.WaitForExit(TimeToClose) ? true : throw new InvalidOperationException("It does not end. Restart the PC.");
        }
        catch (ArgumentException)
        {
            return true; // ended by itself
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"Windows does not let KASPAR close it: {ex.Message}", ex);
        }
    }

    // ─── Windows ────────────────────────────────────────────────────────────

    private const int Success = 0, TooSmall = unchecked((int)0xC0000004);

    /// <summary>
    /// Asks Windows which processes have a file or folder open or run code from it. The documented Restart Manager uses
    /// the same question, but refuses folders and does not say which file it was.
    /// </summary>
    private static IReadOnlyList<int>? IdsOf(string path)
    {
        const uint readAttributes = 0x80, shareAll = 0x1 | 0x2 | 0x4, openExisting = 3;
        const uint backupSemantics = 0x0200_0000, openReparsePoint = 0x0020_0000; // the first one is needed for folders
        const int processIdsUsingFile = 47, fileNotFound = 2, pathNotFound = 3;
        // Without the prefix Windows refuses long paths and names that end with a dot.
        using var file = CreateFile(path.StartsWith(@"\\", StringComparison.Ordinal) ? path : @"\\?\" + path,
            readAttributes, shareAll, 0, openExisting, backupSemantics | openReparsePoint, 0);
        if (file.IsInvalid)
        {
            return Marshal.GetLastPInvokeError() is fileNotFound or pathNotFound ? [] : null;
        }
        for (var size = 64; size <= 64 * 1024; size *= 4)
        {
            var buffer = new nint[size];
            var status = NtQueryInformationFile(file, out _, buffer, size * nint.Size, processIdsUsingFile);
            if (status != TooSmall)
            {
                return status == Success ? ParseIds(buffer) : null;
            }
        }
        return null;
    }

    /// <summary>FILE_PROCESS_IDS_USING_FILE_INFORMATION: the count with 32 bit, a gap on 64 bit Windows, and the ids.</summary>
    internal static IReadOnlyList<int> ParseIds(nint[] buffer)
    {
        var count = (int)Math.Min((long)buffer[0] & 0xFFFF_FFFF, buffer.Length - 1);
        return buffer.Skip(1).Take(count).Select(id => (int)id).ToList();
    }

    /// <summary>The names of the running services by the process they run in. Empty if Windows does not tell.</summary>
    private static ILookup<int, string> ServicesById()
    {
        const uint connect = 0x1, enumerate = 0x4, programs = 0x30, active = 0x1;
        var found = new List<(int Id, string Name)>();
        var manager = OpenSCManager(null, null, connect | enumerate);
        if (manager != 0)
        {
            try
            {
                uint next = 0;
                EnumServicesStatusEx(manager, 0, programs, active, 0, 0, out var size, out _, ref next, null);
                // Another service can start until the next call.
                size += 16 * 1024;
                var buffer = Marshal.AllocHGlobal((int)size);
                try
                {
                    next = 0;
                    if (EnumServicesStatusEx(manager, 0, programs, active, buffer, size, out _, out var count, ref next, null))
                    {
                        for (var i = 0; i < count; i++)
                        {
                            var service = Marshal.PtrToStructure<ServiceStatus>(buffer + i * Marshal.SizeOf<ServiceStatus>());
                            found.Add((service.ProcessId, Marshal.PtrToStringUni(service.DisplayName) ?? ""));
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                CloseServiceHandle(manager);
            }
        }
        return found.ToLookup(s => s.Id, s => s.Name);
    }

    /// <summary>ENUM_SERVICE_STATUS_PROCESS.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public nint Name, DisplayName;
        public int Type, State, Accepted, ExitCode, OwnExitCode, CheckPoint, WaitHint, ProcessId, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus
    {
        public nint Status, Information;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationFile(SafeFileHandle file, out IoStatus io, [Out] nint[] buffer, int size, int what);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessCritical(SafeProcessHandle process, [MarshalAs(UnmanagedType.Bool)] out bool critical);

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode)]
    private static extern nint OpenSCManager(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", EntryPoint = "EnumServicesStatusExW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumServicesStatusEx(
        nint manager, int level, uint type, uint state, nint buffer, uint size, out uint needed, out uint count, ref uint next, string? group);

    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(nint handle);
}
