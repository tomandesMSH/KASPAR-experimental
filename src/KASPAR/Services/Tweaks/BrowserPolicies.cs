using System.Text;
using System.Text.Json;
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
    internal const string Settings = "ExtensionSettings";
    private const string Search = "DefaultSearchProvider";

    internal static IReadOnlyList<(string Name, string Path)> Browsers { get; } =
    [
        ("Microsoft Edge", @"SOFTWARE\Policies\Microsoft\Edge"),
        ("Google Chrome", @"SOFTWARE\Policies\Google\Chrome"),
        ("Brave", @"SOFTWARE\Policies\BraveSoftware\Brave"),
    ];

    /// <summary>A policy of the PC wins over one of the user, so that is the one to show.</summary>
    internal static readonly RegistryHive[] Hives = [RegistryHive.LocalMachine, RegistryHive.CurrentUser];

    private static readonly string[] Stores = ["clients2.google.com", "edge.microsoft.com", "addons.mozilla.org", "releases.mozilla.org"];

    public static IReadOnlyList<SecurityFinding> Read(IRegistry registry)
    {
        var findings = Browsers.SelectMany(b =>
                ForcedExtensions(b.Name, () => FromList(registry, b.Path).Concat(FromSettings(registry, b.Path, "update_url")))
                .Concat(ForcedStartPage(registry, b.Name, b.Path))
                .Concat(ForcedSearch(registry, b.Name, b.Path))
                .Concat(ForcedProxy(registry, b.Name, b.Path)))
            .Concat(FirefoxPolicies.Read(registry))
            .OrderByDescending(f => f.Level)
            .ToList();
        return findings.Count > 0 ? findings
            : [new("Browsers", SecurityLevel.Good, "No policy forces an extension, start page, search engine or proxy on them")];
    }

    private static string Advice(string browser) =>
        $" Adware does this, and so do companies. If you do not know it, turn it off and start {browser} again.";

    /// <param name="Source">The address it comes from; empty for the store of the browser.</param>
    /// <param name="Remove">Takes it out of the one place it was found in.</param>
    internal sealed record ForcedExtension(string Id, string Source, Action Remove);

    /// <param name="list">Every place that forces an extension. The same one can be in several.</param>
    internal static IEnumerable<SecurityFinding> ForcedExtensions(string browser, Func<IEnumerable<ForcedExtension>> list)
    {
        foreach (var extension in list().GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase).ToList())
        {
            var id = extension.Key;
            var elsewhere = extension.Select(e => e.Source).FirstOrDefault(s => !IsStore(s));
            yield return new($"{browser} extension {id}", elsewhere is null ? SecurityLevel.Note : SecurityLevel.Problem,
                $"A policy installs it, and {browser} may not let you remove it."
                + (elsewhere is null ? " Search the web for it to see what it is." : $" It does not come from the store, but from {elsewhere}.")
                + Advice(browser),
                new(true, () =>
                {
                    foreach (var found in list().Where(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).ToList())
                    {
                        found.Remove();
                    }
                }));
        }
    }

    /// <summary>Each value is the id of an extension and, after a semicolon, the address it comes from.</summary>
    private static IEnumerable<ForcedExtension> FromList(IRegistry registry, string path)
    {
        var key = $@"{path}\{Extensions}";
        return from hive in Hives
               from value in registry.ValueNames(hive, key)
               let parts = (registry.ReadValue(hive, key, value) as string ?? "").Split(';', 2, StringSplitOptions.TrimEntries)
               where parts[0].Length > 0
               select new ForcedExtension(parts[0], parts.Length > 1 ? parts[1] : "", () => registry.DeleteValue(hive, key, value));
    }

    /// <summary>All extensions in one text: an object with the id, or several with commas, and what to do with them.</summary>
    /// <param name="sourceName">What the browser calls the address an extension comes from.</param>
    internal static IEnumerable<ForcedExtension> FromSettings(IRegistry registry, string path, string sourceName)
    {
        foreach (var hive in Hives)
        {
            foreach (var (ids, settings) in ReadObject(registry, hive, path, Settings).Where(p => IsInstalled(p.Value)))
            {
                foreach (var id in Ids(ids))
                {
                    yield return new(id, Text(settings, sourceName) ?? "", () => RemoveFromSettings(registry, hive, path, id));
                }
            }
        }
    }

    private static string[] Ids(string name) => name.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool IsInstalled(JsonElement settings) => Text(settings, "installation_mode") is "force_installed" or "normal_installed";

    /// <summary>Keeps everything else in the text, such as the extensions a company blocks.</summary>
    private static void RemoveFromSettings(IRegistry registry, RegistryHive hive, string path, string id)
    {
        var rest = new List<KeyValuePair<string, JsonElement>>();
        foreach (var (name, settings) in ReadObject(registry, hive, path, Settings))
        {
            if (!IsInstalled(settings) || !Ids(name).Contains(id, StringComparer.OrdinalIgnoreCase))
            {
                rest.Add(new(name, settings));
            }
            else if (Ids(name).Where(i => !i.Equals(id, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } others)
            {
                rest.Add(new(string.Join(',', others), settings));
            }
        }
        if (rest.Count == 0)
        {
            registry.DeleteValue(hive, path, Settings);
            return;
        }

        using var text = new MemoryStream();
        using (var writer = new Utf8JsonWriter(text))
        {
            writer.WriteStartObject();
            foreach (var (name, settings) in rest)
            {
                writer.WritePropertyName(name);
                settings.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        registry.WriteValue(hive, path, Settings, Encoding.UTF8.GetString(text.ToArray()));
    }

    /// <summary>The parts of a policy that is a JSON object in one value; none if it is missing or something else.</summary>
    private static IReadOnlyList<KeyValuePair<string, JsonElement>> ReadObject(IRegistry registry, RegistryHive hive, string path, string name)
    {
        var text = registry.ReadValue(hive, path, name) switch
        {
            string line => line,
            string[] lines => string.Join('\n', lines), // Firefox also allows a value with several lines
            _ => "",
        };
        try
        {
            using var json = JsonDocument.Parse(text, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            return json.RootElement.ValueKind != JsonValueKind.Object ? []
                : json.RootElement.EnumerateObject().Select(p => KeyValuePair.Create(p.Name, p.Value.Clone())).ToList();
        }
        catch (JsonException)
        {
            return []; // the browser cannot read it either
        }
    }

    private static string? Text(JsonElement settings, string name) =>
        settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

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
        yield return StartPage(browser, found, () =>
        {
            foreach (var hive in Hives)
            {
                var names = registry.ValueNames(hive, pages);
                Delete(registry, hive, pages, names);
                // Without pages it can be the user's own choice, for example to open the last tabs again.
                Delete(registry, hive, path, names.Count > 0 ? ["RestoreOnStartup"] : []);
                Delete(registry, hive, path, ["HomepageLocation", "HomepageIsNewTabPage", "NewTabPageLocation"]);
            }
        });
    }

    internal static SecurityFinding StartPage(string browser, IEnumerable<string> pages, Action remove) =>
        new($"{browser} start page", SecurityLevel.Note,
            $"A policy decides that {browser} opens {string.Join(" and ", pages)}." + Advice(browser), new(true, remove));

    internal static SecurityFinding SearchEngine(string browser, string engine, Action remove) =>
        new($"{browser} search engine", SecurityLevel.Note,
            $"A policy decides that {browser} searches with {engine}." + Advice(browser), new(true, remove));

    internal static SecurityFinding ProxyServer(string browser, string proxy, Action remove) =>
        new($"{browser} proxy", SecurityLevel.Note,
            $"A policy sends the websites of {browser} through {proxy}, which can see which ones you open." + Advice(browser),
            new(true, remove));

    private static IEnumerable<SecurityFinding> ForcedSearch(IRegistry registry, string browser, string path)
    {
        if (First(registry, path, Search + "SearchURL") is not { } address)
        {
            yield break;
        }
        yield return SearchEngine(browser, address, () =>
        {
            foreach (var hive in Hives)
            {
                Delete(registry, hive, path,
                    registry.ValueNames(hive, path).Where(n => n.StartsWith(Search, StringComparison.OrdinalIgnoreCase)).ToList());
            }
        });
    }

    private static IEnumerable<SecurityFinding> ForcedProxy(IRegistry registry, string browser, string path)
    {
        if ((First(registry, path, "ProxyPacUrl") ?? First(registry, path, "ProxyServer") ?? InSettings()) is not { } proxy)
        {
            yield break;
        }
        yield return ProxyServer(browser, proxy, () =>
        {
            foreach (var hive in Hives)
            {
                Delete(registry, hive, path, ["ProxyMode", "ProxyServer", "ProxyPacUrl", "ProxyBypassList", "ProxySettings"]);
            }
        });

        // The newer policy has all of it in one text. In the other modes the browser ignores the addresses.
        string? InSettings() => Hives.Select(hive => ReadObject(registry, hive, path, "ProxySettings"))
            .Select(all => Of(all, "ProxyMode") switch
            {
                "pac_script" => Of(all, "ProxyPacUrl"),
                "fixed_servers" => Of(all, "ProxyServer"),
                _ => null,
            }).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
        static string? Of(IReadOnlyList<KeyValuePair<string, JsonElement>> all, string name) =>
            all.LastOrDefault(p => p.Key == name).Value is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    }

    internal static string? First(IRegistry registry, string path, string name) =>
        Hives.Select(h => registry.ReadValue(h, path, name)).OfType<string>().FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    internal static void Delete(IRegistry registry, RegistryHive hive, string path, IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            registry.DeleteValue(hive, path, name);
        }
    }
}
