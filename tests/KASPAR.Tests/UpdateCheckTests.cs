using KASPAR.Services;
using KASPAR.Services.Tweaks;
using Microsoft.Win32;
using Xunit;
using Xunit.Abstractions;

namespace KASPAR.Tests;

public sealed class UpdateCheckTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Now = new(2024, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private const string November = "2024-11 Cumulative Update for Windows 11 Version 24H2 for x64-based Systems (KB5046617)";
    private const string December = "2024-12 Cumulative Update for Windows 11 Version 24H2 for x64-based Systems (KB5048667) (26100.2605)";

    private readonly FakeRegistry _registry = new();

    private static UpdateAttempt Attempt(string? title, int daysAgo, int result, int error = 0, int unmapped = 0, int operation = 1) =>
        new(title, Now.UtcDateTime.AddDays(-daysAgo), result, operation, error, unmapped);

    private static UpdateAttempt Failed(string? title, int daysAgo, uint error = 0x800F081F, uint unmapped = 0) =>
        Attempt(title, daysAgo, 4, unchecked((int)error), unchecked((int)unmapped));

    private static UpdateAttempt Worked(string title, int daysAgo) => Attempt(title, daysAgo, 2);

    private static IReadOnlyList<SecurityFinding> Failures(params UpdateAttempt[] history) => UpdateCheck.Failures(history, null, Now);

    private void SetPolicy(string name, object value, string below = "") =>
        _registry.Values[(RegistryHive.LocalMachine, WindowsUpdates.PolicyPath + below, name)] = value;

    // ─── History ────────────────────────────────────────────────────────────

    [Fact]
    public void An_update_that_fails_again_and_again_is_one_problem_with_advice()
    {
        var finding = Assert.Single(Failures(Failed(December, 1), Failed(December, 2), Failed(December, 3)));

        Assert.Equal((December, SecurityLevel.Problem), (finding.Name, finding.Level));
        Assert.StartsWith("Failed 3 times, last on 2024-12-19. Files of Windows are damaged.", finding.Detail);
        Assert.EndsWith("(error 0x800F081F)", finding.Detail);
    }

    [Fact]
    public void An_update_that_worked_later_is_no_problem()
    {
        Assert.Equal(SecurityLevel.Good, Assert.Single(Failures(Worked(December, 1), Failed(December, 2))).Level);
        // The one of the next month contains it.
        Assert.Equal(SecurityLevel.Good, Assert.Single(Failures(Worked(December, 1), Failed(November, 30))).Level);
        // But not the other way round, and uninstalling is not installing.
        Assert.Equal(December, Assert.Single(Failures(Failed(December, 1), Worked(November, 30))).Name);
        Assert.Equal(December, Assert.Single(Failures(Attempt(December, 1, 2, operation: 2), Failed(December, 2))).Name);
    }

    [Theory]
    [InlineData(26100, 2605, false)]
    [InlineData(26100, 2314, true)]
    [InlineData(26200, 1, false)]
    [InlineData(22631, 9999, true)]
    public void A_failed_update_that_Windows_contains_by_now_is_left_out(int build, int revision, bool isProblem) =>
        Assert.Equal(isProblem ? SecurityLevel.Problem : SecurityLevel.Good,
            Assert.Single(UpdateCheck.Failures([Failed(December, 1)], (build, revision), Now)).Level);

    [Fact]
    public void Old_failures_and_apps_of_the_Store_are_no_problems()
    {
        Assert.Equal(SecurityLevel.Note, Assert.Single(Failures(Failed(November, 40))).Level);
        Assert.Equal(SecurityLevel.Good, Assert.Single(Failures(Failed(November, 100))).Level);
        Assert.Equal(SecurityLevel.Good, Assert.Single(Failures(Failed(null, 1), Failed(" ", 1))).Level);

        var app = Assert.Single(Failures(Failed("9WZDNCRFJBMP-Microsoft.WindowsStore", 1, 0x80073D02)));
        Assert.Equal(("Microsoft.WindowsStore", SecurityLevel.Note), (app.Name, app.Level));
    }

    [Theory]
    [InlineData("Security Intelligence Update for Microsoft Defender Antivirus - KB2267602 (Version 1.421.1.0) - Current Channel (Broad)",
        "Security Intelligence Update for Microsoft Defender Antivirus - KB2267602 (Version 1.421.99.0) - Current Channel (Broad)", true)]
    [InlineData("2024-11 Kumulatives Update für Windows 11 (KB5046617)", "2024-12 Kumulatives Update für Windows 11 (KB5048667)", true)]
    [InlineData(December, "2024-12 Cumulative Update for .NET Framework 3.5 and 4.8.1 for Windows 11, version 24H2 for x64 (KB5048652)", false)]
    // Two devices of one maker.
    [InlineData("Intel - net - 12.19.1.37", "Intel - net - 22.1.0.4", false)]
    [InlineData("Intel Corporation - System - 2406.5.5.0", "Intel Corporation - System - 2406.5.5.0", true)]
    public void Knows_which_updates_replace_each_other(string first, string second, bool same) =>
        Assert.Equal(same, UpdateCheck.KindOf(first) == UpdateCheck.KindOf(second));

    [Fact]
    public void A_title_of_numbers_only_stays() => Assert.Equal("KB5044033", UpdateCheck.KindOf("KB5044033"));

    [Fact]
    public void The_error_of_the_installer_counts_if_the_first_one_says_nothing()
    {
        Assert.Contains("not enough free space", Assert.Single(Failures(Failed(December, 1, 0x80240022, 0x80070070))).Detail);
        Assert.Contains("error 0x80070070", Assert.Single(Failures(Failed(December, 1, 0x80240022, 0x80070070))).Detail);
        // An unknown one is still shown, to search for it.
        Assert.Contains("error 0x80240022", Assert.Single(Failures(Failed(December, 1, 0x80240022))).Detail);
        Assert.Contains("error 0x8BADF00D", Assert.Single(Failures(Failed(December, 1, 0, 0x8BADF00D))).Detail);
    }

    [Fact]
    public void Reads_the_history_of_Windows()
    {
        var entry = Assert.Single(UpdateCheck.ParseHistory(
            """{"Entries":[{"Title":"Update (KB1)","Date":"2024-12-19T08:30:00","Result":4,"Operation":1,"HResult":-2146498529,"Unmapped":0}]}"""));
        Assert.Equal(new UpdateAttempt("Update (KB1)", new DateTime(2024, 12, 19, 8, 30, 0), 4, 1, unchecked((int)0x800F081F), 0), entry);
        Assert.Empty(UpdateCheck.ParseHistory("""{"Entries":[]}"""));
        Assert.Throws<InvalidOperationException>(() => UpdateCheck.ParseHistory(""));
        Assert.Throws<InvalidOperationException>(() => UpdateCheck.ParseHistory("""{"Entries":null}"""));
    }

    // ─── Installed updates ──────────────────────────────────────────────────

    private const string Packages = """
        Deployment Image Servicing and Management tool
        Version: 10.0.26100.1150

        Packages listing:

        Package Identity : Microsoft-Windows-Client-LanguagePack-Package~31bf3856ad364e35~amd64~en-US~10.0.26100.2033
        State : Installed
        Release Type : Language Pack
        Install Time : 10/9/2024 6:12 PM

        Package Identity : Package_for_DotNetRollup_481~31bf3856ad364e35~amd64~~10.0.9277.5
        State : Installed
        Release Type : Update
        Install Time : 10/10/2024 6:12 PM

        Package Identity : Package_for_KB5044033~31bf3856ad364e35~amd64~~26100.1738.1.0
        State : Installed
        Release Type : Update
        Install Time : 10/8/2024 11:05 AM

        Package Identity : Package_for_RollupFix~31bf3856ad364e35~amd64~~26100.2033.1.7
        State : Superseded
        Release Type : Security Update
        Install Time : 10/9/2024 6:12 PM

        Package Identity : Package_for_RollupFix~31bf3856ad364e35~amd64~~26100.2605.1.9
        State : Installed
        Release Type : Security Update
        Install Time : 12/11/2024 7:00 AM

        Package Identity : Package_for_RollupFix~31bf3856ad364e35~amd64~~26100.2700.1.1
        State : Install Pending
        Release Type : Security Update
        Install Time :

        Package Identity : Package_for_ServicingStack_2597~31bf3856ad364e35~amd64~~26100.2597.1.0
        State : Installed
        Release Type : Update
        Install Time : 12/11/2024 6:59 AM

        The operation completed successfully.
        """;

    [Fact]
    public void Lists_only_the_updates_that_are_installed_and_can_go()
    {
        var found = UpdateCheck.ParseInstalled(Packages.ReplaceLineEndings("\r\n"), [Worked(December, 9), Failed("2024-10 Update (KB5044033)", 60)]);

        Assert.Equal(["26100.2605", "DotNetRollup_481", "KB5044033"], found.Select(u => u.Key));
        Assert.Equal([December, "Update of .NET Framework (DotNetRollup_481)", "Update KB5044033"], found.Select(u => u.Name));
        Assert.Equal([true, false, false], found.Select(u => u.IsMonthly));
        Assert.Equal(new DateTime(2024, 12, 11, 7, 0, 0), found[0].Installed);
        Assert.Equal("/Online /Remove-Package /PackageName:Package_for_RollupFix~31bf3856ad364e35~amd64~~26100.2605.1.9 /NoRestart",
            UpdateCheck.Arguments(found[0]));
    }

    [Fact]
    public void A_strange_name_never_gets_into_a_command() =>
        Assert.Empty(UpdateCheck.ParseInstalled(
            "Package Identity : Package_for_KB1~31bf~amd64~~1.0 /Quiet\nState : Installed\nInstall Time : 12/11/2024 7:00 AM", []));

    // ─── Report ─────────────────────────────────────────────────────────────

    private UpdateReport Read(DateTimeOffset now, string packages = Packages, params UpdateAttempt[] history) =>
        UpdateCheck.Read(_registry, () => history, () => packages, () => null, now);

    [Fact]
    public void A_PC_that_gets_its_updates_has_no_problem()
    {
        var report = Read(Now, history: Worked(December, 9));
        Assert.Equal("Windows gets its updates.", report.Summary);
        Assert.All(report.Parts.SelectMany(p => p.Findings), f => Assert.Equal(SecurityLevel.Good, f.Level));
        Assert.Contains($"{December}: Installed on 2024-12-11", UpdateCheck.ToText(report, Now.DateTime));
    }

    [Fact]
    public void Updates_that_stopped_coming_are_a_problem_unless_they_are_paused()
    {
        var later = Now.AddDays(90);
        Assert.Equal(SecurityLevel.Problem, Assert.Single(Read(later).Parts[2].Findings).Level);

        WindowsUpdates.Pause(_registry, later, later.AddDays(7));
        var report = Read(later);
        Assert.Equal(SecurityLevel.Note, Assert.Single(report.Parts[2].Findings).Level);
        Assert.Equal("Pause", Assert.Single(report.Parts[0].Findings).Name);
        Assert.Equal("Windows gets its updates.", report.Summary);
    }

    [Fact]
    public void What_Windows_does_not_tell_is_not_shown_as_fine()
    {
        var report = UpdateCheck.Read(_registry, () => throw new InvalidOperationException("no history"),
            () => throw new InvalidOperationException("no rights"), () => null, Now);
        Assert.Null(report.Installed);
        Assert.Equal(2, report.Parts.SelectMany(p => p.Findings).Count(f => !f.WasChecked));
        Assert.Equal("No problem was found, but not everything could be checked.", report.Summary);
    }

    [Fact]
    public void Names_what_keeps_Windows_from_updating()
    {
        _registry.Values[(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\wuauserv", "Start")] = 4;
        _registry.Values[(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\BITS", "Start")] = 3;
        _registry.Values[(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired", "x")] = 1;
        SetPolicy("DisableWindowsUpdateAccess", 1);
        SetPolicy("UseWUServer", 1, @"\AU");
        SetPolicy("WUServer", "http://updates.example");
        SetPolicy("NoAutoUpdate", 1, @"\AU");

        var found = UpdateCheck.Settings(_registry, 1024, Now);

        Assert.Equal(["Services", "Policy", "Update server", "Automatic updates", "Free space", "Restart"], found.Select(f => f.Name));
        Assert.Contains("turned off: wuauserv. ", found[0].Detail);
        Assert.Contains("http://updates.example", found[2].Detail);
        Assert.Equal(3, found.Count(f => f.Level == SecurityLevel.Problem));
    }

    // ─── Windows ────────────────────────────────────────────────────────────

    /// <summary>Which updates the machine of the workflow has differs, so this only looks whether Windows answers.</summary>
    [SystemFact]
    public void The_updates_of_this_PC_can_be_read()
    {
        // The machines of GitHub can have the service turned off, and only it knows the history.
        SystemCommand.Run("sc.exe", "config wuauserv start= demand", TimeSpan.FromMinutes(1));
        var report = UpdateCheck.Read();
        var text = UpdateCheck.ToText(report, DateTime.Now);
        output.WriteLine(text);
        Assert.True(report.Parts.SelectMany(p => p.Findings).All(f => f.WasChecked), text);
        Assert.NotNull(report.Installed);
        foreach (var update in report.Installed)
        {
            output.WriteLine($"{update.Key} {update.Installed} {update.Id}");
            Assert.NotNull(update.Installed);
        }
    }

    [SystemFact]
    public void Windows_says_that_an_update_is_not_installed()
    {
        var missing = new InstalledUpdate("Package_for_KB1~31bf3856ad364e35~amd64~~1.0.0.0", "KB1", "Missing", null, false);
        var error = Assert.Throws<InvalidOperationException>(() => UpdateCheck.Uninstall(missing, _ => { }));
        Assert.Equal("This update is no longer installed.", error.Message);
    }
}
