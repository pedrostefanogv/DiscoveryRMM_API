using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Discovery.Core.Interfaces.Portal;
using Discovery.Infrastructure.Services.Portal;

namespace Discovery.Tests.Portal;

[TestFixture]
public class SsrfProtectionTests
{
    private static readonly IPAddress PublicIp = IPAddress.Parse("93.184.216.34");

    [TestCase("http://login.example.com/.well-known/openid-configuration")]
    [TestCase("file:///etc/passwd")]
    [TestCase("ftp://login.example.com/meta.xml")]
    public async Task ValidateUrlAsync_RejectsNonHttpsSchemes(string url)
    {
        var client = CreateClient((_, _) => Task.FromResult(new[] { PublicIp }), _ => new HttpResponseMessage(HttpStatusCode.OK));
        var ex = await Assert.ThrowsAsync<SsoMetadataFetchException>(() => client.ValidateUrlAsync(url));
        Assert.That(ex!.Code, Is.EqualTo("insecure_scheme"));
    }

    [TestCase("https://127.0.0.1/.well-known/openid-configuration")]
    [TestCase("https://[::1]/.well-known/openid-configuration")]
    [TestCase("https://localhost/.well-known/openid-configuration")]
    [TestCase("https://idp.localhost/.well-known/openid-configuration")]
    [TestCase("https://idp.internal/.well-known/openid-configuration")]
    [TestCase("https://idp.local/.well-known/openid-configuration")]
    [TestCase("https://10.0.0.5/.well-known/openid-configuration")]
    [TestCase("https://172.16.10.20/.well-known/openid-configuration")]
    [TestCase("https://172.31.255.1/.well-known/openid-configuration")]
    [TestCase("https://192.168.1.10/.well-known/openid-configuration")]
    [TestCase("https://169.254.169.254/latest/meta-data/")]
    [TestCase("https://100.64.0.1/.well-known/openid-configuration")]
    [TestCase("https://[fc00::1]/.well-known/openid-configuration")]
    [TestCase("https://[fd00::1]/.well-known/openid-configuration")]
    [TestCase("https://[fe80::1]/.well-known/openid-configuration")]
    [TestCase("https://[::ffff:127.0.0.1]/.well-known/openid-configuration")]
    [TestCase("https://[::ffff:169.254.169.254]/.well-known/openid-configuration")]
    public async Task ValidateUrlAsync_RejectsLoopbackPrivateLinkLocalAndCgnatLiterals(string url)
    {
        var client = CreateClient((_, _) => Task.FromResult(new[] { PublicIp }), _ => new HttpResponseMessage(HttpStatusCode.OK));
        var ex = await Assert.ThrowsAsync<SsoMetadataFetchException>(() => client.ValidateUrlAsync(url));
        Assert.That(ex!.Code, Is.EqualTo("ssrf_blocked"));
    }

    [TestCase("127.0.0.1")]
    [TestCase("10.10.10.10")]
    [TestCase("172.16.0.1")]
    [TestCase("192.168.0.1")]
    [TestCase("169.254.169.254")]
    [TestCase("100.100.10.1")]
    [TestCase("::1")]
    [TestCase("fc00::1")]
    [TestCase("fe80::1")]
    public async Task ValidateUrlAsync_RejectsPublicDomainResolvingToPrivateIp(string resolvedIp)
    {
        var client = CreateClient(
            (_, _) => Task.FromResult(new[] { IPAddress.Parse(resolvedIp) }),
            _ => new HttpResponseMessage(HttpStatusCode.OK));

        var ex = await Assert.ThrowsAsync<SsoMetadataFetchException>(() =>
            client.ValidateUrlAsync("https://idp.example.com/.well-known/openid-configuration"));
        Assert.That(ex!.Code, Is.EqualTo("ssrf_blocked"));
    }

    [TestCase("https://169.254.169.254/latest/meta-data/")]
    [TestCase("https://127.0.0.1:8443/secret")]
    [TestCase("https://10.0.0.1/internal")]
    [TestCase("http://idp.example.com/downgrade")]
    public async Task FetchAsync_RejectsRedirectToForbiddenTarget(string redirectTarget)
    {
        var client = CreateClient(
            (host, _) => Task.FromResult(host == "idp.example.com"
                ? new[] { PublicIp }
                : new[] { IPAddress.Parse("127.0.0.1") }),
            req =>
            {
                var res = new HttpResponseMessage(HttpStatusCode.Found);
                res.Headers.Location = new Uri(redirectTarget);
                return res;
            });

        var ex = await Assert.ThrowsAsync<SsoMetadataFetchException>(() =>
            client.FetchAsync("https://idp.example.com/.well-known/openid-configuration"));
        Assert.That(ex!.Code, Is.AnyOf("ssrf_blocked", "insecure_scheme"));
    }

    [Test]
    public async Task FetchAsync_RejectsMoreThanMaxRedirects()
    {
        var hops = 0;
        var client = CreateClient(
            (_, _) => Task.FromResult(new[] { PublicIp }),
            _ =>
            {
                hops++;
                var res = new HttpResponseMessage(HttpStatusCode.Found);
                res.Headers.Location = new Uri($"https://idp.example.com/hop/{hops}");
                return res;
            });

        var ex = await Assert.ThrowsAsync<SsoMetadataFetchException>(() =>
            client.FetchAsync("https://idp.example.com/.well-known/openid-configuration"));
        Assert.That(ex!.Code, Is.EqualTo("too_many_redirects"));
    }

