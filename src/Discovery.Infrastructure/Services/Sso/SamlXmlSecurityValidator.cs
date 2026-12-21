using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text.Json;
using System.Xml;
using Discovery.Core.DTOs.Portal;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Interfaces;

namespace Discovery.Infrastructure.Services.Sso;

public sealed class SamlSecurityException(string code, string message, Exception? inner = null)
    : InvalidOperationException(message, inner)
{
    public string Code { get; } = code;
}

/// <summary>
/// Validador estrito de respostas SAML 2.0 contra XXE, XSW (XML Signature Wrapping),
/// replay de AssertionId e violações de Audience/Recipient/InResponseTo/TimeWindow.
/// </summary>
public static class SamlXmlSecurityValidator
{
    private const string SamlProtocolNs = "urn:oasis:names:tc:SAML:2.0:protocol";
    private const string SamlAssertionNs = "urn:oasis:names:tc:SAML:2.0:assertion";
    private const string XmlDsigNs = SignedXml.XmlDsigNamespaceUrl;
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(2);

    public static async Task<Saml2ResolvedAssertion> ValidateAndExtractAsync(
        string samlXml,
        ClientIdentityProvider provider,
        ClientIdentityProviderConfigDto config,
        string expectedAcsUrl,
        string expectedSpEntityId,
        string? expectedInResponseTo,
        IRedisService redisService,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(samlXml))
            throw new SamlSecurityException("saml_empty_xml", "Resposta SAML vazia.");

        // 1. Anti-XXE: XmlReaderSettings com DtdProcessing.Prohibit e XmlResolver = null
        var doc = ParseXmlSafely(samlXml);

        var root = doc.DocumentElement;
        if (root is null
            || root.LocalName != "Response"
            || !string.Equals(root.NamespaceURI, SamlProtocolNs, StringComparison.Ordinal))
        {
            throw new SamlSecurityException("saml_invalid_root", "Elemento raiz SAMLResponse inválido.");
        }

        // 2. Anti-XSW: garantir unicidade de todos os atributos ID no documento inteiro
        EnsureUniqueIds(doc);

        // 3. Verificar status SAML
        ValidateStatusSuccess(root);

        // 4. Carregar certificados confiáveis configurados para o IdP (NUNCA confiar em KeyInfo embutido sem match)
        var trustedCerts = LoadTrustedCertificates(provider, config);
        if (trustedCerts.Count == 0)
            throw new SamlSecurityException("saml_missing_idp_cert", "Nenhum certificado X.509 confiável configurado para o provedor SAML.");

