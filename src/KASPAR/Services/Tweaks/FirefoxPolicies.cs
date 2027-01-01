using Microsoft.Win32;
using static KASPAR.Services.Tweaks.BrowserPolicies;

namespace KASPAR.Services.Tweaks;

/// <summary>
/// The same as <see cref="BrowserPolicies"/> for Firefox, which has policies of its own. They are described at
/// https://mozilla.github.io/policy-templates. Those in a policies.json in the folder of Firefox are not looked at.
/// </summary>
internal static class FirefoxPolicies
{
    internal const string Firefox = @"SOFTWARE\Policies\Mozilla\Firefox";
    private const string Name = "Firefox";
    private const string Install = $@"{Firefox}\Extensions\Install", Locked = $@"{Firefox}\Extensions\Locked";
    private const string Homepage = $@"{Firefox}\Homepage", MoreHomepages = $@"{Homepage}\Additional";
    private const string SearchEngines = $@"{Firefox}\SearchEngines";
    private const string Proxy = $@"{Firefox}\Proxy";

    public static IEnumerable<SecurityFinding> Read(IRegistry registry) =>
        ForcedExtensions(Name, () => FromInstallList(registry).Concat(FromSettings(registry, Firefox, "install_url")))
            .Concat(ForcedStartPage(registry))
            .Concat(ForcedSearch(registry))
            .Concat(ForcedProxy(registry));

    /// <summary>A list of addresses and files. It does not say which extension is in them.</summary>
    private static IEnumerable<ForcedExtension> FromInstallList(IRegistry registry) =>
        from hive in Hives
        from value in registry.ValueNames(hive, Install)
        let source = (registry.ReadValue(hive, Install, value) as string ?? "").Trim()
        where source.Length > 0
        select new ForcedExtension(source, source, () =>
        {
            registry.DeleteValue(hive, Install, value);
            // The ids that cannot be removed in Firefox. Nobody can tell which one belongs to which address.
            if (registry.ValueNames(hive, Install).Count == 0)
            {
                Delete(registry, hive, Locked, registry.ValueNames(hive, Locked));
            }
        });

    private static IEnumerable<SecurityFinding> ForcedStartPage(IRegistry registry)
    {
        var found = Hives.SelectMany(h => registry.ValueNames(h, MoreHomepages).Select(n => registry.ReadValue(h, MoreHomepages, n))
                .Prepend(registry.ReadValue(h, Homepage, "URL")))
            .OfType<string>().Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToList();
        if (found.Count == 0)
        {
            yield break;
        }
        yield return StartPage(Name, found, () =>
        {
            foreach (var hive in Hives)
            {
                // Without an address, how Firefox starts can be the user's own choice.
                if (registry.ReadValue(hive, Homepage, "URL") is not null)
                {
                    Delete(registry, hive, Homepage, ["URL", "Locked", "StartPage"]);
                }
                Delete(registry, hive, MoreHomepages, registry.ValueNames(hive, MoreHomepages));
            }
        });
    }

    private static IEnumerable<SecurityFinding> ForcedSearch(IRegistry registry)
    {
        string[] names = ["Default", "DefaultPrivate"];
        if (names.Select(n => First(registry, SearchEngines, n)).FirstOrDefault(n => n is not null) is not { } engine)
        {
            yield break;
        }
        // Firefox keeps the engine after the policy is gone, but lets the user change it then.
        var finding = SearchEngine(Name, engine, () =>
        {
            foreach (var hive in Hives)
            {
                Delete(registry, hive, SearchEngines, names);
            }
        });
        yield return finding with { Detail = finding.Detail + " Then choose another one in its settings." };
    }

    private static IEnumerable<SecurityFinding> ForcedProxy(IRegistry registry)
    {
        // Firefox ignores the addresses that do not belong to the mode.
        var proxy = Hives.SelectMany(h => ((registry.ReadValue(h, Proxy, "Mode") as string) switch
        {
            "manual" => new[] { "HTTPProxy", "SSLProxy", "SOCKSProxy" },
            "autoConfig" => ["AutoConfigURL"],
            _ => [],
        }).Select(n => registry.ReadValue(h, Proxy, n))).OfType<string>().FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
        if (proxy is null)
        {
            yield break;
        }
        yield return ProxyServer(Name, proxy, () =>
        {
            foreach (var hive in Hives)
            {
                Delete(registry, hive, Proxy, registry.ValueNames(hive, Proxy));
            }
        });
    }
}
