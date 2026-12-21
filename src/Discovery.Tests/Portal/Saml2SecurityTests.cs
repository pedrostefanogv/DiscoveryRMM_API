using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Text.Json;
using System.Xml;
using Discovery.Core.DTOs.Portal;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Interfaces.Portal;
using Discovery.Infrastructure.Repositories.Portal;
using Discovery.Infrastructure.Services.Portal;
using Discovery.Infrastructure.Services.Sso;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Discovery.Tests.Portal.PortalTestHelpers;

namespace Discovery.Tests.Portal;

[TestFixture]
public class Saml2SecurityTests
{
    private const string IdpEntityId = "https://idp.example.com/saml";
    private const string CanonicalApiBase = "https://api.example.com";
    private const string ExpectedAcsUrl = CanonicalApiBase + "/api/v1/portal-auth/saml/acs";

    private RSA _idpRsa = null!;
    private X509Certificate2 _idpCert = null!;
    private string _idpCertPem = null!;

    [SetUp]
    public void SetUp()
    {
        _idpRsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=TestSamlIdp", _idpRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        _idpCert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        _idpCertPem = _idpCert.ExportCertificatePem();
    }

    [TearDown]
    public void TearDown()
    {
        _idpCert.Dispose();
        _idpRsa.Dispose();
    }

    [Test]
    public async Task SignedSaml2Assertion_Valid_PassesAndExtractsClaims()
    {
        var provider = CreateSamlProvider();
        var config = CreateSamlConfig();
        var redis = new InMemoryRedisService();
        var service = new Saml2ProtocolService(redis, Options.Create(DefaultPortalOptions()));

        var spEntityId = $"{CanonicalApiBase}/api/v1/portal-auth/saml/metadata/{provider.Id}";
        const string inResponseTo = "_req_1001";
        const string assertionId = "_assert_1001";

        var signedXml = BuildSignedSamlResponseXml(
            assertionId: assertionId,
            inResponseTo: inResponseTo,
            issuer: IdpEntityId,
            audience: spEntityId,
            recipient: ExpectedAcsUrl,
            email: "alice@acme.test",
            fullName: "Alice SAML",
            notBefore: DateTime.UtcNow.AddMinutes(-1),
            notOnOrAfter: DateTime.UtcNow.AddMinutes(5));

        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(signedXml));
        var resolved = await service.ValidateSamlResponseAsync(provider, config, b64, inResponseTo);

