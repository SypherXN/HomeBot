using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using WebPush;
using Xunit;

namespace HomeBot.Tests;

public sealed class WebPushTransportTests : IDisposable
{
    private const ulong Actor = 940_001;

    private readonly string _dbPath;
    private readonly DatabaseService _db;
    private readonly VapidDetails _vapid;
    private readonly (string P256dh, string Auth) _subKeys;

    public WebPushTransportTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"homebot_webpush_transport_{Guid.NewGuid():N}.db");
        _db = new DatabaseService(_dbPath);

        var vapidKeys = VapidHelper.GenerateVapidKeys();
        _vapid = new VapidDetails("mailto:test@example.com", vapidKeys.PublicKey, vapidKeys.PrivateKey);
        _subKeys = CreateSyntheticSubscriptionKeys();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (File.Exists(_dbPath)) File.Delete(_dbPath);
        }
        catch
        {
            // best-effort cleanup
        }
    }

    [Fact]
    public void TransportHandler_DisablesRedirectsProxiesCookies_AndPreservesDefaultTls()
    {
        using var push = new WebPushService(_db);
        var handler = Assert.IsType<SocketsHttpHandler>(push.TransportHandler);

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.Null(handler.Proxy);
        Assert.False(handler.UseCookies);
        Assert.NotNull(handler.ConnectCallback);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
    }

    [Theory]
    [InlineData("http://push.example.com/v1/abc")]
    [InlineData("https://localhost/v1/abc")]
    [InlineData("https://svc.internal/v1/abc")]
    [InlineData("https://127.0.0.1/v1/abc")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://[::1]/v1/abc")]
    public async Task ConnectCallback_RejectsUnsafeSchemeHostOrLiteralIp_BeforeResolveOrDial(string url)
    {
        var resolveCalls = 0;
        var dialCalls = 0;

        using var handler = WebPushService.CreateSocketsHttpHandler(
            dnsResolver: (_, _) =>
            {
                resolveCalls++;
                return ValueTask.FromResult(new[] { IPAddress.Parse("142.250.80.10") });
            },
            socketConnector: (_, _, _) =>
            {
                dialCalls++;
                return ValueTask.FromException<Stream>(new InvalidOperationException("should not dial"));
            });
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.PostAsync(url, content: null));
        Assert.Equal(0, resolveCalls);
        Assert.Equal(0, dialCalls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("192.0.2.1")]
    [InlineData("2001:db8::1")]
    [InlineData("64:ff9b::127.0.0.1")]
    [InlineData("142.250.80.10,127.0.0.1")]
    [InlineData("142.250.80.10,10.0.0.5")]
    public async Task ConnectCallback_RejectsEmptyOrAnyBlockedDnsAnswer_WithoutDialing(string resolvedCsv)
    {
        var resolveCalls = 0;
        var dialCalls = 0;
        var parsed = string.IsNullOrEmpty(resolvedCsv)
            ? Array.Empty<IPAddress>()
            : resolvedCsv.Split(',').Select(IPAddress.Parse).ToArray();

        using var handler = WebPushService.CreateSocketsHttpHandler(
            dnsResolver: (_, _) =>
            {
                resolveCalls++;
                return ValueTask.FromResult(parsed);
            },
            socketConnector: (_, _, _) =>
            {
                dialCalls++;
                return ValueTask.FromException<Stream>(new InvalidOperationException("should not dial"));
            });
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.PostAsync("https://push.example.com/v1/sub", content: null));
        Assert.Equal(1, resolveCalls);
        Assert.Equal(0, dialCalls);
    }

    [Fact]
    public async Task ConnectCallback_DialsApprovedPublicLiteralIpDirectly_WithoutDnsResolution()
    {
        var resolveCalls = 0;
        var dialed = new List<(IPAddress Ip, int Port)>();

        using var handler = WebPushService.CreateSocketsHttpHandler(
            dnsResolver: (_, _) =>
            {
                resolveCalls++;
                return ValueTask.FromResult(Array.Empty<IPAddress>());
            },
            socketConnector: (ip, port, _) =>
            {
                dialed.Add((ip, port));
                return ValueTask.FromException<Stream>(new SocketException((int)SocketError.ConnectionRefused));
            });
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.PostAsync("https://142.250.80.10/v1/sub", content: null));

        Assert.Equal(0, resolveCalls);
        Assert.Equal(new[] { (IPAddress.Parse("142.250.80.10"), 443) }, dialed);
    }

    [Fact]
    public async Task TryNotifyUserAsync_ResolvesOncePerTcpConnection_DialsNumericTargets_AndTriesAlternateApprovedIp()
    {
        const string endpoint = "https://push.example.com:8443/v1/sub";
        InsertSubscription(Actor, endpoint);

        var resolvedHosts = new List<string>();
        var dialedTargets = new List<(IPAddress Ip, int Port)>();
        var firstIp = IPAddress.Parse("2607:f8b0:4005:80b::200a");
        var secondIp = IPAddress.Parse("142.250.80.10");

        using var push = new WebPushService(
            _db,
            asyncDnsResolver: (host, _) =>
            {
                resolvedHosts.Add(host);
                return ValueTask.FromResult(new[] { firstIp, secondIp });
            },
            socketConnector: (ip, port, _) =>
            {
                dialedTargets.Add((ip, port));
                return ValueTask.FromException<Stream>(new SocketException((int)SocketError.ConnectionRefused));
            },
            vapidOverride: _vapid);

        await push.TryNotifyUserAsync(Actor, "Title", "Body", "/budget");

        Assert.Equal(new[] { "push.example.com" }, resolvedHosts);
        Assert.Equal(new[] { (firstIp, 8443), (secondIp, 8443) }, dialedTargets);
        Assert.Equal(new[] { endpoint }, ListEndpoints(Actor));
    }

    [Fact]
    public async Task ConnectCallback_NormalizesIpv4MappedIpv6_AndDeduplicatesIdenticalTargets()
    {
        var dialed = new List<(IPAddress Ip, int Port)>();
        var mapped = IPAddress.Parse("::ffff:142.250.80.10");
        var plain = IPAddress.Parse("142.250.80.10");

        using var handler = WebPushService.CreateSocketsHttpHandler(
            dnsResolver: (_, _) => ValueTask.FromResult(new[] { mapped, plain }),
            socketConnector: (ip, port, _) =>
            {
                dialed.Add((ip, port));
                return ValueTask.FromException<Stream>(new SocketException((int)SocketError.ConnectionRefused));
            });
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.PostAsync("https://push.example.com/v1/sub", content: null));

        var only = Assert.Single(dialed);
        Assert.Equal(AddressFamily.InterNetwork, only.Ip.AddressFamily);
        Assert.Equal(plain, only.Ip);
        Assert.Equal(443, only.Port);
    }

    [Fact]
    public async Task ConnectCallback_HonorsCancellation_WithoutTryingAlternateIps()
    {
        var dialed = new List<IPAddress>();

        using var handler = WebPushService.CreateSocketsHttpHandler(
            dnsResolver: (_, _) => ValueTask.FromResult(new[]
            {
                IPAddress.Parse("142.250.80.10"),
                IPAddress.Parse("142.250.80.11"),
            }),
            socketConnector: async (ip, _, ct) =>
            {
                dialed.Add(ip);
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                throw new SocketException((int)SocketError.TimedOut);
            });
        handler.ConnectTimeout = TimeSpan.FromMilliseconds(50);
        using var client = new HttpClient(handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.PostAsync("https://push.example.com/v1/sub", content: null));

        Assert.Equal(new[] { IPAddress.Parse("142.250.80.10") }, dialed);
    }

    [Fact]
    public async Task TryNotifyUserAsync_PreservesOriginalUri_DeletesOnly404And410_AndReusesClientAcrossCalls()
    {
        const string epOk = "https://push.example.com/v1/ok";
        const string epRedirect = "https://push.example.com/v1/redirect";
        const string epNotFound = "https://push.example.com/v1/not-found";
        const string epGone = "https://push.example.com/v1/gone";
        const string epServerErr = "https://push.example.com/v1/server-err";

        InsertSubscription(Actor, epOk);
        InsertSubscription(Actor, epRedirect);
        InsertSubscription(Actor, epNotFound);
        InsertSubscription(Actor, epGone);
        InsertSubscription(Actor, epServerErr);

        var seenUris = new List<Uri>();
        var fakeHandler = new SyntheticPushHandler(req =>
        {
            seenUris.Add(req.RequestUri!);
            Assert.True(req.Headers.Contains("TTL"));
            Assert.True(req.Headers.Contains("Authorization"));

            return req.RequestUri!.AbsoluteUri switch
            {
                epOk => new HttpResponseMessage(HttpStatusCode.Created),
                epRedirect => CreateRedirectResponse("https://127.0.0.1/internal"),
                epNotFound => new HttpResponseMessage(HttpStatusCode.NotFound),
                epGone => new HttpResponseMessage(HttpStatusCode.Gone),
                epServerErr => new HttpResponseMessage(HttpStatusCode.InternalServerError),
                _ => throw new InvalidOperationException($"Unexpected URI: {req.RequestUri}"),
            };
        });

        using var push = new WebPushService(
            _db,
            asyncDnsResolver: null,
            socketConnector: null,
            httpMessageHandler: fakeHandler,
            vapidOverride: _vapid);

        await push.TryNotifyUserAsync(Actor, "First", "Body 1");

        Assert.Equal(
            new[] { epOk, epRedirect, epNotFound, epGone, epServerErr },
            seenUris.Select(u => u.AbsoluteUri).ToArray());

        // Only 404 and 410 are deleted; 201, 302 (not followed), and 500 remain stored.
        var remaining = ListEndpoints(Actor);
        Assert.Equal(new[] { epOk, epRedirect, epServerErr }, remaining);

        // Second notification reuses the same injected HttpClient cleanly (not disposed by WebPushClient).
        seenUris.Clear();
        await push.TryNotifyUserAsync(Actor, "Second", "Body 2");
        Assert.Equal(new[] { epOk, epRedirect, epServerErr }, seenUris.Select(u => u.AbsoluteUri).ToArray());
    }

    [Theory]
    [InlineData("192.0.0.1")]
    [InlineData("192.0.2.1")]
    [InlineData("192.88.99.1")]
    [InlineData("198.18.0.1")]
    [InlineData("198.19.255.254")]
    [InlineData("198.51.100.1")]
    [InlineData("203.0.113.1")]
    [InlineData("240.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::127.0.0.1")]
    [InlineData("::ffff:0:127.0.0.1")]
    [InlineData("64:ff9b::127.0.0.1")]
    [InlineData("64:ff9b:1::1")]
    [InlineData("100::1")]
    [InlineData("2001:0::1")]
    [InlineData("2001:2::1")]
    [InlineData("2001:db8::1")]
    [InlineData("2002:7f00:1::1")]
    [InlineData("3fff::1")]
    [InlineData("4000::1")]
    public void IsBlockedIpAddress_BlocksNonGloballyRoutableSpecialPurposeRanges(string ip)
    {
        Assert.True(WebPushService.IsBlockedIpAddress(IPAddress.Parse(ip)));
    }

    [Theory]
    [InlineData("142.250.80.10")]
    [InlineData("1.1.1.1")]
    [InlineData("192.0.1.1")]
    [InlineData("198.20.0.1")]
    [InlineData("2607:f8b0:4005:80b::200a")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("::ffff:142.250.80.10")]
    public void IsBlockedIpAddress_AllowsGloballyRoutablePublicIps(string ip)
    {
        Assert.False(WebPushService.IsBlockedIpAddress(IPAddress.Parse(ip)));
    }

    private void InsertSubscription(ulong discordUserId, string endpoint)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO PushSubscriptions (DiscordUserId, Endpoint, P256dh, Auth)
            VALUES ($d, $e, $p, $a)";
        cmd.Parameters.AddWithValue("$d", discordUserId.ToString());
        cmd.Parameters.AddWithValue("$e", endpoint);
        cmd.Parameters.AddWithValue("$p", _subKeys.P256dh);
        cmd.Parameters.AddWithValue("$a", _subKeys.Auth);
        cmd.ExecuteNonQuery();
    }

    private string[] ListEndpoints(ulong discordUserId)
    {
        using var conn = _db.GetConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Endpoint FROM PushSubscriptions WHERE DiscordUserId = $d ORDER BY rowid";
        cmd.Parameters.AddWithValue("$d", discordUserId.ToString());
        using var reader = cmd.ExecuteReader();
        var results = new List<string>();
        while (reader.Read())
            results.Add(reader.GetString(0));
        return results.ToArray();
    }

    private static HttpResponseMessage CreateRedirectResponse(string location)
    {
        var resp = new HttpResponseMessage(HttpStatusCode.Found);
        resp.Headers.Location = new Uri(location);
        return resp;
    }

    private static (string P256dh, string Auth) CreateSyntheticSubscriptionKeys()
    {
        using var ec = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var p = ec.ExportParameters(includePrivateParameters: false);
        var uncompressed = new byte[65];
        uncompressed[0] = 0x04;
        Buffer.BlockCopy(p.Q.X!, 0, uncompressed, 1, 32);
        Buffer.BlockCopy(p.Q.Y!, 0, uncompressed, 33, 32);

        var auth = RandomNumberGenerator.GetBytes(16);
        return (Base64Url(uncompressed), Base64Url(auth));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class SyntheticPushHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
