using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NATS.Jwt;
using NATS.NKeys;

namespace Discovery.Infrastructure.Services;

public class NatsCredentialsService : INatsCredentialsService
{
    private const string PublishHeartbeat = "heartbeat";
    private const string PublishResult = "result";
    private const string PublishHardware = "hardware";
    private const string PublishRemoteDebugLog = "remote-debug.log";
    private const string SubscribeCommand = "command";
    private const string SubscribeSyncPing = "sync.ping";
    private const string SubscribeP2pDiscovery = "p2p.discovery";

    private readonly IAgentRepository _agentRepository;
    private readonly ISiteRepository _siteRepository;
    private readonly IConfigurationService _configurationService;
    private readonly IConfiguration _configuration;
    private readonly ILogger<NatsCredentialsService> _logger;
    private readonly INatsTenantStreamProvisioner? _streamProvisioner;

    public NatsCredentialsService(
        IAgentRepository agentRepository,
        ISiteRepository siteRepository,
        IConfigurationService configurationService,
        IConfiguration configuration,
        ILogger<NatsCredentialsService> logger,
        INatsTenantStreamProvisioner? streamProvisioner = null)
    {
        _agentRepository = agentRepository;
        _siteRepository = siteRepository;
        _configurationService = configurationService;
        _configuration = configuration;
        _logger = logger;
        _streamProvisioner = streamProvisioner;
    }

    public async Task<NatsCredentialsResponse> IssueForAgentAsync(Guid agentId, CancellationToken ct = default)
    {
        var agent = await _agentRepository.GetByIdAsync(agentId)
            ?? throw new InvalidOperationException($"Agent '{agentId}' not found.");
        var site = await _siteRepository.GetByIdAsync(agent.SiteId)
            ?? throw new InvalidOperationException($"Site '{agent.SiteId}' not found for agent.");

        var config = await _configurationService.GetServerConfigAsync();
        EnsureEnabled(config);
        await EnsureTenantStreamsBestEffortAsync(site.ClientId, ct);

        var ttlMinutes = Math.Max(1, config.NatsAgentJwtTtlMinutes);
        var subjects = BuildAgentSubjects(site.ClientId, site.Id, agent.Id);

        return IssueCredentials(
            ttlMinutes: ttlMinutes,
            publishSubjects: subjects.Publish.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            subscribeSubjects: subjects.Subscribe.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            traceLabel: $"agent:{agent.Id}");
    }

    public async Task<(string Jwt, DateTime ExpiresAtUtc)> IssueUserJwtForAgentAsync(string userPublicKey, Guid agentId, CancellationToken ct = default)
    {
        var agent = await _agentRepository.GetByIdAsync(agentId)
            ?? throw new InvalidOperationException($"Agent '{agentId}' not found.");
        var site = await _siteRepository.GetByIdAsync(agent.SiteId)
            ?? throw new InvalidOperationException($"Site '{agent.SiteId}' not found for agent.");

        var config = await _configurationService.GetServerConfigAsync();
        EnsureEnabled(config);
        await EnsureTenantStreamsBestEffortAsync(site.ClientId, ct);

        var subjects = BuildAgentSubjects(site.ClientId, site.Id, agent.Id);
        return IssueUserJwtForPublicKey(
            userPublicKey,
            config.NatsAgentJwtTtlMinutes,
            subjects.Publish,
            subjects.Subscribe,
            $"agent:{agent.Id}");
    }

    private async Task EnsureTenantStreamsBestEffortAsync(Guid clientId, CancellationToken ct)
    {
        if (_streamProvisioner is null)
            return;

        try
        {
            await _streamProvisioner.EnsureTenantFanoutStreamAsync(clientId, ct);
            await _streamProvisioner.EnsureTenantSupportChatStreamAsync(clientId, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Best-effort JetStream stream bootstrap failed while issuing NATS credentials for client {ClientId}.",
                clientId);
        }
    }

    public async Task<(string Jwt, DateTime ExpiresAtUtc)> IssueUserJwtForUserAsync(
        string userPublicKey,
        Guid userId,
        UserScopeAccess scopeAccess,
        CancellationToken ct = default,
        UserScopeAccess? remoteDebugScopeAccess = null)
    {
        var config = await _configurationService.GetServerConfigAsync();
        EnsureEnabled(config);

        var subscribeSubjects = await BuildDashboardSubjectsAsync(scopeAccess, null, null, remoteDebugScopeAccess, ct);
        return IssueUserJwtForPublicKey(
            userPublicKey,
            config.NatsUserJwtTtlMinutes,
            Array.Empty<string>(),
            subscribeSubjects.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            $"user:{userId}");
    }

