using Discovery.Core.Cqrs;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Discovery.Tests;

public class DeployTokenDeliveryServiceTests
{
    private static readonly Guid TokenId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid InstanceId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private const string RawToken = "mdz_deploy_abcDEF123456";

    private static DeployToken NewToken() => new()
    {
        Id = TokenId,
        ClientId = Guid.NewGuid(),
        SiteId = Guid.NewGuid(),
        TokenHash = "hash",
        TokenPrefix = RawToken[..12],
        Description = "test",
        ExpiresAt = DateTime.UtcNow.AddHours(1),
        CreatedAt = DateTime.UtcNow,
        UsedCount = 0,
        MaxUses = 1,
    };

    [Test]
    public async Task DeliverAsync_ValidTokenWithoutSettings_ReturnsCompleteDelivery()
    {
        var token = NewToken();
        var tokenService = new StubDeployTokenService { OnGetValidatedById = (id, raw) => id == TokenId && raw == RawToken ? token : null };
        var repo = new StubDeployTokenRepository { ById = token };
        var logger = new CapturingLogger<DeployTokenDeliveryService>();
        var service = CreateService(tokenService, repo, logger, server: "rmm.example.com:8443", scheme: "https");

        var result = await service.DeliverAsync(TokenId, RawToken, null);

        Assert.That(result.IsSuccess, Is.True, string.Join(" | ", result.Errors.Select(e => e.Message)));

        var dto = result.Value!;
        var expectedCode = $"{RawToken}@rmm.example.com:8443";
        Assert.Multiple(() =>
        {
            Assert.That(dto.TokenId, Is.EqualTo(TokenId));
            Assert.That(dto.ServerUrl, Is.EqualTo("https://rmm.example.com:8443"));
            Assert.That(dto.InstanceId, Is.EqualTo(InstanceId));
            Assert.That(dto.EnrollmentCode, Is.EqualTo(expectedCode));
            Assert.That(dto.FileContent, Is.EqualTo(expectedCode));
            Assert.That(dto.FileName, Is.EqualTo("discovery-agent.dagent"));
            Assert.That(dto.DeepLink, Is.EqualTo("discovery-agent://enroll?v=1&code=" + Uri.EscapeDataString(expectedCode)));
            Assert.That(dto.InstallCommand, Does.Contain("-Enrollment '" + expectedCode + "'"));
            Assert.That(dto.InstallCommand, Does.Contain("-UseDefaults"));
            Assert.That(dto.InstallCommand, Does.Contain("https://rmm.example.com:8443/api/v1/agent-install/install.ps1"));
            Assert.That(dto.ScriptContent, Does.Contain("[string]$Enrollment = '" + expectedCode + "'"));
            Assert.That(dto.ScriptContent, Does.Contain("[string]$Channel = 'online'"));
            Assert.That(dto.ScriptContent, Does.Contain("[int]$DownloadTimeoutSec = 600"));
            Assert.That(dto.ScriptSha256, Is.EqualTo(AgentInstallScript.ComputeSha256(dto.ScriptContent)));
            Assert.That(dto.ScriptSha256, Has.Length.EqualTo(64));
            Assert.That(dto.Defaults, Is.EqualTo(DeployScriptPolicy.Defaults));
            Assert.That(dto.Limits.Channel.Values, Is.EqualTo(new[] { "online", "offline" }));
            Assert.That(dto.Limits.RetryCount.Min, Is.EqualTo(0));
        });

        Assert.That(tokenService.GetValidatedByIdCalls, Is.EqualTo(1));
        Assert.That(tokenService.TryUseCalls, Is.EqualTo(0), "delivery must not consume the token");
    }

