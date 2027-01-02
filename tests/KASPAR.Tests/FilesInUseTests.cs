using System.Diagnostics;
using KASPAR.Services.Tweaks;
using Xunit;
using Xunit.Abstractions;

namespace KASPAR.Tests;

public sealed class FilesInUseTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("kaspar").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Create(params string[] path)
    {
        var file = Path.Combine([_root, .. path]);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "x");
        return file;
    }

    private static ProcessSample Process(int id, string name, int session = 1, int parent = 0, long created = 1) =>
        new(id, created, name, TimeSpan.Zero, 0, 0, session, parent);

    private static FilesInUse.Use Uses(params string[] paths)
    {
        var use = new FilesInUse.Use { Count = paths.Length };
        use.Paths.AddRange(paths);
        return use;
    }

    private static IReadOnlyList<FileUser> Users(IReadOnlyList<ProcessSample> processes, params (int, string)[] services) =>
        FilesInUse.Users(processes.ToDictionary(p => p.Id, _ => Uses("a.txt")), processes,
            services.ToLookup(s => s.Item1, s => s.Item2), self: 100, id => id == 7 ? "Word" : null);

    [Fact]
    public void Finds_the_users_of_everything_below_a_folder()
    {
        var deep = Create("sub", "deep", "b.txt");
        Create("a.txt");
        var sub = Path.Combine(_root, "sub");

        var scan = FilesInUse.Scan(_root, path => path == deep ? [7, 7, 8] : path == sub ? [8] : []);

        Assert.Equal((5, 0), (scan.Looked, scan.Unreadable)); // three folders with the first one, and two files
        Assert.Equal([7, 8], scan.Uses.Keys.Order());
        Assert.Equal((1, Path.Combine("sub", "deep", "b.txt")), (scan.Uses[7].Count, scan.Uses[7].Paths.Single()));
        Assert.Equal(2, scan.Uses[8].Count);
    }

    [Fact]
    public void Looks_at_a_single_file_and_names_it()
    {
        var scan = FilesInUse.Scan(Create("a.txt"), _ => [7]);
        Assert.Equal((1, "a.txt"), (scan.Looked, scan.Uses[7].Paths.Single()));
    }

    [Fact]
    public void Counts_all_files_but_names_only_some()
    {
        for (var i = 0; i < 6; i++)
        {
            Create($"{i}.txt");
        }
        var use = FilesInUse.Scan(_root, path => path == _root ? [] : [7]).Uses[7];
        Assert.Equal((6, 3), (use.Count, use.Paths.Count));
        Assert.EndsWith(" and 3 more", new FileUser(7, 1, "a.exe", null, FileUserKind.Program, [], use.Paths, use.Count).Uses);
    }

    [Fact]
    public void What_Windows_does_not_tell_is_no_free_file()
    {
        Create("a.txt");
        var scan = FilesInUse.Scan(_root, path => path == _root ? [] : null);
        Assert.Equal((2, 1), (scan.Looked, scan.Unreadable));
        Assert.Contains("1 of 2", new FilesInUseReport(_root, [], 2, 1).Summary);
    }

    [Fact]
    public void Stops_when_the_window_is_closed()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => FilesInUse.Scan(_root, _ => [], null, stop.Token));
    }

    [Fact]
    public void Closes_only_programs_of_this_user()
    {
        var users = Users(
        [
            Process(4, "System", session: 0), Process(7, "WINWORD.EXE"), Process(8, "explorer.exe"), Process(9, "csrss.exe"),
            Process(10, "backup.exe", session: 0), Process(11, "other.exe", session: 2), Process(12, "explorer.exe", session: 2),
            Process(100, "KASPAR.exe"),
        ], (10, "Nightly Backup"));

        Assert.Equal(
        [
            (7, FileUserKind.Program), (8, FileUserKind.Explorer), (4, FileUserKind.Windows), (9, FileUserKind.Windows),
            (10, FileUserKind.Service), (11, FileUserKind.OtherAccount), (12, FileUserKind.OtherAccount),
        ], users.OrderByDescending(u => u.CanClose).ThenBy(u => u.Id).Select(u => (u.Id, u.Kind)));
        Assert.Equal("Word (WINWORD.EXE)", users.Single(u => u.Id == 7).FullName);
        Assert.Contains("Nightly Backup", users.Single(u => u.Id == 10).Advice);
        // Every program that is left alone says why, and closing it anyway is refused.
        foreach (var user in users.Where(u => !u.CanClose))
        {
            Assert.NotNull(user.Advice);
            Assert.Throws<InvalidOperationException>(() => FilesInUse.Close(user, end: true));
        }
    }

    [Fact]
    public void Leaves_the_terminal_alone_that_started_KASPAR()
    {
        var users = Users(
        [
            Process(20, "explorer.exe", created: 1), Process(21, "WindowsTerminal.exe", parent: 20, created: 2),
            Process(22, "pwsh.exe", parent: 21, created: 3), Process(100, "KASPAR.exe", parent: 22, created: 4),
            Process(23, "pwsh.exe", parent: 21, created: 3),
        ]);
        Assert.Equal([20, 23], users.Where(u => u.CanClose).Select(u => u.Id).Order());
        Assert.Equal([21, 22], users.Where(u => u.Kind == FileUserKind.Starter).Select(u => u.Id).Order());
    }

    [Fact]
    public void A_program_with_the_old_id_of_the_starter_is_not_the_starter()
    {
        var users = Users([Process(22, "game.exe", created: 9), Process(100, "KASPAR.exe", parent: 22, created: 4)]);
        Assert.Equal(FileUserKind.Program, users.Single().Kind);
    }

    [Fact]
    public void Closes_nothing_for_files_of_Windows()
    {
        var program = new FileUser(7, 1, "a.exe", null, FileUserKind.Program, [], ["shell32.dll"], 1);
        Assert.Equal([program], new FilesInUseReport("x", [program], 1, 0).Closable);
        var report = new FilesInUseReport("x", [program], 1, 0, OnlyShow: true);
        Assert.Empty(report.Closable);
        Assert.Contains("part of Windows", report.Summary);
    }

    [Fact]
    public void Does_not_look_at_the_whole_drive_of_Windows()
    {
        var windows = Path.Combine(_root, "Windows");
        Assert.Throws<InvalidOperationException>(() => FilesInUse.ThrowIfTooMuch(_root, windows));
        Assert.Throws<InvalidOperationException>(() => FilesInUse.ThrowIfTooMuch(Path.GetPathRoot(_root)!, windows));
        FilesInUse.ThrowIfTooMuch(windows, windows);
        FilesInUse.ThrowIfTooMuch(Path.Combine(_root, "Win"), windows);

        Assert.True(FilesInUse.IsSameOrInside(windows, windows + Path.DirectorySeparatorChar));
        Assert.True(FilesInUse.IsSameOrInside(Path.Combine(windows, "a"), windows));
        Assert.False(FilesInUse.IsSameOrInside(windows + ".old", windows));
    }

    [Fact]
    public void Takes_a_path_as_it_is_copied()
    {
        Assert.Equal(_root, FilesInUse.FullPath($" \"{_root}\" "));
        Assert.Throws<ArgumentException>(() => FilesInUse.FullPath("Save"));
        Assert.Throws<ArgumentException>(() => FilesInUse.FullPath(" "));
    }

    [Fact]
    public void Reads_the_ids_Windows_returns()
    {
        Assert.Equal([12, 3456], FilesInUse.ParseIds([2, 12, 3456, 0, 0]));
        Assert.Empty(FilesInUse.ParseIds([0, 5]));
        Assert.Equal([5], FilesInUse.ParseIds([99, 5])); // never more than fits
    }

    // ─── The real Windows ───────────────────────────────────────────────────

    private static Process Start(string command, string folder)
    {
        var process = System.Diagnostics.Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -Command \"{command}; 'ready'; Start-Sleep 300\"")
        {
            WorkingDirectory = folder, UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true,
        })!;
        Assert.Equal("ready", process.StandardOutput.ReadLine());
        return process;
    }

    [SystemFact]
    public void Finds_and_ends_a_program_that_has_a_file_open()
    {
        var file = Create("sub", "open.txt");
        using var process = Start($"$f = [IO.File]::Open('{file}', 'Open', 'Read', 'None')", Path.GetTempPath());
        try
        {
            var user = Assert.Single(FilesInUse.Read(file).Users, u => u.Id == process.Id);
            Assert.Equal((FileUserKind.Program, "powershell.exe"), (user.Kind, user.Name));
            user = Assert.Single(FilesInUse.Read(_root).Users, u => u.Id == process.Id);
            Assert.Contains(@"sub\open.txt", user.Uses);

            Assert.True(FilesInUse.Close(user, end: true));
            Assert.True(process.WaitForExit(5000));
            Assert.DoesNotContain(FilesInUse.Read(_root).Users, u => u.Id == process.Id);
            Assert.True(FilesInUse.Close(user, end: true)); // is gone already
        }
        finally
        {
            process.Kill();
        }
    }

    /// <summary>The usual reason why an empty folder cannot be deleted.</summary>
    [SystemFact]
    public void Finds_a_program_that_is_in_a_folder()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "empty")).FullName;
        using var process = Start("$null", folder);
        try
        {
            Assert.Contains(FilesInUse.Read(folder).Users, u => u.Id == process.Id);
        }
        finally
        {
            process.Kill();
            process.WaitForExit();
        }
    }

    /// <summary>A program that runs from a folder has no open file there, only the code in its memory.</summary>
    [SystemFact]
    public void Finds_a_program_that_runs_from_a_folder()
    {
        var copy = Path.Combine(_root, "copy.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), copy);
        using var process = System.Diagnostics.Process.Start(new ProcessStartInfo(copy, "-n 300 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            Assert.Contains(FilesInUse.Read(_root).Users, u => u.Id == process.Id);
        }
        finally
        {
            process.Kill();
            process.WaitForExit();
        }
    }

    [SystemFact]
    public void Names_the_services_and_is_fast_enough_for_a_large_folder()
    {
        var log = Path.Combine(Environment.SystemDirectory, "winevt", "Logs");
        var report = FilesInUse.Read(log);
        Assert.True(report.OnlyShow);
        Assert.Contains(report.Users, u => u.Kind == FileUserKind.Service && u.Services.Count > 0);

        for (var i = 0; i < 3000; i++)
        {
            Create("many", $"{i}.txt");
        }
        var clock = Stopwatch.StartNew();
        report = FilesInUse.Read(_root);
        output.WriteLine($"{report.Looked} files and folders in {clock.Elapsed.TotalSeconds:0.0} s");
        Assert.Equal(0, report.Unreadable);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"{clock.Elapsed}");
    }
}