    public async Task<NatsCredentialsResponse> IssueForUserAsync(
        Guid userId,
        UserScopeAccess scopeAccess,
        Guid? clientId,
        Guid? siteId,
        CancellationToken ct = default,
        UserScopeAccess? remoteDebugScopeAccess = null,
        IReadOnlyList<string>? remoteDebugPublishSubjects = null,
        IReadOnlyList<string>? remoteDebugSubscribeSubjects = null)
    {
        var config = await _configurationService.GetServerConfigAsync();
        EnsureEnabled(config);

        var resolvedClientId = clientId;
        var resolvedSiteId = siteId;

        if (resolvedSiteId.HasValue && !resolvedClientId.HasValue)
        {
            var site = await _siteRepository.GetByIdAsync(resolvedSiteId.Value);
            if (site is not null)
                resolvedClientId = site.ClientId;
        }

        if (!scopeAccess.HasGlobalAccess)
        {
            if (resolvedSiteId.HasValue)
            {
                var hasSiteAccess = scopeAccess.AllowedSiteIds.Contains(resolvedSiteId.Value);
                var hasClientAccess = resolvedClientId.HasValue
                    && scopeAccess.AllowedClientIds.Contains(resolvedClientId.Value);

                if (!hasSiteAccess && !hasClientAccess)
                    throw new InvalidOperationException("User does not have access to the requested site.");
            }
            else if (resolvedClientId.HasValue)
            {
                if (!scopeAccess.AllowedClientIds.Contains(resolvedClientId.Value))
                    throw new InvalidOperationException("User does not have access to the requested client.");
            }
            // No explicit scope requested: leave resolvedClientId/siteId null so that
            // BuildDashboardSubjectsAsync iterates all AllowedClientIds/AllowedSiteIds.
        }

        // Publish: por padrao o usuario do dashboard NAO publica. A unica
        // excecao e o canal de controle do debug remoto, escopado ao agente da
        // sessao (subject literal informado pelo handler de credenciais).
        var publishSubjects = new List<string>();
        if (remoteDebugPublishSubjects is not null)
        {
            publishSubjects.AddRange(remoteDebugPublishSubjects
                .Where(subject => !string.IsNullOrWhiteSpace(subject))
                .Select(subject => subject.Trim()));
        }

        var subscribeSubjects = await BuildDashboardSubjectsAsync(scopeAccess, resolvedClientId, resolvedSiteId, remoteDebugScopeAccess, ct);
        if (remoteDebugSubscribeSubjects is not null)
        {
            subscribeSubjects = subscribeSubjects
                .Concat(remoteDebugSubscribeSubjects.Where(subject => !string.IsNullOrWhiteSpace(subject)).Select(subject => subject.Trim()))
                .ToList();
        }

        var ttlMinutes = Math.Max(1, config.NatsUserJwtTtlMinutes);

        return IssueCredentials(
            ttlMinutes: ttlMinutes,
            publishSubjects: publishSubjects.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            subscribeSubjects: subscribeSubjects.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            traceLabel: $"user:{userId}");
    }