        try
        {
            // 5. Verificar assinatura SignedXml e resolver EXATAMENTE o elemento assinado
            var (verifiedAssertion, responseSigned) = VerifySignatureAndResolveAssertion(doc, root, trustedCerts);

            // 6. Ler todas as propriedades EXCLUSIVAMENTE do nó verificado (anti-XSW)
            var assertionId = verifiedAssertion.GetAttribute("ID");
            if (string.IsNullOrWhiteSpace(assertionId))
                throw new SamlSecurityException("saml_missing_assertion_id", "Atributo ID ausente na Assertion SAML.");

            var assertionIssuer = GetDirectChildText(verifiedAssertion, "Issuer", SamlAssertionNs);
            if (string.IsNullOrWhiteSpace(assertionIssuer) && responseSigned)
                assertionIssuer = GetDirectChildText(root, "Issuer", SamlAssertionNs);

            var expectedIssuer = !string.IsNullOrWhiteSpace(provider.Issuer)
                ? provider.Issuer.Trim()
                : config.SamlEntityId?.Trim();

            if (!string.IsNullOrWhiteSpace(expectedIssuer)
                && !string.Equals(assertionIssuer?.Trim(), expectedIssuer, StringComparison.Ordinal))
            {
                throw new SamlSecurityException("saml_issuer_mismatch",
                    $"Issuer SAML '{assertionIssuer}' diverge do configurado '{expectedIssuer}'.");
            }

            if (string.IsNullOrWhiteSpace(assertionIssuer))
                assertionIssuer = expectedIssuer ?? string.Empty;

            // InResponseTo: só aceita fallback de <Response> se <Response> estiver diretamente assinado
            var responseInResponseTo = responseSigned ? NullIfWhiteSpace(root.GetAttribute("InResponseTo")) : null;
            var subjectNode = GetSingleDirectChild(verifiedAssertion, "Subject", SamlAssertionNs)
                ?? throw new SamlSecurityException("saml_missing_subject", "Elemento Subject ausente na Assertion SAML.");
            var subjectConfirmationData = FindDirectSubjectConfirmationData(subjectNode);
            var scdInResponseTo = NullIfWhiteSpace(subjectConfirmationData?.GetAttribute("InResponseTo"));
            var effectiveInResponseTo = scdInResponseTo ?? responseInResponseTo;

            if (!string.IsNullOrWhiteSpace(expectedInResponseTo))
            {
                if (!string.Equals(effectiveInResponseTo, expectedInResponseTo, StringComparison.Ordinal))
                {
                    throw new SamlSecurityException("saml_in_response_to_mismatch",
                        "InResponseTo da resposta SAML não corresponde à transação iniciada.");
                }
            }
            else if (!provider.AllowIdpInitiatedSaml)
            {
                throw new SamlSecurityException("saml_idp_initiated_forbidden",
                    "Login SAML iniciado pelo IdP (sem InResponseTo) está desabilitado para este provedor.");
            }

            // Recipient / Destination: só aceita fallback de <Response>/@Destination se <Response> estiver assinado
            var recipient = NullIfWhiteSpace(subjectConfirmationData?.GetAttribute("Recipient"))
                ?? (responseSigned ? NullIfWhiteSpace(root.GetAttribute("Destination")) : null);
            if (string.IsNullOrWhiteSpace(recipient)
                || !string.Equals(recipient.TrimEnd('/'), expectedAcsUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                throw new SamlSecurityException("saml_recipient_mismatch",
                    $"Recipient SAML '{recipient}' não corresponde à ACS URL canônica.");
            }

            // Conditions: NotBefore, NotOnOrAfter (Conditions E SubjectConfirmationData), Audience
            var conditions = GetSingleDirectChild(verifiedAssertion, "Conditions", SamlAssertionNs)
                ?? throw new SamlSecurityException("saml_missing_conditions", "Elemento Conditions ausente na Assertion SAML.");

            var notBefore = ParseSamlUtc(conditions.GetAttribute("NotBefore"));
            var conditionsNotOnOrAfter = ParseSamlUtc(conditions.GetAttribute("NotOnOrAfter"));
            var scdNotOnOrAfter = ParseSamlUtc(subjectConfirmationData?.GetAttribute("NotOnOrAfter"));

            if (!conditionsNotOnOrAfter.HasValue && !scdNotOnOrAfter.HasValue)
                throw new SamlSecurityException("saml_missing_expiry", "Atributo NotOnOrAfter ausente na Assertion SAML.");

            var now = DateTime.UtcNow;
            if (notBefore.HasValue && now.Add(ClockSkew) < notBefore.Value)
                throw new SamlSecurityException("saml_not_yet_valid", "Assertion SAML ainda não é válida (NotBefore).");
            if (conditionsNotOnOrAfter.HasValue && now.Subtract(ClockSkew) >= conditionsNotOnOrAfter.Value)
                throw new SamlSecurityException("saml_expired", "Assertion SAML expirada (NotOnOrAfter).");
            if (scdNotOnOrAfter.HasValue && now.Subtract(ClockSkew) >= scdNotOnOrAfter.Value)
                throw new SamlSecurityException("saml_expired", "Assertion SAML expirada (SubjectConfirmationData/@NotOnOrAfter).");

            var effectiveNotOnOrAfter = (conditionsNotOnOrAfter, scdNotOnOrAfter) switch
            {
                (DateTime c, DateTime s) => c < s ? c : s,
                (DateTime c, null) => c,
                (null, DateTime s) => s,
                _ => now
            };

            ValidateAudience(conditions, expectedSpEntityId);

            // 7. Anti-replay de AssertionId no Redis (atômico SET NX EX)
            var ttlSeconds = Math.Clamp((int)Math.Ceiling((effectiveNotOnOrAfter - now).TotalSeconds), 300, 86400);
            var replayKey = $"portal:saml:replay:{provider.ClientId:N}:{assertionId}";
            var isFresh = await redisService.SetIfNotExistsAsync(replayKey, "1", ttlSeconds);
            if (!isFresh)
            {
                throw new SamlSecurityException("saml_replay_rejected",
                    $"AssertionId SAML '{assertionId}' já foi utilizado (replay detectado).");
            }

            // 8. Extrair NameID e atributos EXCLUSIVAMENTE do nó verifiedAssertion
            var nameIdNode = GetSingleDirectChild(subjectNode, "NameID", SamlAssertionNs);
            var nameId = NullIfWhiteSpace(nameIdNode?.InnerText);

            var attributes = ExtractAttributesFromVerifiedAssertion(verifiedAssertion);

            var email = GetAttributeValue(attributes, config.EmailClaim)
                ?? GetAttributeValue(attributes, "email")
                ?? GetAttributeValue(attributes, "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress")
                ?? GetAttributeValue(attributes, "mail")
                ?? (nameId is not null && nameId.Contains('@', StringComparison.Ordinal) ? nameId : null);

            if (string.IsNullOrWhiteSpace(email) || !email.Contains('@', StringComparison.Ordinal))
                throw new SamlSecurityException("saml_missing_email", "E-mail do usuário não encontrado na Assertion SAML.");

            var subject = GetAttributeValue(attributes, config.SubjectClaim)
                ?? nameId
                ?? email;

            var fullName = GetAttributeValue(attributes, config.NameClaim)
                ?? GetAttributeValue(attributes, "displayName")
                ?? GetAttributeValue(attributes, "name")
                ?? GetAttributeValue(attributes, "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name");

            if (string.IsNullOrWhiteSpace(fullName))
            {
                var firstName = GetAttributeValue(attributes, "givenName")
                    ?? GetAttributeValue(attributes, "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/givenname");
                var lastName = GetAttributeValue(attributes, "surname")
                    ?? GetAttributeValue(attributes, "sn")
                    ?? GetAttributeValue(attributes, "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/surname");
                fullName = $"{firstName} {lastName}".Trim();
            }

            if (string.IsNullOrWhiteSpace(fullName))
                fullName = email.Split('@')[0];

            var department = GetAttributeValue(attributes, config.DepartmentClaim)
                ?? GetAttributeValue(attributes, "department");

            var rawSnapshot = JsonSerializer.Serialize(new
            {
                assertionId,
                issuer = assertionIssuer,
                nameId,
                attributes
            });

            return new Saml2ResolvedAssertion(
                AssertionId: assertionId,
                Subject: subject.Trim(),
                Email: email.Trim(),
                FullName: fullName.Trim(),
                DepartmentName: NullIfWhiteSpace(department),
                Issuer: assertionIssuer.Trim(),
                InResponseTo: effectiveInResponseTo,
                NotBefore: notBefore ?? now,
                NotOnOrAfter: effectiveNotOnOrAfter,
                RawClaimsJson: rawSnapshot);
        }
        finally
        {
            foreach (var cert in trustedCerts)
                cert.Dispose();
        }
    }

