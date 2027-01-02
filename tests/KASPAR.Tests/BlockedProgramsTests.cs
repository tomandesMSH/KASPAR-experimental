using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using KASPAR.Models;
using KASPAR.Services;
using KASPAR.Services.Tweaks;
using Microsoft.Win32;
using Xunit;

namespace KASPAR.Tests;

/// <summary>Stands in for netsh and the service that writes the rules of Windows Firewall to the registry.</summary>
internal sealed partial class FakeFirewall(FakeRegistry registry)
{
    public List<string> Commands { get; } = [];
    public Func<string, int> ExitCode { get; set; } = _ => 0;

    public IEnumerable<string> Rules => registry.Values.Where(v => v.Key.Item2 == BlockedPrograms.RulesKey).Select(v => (string)v.Value);

    public void Add(string rule) => registry.Values[(RegistryHive.LocalMachine, BlockedPrograms.RulesKey, $"{{{Guid.NewGuid()}}}")] = rule;

    public int Run(string tool, string arguments)
    {
        Assert.Equal("netsh.exe", tool);
        Commands.Add(arguments);
        if (ExitCode(arguments) is not 0 and var code)
        {
            return code;
        }
        if (AddRule().Match(arguments) is { Success: true } add)
        {
            Add($"v2.33|Action=Block|Active=TRUE|Dir={(add.Groups[2].Value == "in" ? "In" : "Out")}|App={add.Groups[3].Value}|Name={add.Groups[1].Value}|");
            return 0;
        }
        var delete = DeleteRule().Match(arguments);
        Assert.True(delete.Success, arguments);
        var rules = registry.Values.Where(v => v.Value is string rule && rule.Contains($"|Name={delete.Groups[1].Value}|")).Select(v => v.Key).ToList();
        rules.ForEach(r => registry.Values.Remove(r));
        return rules.Count > 0 ? 0 : 1;
    }

    [GeneratedRegex("""^advfirewall firewall add rule name="([^"]+)" dir=(in|out) action=block program="([^"]+)" profile=any enable=yes$""")]
    private static partial Regex AddRule();

    [GeneratedRegex("""^advfirewall firewall delete rule name="([^"]+)"$""")]
    private static partial Regex DeleteRule();
}

[Collection(ChangesWindows.Name)]
public sealed class BlockedProgramsTests : IDisposable
{
    private const string Game = @"C:\Games\My game\game.exe";

    private readonly string _dir = Directory.CreateTempSubdirectory("kaspar").FullName;
    private readonly FakeRegistry _registry = new();
    private readonly FakeFirewall _firewall;

    public BlockedProgramsTests() => _firewall = new(_registry);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private bool Block(string path) => BlockedPrograms.Block(path, _registry, _firewall.Run);

    private void Allow(string path) => BlockedPrograms.Allow(path, _registry, _firewall.Run);

    [Fact]
    public void A_program_is_blocked_in_both_directions_and_allowed_again()
    {
        const string other = "v2.33|Action=Block|Active=TRUE|Dir=Out|App=C:\\Games\\My game\\game.exe|Name=Mine|";
        _firewall.Add(other);

        Assert.True(Block(Game));
        Assert.Equal([new(Game, true)], BlockedPrograms.List(_registry));
        Assert.Equal(3, _firewall.Rules.Count());

        // A second time there is nothing to do.
        var commands = _firewall.Commands.Count;
        Assert.False(Block(Game.ToUpperInvariant()));
        Assert.Equal(commands, _firewall.Commands.Count);

        Allow(Game);
        Assert.Empty(BlockedPrograms.List(_registry));
        // A rule somebody else made for the same program stays.
        Assert.Equal([other], _firewall.Rules);
    }

    [Fact]
    public void Allowing_a_program_whose_rules_are_gone_is_no_error() => Allow(Game);

    [Fact]
    public void A_rule_that_was_turned_off_in_Windows_is_made_again()
    {
        _firewall.Add($"v2.33|Action=Block|Active=FALSE|Dir=Out|App={Game}|Name=KASPAR blocks {Game}|");
        Assert.Equal([new(Game, false)], BlockedPrograms.List(_registry));
        Assert.True(Block(Game));
        Assert.Equal([new(Game, true)], BlockedPrograms.List(_registry));
        Assert.Equal(2, _firewall.Rules.Count());
    }

    [Theory]
    [InlineData("dir=out")]
    [InlineData("dir=in")]
    public void Half_a_block_is_taken_back(string refused)
    {
        _firewall.ExitCode = arguments => arguments.Contains(refused) ? 1 : 0;
        var error = Assert.Throws<InvalidOperationException>(() => Block(Game));
        Assert.Contains("error 1", error.Message);
        Assert.Empty(_firewall.Rules);
    }

