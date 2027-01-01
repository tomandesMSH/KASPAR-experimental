using System.Net.NetworkInformation;
using KASPAR.Models;

namespace KASPAR.Services.Tweaks;

/// <summary>
/// What a profile can hold besides the tweaks of the catalog: services and telemetry tasks that are off, permissions that are off for all apps
/// or for desktop programs, and the DNS provider. Each is a fixed entry with its own id, so a profile still cannot bring
/// any values of its own. Left out is what only makes sense on one PC, such as startup apps or servers in the own network.
/// </summary>
internal static class ToolSettings
{
    /// <summary>Windows 10 version 2004, the first one where KASPAR can change the DNS servers.</summary>
    private const int DnsBuild = 19041;

    public static IReadOnlyList<ScriptDefinition> All { get; } = Create(
        new SystemRegistry(), OriginalValueStore.Default,
        (tool, arguments) => SystemCommand.Run(tool, arguments, TimeSpan.FromMinutes(2)), WindowsTasks.Folder, WindowsBuild.Number,
        DnsServers.ConnectedAdapters, DnsServers.Set, servers => DnsProbe.AnswersAsync(servers).GetAwaiter().GetResult(),
        DnsServers.ForgetAnswers);

    internal static IReadOnlyList<ScriptDefinition> Create(
        IRegistry registry, OriginalValueStore originals, PcBackup.Runner run, string taskFolder, int build,
        Func<IReadOnlyList<DnsAdapter>> adapters, Action<DnsAdapter, DnsSetting> setDns,
        Func<IReadOnlyList<string>, bool> answers, Action forgetAnswers) =>
    [
        .. WindowsServices.Known.Select(s => Service(s, registry, originals, run)),
        .. WindowsTasks.Known.Select(t => Task(t, taskFolder, originals, run)),
        .. AppPermissions.Names.SelectMany(name => new[] { false, true }, (name, desktop) => Permission(name, desktop, registry, originals, build)),
        .. DnsServers.Providers.Select(p => Dns(p, originals, adapters, setDns, answers, forgetAnswers)),
    ];

    private static ScriptDefinition Service(WindowsService service, IRegistry registry, OriginalValueStore originals, PcBackup.Runner run) => new()
    {
        IsToolSetting = true,
        Id = "service-off-" + service.Ids[0].Id.ToLowerInvariant(),
        Name = $"Background Services: turn off {service.Name}",
        Description = service.Description,
        Tag = ScriptTag.Moderate,
        Detect = reader => WindowsServices.List(reader).FirstOrDefault(s => s.Service == service) is { } state ? OnIf(!state.IsOn) : TweakState.Unknown,
        Apply = () =>
        {
            if (WindowsServices.Set(service, false, registry, originals, run))
            {
                throw new NotVisibleYetException("It stops after a restart.");
            }
        },
        HasSavedChange = saved => WindowsServices.TurnedOff(registry, saved).Contains(service),
        IsUndoneElsewhere = saved => WindowsServices.IsOnAgain(service, registry, saved),
        AcceptUndone = saved => WindowsServices.AcceptOnAgain(service, registry, saved),
        Revert = () =>
        {
            if (WindowsServices.PutBack(service, registry, originals, run))
            {
                throw new NotVisibleYetException("It starts after a restart.");
            }
        },
    };

    private static ScriptDefinition Task(WindowsTask task, string folder, OriginalValueStore originals, PcBackup.Runner run) => new()
    {
        IsToolSetting = true,
        Id = "task-off-" + task.Id,
        Name = $"Background Services: turn off {task.Name}",
        Description = task.Description,
        Tag = ScriptTag.Moderate,
        Detect = _ => WindowsTasks.List(folder).FirstOrDefault(t => t.Task == task) is { } state ? OnIf(!state.IsOn) : TweakState.Unknown,
        Apply = () => WindowsTasks.Set(task, false, folder, originals, run),
        HasSavedChange = saved => WindowsTasks.TurnedOff(folder, saved).Contains(task),
        IsUndoneElsewhere = saved => WindowsTasks.IsOnAgain(task, folder, saved),
        AcceptUndone = saved => WindowsTasks.AcceptOnAgain(task, folder, saved),
        Revert = () => WindowsTasks.PutBack(task, folder, originals, run),
    };

