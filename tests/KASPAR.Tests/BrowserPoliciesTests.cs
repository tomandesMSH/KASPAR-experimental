using System.Text.Json;
using KASPAR.Services.Tweaks;
using Microsoft.Win32;
using Xunit;

namespace KASPAR.Tests;

public class BrowserPoliciesTests
{
    private const string Edge = @"SOFTWARE\Policies\Microsoft\Edge", Chrome = @"SOFTWARE\Policies\Google\Chrome";
    private const string Store = "https://clients2.google.com/service/update2/crx";
    private readonly FakeRegistry _registry = new();

    private void Set(string path, string name, object value, RegistryHive hive = RegistryHive.LocalMachine) =>
        _registry.Values[(hive, path, name)] = value;

    private void TurnAllOff()
    {
        foreach (var finding in BrowserPolicies.Read(_registry)) finding.Fix!.Run();
        Assert.Equal(SecurityLevel.Good, Assert.Single(BrowserPolicies.Read(_registry)).Level);
    }

    [Fact]
    public void Other_policies_are_fine_such_as_those_of_the_tweaks()
    {
        Set(Edge, "StartupBoostEnabled", 0);
        Set(Edge, "RestoreOnStartup", 1);
        Set(Chrome, "DefaultSearchProviderEnabled", 1);
        Set($@"{Chrome}\{BrowserPolicies.Extensions}", "1", "");
        Assert.Equal(SecurityLevel.Good, Assert.Single(BrowserPolicies.Read(_registry)).Level);
    }

    [Fact]
    public void A_forced_extension_is_removed_for_the_PC_and_the_user_and_others_stay()
    {
        var key = $@"{Chrome}\{BrowserPolicies.Extensions}";
        Set(key, "1", $"aaaa;{Store}");
        Set(key, "2", "bbbb");
        Set(key, "7", $"AAAA;{Store}", RegistryHive.CurrentUser);

        var found = BrowserPolicies.Read(_registry);
        Assert.Equal(["Google Chrome extension aaaa", "Google Chrome extension bbbb"], found.Select(f => f.Name));
        Assert.All(found, f => Assert.Equal(SecurityLevel.Note, f.Level));

        found[0].Fix!.Run();
        Assert.Equal("bbbb", Assert.Single(_registry.Values).Value);
        TurnAllOff();
    }

    [Theory]
    [InlineData("https://edge.microsoft.com/extensionwebstorebase/v1/crx", false)]
    [InlineData("http://clients2.google.com/service/update2/crx", true)]
    [InlineData("https://clients2.google.com.example.com/crx", true)]
    [InlineData("file:///C:/ProgramData/x/update.xml", true)]
    [InlineData("nonsense", true)]
    public void An_extension_from_elsewhere_is_a_problem_and_comes_first(string source, bool isProblem)
    {
        Set($@"{Edge}\{BrowserPolicies.Extensions}", "1", "aaaa");
        Set($@"{Chrome}\{BrowserPolicies.Extensions}", "1", $"bbbb;{source}");
        var found = BrowserPolicies.Read(_registry);
        Assert.Equal(isProblem, found[0].Level == SecurityLevel.Problem);
        Assert.Equal(isProblem, found[0].Detail.Contains(source));
        Assert.Equal(SecurityLevel.Note, found[1].Level);
    }

    [Fact]
    public void A_start_page_takes_only_its_own_policies_with_it()
    {
        Set(Edge, "HomepageLocation", "http://a.example.com");
        Set(Edge, "HomepageIsNewTabPage", 0);
        Set(Edge, "RestoreOnStartup", 1);
        Set(Edge, "StartupBoostEnabled", 0);
        Set(Edge, "RestoreOnStartup", 4, RegistryHive.CurrentUser);
        Set($@"{Edge}\{BrowserPolicies.StartPages}", "1", "http://b.example.com", RegistryHive.CurrentUser);

        var finding = Assert.Single(BrowserPolicies.Read(_registry));
        Assert.Equal("Microsoft Edge start page", finding.Name);
        Assert.Contains("http://a.example.com and http://b.example.com", finding.Detail);
        TurnAllOff();
        Assert.Equal(["RestoreOnStartup", "StartupBoostEnabled"], _registry.Values.Keys.Select(k => k.Item3).Order());
        Assert.All(_registry.Values.Keys, k => Assert.Equal(RegistryHive.LocalMachine, k.Item1));
    }

