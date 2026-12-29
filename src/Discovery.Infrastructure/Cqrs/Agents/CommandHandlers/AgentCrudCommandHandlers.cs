using System.Text.Json;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Agents.Crud.Commands;
using Discovery.Core.Cqrs.Agents.Crud.Queries;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Infrastructure.Cqrs.Agents.QueryHandlers;
using Discovery.Infrastructure.Data;
using Mediator;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Cqrs.Agents.CommandHandlers;

public sealed class ApproveZeroTouchCommandHandler(
    IAgentRepository agentRepo,
    ISiteRepository siteRepo,
    IScopeContext scopeContext,
    IAgentMessaging messaging
) : IRequestHandler<ApproveZeroTouchCommand, Result<AgentDto>>
{
    public async ValueTask<Result<AgentDto>> Handle(ApproveZeroTouchCommand cmd, CancellationToken ct)
    {
        var agent = await agentRepo.GetByIdAsync(cmd.AgentId);
        if (agent is null)
            return Result<AgentDto>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.Edit);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, agent.SiteId))
            return Result<AgentDto>.Failure(Error.Forbidden("Você não tem acesso a este agente."));

        if (!agent.ZeroTouchPending)
            return Result<AgentDto>.Failure(Error.Validation("AgentId", "Agent is not pending zero-touch approval."));

        await agentRepo.ApproveZeroTouchAsync(cmd.AgentId);

        var ping = new SyncInvalidationPingDto
        {
            EventId = Guid.NewGuid(),
            AgentId = cmd.AgentId,
            Resource = SyncResourceType.ZeroTouchApproved,
            ScopeType = AppApprovalScopeType.Agent,
            ScopeId = cmd.AgentId,
            Revision = $"zero-touch:{DateTime.UtcNow:O}",
            Reason = "zero-touch-approved",
            ChangedAtUtc = DateTime.UtcNow
        };
        await messaging.PublishSyncPingAsync(cmd.AgentId, SyncInvalidationPingMessage.FromDto(ping), ct);

        try
        {
            var dashboardEvent = DashboardEventMessage.Create(
                "AgentApproved",
                new
                {
                    AgentId = cmd.AgentId,
                    ClientId = site?.ClientId,
                    SiteId = agent.SiteId,
                    ZeroTouchPending = false,
                },
                clientId: site?.ClientId,
                siteId: agent.SiteId);
            await messaging.PublishDashboardEventAsync(dashboardEvent, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best-effort: aprovação já foi persistida no banco.
        }

        return Result<AgentDto>.Success(MapToDto(agent));
    }

    private static AgentDto MapToDto(Agent a) => AgentQueryHelper.MapToDto(a);
}

public sealed class CreateAgentCommandHandler(
    IAgentRepository agentRepo,
    IRedisService redis,
    ISiteRepository siteRepo,
    IScopeContext scopeContext,
    IAgentMessaging? messaging = null
) : IRequestHandler<CreateAgentCommand, Result<AgentDto>>
{
    public async ValueTask<Result<AgentDto>> Handle(CreateAgentCommand cmd, CancellationToken ct)
    {
        var site = await siteRepo.GetByIdAsync(cmd.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.Create);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, cmd.SiteId))
            return Result<AgentDto>.Failure(Error.Forbidden("Você não tem acesso a este site."));

        var agent = new Agent
        {
            SiteId = cmd.SiteId,
            Hostname = cmd.Name,
            DisplayName = cmd.Name,
            MacAddress = cmd.MacAddress
        };
        var created = await agentRepo.CreateAsync(agent);
        await InvalidateCachesAsync(redis, siteRepo, created.SiteId, null);

        if (messaging is not null)
        {
            try
            {
                var dashboardEvent = DashboardEventMessage.Create(
                    "AgentCreated",
                    new
                    {
                        AgentId = created.Id,
                        ClientId = site?.ClientId,
                        SiteId = created.SiteId,
                        Hostname = created.Hostname,
                        DisplayName = created.DisplayName,
                        ZeroTouchPending = created.ZeroTouchPending,
                    },
                    clientId: site?.ClientId,
                    siteId: created.SiteId);
                await messaging.PublishDashboardEventAsync(dashboardEvent, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Best-effort: criação já foi persistida no banco.
            }
        }

        return Result<AgentDto>.Success(MapToDto(created));
    }

    internal static async Task InvalidateCachesAsync(IRedisService redis, ISiteRepository siteRepo, Guid currentSiteId, Guid? previousSiteId, Guid? agentId = null)
    {
        await redis.DeleteAsync("agents:all-ids");
        await redis.DeleteByPrefixAsync("software-inventory:");
        var siteIds = new HashSet<Guid> { currentSiteId };
        if (previousSiteId.HasValue) siteIds.Add(previousSiteId.Value);
        foreach (var siteId in siteIds)
        {
            await redis.DeleteAsync($"agents:by-site:{siteId:N}");
            var site = await siteRepo.GetByIdAsync(siteId);
            if (site is not null)
                await redis.DeleteAsync($"agents:by-client:{site.ClientId:N}");
        }
        if (agentId.HasValue)
        {
            await redis.DeleteAsync($"agents:single:{agentId.Value:N}");
            await redis.DeleteAsync($"agents:hardware:{agentId.Value:N}");
            await redis.DeleteAsync($"agents:software:snapshot:{agentId.Value:N}");
        }
    }

    internal static AgentDto MapToDto(Agent a) => AgentQueryHelper.MapToDto(a);
}

