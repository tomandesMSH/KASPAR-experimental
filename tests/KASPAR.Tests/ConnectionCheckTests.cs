using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using KASPAR.Services.Tweaks;
using Xunit;

namespace KASPAR.Tests;

public class ConnectionCheckTests
{
    private static readonly IPAddress Router = IPAddress.Parse("192.168.1.1"), Dns = IPAddress.Parse("192.168.1.2");

    private static readonly NetworkAdapter WiFi = new("Wi-Fi", NetworkKind.WiFi, 866_000_000, true, true, Router, [Dns], Signal: 80);
    private static readonly NetworkAdapter Vpn = new("Work", NetworkKind.Other, 0, true, false, null, [], IsVpn: true);
    private static readonly WebReply Works = new(WebAnswer.Works, TimeSpan.Zero), Silent = new(WebAnswer.None);

    private static PingTimes Ping(int lost = 0, long time = 10) => new(20, Enumerable.Repeat(time, 20 - lost).ToList());

    private static ConnectionFacts Facts(PingTimes? router = null, PingTimes? internet = null, params NetworkAdapter[] adapters) => new(
        adapters.Length > 0 ? adapters : [WiFi], new Dictionary<IPAddress, PingTimes> { [Router] = router ?? Ping(time: 2) },
        internet ?? Ping(), true, null, new Dictionary<IPAddress, bool> { [Dns] = true }, true, Works, Works, null, false);

    /// <summary>Nothing behind the router answers.</summary>
    private static ConnectionFacts Offline(PingTimes? router = null, params NetworkAdapter[] adapters) =>
        Facts(router, PingTimes.None, adapters) with
        {
            ReachesInternet = false, FindsNames = false, Plain = Silent, Secure = Silent,
            DnsServers = new Dictionary<IPAddress, bool> { [Dns] = false },
        };

    private static List<string> Problems(ConnectionReport report) =>
        report.Parts.SelectMany(p => p.Findings).Where(f => f.Level == SecurityLevel.Problem).Select(f => f.Name).ToList();

    private static SecurityFinding Find(ConnectionReport report, string name) =>
        Assert.Single(report.Parts.SelectMany(p => p.Findings), f => f.Name == name);

    // ─── What the measurements mean ─────────────────────────────────────────

    [Fact]
    public void A_good_connection_has_nothing_but_good_steps()
    {
        var report = ConnectionCheck.Judge(Facts());
        Assert.Equal("The internet works.", report.Summary);
        Assert.All(report.Parts.SelectMany(p => p.Findings), f => Assert.Equal(SecurityLevel.Good, f.Level));
        Assert.Equal("Wi-Fi, signal 80 %, 866 Mbit/s", Find(report, "Wi-Fi").Detail);
    }

    [Fact]
    public void Without_a_network_it_says_so_and_does_not_blame_the_router()
    {
        // The switch of Hyper-V is always connected and leads nowhere.
        var virtualSwitch = new NetworkAdapter("vEthernet (Default Switch)", NetworkKind.Cable, 0, true, false, null, []);
        var report = ConnectionCheck.Judge(Offline(adapters: virtualSwitch));
        Assert.StartsWith("This PC is not connected to a network.", report.Summary);
        Assert.Equal("Network", Assert.Single(report.Parts).Title);
        Assert.Equal(["Connection"], Problems(report));
    }

    [Theory]
    [InlineData(true, (int)ConnectionHelp.NewAddress, "Get a new address")]
    [InlineData(false, (int)ConnectionHelp.None, "set by hand")]
    public void An_adapter_without_an_address_only_gets_a_new_one_if_it_asks_for_it(bool automatic, int help, string advice)
    {
        var report = ConnectionCheck.Judge(Offline(adapters: WiFi with { HasAddress = false, Router = null, IsAutomatic = automatic }));
        Assert.Equal((ConnectionHelp)help, report.Help);
        Assert.Contains(advice, report.Summary);
    }

    [Theory]
    [InlineData(0, "The router answers, but the internet behind it does not.")]
    [InlineData(20, "Neither the router nor the internet answers.")]
    public void Without_internet_the_router_tells_whose_fault_it_is(int lostByRouter, string summary) =>
        Assert.StartsWith(summary, ConnectionCheck.Judge(Offline(Ping(lostByRouter))).Summary);

    [Fact]
    public void A_sign_in_page_is_recognized()
    {
        var report = ConnectionCheck.Judge(Offline() with { FindsNames = true, Plain = new(WebAnswer.OtherPage) });
        Assert.Equal(ConnectionHelp.SignIn, report.Help);
        Assert.Contains("sign in", report.Summary);
    }

    [Fact]
    public void A_filter_that_answers_for_the_test_page_is_no_sign_in_page()
    {
        var report = ConnectionCheck.Judge(Facts() with { Plain = new(WebAnswer.OtherPage) });
        Assert.Equal((ConnectionHelp.None, "The internet works."), (report.Help, report.Summary));
        Assert.Empty(Problems(report));
    }