    private static ScriptDefinition Permission(string name, bool desktop, IRegistry registry, OriginalValueStore originals, int build)
    {
        // The same words as in the tool, because they are remembered for the list of what can be undone.
        var label = $"{name} for {(desktop ? "desktop programs" : "all apps")}";
        PermissionSwitch? Find(IRegistryReader reader) => AppPermissions.FindSwitch(reader, name, desktop, build);
        IEnumerable<Action> Undo(OriginalValueStore saved) =>
            AppPermissions.Changed(registry, saved).Where(c => c.Key == Find(registry)?.Key).Select(c => c.PutBack);
        return new()
        {
            IsToolSetting = true,
            Id = $"permission-off-{name.ToLowerInvariant()}{(desktop ? "-desktop" : "")}",
            Name = $"App Permissions: turn off {label}",
            Description = "",
            Tag = ScriptTag.Safe,
            Detect = reader => Find(reader) is { } item ? OnIf(!item.Allowed) : TweakState.Unknown,
            Apply = () => AppPermissions.SetAllowed(registry, originals,
                Find(registry) ?? throw new InvalidOperationException("It cannot be changed on this PC."), label, false),
            HasSavedChange = saved => Undo(saved).Any(),
            Revert = () =>
            {
                foreach (var undo in Undo(originals).ToList())
                {
                    undo();
                }
            },
        };
    }

    private static ScriptDefinition Dns(
        DnsProvider provider, OriginalValueStore originals, Func<IReadOnlyList<DnsAdapter>> adapters,
        Action<DnsAdapter, DnsSetting> setDns, Func<IReadOnlyList<string>, bool> answers, Action forgetAnswers)
    {
        // Only those that still use this provider, so that a later choice stays.
        IEnumerable<(DnsAdapter Adapter, DnsSetting Before)> Undo(OriginalValueStore saved) =>
            from adapter in DnsServers.HasBefore(saved) ? adapters() : []
            where DnsServers.ProviderOf(adapter) == provider
            let before = DnsServers.Before(adapter, saved)
            where before is not null
            select (adapter, before);
        return new()
        {
            IsToolSetting = true,
            Id = "dns-" + provider.Name.ToLowerInvariant().Replace(' ', '-'),
            Name = $"DNS Servers: use {provider.Name}",
            Description = provider.Description,
            Tag = ScriptTag.Moderate,
            MinBuild = DnsBuild,
            Detect = _ =>
            {
                try
                {
                    return adapters() is { Count: > 0 } connected
                        ? OnIf(connected.All(a => DnsServers.ProviderOf(a) == provider))
                        : TweakState.Unknown;
                }
                catch (NetworkInformationException)
                {
                    return TweakState.Unknown;
                }
            },
            Apply = () =>
            {
                // Company and hotel networks often block other servers, and then no website would open any more.
                if (!answers(provider.Ipv4))
                {
                    throw new InvalidOperationException($"{provider.Name} does not answer on this network, so nothing was changed.");
                }
                foreach (var adapter in adapters().Where(a => DnsServers.ProviderOf(a) != provider))
                {
                    setDns(adapter, provider.Setting);
                }
                forgetAnswers();
            },
            HasSavedChange = saved =>
            {
                try
                {
                    return Undo(saved).Any();
                }
                catch (NetworkInformationException)
                {
                    return false;
                }
            },
            Revert = () =>
            {
                foreach (var (adapter, before) in Undo(originals).ToList())
                {
                    setDns(adapter, before);
                }
                forgetAnswers();
            },
        };
    }

    private static TweakState OnIf(bool on) => on ? TweakState.On : TweakState.Off;
}