    [Fact]
    public void A_rule_Windows_does_not_write_down_or_delete_is_an_error()
    {
        Assert.Throws<InvalidOperationException>(() => BlockedPrograms.Block(Game, _registry, (_, _) => 0));
        Block(Game);
        Assert.Throws<InvalidOperationException>(() => BlockedPrograms.Allow(Game, _registry, (_, _) => 0));
    }

    [Theory]
    [InlineData("")]
    [InlineData("v2.33|Action=Block|Active=TRUE|Dir=Out|App=C:\\a.exe|Name=@FirewallAPI.dll,-25000|")]
    // Another program could write such a rule to get something into the command line that deletes it.
    [InlineData("v2.33|Action=Block|Active=TRUE|Dir=Out|App=C:\\a.exe|Name=KASPAR blocks C:\\a.exe\" dir=in name=\"b.exe|")]
    [InlineData("v2.33|Action=Block|Active=TRUE|Dir=Out|App=C:\\a.exe|Name=KASPAR blocks all|")]
    public void Other_rules_are_not_listed(string rule)
    {
        _firewall.Add(rule);
        Assert.Empty(BlockedPrograms.List(_registry));
    }

    [Theory]
    [InlineData(@"C:\Games\My game\game.exe", null)]
    [InlineData(@"D:\Spiele\Größe (2)\a..b.EXE", null)]
    [InlineData(@"C:\WindowsOld\a.exe", null)]
    [InlineData(@"c:\windows\System32\svchost.exe", "part of Windows")]
    [InlineData(@"C:\Games\..\Windows\System32\svchost.exe", "ends with .exe")]
    [InlineData(@"C:\..\Windows\explorer.exe", "ends with .exe")]
    [InlineData(@"C:\Program Files\WindowsApps\Chat_1.0_x64\chat.exe", "Microsoft Store")]
    [InlineData(@"\\nas\files\a.exe", "network drive")]
    [InlineData(@"C:\Games\game.dll", "ends with .exe")]
    [InlineData(@"C:\Games\%name%\a.exe", "ends with .exe")]
    [InlineData("C:\\Games\\a.exe\" dir=in program=\"C:\\b.exe", "ends with .exe")]
    [InlineData("C:\\Games\\a.exe\n", "ends with .exe")]
    [InlineData("game.exe", "ends with .exe")]
    public void Only_real_programs_outside_of_Windows_can_be_blocked(string path, string? reason)
    {
        var refusal = BlockedPrograms.Refusal(path, @"C:\Windows");
        if (reason is null)
        {
            Assert.Null(refusal);
        }
        else
        {
            Assert.Contains(reason, refusal);
        }
    }

    [Fact]
    public void Says_when_blocking_has_no_effect()
    {
        Assert.Null(BlockedPrograms.Warning(_registry));
        _registry.Values[(RegistryHive.LocalMachine, $@"{SecurityCheck.Firewall}\PublicProfile", "EnableFirewall")] = 0;
        Assert.Contains("is off for some networks", BlockedPrograms.Warning(_registry));
        _registry.Values[(RegistryHive.LocalMachine, $@"{SecurityCheck.FirewallPolicy}\PublicProfile", "AllowLocalPolicyMerge")] = 0;
        Assert.Contains("policy", BlockedPrograms.Warning(_registry));
    }

    // ─── Connections ────────────────────────────────────────────────────────

    private static byte[] Table(bool v6, params (string Remote, int State, int Process)[] rows)
    {
        var size = v6 ? 56 : 24;
        var table = new byte[4 + rows.Length * size + 100]; // Windows gets more room than it needs
        BinaryPrimitives.WriteInt32LittleEndian(table, rows.Length);
        for (var i = 0; i < rows.Length; i++)
        {
            var row = table.AsSpan(4 + i * size, size);
            IPAddress.Parse(rows[i].Remote).GetAddressBytes().CopyTo(row[(v6 ? 24 : 12)..]);
            BinaryPrimitives.WriteInt32LittleEndian(row[(v6 ? 48 : 0)..], rows[i].State);
            BinaryPrimitives.WriteInt32LittleEndian(row[(v6 ? 52 : 20)..], rows[i].Process);
        }
        return table;
    }

    [Fact]
    public void Only_open_connections_that_leave_the_PC_count()
    {
        Assert.Equal([7, 7, 9], BlockedPrograms.ParseTable(
            Table(false, ("1.1.1.1", 5, 7), ("127.0.0.1", 5, 8), ("9.9.9.9", 5, 7), ("1.1.1.1", 11, 8), ("192.168.1.5", 5, 9)), v6: false));
        Assert.Equal([7], BlockedPrograms.ParseTable(
            Table(true, ("2606:4700::1111", 5, 7), ("::1", 5, 8), ("::ffff:127.0.0.1", 5, 8), ("2606:4700::1111", 8, 8)), v6: true));
        Assert.Empty(BlockedPrograms.ParseTable([], v6: false));
        Assert.Empty(BlockedPrograms.ParseTable([9, 0, 0, 0, 1], v6: true));
    }

