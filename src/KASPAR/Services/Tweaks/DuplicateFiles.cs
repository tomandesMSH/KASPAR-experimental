using System.Globalization;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace KASPAR.Services.Tweaks;

internal sealed record DuplicateFile(string Path, DateTime Modified);

/// <summary>Files with the same content.</summary>
/// <param name="Size">Of each of them.</param>
/// <param name="Files">At least two. The first is the one that looks most like the original.</param>
internal sealed record DuplicateGroup(long Size, IReadOnlyList<DuplicateFile> Files)
{
    public long Extra => Size * (Files.Count - 1);

    /// <summary>All but the one that looks most like the original.</summary>
    public IReadOnlyList<string> ExtraPaths => Files.Skip(1).Select(f => f.Path).ToList();
}

/// <param name="Groups">Those that waste the most space first.</param>
/// <param name="Looked">How many files were large enough to look at.</param>
/// <param name="Unreadable">How many files and folders could not be read.</param>
/// <param name="OnlyOnline">How many files are not on this PC, so reading them would download them.</param>
/// <param name="Programs">How many folders of programs and projects were left out.</param>
/// <param name="Obstacle">Why KASPAR cannot move copies to the Recycle Bin here, or null.</param>
internal sealed record DuplicateReport(
    IReadOnlyList<DuplicateGroup> Groups, int Looked, int Unreadable = 0, int OnlyOnline = 0, int Programs = 0, string? Obstacle = null)
{
    public int ExtraFiles => Groups.Sum(g => g.Files.Count - 1);

    public long Extra => Groups.Sum(g => g.Extra);

    public string Summary => (Groups.Count == 0
            ? $"No file is there twice. {Count(Looked)} file(s) were looked at."
            : $"{Count(Groups.Count)} file(s) are there more than once. The {Count(ExtraFiles)} extra copies take {DiskCleanup.FormatSize(Extra)}.")
        + (Programs > 0 ? $" {Count(Programs)} folder(s) of programs and projects were left out, because those need their copies." : "")
        + (OnlyOnline > 0 ? $" {Count(OnlyOnline)} file(s) are only on the internet and take no space here." : "")
        + (Unreadable > 0 ? $" {Count(Unreadable)} file(s) or folder(s) could not be read." : "");

    private static string Count(int number) => number.ToString("N0", CultureInfo.InvariantCulture);
}

/// <param name="ToCompare">How many bytes have to be read; 0 while the files are still being listed.</param>
internal readonly record struct DuplicateProgress(int Files, long Compared, long ToCompare);

/// <param name="Problems">One line for each file that was left.</param>
internal sealed record DuplicateRemoval(IReadOnlyList<string> Moved, long Bytes, IReadOnlyList<string> Problems);

/// <summary>What tells a file apart from a second name for the same file.</summary>
internal readonly record struct FileId(uint Drive, ulong Number);

/// <summary>Where nothing is searched, because Windows, programs or other people need the copies there.</summary>
/// <param name="profile">The folder of the user, such as C:\Users\Anna. The ones next to it belong to others.</param>
internal sealed class DuplicateLimits(IReadOnlyList<string> leftOut, string profile)
{
    /// <summary>Directly on any drive, because a second drive can hold programs or an older Windows.</summary>
    private static readonly HashSet<string> OnDrive = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "Windows.old", "Program Files", "Program Files (x86)", "ProgramData", "WindowsApps", "XboxGames",
        "$Recycle.Bin", "System Volume Information", "Recovery",
    };

    /// <summary>In any folder.</summary>
    private static readonly HashSet<string> Anywhere = new(StringComparer.OrdinalIgnoreCase) { "steamapps", "node_modules" };

    public bool Contains(string folder)
    {
        if (leftOut.Any(l => FilesInUse.IsSameOrInside(folder, l)) || IsOfSomebodyElse(folder))
        {
            return true;
        }
        for (var current = Path.TrimEndingDirectorySeparator(folder); Path.GetDirectoryName(current) is { } parent; current = parent)
        {
            var name = Path.GetFileName(current);
            if (Anywhere.Contains(name) || (OnDrive.Contains(name) && Path.GetDirectoryName(parent) is null))
            {
                return true;
            }
        }
        return false;
    }

    private bool IsOfSomebodyElse(string folder) =>
        // A profile directly on a drive says nothing about the folders next to it.
        Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(profile)) is { } all && Path.GetDirectoryName(all) is not null
        && FilesInUse.IsSameOrInside(folder, all) && !FilesInUse.IsSameOrInside(all, folder)
        && !FilesInUse.IsSameOrInside(folder, profile);
}

