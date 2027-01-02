using System.Globalization;
using System.Text;

namespace KASPAR.Services.Tweaks;

/// <summary>What the user can do right away, for a button.</summary>
internal enum ConnectionHelp { None, SignIn, NewAddress }

/// <param name="Summary">Where the connection ends and what helps, in one or two sentences.</param>
internal sealed record ConnectionReport(string Summary, ConnectionHelp Help, IReadOnlyList<SecurityPart> Parts);

/// <summary>
/// Follows the way to a website step by step, from the adapter over the router, the internet and the DNS servers to the
/// website, and says at which step it ends. Changes nothing.
/// </summary>
internal static class ConnectionCheck
{
    /// <summary>Opens the sign-in page of the network, or a normal website if there is none. Windows uses the same address.</summary>
    public const string SignInPage = "http://www.msftconnecttest.com/redirect";

    private const int BadLoss = 10, SlowRouter = 30, SlowInternet = 150, WeakSignal = 40;

    /// <summary>The websites accept less than this, and more means that the clock was set wrong.</summary>
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(10);

    /// <summary>Takes up to half a minute.</summary>
    public static ConnectionReport Read() => Judge(ConnectionFacts.MeasureAsync().GetAwaiter().GetResult());

    /// <summary>Asks the router for a new address. True if the adapter has one now.</summary>
    public static bool RenewAddress()
    {
        // The exit code is no help: it is an error if any other adapter has no cable, for example.
        SystemCommand.Run("ipconfig.exe", "/renew", TimeSpan.FromMinutes(2));
        return ConnectionFacts.ReadAdapters().Any(a => a.IsUsable);
    }

    internal static ConnectionReport Judge(ConnectionFacts facts)
    {
        var used = facts.Adapters.Where(a => a.IsUsable && !a.IsVpn).ToList();
        var vpns = facts.Adapters.Where(a => a.IsVpn && a.HasAddress).ToList();
        if (used.Count == 0 && vpns.Count == 0)
        {
            return NotConnected(facts.Adapters.Where(a => !a.IsVpn).ToList());
        }

        // A certificate cannot be imitated, but some filters block the page that Windows asks.
        var works = facts.Secure.Answer == WebAnswer.Works
            || (facts.Plain.Answer == WebAnswer.Works && facts.Secure.Answer == WebAnswer.None && facts.ReachesInternet);
        // What is odd does not matter to the user as long as websites open.
        var failure = works ? SecurityLevel.Note : SecurityLevel.Problem;
        var internetIsBad = facts.Internet.Answers && facts.Internet.LostPercent >= BadLoss;

        var network = used.Select(Describe).ToList();
        network.AddRange(vpns.Select(v => new SecurityFinding(v.Name, SecurityLevel.Note, works
            ? "A VPN or dial-up connection is on, and websites may go through it"
            : "A VPN or dial-up connection is on. Disconnect it and check again, because it may be the reason")));

        var routers = facts.Routers.Select(r => DescribeRouter(r.Key.ToString(), r.Value, facts.Internet, failure)).ToList();
        var routerIsBad = routers.Any(r => r.Level == SecurityLevel.Problem) && works;

        var parts = new SecurityPart[]
        {
            new("Network", network),
            new("Router", routers),
            new("Internet", Internet(facts, works, failure, internetIsBad)),
            new("DNS servers, which find the addresses of websites", Names(facts, works, failure)),
            new("Websites", Websites(facts, works)),
        }.Where(p => p.Findings.Count > 0).ToList();

        var (summary, help) = works
            ? (WorksBut(routerIsBad, internetIsBad, used), ConnectionHelp.None)
            : Reason(facts, vpns.Count > 0);
        return new(summary, help, parts);
    }

