using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Discovery.Core.Configuration;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Interfaces.Portal;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;

namespace Discovery.Infrastructure.Services.Portal;

public class PortalJwtService : IPortalJwtService
{
    private readonly RsaSecurityKey _signingKey;
    private readonly RsaSecurityKey _validationKey;
    private readonly PortalJwtOptions _options;

    public PortalJwtService(IConfiguration configuration, IHostEnvironment environment)
    {
        var section = configuration.GetSection(PortalJwtOptions.SectionName);
        _options = new PortalJwtOptions
        {
            Issuer = section.GetValue<string>("Issuer") ?? "Discovery",
            Audience = section.GetValue<string>("Audience") ?? "Discovery.Portal",
            AccessTokenExpirationMinutes = Math.Max(1, section.GetValue<int?>("AccessTokenExpirationMinutes") ?? 15),
            WebRefreshTokenExpirationDays = Math.Max(1, section.GetValue<int?>("WebRefreshTokenExpirationDays") ?? 7),
            AgentRefreshTokenExpirationDays = Math.Max(1, section.GetValue<int?>("AgentRefreshTokenExpirationDays") ?? 30),
            MaxSessionLifetimeDays = Math.Max(1, section.GetValue<int?>("MaxSessionLifetimeDays") ?? 90),
            AdAssertedRefreshHours = Math.Max(1, section.GetValue<int?>("AdAssertedRefreshHours") ?? 12),
            RefreshGracePeriodSeconds = Math.Max(0, section.GetValue<int?>("RefreshGracePeriodSeconds") ?? 30),
            PrivateKeyPath = section.GetValue<string>("PrivateKeyPath")
                ?? configuration.GetValue<string>("Authentication:Jwt:PrivateKeyPath"),
            PublicKeyPath = section.GetValue<string>("PublicKeyPath")
                ?? configuration.GetValue<string>("Authentication:Jwt:PublicKeyPath")
        };

        (_signingKey, _validationKey) = LoadOrGenerateKeys(
            _options.PrivateKeyPath,
            _options.PublicKeyPath,
            environment.IsDevelopment());
    }

    public string GeneratePortalAccessToken(ClientUser user, ClientUserSession session, Guid? agentId = null)
    {
        var authMethod = string.IsNullOrWhiteSpace(session.AuthMethod) ? "oidc" : session.AuthMethod;
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.Jti, session.Id.ToString()),
            new("actor_type", "client_user"),
            new("client_id", user.ClientId.ToString()),
            new("portal_role", string.IsNullOrWhiteSpace(user.PortalRole) ? "member" : user.PortalRole),
            new("amr", authMethod),
            new(JwtRegisteredClaimNames.Email, user.Email),
            new("name", user.FullName)
        };

        var effectiveAgentId = agentId ?? session.AgentId;
        if (effectiveAgentId.HasValue && effectiveAgentId.Value != Guid.Empty)
        {
            claims.Add(new Claim("agent_id", effectiveAgentId.Value.ToString()));
        }

        var credentials = new SigningCredentials(_signingKey, SecurityAlgorithms.RsaSha256);
        var now = DateTime.UtcNow;

        var token = new JwtSecurityToken(
            issuer: _options.Issuer,
            audience: _options.Audience,
            claims: claims,
            notBefore: now,
            expires: now.AddMinutes(_options.AccessTokenExpirationMinutes),
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public (byte[] tokenBytes, string tokenBase64, string tokenHash) GenerateRefreshToken()
    {
        var bytes = new byte[32];
        RandomNumberGenerator.Fill(bytes);
        var b64 = Convert.ToBase64String(bytes);
        var hash = ComputeTokenHash(b64);
        return (bytes, b64, hash);
    }

    public ClaimsPrincipal? ValidatePortalToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;

        var handler = new JwtSecurityTokenHandler
        {
            MapInboundClaims = false
        };

        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = _options.Issuer,
            ValidateAudience = true,
            ValidAudience = _options.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = _validationKey,
            ValidateLifetime = true,
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            ClockSkew = TimeSpan.FromSeconds(30)
        };

        try
        {
            var principal = handler.ValidateToken(token, parameters, out _);
            var actorType = principal.FindFirst("actor_type")?.Value;
            if (!string.Equals(actorType, "client_user", StringComparison.Ordinal))
                return null;

            return principal;
        }
        catch
        {
            return null;
        }
    }

    public string ComputeTokenHash(string token)
        => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static (RsaSecurityKey signing, RsaSecurityKey validation) LoadOrGenerateKeys(
        string? privateKeyPath,
        string? publicKeyPath,
        bool isDevelopment)
    {
        if (!string.IsNullOrWhiteSpace(privateKeyPath) && File.Exists(privateKeyPath)
            && !string.IsNullOrWhiteSpace(publicKeyPath) && File.Exists(publicKeyPath))
        {
            var privateRsa = RSA.Create();
            privateRsa.ImportFromPem(File.ReadAllText(privateKeyPath));

            var publicRsa = RSA.Create();
            publicRsa.ImportFromPem(File.ReadAllText(publicKeyPath));

            return (new RsaSecurityKey(privateRsa), new RsaSecurityKey(publicRsa));
        }

        if (!isDevelopment)
        {
            var missing = new List<string>();
            if (string.IsNullOrWhiteSpace(privateKeyPath)) missing.Add("Authentication:PortalJwt:PrivateKeyPath");
            else if (!File.Exists(privateKeyPath)) missing.Add($"PrivateKey file not found: {privateKeyPath}");
            if (string.IsNullOrWhiteSpace(publicKeyPath)) missing.Add("Authentication:PortalJwt:PublicKeyPath");
            else if (!File.Exists(publicKeyPath)) missing.Add($"PublicKey file not found: {publicKeyPath}");

            throw new InvalidOperationException(
                $"Portal JWT RSA keys are required in production but are missing. Missing: {string.Join(", ", missing)}");
        }

        var tempRsa = RSA.Create(2048);
        var signingKey = new RsaSecurityKey(tempRsa);
        var validationRsa = RSA.Create();
        validationRsa.ImportRSAPublicKey(tempRsa.ExportRSAPublicKey(), out _);
        return (signingKey, new RsaSecurityKey(validationRsa));
    }
}