public sealed class UpdateAgentCommandHandler(
    IAgentRepository agentRepo,
    IRedisService redis,
    ISiteRepository siteRepo,
    IScopeContext scopeContext
) : IRequestHandler<UpdateAgentCommand, Result<AgentDto>>
{
    public async ValueTask<Result<AgentDto>> Handle(UpdateAgentCommand cmd, CancellationToken ct)
    {
        var agent = await agentRepo.GetByIdAsync(cmd.Id);
        if (agent is null)
            return Result<AgentDto>.Failure(Error.NotFound("Agent not found."));

        var currentSite = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.Edit);
        if (!TenantScopePolicy.Allows(access, currentSite?.ClientId ?? Guid.Empty, agent.SiteId))
            return Result<AgentDto>.Failure(Error.Forbidden("Você não tem acesso a este agente."));

        if (cmd.SiteId.HasValue && cmd.SiteId.Value != agent.SiteId)
        {
            var targetSite = await siteRepo.GetByIdAsync(cmd.SiteId.Value);
            if (!TenantScopePolicy.Allows(access, targetSite?.ClientId ?? Guid.Empty, cmd.SiteId.Value))
                return Result<AgentDto>.Failure(Error.Forbidden("Você não tem acesso ao site de destino."));
        }

        var previousSiteId = agent.SiteId;
        if (cmd.SiteId.HasValue) agent.SiteId = cmd.SiteId.Value;
        if (cmd.Name is not null) { agent.Hostname = cmd.Name; agent.DisplayName = cmd.Name; }
        if (cmd.MacAddress is not null) agent.MacAddress = cmd.MacAddress;

        await agentRepo.UpdateAsync(agent);
        await CreateAgentCommandHandler.InvalidateCachesAsync(redis, siteRepo, agent.SiteId, previousSiteId);
        return Result<AgentDto>.Success(CreateAgentCommandHandler.MapToDto(agent));
    }
}

public sealed class SetAgentMachineTypeCommandHandler(
    IAgentRepository agentRepo,
    IAgentHardwareRepository hardwareRepo,
    IHeartbeatCacheService heartbeatCache,
    IConfigurationResolver configResolver,
    IRedisService redis,
    ISiteRepository siteRepo,
    IScopeContext scopeContext
) : IRequestHandler<SetAgentMachineTypeCommand, Result<AgentDto>>
{
    private static readonly HashSet<string> AllowedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "server", "desktop", "notebook", "tablet"
    };

    internal static (bool Valid, string? Normalized) NormalizeOverride(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
            return (true, null);

        var normalized = value.Trim().ToLowerInvariant();
        if (!AllowedTypes.Contains(normalized))
            return (false, null);

        return (true, normalized);
    }

    public async ValueTask<Result<AgentDto>> Handle(SetAgentMachineTypeCommand cmd, CancellationToken ct)
    {
        var (valid, normalized) = NormalizeOverride(cmd.MachineType);
        if (!valid)
            return Result<AgentDto>.Failure(Error.Validation("machineType", "Tipo inválido. Use server, desktop, notebook, tablet ou null (automático)."));

        var agent = await agentRepo.GetByIdAsync(cmd.Id);
        if (agent is null)
            return Result<AgentDto>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.Edit);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, agent.SiteId))
            return Result<AgentDto>.Failure(Error.Forbidden("Você não tem acesso a este agente."));

        await agentRepo.SetMachineTypeOverrideAsync(agent.Id, normalized, cmd.ChangedByUserId, ct);
        agent.MachineTypeOverride = normalized;
        agent.MachineTypeOverrideAt = normalized is null ? null : DateTime.UtcNow;
        agent.MachineTypeOverrideByUserId = normalized is null ? null : cmd.ChangedByUserId;

        await CreateAgentCommandHandler.InvalidateCachesAsync(redis, siteRepo, agent.SiteId, previousSiteId: null, agentId: agent.Id);

        var heartbeat = await heartbeatCache.GetHeartbeatAsync(agent.Id);
        AgentQueryHelper.ApplyRealtimeHeartbeat(agent, heartbeat);
        var grace = await AgentQueryHelper.GetOnlineGraceSecondsAsync(configResolver, agent.SiteId);
        var isStale = AgentQueryHelper.IsAgentStale(agent, grace);
        AgentQueryHelper.ApplyEffectiveStatus(agent, grace);

        var machineByAgent = await AgentQueryHelper.GetMachineIdentityByAgentAsync(hardwareRepo, [agent.Id], ct);
        var dto = AgentQueryHelper.MapToDto(agent, heartbeat, machineByAgent.GetValueOrDefault(agent.Id))
            with { IsStale = isStale };
        if (site is not null)
            dto = dto with { ClientId = site.ClientId };

        return Result<AgentDto>.Success(dto);
    }
}