    private NatsCredentialsResponse IssueCredentials(
        int ttlMinutes,
        IReadOnlyList<string> publishSubjects,
        IReadOnlyList<string> subscribeSubjects,
        string traceLabel)
    {
        var accountSeedPlain = _configuration["Nats:AccountSeed"];
        if (string.IsNullOrWhiteSpace(accountSeedPlain))
            throw new InvalidOperationException("NATS account seed is not configured (Nats:AccountSeed).");

        var accountKeyPair = KeyPair.FromSeed(accountSeedPlain);
        var userKeyPair = KeyPair.CreatePair(PrefixByte.User);

        var now = DateTime.UtcNow;
        var expiresAtUtc = now.AddMinutes(ttlMinutes);
        var targetAccount = ResolveAuthCalloutTargetAccount();

        var claims = NatsJwt.NewUserClaims(userKeyPair.GetPublicKey());
        claims.Name = traceLabel;
        claims.Expires = new DateTimeOffset(expiresAtUtc);
        claims.Audience = targetAccount;

        if (publishSubjects.Count > 0)
            claims.User.Pub.Allow = publishSubjects.ToList();
        if (subscribeSubjects.Count > 0)
            claims.User.Sub.Allow = subscribeSubjects.ToList();

        var jwt = NatsJwt.EncodeUserClaims(claims, accountKeyPair);

        _logger.LogInformation("NATS credentials issued for {Trace}. Exp={ExpUtc}", traceLabel, expiresAtUtc);

        return new NatsCredentialsResponse(
            Jwt: jwt,
            NkeySeed: userKeyPair.GetSeed(),
            PublicKey: userKeyPair.GetPublicKey(),
            ExpiresAtUtc: expiresAtUtc,
            PublishSubjects: publishSubjects.ToArray(),
            SubscribeSubjects: subscribeSubjects.ToArray());
    }

    private (string Jwt, DateTime ExpiresAtUtc) IssueUserJwtForPublicKey(
        string userPublicKey,
        int ttlMinutes,
        IReadOnlyList<string> publishSubjects,
        IReadOnlyList<string> subscribeSubjects,
        string traceLabel)
    {
        var accountSeedPlain = _configuration["Nats:AccountSeed"];
        if (string.IsNullOrWhiteSpace(accountSeedPlain))
            throw new InvalidOperationException("NATS account seed is not configured (Nats:AccountSeed).");

        var accountKeyPair = KeyPair.FromSeed(accountSeedPlain);

        var now = DateTime.UtcNow;
        var expiresAtUtc = now.AddMinutes(Math.Max(1, ttlMinutes));
        var targetAccount = ResolveAuthCalloutTargetAccount();

        var claims = NatsJwt.NewUserClaims(userPublicKey);
        claims.Name = traceLabel;
        claims.Expires = new DateTimeOffset(expiresAtUtc);
        claims.Audience = targetAccount;

        if (publishSubjects.Count > 0)
            claims.User.Pub.Allow = publishSubjects.ToList();
        if (subscribeSubjects.Count > 0)
            claims.User.Sub.Allow = subscribeSubjects.ToList();

        var jwt = NatsJwt.EncodeUserClaims(claims, accountKeyPair);
        _logger.LogInformation("NATS callout JWT issued for {Trace}. Exp={ExpUtc}", traceLabel, expiresAtUtc);

        return (jwt, expiresAtUtc);
    }