    [Fact]
    public void Processes_of_the_same_program_are_one_and_parts_of_Windows_come_last()
    {
        var found = BlockedPrograms.Connected([1, 2, 2, 3, 4],
            id => id switch { 1 => @"C:\b.exe", 2 => @"C:\B.exe", 3 => @"C:\Windows\a.exe", _ => null },
            path => BlockedPrograms.Refusal(path, @"C:\Windows"));
        Assert.Equal([(@"C:\b.exe", 3, true), (@"C:\Windows\a.exe", 1, false)], found.Select(p => (p.Path, p.Connections, p.Refusal is null)));
    }

    // ─── Backup ─────────────────────────────────────────────────────────────

    [Fact]
    public void Blocked_programs_are_saved_and_blocked_again()
    {
        var saved = PcBackup.SaveBlocked(_dir, [new(Game, true), new(@"C:\b.exe", true), new(@"C:\off.exe", false)]);
        Assert.Equal("2 blocked program(s) saved", saved.Message);
        var part = Assert.Single(PcBackup.ToRestore(_dir));
        Assert.True(part.Suggested);
        // Shown before anything is blocked.
        Assert.Equal("Keeps game.exe, b.exe from going online", part.Description);

        var outcome = PcBackup.RestoreBlocked(_dir, Block, path => path == Game);
        Assert.StartsWith("2 program(s) blocked. 1 of them are not installed yet", outcome.Message);
        Assert.Equal([@"C:\b.exe", Game], BlockedPrograms.List(_registry).Select(p => p.Path));
        Assert.Equal("0 program(s) blocked, 2 already blocked", PcBackup.RestoreBlocked(_dir, Block, _ => true).Message);
    }

    [Fact]
    public void A_program_that_cannot_be_blocked_does_not_stop_the_others()
    {
        PcBackup.SaveBlocked(_dir, [new(Game, true), new(@"C:\b.exe", true)]);
        var error = Assert.Throws<InvalidOperationException>(() => PcBackup.RestoreBlocked(
            _dir, path => path == Game ? throw new InvalidOperationException("no luck") : true, _ => true));
        Assert.Equal("could not block game.exe: no luck; 1 program(s) blocked", error.Message);
    }

    [Theory]
    [InlineData("C:\\a.exe\" dir=in program=\"C:\\b.exe")]
    [InlineData(@"C:\a.txt")]
    [InlineData(@"\\nas\a.exe")]
    [InlineData("")]
    public void A_line_that_is_no_program_is_left_out(string line)
    {
        File.WriteAllText(Path.Combine(_dir, "Programs that may not go online.txt"), line);
        Assert.Empty(PcBackup.ToRestore(_dir));
    }

    [Fact]
    public void Nothing_blocked_makes_no_file()
    {
        PcBackup.SaveBlocked(_dir, [new(Game, false)]);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    // ─── Real Windows ───────────────────────────────────────────────────────

    /// <summary>Whether a program of its own gets an answer from the internet.</summary>
    private static bool IsOnline(string curl)
    {
        using var process = Process.Start(new ProcessStartInfo(curl, "--silent --max-time 10 --output NUL http://www.msftconnecttest.com/connecttest.txt")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        process.WaitForExit();
        return process.ExitCode == 0;
    }

    [SystemFact]
    public void Windows_Firewall_keeps_a_real_program_offline_until_it_is_allowed()
    {
        Assert.Equal(0, SystemCommand.Run("netsh.exe", "advfirewall set allprofiles state on", TimeSpan.FromMinutes(1)));
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "Größe (2), a=b")).FullName;
        var program = Path.Combine(folder, "kaspar curl.exe");
        File.Copy(SystemCommand.PathOf("curl.exe"), program);
        Assert.True(IsOnline(program), "The program is offline from the start.");

        var (real, changed) = BlockedPrograms.Block(program);
        try
        {
            Assert.True(changed);
            Assert.Contains(BlockedPrograms.List(new SystemRegistry()), p => p.Path == real && p.IsActive);
            Assert.False(IsOnline(program), "The program is still online.");
            Assert.False(BlockedPrograms.Block(program).Changed);
        }
        finally
        {
            BlockedPrograms.Allow(real);
        }
        Assert.DoesNotContain(BlockedPrograms.List(new SystemRegistry()), p => p.Path == real);
        Assert.True(IsOnline(program), "The program is still offline.");
    }

    [SystemFact]
    public void A_part_of_Windows_is_refused()
    {
        var error = Assert.Throws<InvalidOperationException>(() => BlockedPrograms.Block(SystemCommand.PathOf("curl.exe")));
        Assert.Contains("part of Windows", error.Message);
    }

    [SystemFact]
    public void Names_a_program_that_is_connected()
    {
        using var client = new TcpClient();
        client.Connect("www.msftconnecttest.com", 80);
        Assert.Contains(BlockedPrograms.Connected(), p => p.Path.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase));
    }
}