public sealed class SetAgentMachineTypeBulkCommandHandler(
    IAgentRepository agentRepo,
    IRedisService redis,
    ISiteRepository siteRepo,
    IScopeContext scopeContext
) : IRequestHandler<SetAgentMachineTypeBulkCommand, Result<int>>
{
    public async ValueTask<Result<int>> Handle(SetAgentMachineTypeBulkCommand cmd, CancellationToken ct)
    {
        var (valid, normalized) = SetAgentMachineTypeCommandHandler.NormalizeOverride(cmd.MachineType);
        if (!valid)
            return Result<int>.Failure(Error.Validation("machineType", "Tipo inválido. Use server, desktop, notebook, tablet ou null (automático)."));

        var distinctIds = (cmd.AgentIds ?? []).Where(id => id != Guid.Empty).Distinct().ToList();
        if (distinctIds.Count == 0)
            return Result<int>.Success(0);

        var agents = await agentRepo.GetByIdsAsync(distinctIds, ct);
        if (agents.Count == 0)
            return Result<int>.Success(0);

        var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.Edit);
        var sites = await siteRepo.GetByIdsAsync(agents.Select(a => a.SiteId).Distinct().ToList(), includeInactive: true);
        var clientBySite = sites.ToDictionary(s => s.Id, s => s.ClientId);

        var allowedIds = new List<Guid>(agents.Count);
        var touchedSiteIds = new HashSet<Guid>();
        foreach (var agent in agents)
        {
            var clientId = clientBySite.GetValueOrDefault(agent.SiteId);
            if (!TenantScopePolicy.Allows(access, clientId, agent.SiteId))
                continue;
            allowedIds.Add(agent.Id);
            touchedSiteIds.Add(agent.SiteId);
        }

        if (allowedIds.Count == 0)
            return Result<int>.Failure(Error.Forbidden("Você não tem permissão para editar nenhum dos agentes selecionados."));

        var updated = await agentRepo.SetMachineTypeOverrideBulkAsync(allowedIds, normalized, cmd.ChangedByUserId, ct);
        foreach (var siteId in touchedSiteIds)
            await CreateAgentCommandHandler.InvalidateCachesAsync(redis, siteRepo, siteId, previousSiteId: null);
        foreach (var agentId in allowedIds)
            await redis.DeleteAsync($"agents:single:{agentId:N}");

        return Result<int>.Success(updated);
    }
}