    private static (IReadOnlyList<string> Publish, IReadOnlyList<string> Subscribe) BuildAgentSubjects(
        Guid clientId,
        Guid siteId,
        Guid agentId)
    {
        var publishSubjects = new List<string>();
        var subscribeSubjects = new List<string>();

        publishSubjects.Add(NatsSubjectBuilder.AgentSubject(clientId, siteId, agentId, PublishHeartbeat));
        publishSubjects.Add(NatsSubjectBuilder.AgentSubject(clientId, siteId, agentId, PublishResult));
        publishSubjects.Add(NatsSubjectBuilder.AgentSubject(clientId, siteId, agentId, PublishHardware));
        publishSubjects.Add(NatsSubjectBuilder.AgentSubject(clientId, siteId, agentId, PublishRemoteDebugLog));
        // Canal UNICO de controle do debug remoto: o agente PUBLICA pong/closed
        // e ASSINA ping/setLevel no mesmo subject.
        publishSubjects.Add(NatsSubjectBuilder.RemoteDebugControlSubject(clientId, siteId, agentId));
        // Remote-session subjects use the canonical UUID format without hyphens,
        // matching RemoteSessionCommandHandlers and the agent NATS stream.
        publishSubjects.Add(
            $"tenant.{clientId:N}.site.{siteId:N}.agent.{agentId:N}.remote.session.>");
        var tenantFanoutStream = NatsSubjectBuilder.TenantFanoutStreamName(clientId);
        var globalFanoutStream = NatsSubjectBuilder.GlobalFanoutStreamName;
        var tenantSupportChatStream = NatsSubjectBuilder.TenantSupportChatStreamName(clientId);

        publishSubjects.Add("$JS.API.STREAM.NAMES");
        publishSubjects.Add($"$JS.API.STREAM.INFO.{tenantFanoutStream}");
        publishSubjects.Add($"$JS.API.CONSUMER.INFO.{tenantFanoutStream}.>");
        publishSubjects.Add($"$JS.API.CONSUMER.CREATE.{tenantFanoutStream}.>");
        publishSubjects.Add($"$JS.API.CONSUMER.MSG.NEXT.{tenantFanoutStream}.>");
        publishSubjects.Add($"$JS.ACK.{tenantFanoutStream}.>");

        publishSubjects.Add($"$JS.API.STREAM.INFO.{globalFanoutStream}");
        publishSubjects.Add($"$JS.API.CONSUMER.INFO.{globalFanoutStream}.>");
        publishSubjects.Add($"$JS.API.CONSUMER.CREATE.{globalFanoutStream}.>");
        publishSubjects.Add($"$JS.API.CONSUMER.MSG.NEXT.{globalFanoutStream}.>");
        publishSubjects.Add($"$JS.ACK.{globalFanoutStream}.>");

        // Chat de suporte: o agent publica as mensagens do usuário final e a
        // resposta ao convite; o consumer durável do stream isolado por tenant lê
        // as mensagens do atendente (replay sem perda após reconexão/restart).
        publishSubjects.Add(NatsSubjectBuilder.SupportChatAgentSubject(clientId, siteId, agentId));
        publishSubjects.Add($"$JS.API.STREAM.INFO.{tenantSupportChatStream}");
        publishSubjects.Add($"$JS.API.CONSUMER.INFO.{tenantSupportChatStream}.>");
        publishSubjects.Add($"$JS.API.CONSUMER.CREATE.{tenantSupportChatStream}.>");
        publishSubjects.Add($"$JS.API.CONSUMER.MSG.NEXT.{tenantSupportChatStream}.>");
        publishSubjects.Add($"$JS.ACK.{tenantSupportChatStream}.>");

        subscribeSubjects.Add(NatsSubjectBuilder.AgentSubject(clientId, siteId, agentId, SubscribeCommand));
        subscribeSubjects.Add(NatsSubjectBuilder.SiteAgentsCommandSubject(clientId, siteId));
        subscribeSubjects.Add(NatsSubjectBuilder.ClientAgentsCommandSubject(clientId));
        subscribeSubjects.Add(NatsSubjectBuilder.GlobalAgentsCommandSubject());
        subscribeSubjects.Add(NatsSubjectBuilder.ServerPongSubject());
        subscribeSubjects.Add(NatsSubjectBuilder.AgentSubject(clientId, siteId, agentId, SubscribeSyncPing));
        subscribeSubjects.Add(NatsSubjectBuilder.RemoteDebugControlSubject(clientId, siteId, agentId));
        subscribeSubjects.Add(NatsSubjectBuilder.SupportChatServerSubject(clientId, siteId, agentId));
        subscribeSubjects.Add(NatsSubjectBuilder.P2pClientEventsSubject(clientId));
#pragma warning disable CS0618 // P2pSiteDiscoverySubject é obsoleto mas necessário para compatibilidade com agents antigos
        subscribeSubjects.Add(NatsSubjectBuilder.P2pSiteDiscoverySubject(clientId, siteId));
#pragma warning restore CS0618
        // Remote-session subjects use the canonical UUID format without hyphens.
        // O agent precisa SUBSCREVER os subjects de input/control/term.in/files.req/
        // proxy.req/signal para receber interação do viewer (mouse, teclado, terminal,
        // arquivos, proxy). Sem isso, o NATS bloqueia a entrega (Permissions Violation).
        subscribeSubjects.Add(
            $"tenant.{clientId:N}.site.{siteId:N}.agent.{agentId:N}.remote.session.>");
        subscribeSubjects.Add("_INBOX.>");

        return (publishSubjects, subscribeSubjects);
    }