    private static ConnectionReport NotConnected(IReadOnlyList<NetworkAdapter> adapters)
    {
        // Programs for virtual machines bring adapters that are always connected and never have a router.
        if (adapters.FirstOrDefault(a => !a.HasAddress && a.Kind != NetworkKind.Other) is not { } waiting)
        {
            return new("This PC is not connected to a network. Plug in the cable, or turn on Wi-Fi and choose a network. "
                + "If there is no Wi-Fi to turn on, Device Problems shows whether its driver is missing.", ConnectionHelp.None,
                [new("Network", [new("Connection", SecurityLevel.Problem, "No adapter is connected to a network with a router")])]);
        }
        var advice = waiting.IsAutomatic
            ? "Get a new address. If that does not help, restart the router."
            : "Its address is set by hand. Set it to automatic in Windows Settings, unless somebody gave you an address.";
        return new($"{waiting.Name} is connected, but got no address from the router. {advice}",
            waiting.IsAutomatic ? ConnectionHelp.NewAddress : ConnectionHelp.None,
            [new("Network", [new(waiting.Name, SecurityLevel.Problem, "Connected, but without an address from the network")])]);
    }

    private static string WorksBut(bool routerIsBad, bool internetIsBad, IReadOnlyList<NetworkAdapter> used) =>
        (routerIsBad, internetIsBad) switch
        {
            (true, _) when used.Any(a => a.Kind == NetworkKind.WiFi) =>
                "The internet works, but data gets lost between this PC and the router. Move closer to the router, or use a cable.",
            (true, _) => "The internet works, but data gets lost between this PC and the router. Try another cable or another port of the router.",
            (_, true) => "The internet works, but data gets lost behind the router. Restart the router. If it stays like this, ask your internet provider.",
            _ => "The internet works.",
        };

    /// <summary>The first step that fails, because the ones behind it cannot work then.</summary>
    private static (string Summary, ConnectionHelp Help) Reason(ConnectionFacts facts, bool hasVpn)
    {
        if (facts.Proxy is { } proxy && facts.WorksWithoutProxy)
        {
            return ($"The proxy server {proxy} is the reason: without it websites open. If you do not need it, turn it off in Security Check.", ConnectionHelp.None);
        }
        if (facts.Plain.Answer == WebAnswer.OtherPage)
        {
            return ("Another page answers instead of the website. This network probably wants you to sign in first, like in a hotel.", ConnectionHelp.SignIn);
        }
        if (facts.Secure.Answer == WebAnswer.NotSecure)
        {
            return (IsClockWrong(facts)
                ? "The clock of this PC is wrong, so websites look unsafe to it. Repair the clock with Fix Problems."
                : "Websites answer, but with a certificate that this PC does not trust. The network, a filter or a virus scanner looks into the connection.",
                ConnectionHelp.None);
        }
        var vpn = hasVpn ? "Disconnect the VPN first and check again. " : "";
        if (!facts.ReachesInternet && facts.Plain.Answer != WebAnswer.Works)
        {
            return (vpn + (facts.Routers.Values.Any(r => r.Answers)
                ? "The router answers, but the internet behind it does not. Restart the router, and the modem if it is a separate device. "
                    + "If that does not help, ask your internet provider."
                : "Neither the router nor the internet answers. Restart the router, and check whether other devices have internet."), ConnectionHelp.None);
        }
        if (!facts.FindsNames)
        {
            return (vpn + "The internet can be reached, but no DNS server finds the addresses of websites. Choose another provider in DNS Servers.", ConnectionHelp.None);
        }
        return (vpn + "The internet can be reached and addresses are found, but websites do not open. A firewall or a security program may block them. "
            + "If not, the network repair in Fix Problems may help.", ConnectionHelp.None);
    }

    // ─── Steps ──────────────────────────────────────────────────────────────

