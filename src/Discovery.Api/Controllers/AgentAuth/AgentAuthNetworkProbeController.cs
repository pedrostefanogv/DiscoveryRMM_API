using System.IO.Compression;
using System.Text.Json;
using Discovery.Core.Entities;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Security;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services;
using Mediator;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Api.Controllers;

/// <summary>
/// Endpoints autenticados pelo Agente (AgentAuthMiddleware / X-Agent-ID) para o Probe SNMP/Rede (Onda 3):
/// - GET /api/v1/agent-auth/network-probe/policy (TTL curto, Cache-Control: no-store)
/// - POST /api/v1/agent-auth/network-probe/ingest (suporta gzip, isolamento estrito por SiteId/ClientId)
/// </summary>
[Route("api/v{version:apiVersion}/agent-auth/network-probe")]
public sealed class AgentAuthNetworkProbeController(
    IMediator mediator,
    IAgentRepository agentRepo,
    DiscoveryDbContext db,
    ISecretProtector secretProtector,
    NetworkAlertEvaluationService alertEvaluator) : AgentAuthControllerBase(mediator, agentRepo)
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public sealed record IngestSampleDto(
        Guid NetworkDeviceId,
        int? InterfaceIndex,
        string MetricKey,
        double? Value,
        double? ValueDouble,
        DateTime? CollectedAtUtc,
        DateTime? CollectedAt);

    public sealed record IngestDeviceStatusDto(
        Guid NetworkDeviceId,
        bool IsReachable,
        double? LatencyMs,
        double? PacketLossPct,
        long? UptimeSeconds,
        string? SummaryJson,
        IReadOnlyDictionary<string, double>? Metrics);

    public sealed record IngestInterfaceDto(
        Guid NetworkDeviceId,
        int IfIndex,
        string? Name,
        string? Alias,
        string? MacAddress,
        long? SpeedMbps,
        string? AdminStatus,
        string? OperStatus,
        long? LastInBps,
        long? LastOutBps,
        long? LastErrorsIn,
        long? LastErrorsOut);

    public sealed record IngestEventDto(
        Guid NetworkDeviceId,
        string? Severity,
        string? EventType,
        string? Message,
        DateTime? CreatedAt,
        DateTime? OccurredAt);

    public sealed record IngestCandidateDto(
        string IpAddress,
        string? MacAddress,
        string? Hostname,
        string? Vendor,
        string? SysObjectId,
        string? SysDescr,
        string? DetectedCategory,
        string? OpenPortsJson,
        IReadOnlyList<int>? OpenPorts,
        bool SnmpReachable);

    public sealed record NetworkProbeIngestRequest(
        IReadOnlyList<IngestSampleDto>? Samples = null,
        IReadOnlyList<IngestDeviceStatusDto>? DeviceStatuses = null,
        IReadOnlyList<IngestInterfaceDto>? Interfaces = null,
        IReadOnlyList<IngestEventDto>? Events = null,
        IReadOnlyList<IngestCandidateDto>? Candidates = null);

    [HttpGet("policy")]
    public async Task<IActionResult> GetPolicy(CancellationToken ct = default)
    {
        Response.Headers.CacheControl = "no-store";
        if (!TryGetAgentId(out var agentId))
            return Unauthorized();

        var (agent, blocked) = await GetAgentOrBlockAsync(agentId, allowPending: false);
        if (blocked is not null)
            return blocked;

        var site = await db.Sites.AsNoTracking().FirstOrDefaultAsync(s => s.Id == agent!.SiteId, ct);
        if (site is null)
            return NotFound();

        var cfg = await db.SiteNetworkProbeConfigs.FirstOrDefaultAsync(c => c.SiteId == agent!.SiteId, ct);
        if (cfg is null)
            return Ok(new { active = false, isActiveProbe = false });

        var now = DateTime.UtcNow;
        var isDesignated = cfg.PrimaryAgentId == agentId || cfg.BackupAgentId == agentId;
        if (!isDesignated)
            return Forbid();

        var leaseExpired = !cfg.ActiveLeaseExpiresAt.HasValue || cfg.ActiveLeaseExpiresAt.Value < now;
        if (cfg.ActiveAgentId != agentId)
        {
            if (leaseExpired && cfg.BackupAgentId == agentId)
            {
                cfg.ActiveAgentId = agentId;
                cfg.FailoverGraceUntilUtc = now.AddMinutes(2);
            }
            else if (cfg.PrimaryAgentId == agentId && leaseExpired)
            {
                cfg.ActiveAgentId = agentId;
            }
            else
            {
                return Ok(new { active = false, isActiveProbe = false, reason = "standby" });
            }
        }

        cfg.ActiveLeaseExpiresAt = now.AddSeconds(90);
        cfg.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        var devices = await db.NetworkDevices.AsNoTracking()
            .Where(d => d.SiteId == agent!.SiteId && d.IsEnabled && d.DeletedAt == null)
            .ToListAsync(ct);

        var deviceIds = devices.Select(d => d.Id).ToList();
        var monitoredIfMap = deviceIds.Count == 0
            ? new Dictionary<Guid, int[]>()
            : (await db.NetworkDeviceInterfaces.AsNoTracking()
                .Where(i => deviceIds.Contains(i.NetworkDeviceId) && i.IsMonitored)
                .Select(i => new { i.NetworkDeviceId, i.IfIndex })
                .ToListAsync(ct))
                .GroupBy(i => i.NetworkDeviceId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.IfIndex).OrderBy(x => x).ToArray());

        // Sempre filtra por ClientId do agente (isolamento cross-tenant) e inclui
        // todas as credenciais do cliente/site para descoberta inicial (mesmo com 0 dispositivos).
        var rawCreds = await db.NetworkCredentialProfiles.AsNoTracking()
            .Where(c => c.ClientId == site.ClientId && (c.SiteId == null || c.SiteId == site.Id))
            .ToListAsync(ct);

        var credentials = rawCreds.Select(c =>
        {
            var aad = $"{c.ClientId}:{c.SiteId?.ToString() ?? "client"}";
            return new
            {
                c.Id,
                c.Protocol,
                c.SnmpPort,
                v2cCommunity = string.IsNullOrEmpty(c.V2cCommunityEnc) ? null : secretProtector.UnprotectRequired(c.V2cCommunityEnc, aad),
                c.V3Username,
                c.V3SecurityLevel,
                c.V3AuthProtocol,
                v3AuthPassphrase = string.IsNullOrEmpty(c.V3AuthPassphraseEnc) ? null : secretProtector.UnprotectRequired(c.V3AuthPassphraseEnc, aad),
                c.V3PrivProtocol,
                v3PrivPassphrase = string.IsNullOrEmpty(c.V3PrivPassphraseEnc) ? null : secretProtector.UnprotectRequired(c.V3PrivPassphraseEnc, aad)
            };
        }).ToList();

        var allowedSubnets = ParseJsonArray<string>(cfg.AllowedSubnetsJson);

        return Ok(new
        {
            active = true,
            isActiveProbe = true,
            siteId = agent!.SiteId,
            leaseExpiresAt = cfg.ActiveLeaseExpiresAt,
            leaseExpiresAtUtc = cfg.ActiveLeaseExpiresAt,
            ttlSeconds = 60,
            allowedSubnets,
            allowedSubnetsJson = cfg.AllowedSubnetsJson,
            allowCgnatOverride = cfg.AllowCgnatOverride,
            defaultPollIntervalSeconds = cfg.DefaultPollIntervalSeconds,
            devices = devices.Select(d => new
            {
                d.Id,
                d.IpAddress,
                d.Category,
                d.ProfileKey,
                d.CredentialProfileId,
                d.PollIntervalSeconds,
                d.IcmpEnabled,
                tcpPorts = ParseJsonArray<int>(d.TcpPortsJson),
                d.TcpPortsJson,
                monitoredIfIndexes = monitoredIfMap.GetValueOrDefault(d.Id, [])
            }),
            credentials
        });
    }

    [HttpPost("ingest")]
    public async Task<IActionResult> Ingest(CancellationToken ct = default)
    {
        if (!TryGetAgentId(out var agentId))
            return Unauthorized();

        var (agent, blocked) = await GetAgentOrBlockAsync(agentId, allowPending: false);
        if (blocked is not null)
            return blocked;

        var siteId = agent!.SiteId;
        var cfg = await db.SiteNetworkProbeConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.SiteId == siteId, ct);
        if (cfg is null || (cfg.PrimaryAgentId != agentId && cfg.BackupAgentId != agentId && cfg.ActiveAgentId != agentId))
            return Forbid();

        NetworkProbeIngestRequest? request;
        try
        {
            var isGzip = Request.Headers.ContentEncoding.Any(v =>
                v is not null && v.Contains("gzip", StringComparison.OrdinalIgnoreCase));

            if (isGzip)
            {
                await using var gzip = new GZipStream(Request.Body, CompressionMode.Decompress);
                request = await JsonSerializer.DeserializeAsync<NetworkProbeIngestRequest>(gzip, JsonOpts, ct);
            }
            else
            {
                request = await JsonSerializer.DeserializeAsync<NetworkProbeIngestRequest>(Request.Body, JsonOpts, ct);
            }
        }
        catch (Exception)
        {
            return BadRequest(new { error = "Payload de ingestão inválido ou gzip corrompido." });
        }

        if (request is null)
            return BadRequest(new { error = "Payload vazio." });

        var now = DateTime.UtcNow;
        var siteDevices = await db.NetworkDevices
            .Where(d => d.SiteId == siteId && d.DeletedAt == null)
            .ToDictionaryAsync(d => d.Id, ct);

        var inGrace = cfg.FailoverGraceUntilUtc is DateTime g && g > now;

        // Valida isolamento estrito de SiteId para todas as amostras.
        var samplesAccepted = 0;
        if (request.Samples is { Count: > 0 })
        {
            foreach (var sample in request.Samples)
            {
                if (!siteDevices.ContainsKey(sample.NetworkDeviceId))
                    return Forbid();

                var value = sample.ValueDouble ?? sample.Value ?? 0d;
                var collectedAt = sample.CollectedAt ?? sample.CollectedAtUtc ?? now;

                db.NetworkMetricSamples.Add(new NetworkMetricSample
                {
                    NetworkDeviceId = sample.NetworkDeviceId,
                    InterfaceIndex = sample.InterfaceIndex,
                    MetricKey = sample.MetricKey,
                    ValueDouble = value,
                    CollectedAt = collectedAt == default ? now : collectedAt
                });
                samplesAccepted++;
            }
        }

        // Upsert de interfaces monitoradas.
        var interfacesAccepted = 0;
        if (request.Interfaces is { Count: > 0 })
        {
            var deviceIds = request.Interfaces.Select(i => i.NetworkDeviceId).Distinct().ToList();
            if (deviceIds.Any(id => !siteDevices.ContainsKey(id)))
                return Forbid();

            var existingIfaces = await db.NetworkDeviceInterfaces
                .Where(i => deviceIds.Contains(i.NetworkDeviceId))
                .ToDictionaryAsync(i => (i.NetworkDeviceId, i.IfIndex), ct);

            foreach (var iface in request.Interfaces)
            {
                if (existingIfaces.TryGetValue((iface.NetworkDeviceId, iface.IfIndex), out var row))
                {
                    row.Name = string.IsNullOrWhiteSpace(iface.Name) ? row.Name : iface.Name!;
                    row.Alias = iface.Alias ?? row.Alias;
                    row.MacAddress = iface.MacAddress ?? row.MacAddress;
                    row.SpeedMbps = iface.SpeedMbps ?? row.SpeedMbps;
                    row.AdminStatus = iface.AdminStatus ?? row.AdminStatus;
                    row.OperStatus = iface.OperStatus ?? row.OperStatus;
                    row.LastInBps = iface.LastInBps ?? row.LastInBps;
                    row.LastOutBps = iface.LastOutBps ?? row.LastOutBps;
                    row.LastErrorsIn = iface.LastErrorsIn ?? row.LastErrorsIn;
                    row.LastErrorsOut = iface.LastErrorsOut ?? row.LastErrorsOut;
                    row.UpdatedAt = now;
                }
                else
                {
                    db.NetworkDeviceInterfaces.Add(new NetworkDeviceInterface
                    {
                        Id = Guid.NewGuid(),
                        NetworkDeviceId = iface.NetworkDeviceId,
                        IfIndex = iface.IfIndex,
                        Name = string.IsNullOrWhiteSpace(iface.Name) ? $"if-{iface.IfIndex}" : iface.Name!,
                        Alias = iface.Alias,
                        MacAddress = iface.MacAddress,
                        SpeedMbps = iface.SpeedMbps,
                        AdminStatus = iface.AdminStatus,
                        OperStatus = iface.OperStatus,
                        LastInBps = iface.LastInBps,
                        LastOutBps = iface.LastOutBps,
                        LastErrorsIn = iface.LastErrorsIn,
                        LastErrorsOut = iface.LastErrorsOut,
                        UpdatedAt = now
                    });
                }
                interfacesAccepted++;
            }
        }

        // Atualiza status dos dispositivos avaliando gateway/pais ANTES dos filhos (anti-tempestade).
        var statusesById = siteDevices.ToDictionary(kv => kv.Key, kv => kv.Value.Status);
        if (request.DeviceStatuses is { Count: > 0 })
        {
            var orderedStatuses = request.DeviceStatuses
                .OrderBy(ds => ds.NetworkDeviceId == cfg.GatewayDeviceId ? 0 :
                               (siteDevices.TryGetValue(ds.NetworkDeviceId, out var d) && d.ParentDeviceId == null ? 1 : 2))
                .ToList();

            foreach (var ds in orderedStatuses)
            {
                if (!siteDevices.TryGetValue(ds.NetworkDeviceId, out var device))
                    return Forbid();

                var decision = alertEvaluator.EvaluateDeviceSample(
                    device,
                    ds.IsReachable,
                    ds.Metrics ?? new Dictionary<string, double>(),
                    cfg.GatewayDeviceId,
                    statusesById,
                    inGrace);

                device.Status = decision.NextStatus;
                statusesById[device.Id] = decision.NextStatus;
                device.ConsecutiveFailures = ds.IsReachable ? 0 : device.ConsecutiveFailures + 1;
                if (ds.IsReachable)
                    device.LastSeenAt = now;
                if (ds.LatencyMs.HasValue)
                    device.LastLatencyMs = ds.LatencyMs.Value;
                if (ds.PacketLossPct.HasValue)
                    device.PacketLossPct = ds.PacketLossPct.Value;
                if (ds.UptimeSeconds.HasValue)
                    device.UptimeSeconds = ds.UptimeSeconds.Value;
                if (!string.IsNullOrWhiteSpace(ds.SummaryJson))
                    device.SummaryJson = ds.SummaryJson;
                device.UpdatedAt = now;

                if (decision.ShouldEmitAlert || decision.SuppressedByParentId.HasValue)
                {
                    db.NetworkDeviceEvents.Add(new NetworkDeviceEvent
                    {
                        Id = Guid.NewGuid(),
                        NetworkDeviceId = device.Id,
                        SiteId = siteId,
                        Severity = decision.Severity,
                        EventType = decision.EventType,
                        Message = decision.Message,
                        SuppressedByParentId = decision.SuppressedByParentId,
                        CreatedAt = now
                    });
                }
            }
        }

        // Persiste eventos explícitos enviados pelo probe Go (isolamento estrito de SiteId).
        var eventsAccepted = 0;
        if (request.Events is { Count: > 0 })
        {
            foreach (var ev in request.Events)
            {
                if (!siteDevices.ContainsKey(ev.NetworkDeviceId))
                    return Forbid();

                db.NetworkDeviceEvents.Add(new NetworkDeviceEvent
                {
                    Id = Guid.NewGuid(),
                    NetworkDeviceId = ev.NetworkDeviceId,
                    SiteId = siteId,
                    Severity = string.IsNullOrWhiteSpace(ev.Severity) ? "Info" : ev.Severity!,
                    EventType = string.IsNullOrWhiteSpace(ev.EventType) ? "probe_event" : ev.EventType!,
                    Message = ev.Message ?? string.Empty,
                    CreatedAt = ev.OccurredAt ?? ev.CreatedAt ?? now
                });
                eventsAccepted++;
            }
        }

        // Upsert de candidatos descobertos.
        var candidatesAccepted = 0;
        if (request.Candidates is { Count: > 0 })
        {
            foreach (var c in request.Candidates)
            {
                if (string.IsNullOrWhiteSpace(c.IpAddress))
                    continue;

                var ip = c.IpAddress.Trim();
                var openPortsJson = c.OpenPorts is { Count: > 0 }
                    ? JsonSerializer.Serialize(c.OpenPorts)
                    : (string.IsNullOrWhiteSpace(c.OpenPortsJson) ? "[]" : c.OpenPortsJson!);

                var existing = await db.NetworkDiscoveryCandidates
                    .FirstOrDefaultAsync(x => x.SiteId == siteId && x.IpAddress == ip, ct);

                if (existing is null)
                {
                    db.NetworkDiscoveryCandidates.Add(new NetworkDiscoveryCandidate
                    {
                        Id = Guid.NewGuid(),
                        SiteId = siteId,
                        IpAddress = ip,
                        MacAddress = c.MacAddress,
                        Hostname = c.Hostname,
                        Vendor = c.Vendor,
                        SysObjectId = c.SysObjectId,
                        SysDescr = c.SysDescr,
                        DetectedCategory = string.IsNullOrWhiteSpace(c.DetectedCategory) ? "Other" : c.DetectedCategory!,
                        OpenPortsJson = openPortsJson,
                        SnmpReachable = c.SnmpReachable,
                        Status = "Pending",
                        FirstSeenAt = now,
                        LastSeenAt = now
                    });
                }
                else
                {
                    existing.MacAddress = c.MacAddress ?? existing.MacAddress;
                    existing.Hostname = c.Hostname ?? existing.Hostname;
                    existing.Vendor = c.Vendor ?? existing.Vendor;
                    existing.SysObjectId = c.SysObjectId ?? existing.SysObjectId;
                    existing.SysDescr = c.SysDescr ?? existing.SysDescr;
                    existing.OpenPortsJson = openPortsJson;
                    existing.SnmpReachable = c.SnmpReachable;
                    existing.LastSeenAt = now;
                }
                candidatesAccepted++;
            }
        }

        await db.SaveChangesAsync(ct);
        return Ok(new { samplesAccepted, interfacesAccepted, eventsAccepted, candidatesAccepted });
    }

    private static T[] ParseJsonArray<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize<T[]>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }
}