    public async Task<(string Jwt, string NkeySeed, DateTime ExpiresAtUtc)> IssueSessionCredentialsAsync(
        string[] publishSubjects,
        string[] subscribeSubjects,
        int ttlMinutes,
        string traceLabel,
        CancellationToken ct = default)
    {
        var config = await _configurationService.GetServerConfigAsync();
        EnsureEnabled(config);

        var accountSeedPlain = _configuration["Nats:AccountSeed"];
        if (string.IsNullOrWhiteSpace(accountSeedPlain))
            throw new InvalidOperationException("NATS account seed is not configured (Nats:AccountSeed).");

        var accountKeyPair = KeyPair.FromSeed(accountSeedPlain);
        var userKeyPair = KeyPair.CreatePair(PrefixByte.User);

        var now = DateTime.UtcNow;
        var expiresAtUtc = now.AddMinutes(Math.Max(1, ttlMinutes));
        var targetAccount = ResolveAuthCalloutTargetAccount();

        var claims = NatsJwt.NewUserClaims(userKeyPair.GetPublicKey());
        claims.Name = traceLabel;
        claims.Expires = new DateTimeOffset(expiresAtUtc);
        claims.Audience = targetAccount;

        if (publishSubjects.Length > 0)
            claims.User.Pub.Allow = publishSubjects.ToList();
        if (subscribeSubjects.Length > 0)
            claims.User.Sub.Allow = subscribeSubjects.ToList();

        var jwt = NatsJwt.EncodeUserClaims(claims, accountKeyPair);

        _logger.LogInformation(
            "NATS session credentials issued for {Trace}. Pub={PubCount} Sub={SubCount} Exp={ExpUtc}",
            traceLabel, publishSubjects.Length, subscribeSubjects.Length, expiresAtUtc);

        return (jwt, userKeyPair.GetSeed(), expiresAtUtc);
    }

    public async Task<(string Jwt, DateTime ExpiresAtUtc)> IssueSessionJwtForPublicKeyAsync(
        string userPublicKey,
        string[] publishSubjects,
        string[] subscribeSubjects,
        int ttlMinutes,
        string traceLabel,
        CancellationToken ct = default)
    {
        var config = await _configurationService.GetServerConfigAsync();
        EnsureEnabled(config);

        return IssueUserJwtForPublicKey(
            userPublicKey,
            ttlMinutes,
            publishSubjects,
            subscribeSubjects,
            traceLabel);
    }

    public async Task<NatsCredentialsResponse> IssueForClientUserAsync(
        Guid clientId,
        Guid clientUserId,
        CancellationToken ct = default)
    {
        if (clientId == Guid.Empty)
            throw new ArgumentException("ClientId inválido.", nameof(clientId));
        if (clientUserId == Guid.Empty)
            throw new ArgumentException("ClientUserId inválido.", nameof(clientUserId));

        var config = await _configurationService.GetServerConfigAsync();
        EnsureEnabled(config);

        var subscribeSubjects = new[]
        {
            NatsSubjectBuilder.PortalUserSubjectPrefix(clientId, clientUserId)
        };
        var ttlMinutes = Math.Max(1, config.NatsUserJwtTtlMinutes);

        return IssueCredentials(
            ttlMinutes: ttlMinutes,
            publishSubjects: Array.Empty<string>(),
            subscribeSubjects: subscribeSubjects,
            traceLabel: $"portal-user:{clientId}:{clientUserId}");
    }

    public async Task<(string Jwt, DateTime ExpiresAtUtc)> IssueUserJwtForClientUserAsync(
        string userPublicKey,
        Guid clientId,
        Guid clientUserId,
        CancellationToken ct = default)
    {
        if (clientId == Guid.Empty)
            throw new ArgumentException("ClientId inválido.", nameof(clientId));
        if (clientUserId == Guid.Empty)
            throw new ArgumentException("ClientUserId inválido.", nameof(clientUserId));

        var config = await _configurationService.GetServerConfigAsync();
        EnsureEnabled(config);

        var subscribeSubjects = new[]
        {
            NatsSubjectBuilder.PortalUserSubjectPrefix(clientId, clientUserId)
        };
        var ttlMinutes = Math.Max(1, config.NatsUserJwtTtlMinutes);

        return IssueUserJwtForPublicKey(
            userPublicKey,
            ttlMinutes,
            Array.Empty<string>(),
            subscribeSubjects,
            $"portal-user:{clientId}:{clientUserId}");
    }

    private string ResolveAuthCalloutTargetAccount()
    {
        var account = _configuration["Nats:AuthCallout:Account"];
        return string.IsNullOrWhiteSpace(account) ? "$G" : account.Trim();
    }