/// <summary>
/// Envio do comando de descomissionamento remoto (o agent se desinstala da
/// máquina). Compartilhado entre a lixeira (soft delete) e a exclusão
/// definitiva (purge).
/// </summary>
internal static class AgentDecommissionDispatch
{
    /// <summary>
    /// Envia o comando quando o agente está online. Best-effort: uma falha de
    /// dispatch não pode impedir a exclusão no painel — o pior caso é o agente
    /// continuar instalado na máquina (comportamento anterior a esta feature).
    /// </summary>
    internal static async Task<CommandDispatchOutcome> TryDispatchAsync(
        IAgentCommandDispatcher dispatcher,
        ILogger logger,
        Agent agent,
        string reason,
        CancellationToken ct)
    {
        // Sem gate de status: o comando é SEMPRE persistido (Status=Pending pelo
        // dispatcher quando o NATS está indisponível ou o agente está offline).
        // O PendingCommandRedeliveryService reenvia quando o agente voltar a ser
        // visto online — inclusive agentes na lixeira (fila filtrada só para
        // DecommissionAgent). Um gate antecipado ("não está online, não envia")
        // perdia o comando para sempre: a lixeira é commitada de qualquer forma
        // e o PC ficava instalado sem chance de reentrega.

        // Auditoria: quem pediu e por qual caminho (trash/purge).
        var payload = JsonSerializer.Serialize(new { requestedBy = "console", reason });

        var command = new AgentCommand
        {
            AgentId = agent.Id,
            CommandType = CommandType.DecommissionAgent,
            Payload = payload
        };

        try
        {
            var result = await dispatcher.DispatchWithOutcomeAsync(command, ct);
            return result.Outcome;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A conexão NATS pode estar momentaneamente indisponível. O agente
            // não recebe o comando, mas a lixeira continua sendo aplicada.
            logger.LogWarning(
                ex,
                "Falha ao enviar o comando de descomissionamento para o agente {AgentId} ({Reason}).",
                agent.Id,
                reason);
            return CommandDispatchOutcome.Queued;
        }
    }
}

public sealed class DeleteAgentCommandHandler(
    IAgentRepository agentRepo,
    IRedisService redis,
    ISiteRepository siteRepo,
    IScopeContext scopeContext,
    IAgentMessaging? messaging = null
) : IRequestHandler<DeleteAgentCommand, Result<VoidResult>>
{
    public async ValueTask<Result<VoidResult>> Handle(DeleteAgentCommand cmd, CancellationToken ct)
    {
        var agent = await agentRepo.GetByIdAsync(cmd.Id);
        if (agent is null)
            return Result<VoidResult>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.Delete);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, agent.SiteId))
            return Result<VoidResult>.Failure(Error.Forbidden("Você não tem acesso a este agente."));

        // NÃO revogar o token aqui. A lixeira é o PRIMEIRO passo do
        // descomissionamento: o agente continua INSTALADO e rodando na máquina
        // até o comando de desinstalação chegar e ser confirmado. O token é a
        // credencial que o agente usa para autenticar no NATS E a identidade dos
        // heartbeats — revogá-lo aqui produzia um impasse permanente:
        //
        //   revoga token -> auth callout recusa ("authentication expired") ->
        //   NATS derruba a conexão -> heartbeat rejeitado por
        //   IsAgentAuthorizedAsync -> agente marcado Offline -> a reentrega
        //   (PendingCommandRedeliveryService) e o GetOnlineAsync excluem
        //   offline/lixeira -> o DecommissionAgent fica Pending PARA SEMPRE e
        //   o PC nunca é desinstalado.
        //
        // Como o agente excluído precisa continuar autenticando só até o
        // uninstall confirmar, a revogação pertence ao PURGE (exclusão
        // definitiva), que é quando o agente já deixou a máquina.
        await agentRepo.DeleteAsync(cmd.Id);
        await CreateAgentCommandHandler.InvalidateCachesAsync(redis, siteRepo, agent.SiteId, null, cmd.Id);

        if (messaging is not null)
        {
            try
            {
                var dashboardEvent = DashboardEventMessage.Create(
                    "AgentDeleted",
                    new
                    {
                        AgentId = cmd.Id,
                        ClientId = site?.ClientId,
                        SiteId = agent.SiteId,
                    },
                    clientId: site?.ClientId,
                    siteId: agent.SiteId);
                await messaging.PublishDashboardEventAsync(dashboardEvent, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Best-effort: soft-delete já foi persistido no banco.
            }
        }

        return Result<VoidResult>.Success(VoidResult.Value);
    }
}

