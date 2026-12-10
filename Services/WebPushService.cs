using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WebPush;

/// <summary>Browser Web Push (PWA) for calendar/budget notifications.</summary>
public sealed class WebPushService
{
    private readonly DatabaseService _db;
    private readonly Func<string, IPAddress[]>? _dnsResolver;

    public WebPushService(DatabaseService db) : this(db, null)
    {
    }

    internal WebPushService(DatabaseService db, Func<string, IPAddress[]>? dnsResolver)
    {
        _db = db;
        _dnsResolver = dnsResolver;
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
        if (!IsConfigured())
            return;

        var payload = JsonSerializer.Serialize(new { title, body, url = url ?? "/" });
        var vapid = new VapidDetails(ReadSubject(), ReadPublicKey()!, ReadPrivateKey()!);
        var client = new WebPushClient();

        foreach (var row in ListSubscriptions(discordUserId))
        {
            try
            {
                ValidatePushEndpoint(row.Endpoint, _dnsResolver);
                var sub = new PushSubscription(row.Endpoint, row.P256dh, row.Auth);
                await client.SendNotificationAsync(sub, payload, vapid);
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

    internal static void ValidatePushEndpoint(string? endpoint, Func<string, IPAddress[]>? dnsResolver = null)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
            throw new ArgumentException("endpoint required.");

        if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri))
            throw new ArgumentException("endpoint must be a valid absolute HTTPS URL.");

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("endpoint must use https.");

        if (!string.IsNullOrEmpty(uri.UserInfo) || uri.Authority.Contains('@'))
            throw new ArgumentException("endpoint must not contain userinfo.");

        var host = uri.DnsSafeHost.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(host))
            throw new ArgumentException("endpoint host is required.");

        if (host is "localhost" or "local" or "internal"
            || host.EndsWith(".localhost", StringComparison.Ordinal)
            || host.EndsWith(".local", StringComparison.Ordinal)
            || host.EndsWith(".internal", StringComparison.Ordinal))
        {
            throw new ArgumentException("endpoint host is not allowed.");
        }

        if (IPAddress.TryParse(host, out var literalIp))
        {
            if (IsBlockedIpAddress(literalIp))
                throw new ArgumentException("endpoint IP address is not allowed.");
            return;
        }

        IPAddress[] addresses;
        try
        {
            addresses = (dnsResolver ?? Dns.GetHostAddresses)(host);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            throw new ArgumentException("endpoint host could not be resolved.", ex);
        }

        if (addresses.Length == 0 || addresses.Any(IsBlockedIpAddress))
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
            // 0.0.0.0/8 (unspecified), 10.0.0.0/8 (RFC 1918), 100.64.0.0/10 (CGNAT),
            // 169.254.0.0/16 (link-local / cloud metadata), 172.16.0.0/12 (RFC 1918),
            // 192.168.0.0/16 (RFC 1918), 224.0.0.0/4+ (multicast / reserved / broadcast)
            return b[0] == 0
                || b[0] == 10
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || b[0] >= 224;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.Equals(IPAddress.IPv6Any)
                || ip.Equals(IPAddress.IPv6None)
                || ip.IsIPv6LinkLocal
                || ip.IsIPv6Multicast
                || ip.IsIPv6SiteLocal)
            {
                return true;
            }

            var b = ip.GetAddressBytes();
            // RFC 4193 Unique Local Addresses: fc00::/7
            return (b[0] & 0xFE) == 0xFC;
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
