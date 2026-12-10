using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WebPush;

/// <summary>Browser Web Push (PWA) for calendar/budget notifications.</summary>
public sealed class WebPushService : IDisposable
{
    private readonly DatabaseService _db;
    private readonly Func<string, IPAddress[]>? _dnsResolver;
    private readonly HttpClient _httpClient;
    private readonly WebPushClient _webPushClient;
    private readonly VapidDetails? _vapidOverride;

    internal SocketsHttpHandler? TransportHandler { get; }

    public WebPushService(DatabaseService db) : this(db, dnsResolver: null)
    {
    }

    internal WebPushService(DatabaseService db, Func<string, IPAddress[]>? dnsResolver)
        : this(
            db,
            WrapSyncResolver(dnsResolver),
            socketConnector: null,
            httpMessageHandler: null,
            vapidOverride: null,
            syncDnsResolver: dnsResolver)
    {
    }

    internal WebPushService(
        DatabaseService db,
        Func<string, CancellationToken, ValueTask<IPAddress[]>>? asyncDnsResolver,
        Func<IPAddress, int, CancellationToken, ValueTask<Stream>>? socketConnector = null,
        HttpMessageHandler? httpMessageHandler = null,
        VapidDetails? vapidOverride = null)
        : this(
            db,
            asyncDnsResolver,
            socketConnector,
            httpMessageHandler,
            vapidOverride,
            syncDnsResolver: asyncDnsResolver is null
                ? null
                : host => asyncDnsResolver(host, CancellationToken.None).AsTask().GetAwaiter().GetResult())
    {
    }

    private WebPushService(
        DatabaseService db,
        Func<string, CancellationToken, ValueTask<IPAddress[]>>? asyncDnsResolver,
        Func<IPAddress, int, CancellationToken, ValueTask<Stream>>? socketConnector,
        HttpMessageHandler? httpMessageHandler,
        VapidDetails? vapidOverride,
        Func<string, IPAddress[]>? syncDnsResolver)
    {
        _db = db;
        _dnsResolver = syncDnsResolver;
        _vapidOverride = vapidOverride;

        HttpMessageHandler handler;
        if (httpMessageHandler is null)
        {
            var socketsHandler = CreateSocketsHttpHandler(asyncDnsResolver, socketConnector);
            TransportHandler = socketsHandler;
            handler = socketsHandler;
        }
        else
        {
            handler = httpMessageHandler;
        }

        _httpClient = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        _webPushClient = new WebPushClient(_httpClient);
    }

    public void Dispose()
    {
        _webPushClient.Dispose();
        _httpClient.Dispose();
    }

    public static string? ReadPublicKey() =>
        Environment.GetEnvironmentVariable("HOMEBOT_VAPID_PUBLIC_KEY")?.Trim();

    public static string? ReadPrivateKey() =>
        Environment.GetEnvironmentVariable("HOMEBOT_VAPID_PRIVATE_KEY")?.Trim();

    public static string ReadSubject()
    {
        var raw = Environment.GetEnvironmentVariable("HOMEBOT_VAPID_SUBJECT")?.Trim();
        return string.IsNullOrEmpty(raw) ? "mailto:homebot@localhost" : raw;
    }

    public bool IsConfigured() =>
        !string.IsNullOrEmpty(ReadPublicKey()) && !string.IsNullOrEmpty(ReadPrivateKey());

    public object GetPublicConfig() =>
        new { configured = IsConfigured(), publicKey = ReadPublicKey() };

