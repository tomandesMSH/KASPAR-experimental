using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;

namespace KASPAR.Services.Tweaks;

internal enum NetworkKind { Cable, WiFi, Mobile, Other }

/// <summary>A network adapter that is connected to something.</summary>
/// <param name="Name">As in Windows, for example "Wi-Fi".</param>
/// <param name="Speed">In bits per second, or 0 if it does not tell.</param>
/// <param name="HasAddress">One that a network gave it. Without, Windows makes one up that leads nowhere.</param>
/// <param name="Router">The way out of the network, or null if there is none.</param>
/// <param name="Signal">Of Wi-Fi in percent, or null if Windows does not tell.</param>
internal sealed record NetworkAdapter(
    string Name, NetworkKind Kind, long Speed, bool HasAddress, bool IsAutomatic, IPAddress? Router,
    IReadOnlyList<IPAddress> DnsServers, bool IsVpn = false, int? Signal = null)
{
    public bool IsUsable => HasAddress && Router is not null;
}

/// <summary>The answers to a row of pings.</summary>
internal sealed record PingTimes(int Sent, IReadOnlyList<long> Times)
{
    public static PingTimes None { get; } = new(0, []);

    public bool Answers => Times.Count > 0;
    public int LostPercent => Sent == 0 ? 0 : (Sent - Times.Count) * 100 / Sent;
    /// <summary>The one in the middle, because a single slow answer says nothing.</summary>
    public long Usual => Times.Count == 0 ? 0 : Times.Order().ElementAt(Times.Count / 2);
}

internal enum WebAnswer
{
    None,
    Works,
    /// <summary>Something else than the website answered, such as the sign-in page of a hotel.</summary>
    OtherPage,
    /// <summary>The certificate was refused.</summary>
    NotSecure,
}

/// <param name="ClockOff">How far the clock of this PC is ahead of the one of the website.</param>
internal sealed record WebReply(WebAnswer Answer, TimeSpan? ClockOff = null);

