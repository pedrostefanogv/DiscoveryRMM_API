using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.AgentRegistration;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Mediator;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Cqrs.AgentRegistration;

/// <summary>
/// Handler para auto-registro de agent via deploy token.
/// Fluxo: valida o deploy token → (opcional) tenta recuperar agent existente pelo fingerprint
/// → cria o Agent no banco (ZeroTouchPending=true) → gera token mdz_ → retorna credenciais.
/// </summary>
public sealed class RegisterAgentFromDeployTokenCommandHandler(
    IDeployTokenService deployTokenService,
    IAgentRepository agentRepo,
    IAgentAuthService agentAuthService,
    ISiteRepository siteRepo,
    IConfigurationService configService,
    IRedisService redis,
    ILogger<RegisterAgentFromDeployTokenCommandHandler> logger,
    IAgentMessaging? messaging = null
) : IRequestHandler<RegisterAgentFromDeployTokenCommand, Result<AgentRegistrationResult>>
{
    private const string RecoveryLockKeyPrefix = "device-recovery:lock:";
    private static readonly TimeSpan RecoveryLockTtl = TimeSpan.FromSeconds(30);

    public async ValueTask<Result<AgentRegistrationResult>> Handle(
        RegisterAgentFromDeployTokenCommand cmd, CancellationToken ct)
    {
        // 1. Validar o deploy token e consumi-lo (uso único)
        var deployToken = await deployTokenService.TryUseTokenAsync(cmd.DeployToken);
        if (deployToken is null)
            return Result<AgentRegistrationResult>.Failure(
                [Error.Unauthorized("Deploy token inválido, expirado ou já utilizado.")]);

        if (!deployToken.ClientId.HasValue || !deployToken.SiteId.HasValue)
            return Result<AgentRegistrationResult>.Failure(
                [Error.Unauthorized("Deploy token sem escopo de cliente/site.")]);

        var clientId = deployToken.ClientId.Value;
        var siteId = deployToken.SiteId.Value;

        // 2. Validar que o site existe e pertence ao cliente do token
        var site = await siteRepo.GetByIdAsync(siteId);
        if (site is null || site.ClientId != clientId)
            return Result<AgentRegistrationResult>.Failure(
                [Error.NotFound("Site não encontrado ou não pertence ao cliente do token.")]);

        // 3. Fingerprint de hardware (Recuperação de Dispositivos)
        var fingerprintHash = DeviceFingerprint.ComputeHash(cmd.TpmEkHash, cmd.SmbiosUuid);

        // Lock distribuído por fingerprint: serializa registros simultâneos com o
        // mesmo fingerprint (ex.: deploy multi-uso em escala/laboratório), evitando
        // duplicação de agentes. Sem fingerprint, não há risco de duplicação por
        // fingerprint, então o lock é desnecessário.
        var lockKey = fingerprintHash is null ? null : RecoveryLockKeyPrefix + fingerprintHash;
        var lockAcquired = lockKey is null || await TryAcquireLockAsync(lockKey, ct);

        // Se outro registro com o mesmo fingerprint está em andamento, aguarda com
        // backoff curto e tenta re-adquirir o lock. Isso reduz a janela de duplicação
        // quando o deploy token é multi-uso e vários agents idênticos registram em paralelo.
        if (!lockAcquired)
        {
            for (var attempt = 1; attempt <= 3 && !lockAcquired; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), ct);
                lockAcquired = await TryAcquireLockAsync(lockKey!, ct);
            }
        }

        // Se ainda não conseguiu o lock (ex.: Redis indisponível ou lock preso), tenta
        // recuperar o agent que outro registro possa ter criado/reativado. Se não houver
        // match, prossegue sem lock (fallback) — em conflito real, o servidor cria novo.
        if (!lockAcquired)
        {
            var retry = await TryRecoverAsync(cmd, clientId, siteId, fingerprintHash, ct);
            if (retry is not null)
            {
                var (_, retryRaw) = await agentAuthService.CreateTokenAsync(
                    retry.Id, $"Auto-registro via deploy token ({deployToken.TokenPrefix}...)");
                return Result<AgentRegistrationResult>.Success(new AgentRegistrationResult(
                    Token: retryRaw, AgentId: retry.Id, ClientId: clientId, SiteId: retry.SiteId, Recovered: true));
            }
        }

        try
        {
            var recoveredAgent = await TryRecoverAsync(cmd, clientId, siteId, fingerprintHash, ct);

            Agent agent;
            bool recovered;
            if (recoveredAgent is not null)
            {
                agent = recoveredAgent;
                recovered = true;
                logger.LogInformation(
                    "Agent recuperado via fingerprint: AgentId={AgentId}, Hostname={Hostname}, ClientId={ClientId}",
                    agent.Id, cmd.Hostname, clientId);
            }
            else
            {
                // 4. Criar o Agent com ZeroTouchPending = true
                agent = new Agent
                {
                    SiteId = siteId,
                    Hostname = cmd.Hostname,
                    DisplayName = cmd.Hostname,
                    MacAddress = cmd.MacAddress,
                    ZeroTouchPending = true,
                    TpmEkHash = cmd.TpmEkHash,
                    SmbiosUuid = cmd.SmbiosUuid,
                    FingerprintHash = fingerprintHash
                };

                agent = await agentRepo.CreateAsync(agent);
                recovered = false;

                logger.LogInformation(
                    "Agent auto-registrado via deploy token: AgentId={AgentId}, Hostname={Hostname}, SiteId={SiteId}, ClientId={ClientId}",
                    agent.Id, cmd.Hostname, siteId, clientId);
            }

            // 5. Gerar token mdz_ para o agent (revoga tokens anteriores automaticamente)
            var (agentToken, rawToken) = await agentAuthService.CreateTokenAsync(
                agent.Id,
                $"Auto-registro via deploy token ({deployToken.TokenPrefix}...)");

            logger.LogInformation(
                "Token de agente gerado para AgentId={AgentId}, TokenId={TokenId}",
                agent.Id, agentToken.Id);

            // Best-effort: invalida caches de listagem e notifica o dashboard em tempo real
            // para que novos agentes (inclusive ZeroTouchPending=true) apareçam sem F5.
            try
            {
                await redis.DeleteAsync("agents:all-ids");
                await redis.DeleteAsync($"agents:by-site:{agent.SiteId:N}");
                await redis.DeleteAsync($"agents:by-client:{clientId:N}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Falha ao invalidar cache de listagem após registro do agente {AgentId}.", agent.Id);
            }

            if (messaging is not null)
            {
                try
                {
                    var dashboardEvent = DashboardEventMessage.Create(
                        "AgentRegistered",
                        new
                        {
                            AgentId = agent.Id,
                            ClientId = clientId,
                            SiteId = agent.SiteId,
                            Hostname = agent.Hostname,
                            DisplayName = agent.DisplayName,
                            ZeroTouchPending = agent.ZeroTouchPending,
                            Recovered = recovered,
                        },
                        clientId: clientId,
                        siteId: agent.SiteId);
                    await messaging.PublishDashboardEventAsync(dashboardEvent, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Falha ao publicar evento AgentRegistered para o agente {AgentId}.", agent.Id);
                }
            }

            // 6. Retornar credenciais
            return Result<AgentRegistrationResult>.Success(new AgentRegistrationResult(
                Token: rawToken,
                AgentId: agent.Id,
                ClientId: clientId,
                SiteId: agent.SiteId,
                Recovered: recovered
            ));
        }
        finally
        {
            // Só libera o lock se este registro o adquiriu (evita liberar o lock de outro).
            if (lockKey is not null && lockAcquired)
                await ReleaseLockAsync(lockKey, ct);
        }
    }

    private async Task<bool> TryAcquireLockAsync(string key, CancellationToken ct)
    {
        if (!redis.IsConnected)
            return true; // fallback: sem Redis, prossegue (aceitável)

        ct.ThrowIfCancellationRequested();
        try
        {
            return await redis.SetIfNotExistsAsync(key, Guid.NewGuid().ToString("N"), (int)RecoveryLockTtl.TotalSeconds);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falha ao adquirir lock de recuperação {Key}", key);
            return true; // fallback: prossegue sem lock
        }
    }

    private async Task ReleaseLockAsync(string key, CancellationToken ct)
    {
        if (!redis.IsConnected) return;
        ct.ThrowIfCancellationRequested();
        try
        {
            await redis.DeleteAsync(key);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falha ao liberar lock de recuperação {Key}", key);
        }
    }

    /// <summary>
    /// Tenta localizar um agent existente (mesmo cliente, incluindo soft-deleted) cujo fingerprint
    /// coincida. Se encontrado exatamente um, reativa e atualiza os dados. Se houver conflito
    /// (2+ agents), retorna null para que um novo agent seja criado.
    /// </summary>
    private async Task<Agent?> TryRecoverAsync(
        RegisterAgentFromDeployTokenCommand cmd,
        Guid clientId,
        Guid siteId,
        string? fingerprintHash,
        CancellationToken ct)
    {
        // Sem fingerprint → não há como recuperar.
        if (string.IsNullOrWhiteSpace(fingerprintHash))
            return null;

        // Recovery deve estar habilitado (Server > Client > Site).
        var serverConfig = await configService.GetServerConfigAsync();
        var clientConfig = await configService.GetClientConfigAsync(clientId);
        var siteConfig = await configService.GetSiteConfigAsync(siteId);
        var recoveryEnabled = siteConfig?.RecoveryEnabled ?? clientConfig?.RecoveryEnabled ?? serverConfig.RecoveryEnabled;
        if (!recoveryEnabled)
            return null;

        var matches = await agentRepo.FindByFingerprintAsync(fingerprintHash, clientId, ct);

        // Conflito (2+ agents com o mesmo fingerprint) → não recuperar, criar novo.
        if (matches.Count != 1)
            return null;

        var existing = matches[0];

        // Reativa (limpa soft-delete) e atualiza dados básicos + fingerprint.
        existing.DeletedAt = null;
        existing.ZeroTouchPending = false;
        existing.Hostname = cmd.Hostname;
        existing.DisplayName = cmd.Hostname;
        existing.MacAddress = cmd.MacAddress;
        existing.SiteId = siteId;
        existing.TpmEkHash = cmd.TpmEkHash;
        existing.SmbiosUuid = cmd.SmbiosUuid;
        existing.FingerprintHash = fingerprintHash;

        await agentRepo.UpdateAsync(existing);
        return existing;
    }
}
