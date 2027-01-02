using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace KASPAR.Services.Tweaks;

/// <summary>A program KASPAR has made rules for in Windows Firewall.</summary>
/// <param name="IsActive">False if somebody turned the rule off in Windows, so the program can go online.</param>
internal sealed record BlockedProgram(string Path, bool IsActive);

/// <summary>A program that has a connection to another device right now.</summary>
/// <param name="Refusal">Why KASPAR does not block it, or null.</param>
internal sealed record ConnectedProgram(string Path, int Connections, string? Refusal);

/// <summary>
/// Keeps single programs from going online, with two rules in Windows Firewall for each. The rules themselves are the only
/// list of what is blocked, so it is also right after somebody deletes one in Windows.
/// </summary>
internal static partial class BlockedPrograms
{
    internal const string RulesKey = SecurityCheck.Firewall + @"\FirewallRules";

    /// <summary>The path comes after it, so each program has a name of its own and Windows can delete exactly its rules.</summary>
    private const string RuleName = "KASPAR blocks ";

    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(200);

    private static int RunTool(string tool, string arguments) => SystemCommand.Run(tool, arguments, TimeSpan.FromMinutes(1));

    /// <summary>Only the programs that were blocked with KASPAR.</summary>
    public static IReadOnlyList<BlockedProgram> List(IRegistry registry) =>
        registry.ValueNames(RegistryHive.LocalMachine, RulesKey)
            .Select(name => Parse(registry.ReadValue(RegistryHive.LocalMachine, RulesKey, name) as string ?? ""))
            .OfType<(string Path, bool BlocksOutgoing)>()
            .GroupBy(r => r.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => new BlockedProgram(g.First().Path, g.Any(r => r.BlocksOutgoing)))
            .OrderBy(p => NameOf(p.Path), StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>A rule looks like v2.33|Action=Block|Active=TRUE|Dir=Out|App=C:\a.exe|Name=...| in every language of Windows.</summary>
    /// <returns>Null if the rule is not one of KASPAR.</returns>
    internal static (string Path, bool BlocksOutgoing)? Parse(string rule)
    {
        var fields = rule.Split('|');
        string Field(string name) =>
            fields.FirstOrDefault(f => f.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))?[(name.Length + 1)..] ?? "";
        bool Is(string name, string value) => Field(name).Equals(value, StringComparison.OrdinalIgnoreCase);

        // The path goes back into a command line to delete the rule, and any program can write a rule with this name.
        return Field("Name") is var name && name.StartsWith(RuleName, StringComparison.Ordinal)
            && name[RuleName.Length..] is var path && ProgramPath().IsMatch(path)
                ? (path, Is("Action", "Block") && Is("Active", "TRUE") && Is("Dir", "Out"))
                : null;
    }

    /// <summary>The file name alone.</summary>
    public static string NameOf(string path) => path[(path.LastIndexOf('\\') + 1)..];

    // ─── Changing ───────────────────────────────────────────────────────────

    /// <summary>Blocks the program somebody chose or typed.</summary>
    /// <returns>Where the program really is, because Windows Firewall does not follow links, and whether it was not blocked before.</returns>
    public static (string Path, bool Changed) Block(string path)
    {
        var real = FindReal(FilesInUse.FullPath(path));
        return (real, Block(real, new SystemRegistry(), RunTool));
    }

    public static void Allow(string path) => Allow(path, new SystemRegistry(), RunTool);

    /// <summary>The program does not have to exist yet, so a backup can be restored before the programs are installed.</summary>
    /// <returns>False if it is blocked already.</returns>
    internal static bool Block(string path, IRegistry registry, PcBackup.Runner run)
    {
        if (Refusal(path) is { } refusal)
        {
            throw new InvalidOperationException(refusal);
        }
        if (IsBlocked(path, registry))
        {
            return false;
        }
        Delete(path, run); // one that was turned off in Windows
        var code = 0;
        foreach (var direction in (string[])["out", "in"])
        {
            code = Math.Max(code, run("netsh.exe",
                $"advfirewall firewall add rule name=\"{RuleName}{path}\" dir={direction} action=block program=\"{path}\" profile=any enable=yes"));
        }
        if (code != 0 || !WaitUntil(() => IsBlocked(path, registry)))
        {
            Delete(path, run);
            throw new InvalidOperationException($"Windows Firewall did not accept the rule (error {code}).");
        }
        return true;
    }

    internal static void Allow(string path, IRegistry registry, PcBackup.Runner run)
    {
        // Also an error if the rules are gone already, so only a second look tells.
        var code = Delete(path, run);
        if (!WaitUntil(() => List(registry).All(p => !IsSame(p.Path, path))))
        {
            throw new InvalidOperationException($"Windows Firewall did not delete the rule (error {code}).");
        }
    }

    private static int Delete(string path, PcBackup.Runner run) =>
        run("netsh.exe", $"advfirewall firewall delete rule name=\"{RuleName}{path}\"");

    private static bool IsBlocked(string path, IRegistry registry) => List(registry).Any(p => p.IsActive && IsSame(p.Path, path));