/// <summary>Finds files with the same content, and moves the copies nobody needs to the Recycle Bin.</summary>
internal static partial class DuplicateFiles
{
    /// <summary>Smaller ones free hardly any space, and programs keep many of them on purpose.</summary>
    internal const long SmallestSize = 100 * 1024;

    private const int StartSize = 64 * 1024, BufferSize = 1024 * 1024;

    // Hidden ones are looked at too, to count them as left out and to recognize projects.
    private static readonly EnumerationOptions Everything = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    /// <summary>Parts of programs, which each need their own copy.</summary>
    private static readonly HashSet<string> ProgramParts = new(StringComparer.OrdinalIgnoreCase) { ".dll", ".sys", ".ocx", ".drv", ".so", ".pyd" };

    /// <summary>A file or folder that only the main folder of a project has.</summary>
    private static readonly HashSet<string> ProjectSigns = new(StringComparer.OrdinalIgnoreCase) { ".git", ".svn", ".hg", "package.json" };

    /// <summary>Here a single DLL does not make everything around it a program.</summary>
    private static readonly HashSet<string> PersonalFolders = new(StringComparer.OrdinalIgnoreCase) { "Desktop", "Documents", "Downloads" };

    private readonly record struct Found(string Name, long Size, DateTime Modified, FileAttributes Attributes, bool IsFolder);

    private sealed record Candidate(string Path, long Size, DateTime Modified);

    /// <summary>The folder of the user, where the search starts.</summary>
    public static string UsersFolder() =>
        (SignedInUser.Other is { Sid: { } sid } ? SignedInUser.ProfileFolder(sid) : null)
        ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Changes nothing. Reads every file that has the same size as another one, so it can take minutes.</summary>
    public static DuplicateReport Read(string folder, Action<DuplicateProgress>? progress = null, CancellationToken stop = default)
    {
        var limits = LimitsOfThisPc();
        var report = Scan(FindReal(folder, limits), limits, IdOf, progress, stop);
        // The file would go to the Recycle Bin of the account KASPAR runs as, where the user does not find it.
        return SignedInUser.Other is { } user
            ? report with { Obstacle = $"KASPAR runs as another account than {user.Name}, so it only shows the copies. Delete them in File Explorer." }
            : report;
    }

    private static DuplicateLimits LimitsOfThisPc()
    {
        static string Folder(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder);
        var profile = UsersFolder();
        return new(new[]
        {
            Folder(Environment.SpecialFolder.Windows), Folder(Environment.SpecialFolder.ProgramFiles),
            Folder(Environment.SpecialFolder.ProgramFilesX86), Folder(Environment.SpecialFolder.CommonApplicationData),
            Path.Combine(profile, "AppData"),
        }.Where(f => f.Length > 0).ToList(), profile);
    }