/// <summary>
/// Efeito pós-commit do soft delete: pede ao agente que se desinstale da
/// máquina. Fica FORA de <see cref="DeleteAgentCommand"/> de propósito — o
/// TransactionBehavior envolve todo ICommand numa transação e faz rollback se
/// qualquer coisa falhar depois; um publish NATS antecipado desinstalaria o PC
/// mesmo com a exclusão desfeita.
/// </summary>
public sealed class RequestAgentDecommissionCommandHandler(
    DiscoveryDbContext db,
    IAgentCommandDispatcher dispatcher,
    ISiteRepository siteRepo,
    IScopeContext scopeContext,
    ILogger<RequestAgentDecommissionCommandHandler> logger
) : IRequestHandler<RequestAgentDecommissionCommand, Result<AgentDecommissionDispatchDto>>
{
    public async ValueTask<Result<AgentDecommissionDispatchDto>> Handle(RequestAgentDecommissionCommand cmd, CancellationToken ct)
    {
        // IgnoreQueryFilters: o agente acabou de ir para a lixeira (DeletedAt
        // preenchido) e o status Online dele é justamente o que decide o envio.
        var agent = await db.Agents
            .AsNoTracking()
            .IgnoreQueryFilters()
            .SingleOrDefaultAsync(a => a.Id == cmd.AgentId, ct);

        if (agent is null)
            return Result<AgentDecommissionDispatchDto>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.Delete);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, agent.SiteId))
            return Result<AgentDecommissionDispatchDto>.Failure(Error.Forbidden("Você não tem acesso a este agente."));

        var outcome = await AgentDecommissionDispatch.TryDispatchAsync(dispatcher, logger, agent, cmd.Reason, ct);

        // O painel usa este desfecho para não prometer o que não aconteceu: um
        // comando Queued só será executado depois que o agente reconectar e a
        // reentrega o alcançar (ver PendingCommandRedeliveryService).
        var dto = outcome == CommandDispatchOutcome.Sent
            ? new AgentDecommissionDispatchDto(
                Sent: true,
                Queued: false,
                Message: "Comando de desinstalação enviado ao agente.")
            : new AgentDecommissionDispatchDto(
                Sent: false,
                Queued: true,
                Message: "Agente sem conexão no momento: o comando ficou na fila e será entregue assim que ele reconectar.");

        return Result<AgentDecommissionDispatchDto>.Success(dto);
    }
}