    private static SecurityFinding Describe(NetworkAdapter adapter)
    {
        var text = adapter.Kind switch
        {
            NetworkKind.Cable => "Cable",
            NetworkKind.WiFi => "Wi-Fi",
            NetworkKind.Mobile => "Mobile network",
            _ => "Connected",
        };
        if (adapter.Signal is { } signal)
        {
            text += $", signal {signal} %";
        }
        if (adapter.Speed > 0)
        {
            text += $", {FormatSpeed(adapter.Speed)}";
        }
        if (adapter.Signal < WeakSignal)
        {
            return new(adapter.Name, SecurityLevel.Note, text + ". The signal is weak. Move closer to the router, or use a cable");
        }
        // Nearly every PC and router can do 1000. One broken wire of the cable is enough for this.
        return adapter is { Kind: NetworkKind.Cable, Speed: 10_000_000 or 100_000_000 }
            ? new(adapter.Name, SecurityLevel.Note, text + ". Most PCs can do 1 Gbit/s. A damaged cable or an old port can be the reason")
            : new(adapter.Name, SecurityLevel.Good, text);
    }

    internal static string FormatSpeed(long bits) => bits >= 1_000_000_000
        ? string.Create(CultureInfo.InvariantCulture, $"{bits / 1e9:0.#} Gbit/s")
        : string.Create(CultureInfo.InvariantCulture, $"{bits / 1e6:0} Mbit/s");

    private static SecurityFinding DescribeRouter(string name, PingTimes router, PingTimes internet, SecurityLevel failure)
    {
        if (!router.Answers)
        {
            return new(name, failure, failure == SecurityLevel.Problem
                ? "Does not answer" : "Does not answer to a ping, which is normal for some routers");
        }
        if (router.LostPercent >= BadLoss)
        {
            // Everything to the internet goes through the router. If that is fine, the router is only too busy for pings.
            return internet.Answers && internet.LostPercent < BadLoss
                ? new(name, SecurityLevel.Good, $"{Describe(router)}. It ignores some pings, but passes everything on")
                : new(name, SecurityLevel.Problem, $"{Describe(router)}. Data gets lost on the way to it");
        }
        return router.Usual > SlowRouter
            ? new(name, SecurityLevel.Note, $"{Describe(router)}. That is slow for a device nearby. Wi-Fi may be weak or busy")
            : new(name, SecurityLevel.Good, Describe(router));
    }

    private static string Describe(PingTimes ping) =>
        $"Answers in {(ping.Usual < 1 ? "less than 1" : ping.Usual)} ms" + (ping.LostPercent > 0 ? $", {ping.LostPercent} % lost" : "");

    private static List<SecurityFinding> Internet(ConnectionFacts facts, bool works, SecurityLevel failure, bool isBad)
    {
        var found = new List<SecurityFinding>
        {
            (facts.ReachesInternet, facts.Internet) switch
            {
                (false, { Answers: false }) => new("Connection", failure, works && facts.Proxy is not null
                    ? "Only possible through the proxy server" : "Public servers do not answer"),
                (_, { Answers: false }) => new("Connection", SecurityLevel.Good, "Public servers answer. This network blocks pings, so lost data cannot be measured"),
                (_, var ping) when isBad => new("Connection", SecurityLevel.Problem, $"{Describe(ping)}. Calls and games stutter with that"),
                (_, var ping) when ping.Usual > SlowInternet => new("Connection", SecurityLevel.Note,
                    $"{Describe(ping)}. That is slow, unless it is a satellite or mobile connection. A large download also causes it"),
                (_, var ping) => new("Connection", SecurityLevel.Good, Describe(ping)),
            },
        };
        if (facts.ReachesIpv6 is { } ipv6)
        {
            found.Add(ipv6
                ? new("IPv6", SecurityLevel.Good, "Works")
                : new("IPv6", SecurityLevel.Note, "The network offers it, but it does not work. Websites can open slowly because of that. Restart the router"));
        }
        return found;
    }

