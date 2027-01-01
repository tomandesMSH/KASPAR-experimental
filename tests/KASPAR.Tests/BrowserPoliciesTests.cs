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
