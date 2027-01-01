using Microsoft.Win32;

namespace KASPAR.Services.Tweaks;

/// <summary>
/// What policies force on the browsers. They are made for companies, but adware uses them too, because the browser then
/// says "Managed by your organization" and does not let the user change it back.
/// </summary>
internal static class BrowserPolicies
{
    internal const string Extensions = "ExtensionInstallForcelist";
    internal const string StartPages = "RestoreOnStartupURLs";
    private const string Search = "DefaultSearchProvider";

    internal static IReadOnlyList<(string Name, string Path)> Browsers { get; } =
    [
        ("Microsoft Edge", @"SOFTWARE\Policies\Microsoft\Edge"),
        ("Google Chrome", @"SOFTWARE\Policies\Google\Chrome"),
        ("Brave", @"SOFTWARE\Policies\BraveSoftware\Brave"),
    ];

    /// <summary>A policy of the PC wins over one of the user, so that is the one to show.</summary>
    private static readonly RegistryHive[] Hives = [RegistryHive.LocalMachine, RegistryHive.CurrentUser];

    private static readonly string[] Stores = ["clients2.google.com", "edge.microsoft.com"];

    public static IReadOnlyList<SecurityFinding> Read(IRegistry registry)
    {
        var findings = Browsers.SelectMany(b => ForcedExtensions(registry, b.Name, b.Path)
                .Concat(ForcedStartPage(registry, b.Name, b.Path))
                .Concat(ForcedSearch(registry, b.Name, b.Path))
                .Concat(ForcedProxy(registry, b.Name, b.Path)))
            .OrderByDescending(f => f.Level)
            .ToList();
        return findings.Count > 0 ? findings
            : [new("Browsers", SecurityLevel.Good, "No policy forces an extension, start page, search engine or proxy on them")];
    }

    private static string Advice(string browser) =>
        $" Adware does this, and so do companies. If you do not know it, turn it off and start {browser} again.";

    private static IEnumerable<SecurityFinding> ForcedExtensions(IRegistry registry, string browser, string path)
    {
        var key = $@"{path}\{Extensions}";
        // Each value is the id of an extension and, after a semicolon, the address it comes from.
        IEnumerable<(RegistryHive Hive, string Value, string Id, string Source)> List() =>
            from hive in Hives
            from value in registry.ValueNames(hive, key)
            let parts = (registry.ReadValue(hive, key, value) as string ?? "").Split(';', 2, StringSplitOptions.TrimEntries)
            where parts[0].Length > 0
            select (hive, value, parts[0], parts.Length > 1 ? parts[1] : "");

        foreach (var extension in List().GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase).ToList())
        {
            var id = extension.Key;
            var elsewhere = extension.Select(e => e.Source).FirstOrDefault(s => !IsStore(s));
            yield return new($"{browser} extension {id}", elsewhere is null ? SecurityLevel.Note : SecurityLevel.Problem,
                $"A policy installs it, and {browser} does not let you remove it."
                + (elsewhere is null ? " Search the web for the id to see what it is." : $" It does not come from the store, but from {elsewhere}.")
                + Advice(browser),
                new(true, () =>
                {
                    foreach (var (hive, value, _, _) in List().Where(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).ToList())
                    {
                        registry.DeleteValue(hive, key, value);
                    }
                }));
        }
    }

    /// <summary>Without an address the browser uses its own store.</summary>
    private static bool IsStore(string source) =>
        source.Length == 0 || (Uri.TryCreate(source, UriKind.Absolute, out var address)
            && address.Scheme == Uri.UriSchemeHttps && Stores.Contains(address.Host, StringComparer.OrdinalIgnoreCase));

    private static IEnumerable<SecurityFinding> ForcedStartPage(IRegistry registry, string browser, string path)
    {
        var pages = $@"{path}\{StartPages}";
        var found = Hives.SelectMany(h => new[] { "HomepageLocation", "NewTabPageLocation" }.Select(n => registry.ReadValue(h, path, n))
                .Concat(registry.ValueNames(h, pages).Select(n => registry.ReadValue(h, pages, n))))
            .OfType<string>().Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToList();
        if (found.Count == 0)
        {
            yield break;
        }
        yield return new($"{browser} start page", SecurityLevel.Note,
            $"A policy decides that {browser} opens {string.Join(" and ", found)}." + Advice(browser),
            new(true, () =>
            {
                foreach (var hive in Hives)
                {
                    var names = registry.ValueNames(hive, pages);
                    foreach (var name in names)
                    {
                        registry.DeleteValue(hive, pages, name);
                    }
                    // Without pages it can be the user's own choice, for example to open the last tabs again.
                    Delete(registry, hive, path, names.Count > 0 ? ["RestoreOnStartup"] : []);
                    Delete(registry, hive, path, ["HomepageLocation", "HomepageIsNewTabPage", "NewTabPageLocation"]);
                }
            }));
    }

    private static IEnumerable<SecurityFinding> ForcedSearch(IRegistry registry, string browser, string path)
    {
        if (First(registry, path, Search + "SearchURL") is not { } address)
        {
            yield break;
        }
        yield return new($"{browser} search engine", SecurityLevel.Note,
            $"A policy decides that {browser} searches with {address}." + Advice(browser),
            new(true, () =>
            {
                foreach (var hive in Hives)
                {
                    Delete(registry, hive, path,
                        registry.ValueNames(hive, path).Where(n => n.StartsWith(Search, StringComparison.OrdinalIgnoreCase)).ToList());
                }
            }));
    }

    private static IEnumerable<SecurityFinding> ForcedProxy(IRegistry registry, string browser, string path)
    {
        if ((First(registry, path, "ProxyPacUrl") ?? First(registry, path, "ProxyServer")) is not { } proxy)
        {
            yield break;
        }
        yield return new($"{browser} proxy", SecurityLevel.Note,
            $"A policy sends the websites of {browser} through {proxy}, which can see which ones you open." + Advice(browser),
            new(true, () =>
            {
                foreach (var hive in Hives)
                {
                    Delete(registry, hive, path, ["ProxyMode", "ProxyServer", "ProxyPacUrl", "ProxyBypassList"]);
                }
            }));
    }

    private static string? First(IRegistry registry, string path, string name) =>
        Hives.Select(h => registry.ReadValue(h, path, name)).OfType<string>().FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static void Delete(IRegistry registry, RegistryHive hive, string path, IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            registry.DeleteValue(hive, path, name);
        }
    }
}