    [Test]
    public async Task DeliverAsync_WithSettings_ReflectsSettingsButKeepsCanonicalDefaults()
    {
        var token = NewToken();
        var tokenService = new StubDeployTokenService { OnGetValidatedById = (_, _) => token };
        var service = CreateService(tokenService, new StubDeployTokenRepository { ById = token });

        var settings = new DeployTokenDeliverySettings
        {
            Channel = "offline",
            InstallDir = @"D:\Apps\Discovery",
            DownloadTimeoutSec = 900,
            InstallTimeoutSec = 3600,
            RetryCount = 5,
            RetryIntervalSec = 15,
            VerboseLog = true,
        };

        var result = await service.DeliverAsync(TokenId, RawToken, settings);

        Assert.That(result.IsSuccess, Is.True);
        var dto = result.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(dto.ScriptContent, Does.Contain("[string]$Channel = 'offline'"));
            Assert.That(dto.ScriptContent, Does.Contain(@"[string]$InstallDir = 'D:\Apps\Discovery'"));
            Assert.That(dto.ScriptContent, Does.Contain("[int]$DownloadTimeoutSec = 900"));
            Assert.That(dto.ScriptContent, Does.Contain("[int]$InstallTimeoutSec = 3600"));
            Assert.That(dto.ScriptContent, Does.Contain("[int]$RetryCount = 5"));
            Assert.That(dto.ScriptContent, Does.Contain("[int]$RetryIntervalSec = 15"));
            Assert.That(dto.ScriptContent, Does.Contain("$script:VerboseDefault = $true"));
            Assert.That(dto.InstallCommand, Does.Contain("-Channel 'offline'"));
            Assert.That(dto.InstallCommand, Does.Contain("-VerboseLog"));
            Assert.That(dto.InstallCommand, Does.Not.Contain("-UseDefaults"));
            Assert.That(dto.Defaults, Is.EqualTo(DeployScriptPolicy.Defaults),
                "defaults in the response are the canonical ones, not the applied settings");
            Assert.That(dto.Defaults.Channel, Is.EqualTo("online"));
        });
    }

    [Test]
    public async Task DeliverAsync_InvalidSettings_ReturnsValidationFailure()
    {
        var token = NewToken();
        var tokenService = new StubDeployTokenService { OnGetValidatedById = (_, _) => token };
        var service = CreateService(tokenService, new StubDeployTokenRepository { ById = token });

        var result = await service.DeliverAsync(TokenId, RawToken, new DeployTokenDeliverySettings
        {
            Channel = "offline",
            DownloadTimeoutSec = 5,
            RetryCount = 99,
        });

        Assert.That(result.IsFailure, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(result.Errors.All(e => e.Code == "Validation"), Is.True);
            Assert.That(result.Errors.Select(e => e.Field), Does.Contain("settings.downloadTimeoutSec"));
            Assert.That(result.Errors.Select(e => e.Field), Does.Contain("settings.retryCount"));
        });
    }

    [Test]
    public async Task DeliverAsync_EmptyRawToken_ReturnsUnauthorized()
    {
        var tokenService = new StubDeployTokenService { OnGetValidatedById = (_, _) => NewToken() };
        var repo = new StubDeployTokenRepository { ById = NewToken() };
        var service = CreateService(tokenService, repo);

        var result = await service.DeliverAsync(TokenId, "   ", null);

        Assert.That(result.IsFailure, Is.True);
        Assert.That(result.Errors.Single().Code, Is.EqualTo("Unauthorized"));
        Assert.That(tokenService.GetValidatedByIdCalls, Is.EqualTo(0));
    }

    [Test]
    public async Task DeliverAsync_UnknownTokenId_ReturnsNotFound()
    {
        var tokenService = new StubDeployTokenService { OnGetValidatedById = (_, _) => null };
        var repo = new StubDeployTokenRepository { ById = null };
        var service = CreateService(tokenService, repo);

        var result = await service.DeliverAsync(TokenId, RawToken, null);

        Assert.That(result.IsFailure, Is.True);
        Assert.That(result.Errors.Single().Code, Is.EqualTo("NotFound"));
        Assert.That(repo.GetByIdCalls, Is.EqualTo(1));
    }

    [Test]
    public async Task DeliverAsync_ExistingTokenWithWrongSecret_ReturnsUnauthorized()
    {
        var tokenService = new StubDeployTokenService { OnGetValidatedById = (_, _) => null };
        var repo = new StubDeployTokenRepository { ById = NewToken() };
        var service = CreateService(tokenService, repo);

        var result = await service.DeliverAsync(TokenId, "mdz_deploy_wrong", null);

        Assert.That(result.IsFailure, Is.True);
        Assert.That(result.Errors.Single().Code, Is.EqualTo("Unauthorized"));
    }

    [Test]
    public async Task DeliverAsync_DoesNotConsumeToken_AndLogsNoSecret()
    {
        var token = NewToken();
        var tokenService = new StubDeployTokenService { OnGetValidatedById = (_, _) => token };
        var logger = new CapturingLogger<DeployTokenDeliveryService>();
        var service = CreateService(tokenService, new StubDeployTokenRepository { ById = token }, logger);

        var result = await service.DeliverAsync(TokenId, RawToken, null);

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(tokenService.TryUseCalls, Is.EqualTo(0));
        Assert.That(logger.Messages, Is.Not.Empty);
        var allLogs = string.Join("\n", logger.Messages);
        Assert.Multiple(() =>
        {
            Assert.That(allLogs, Does.Not.Contain(RawToken));
            Assert.That(allLogs, Does.Not.Contain(result.Value!.EnrollmentCode));
            Assert.That(allLogs, Does.Not.Contain("discovery-agent://enroll"));
            Assert.That(allLogs, Does.Contain(TokenId.ToString()));
        });
    }

    [Test]
    public async Task DeliverAsync_NormalizesTheConfiguredPublicOrigin()
    {
        var token = NewToken();
        var tokenService = new StubDeployTokenService { OnGetValidatedById = (_, _) => token };

        // Configuração legada com /api/ e barra final: serverUrl do convite é só a origem.
        var service = CreateService(tokenService, new StubDeployTokenRepository { ById = token },
            server: "rmm.example.com:8443/api/", scheme: "http");

        var result = await service.DeliverAsync(TokenId, RawToken, null);

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(result.Value!.ServerUrl, Is.EqualTo("http://rmm.example.com:8443"));
        Assert.That(result.Value.EnrollmentCode, Is.EqualTo($"{RawToken}@http://rmm.example.com:8443"));
    }

    [Test]
    public async Task DeliverAsync_MissingPublicServerConfiguration_Throws()
    {
        var token = NewToken();
        var service = CreateService(
            new StubDeployTokenService { OnGetValidatedById = (_, _) => token },
            new StubDeployTokenRepository { ById = token },
            server: null, scheme: "https");

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await service.DeliverAsync(TokenId, RawToken, null));
    }

    [Test]
    public void BuildPublicInstallScript_IsGeneric_AndUsesTheConfiguredOrigin()
    {
        var service = CreateService(new StubDeployTokenService(), new StubDeployTokenRepository(),
            server: "rmm.example.com:8443", scheme: "https");

        var script = service.BuildPublicInstallScript();

        Assert.Multiple(() =>
        {
            Assert.That(script, Does.Contain("[string]$Enrollment = ''"));
            Assert.That(script, Does.Contain("[string]$Channel = 'online'"));
            Assert.That(script, Does.Contain("[string]$ServerUrl = 'https://rmm.example.com:8443'"));
            Assert.That(script, Does.Not.Contain("mdz_deploy"));
            Assert.That(script, Does.Not.Contain("{{"));
        });
    }

    private static DeployTokenDeliveryService CreateService(
        StubDeployTokenService tokenService,
        StubDeployTokenRepository repo,
        CapturingLogger<DeployTokenDeliveryService>? logger = null,
        string? server = "rmm.example.com:8443",
        string? scheme = "https")
    {
        var values = new Dictionary<string, string?>();
        if (server is not null) values["AgentPackage:PublicApiServer"] = server;
        if (scheme is not null) values["AgentPackage:PublicApiScheme"] = scheme;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        return new DeployTokenDeliveryService(
            tokenService,
            repo,
            new StubServerConfigurationRepository(InstanceId),
            configuration,
            logger ?? new CapturingLogger<DeployTokenDeliveryService>());
    }

    private sealed class StubDeployTokenService : IDeployTokenService
    {
        public Func<Guid, string, DeployToken?> OnGetValidatedById { get; set; } = (_, _) => null;
        public int GetValidatedByIdCalls { get; private set; }
        public int TryUseCalls { get; private set; }

        public Task<DeployToken?> GetValidatedByIdAsync(Guid tokenId, string rawToken)
        {
            GetValidatedByIdCalls++;
            return Task.FromResult(OnGetValidatedById(tokenId, rawToken));
        }

        public Task<DeployToken?> TryUseTokenAsync(string rawToken)
        {
            TryUseCalls++;
            throw new InvalidOperationException("Delivery must not consume the token.");
        }

        public Task<DeployToken?> GetValidatedAsync(string rawToken, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RevokeTokenAsync(Guid tokenId) => throw new NotSupportedException();
        public Task<(DeployToken Token, string RawToken)> CreateTokenAsync(Guid clientId, Guid siteId, string? description, int? expiresInHours = null, bool multiUse = false) => throw new NotSupportedException();
        public Task<(DeployToken Token, string RawToken)> CreateZeroTouchTokenAsync(Guid clientId, Guid siteId) => throw new NotSupportedException();
    }

    private sealed class StubDeployTokenRepository : IDeployTokenRepository
    {
        public DeployToken? ById { get; set; }
        public int GetByIdCalls { get; private set; }

        public Task<DeployToken?> GetByIdAsync(Guid id)
        {
            GetByIdCalls++;
            return Task.FromResult(ById);
        }

        public Task<DeployToken?> GetByTokenHashAsync(string tokenHash) => throw new NotSupportedException();
        public Task<DeployToken?> GetActiveByTokenHashAsync(string tokenHash, DateTime now, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DeployToken> CreateAsync(DeployToken token) => throw new NotSupportedException();
        public Task<DeployToken?> TryUseByTokenHashAsync(string tokenHash, DateTime now) => throw new NotSupportedException();
        public Task RevokeAsync(Guid id) => throw new NotSupportedException();
        public Task<IEnumerable<DeployToken>> GetByClientSiteAsync(Guid clientId, Guid siteId) => throw new NotSupportedException();
    }

    private sealed class StubServerConfigurationRepository(Guid instanceId) : IServerConfigurationRepository
    {
        private readonly ServerConfiguration _server = new() { Id = instanceId };

        public Task<ServerConfiguration?> GetAsync() => Task.FromResult<ServerConfiguration?>(_server);
        public Task<ServerConfiguration> GetOrCreateDefaultAsync() => Task.FromResult(_server);
        public Task UpdateAsync(ServerConfiguration config) => Task.CompletedTask;
        public Task<bool> ExistsAsync() => Task.FromResult(true);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }
    }
}