    [Fact]
    public void A_DNS_server_that_does_not_answer_is_the_reason_if_the_internet_can_be_reached()
    {
        var report = ConnectionCheck.Judge(Offline() with { ReachesInternet = true, Internet = Ping() });
        Assert.Contains("DNS Servers", report.Summary);
        Assert.Equal(SecurityLevel.Problem, Find(report, Dns.ToString()).Level);
    }

    [Fact]
    public void One_silent_DNS_server_is_only_a_note_as_long_as_websites_open()
    {
        var other = IPAddress.Parse("9.9.9.9");
        var report = ConnectionCheck.Judge(Facts() with { DnsServers = new Dictionary<IPAddress, bool> { [Dns] = false, [other] = true } });
        Assert.Empty(Problems(report));
        Assert.Contains("slowly", Find(report, Dns.ToString()).Detail);
    }

    [Fact]
    public void A_proxy_is_the_reason_if_websites_open_without_it()
    {
        // The error page of the proxy must not look like a sign-in page.
        var report = ConnectionCheck.Judge(Facts() with
        {
            Secure = Silent, Plain = new(WebAnswer.OtherPage), Proxy = "127.0.0.1:8080", WorksWithoutProxy = true,
        });
        Assert.StartsWith("The proxy server 127.0.0.1:8080 is the reason", report.Summary);
        Assert.Contains("Proxy server", Problems(report));
    }

    [Fact]
    public void A_company_that_only_lets_the_proxy_out_has_no_problem()
    {
        var report = ConnectionCheck.Judge(Offline() with { Plain = Works, Secure = Works, Proxy = "proxy:8080" });
        Assert.Equal("The internet works.", report.Summary);
        Assert.Empty(Problems(report));
    }

    [Theory]
    [InlineData(3, true, "2 days")]
    [InlineData(0, false, null)]
    public void A_wrong_clock_explains_certificates_that_are_not_trusted(int days, bool isClock, string? shown)
    {
        var report = ConnectionCheck.Judge(Facts() with
        {
            Secure = new(WebAnswer.NotSecure), Plain = new(WebAnswer.Works, TimeSpan.FromDays(-days) + TimeSpan.FromMinutes(1)),
        });
        Assert.Equal(isClock, report.Summary.StartsWith("The clock", StringComparison.Ordinal));
        Assert.Equal(isClock ? ["Secure websites", "Clock"] : ["Secure websites"], Problems(report));
        if (shown is not null)
        {
            Assert.StartsWith($"{shown} behind", Find(report, "Clock").Detail);
        }
    }

    [Fact]
    public void Secure_websites_that_are_blocked_are_not_called_working()
    {
        var report = ConnectionCheck.Judge(Facts() with { Secure = Silent, ReachesInternet = false });
        Assert.Contains("firewall", report.Summary);
        Assert.Contains("Secure websites", Problems(report));
    }

    [Theory]
    [InlineData(5, 5, "between this PC and the router", "192.168.1.1")]
    [InlineData(0, 5, "behind the router", "Connection")]
    public void Lost_data_is_blamed_on_the_first_step_that_loses_it(int router, int internet, string summary, string problem)
    {
        var report = ConnectionCheck.Judge(Facts(Ping(router), Ping(internet)));
        Assert.Contains(summary, report.Summary);
        Assert.Contains(problem, Problems(report));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(20)]
    public void A_router_that_ignores_pings_but_passes_everything_on_is_fine(int lost)
    {
        var report = ConnectionCheck.Judge(Facts(Ping(lost)));
        Assert.Equal("The internet works.", report.Summary);
        Assert.Empty(Problems(report));
    }

    [Fact]
    public void A_network_that_blocks_pings_is_fine() =>
        Assert.Empty(Problems(ConnectionCheck.Judge(Facts(Ping(20), Ping(20)))));

    [Fact]
    public void A_VPN_is_named_as_a_possible_reason()
    {
        Assert.StartsWith("Disconnect the VPN first", ConnectionCheck.Judge(Offline(null, WiFi, Vpn)).Summary);
        Assert.Equal(SecurityLevel.Note, Find(ConnectionCheck.Judge(Facts(null, null, WiFi, Vpn)), "Work").Level);
    }

    [Theory]
    [InlineData(100_000_000, (int)SecurityLevel.Note)]
    [InlineData(1_000_000_000, (int)SecurityLevel.Good)]
    public void A_cable_that_is_slower_than_usual_is_named(long speed, int level)
    {
        var report = ConnectionCheck.Judge(Facts(null, null, WiFi with { Name = "Ethernet", Kind = NetworkKind.Cable, Speed = speed, Signal = null }));
        Assert.Equal((SecurityLevel)level, Find(report, "Ethernet").Level);
    }

    [Fact]
    public void A_weak_signal_and_broken_IPv6_are_notes()
    {
        var report = ConnectionCheck.Judge(Facts(null, null, WiFi with { Signal = 20 }) with { ReachesIpv6 = false });
        Assert.Equal((SecurityLevel.Note, SecurityLevel.Note), (Find(report, "Wi-Fi").Level, Find(report, "IPv6").Level));
        Assert.Empty(Problems(report));
    }