    private static List<SecurityFinding> Names(ConnectionFacts facts, bool works, SecurityLevel failure)
    {
        var anyAnswers = facts.DnsServers.Values.Contains(true);
        var found = facts.DnsServers.Select(s => s.Value
            ? new SecurityFinding(s.Key.ToString(), SecurityLevel.Good, "Answers")
            : new SecurityFinding(s.Key.ToString(), failure, works && anyAnswers
                ? "Does not answer. Windows then asks another one, which can make websites open slowly"
                // Windows may ask it in encrypted form, which KASPAR does not try.
                : works ? "Does not answer to KASPAR, but Windows finds the websites" : "Does not answer")).ToList();
        if (!facts.FindsNames)
        {
            found.Add(new("Names", failure, works && facts.Proxy is not null
                ? "Windows finds no addresses itself, the proxy server does it" : "Windows does not find the address of www.microsoft.com"));
        }
        return found;
    }

    private static List<SecurityFinding> Websites(ConnectionFacts facts, bool works)
    {
        var found = new List<SecurityFinding>();
        if (facts.Proxy is { } proxy)
        {
            found.Add(new("Proxy server", facts.WorksWithoutProxy ? SecurityLevel.Problem : SecurityLevel.Note,
                facts.WorksWithoutProxy ? $"Websites go through {proxy} and do not open, but without it they do" : $"Websites go through {proxy}"));
        }
        found.Add(facts.Secure.Answer switch
        {
            WebAnswer.Works => new("Secure websites", SecurityLevel.Good, "Open"),
            WebAnswer.NotSecure => new("Secure websites", SecurityLevel.Problem, "The certificate is not trusted"),
            _ => new("Secure websites", works ? SecurityLevel.Note : SecurityLevel.Problem, "www.microsoft.com and login.microsoftonline.com do not open"),
        });
        // Only a few old websites still need it, so it does not matter if secure ones open.
        found.Add(facts.Plain.Answer switch
        {
            WebAnswer.Works => new("Test page of Windows", SecurityLevel.Good, "Opens"),
            WebAnswer.OtherPage => new("Test page of Windows", works ? SecurityLevel.Note : SecurityLevel.Problem, "Another page answers instead of it"),
            _ => new("Test page of Windows", works ? SecurityLevel.Note : SecurityLevel.Problem,
                "Does not open" + (works ? ". A filter may block it, and Windows may then say that there is no internet" : "")),
        });
        if (IsClockWrong(facts))
        {
            var off = (facts.Secure.ClockOff ?? facts.Plain.ClockOff)!.Value;
            found.Add(new("Clock", works ? SecurityLevel.Note : SecurityLevel.Problem,
                $"{Describe(off.Duration())} {(off > TimeSpan.Zero ? "ahead" : "behind")}. Fix Problems can repair it"));
        }
        return found;
    }

    private static bool IsClockWrong(ConnectionFacts facts) =>
        (facts.Secure.ClockOff ?? facts.Plain.ClockOff)?.Duration() > ClockTolerance;

    private static string Describe(TimeSpan time) => time switch
    {
        { TotalDays: >= 2 } => $"{(long)time.TotalDays} days",
        { TotalHours: >= 2 } => $"{(int)time.TotalHours} hours",
        _ => $"{(int)time.TotalMinutes} minutes",
    };

    /// <summary>For a helper. The addresses in it are the ones of the own network.</summary>
    internal static string ToText(ConnectionReport report, DateTime now) => ToText("Connection Check", report.Summary, report.Parts, now);

    internal static string ToText(string tool, string summary, IReadOnlyList<SecurityPart> parts, DateTime now)
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"{tool} of KASPAR, {now:yyyy-MM-dd HH:mm}").AppendLine(summary);
        foreach (var part in parts)
        {
            text.AppendLine().AppendLine(part.Title);
            foreach (var finding in part.Findings)
            {
                text.AppendLine($"{(finding.Level == SecurityLevel.Problem ? "! " : "  ")}{finding.Name}: {finding.Detail}");
            }
        }
        return text.ToString();
    }
}