    /// <summary>Follows links, so that no folder of Windows is reached through another name.</summary>
    private static string FindReal(string path, DuplicateLimits limits)
    {
        const string prefix = @"\\?\", network = @"\\?\UNC\";
        const string noRecycleBin = "A network drive has no Recycle Bin, so this does not work there.";
        // Before anything asks the network, which can take long.
        if (path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(noRecycleBin);
        }
        if (!Directory.Exists(path))
        {
            throw new InvalidOperationException($"There is no folder {path}");
        }
        var real = SafeDelete.FinalPath(path) ?? path;
        if (real.StartsWith(network, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(noRecycleBin);
        }
        real = real.StartsWith(prefix, StringComparison.Ordinal) ? real[prefix.Length..] : real;
        return limits.Contains(real)
            ? throw new InvalidOperationException("Windows, programs or another user need the files there, also when they are there twice. Choose a folder with your own files.")
            : real;
    }

    // ─── Search ─────────────────────────────────────────────────────────────

    /// <param name="idOf">Null if Windows does not tell, and then the file is left out.</param>
    internal static DuplicateReport Scan(
        string root, DuplicateLimits limits, Func<SafeFileHandle, FileId?> idOf, Action<DuplicateProgress>? progress = null,
        CancellationToken stop = default, long smallest = SmallestSize)
    {
        int looked = 0, unreadable = 0, onlyOnline = 0, programs = 0;
        long compared = 0, toCompare = 0, lastReport = Environment.TickCount64;
        void Report()
        {
            if (progress is not null && Environment.TickCount64 - lastReport >= 250)
            {
                lastReport = Environment.TickCount64;
                progress(new(looked, compared, toCompare));
            }
        }

        var bySize = new Dictionary<long, List<Candidate>>();
        // A stack instead of a method that calls itself, because folders can be nested thousands deep.
        var open = new Stack<string>([root]);
        while (open.TryPop(out var folder))
        {
            stop.ThrowIfCancellationRequested();
            List<Found> content;
            try
            {
                content = new FileSystemEnumerable<Found>(folder, ToFound, Everything).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && folder != root)
            {
                // Also a folder that was deleted in the meantime; only the first one has to be there.
                unreadable++;
                continue;
            }
            if (folder != root && IsProgramOrProject(folder, content))
            {
                programs++;
                continue;
            }

            foreach (var found in content)
            {
                var path = Path.Combine(folder, found.Name);
                // Programs hide what the user should not touch, such as AppData.
                if ((found.Attributes & FileAttributes.Hidden) != 0 || (found.IsFolder && limits.Contains(path)))
                {
                    continue;
                }
                if (!found.IsFolder && (found.Size < smallest || ProgramParts.Contains(Path.GetExtension(found.Name))))
                {
                    continue;
                }
                if (!found.IsFolder && (found.Attributes & SpaceUsage.OnlyOnline) != 0)
                {
                    onlyOnline++;
                    continue;
                }
                if (SpaceUsage.IsElsewhere(path, found.Attributes))
                {
                    continue;
                }
                if (found.IsFolder)
                {
                    open.Push(path);
                    continue;
                }

                looked++;
                if (!bySize.TryGetValue(found.Size, out var sameSize))
                {
                    bySize[found.Size] = sameSize = [];
                }
                sameSize.Add(new(path, found.Size, found.Modified));
            }
            Report();
        }

        var ids = new HashSet<FileId>();
        var buffer = new byte[BufferSize];

        // Most files of the same size already differ at the start, so only few have to be read to the end.
        string? StartOf(Candidate file)
        {
            stop.ThrowIfCancellationRequested();
            Report();
            try
            {
                using var stream = Open(file.Path);
                if (idOf(stream.SafeFileHandle) is not { } id)
                {
                    unreadable++;
                    return null;
                }
                // Two names for one file take no extra space, and without this KASPAR could take one for a copy of the other.
                if (!ids.Add(id))
                {
                    return null;
                }
                var start = new byte[Math.Min(StartSize, file.Size)];
                stream.ReadExactly(start);
                return Convert.ToHexString(SHA256.HashData(start));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unreadable++;
                return null;
            }
        }
        string? ContentOf(Candidate file)
        {
            var before = compared;
            try
            {
                using var stream = Open(file.Path);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                int read;
                while ((read = stream.Read(buffer)) > 0)
                {
                    stop.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, read);
                    compared += read;
                    Report();
                }
                // One that is being written right now is not finished.
                return compared - before == file.Size ? Convert.ToHexString(hash.GetHashAndReset()) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unreadable++;
                return null;
            }
            finally
            {
                compared = before + file.Size;
            }
        }

        var sameStart = bySize.Values.Where(files => files.Count > 1).SelectMany(files => Alike(files, StartOf)).ToList();
        toCompare = sameStart.Sum(files => files.Sum(f => f.Size));
        var groups = sameStart.SelectMany(files => Alike(files, ContentOf))
            .Select(files => new DuplicateGroup(files[0].Size, OriginalFirst(files.Select(f => new DuplicateFile(f.Path, f.Modified)))))
            .OrderByDescending(g => g.Extra).ThenBy(g => g.Files[0].Path, StringComparer.OrdinalIgnoreCase).ToList();
        return new(groups, looked, unreadable, onlyOnline, programs);
    }

    private static IEnumerable<List<Candidate>> Alike(List<Candidate> files, Func<Candidate, string?> key) =>
        files.Select(f => (File: f, Key: key(f))).Where(f => f.Key is not null)
            .GroupBy(f => f.Key, f => f.File).Select(g => g.ToList()).Where(g => g.Count > 1);