/// <summary>What was measured. <see cref="ConnectionCheck"/> says what it means.</summary>
/// <param name="Routers">By the address of the router.</param>
/// <param name="ReachesIpv6">Null if the network has no IPv6.</param>
/// <param name="DnsServers">Whether each one answers.</param>
/// <param name="FindsNames">Whether Windows finds the address of a website.</param>
/// <param name="Proxy">The proxy that Windows uses for websites, or null.</param>
/// <param name="WorksWithoutProxy">Only tried if it does not work with the proxy.</param>
internal sealed record ConnectionFacts(
    IReadOnlyList<NetworkAdapter> Adapters, IReadOnlyDictionary<IPAddress, PingTimes> Routers, PingTimes Internet,
    bool ReachesInternet, bool? ReachesIpv6, IReadOnlyDictionary<IPAddress, bool> DnsServers, bool FindsNames,
    WebReply Plain, WebReply Secure, string? Proxy, bool WorksWithoutProxy)
{
    /// <summary>Where Windows itself looks whether there is internet.</summary>
    private static readonly Uri PlainSite = new("http://www.msftconnecttest.com/connecttest.txt");
    private const string PlainText = "Microsoft Connect Test";
    private static readonly Uri SecureSite = new("https://www.microsoft.com/");
    /// <summary>The first one protects itself from programs and sometimes lets them wait forever.</summary>
    private static readonly Uri OtherSecureSite = new("https://login.microsoftonline.com/");

    /// <summary>Public DNS servers, because their addresses never change. They also answer at the port of websites.</summary>
    private static readonly IPAddress[] Ipv4 = [IPAddress.Parse("1.1.1.1"), IPAddress.Parse("9.9.9.9"), IPAddress.Parse("8.8.8.8")];
    private static readonly IPAddress[] Ipv6 = [IPAddress.Parse("2606:4700:4700::1111"), IPAddress.Parse("2620:fe::fe"), IPAddress.Parse("2001:4860:4860::8888")];

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(8);

    /// <summary>Takes up to half a minute. Changes nothing.</summary>
    public static async Task<ConnectionFacts> MeasureAsync()
    {
        var adapters = ReadAdapters();
        var used = adapters.Where(a => a.IsUsable).ToList();
        if (used.Count == 0 && !adapters.Any(a => a.IsVpn))
        {
            // Nothing can answer, and waiting for it would only take time.
            return new(adapters, new Dictionary<IPAddress, PingTimes>(), PingTimes.None, false, null,
                new Dictionary<IPAddress, bool>(), false, new(WebAnswer.None), new(WebAnswer.None), null, false);
        }

        var routers = used.Select(a => a.Router!).Distinct().ToDictionary(r => r, r => PingAsync(r));
        var internet = Task.WhenAll(Ipv4.Take(2).Select(a => PingAsync(a)));
        var reaches = ReachesAnyAsync(Ipv4.Select(a => new IPEndPoint(a, 443)));
        var hasIpv6 = NetworkInterface.GetAllNetworkInterfaces().Any(HasIpv6);
        var reachesIpv6 = hasIpv6 ? ReachesAnyAsync(Ipv6.Select(a => new IPEndPoint(a, 443))) : Task.FromResult(false);
        var servers = adapters.SelectMany(a => a.DnsServers).Distinct().ToDictionary(s => s, AnswersAsync);
        var names = FindsAsync(SecureSite.Host);
        var plain = AskTwiceAsync(PlainSite, PlainSite, PlainText, useProxy: true, Patience);
        var secure = AskTwiceAsync(SecureSite, OtherSecureSite, null, useProxy: true, Patience);
        var proxy = FindProxy(SecureSite);

        await Task.WhenAll(routers.Values.Cast<Task>().Concat(servers.Values).Concat([internet, reaches, reachesIpv6, names, plain, secure]))
            .ConfigureAwait(false);
        var withoutProxy = proxy is not null && secure.Result.Answer != WebAnswer.Works
            && (await AskTwiceAsync(SecureSite, OtherSecureSite, null, useProxy: false, Patience).ConfigureAwait(false)).Answer == WebAnswer.Works;
        return new(adapters, routers.ToDictionary(r => r.Key, r => r.Value.Result),
            // Some networks let only one of them through.
            internet.Result.MaxBy(p => p.Times.Count)!,
            reaches.Result, hasIpv6 ? reachesIpv6.Result : null, servers.ToDictionary(s => s.Key, s => s.Value.Result), names.Result,
            plain.Result, secure.Result, proxy, withoutProxy);
    }

    // ─── Adapters ───────────────────────────────────────────────────────────

    public static IReadOnlyList<NetworkAdapter> ReadAdapters() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
            && !IsPseudo(n.Description))
        .Select(Read)
        .ToList();

    private static NetworkAdapter Read(NetworkInterface adapter)
    {
        var properties = adapter.GetIPProperties();
        var kind = adapter.NetworkInterfaceType switch
        {
            NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet => NetworkKind.Cable,
            NetworkInterfaceType.Wireless80211 => NetworkKind.WiFi,
            NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 => NetworkKind.Mobile,
            _ => NetworkKind.Other,
        };
        var isVpn = IsVpn(adapter.NetworkInterfaceType, adapter.Description);
        return new(adapter.Name, kind, Math.Max(adapter.Speed, 0),
            properties.UnicastAddresses.Any(a => IsFromNetwork(a.Address)), IsAutomatic(properties),
            properties.GatewayAddresses.Select(g => g.Address).Where(IsRouter).OrderBy(a => a.AddressFamily).FirstOrDefault(),
            properties.DnsAddresses.Where(a => !a.IsIPv6SiteLocal).ToList(), // Windows lists made-up ones if there are none
            isVpn, kind == NetworkKind.WiFi && Guid.TryParse(adapter.Id, out var id) ? SignalOf(id) : null);
    }

    private static bool HasIpv6(NetworkInterface adapter) => adapter.OperationalStatus == OperationalStatus.Up
        && !IsPseudo(adapter.Description) && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback
        && adapter.GetIPProperties() is var properties
        && properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetworkV6 && IsRouter(g.Address))
        // 2000::/3, all addresses of the internet so far. The others only work at home.
        && properties.UnicastAddresses.Any(a => a.Address.AddressFamily == AddressFamily.InterNetworkV6
            && (a.Address.GetAddressBytes()[0] & 0xE0) == 0x20);

    /// <summary>Parts of Windows that are always there and say nothing about the connection.</summary>
    private static bool IsPseudo(string description) =>
        new[] { "Teredo", "ISATAP", "6to4" }.Any(n => description.Contains(n, StringComparison.OrdinalIgnoreCase));

    internal static bool IsVpn(NetworkInterfaceType type, string description) =>
        type is NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel or (NetworkInterfaceType)53 // IF_TYPE_PROP_VIRTUAL
        || new[] { "TAP-", "WireGuard", "Wintun", "VPN" }.Any(n => description.Contains(n, StringComparison.OrdinalIgnoreCase));

    /// <summary>False for 169.254.x.x and fe80::, which a PC gives itself.</summary>
    internal static bool IsFromNetwork(IPAddress address) => address.AddressFamily == AddressFamily.InterNetwork
        ? address.GetAddressBytes() is not [169, 254, ..] and not [0, ..] && !IPAddress.IsLoopback(address)
        : !address.IsIPv6LinkLocal && !IPAddress.IsLoopback(address);

    private static bool IsRouter(IPAddress address) => !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any);

    private static bool IsAutomatic(IPInterfaceProperties properties)
    {
        try
        {
            return properties.GetIPv4Properties()?.IsDhcpEnabled == true;
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            return false; // has no IPv4
        }
    }

    // ─── Questions to the network ───────────────────────────────────────────

    /// <summary>Spread over some seconds, because a bad connection fails now and then and not all the time.</summary>
    internal static async Task<PingTimes> PingAsync(IPAddress address, int count = 20, int pause = 200)
    {
        var pings = new List<Task<long?>>();
        for (var i = 0; i < count; i++)
        {
            pings.Add(OnceAsync());
            await Task.Delay(pause).ConfigureAwait(false);
        }
        var times = await Task.WhenAll(pings).ConfigureAwait(false);
        return new(count, times.OfType<long>().ToList());

        async Task<long?> OnceAsync()
        {
            try
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync(address, 1500).ConfigureAwait(false);
                return reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
            }
            catch (Exception ex) when (ex is PingException or SocketException or PlatformNotSupportedException)
            {
                return null;
            }
        }
    }

    internal static async Task<bool> ReachesAnyAsync(IEnumerable<IPEndPoint> servers)
    {
        var open = await Task.WhenAll(servers.Select(async server =>
        {
            try
            {
                using var socket = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                await socket.ConnectAsync(server, stop.Token).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                return false;
            }
        })).ConfigureAwait(false);
        return open.Contains(true);
    }

    /// <summary>Asks twice, because a single question can get lost.</summary>
    private static async Task<bool> AnswersAsync(IPAddress server)
    {
        var endpoint = new IPEndPoint(server, 53);
        var patience = TimeSpan.FromSeconds(3);
        return await DnsProbe.AskAsync(endpoint, patience).ConfigureAwait(false) is not null
            || await DnsProbe.AskAsync(endpoint, patience).ConfigureAwait(false) is not null;
    }

    private static async Task<bool> FindsAsync(string name)
    {
        try
        {
            var found = await Dns.GetHostAddressesAsync(name).WaitAsync(Patience).ConfigureAwait(false);
            // A filter that blocks a name answers with 0.0.0.0.
            return found.Any(a => IsRouter(a) && !IPAddress.IsLoopback(a));
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException)
        {
            return false;
        }
    }

    private static string? FindProxy(Uri site)
    {
        try
        {
            return HttpClient.DefaultProxy.GetProxy(site) is { } proxy && proxy != site ? proxy.Authority : null;
        }
        catch (Exception)
        {
            return null; // the script that decides about it cannot be read
        }
    }

    /// <summary>One silent answer does not mean that websites are blocked. The site may only be busy, so the other one is asked too.</summary>
    internal static async Task<WebReply> AskTwiceAsync(Uri site, Uri other, string? expected, bool useProxy, TimeSpan patience) =>
        await AskAsync(site, expected, useProxy, patience).ConfigureAwait(false) is { Answer: not WebAnswer.None } reply
            ? reply
            : await AskAsync(other, expected, useProxy, patience).ConfigureAwait(false);

    /// <param name="expected">What the site says, or null if every answer with its certificate is fine.</param>
    internal static async Task<WebReply> AskAsync(Uri site, string? expected, bool useProxy, TimeSpan patience)
    {
        using var handler = new SocketsHttpHandler { UseProxy = useProxy, AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = patience, MaxResponseContentBufferSize = 1024 * 1024 };
        using var request = new HttpRequestMessage(expected is null ? HttpMethod.Head : HttpMethod.Get, site);
        request.Headers.CacheControl = new() { NoCache = true };
        request.Headers.UserAgent.Add(new("KASPAR", null)); // some websites refuse programs that do not say their name
        try
        {
            using var reply = await client.SendAsync(request).ConfigureAwait(false);
            // Something on the way may have kept the answer for a while.
            var clockOff = DateTimeOffset.UtcNow - (reply.Headers.Date + (reply.Headers.Age ?? TimeSpan.Zero));
            if (expected is null)
            {
                return new(WebAnswer.Works, clockOff);
            }
            var code = (int)reply.StatusCode;
            if (code is not ((>= 200 and < 400) or 511)) // 511 is made for networks that want a sign-in
            {
                return new(WebAnswer.None, clockOff);
            }
            var text = code == 200 ? await reply.Content.ReadAsStringAsync().ConfigureAwait(false) : "";
            return new(text.Trim() == expected ? WebAnswer.Works : WebAnswer.OtherPage, clockOff);
        }
        catch (HttpRequestException ex) when (ex.InnerException is AuthenticationException)
        {
            return new(WebAnswer.NotSecure);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
        {
            return new(WebAnswer.None);
        }
    }

    // ─── Wi-Fi ──────────────────────────────────────────────────────────────

    /// <summary>In percent. Newer versions of Windows only tell it if location access is on.</summary>
    private static int? SignalOf(Guid adapter)
    {
        // WLAN_CONNECTION_ATTRIBUTES: state and mode, the profile name with 256 characters, then
        // WLAN_ASSOCIATION_ATTRIBUTES: the network name (36), type (4), address (6 and 2 empty), kind (4), index (4), signal.
        const int signalOffset = 8 + 512 + 36 + 4 + 8 + 4 + 4;
        const int currentConnection = 7; // wlan_intf_opcode_current_connection
        try
        {
            if (WlanOpenHandle(2, 0, out _, out var client) != 0)
            {
                return null;
            }
            try
            {
                if (WlanQueryInterface(client, adapter, currentConnection, 0, out var size, out var data, 0) != 0)
                {
                    return null;
                }
                try
                {
                    return size >= signalOffset + 4 && Marshal.ReadInt32(data, signalOffset) is >= 0 and <= 100 and var signal
                        ? signal : null;
                }
                finally
                {
                    WlanFreeMemory(data);
                }
            }
            finally
            {
                WlanCloseHandle(client, 0);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null; // Windows Server without the part for Wi-Fi
        }
    }

    [DllImport("wlanapi.dll")]
    private static extern uint WlanOpenHandle(uint version, nint reserved, out uint negotiated, out nint client);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanQueryInterface(
        nint client, in Guid adapter, int what, nint reserved, out int size, out nint data, nint type);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(nint memory);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanCloseHandle(nint client, nint reserved);
}
