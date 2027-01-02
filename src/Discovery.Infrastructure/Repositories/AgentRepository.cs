using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Discovery.Infrastructure.Repositories;

public class AgentRepository : IAgentRepository, IAgentSensorSyncRepository
{
    private readonly DiscoveryDbContext _db;

    public AgentRepository(DiscoveryDbContext db) => _db = db;

    public async Task<Agent?> GetByIdAsync(Guid id)
    {
        return await _db.Agents
            .AsNoTracking()
            .SingleOrDefaultAsync(agent => agent.Id == id);
    }

    public async Task<IReadOnlyList<Agent>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0)
            return [];

        return await _db.Agents
            .AsNoTracking()
            .Where(agent => ids.Contains(agent.Id))
            .ToListAsync(ct);
    }

    public async Task<IEnumerable<Agent>> GetAllAsync()
    {
        return await _db.Agents
            .AsNoTracking()
            .OrderBy(agent => agent.Hostname)
            .ToListAsync();
    }

    public async Task<IEnumerable<Agent>> GetBySiteIdAsync(Guid siteId)
    {
        return await _db.Agents
            .AsNoTracking()
            .Where(agent => agent.SiteId == siteId)
            .OrderBy(agent => agent.Hostname)
            .ToListAsync();
    }

    public async Task<IEnumerable<Agent>> GetByClientIdAsync(Guid clientId)
    {
        return await (
            from agent in _db.Agents.AsNoTracking()
            join site in _db.Sites.AsNoTracking() on agent.SiteId equals site.Id
            where site.ClientId == clientId
            orderby agent.Hostname
            select agent)
            .ToListAsync();
    }

    public async Task<Agent> CreateAsync(Agent agent)
    {
        agent.Id = IdGenerator.NewId();
        agent.CreatedAt = DateTime.UtcNow;
        agent.UpdatedAt = DateTime.UtcNow;
        agent.DeletedAt = null;

        _db.Agents.Add(agent);
        await _db.SaveChangesAsync();
        return agent;
    }

    public async Task UpdateAsync(Agent agent)
    {
        // IgnoreQueryFilters: permite atualizar agents soft-deleted (ex.: reativação
        // na Recuperação de Dispositivos), onde DeletedAt é limpo.
        var existingAgent = await _db.Agents
            .IgnoreQueryFilters()
            .SingleOrDefaultAsync(existing => existing.Id == agent.Id);
        if (existingAgent is null)
            return;

        existingAgent.SiteId = agent.SiteId;
        existingAgent.Hostname = agent.Hostname;
        existingAgent.DisplayName = agent.DisplayName;
        existingAgent.Status = agent.Status;
        existingAgent.OperatingSystem = agent.OperatingSystem;
        existingAgent.OsVersion = agent.OsVersion;
        existingAgent.AgentVersion = agent.AgentVersion;
        existingAgent.CommitHash = agent.CommitHash;
        existingAgent.LastIpAddress = agent.LastIpAddress;
        existingAgent.MacAddress = agent.MacAddress;
        // LoggedUser: sem esta linha o handler de hardware/inventário calculava o
        // usuário (envelope explícito ou inventoryRaw.loggedInUsers) mas o update
        // o descartava — agents.logged_user ficava sempre vazio e a busca global
        // nunca encontrava o agent pelo usuário digitado.
        existingAgent.LoggedUser = agent.LoggedUser;
        existingAgent.LastSeenAt = agent.LastSeenAt;
        existingAgent.ZeroTouchPending = agent.ZeroTouchPending;
        existingAgent.TpmEkHash = agent.TpmEkHash;
        existingAgent.SmbiosUuid = agent.SmbiosUuid;
        existingAgent.FingerprintHash = agent.FingerprintHash;
        existingAgent.LastPolicyFingerprint = agent.LastPolicyFingerprint;
        existingAgent.LastPolicySyncAt = agent.LastPolicySyncAt;
        existingAgent.LastSensorFingerprint = agent.LastSensorFingerprint;
        existingAgent.LastSensorSyncAt = agent.LastSensorSyncAt;
        existingAgent.DeletedAt = agent.DeletedAt;
        existingAgent.MaintenanceEnabled = agent.MaintenanceEnabled;
        existingAgent.MaintenanceReason = agent.MaintenanceReason;
        existingAgent.MaintenanceChangedAt = agent.MaintenanceChangedAt;
        existingAgent.MaintenanceChangedByUserId = agent.MaintenanceChangedByUserId;
        existingAgent.MaintenanceUntilUtc = agent.MaintenanceUntilUtc;
        // Reinício pendente (gerenciador de patches): a sonda grava no Agent e o
        // badge de /agents lê daqui.
        existingAgent.PendingReboot = agent.PendingReboot;
        existingAgent.PendingRebootReasons = agent.PendingRebootReasons;
        existingAgent.PendingRebootCheckedAt = agent.PendingRebootCheckedAt;
        existingAgent.PatchRingId = agent.PatchRingId;
        existingAgent.PatchRingManualOverride = agent.PatchRingManualOverride;
        // HasGraphicalSession e DisplayServer são gerenciados exclusivamente por UpdateGraphicalSessionAsync.
        existingAgent.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();
    }

    public async Task SetPolicySyncAsync(Guid id, string fingerprint, DateTime syncedAt, CancellationToken ct = default)
    {
        await _db.Agents
            .Where(agent => agent.Id == id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(agent => agent.LastPolicyFingerprint, _ => fingerprint)
                .SetProperty(agent => agent.LastPolicySyncAt, _ => syncedAt), ct);
    }

    public async Task SetSensorSyncAsync(Guid id, string fingerprint, DateTime syncedAt, CancellationToken ct = default)
    {
        await _db.Agents
            .Where(agent => agent.Id == id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(agent => agent.LastSensorFingerprint, _ => fingerprint)
                .SetProperty(agent => agent.LastSensorSyncAt, _ => syncedAt), ct);
    }

    public async Task UpdateMtlsCertAsync(Guid id, string serialNumber, DateTime expiresAtUtc, CancellationToken ct = default)
    {
        await _db.Agents
            .Where(agent => agent.Id == id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(agent => agent.MtlsCertSerial, _ => serialNumber)
                .SetProperty(agent => agent.MtlsCertExpiresAtUtc, _ => expiresAtUtc), ct);
    }

    public async Task UpdateGraphicalSessionAsync(Guid id, bool hasGraphicalSession, string? displayServer, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        await _db.Agents
            .IgnoreQueryFilters()
            .Where(agent => agent.Id == id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(agent => agent.HasGraphicalSession, _ => hasGraphicalSession)
                .SetProperty(agent => agent.DisplayServer, _ => displayServer)
                .SetProperty(agent => agent.UpdatedAt, _ => now), ct);
    }

    public async Task SetMachineTypeOverrideAsync(Guid id, string? machineType, Guid? changedByUserId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var changedAt = machineType is null ? (DateTime?)null : now;
        var changedBy = machineType is null ? (Guid?)null : changedByUserId;
        await _db.Agents
            .Where(agent => agent.Id == id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(agent => agent.MachineTypeOverride, _ => machineType)
                .SetProperty(agent => agent.MachineTypeOverrideAt, _ => changedAt)
                .SetProperty(agent => agent.MachineTypeOverrideByUserId, _ => changedBy)
                .SetProperty(agent => agent.UpdatedAt, _ => now), ct);
    }

    public async Task<int> SetMachineTypeOverrideBulkAsync(IReadOnlyCollection<Guid> agentIds, string? machineType, Guid? changedByUserId, CancellationToken ct = default)
    {
        if (agentIds.Count == 0)
            return 0;

        var now = DateTime.UtcNow;
        var changedAt = machineType is null ? (DateTime?)null : now;
        var changedBy = machineType is null ? (Guid?)null : changedByUserId;
        return await _db.Agents
            .Where(agent => agentIds.Contains(agent.Id))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(agent => agent.MachineTypeOverride, _ => machineType)
                .SetProperty(agent => agent.MachineTypeOverrideAt, _ => changedAt)
                .SetProperty(agent => agent.MachineTypeOverrideByUserId, _ => changedBy)
                .SetProperty(agent => agent.UpdatedAt, _ => now), ct);
    }

    public async Task ApproveZeroTouchAsync(Guid agentId)
    {
        var now = DateTime.UtcNow;
        await _db.Agents
            .Where(agent => agent.Id == agentId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(agent => agent.ZeroTouchPending, _ => false)
                .SetProperty(agent => agent.UpdatedAt, _ => now));
    }

    public Task SetMaintenanceAsync(Guid id, bool enabled, string? reason, Guid changedByUserId)
        => SetMaintenanceAsync(id, enabled, reason, untilUtc: null, changedByUserId);

    public async Task SetMaintenanceAsync(Guid id, bool enabled, string? reason, DateTime? untilUtc, Guid changedByUserId)
    {
        var now = DateTime.UtcNow;
        var normalizedUntil = enabled ? untilUtc : null;
        await _db.Agents
            .Where(agent => agent.Id == id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(agent => agent.MaintenanceEnabled, _ => enabled)
                .SetProperty(agent => agent.MaintenanceReason, _ => reason)
                .SetProperty(agent => agent.MaintenanceChangedAt, _ => now)
                .SetProperty(agent => agent.MaintenanceChangedByUserId, _ => changedByUserId)
                .SetProperty(agent => agent.MaintenanceUntilUtc, _ => normalizedUntil)
                .SetProperty(agent => agent.UpdatedAt, _ => now));
    }

    public async Task<int> SetMaintenanceBulkAsync(
        IReadOnlyCollection<Guid> agentIds,
        bool enabled,
        string? reason,
        DateTime? untilUtc,
        Guid changedByUserId,
        CancellationToken ct = default)
    {
        if (agentIds.Count == 0)
            return 0;

        var now = DateTime.UtcNow;
        var normalizedUntil = enabled ? untilUtc : null;
        var ids = agentIds.Distinct().ToArray();

        return await _db.Agents
            .Where(agent => ids.Contains(agent.Id))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(agent => agent.MaintenanceEnabled, _ => enabled)
                .SetProperty(agent => agent.MaintenanceReason, _ => reason)
                .SetProperty(agent => agent.MaintenanceChangedAt, _ => now)
                .SetProperty(agent => agent.MaintenanceChangedByUserId, _ => changedByUserId)
                .SetProperty(agent => agent.MaintenanceUntilUtc, _ => normalizedUntil)
                .SetProperty(agent => agent.UpdatedAt, _ => now), ct);
    }

    public async Task<IReadOnlyList<Guid>> GetExpiredMaintenanceAgentIdsAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        return await _db.Agents
            .AsNoTracking()
            .Where(agent => agent.MaintenanceEnabled
                && agent.MaintenanceUntilUtc.HasValue
                && agent.MaintenanceUntilUtc.Value <= nowUtc)
            .Select(agent => agent.Id)
            .ToListAsync(ct);
    }

    public async Task TransferSiteAsync(Guid agentId, Guid newSiteId)
    {
        var now = DateTime.UtcNow;
        await _db.Agents
            .Where(agent => agent.Id == agentId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(agent => agent.SiteId, _ => newSiteId)
                .SetProperty(agent => agent.UpdatedAt, _ => now));
    }

    /// <summary>
    /// Agentes online "de verdade": exclui os que estão na lixeira (soft-deleted),
    /// que continuam com Status=Online até o heartbeat expirar. Consumidores que
    /// dependem disso: HeartbeatExpiryBackgroundService e a reentrega de comandos.
    /// </summary>
    public async Task<IReadOnlyList<Agent>> GetOnlineAsync(CancellationToken ct = default)
    {
        return await _db.Agents
            .AsNoTracking()
            .Where(agent => agent.Status == AgentStatus.Online && agent.DeletedAt == null)
            .OrderBy(agent => agent.Hostname)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Agentes online para REENTREGA de comandos, incluindo os da lixeira.
    ///
    /// IgnoreQueryFilters é obrigatório: o DbContext tem um filtro global
    /// (HasQueryFilter(agent => agent.DeletedAt == null)) que esconderia
    /// exatamente o agente que precisa receber o DecommissionAgent pendente.
    /// Sem ele, o comando que desinstala o agente na lixeira nunca era
    /// reentregue — o PC ficava instalado para sempre.
    ///
    /// O escopo por tipo de comando fica na guarda da reentrega
    /// (IsRedeliveryAllowedForAgent): um agente na lixeira só recebe
    /// DecommissionAgent.
    /// </summary>
    public async Task<IReadOnlyList<Agent>> GetOnlineIncludingTrashedAsync(CancellationToken ct = default)
    {
        return await _db.Agents
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(agent => agent.Status == AgentStatus.Online)
            .OrderBy(agent => agent.Hostname)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Lookup que enxerga agentes na lixeira. Usado pela autorização de NATS e
    /// pelo descomissionamento: sem IgnoreQueryFilters o filtro global
    /// (DeletedAt == null) devolveria null exatamente para o agente que está
    /// sendo desinstalado.
    /// </summary>
    public async Task<Agent?> GetByIdForDecommissionAsync(Guid id)
    {
        return await _db.Agents
            .AsNoTracking()
            .IgnoreQueryFilters()
            .SingleOrDefaultAsync(agent => agent.Id == id);
    }

    public async Task UpdateStatusAsync(Guid id, AgentStatus status, string? ipAddress)
    {
        const int maxAttempts = 2;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var now = DateTime.UtcNow;

                // IgnoreQueryFilters: o filtro global (HasQueryFilter
                // DeletedAt == null) também se aplica a ExecuteUpdateAsync, então
                // o UPDATE não atingia o agente na lixeira. Esse agente CONTINUA
                // RODANDO na máquina e é ele que precisa voltar a Online para a
                // reentrega encontrá-lo e enviar o DecommissionAgent — sem isto o
                // caminho "agente offline vai para a lixeira e reconecta depois"
                // nunca desinstalava nada (o agente publicava heartbeat, mas
                // seguia Offline no banco).
                await _db.Agents
                    .IgnoreQueryFilters()
                    .Where(agent => agent.Id == id)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(agent => agent.Status, _ => status)
                        .SetProperty(agent => agent.LastIpAddress, _ => ipAddress)
                        .SetProperty(agent => agent.LastSeenAt, _ => now)
                        .SetProperty(agent => agent.UpdatedAt, _ => now));
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && IsTransient(ex))
            {
                _db.ChangeTracker.Clear();
                await Task.Delay(150);
            }
        }
    }

    private static bool IsTransient(Exception ex)
    {
        if (ex is TimeoutException)
            return true;

        if (ex is NpgsqlException npgsqlEx)
            return npgsqlEx.IsTransient || npgsqlEx.InnerException is TimeoutException;

        return false;
    }

    public async Task DeleteAsync(Guid id)
    {
        var now = DateTime.UtcNow;

        await _db.Agents
            .Where(agent => agent.Id == id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(agent => agent.DeletedAt, _ => now)
                .SetProperty(agent => agent.UpdatedAt, _ => now));
    }

    public async Task<IReadOnlyList<Agent>> FindByFingerprintAsync(string fingerprintHash, Guid clientId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(fingerprintHash))
            return [];

        // Inclui soft-deleted (IgnoreQueryFilters) para permitir reativação na recuperação.
        return await (
            from agent in _db.Agents.AsNoTracking().IgnoreQueryFilters()
            join site in _db.Sites.AsNoTracking() on agent.SiteId equals site.Id
            where agent.FingerprintHash == fingerprintHash
                  && site.ClientId == clientId
            select agent)
            .ToListAsync(ct);
    }
}