/// <summary>
/// Exclusão definitiva (hard delete) do agente na lixeira. Sem <c>Force</c>,
/// recusa quando o agente tem chamados vinculados (409 com a contagem); com
/// <c>Force</c>, o histórico é preservado desvinculado (<c>agent_id = NULL</c>).
/// </summary>
public sealed class PurgeAgentCommandHandler(
    DiscoveryDbContext db,
    IAgentPurgeService purgeService,
    IRedisService redis,
    ISiteRepository siteRepo,
    IAgentAuthService authService,
    IScopeContext scopeContext,
    ILogger<PurgeAgentCommandHandler> logger,
    IAgentMessaging? messaging = null
) : IRequestHandler<PurgeAgentCommand, Result<VoidResult>>
{
    public async ValueTask<Result<VoidResult>> Handle(PurgeAgentCommand cmd, CancellationToken ct)
    {
        var agent = await db.Agents
            .AsNoTracking()
            .IgnoreQueryFilters()
            .SingleOrDefaultAsync(a => a.Id == cmd.Id, ct);
        if (agent is null)
            return Result<VoidResult>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.Delete);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, agent.SiteId))
            return Result<VoidResult>.Failure(Error.Forbidden("Você não tem acesso a este agente."));

        // Exclusão definitiva é o segundo passo: o agente precisa estar na lixeira.
        if (agent.DeletedAt is null)
            return Result<VoidResult>.Failure(Error.Conflict(
                "Mova o agente para a lixeira antes de excluir definitivamente."));

        if (!cmd.Force)
        {
            // Inclui chamados já excluídos (lixeira) para não subestimar o vínculo.
            var linkedTickets = await db.Tickets
                .IgnoreQueryFilters()
                .CountAsync(ticket => ticket.AgentId == cmd.Id, ct);
            if (linkedTickets > 0)
                return Result<VoidResult>.Failure(Error.Conflict(
                    $"Agente vinculado a {linkedTickets} chamado(s). Confirme a exclusão definitiva para continuar."));
        }

        // Revogação do token: AQUI é o lugar. Esta é a exclusão DEFINITIVA —
        // o passo final do descomissionamento, depois que o agente já executou
        // o uninstall (ou quando o operador aceita remover o registro mesmo
        // sabendo que a máquina pode continuar instalada). Revogar na lixeira
        // travava o próprio comando que desinstala o agente (ver
        // DeleteAgentCommandHandler).
        try
        {
            await authService.RevokeAllTokensAsync(cmd.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Com o token revogado o agente não autentica mais: a falha não pode
            // ser silenciosa, mas o purge em si ainda precisa ser tentado.
            logger.LogWarning(ex,
                "Falha ao revogar os tokens do agente {AgentId} durante o purge definitivo.", cmd.Id);
        }

        try
        {
            await purgeService.PurgeAsync(cmd.Id, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // FK inesperada (tabela nova referenciando agents) ou indisponibilidade
            // do banco: nada foi commitado. O detalhe vai para o log; o cliente
            // recebe mensagem genérica (evita expor nomes de tabela/constraint).
            logger.LogError(ex, "Falha ao excluir definitivamente o agente {AgentId}", cmd.Id);
            return Result<VoidResult>.Failure(Error.Internal(
                "Não foi possível excluir o agente definitivamente. Nenhuma alteração foi aplicada."));
        }

        try
        {
            await CreateAgentCommandHandler.InvalidateCachesAsync(redis, siteRepo, agent.SiteId, null, cmd.Id);
        }
        catch
        {
            // O agente já foi removido; a limpeza de cache é best-effort (TTL curto).
        }

        if (messaging is not null)
        {
            try
            {
                var dashboardEvent = DashboardEventMessage.Create(
                    "AgentPurged",
                    new
                    {
                        AgentId = cmd.Id,
                        ClientId = site?.ClientId,
                        SiteId = agent.SiteId,
                    },
                    clientId: site?.ClientId,
                    siteId: agent.SiteId);
                await messaging.PublishDashboardEventAsync(dashboardEvent, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Falha ao publicar evento AgentPurged para o agente {AgentId}.", cmd.Id);
            }
        }

        return Result<VoidResult>.Success(VoidResult.Value);
    }
}

/// <summary>Tira o agente da lixeira (limpa DeletedAt). Idempotente.</summary>
public sealed class RestoreAgentCommandHandler(
    DiscoveryDbContext db,
    IRedisService redis,
    ISiteRepository siteRepo,
    ICommandRepository commandRepo,
    IScopeContext scopeContext,
    ILogger<RestoreAgentCommandHandler> logger,
    IAgentMessaging? messaging = null
) : IRequestHandler<RestoreAgentCommand, Result<VoidResult>>
{
    public async ValueTask<Result<VoidResult>> Handle(RestoreAgentCommand cmd, CancellationToken ct)
    {
        var agent = await db.Agents
            .IgnoreQueryFilters()
            .SingleOrDefaultAsync(a => a.Id == cmd.Id, ct);
        if (agent is null)
            return Result<VoidResult>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.Edit);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, agent.SiteId))
            return Result<VoidResult>.Failure(Error.Forbidden("Você não tem acesso a este agente."));

        // Idempotente: agente fora da lixeira já está restaurado.
        if (agent.DeletedAt is not null)
        {
            agent.DeletedAt = null;
            agent.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            await CreateAgentCommandHandler.InvalidateCachesAsync(redis, siteRepo, agent.SiteId, null, cmd.Id);
        }

        // Mata os pedidos de descomissionamento que ficaram pendentes enquanto o
        // agente estava na lixeira. Restaurar significa "desisti de excluir": se
        // esses comandos sobrevivessem, a reentrega os entregaria assim que o
        // agente reconectasse e o PC do agente RECÉM-RESTAURADO se desinstalaria
        // sozinho — contradizendo a ação do operador.
        try
        {
            var cancelled = await commandRepo.CancelPendingByAgentAndTypeAsync(
                cmd.Id,
                CommandType.DecommissionAgent,
                "Cancelado: o agente foi restaurado da lixeira.",
                ct);

            if (cancelled > 0)
            {
                logger.LogInformation(
                    "Restauração do agente {AgentId} cancelou {Count} comando(s) de descomissionamento pendente(s).",
                    cmd.Id, cancelled);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A restauração em si já está commitada. Falhar em cancelar os
            // comandos é grave (risco de desinstalação indevida), então o erro
            // sobe como aviso alto no log em vez de ser silenciado.
            logger.LogError(ex,
                "Agente {AgentId} restaurado, mas FALHOU o cancelamento dos comandos de descomissionamento pendentes — risco de desinstalação indevida.",
                cmd.Id);
        }

        if (messaging is not null)
        {
            try
            {
                var dashboardEvent = DashboardEventMessage.Create(
                    "AgentRestored",
                    new
                    {
                        AgentId = cmd.Id,
                        ClientId = site?.ClientId,
                        SiteId = agent.SiteId,
                    },
                    clientId: site?.ClientId,
                    siteId: agent.SiteId);
                await messaging.PublishDashboardEventAsync(dashboardEvent, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Falha ao publicar evento AgentRestored para o agente {AgentId}.", cmd.Id);
            }
        }

        return Result<VoidResult>.Success(VoidResult.Value);
    }
}