    private static bool IsSame(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The service of the firewall writes its rules down itself, maybe a moment after netsh has ended.</summary>
    private static bool WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 5; i++)
        {
            if (condition())
            {
                return true;
            }
            Thread.Sleep(Pause);
        }
        return condition();
    }

    // ─── What can be blocked ────────────────────────────────────────────────

    /// <summary>Why KASPAR does not block this program, or null if it does.</summary>
    internal static string? Refusal(string path) => Refusal(path, Environment.GetFolderPath(Environment.SpecialFolder.Windows));

    internal static string? Refusal(string path, string windows)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return "Programs on a network drive cannot be blocked here.";
        }
        if (!ProgramPath().IsMatch(path))
        {
            return "Only a program can be blocked, a file that ends with .exe.";
        }
        if (windows.Length > 0 && path.StartsWith(windows.TrimEnd('\\') + @"\", StringComparison.OrdinalIgnoreCase))
        {
            return "It is a part of Windows. Without it other programs could lose the internet too.";
        }
        // Also the folder with the short commands of these apps, which are no real files.
        return path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)
            ? "Apps from the Microsoft Store get a new folder with every update, so the block would soon stop working."
            : null;
    }

    /// <summary>
    /// The path becomes part of a command line, and Windows Firewall would replace %names%. A folder ".." would hide where it really is.
    /// </summary>
    [GeneratedRegex("""^[A-Z]:\\(?!(?:.*\\)?\.\.?\\)[^"|%<>*?/:\p{Cc}]+\.exe\z""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProgramPath();

    /// <summary>Follows links, such as the ones winget and Scoop make, because Windows Firewall looks at the file behind them.</summary>
    private static string FindReal(string path)
    {
        const string prefix = @"\\?\";
        // The network could take long to answer, and some of the others cannot be opened.
        if (Refusal(path) is { } refusal)
        {
            throw new InvalidOperationException(refusal);
        }
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"There is no program {path}");
        }
        var real = SafeDelete.FinalPath(path) ?? path;
        return real.StartsWith(prefix, StringComparison.Ordinal) && !real.StartsWith(prefix + @"UNC\", StringComparison.OrdinalIgnoreCase)
            ? real[prefix.Length..] : real;
    }

    /// <summary>Why blocking has no effect on this PC, or null if it has.</summary>
    internal static string? Warning(IRegistry registry)
    {
        bool Has(string path, string name, int value) =>
            registry.ReadValue(RegistryHive.LocalMachine, path, name) is int number && number == value;

        string[] policies = ["DomainProfile", "StandardProfile", "PrivateProfile", "PublicProfile"];
        if (policies.Any(p => Has($@"{SecurityCheck.FirewallPolicy}\{p}", "AllowLocalPolicyMerge", 0)))
        {
            return "A policy of your organization makes Windows Firewall ignore rules of this PC, so blocking may have no effect.";
        }
        return SecurityCheck.FirewallState(registry, null).Level == SecurityLevel.Good ? null
            : "Windows Firewall is off for some networks, so blocking has no effect there. Security Check can turn it on. "
                + "If another security program does its work, block programs there.";
    }

    // ─── Programs that are connected ────────────────────────────────────────

    /// <summary>The programs with a connection to another device, the ones that can be blocked first. Some of Windows do not tell their name.</summary>
    public static IReadOnlyList<ConnectedProgram> Connected() =>
        Connected(ParseTable(ReadTable(InterNetwork), v6: false).Concat(ParseTable(ReadTable(InterNetworkV6), v6: true)), SlowPcFacts.PathOf, Refusal);

    /// <param name="processes">The process of each connection.</param>
    internal static IReadOnlyList<ConnectedProgram> Connected(
        IEnumerable<int> processes, Func<int, string?> pathOf, Func<string, string?> refusal) =>
        processes.GroupBy(id => id)
            .Select(g => (Path: pathOf(g.Key), Count: g.Count()))
            .Where(p => p.Path is not null)
            .GroupBy(p => p.Path!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ConnectedProgram(g.Key, g.Sum(p => p.Count), refusal(g.Key)))
            .OrderBy(p => p.Refusal is not null)
            .ThenBy(p => NameOf(p.Path), StringComparer.OrdinalIgnoreCase)
            .ToList();

    private const int InterNetwork = 2, InterNetworkV6 = 23; // AF_INET, AF_INET6

    /// <summary>MIB_TCPTABLE_OWNER_PID or the one for IPv6: the number of rows, and the rows.</summary>
    /// <returns>The process of each open connection that leaves this PC.</returns>
    internal static IReadOnlyList<int> ParseTable(ReadOnlySpan<byte> table, bool v6)
    {
        const int established = 5; // MIB_TCP_STATE_ESTAB
        var (size, state, remote, length, process) = v6 ? (56, 48, 24, 16, 52) : (24, 0, 12, 4, 20);
        var found = new List<int>();
        var count = table.Length < 4 ? 0 : MemoryMarshal.Read<int>(table);
        for (var i = 0; i < count && 4 + (i + 1) * size <= table.Length; i++)
        {
            var row = table.Slice(4 + i * size, size);
            var address = new IPAddress(row.Slice(remote, length));
            if (MemoryMarshal.Read<int>(row[state..]) == established
                && !IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address))
            {
                found.Add(MemoryMarshal.Read<int>(row[process..]));
            }
        }
        return found;
    }

    private static byte[] ReadTable(int family)
    {
        const int ownerPidConnections = 4, tooSmall = 122; // TCP_TABLE_OWNER_PID_CONNECTIONS, ERROR_INSUFFICIENT_BUFFER
        var size = 64 * 1024;
        while (true)
        {
            var table = new byte[size];
            var error = GetExtendedTcpTable(table, ref size, false, family, ownerPidConnections, 0);
            if (error == 0)
            {
                return table;
            }
            if (error != tooSmall)
            {
                throw new InvalidOperationException($"Windows did not say which programs are connected (error {error}).");
            }
            size += 16 * 1024; // more can be there until the next try
        }
    }

    [DllImport("iphlpapi.dll")]
    private static extern int GetExtendedTcpTable(
        [Out] byte[] table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool sorted, int family, int kind, int reserved);
}