    private async Task<IReadOnlyList<string>> BuildDashboardSubjectsAsync(
        UserScopeAccess scopeAccess,
        Guid? clientId,
        Guid? siteId,
        UserScopeAccess? remoteDebugScopeAccess,
        CancellationToken ct)
    {
        var subjects = new List<string>();

        if (scopeAccess.HasGlobalAccess)
        {
            subjects.Add("tenant.*.site.*.dashboard.events");
            subjects.Add("tenant.*.dashboard.events");
            subjects.Add("tenant.unscoped.dashboard.events");
        }
        else if (siteId.HasValue && clientId.HasValue)
        {
            subjects.Add(NatsSubjectBuilder.DashboardSubject(clientId, siteId));
        }
        else if (clientId.HasValue)
        {
            subjects.Add($"tenant.{clientId}.site.*.dashboard.events");
            subjects.Add(NatsSubjectBuilder.DashboardSubject(clientId, null));
        }
        else
        {
            foreach (var allowedClientId in scopeAccess.AllowedClientIds)
            {
                subjects.Add($"tenant.{allowedClientId}.site.*.dashboard.events");
                subjects.Add(NatsSubjectBuilder.DashboardSubject(allowedClientId, null));
            }

            foreach (var allowedSiteId in scopeAccess.AllowedSiteIds)
            {
                var site = await _siteRepository.GetByIdAsync(allowedSiteId);
                if (site is null)
                    continue;
                subjects.Add(NatsSubjectBuilder.DashboardSubject(site.ClientId, site.Id));
            }
        }

        if (remoteDebugScopeAccess is not null)
            await AddRemoteDebugSubjectsAsync(subjects, remoteDebugScopeAccess, clientId, siteId, ct);

        if (subjects.Count > 0)
        {
            subjects.Add(NatsSubjectBuilder.ServerPongSubject());
            subjects.Add(NatsSubjectBuilder.BrandingUpdatedSubject());
        }

        return subjects;
    }

    private async Task AddRemoteDebugSubjectsAsync(
        List<string> subjects,
        UserScopeAccess remoteDebugScopeAccess,
        Guid? clientId,
        Guid? siteId,
        CancellationToken ct)
    {
        if (remoteDebugScopeAccess.HasGlobalAccess)
        {
            subjects.Add(BuildGlobalRemoteDebugSubject());
            return;
        }

        if (siteId.HasValue && clientId.HasValue)
        {
            var hasSiteAccess = remoteDebugScopeAccess.AllowedSiteIds.Contains(siteId.Value);
            var hasClientAccess = remoteDebugScopeAccess.AllowedClientIds.Contains(clientId.Value);

            if (hasSiteAccess || hasClientAccess)
                subjects.Add(BuildSiteRemoteDebugSubject(clientId.Value, siteId.Value));

            return;
        }

        if (clientId.HasValue)
        {
            if (remoteDebugScopeAccess.AllowedClientIds.Contains(clientId.Value))
                subjects.Add(BuildClientRemoteDebugSubject(clientId.Value));

            return;
        }

        foreach (var allowedClientId in remoteDebugScopeAccess.AllowedClientIds)
            subjects.Add(BuildClientRemoteDebugSubject(allowedClientId));

        foreach (var allowedSiteId in remoteDebugScopeAccess.AllowedSiteIds)
        {
            ct.ThrowIfCancellationRequested();
            var site = await _siteRepository.GetByIdAsync(allowedSiteId);
            if (site is null)
                continue;

            subjects.Add(BuildSiteRemoteDebugSubject(site.ClientId, site.Id));
        }
    }

    private static string BuildGlobalRemoteDebugSubject()
        => $"tenant.*.site.*.agent.*.{PublishRemoteDebugLog}";

    private static string BuildClientRemoteDebugSubject(Guid clientId)
        => $"tenant.{clientId}.site.*.agent.*.{PublishRemoteDebugLog}";

    private static string BuildSiteRemoteDebugSubject(Guid clientId, Guid siteId)
        => $"tenant.{clientId}.site.{siteId}.agent.*.{PublishRemoteDebugLog}";

    private static void EnsureEnabled(ServerConfiguration config)
    {
        if (!config.NatsAuthEnabled)
            throw new InvalidOperationException("NATS auth is disabled in server configuration.");
    }
}