    [Fact]
    public void An_extension_in_the_settings_is_removed_and_the_rest_of_the_text_stays()
    {
        Set(Chrome, BrowserPolicies.Settings, """
            {
              "*": { "installation_mode": "blocked", "blocked_install_message": "Ask \u00fcs" }, // a comment
              "aaaa,bbbb": { "installation_mode": "force_installed", "update_url": "https://example.com/crx" },
              "cccc": { "installation_mode": "normal_installed", "update_url": "https://clients2.google.com/service/update2/crx" },
              "dddd": { "installation_mode": "allowed" },
            }
            """);
        Set($@"{Chrome}\{BrowserPolicies.Extensions}", "1", "AAAA");

        var found = BrowserPolicies.Read(_registry);
        Assert.Equal(
            [("Google Chrome extension AAAA", SecurityLevel.Problem), ("Google Chrome extension bbbb", SecurityLevel.Problem),
                ("Google Chrome extension cccc", SecurityLevel.Note)],
            found.Select(f => (f.Name, f.Level)));

        found[0].Fix!.Run();
        Assert.Equal(["Google Chrome extension bbbb", "Google Chrome extension cccc"], BrowserPolicies.Read(_registry).Select(f => f.Name));
        TurnAllOff();
        using var rest = JsonDocument.Parse((string)Assert.Single(_registry.Values).Value);
        Assert.Equal(["*", "dddd"], rest.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal("Ask \u00fcs", rest.RootElement.GetProperty("*").GetProperty("blocked_install_message").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[1]")]
    [InlineData("""{ "aaaa": "force_installed", "bbbb": { "installation_mode": 1 } }""")]
    public void A_text_that_is_no_list_of_extensions_is_left_alone(string text)
    {
        Set(Edge, BrowserPolicies.Settings, text);
        Set(Edge, "ProxySettings", text);
        Assert.Equal(SecurityLevel.Good, Assert.Single(BrowserPolicies.Read(_registry)).Level);
    }

    [Theory]
    [InlineData("""{ "ProxyMode": "fixed_servers", "ProxyServer": "127.0.0.1:8080" }""", "127.0.0.1:8080")]
    [InlineData("""{ "ProxyMode": "pac_script", "ProxyPacUrl": "http://example.com/x.pac" }""", "http://example.com/x.pac")]
    [InlineData("""{ "ProxyMode": "system", "ProxyServer": "127.0.0.1:8080" }""", null)]
    public void A_proxy_in_one_text_counts_if_the_browser_uses_it(string text, string? proxy)
    {
        Set(Edge, "ProxySettings", text);
        var finding = Assert.Single(BrowserPolicies.Read(_registry));
        Assert.Equal(proxy is null ? "Browsers" : "Microsoft Edge proxy", finding.Name);
        if (proxy is not null)
        {
            Assert.Contains(proxy, finding.Detail);
            TurnAllOff();
            Assert.Empty(_registry.Values);
        }
    }

    private const string Firefox = FirefoxPolicies.Firefox;

    [Fact]
    public void Firefox_extensions_are_found_in_both_policies()
    {
        const string addOn = "https://addons.mozilla.org/firefox/downloads/latest/x/latest.xpi";
        Set($@"{Firefox}\Extensions\Install", "1", @"C:\ProgramData\bad.xpi");
        Set($@"{Firefox}\Extensions\Install", "2", addOn);
        Set($@"{Firefox}\Extensions\Locked", "1", "bad@example.com");
        // The value can have several lines.
        Set(Firefox, BrowserPolicies.Settings, new[]
        {
            "{ \"*\": { \"installation_mode\": \"blocked\" },",
            $"\"x@example.com\": {{ \"installation_mode\": \"force_installed\", \"install_url\": \"{addOn}\" }} }}",
        }, RegistryHive.CurrentUser);

        var found = BrowserPolicies.Read(_registry);
        Assert.Equal(
            [(@"Firefox extension C:\ProgramData\bad.xpi", SecurityLevel.Problem), ($"Firefox extension {addOn}", SecurityLevel.Note),
                ("Firefox extension x@example.com", SecurityLevel.Note)],
            found.Select(f => (f.Name, f.Level)));

        found[0].Fix!.Run();
        Assert.Contains(_registry.Values.Keys, k => k.Item2.EndsWith("Locked"));
        TurnAllOff();
        Assert.Equal("""{"*":{"installation_mode":"blocked"}}""", Assert.Single(_registry.Values).Value);
    }

    [Fact]
    public void Firefox_start_page_search_engine_and_proxy_are_found_and_other_policies_stay()
    {
        Set(Firefox, "DisableTelemetry", 1);
        Set($@"{Firefox}\Homepage", "StartPage", "previous-session");
        Set($@"{Firefox}\Homepage", "URL", "http://a.example.com", RegistryHive.CurrentUser);
        Set($@"{Firefox}\Homepage", "Locked", 1, RegistryHive.CurrentUser);
        Set($@"{Firefox}\Homepage\Additional", "1", "http://b.example.com", RegistryHive.CurrentUser);
        Set($@"{Firefox}\SearchEngines", "Default", "Bad Search");
        Set($@"{Firefox}\Proxy", "Mode", "manual");
        Set($@"{Firefox}\Proxy", "HTTPProxy", "127.0.0.1:8080");
        Set($@"{Firefox}\Proxy", "Locked", 1);

        var found = BrowserPolicies.Read(_registry);
        Assert.Equal(["Firefox start page", "Firefox search engine", "Firefox proxy"], found.Select(f => f.Name));
        Assert.Contains("http://a.example.com and http://b.example.com", found[0].Detail);
        Assert.Contains("Bad Search", found[1].Detail);
        Assert.Contains("127.0.0.1:8080", found[2].Detail);
        TurnAllOff();
        Assert.Equal(["DisableTelemetry", "StartPage"], _registry.Values.Keys.Select(k => k.Item3).Order());
    }

    [Fact]
    public void A_Firefox_proxy_that_is_not_in_use_is_fine()
    {
        Set($@"{Firefox}\Proxy", "Mode", "system");
        Set($@"{Firefox}\Proxy", "HTTPProxy", "127.0.0.1:8080");
        Assert.Equal(SecurityLevel.Good, Assert.Single(BrowserPolicies.Read(_registry)).Level);
    }

    [Fact]
    public void A_search_engine_and_a_proxy_are_found_and_removed()
    {
        Set(Chrome, "DefaultSearchProviderEnabled", 1);
        Set(Chrome, "DefaultSearchProviderName", "x");
        Set(Chrome, "DefaultSearchProviderSearchURL", "http://search.example.com/?q={searchTerms}");
        Set(Chrome, "ProxyMode", "fixed_servers");
        Set(Chrome, "ProxyServer", "127.0.0.1:8080");

        Assert.Equal(["Google Chrome search engine", "Google Chrome proxy"], BrowserPolicies.Read(_registry).Select(f => f.Name));
        TurnAllOff();
        Assert.Empty(_registry.Values);
    }
}