    private static bool IsProgramOrProject(string folder, List<Found> content) =>
        content.Any(f => ProjectSigns.Contains(f.Name))
        || (!PersonalFolders.Contains(Path.GetFileName(folder))
            && content.Any(f => !f.IsFolder && Path.GetExtension(f.Name).Equals(".dll", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Not named like a copy, not just downloaded, and the oldest: that is most likely where the user looks for it.</summary>
    internal static IReadOnlyList<DuplicateFile> OriginalFirst(IEnumerable<DuplicateFile> files) => files
        .OrderBy(f => CopyName().IsMatch(Path.GetFileNameWithoutExtension(f.Path)))
        .ThenBy(f => f.Path.Split('\\', '/').SkipLast(1).Contains("Downloads", StringComparer.OrdinalIgnoreCase))
        .ThenBy(f => f.Modified).ThenBy(f => f.Path.Length).ThenBy(f => f.Path, StringComparer.Ordinal).ToList();

    /// <summary>"a (1)" from a browser and "a - Copy" from File Explorer, also in some other languages.</summary>
    [GeneratedRegex(@"(\s*\(\d{1,3}\)| - (Copy|Kopie|Kopia|Copie|Copia|Cópia|Kopi|Kopio|Kopija|Kopya)( \(\d+\))?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CopyName();

    private static Found ToFound(ref FileSystemEntry entry) => new(
        entry.FileName.ToString(), entry.IsDirectory ? 0 : entry.Length, entry.LastWriteTimeUtc.UtcDateTime, entry.Attributes, entry.IsDirectory);

    /// <summary>Other programs can go on using the file.</summary>
    private static FileStream Open(string path) => new(path, new FileStreamOptions
    {
        Share = FileShare.ReadWrite | FileShare.Delete, Options = FileOptions.SequentialScan, BufferSize = 0,
    });

    // ─── Recycle Bin ────────────────────────────────────────────────────────

    public static DuplicateRemoval Remove(DuplicateGroup group, IReadOnlyCollection<string> paths) =>
        Remove(group, paths, RecycleBin.Move, IdOf);

    /// <summary>
    /// Moves these files of the group away. The search can be long ago, so each is compared once more with one that stays,
    /// byte by byte, and that one cannot be changed or deleted in the meantime.
    /// </summary>
    internal static DuplicateRemoval Remove(
        DuplicateGroup group, IReadOnlyCollection<string> paths, Action<string> recycle, Func<SafeFileHandle, FileId?> idOf)
    {
        var chosen = group.Files.Select(f => f.Path).Where(paths.Contains).ToList();
        var staying = group.Files.Select(f => f.Path).Except(chosen).ToList();
        if (staying.Count == 0)
        {
            throw new InvalidOperationException("One of the files has to stay.");
        }

        using var kept = OpenFirst(staying, group.Size)
            ?? throw new IOException($"The file that should stay cannot be read anymore, so its copies were left: {staying[0]}");
        List<string> moved = [], problems = [];
        foreach (var path in chosen)
        {
            try
            {
                using (var copy = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1))
                {
                    if (idOf(copy.SafeFileHandle) is not { } id || idOf(kept.SafeFileHandle) is not { } keptId || id == keptId)
                    {
                        throw new IOException("It may be the same file under another name.");
                    }
                    if (!IsSameContent(kept, copy))
                    {
                        throw new IOException("It was changed and is no longer a copy.");
                    }
                }
                recycle(path);
                moved.Add(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problems.Add($"{path}: {ex.Message}");
            }
        }
        return new(moved, moved.Count * group.Size, problems);
    }

    private static FileStream? OpenFirst(List<string> paths, long size)
    {
        foreach (var path in paths)
        {
            try
            {
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
                if (stream.Length == size)
                {
                    return stream;
                }
                stream.Dispose();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Maybe the next one.
            }
        }
        return null;
    }

    private static bool IsSameContent(FileStream a, FileStream b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }
        a.Position = b.Position = 0;
        byte[] bufferA = new byte[BufferSize], bufferB = new byte[BufferSize];
        while (true)
        {
            var read = a.ReadAtLeast(bufferA, BufferSize, throwOnEndOfStream: false);
            if (read != b.ReadAtLeast(bufferB, BufferSize, throwOnEndOfStream: false)
                || !bufferA.AsSpan(0, read).SequenceEqual(bufferB.AsSpan(0, read)))
            {
                return false;
            }
            if (read < BufferSize)
            {
                return true;
            }
        }
    }

    // ─── Windows ────────────────────────────────────────────────────────────

    private static FileId? IdOf(SafeFileHandle file)
    {
        // BY_HANDLE_FILE_INFORMATION: the serial number of the drive at 28, the number of the file at 44 and 48.
        var info = new byte[52];
        return GetFileInformationByHandle(file, info)
            ? new(BitConverter.ToUInt32(info, 28), ((ulong)BitConverter.ToUInt32(info, 44) << 32) | BitConverter.ToUInt32(info, 48))
            : null;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, [Out] byte[] info);
}
