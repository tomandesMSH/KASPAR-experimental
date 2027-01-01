using KASPAR.Models;
using KASPAR.Services;
using KASPAR.Services.Tweaks;
using Microsoft.Win32;
using Xunit;

namespace KASPAR.Tests;

public sealed class ToolSettingsTests : IDisposable
{
    private const string Services = @"SYSTEM\CurrentControlSet\Services\";
    private const string Camera = AppPermissions.ConsentStore + @"\webcam";
    private static readonly DnsProvider Quad9 = DnsServers.Providers.Single(p => p.Name == "Quad9");

    private readonly string _dir = Directory.CreateTempSubdirectory("kaspar").FullName;
    private readonly FakeRegistry _registry = new();
    private readonly FakeTasks _tasks;
    private readonly OriginalValueStore _originals;
    private readonly IReadOnlyList<ScriptDefinition> _settings;
    private List<DnsAdapter> _adapters =
        [new(Guid.NewGuid(), "Wi-Fi", true, DnsSetting.Automatic), new(Guid.NewGuid(), "Ethernet", false, DnsSetting.Automatic)];
    private bool _answers = true;

    public ToolSettingsTests()
    {
        _originals = new(Path.Combine(_dir, "original.json"));
        _tasks = new(Path.Combine(_dir, "tasks"));
        _settings = Create(26100);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private IReadOnlyList<ScriptDefinition> Create(int build) => ToolSettings.Create(
        _registry, _originals, Run, _tasks.Folder, build, () => _adapters.ToList(),
        (adapter, setting) =>
        {
            DnsServers.Set(adapter, setting, (_, _, _) => { }, _originals);
            _adapters = _adapters.Select(a => a.Id == adapter.Id ? a with { Setting = a.Used(setting) } : a).ToList();
        },
        _ => _answers, () => { });

    private int Run(string tool, string arguments)
    {
        if (arguments.Split(' ') is ["config", var id, "start=", var start])
        {
            _registry.Values[(RegistryHive.LocalMachine, Services + id, "Start")] = start switch { "disabled" => 4, "demand" => 3, _ => 2 };
        }
        return tool == "schtasks.exe" ? _tasks.Run(tool, arguments) : 0;
    }

    private void Install(string id, int start) => _registry.Values[(RegistryHive.LocalMachine, Services + id, "Start")] = start;
    private object? Start(string id) => _registry.Values.GetValueOrDefault((RegistryHive.LocalMachine, Services + id, "Start"));
    private ScriptDefinition Setting(string id) => _settings.Single(s => s.Id == id);

    [Fact]
    public void The_ids_stay_the_same_because_they_are_in_the_files_of_users() => Assert.Equal(
        ["service-off-diagtrack", "service-off-wersvc", "service-off-lfsvc", "service-off-mapsbroker", "service-off-retaildemo",
            "service-off-remoteregistry", "service-off-xblauthmanager", "service-off-wmpnetworksvc", "service-off-fax", "service-off-spooler",
            "service-off-wsearch", "service-off-sysmain", "task-off-compatibility", "task-off-experience", "task-off-drivedata", "task-off-feedback",
            "task-off-errorreports", "permission-off-camera", "permission-off-camera-desktop", "permission-off-microphone",
            "permission-off-microphone-desktop", "permission-off-location", "permission-off-location-desktop", "dns-cloudflare",
            "dns-cloudflare-security", "dns-quad9", "dns-adguard", "dns-google"],
        _settings.Select(s => s.Id));

    [Fact]
    public void No_id_is_also_one_of_a_tweak() =>
        Assert.Empty(_settings.Select(s => s.Id).Intersect(ScriptCatalog.Categories.SelectMany(c => c.Scripts).Select(s => s.Id)));

    [Fact]
    public void Export_holds_what_is_off_and_the_DNS_provider()
    {
        Install("Fax", 4);
        Install("Spooler", 2);
        _registry.WriteValue(RegistryHive.CurrentUser, Camera + @"\NonPackaged", "Value", "Deny");
        _adapters = _adapters.Select(a => a with { Setting = a.Used(Quad9.Setting) }).ToList();

        Assert.Equal(["service-off-fax", "permission-off-camera-desktop", "dns-quad9"],
            TweakProfile.FromCurrentState(_settings, _registry).Tweaks);
    }

    [Fact]
    public void Import_sets_it_and_revert_brings_back_what_was_there()
    {
        Install("Fax", 3);
        var own = new DnsSetting("192.168.1.5", "");
        _adapters[1] = _adapters[1] with { Setting = own };
        var profile = TweakProfile.FromIds(["service-off-fax", "permission-off-camera", "dns-quad9"]);

        var plan = profile.Plan(_settings, _registry, 26100);
        Assert.Equal(3, plan.ToTurnOn.Count);
        plan.ToTurnOn.ToList().ForEach(t => t.Script.Apply!());

        Assert.Equal(3, profile.Plan(_settings, _registry, 26100).AlreadyOn.Count);
        Assert.Equal(4, Start("Fax"));
        // The list of everything that can be undone knows it under the name from the tool.
        Assert.Equal("Camera for all apps", Assert.Single(AppPermissions.Changed(_registry, _originals)).Label);

        plan.ToTurnOn.ToList().ForEach(t => t.Script.Revert!());

        Assert.Equal(3, Start("Fax"));
        Assert.Equal("Allow", _registry.Values[(RegistryHive.CurrentUser, Camera, "Value")]);
        Assert.Equal([DnsSetting.Automatic, own], _adapters.Select(a => a.Setting));
        Assert.DoesNotContain(_settings, s => s.HasSavedChange!(_originals));
    }

    [Fact]
    public void Telemetry_tasks_are_exported_imported_and_put_back()
    {
        _tasks.Add(FakeTasks.Consolidator, enabled: true);
        _tasks.Add(FakeTasks.UsbCeip, enabled: false);
        _tasks.Add(FakeTasks.QueueReporting, enabled: false);
        Assert.Equal(["task-off-errorreports"], TweakProfile.FromCurrentState(_settings, _registry).Tweaks);

        var plan = TweakProfile.FromIds(["task-off-experience", "task-off-errorreports", "task-off-drivedata"]).Plan(_settings, _registry, 26100);
        Assert.Equal(["task-off-errorreports"], plan.AlreadyOn.Select(t => t.Script.Id));
        Assert.Single(plan.NotOnThisPc);
        Assert.Single(plan.ToTurnOn).Script.Apply!();

        Assert.False(_tasks.IsOn(FakeTasks.Consolidator));
        Assert.True(Setting("task-off-experience").HasSavedChange!(_originals));
        Assert.False(Setting("task-off-errorreports").HasSavedChange!(_originals));

        Setting("task-off-experience").Revert!();
        Setting("task-off-errorreports").Revert!();
        Assert.True(_tasks.IsOn(FakeTasks.Consolidator));
        Assert.False(_tasks.IsOn(FakeTasks.UsbCeip));
        Assert.False(_tasks.IsOn(FakeTasks.QueueReporting));
    }

    [Fact]
    public void What_this_PC_does_not_have_is_skipped()
    {
        _registry.WriteValue(RegistryHive.LocalMachine, AppPermissions.PolicyPath, "LetAppsAccessCamera", 2);
        _adapters = [];
        var profile = TweakProfile.FromIds(["service-off-fax", "permission-off-camera", "permission-off-location-desktop", "dns-quad9"]);

        var plan = profile.Plan(Create(18000), _registry, 26100);

        Assert.Empty(plan.ToTurnOn);
        Assert.Empty(plan.Unsupported);
        Assert.Equal(4, plan.NotOnThisPc.Count);
        Assert.Equal(["dns-quad9"], profile.Plan(_settings, _registry, 18363).NeedNewerWindows.Select(t => t.Script.Id));
    }

    [Fact]
    public void Servers_that_do_not_answer_are_not_used()
    {
        _answers = false;
        var error = Assert.Throws<InvalidOperationException>(() => Setting("dns-quad9").Apply!());
        Assert.Contains("nothing was changed", error.Message);
        Assert.All(_adapters, a => Assert.True(a.Setting.IsAutomatic));
    }

    private AppliedTweakStore Applied => new(Path.Combine(_dir, "applied.json"));
    private IReadOnlyList<RevertedTweak> Undone => Applied.FindReverted(_settings, _registry, _originals);

    [Fact]
    public void A_service_or_task_that_Windows_turned_on_again_is_noticed_and_turned_off_again()
    {
        Install("DiagTrack", 2);
        Install("Fax", 3);
        _tasks.Add(FakeTasks.Consolidator, enabled: true);
        Setting("service-off-diagtrack").Apply!();
        Setting("task-off-experience").Apply!();
        Assert.Empty(Undone);

        Install("DiagTrack", 3);
        _tasks.Add(FakeTasks.Consolidator, enabled: true);
        Assert.Equal(["service-off-diagtrack", "task-off-experience"], Undone.Select(r => r.Script.Id));
        Assert.All(Undone, r => Assert.Null(r.AppliedOnBuild));

        Undone.ToList().ForEach(r => r.Script.Apply!());
        Applied.AddConfirmed(_settings, _registry);
        Assert.Empty(Undone);
        Assert.Equal(4, Start("DiagTrack"));
        Assert.False(_tasks.IsOn(FakeTasks.Consolidator));
        Install("DiagTrack", 2);
        Assert.NotNull(Assert.Single(Undone).AppliedOnBuild);
    }

    [Fact]
    public void What_is_accepted_or_turned_on_with_KASPAR_is_not_reported()
    {
        Install("DiagTrack", 2);
        Install("Fax", 3);
        _tasks.Add(FakeTasks.Consolidator, enabled: true);
        foreach (var id in new[] { "service-off-diagtrack", "service-off-fax", "task-off-experience" }) Setting(id).Apply!();

        Setting("service-off-fax").Revert!();
        Assert.Empty(Undone);

        Install("DiagTrack", 2);
        _tasks.Add(FakeTasks.Consolidator, enabled: true);
        Assert.Equal(2, Undone.Count);
        Applied.Accept(Undone, _originals);
        Assert.Empty(Undone);
        Assert.Empty(_originals.Ids(""));
        Assert.Equal(2, Start("DiagTrack"));
    }

    [Fact]
    public void Putting_back_a_group_forgets_the_part_that_was_on_again()
    {
        foreach (var id in new[] { "XblAuthManager", "XblGameSave" }) Install(id, 3);
        _tasks.Add(FakeTasks.Consolidator, enabled: true);
        _tasks.Add(FakeTasks.UsbCeip, enabled: true);
        Setting("service-off-xblauthmanager").Apply!();
        Setting("task-off-experience").Apply!();
        Install("XblGameSave", 3);
        _tasks.Add(FakeTasks.UsbCeip, enabled: true);
        Assert.Equal(2, Undone.Count);

        Setting("service-off-xblauthmanager").Revert!();
        Setting("task-off-experience").Revert!();

        Assert.Equal(3, Start("XblAuthManager"));
        Assert.True(_tasks.IsOn(FakeTasks.Consolidator));
        Assert.Empty(Undone);
        Assert.Empty(_originals.Ids(""));
    }

    [Fact]
    public void A_service_that_is_gone_is_not_reported()
    {
        Install("Fax", 3);
        Setting("service-off-fax").Apply!();
        _registry.Values.Clear();
        Assert.Empty(Undone);
    }

    [Fact]
    public void Revert_leaves_what_was_chosen_later_or_was_off_before()
    {
        Install("RemoteRegistry", 4);
        Setting("dns-quad9").Apply!();
        Setting("dns-google").Apply!();

        Assert.False(Setting("service-off-remoteregistry").HasSavedChange!(_originals));
        Assert.False(Setting("dns-quad9").HasSavedChange!(_originals));
        Setting("service-off-remoteregistry").Revert!();
        Setting("dns-quad9").Revert!();

        Assert.Equal(4, Start("RemoteRegistry"));
        Assert.Equal(TweakState.On, Setting("dns-google").GetState(_registry));
    }
}