    [Fact]
    public void The_copied_text_marks_the_problems()
    {
        var text = ConnectionCheck.ToText(ConnectionCheck.Judge(Offline()), new DateTime(2027, 1, 2, 8, 30, 0));
        Assert.StartsWith("Connection Check of KASPAR, 2027-01-02 08:30", text);
        Assert.Contains("! 192.168.1.2: Does not answer", text);
        Assert.Contains("  192.168.1.1: Answers in 2 ms", text);
    }

    [Theory]
    [InlineData(2_500_000_000, "2.5 Gbit/s")]
    [InlineData(1_000_000_000, "1 Gbit/s")]
    [InlineData(144_400_000, "144 Mbit/s")]
    public void Speeds_are_shown_like_on_the_box(long bits, string expected) => Assert.Equal(expected, ConnectionCheck.FormatSpeed(bits));

    // ─── Measuring ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("192.168.1.5", true)]
    [InlineData("169.254.10.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("2001:db8::5", true)]
    [InlineData("fe80::1", false)]
    public void Addresses_a_PC_gives_itself_do_not_count(string address, bool expected) =>
        Assert.Equal(expected, ConnectionFacts.IsFromNetwork(IPAddress.Parse(address)));

    [Theory]
    [InlineData(NetworkInterfaceType.Ethernet, "Intel(R) Ethernet Controller I225-V", false)]
    [InlineData(NetworkInterfaceType.Ethernet, "TAP-Windows Adapter V9", true)]
    [InlineData((NetworkInterfaceType)53, "WireGuard Tunnel", true)]
    [InlineData(NetworkInterfaceType.Ppp, "Work", true)]
    public void VPNs_are_told_apart(NetworkInterfaceType type, string description, bool expected) =>
        Assert.Equal(expected, ConnectionFacts.IsVpn(type, description));

    [Theory]
    [InlineData("200 OK", "hello", (int)WebAnswer.Works)]
    [InlineData("200 OK", "<html>Welcome to the hotel</html>", (int)WebAnswer.OtherPage)]
    [InlineData("302 Found", "", (int)WebAnswer.OtherPage)]
    [InlineData("511 Network Authentication Required", "", (int)WebAnswer.OtherPage)]
    [InlineData("502 Bad Gateway", "hello", (int)WebAnswer.None)]
    public async Task The_answer_of_a_website_is_understood(string status, string body, int expected)
    {
        var (site, server) = Serve($"HTTP/1.1 {status}\r\nDate: {DateTime.UtcNow.AddHours(3):R}\r\nAge: 60\r\n"
            + $"Location: /login\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
        var reply = await ConnectionFacts.AskAsync(site, "hello", useProxy: false, TimeSpan.FromSeconds(10));
        await server;
        Assert.Equal((WebAnswer)expected, reply.Answer);
        Assert.InRange(reply.ClockOff!.Value.TotalMinutes, -182, -180);
    }

    [Fact]
    public async Task A_website_that_is_silent_once_still_works()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var site = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
            var asked = ConnectionFacts.AskTwiceAsync(site, site, "hello", useProxy: false, TimeSpan.FromSeconds(10));
            (await listener.AcceptTcpClientAsync()).Dispose();
            using (var second = await listener.AcceptTcpClientAsync())
            {
                var stream = second.GetStream();
                Assert.True(await stream.ReadAsync(new byte[4096]) > 0);
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello"));
                Assert.Equal(WebAnswer.Works, (await asked).Answer);
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task A_closed_port_is_neither_a_website_nor_reached()
    {
        var port = FreePort();
        var reply = await ConnectionFacts.AskAsync(new($"http://127.0.0.1:{port}/"), "hello", useProxy: false, TimeSpan.FromSeconds(10));
        Assert.Equal(new WebReply(WebAnswer.None), reply);
        Assert.False(await ConnectionFacts.ReachesAnyAsync([new(IPAddress.Loopback, port)]));
    }

    [Fact]
    public async Task One_server_that_can_be_reached_is_enough()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            Assert.True(await ConnectionFacts.ReachesAnyAsync([new(IPAddress.Loopback, FreePort()), (IPEndPoint)listener.LocalEndpoint]));
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>The machine of the workflow has internet, but its network blocks pings.</summary>
    [SystemFact]
    public void The_connection_of_this_PC_works()
    {
        var report = ConnectionCheck.Read();
        var text = ConnectionCheck.ToText(report, DateTime.Now);
        Assert.True(report.Summary.StartsWith("The internet works", StringComparison.Ordinal), text);
        Assert.True(Find(report, "Secure websites").Level == SecurityLevel.Good, text);
        Assert.True(Find(report, "Test page of Windows").Level == SecurityLevel.Good, text);
        Assert.Contains(report.Parts, p => p.Title == "Router");
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>A website that gives one answer.</summary>
    private static (Uri Site, Task Done) Serve(string answer)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return (new($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/"), Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            listener.Stop();
            var stream = client.GetStream();
            _ = await stream.ReadAsync(new byte[4096]);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(answer));
        }));
    }
}