    [Test]
    public async Task FetchAsync_RejectsResponseExceeding512Kb_ByContentLengthAndByStreamRead()
    {
        // 1. Content-Length > 512 KB
        var clientByHeader = CreateClient(
            (_, _) => Task.FromResult(new[] { PublicIp }),
            _ =>
            {
                var res = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(new byte[SsoMetadataHttpClient.MaxResponseBytes + 1])
                };
                res.Content.Headers.ContentLength = SsoMetadataHttpClient.MaxResponseBytes + 1;
                return res;
            });

        var exHeader = await Assert.ThrowsAsync<SsoMetadataFetchException>(() =>
            clientByHeader.FetchAsync("https://idp.example.com/.well-known/openid-configuration"));
        Assert.That(exHeader!.Code, Is.EqualTo("response_too_large"));

        // 2. Chunked / unknown Content-Length exceeding 512 KB while streaming
        var clientByStream = CreateClient(
            (_, _) => Task.FromResult(new[] { PublicIp }),
            _ =>
            {
                var oversized = new byte[SsoMetadataHttpClient.MaxResponseBytes + 1024];
                Array.Fill(oversized, (byte)'a');
                var ms = new MemoryStream(oversized);
                var content = new StreamContent(ms);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            });

        var exStream = await Assert.ThrowsAsync<SsoMetadataFetchException>(() =>
            clientByStream.FetchAsync("https://idp.example.com/.well-known/openid-configuration"));
        Assert.That(exStream!.Code, Is.EqualTo("response_too_large"));
    }

    [Test]
    public async Task FetchAsync_RejectsTimeout_After5Seconds()
    {
        var handler = new DelayedHandler(TimeSpan.FromSeconds(10));
        var client = new SsoMetadataHttpClient(
            new HttpClient(handler),
            (_, _) => Task.FromResult(new[] { PublicIp }));

        var ex = await Assert.ThrowsAsync<SsoMetadataFetchException>(() =>
            client.FetchAsync("https://idp.example.com/.well-known/openid-configuration"));
        Assert.That(ex!.Code, Is.EqualTo("timeout"));
    }

    [Test]
    public async Task FetchAsync_AllowsValidPublicHttpsEndpoint()
    {
        const string json = """{"issuer":"https://idp.example.com","authorization_endpoint":"https://idp.example.com/auth"}""";
        var client = CreateClient(
            (_, _) => Task.FromResult(new[] { PublicIp }),
            _ =>
            {
                var res = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
                res.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return res;
            });

        var result = await client.FetchAsync("https://idp.example.com/.well-known/openid-configuration");
        Assert.Multiple(() =>
        {
            Assert.That(result.StatusCode, Is.EqualTo(200));
            Assert.That(result.Body, Is.EqualTo(json));
            Assert.That(result.ContentType, Is.EqualTo("application/json"));
        });
    }

    [Test]
    public async Task FetchAsync_WithValidatedSocketsHttpHandler_UnwrapsConnectCallbackDnsRebindingSsrfException()
    {
        var dnsCalls = 0;
        Task<IPAddress[]> RebindingDns(string _, CancellationToken __)
        {
            dnsCalls++;
            // 1a chamada (ValidateUrlAsync antes do SendAsync) retorna IP público;
            // 2a chamada (ConnectCallback no momento do connect) sofre DNS rebinding para loopback.
            return Task.FromResult(dnsCalls == 1 ? new[] { PublicIp } : new[] { IPAddress.Loopback });
        }

        using var handler = SsoMetadataHttpClient.CreateValidatedSocketsHttpHandler(RebindingDns);
        using var httpClient = new HttpClient(handler);
        var client = new SsoMetadataHttpClient(httpClient, RebindingDns);

        var ex = await Assert.ThrowsAsync<SsoMetadataFetchException>(() =>
            client.FetchAsync("https://rebind.example.com/.well-known/openid-configuration"));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Code, Is.EqualTo("ssrf_blocked"));
            Assert.That(dnsCalls, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task FetchAsync_WrapsGenericHttpRequestExceptionAsNetworkError()
    {
        using var httpClient = new HttpClient(new ThrowingHandler(new HttpRequestException("TCP connection reset")));
        var client = new SsoMetadataHttpClient(httpClient, (_, _) => Task.FromResult(new[] { PublicIp }));

        var ex = await Assert.ThrowsAsync<SsoMetadataFetchException>(() =>
            client.FetchAsync("https://idp.example.com/.well-known/openid-configuration"));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Code, Is.EqualTo("network_error"));
            Assert.That(ex.Message, Does.Contain("TCP connection reset"));
        });
    }

    private sealed class ThrowingHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(exception);
    }

    private static SsoMetadataHttpClient CreateClient(
        Func<string, CancellationToken, Task<IPAddress[]>> dnsResolver,
        Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var httpClient = new HttpClient(new StubHandler(responder));
        return new SsoMetadataHttpClient(httpClient, dnsResolver);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class DelayedHandler(TimeSpan delay) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