    public static XmlDocument ParseXmlSafely(string xml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = false,
            MaxCharactersInDocument = 1024 * 1024
        };

        var doc = new XmlDocument
        {
            PreserveWhitespace = true,
            XmlResolver = null
        };

        try
        {
            using var sr = new StringReader(xml);
            using var xr = XmlReader.Create(sr, settings);
            doc.Load(xr);
        }
        catch (XmlException ex)
        {
            throw new SamlSecurityException("saml_xml_rejected", $"XML SAML rejeitado (XXE ou malformado): {ex.Message}", ex);
        }

        RejectXmlComments(doc);
        return doc;
    }

    private static void RejectXmlComments(XmlNode node)
    {
        foreach (XmlNode child in node.ChildNodes)
        {
            if (child.NodeType == XmlNodeType.Comment)
            {
                throw new SamlSecurityException(
                    "saml_xml_rejected",
                    "Comentários XML não são permitidos em documentos SAML.");
            }

            if (child.HasChildNodes)
                RejectXmlComments(child);
        }
    }

    private static void EnsureUniqueIds(XmlDocument doc)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<XmlElement>();
        if (doc.DocumentElement is not null)
            stack.Push(doc.DocumentElement);

        while (stack.Count > 0)
        {
            var el = stack.Pop();
            foreach (XmlAttribute attr in el.Attributes)
            {
                if (string.Equals(attr.LocalName, "ID", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(attr.Value))
                {
                    if (!seen.Add(attr.Value))
                    {
                        throw new SamlSecurityException("saml_duplicate_id",
                            $"ID duplicado '{attr.Value}' detectado no XML SAML.");
                    }
                }
            }

            foreach (XmlNode child in el.ChildNodes)
            {
                if (child is XmlElement childEl)
                    stack.Push(childEl);
            }
        }
    }

    private static void ValidateStatusSuccess(XmlElement root)
    {
        var status = GetSingleDirectChild(root, "Status", SamlProtocolNs);
        var statusCode = status is null ? null : GetSingleDirectChild(status, "StatusCode", SamlProtocolNs);
        var codeValue = statusCode?.GetAttribute("Value");
        if (!string.Equals(codeValue, "urn:oasis:names:tc:SAML:2.0:status:Success", StringComparison.Ordinal))
        {
            throw new SamlSecurityException("saml_status_failed",
                $"Status SAML não indica sucesso ('{codeValue ?? "ausente"}').");
        }
    }

    private static (XmlElement Assertion, bool ResponseSigned) VerifySignatureAndResolveAssertion(
        XmlDocument doc,
        XmlElement root,
        List<X509Certificate2> trustedCerts)
    {
        // Só aceita Signature filha direta de <Response> ou de um <Assertion> filho direto de <Response>
        var directAssertions = GetDirectChildren(root, "Assertion", SamlAssertionNs);
        if (directAssertions.Count != 1)
        {
            throw new SamlSecurityException("saml_invalid_assertion_count",
                $"Esperado exatamente 1 <Assertion> filho direto de <Response>, encontrado {directAssertions.Count}.");
        }

        var candidateAssertion = directAssertions[0];
        var responseSignature = GetSingleDirectChild(root, "Signature", XmlDsigNs);
        var assertionSignature = GetSingleDirectChild(candidateAssertion, "Signature", XmlDsigNs);

        // Prefer assertion signature if present; otherwise response signature
        var signatureElements = new List<(XmlElement Signature, XmlElement ExpectedTarget)>();
        if (assertionSignature is not null)
            signatureElements.Add((assertionSignature, candidateAssertion));
        if (responseSignature is not null)
            signatureElements.Add((responseSignature, root));

        if (signatureElements.Count == 0)
            throw new SamlSecurityException("saml_missing_signature", "Resposta/Assertion SAML sem assinatura digital XML.");

        foreach (var (sigEl, expectedTarget) in signatureElements)
        {
            var expectedId = expectedTarget.GetAttribute("ID");
            if (string.IsNullOrWhiteSpace(expectedId))
                throw new SamlSecurityException("saml_missing_target_id", "Elemento alvo da assinatura SAML não possui atributo ID.");

            var signedXml = new SignedXml(doc);
            signedXml.LoadXml(sigEl);

            if (signedXml.SignedInfo is null || signedXml.SignedInfo.References.Count != 1)
                throw new SamlSecurityException("saml_invalid_reference_count", "SignedInfo SAML deve conter exatamente 1 Reference.");

            var reference = (Reference)signedXml.SignedInfo.References[0]!;
            if (string.IsNullOrWhiteSpace(reference.Uri) || !reference.Uri.StartsWith('#'))
                throw new SamlSecurityException("saml_invalid_reference_uri", "Reference URI da assinatura SAML inválida.");

            var refId = reference.Uri[1..];
            if (!string.Equals(refId, expectedId, StringComparison.Ordinal))
            {
                throw new SamlSecurityException("saml_xsw_target_mismatch",
                    $"Assinatura SAML referencia '#{refId}', divergindo do elemento esperado '#{expectedId}' (possível XSW).");
            }

            var resolvedByXml = signedXml.GetIdElement(doc, refId);
            if (!ReferenceEquals(resolvedByXml, expectedTarget))
            {
                throw new SamlSecurityException("saml_xsw_node_mismatch",
                    "Nó resolvido pelo SignedXml difere do elemento SAML esperado (possível XSW).");
            }

            var signatureValid = false;
            foreach (var cert in trustedCerts)
            {
                if (signedXml.CheckSignature(cert, verifySignatureOnly: true))
                {
                    signatureValid = true;
                    break;
                }
            }

            if (!signatureValid)
            {
                throw new SamlSecurityException("saml_invalid_signature",
                    "Assinatura digital SAML inválida para os certificados configurados do IdP.");
            }
        }

        return (candidateAssertion, responseSignature is not null);
    }

    private static List<X509Certificate2> LoadTrustedCertificates(
        ClientIdentityProvider provider,
        ClientIdentityProviderConfigDto config)
    {
        var thumbprintFilter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(provider.CertificateThumbprintsJson))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<string[]>(provider.CertificateThumbprintsJson);
                if (parsed is not null)
                {
                    foreach (var t in parsed.Where(x => !string.IsNullOrWhiteSpace(x)))
                        thumbprintFilter.Add(t.Trim().Replace(":", string.Empty, StringComparison.Ordinal));
                }
            }
            catch
            {
                // Ignore malformed thumbprints json
            }
        }

        var certs = new List<X509Certificate2>();
        foreach (var raw in config.SamlSigningCertificatesPem ?? [])
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            try
            {
                var cert = LoadCertificateFromPemOrBase64(raw.Trim());
                if (thumbprintFilter.Count > 0)
                {
                    var sha256 = Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256));
                    var sha1 = cert.Thumbprint;
                    if (!thumbprintFilter.Contains(sha256) && (sha1 is null || !thumbprintFilter.Contains(sha1)))
                    {
                        cert.Dispose();
                        continue;
                    }
                }
                certs.Add(cert);
            }
            catch
            {
                // Skip invalid cert entry
            }
        }

        return certs;
    }

    private static X509Certificate2 LoadCertificateFromPemOrBase64(string pemOrB64)
    {
        if (pemOrB64.Contains("BEGIN CERTIFICATE", StringComparison.Ordinal))
            return X509Certificate2.CreateFromPem(pemOrB64);

        var cleaned = System.Text.RegularExpressions.Regex.Replace(pemOrB64, "\\s+", string.Empty);
        return X509CertificateLoader.LoadCertificate(Convert.FromBase64String(cleaned));
    }

    private static void ValidateAudience(XmlElement conditions, string expectedSpEntityId)
    {
        var restrictions = GetDirectChildren(conditions, "AudienceRestriction", SamlAssertionNs);
        if (restrictions.Count == 0)
            throw new SamlSecurityException("saml_missing_audience", "AudienceRestriction ausente na Assertion SAML.");

        foreach (var restriction in restrictions)
        {
            var audiences = GetDirectChildren(restriction, "Audience", SamlAssertionNs);
            var matched = audiences.Any(a =>
                string.Equals(a.InnerText.Trim().TrimEnd('/'), expectedSpEntityId.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
            if (!matched)
            {
                throw new SamlSecurityException("saml_audience_mismatch",
                    $"Audience SAML não inclui o EntityID do SP '{expectedSpEntityId}'.");
            }
        }
    }

    private static Dictionary<string, List<string>> ExtractAttributesFromVerifiedAssertion(XmlElement assertion)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var statements = GetDirectChildren(assertion, "AttributeStatement", SamlAssertionNs);
        foreach (var stmt in statements)
        {
            var attrs = GetDirectChildren(stmt, "Attribute", SamlAssertionNs);
            foreach (var attr in attrs)
            {
                var name = attr.GetAttribute("Name");
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                var values = GetDirectChildren(attr, "AttributeValue", SamlAssertionNs)
                    .Select(v => v.InnerText.Trim())
                    .Where(v => !string.IsNullOrEmpty(v))
                    .ToList();

                if (values.Count == 0)
                    continue;

                if (!map.TryGetValue(name, out var existing))
                {
                    existing = [];
                    map[name] = existing;
                }
                existing.AddRange(values);
            }
        }

        return map;
    }

    private static string? GetAttributeValue(Dictionary<string, List<string>> map, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        return map.TryGetValue(name.Trim(), out var list) && list.Count > 0 ? list[0] : null;
    }

    private static XmlElement? FindDirectSubjectConfirmationData(XmlElement subjectNode)
    {
        var confirmations = GetDirectChildren(subjectNode, "SubjectConfirmation", SamlAssertionNs);
        foreach (var conf in confirmations)
        {
            var scd = GetSingleDirectChild(conf, "SubjectConfirmationData", SamlAssertionNs);
            if (scd is not null)
                return scd;
        }
        return null;
    }

    private static List<XmlElement> GetDirectChildren(XmlElement parent, string localName, string namespaceUri)
    {
        var list = new List<XmlElement>();
        foreach (XmlNode node in parent.ChildNodes)
        {
            if (node is XmlElement el
                && string.Equals(el.LocalName, localName, StringComparison.Ordinal)
                && string.Equals(el.NamespaceURI, namespaceUri, StringComparison.Ordinal))
            {
                list.Add(el);
            }
        }
        return list;
    }

    private static XmlElement? GetSingleDirectChild(XmlElement parent, string localName, string namespaceUri)
    {
        var list = GetDirectChildren(parent, localName, namespaceUri);
        return list.Count == 1 ? list[0] : null;
    }

    private static string? GetDirectChildText(XmlElement parent, string localName, string namespaceUri)
        => NullIfWhiteSpace(GetSingleDirectChild(parent, localName, namespaceUri)?.InnerText);

    private static DateTime? ParseSamlUtc(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        return DateTimeOffset.TryParse(
            raw.Trim(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var dto)
            ? dto.UtcDateTime
            : null;
    }

    private static string? NullIfWhiteSpace(string? val)
        => string.IsNullOrWhiteSpace(val) ? null : val.Trim();
}
