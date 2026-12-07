using System.Net;
using System.Text;
using Discovery.Core.Configuration;
using Discovery.Infrastructure.Services.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Discovery.Tests;

[TestFixture]
public class CloudflareTurnstileVerifierTests
{
    [Test]
    public async Task Disabled_returns_passed_without_http_call_and_public_config_is_disabled()
    {
        var handler = new StubHttpMessageHandler(_ =>
            throw new InvalidOperationException("Não deveria chamar HTTP quando desabilitado."));
        var verifier = CreateVerifier(new TurnstileOptions
        {
            Enabled = false,
            SiteKey = "site-key-123",
            SecretKey = "secret-123"
        }, handler);

        var config = verifier.GetPublicConfig();
        var result = await verifier.VerifyAsync(null, "1.2.3.4");

        Assert.That(config.Enabled, Is.False);
        Assert.That(config.Provider, Is.Null);
        Assert.That(config.SiteKey, Is.Null);
        Assert.That(result.Succeeded, Is.True);
        Assert.That(handler.CallCount, Is.EqualTo(0));
    }

    [Test]
    public async Task Enabled_with_missing_secret_fails_closed_without_http_call()
    {
        var handler = new StubHttpMessageHandler(_ =>
            throw new InvalidOperationException("Não deveria chamar HTTP sem SecretKey."));
        var verifier = CreateVerifier(new TurnstileOptions
        {
            Enabled = true,
            SiteKey = "site-key-123",
            SecretKey = ""
        }, handler);

        var result = await verifier.VerifyAsync("valid-token", "1.2.3.4");

        Assert.That(result.Succeeded, Is.False);
        Assert.That(handler.CallCount, Is.EqualTo(0));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public async Task Enabled_with_missing_token_fails_without_http_call(string? token)
    {
        var handler = new StubHttpMessageHandler(_ =>
            throw new InvalidOperationException("Não deveria chamar HTTP sem token."));
        var verifier = CreateVerifier(new TurnstileOptions
        {
            Enabled = true,
            SiteKey = "site-key-123",
            SecretKey = "secret-123"
        }, handler);

        var result = await verifier.VerifyAsync(token, "1.2.3.4");

        Assert.That(result.Succeeded, Is.False);
        Assert.That(handler.CallCount, Is.EqualTo(0));
    }

    [Test]
    public async Task Enabled_with_oversized_token_fails_without_http_call()
    {
        var handler = new StubHttpMessageHandler(_ =>
            throw new InvalidOperationException("Não deveria chamar HTTP para token > 2048."));
        var verifier = CreateVerifier(new TurnstileOptions
        {
            Enabled = true,
            SiteKey = "site-key-123",
            SecretKey = "secret-123"
        }, handler);

        var result = await verifier.VerifyAsync(new string('a', 2049), "1.2.3.4");

        Assert.That(result.Succeeded, Is.False);
        Assert.That(handler.CallCount, Is.EqualTo(0));
    }

    [Test]
    public async Task Valid_siteverify_response_passes_and_sends_expected_form_fields()
    {
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async req =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync();
            return JsonResponse("""{"success":true,"action":"login","hostname":"rmm.empresa.com"}""");
        });
        var verifier = CreateVerifier(new TurnstileOptions
        {
            Enabled = true,
            SiteKey = "0x4AAAAA_TEST_KEY",
            SecretKey = "0x4AAAAA_TEST_SECRET",
            ExpectedAction = "login",
            AllowedHostnames = ["rmm.empresa.com"]
        }, handler);

        var publicConfig = verifier.GetPublicConfig();
        var result = await verifier.VerifyAsync("tok-123", "203.0.113.10");

        Assert.That(publicConfig.Enabled, Is.True);
        Assert.That(publicConfig.Provider, Is.EqualTo("turnstile"));
        Assert.That(publicConfig.SiteKey, Is.EqualTo("0x4AAAAA_TEST_KEY"));
        Assert.That(result.Succeeded, Is.True);
        Assert.That(handler.CallCount, Is.EqualTo(1));
        Assert.That(capturedBody, Does.Contain("secret=0x4AAAAA_TEST_SECRET"));
        Assert.That(capturedBody, Does.Contain("response=tok-123"));
        Assert.That(capturedBody, Does.Contain("remoteip=203.0.113.10"));
    }

    [Test]
    public async Task Mismatched_action_is_rejected()
    {
        var handler = new StubHttpMessageHandler(_ =>
            Task.FromResult(JsonResponse("""{"success":true,"action":"other","hostname":"rmm.empresa.com"}""")));
        var verifier = CreateVerifier(new TurnstileOptions
        {
            Enabled = true,
            SiteKey = "site-key",
            SecretKey = "secret",
            ExpectedAction = "login",
            AllowedHostnames = ["rmm.empresa.com"]
        }, handler);

        var result = await verifier.VerifyAsync("tok-123", "203.0.113.10");

        Assert.That(result.Succeeded, Is.False);
    }

    [Test]
    public async Task Disallowed_hostname_is_rejected()
    {
        var handler = new StubHttpMessageHandler(_ =>
            Task.FromResult(JsonResponse("""{"success":true,"action":"login","hostname":"evil.example.com"}""")));
        var verifier = CreateVerifier(new TurnstileOptions
        {
            Enabled = true,
            SiteKey = "site-key",
            SecretKey = "secret",
            ExpectedAction = "login",
            AllowedHostnames = ["rmm.empresa.com"]
        }, handler);

        var result = await verifier.VerifyAsync("tok-123", "203.0.113.10");

        Assert.That(result.Succeeded, Is.False);
    }

    [Test]
    public async Task Siteverify_false_with_error_codes_is_rejected()
    {
        var handler = new StubHttpMessageHandler(_ =>
            Task.FromResult(JsonResponse("""{"success":false,"error-codes":["invalid-input-response"]}""")));
        var verifier = CreateVerifier(new TurnstileOptions
        {
            Enabled = true,
            SiteKey = "site-key",
            SecretKey = "secret"
        }, handler);

        var result = await verifier.VerifyAsync("tok-123", "203.0.113.10");

        Assert.That(result.Succeeded, Is.False);
        Assert.That(result.ErrorCodes, Is.Not.Null);
        Assert.That(result.ErrorCodes, Does.Contain("invalid-input-response"));
    }

    [Test]
    public async Task Http_500_or_network_exception_fails_closed()
    {
        var handler500 = new StubHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        var verifier500 = CreateVerifier(new TurnstileOptions
        {
            Enabled = true,
            SiteKey = "site-key",
            SecretKey = "secret"
        }, handler500);

        var res500 = await verifier500.VerifyAsync("tok-123", "203.0.113.10");
        Assert.That(res500.Succeeded, Is.False);

        var handlerEx = new StubHttpMessageHandler(_ =>
            throw new HttpRequestException("Network unreachable"));
        var verifierEx = CreateVerifier(new TurnstileOptions
        {
            Enabled = true,
            SiteKey = "site-key",
            SecretKey = "secret"
        }, handlerEx);

        var resEx = await verifierEx.VerifyAsync("tok-123", "203.0.113.10");
        Assert.That(resEx.Succeeded, Is.False);
    }

    private static CloudflareTurnstileVerifier CreateVerifier(TurnstileOptions options, StubHttpMessageHandler handler)
        => new(
            new HttpClient(handler),
            Options.Create(options),
            NullLogger<CloudflareTurnstileVerifier>.Instance);

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return responder(request);
        }
    }
}