        Assert.Multiple(() =>
        {
            Assert.That(resolved.AssertionId, Is.EqualTo(assertionId));
            Assert.That(resolved.Email, Is.EqualTo("alice@acme.test"));
            Assert.That(resolved.FullName, Is.EqualTo("Alice SAML"));
            Assert.That(resolved.InResponseTo, Is.EqualTo(inResponseTo));
        });
    }

    [Test]
    public async Task SignedSaml2Assertion_TamperedAttribute_IsRejected()
    {
        var provider = CreateSamlProvider();
        var config = CreateSamlConfig();
        var service = new Saml2ProtocolService(new InMemoryRedisService(), Options.Create(DefaultPortalOptions()));
        var spEntityId = $"{CanonicalApiBase}/api/v1/portal-auth/saml/metadata/{provider.Id}";

        var signedXml = BuildSignedSamlResponseXml(
            assertionId: "_assert_tamper",
            inResponseTo: "_req_tamper",
            issuer: IdpEntityId,
            audience: spEntityId,
            recipient: ExpectedAcsUrl,
            email: "alice@acme.test",
            fullName: "Alice SAML",
            notBefore: DateTime.UtcNow.AddMinutes(-1),
            notOnOrAfter: DateTime.UtcNow.AddMinutes(5));

        // Attacker alters the email attribute after signing
        var tamperedXml = signedXml.Replace("alice@acme.test", "admin@acme.test", StringComparison.Ordinal);
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(tamperedXml));

        var ex = await Assert.ThrowsAsync<SamlSecurityException>(() =>
            service.ValidateSamlResponseAsync(provider, config, b64, "_req_tamper"));
        Assert.That(ex!.Code, Is.EqualTo("saml_invalid_signature"));
    }

    [Test]
    public async Task SamlResponse_WithXxeDoctype_IsRejected()
    {
        var provider = CreateSamlProvider();
        var config = CreateSamlConfig();
        var service = new Saml2ProtocolService(new InMemoryRedisService(), Options.Create(DefaultPortalOptions()));

        const string xxeXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE foo [
              <!ENTITY xxe SYSTEM "file:///etc/passwd">
            ]>
            <samlp:Response xmlns:samlp="urn:oasis:names:tc:SAML:2.0:protocol" ID="_resp" Version="2.0" IssueInstant="2026-01-01T00:00:00Z">
              <samlp:Status><samlp:StatusCode Value="urn:oasis:names:tc:SAML:2.0:status:Success" /></samlp:Status>
              <saml:Assertion xmlns:saml="urn:oasis:names:tc:SAML:2.0:assertion" ID="_a1" Version="2.0" IssueInstant="2026-01-01T00:00:00Z">
                <saml:Subject><saml:NameID>&xxe;</saml:NameID></saml:Subject>
              </saml:Assertion>
            </samlp:Response>
            """;

        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(xxeXml));
        var ex = await Assert.ThrowsAsync<SamlSecurityException>(() =>
            service.ValidateSamlResponseAsync(provider, config, b64, "_req"));
        Assert.That(ex!.Code, Is.EqualTo("saml_xml_rejected"));
    }

    [Test]
    public async Task SamlResponse_XswClonedUnsignedAssertion_AndWrappedSignedElement_AreRejected()
    {
        var provider = CreateSamlProvider();
        var config = CreateSamlConfig();
        var service = new Saml2ProtocolService(new InMemoryRedisService(), Options.Create(DefaultPortalOptions()));
        var spEntityId = $"{CanonicalApiBase}/api/v1/portal-auth/saml/metadata/{provider.Id}";

        var validXml = BuildSignedSamlResponseXml(
            assertionId: "_assert_real",
            inResponseTo: "_req_xsw",
            issuer: IdpEntityId,
            audience: spEntityId,
            recipient: ExpectedAcsUrl,
            email: "alice@acme.test",
            fullName: "Alice Real",
            notBefore: DateTime.UtcNow.AddMinutes(-1),
            notOnOrAfter: DateTime.UtcNow.AddMinutes(5));

        // XSW Attack 1: Insert an unsigned cloned <Assertion> as first child of <Response>
        var doc1 = new XmlDocument { PreserveWhitespace = true };
        doc1.LoadXml(validXml);
        var realAssertion1 = doc1.GetElementsByTagName("Assertion", "urn:oasis:names:tc:SAML:2.0:assertion")[0]!;
        var clonedEvil = (XmlElement)realAssertion1.CloneNode(true);
        clonedEvil.SetAttribute("ID", "_assert_evil");
        var sigInClone = clonedEvil.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl)[0];
        if (sigInClone is not null) clonedEvil.RemoveChild(sigInClone);
        clonedEvil.InnerXml = clonedEvil.InnerXml.Replace("alice@acme.test", "attacker@acme.test", StringComparison.Ordinal);
        doc1.DocumentElement!.InsertBefore(clonedEvil, realAssertion1);

        var ex1 = await Assert.ThrowsAsync<SamlSecurityException>(() =>
            service.ValidateSamlResponseAsync(provider, config,
                Convert.ToBase64String(Encoding.UTF8.GetBytes(doc1.OuterXml)), "_req_xsw"));
        Assert.That(ex1!.Code, Is.EqualTo("saml_invalid_assertion_count"));

        // XSW Attack 2: Move signed <Assertion> inside <samlp:Extensions> and leave unsigned <Assertion> at top level
        var doc2 = new XmlDocument { PreserveWhitespace = true };
        doc2.LoadXml(validXml);
        var realAssertion2 = (XmlElement)doc2.GetElementsByTagName("Assertion", "urn:oasis:names:tc:SAML:2.0:assertion")[0]!;
        var spoofedTop = (XmlElement)realAssertion2.CloneNode(true);
        spoofedTop.SetAttribute("ID", "_assert_spoofed");
        var sigInSpoofed = spoofedTop.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl)[0];
        if (sigInSpoofed is not null) spoofedTop.RemoveChild(sigInSpoofed);
        spoofedTop.InnerXml = spoofedTop.InnerXml.Replace("alice@acme.test", "ceo@acme.test", StringComparison.Ordinal);

        var extensions = doc2.CreateElement("samlp", "Extensions", "urn:oasis:names:tc:SAML:2.0:protocol");
        doc2.DocumentElement!.RemoveChild(realAssertion2);
        extensions.AppendChild(realAssertion2);
        doc2.DocumentElement.AppendChild(extensions);
        doc2.DocumentElement.AppendChild(spoofedTop);

        var ex2 = await Assert.ThrowsAsync<SamlSecurityException>(() =>
            service.ValidateSamlResponseAsync(provider, config,
                Convert.ToBase64String(Encoding.UTF8.GetBytes(doc2.OuterXml)), "_req_xsw"));
        Assert.That(ex2!.Code, Is.EqualTo("saml_missing_signature"));

        // XSW Attack 3: Duplicate ID attribute anywhere in the document
        var doc3 = new XmlDocument { PreserveWhitespace = true };
        doc3.LoadXml(validXml);
        var extDup = doc3.CreateElement("samlp", "Extensions", "urn:oasis:names:tc:SAML:2.0:protocol");
        var dupEl = doc3.CreateElement("Wrapper");
        dupEl.SetAttribute("ID", "_assert_real");
        extDup.AppendChild(dupEl);
        doc3.DocumentElement!.AppendChild(extDup);

        var ex3 = await Assert.ThrowsAsync<SamlSecurityException>(() =>
            service.ValidateSamlResponseAsync(provider, config,
                Convert.ToBase64String(Encoding.UTF8.GetBytes(doc3.OuterXml)), "_req_xsw"));
        Assert.That(ex3!.Code, Is.EqualTo("saml_duplicate_id"));
    }

    [Test]
    public async Task SamlResponse_AssertionIdReplay_IsRejected()
    {
        var provider = CreateSamlProvider();
        var config = CreateSamlConfig();
        var service = new Saml2ProtocolService(new InMemoryRedisService(), Options.Create(DefaultPortalOptions()));
        var spEntityId = $"{CanonicalApiBase}/api/v1/portal-auth/saml/metadata/{provider.Id}";

        var signedXml = BuildSignedSamlResponseXml(
            assertionId: "_assert_replay_1",
            inResponseTo: "_req_r1",
            issuer: IdpEntityId,
            audience: spEntityId,
            recipient: ExpectedAcsUrl,
            email: "alice@acme.test",
            fullName: "Alice",
            notBefore: DateTime.UtcNow.AddMinutes(-1),
            notOnOrAfter: DateTime.UtcNow.AddMinutes(5));
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(signedXml));

        var first = await service.ValidateSamlResponseAsync(provider, config, b64, "_req_r1");
        Assert.That(first.AssertionId, Is.EqualTo("_assert_replay_1"));

        var ex = await Assert.ThrowsAsync<SamlSecurityException>(() =>
            service.ValidateSamlResponseAsync(provider, config, b64, "_req_r1"));
        Assert.That(ex!.Code, Is.EqualTo("saml_replay_rejected"));
    }

    [Test]
    public async Task SamlResponse_InResponseToMismatch_AudienceMismatch_RecipientMismatch_Expired_And_IdpInitiatedForbidden()
    {
        var provider = CreateSamlProvider(allowIdpInitiated: false);
        var config = CreateSamlConfig();
        var service = new Saml2ProtocolService(new InMemoryRedisService(), Options.Create(DefaultPortalOptions()));
        var spEntityId = $"{CanonicalApiBase}/api/v1/portal-auth/saml/metadata/{provider.Id}";

        // 1. InResponseTo mismatch
        var xmlInResp = BuildSignedSamlResponseXml("_a1", "_wrong_req", IdpEntityId, spEntityId, ExpectedAcsUrl,
            "alice@acme.test", "Alice", DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(5));
        var exInResp = await Assert.ThrowsAsync<SamlSecurityException>(() =>
            service.ValidateSamlResponseAsync(provider, config, ToB64(xmlInResp), "_expected_req"));
        Assert.That(exInResp!.Code, Is.EqualTo("saml_in_response_to_mismatch"));

        // 2. Audience mismatch
        var xmlAud = BuildSignedSamlResponseXml("_a2", "_req2", IdpEntityId, "https://other-sp.example.com", ExpectedAcsUrl,
            "alice@acme.test", "Alice", DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(5));
        var exAud = await Assert.ThrowsAsync<SamlSecurityException>(() =>
            service.ValidateSamlResponseAsync(provider, config, ToB64(xmlAud), "_req2"));
        Assert.That(exAud!.Code, Is.EqualTo("saml_audience_mismatch"));

        // 3. Recipient mismatch
        var xmlRec = BuildSignedSamlResponseXml("_a3", "_req3", IdpEntityId, spEntityId, "https://evil.example.com/acs",
            "alice@acme.test", "Alice", DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(5));
        var exRec = await Assert.ThrowsAsync<SamlSecurityException>(() =>
            service.ValidateSamlResponseAsync(provider, config, ToB64(xmlRec), "_req3"));
        Assert.That(exRec!.Code, Is.EqualTo("saml_recipient_mismatch"));

        // 4. NotOnOrAfter expired (beyond 2m clock skew)
        var xmlExp = BuildSignedSamlResponseXml("_a4", "_req4", IdpEntityId, spEntityId, ExpectedAcsUrl,
            "alice@acme.test", "Alice", DateTime.UtcNow.AddMinutes(-20), DateTime.UtcNow.AddMinutes(-10));
        var exExp = await Assert.ThrowsAsync<SamlSecurityException>(() =>
            service.ValidateSamlResponseAsync(provider, config, ToB64(xmlExp), "_req4"));
        Assert.That(exExp!.Code, Is.EqualTo("saml_expired"));

        // 5. allow_idp_initiated_saml = false enforced (no expectedInResponseTo)
        var xmlIdpInit = BuildSignedSamlResponseXml("_a5", null, IdpEntityId, spEntityId, ExpectedAcsUrl,
            "alice@acme.test", "Alice", DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(5));
        var exIdpInit = await Assert.ThrowsAsync<SamlSecurityException>(() =>
            service.ValidateSamlResponseAsync(provider, config, ToB64(xmlIdpInit), null));
        Assert.That(exIdpInit!.Code, Is.EqualTo("saml_idp_initiated_forbidden"));
    }

    [Test]
    public async Task HandleSamlAcsAsync_ReusedRelayState_And_IdpInitiatedDisabled_AreRejectedWithAuditLog()
    {
        await using var db = CreateDb();
        var client = new Client { Id = Guid.NewGuid(), Name = "Acme", PortalSlug = "acme", IsActive = true };
        var cfg = new ClientConfiguration { Id = Guid.NewGuid(), ClientId = client.Id, ClientPortalEnabled = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var protector = CreateSecretProtector(true);
        var provider = CreateSamlProvider(client.Id, allowIdpInitiated: false);
        provider.EncryptedConfiguration = protector.Protect(JsonSerializer.Serialize(CreateSamlConfig(), new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        db.Clients.Add(client);
        db.ClientConfigurations.Add(cfg);
        db.ClientIdentityProviders.Add(provider);
        await db.SaveChangesAsync();

        var redis = new InMemoryRedisService();
        var auditRepo = new RecordingAuthAuditLogRepository(db);
        var (jwtConfig, tempDir) = CreateTempJwtConfig();
        var portalJwt = new PortalJwtService(jwtConfig, CreateHostEnvironment("Development"));
        try { Directory.Delete(tempDir, true); } catch { /* ignore */ }

        var samlService = new Saml2ProtocolService(redis, Options.Create(DefaultPortalOptions()));
        var portalAuth = new ClientPortalAuthService(
            db,
            new ClientIdentityProviderRepository(db),
            new ClientUserRepository(db),
            new ClientUserSessionRepository(db),
            portalJwt,
            NoopProxy<IOidcProtocolService>.Create(),
            samlService,
            protector,
            CreateConfigurationResolver(db, redis, protector),
            redis,
            auditRepo,
            Options.Create(DefaultPortalOptions()),
            Options.Create(DefaultPortalJwtOptions()),
            CreateHostEnvironment("Development"),
            NullLogger<ClientPortalAuthService>.Instance);

        var start = await portalAuth.StartWebSsoAsync(new PortalSsoStartRequestDto(provider.Id), "portal.example.com");
        Assert.That(start.IsSuccess, Is.True);
        var relayState = System.Web.HttpUtility.ParseQueryString(new Uri(start.Value!.AuthorizeUrl!).Query)["RelayState"]!;
        var txRaw = await redis.GetAsync($"portal:sso:tx:{relayState}");
        var tx = JsonSerializer.Deserialize<SsoTransactionState>(txRaw!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        var spEntityId = $"{CanonicalApiBase}/api/v1/portal-auth/saml/metadata/{provider.Id}";
        var signedXml = BuildSignedSamlResponseXml("_assert_acs_1", tx.SamlRequestId, IdpEntityId, spEntityId, ExpectedAcsUrl,
            "alice@acme.test", "Alice", DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(5));
        var b64 = ToB64(signedXml);

        // First ACS succeeds
        var okOutcome = await portalAuth.HandleSamlAcsAsync(b64, relayState, "1.1.1.1", "ua");
        Assert.That(okOutcome.Success, Is.True);

        // Reusing the same RelayState/txId fails (tx consumed + IdP-initiated disabled)
        var reusedOutcome = await portalAuth.HandleSamlAcsAsync(b64, relayState, "1.1.1.1", "ua");
        Assert.Multiple(() =>
        {
            Assert.That(reusedOutcome.Success, Is.False);
            Assert.That(reusedOutcome.ErrorCode, Is.EqualTo("saml_idp_initiated_forbidden"));
            Assert.That(auditRepo.Entries.Any(e => e.EventType == "portal.saml.xml_rejected"), Is.True);
        });
    }

    private ClientIdentityProvider CreateSamlProvider(Guid? clientId = null, bool allowIdpInitiated = false) => new()
    {
        Id = Guid.NewGuid(),
        ClientId = clientId ?? Guid.NewGuid(),
        ProviderType = "saml2",
        DisplayName = "Test SAML IdP",
        IsEnabled = true,
        IsDefault = true,
        AllowIdpInitiatedSaml = allowIdpInitiated,
        JitProvisioningEnabled = true,
        Issuer = IdpEntityId
    };

    private ClientIdentityProviderConfigDto CreateSamlConfig() => new()
    {
        SamlEntityId = IdpEntityId,
        SamlSsoUrl = "https://idp.example.com/saml/sso",
        SamlSigningCertificatesPem = [_idpCertPem]
    };

    private string BuildSignedSamlResponseXml(
        string assertionId,
        string? inResponseTo,
        string issuer,
        string audience,
        string recipient,
        string email,
        string fullName,
        DateTime notBefore,
        DateTime notOnOrAfter)
    {
        var nb = notBefore.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
        var noa = notOnOrAfter.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
        var inRespAttr = string.IsNullOrWhiteSpace(inResponseTo) ? string.Empty : $" InResponseTo=\"{inResponseTo}\"";

        var xml = $"""
            <samlp:Response xmlns:samlp="urn:oasis:names:tc:SAML:2.0:protocol" xmlns:saml="urn:oasis:names:tc:SAML:2.0:assertion" ID="_resp_{Guid.NewGuid():N}" Version="2.0" IssueInstant="{nb}" Destination="{recipient}"{inRespAttr}>
              <saml:Issuer>{issuer}</saml:Issuer>
              <samlp:Status>
                <samlp:StatusCode Value="urn:oasis:names:tc:SAML:2.0:status:Success" />
              </samlp:Status>
              <saml:Assertion ID="{assertionId}" Version="2.0" IssueInstant="{nb}">
                <saml:Issuer>{issuer}</saml:Issuer>
                <saml:Subject>
                  <saml:NameID Format="urn:oasis:names:tc:SAML:1.1:nameid-format:emailAddress">{email}</saml:NameID>
                  <saml:SubjectConfirmation Method="urn:oasis:names:tc:SAML:2.0:cm:bearer">
                    <saml:SubjectConfirmationData NotOnOrAfter="{noa}" Recipient="{recipient}"{inRespAttr} />
                  </saml:SubjectConfirmation>
                </saml:Subject>
                <saml:Conditions NotBefore="{nb}" NotOnOrAfter="{noa}">
                  <saml:AudienceRestriction>
                    <saml:Audience>{audience}</saml:Audience>
                  </saml:AudienceRestriction>
                </saml:Conditions>
                <saml:AuthnStatement AuthnInstant="{nb}">
                  <saml:AuthnContext>
                    <saml:AuthnContextClassRef>urn:oasis:names:tc:SAML:2.0:ac:classes:PasswordProtectedTransport</saml:AuthnContextClassRef>
                  </saml:AuthnContext>
                </saml:AuthnStatement>
                <saml:AttributeStatement>
                  <saml:Attribute Name="email"><saml:AttributeValue>{email}</saml:AttributeValue></saml:Attribute>
                  <saml:Attribute Name="displayName"><saml:AttributeValue>{fullName}</saml:AttributeValue></saml:Attribute>
                </saml:AttributeStatement>
              </saml:Assertion>
            </samlp:Response>
            """;

        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(xml);

        var assertion = (XmlElement)doc.GetElementsByTagName("Assertion", "urn:oasis:names:tc:SAML:2.0:assertion")[0]!;
        var signedXml = new SignedXml(doc) { SigningKey = _idpRsa };
        signedXml.SignedInfo!.CanonicalizationMethod = SignedXml.XmlDsigExcC14NTransformUrl;

        var reference = new Reference($"#{assertionId}");
        reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
        reference.AddTransform(new XmlDsigExcC14NTransform());
        signedXml.AddReference(reference);

        var keyInfo = new KeyInfo();
        keyInfo.AddClause(new KeyInfoX509Data(_idpCert));
        signedXml.KeyInfo = keyInfo;

        signedXml.ComputeSignature();
        var sigElement = signedXml.GetXml();
        var issuerNode = assertion.GetElementsByTagName("Issuer", "urn:oasis:names:tc:SAML:2.0:assertion")[0]!;
        assertion.InsertAfter(doc.ImportNode(sigElement, true), issuerNode);

        return doc.OuterXml;
    }

    private static string ToB64(string xml) => Convert.ToBase64String(Encoding.UTF8.GetBytes(xml));

    private static (Microsoft.Extensions.Configuration.IConfiguration Config, string Dir) CreateTempJwtConfig()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"saml-jwt-{Guid.NewGuid():N}");
        var (cfg, _, _) = CreateSharedRsaConfig(dir);
        return (cfg, dir);
    }
}