    public void SaveSubscription(ulong discordUserId, PushSubscriptionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Endpoint))
            throw new ArgumentException("endpoint required.");
        if (request.Keys is null || string.IsNullOrWhiteSpace(request.Keys.P256dh) || string.IsNullOrWhiteSpace(request.Keys.Auth))
            throw new ArgumentException("keys.p256dh and keys.auth required.");
        ValidatePushEndpoint(request.Endpoint, _dnsResolver);

        using var conn = _db.GetConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO PushSubscriptions (DiscordUserId, Endpoint, P256dh, Auth)
            VALUES ($d, $e, $p, $a)
            ON CONFLICT(Endpoint) DO UPDATE SET
                DiscordUserId = $d, P256dh = $p, Auth = $a";
        cmd.Parameters.AddWithValue("$d", discordUserId.ToString());
        cmd.Parameters.AddWithValue("$e", request.Endpoint.Trim());
        cmd.Parameters.AddWithValue("$p", request.Keys.P256dh.Trim());
        cmd.Parameters.AddWithValue("$a", request.Keys.Auth.Trim());
        cmd.ExecuteNonQuery();
    }

    public void RemoveSubscription(ulong discordUserId, string endpoint)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM PushSubscriptions WHERE DiscordUserId = $d AND Endpoint = $e";
        cmd.Parameters.AddWithValue("$d", discordUserId.ToString());
        cmd.Parameters.AddWithValue("$e", endpoint.Trim());
        cmd.ExecuteNonQuery();
    }

    public async Task TryNotifyUserAsync(ulong discordUserId, string title, string body, string? url = null)
    {
        var vapid = ResolveVapidDetails();
        if (vapid is null)
            return;

        var payload = JsonSerializer.Serialize(new { title, body, url = url ?? "/" });

        foreach (var row in ListSubscriptions(discordUserId))
        {
            try
            {
                ValidatePushEndpointUrl(row.Endpoint);
                var sub = new PushSubscription(row.Endpoint.Trim(), row.P256dh, row.Auth);
                await _webPushClient.SendNotificationAsync(sub, payload, vapid);
            }
            catch (ArgumentException ex)
            {
                Console.WriteLine($"[HomeBot Push] Skipping invalid endpoint: {ex.Message}");
            }
            catch (WebPushException ex) when (ex.StatusCode is HttpStatusCode.Gone or HttpStatusCode.NotFound)
            {
                DeleteByEndpoint(row.Endpoint);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[HomeBot Push] Send failed: {ex.Message}");
            }
        }
    }

    private VapidDetails? ResolveVapidDetails()
    {
        if (_vapidOverride is not null)
            return _vapidOverride;
        if (!IsConfigured())
            return null;
        return new VapidDetails(ReadSubject(), ReadPublicKey()!, ReadPrivateKey()!);
    }

    private static Func<string, CancellationToken, ValueTask<IPAddress[]>>? WrapSyncResolver(
        Func<string, IPAddress[]>? dnsResolver)
    {
        if (dnsResolver is null)
            return null;

        return (host, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(dnsResolver(host));
        };
    }

    internal static SocketsHttpHandler CreateSocketsHttpHandler(
        Func<string, CancellationToken, ValueTask<IPAddress[]>>? dnsResolver = null,
        Func<IPAddress, int, CancellationToken, ValueTask<Stream>>? socketConnector = null)
    {
        var resolveAsync = dnsResolver ?? DefaultResolveHostAsync;
        var connectAsync = socketConnector ?? ConnectSocketAsync;

        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            Proxy = null,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = (context, cancellationToken) =>
                ConnectValidatedAsync(context, resolveAsync, connectAsync, cancellationToken),
        };
    }

    private static async ValueTask<IPAddress[]> DefaultResolveHostAsync(string host, CancellationToken cancellationToken) =>
        await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);

    private static async ValueTask<Stream> ConnectValidatedAsync(
        SocketsHttpConnectionContext context,
        Func<string, CancellationToken, ValueTask<IPAddress[]>> resolveAsync,
        Func<IPAddress, int, CancellationToken, ValueTask<Stream>> connectAsync,
        CancellationToken cancellationToken)
    {
        var requestUri = context.InitialRequestMessage?.RequestUri;
        if (requestUri is null || !string.Equals(requestUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new HttpRequestException("Web Push transport only permits HTTPS destinations.");

        if (!string.IsNullOrEmpty(requestUri.UserInfo) || requestUri.Authority.Contains('@'))
            throw new HttpRequestException("Web Push destination must not contain userinfo.");

        var host = NormalizeHost(context.DnsEndPoint.Host);
        if (string.IsNullOrEmpty(host) || IsBlockedHostName(host))
            throw new HttpRequestException("Web Push destination host is not allowed.");

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literalIp))
        {
            if (IsBlockedIpAddress(literalIp))
                throw new HttpRequestException("Web Push destination IP address is not allowed.");
            addresses = [literalIp];
        }
        else
        {
            try
            {
                addresses = await resolveAsync(host, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is SocketException or ArgumentException)
            {
                throw new HttpRequestException("Web Push destination host could not be resolved.", ex);
            }

            if (addresses is null || addresses.Length == 0 || addresses.Any(ip => ip is null || IsBlockedIpAddress(ip)))
                throw new HttpRequestException("Web Push destination resolved to a disallowed IP address.");
        }

        Exception? lastException = null;
        HashSet<IPAddress>? tried = addresses.Length > 1 ? new HashSet<IPAddress>() : null;
        foreach (var candidate in addresses)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targetIp = candidate.IsIPv4MappedToIPv6 ? candidate.MapToIPv4() : candidate;
            if (tried is not null && !tried.Add(targetIp))
                continue;

            try
            {
                return await connectAsync(targetIp, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested)
                    cancellationToken.ThrowIfCancellationRequested();
                lastException = ex;
            }
        }

        throw new HttpRequestException("Unable to connect to Web Push destination.", lastException);
    }

    private static async ValueTask<Stream> ConnectSocketAsync(
        IPAddress ip,
        int port,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.NoDelay = true;
            await socket.ConnectAsync(new IPEndPoint(ip, port), cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static string NormalizeHost(string? host) =>
        (host ?? "").Trim().Trim('[', ']').TrimEnd('.').ToLowerInvariant();

    private static bool IsBlockedHostName(string host) =>
        host is "localhost" or "local" or "internal"
            || host.EndsWith(".localhost", StringComparison.Ordinal)
            || host.EndsWith(".local", StringComparison.Ordinal)
            || host.EndsWith(".internal", StringComparison.Ordinal);

    private static (string Host, IPAddress? LiteralIp) ValidatePushEndpointUrl(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
            throw new ArgumentException("endpoint required.");

        if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri))
            throw new ArgumentException("endpoint must be a valid absolute HTTPS URL.");

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("endpoint must use https.");

        if (!string.IsNullOrEmpty(uri.UserInfo) || uri.Authority.Contains('@'))
            throw new ArgumentException("endpoint must not contain userinfo.");

        var host = NormalizeHost(uri.DnsSafeHost);
        if (string.IsNullOrEmpty(host))
            throw new ArgumentException("endpoint host is required.");

        if (IsBlockedHostName(host))
            throw new ArgumentException("endpoint host is not allowed.");

        if (IPAddress.TryParse(host, out var literalIp))
        {
            if (IsBlockedIpAddress(literalIp))
                throw new ArgumentException("endpoint IP address is not allowed.");
            return (host, literalIp);
        }

        return (host, null);
    }

    internal static void ValidatePushEndpoint(string? endpoint, Func<string, IPAddress[]>? dnsResolver = null)
    {
        var (host, literalIp) = ValidatePushEndpointUrl(endpoint);
        if (literalIp is not null)
            return;

        IPAddress[] addresses;
        try
        {
            addresses = (dnsResolver ?? Dns.GetHostAddresses)(host);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            throw new ArgumentException("endpoint host could not be resolved.", ex);
        }

        if (addresses is null || addresses.Length == 0 || addresses.Any(ip => ip is null || IsBlockedIpAddress(ip)))
            throw new ArgumentException("endpoint resolves to a disallowed IP address.");
    }

    internal static bool IsBlockedIpAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip))
            return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            // Non-globally-routable IPv4 special-purpose ranges (IANA / RFC 6890):
            // 0.0.0.0/8 (this network), 10.0.0.0/8 (RFC 1918), 100.64.0.0/10 (CGNAT),
            // 127.0.0.0/8 (loopback), 169.254.0.0/16 (link-local / metadata),
            // 172.16.0.0/12 (RFC 1918), 192.0.0.0/24 (IETF protocol assignments),
            // 192.0.2.0/24 (TEST-NET-1), 192.88.99.0/24 (deprecated 6to4 relay),
            // 192.168.0.0/16 (RFC 1918), 198.18.0.0/15 (benchmarking),
            // 198.51.100.0/24 (TEST-NET-2), 203.0.113.0/24 (TEST-NET-3),
            // 224.0.0.0/4+ (multicast / reserved / broadcast)
            return b[0] == 0
                || b[0] == 10
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                || b[0] == 127
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 0 && b[2] is 0 or 2)
                || (b[0] == 192 && b[1] == 88 && b[2] == 99)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 198 && b[1] is 18 or 19)
                || (b[0] == 198 && b[1] == 51 && b[2] == 100)
                || (b[0] == 203 && b[1] == 0 && b[2] == 113)
                || b[0] >= 224;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.Equals(IPAddress.IPv6Any)
                || ip.Equals(IPAddress.IPv6None)
                || ip.IsIPv6LinkLocal
                || ip.IsIPv6Multicast
                || ip.IsIPv6SiteLocal
                || ip.ScopeId != 0)
            {
                return true;
            }

            var b = ip.GetAddressBytes();
            // Only IPv6 Global Unicast (2000::/3) is globally routable; everything outside
            // (::/96, ::ffff:0:0:0/96, 64:ff9b::/96, 64:ff9b:1::/48, 100::/64, fc00::/7, etc.) is non-public.
            if ((b[0] & 0xE0) != 0x20)
                return true;

            // Non-public special-purpose prefixes inside 2000::/3 (IANA / RFC 6890 / RFC 9637):
            // 2001:0000::/23 (IETF protocol assignments: Teredo, benchmarking, ORCHID, etc.),
            // 2001:db8::/32 (documentation), 2002::/16 (deprecated 6to4), 3fff::/20 (documentation)
            return (b[0] == 0x20 && b[1] == 0x01 && (b[2] & 0xFE) == 0x00)
                || (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8)
                || (b[0] == 0x20 && b[1] == 0x02)
                || (b[0] == 0x3F && b[1] == 0xFF && (b[2] & 0xF0) == 0x00);
        }

        return true;
    }

    private List<PushSubscriptionRow> ListSubscriptions(ulong discordUserId)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT Endpoint, P256dh, Auth FROM PushSubscriptions WHERE DiscordUserId = $d";
        cmd.Parameters.AddWithValue("$d", discordUserId.ToString());
        using var r = cmd.ExecuteReader();
        var list = new List<PushSubscriptionRow>();
        while (r.Read())
        {
            list.Add(new PushSubscriptionRow
            {
                Endpoint = r.GetString(0),
                P256dh = r.GetString(1),
                Auth = r.GetString(2),
            });
        }

        return list;
    }

    private void DeleteByEndpoint(string endpoint)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM PushSubscriptions WHERE Endpoint = $e";
        cmd.Parameters.AddWithValue("$e", endpoint);
        cmd.ExecuteNonQuery();
    }

    private sealed class PushSubscriptionRow
    {
        public string Endpoint { get; set; } = "";
        public string P256dh { get; set; } = "";
        public string Auth { get; set; } = "";
    }
}

public sealed class PushSubscriptionRequest
{
    public string Endpoint { get; set; } = "";
    public PushSubscriptionKeys? Keys { get; set; }
}

public sealed class PushSubscriptionKeys
{
    public string P256dh { get; set; } = "";
    public string Auth { get; set; } = "";
}
