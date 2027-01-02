using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Json;
using Discovery.Api.Filters;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.Interfaces.Security;
using Discovery.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Api.Controllers;

/// <summary>
/// Monitoramento Agentless / SNMP / Probe de Rede (Onda 3).
/// Credenciais SNMP são estritamente write-only (GET nunca retorna community/passphrases)
/// e criptografadas em modo fail-closed via ISecretProtector.ProtectRequired com AAD tenant:site.
/// </summary>
[ApiController]
[Route("api/v{version:apiVersion}/network")]
[RequirePermission(ResourceType.NetworkDevices, ActionType.View, ScopeSource.AccessList)]
public sealed class NetworkDevicesController(
    DiscoveryDbContext db,
    IScopeContext scopeContext,
    ISecretProtector secretProtector,
    IAgentCommandDispatcher commandDispatcher) : ControllerBase
{
    public sealed record UpsertProbeConfigRequest(
        Guid? PrimaryAgentId,
        Guid? BackupAgentId,
        string? AllowedSubnetsJson = null,
        bool AllowCgnatOverride = false,
        string? DiscoveryScheduleCron = null,
        int DefaultPollIntervalSeconds = 300,
        Guid? GatewayDeviceId = null);

    public sealed record CreateCredentialProfileRequest(
        Guid ClientId,
        Guid? SiteId,
        string Name,
        string Protocol = "SnmpV3",
        int SnmpPort = 161,
        string? V2cCommunity = null,
        string? V3Username = null,
        string? V3SecurityLevel = "AuthPriv",
        string? V3AuthProtocol = "SHA256",
        string? V3AuthPassphrase = null,
        string? V3PrivProtocol = "AES256",
        string? V3PrivPassphrase = null);

    public sealed record ApproveCandidateRequest(
        string? Name = null,
        string? Category = null,
        string? ProfileKey = null,
        Guid? CredentialProfileId = null,
        Guid? ParentDeviceId = null,
        bool CreateCmdbAsset = false);

    public sealed record UpsertNetworkDeviceRequest(
        Guid ClientId,
        Guid SiteId,
        string Name,
        string IpAddress,
        string? MacAddress = null,
        string Category = "Other",
        string? Vendor = null,
        string? Model = null,
        string? SerialNumber = null,
        string? FirmwareVersion = null,
        string ProfileKey = "icmp_tcp",
        Guid? CredentialProfileId = null,
        Guid? ParentDeviceId = null,
        int PollIntervalSeconds = 300,
        bool IcmpEnabled = true,
        string? TcpPortsJson = null,
        bool IsEnabled = true,
        int FailsBeforeAlert = 2,
        int SustainSamples = 1,
        bool AutoTicketEnabled = true);

    public sealed record ToggleInterfaceRequest(bool IsMonitored, bool? IsUplink = null);

    // ── Probe Config ───────────────────────────────────────────────────────

    [HttpGet("sites/{siteId:guid}/probe")]
    public async Task<IActionResult> GetProbeConfig(Guid siteId, CancellationToken ct = default)
    {
        var site = await db.Sites.AsNoTracking().FirstOrDefaultAsync(s => s.Id == siteId, ct);
        if (site is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.NetworkDevices, ActionType.View);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(site.ClientId))
            return Forbid();

        var cfg = await db.SiteNetworkProbeConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.SiteId == siteId, ct)
                  ?? new SiteNetworkProbeConfig { SiteId = siteId };

        var agentIds = new[] { cfg.PrimaryAgentId, cfg.BackupAgentId, cfg.ActiveAgentId }
            .Where(x => x.HasValue)
            .Select(x => x!.Value)
            .Distinct()
            .ToList();

        var agents = agentIds.Count == 0
            ? new Dictionary<Guid, (string Hostname, bool Online)>()
            : await db.Agents.AsNoTracking()
                .Where(a => agentIds.Contains(a.Id))
                .ToDictionaryAsync(a => a.Id, a => (a.Hostname, a.Status == Discovery.Core.Enums.AgentStatus.Online), ct);

        return Ok(new
        {
            cfg.SiteId,
            cfg.PrimaryAgentId,
            primaryAgentHostname = cfg.PrimaryAgentId.HasValue && agents.TryGetValue(cfg.PrimaryAgentId.Value, out var p) ? p.Hostname : null,
            primaryAgentOnline = cfg.PrimaryAgentId.HasValue && agents.TryGetValue(cfg.PrimaryAgentId.Value, out var po) && po.Item2,
            cfg.BackupAgentId,
            backupAgentHostname = cfg.BackupAgentId.HasValue && agents.TryGetValue(cfg.BackupAgentId.Value, out var b) ? b.Hostname : null,
            backupAgentOnline = cfg.BackupAgentId.HasValue && agents.TryGetValue(cfg.BackupAgentId.Value, out var bo) && bo.Item2,
            cfg.ActiveAgentId,
            cfg.ActiveLeaseExpiresAt,
            cfg.FailoverGraceUntilUtc,
            cfg.AllowedSubnetsJson,
            cfg.AllowCgnatOverride,
            cfg.DiscoveryScheduleCron,
            cfg.DefaultPollIntervalSeconds,
            cfg.GatewayDeviceId,
            cfg.UpdatedAt
        });
    }

    [HttpPut("sites/{siteId:guid}/probe")]
    [RequirePermission(ResourceType.NetworkDevices, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> UpsertProbeConfig(
        Guid siteId,
        [FromBody] UpsertProbeConfigRequest request,
        CancellationToken ct = default)
    {
        var site = await db.Sites.AsNoTracking().FirstOrDefaultAsync(s => s.Id == siteId, ct);
        if (site is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.NetworkDevices, ActionType.Edit);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(site.ClientId))
            return Forbid();

        if (request.PrimaryAgentId.HasValue &&
            !await db.Agents.AsNoTracking().AnyAsync(a => a.Id == request.PrimaryAgentId.Value && a.SiteId == siteId && a.DeletedAt == null, ct))
            return BadRequest(new { error = "PrimaryAgentId não pertence a este site." });

        if (request.BackupAgentId.HasValue &&
            !await db.Agents.AsNoTracking().AnyAsync(a => a.Id == request.BackupAgentId.Value && a.SiteId == siteId && a.DeletedAt == null, ct))
            return BadRequest(new { error = "BackupAgentId não pertence a este site." });

        if (!string.IsNullOrWhiteSpace(request.AllowedSubnetsJson))
        {
            var (validSubnets, subnetError) = ValidateAllowedSubnets(request.AllowedSubnetsJson, request.AllowCgnatOverride);
            if (!validSubnets)
                return BadRequest(new { error = subnetError });
        }

        var cfg = await db.SiteNetworkProbeConfigs.FirstOrDefaultAsync(c => c.SiteId == siteId, ct);
        if (cfg is null)
        {
            cfg = new SiteNetworkProbeConfig { SiteId = siteId };
            db.SiteNetworkProbeConfigs.Add(cfg);
        }

        var primaryChanged = cfg.PrimaryAgentId != request.PrimaryAgentId;
        cfg.PrimaryAgentId = request.PrimaryAgentId;
        cfg.BackupAgentId = request.BackupAgentId;
        if (primaryChanged || cfg.ActiveAgentId is null)
            cfg.ActiveAgentId = request.PrimaryAgentId;
        cfg.AllowedSubnetsJson = string.IsNullOrWhiteSpace(request.AllowedSubnetsJson) ? "[]" : request.AllowedSubnetsJson;
        cfg.AllowCgnatOverride = request.AllowCgnatOverride;
        cfg.DiscoveryScheduleCron = request.DiscoveryScheduleCron;
        cfg.DefaultPollIntervalSeconds = Math.Clamp(request.DefaultPollIntervalSeconds, 60, 3600);
        cfg.GatewayDeviceId = request.GatewayDeviceId;
        cfg.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        return Ok(cfg);
    }

    // ── Credenciais SNMP (Write-Only, Fail-Closed) ─────────────────────────

    [HttpGet("credentials")]
    public async Task<IActionResult> ListCredentials(
        [FromQuery] Guid? clientId = null,
        [FromQuery] Guid? siteId = null,
        CancellationToken ct = default)
    {
        var access = await scopeContext.GetAccessAsync(ResourceType.NetworkDevices, ActionType.View);
        var query = db.NetworkCredentialProfiles.AsNoTracking();
        if (!access.HasGlobalAccess)
            query = query.Where(c => access.AllowedClientIds.Contains(c.ClientId));
        if (clientId.HasValue)
            query = query.Where(c => c.ClientId == clientId.Value);
        if (siteId.HasValue)
            query = query.Where(c => c.SiteId == null || c.SiteId == siteId.Value);

        // NUNCA retorna community ou passphrases — apenas metadados/máscara.
        var items = await query.OrderBy(c => c.Name)
            .Select(c => new
            {
                c.Id,
                c.ClientId,
                c.SiteId,
                c.Name,
                c.Protocol,
                c.SnmpPort,
                c.V3Username,
                c.V3SecurityLevel,
                c.V3AuthProtocol,
                c.V3PrivProtocol,
                hasV2cCommunity = c.V2cCommunityEnc != null,
                hasV3AuthPassphrase = c.V3AuthPassphraseEnc != null,
                hasV3PrivPassphrase = c.V3PrivPassphraseEnc != null,
                c.CreatedBy,
                c.CreatedAt
            })
            .ToListAsync(ct);

        return Ok(items);
    }

    [HttpPost("credentials")]
    [RequirePermission(ResourceType.NetworkDevices, ActionType.Create, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateCredential(
        [FromBody] CreateCredentialProfileRequest request,
        CancellationToken ct = default)
    {
        var access = await scopeContext.GetAccessAsync(ResourceType.NetworkDevices, ActionType.Create);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(request.ClientId))
            return Forbid();

        if (!secretProtector.IsEnabled)
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { error = "Criptografia fail-closed indisponível. Configure DISCOVERY_ENCRYPTION_KEY_BASE64 antes de salvar credenciais SNMP." });

        var aad = $"{request.ClientId}:{request.SiteId?.ToString() ?? "client"}";
        var profile = new NetworkCredentialProfile
        {
            Id = Guid.NewGuid(),
            ClientId = request.ClientId,
            SiteId = request.SiteId,
            Name = request.Name.Trim(),
            Protocol = request.Protocol,
            SnmpPort = request.SnmpPort is > 0 and <= 65535 ? request.SnmpPort : 161,
            V2cCommunityEnc = string.IsNullOrEmpty(request.V2cCommunity) ? null : secretProtector.ProtectRequired(request.V2cCommunity, aad),
            V3Username = request.V3Username?.Trim(),
            V3SecurityLevel = request.V3SecurityLevel,
            V3AuthProtocol = request.V3AuthProtocol,
            V3AuthPassphraseEnc = string.IsNullOrEmpty(request.V3AuthPassphrase) ? null : secretProtector.ProtectRequired(request.V3AuthPassphrase, aad),
            V3PrivProtocol = request.V3PrivProtocol,
            V3PrivPassphraseEnc = string.IsNullOrEmpty(request.V3PrivPassphrase) ? null : secretProtector.ProtectRequired(request.V3PrivPassphrase, aad),
            CreatedBy = User.Identity?.Name ?? User.FindFirstValue(ClaimTypes.Email),
            CreatedAt = DateTime.UtcNow
        };

        db.NetworkCredentialProfiles.Add(profile);
        await db.SaveChangesAsync(ct);

        return CreatedAtAction(nameof(ListCredentials), new { id = profile.Id }, new
        {
            profile.Id,
            profile.ClientId,
            profile.SiteId,
            profile.Name,
            profile.Protocol,
            profile.SnmpPort,
            profile.V3Username,
            profile.V3SecurityLevel,
            profile.CreatedAt
        });
    }

    [HttpDelete("credentials/{id:guid}")]
    [RequirePermission(ResourceType.NetworkDevices, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> DeleteCredential(Guid id, CancellationToken ct = default)
    {
        var profile = await db.NetworkCredentialProfiles.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (profile is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.NetworkDevices, ActionType.Delete);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(profile.ClientId))
            return Forbid();

        db.NetworkCredentialProfiles.Remove(profile);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    // ── Descoberta & Candidatos ────────────────────────────────────────────

    [HttpPost("sites/{siteId:guid}/discover")]
    [RequirePermission(ResourceType.NetworkDevices, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> TriggerDiscovery(Guid siteId, CancellationToken ct = default)
    {
        var site = await db.Sites.AsNoTracking().FirstOrDefaultAsync(s => s.Id == siteId, ct);
        if (site is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.NetworkDevices, ActionType.Execute);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(site.ClientId))
            return Forbid();

        var cfg = await db.SiteNetworkProbeConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.SiteId == siteId, ct);
        if (cfg?.ActiveAgentId is null && cfg?.PrimaryAgentId is null)
            return BadRequest(new { error = "Configure um Probe Primário para o site antes de descobrir a rede." });

        var targetAgentId = (cfg.ActiveAgentId ?? cfg.PrimaryAgentId)!.Value;
        var cmd = new AgentCommand
        {
            AgentId = targetAgentId,
            CommandType = CommandType.NetworkProbeDiscover,
            Payload = JsonSerializer.Serialize(new
            {
                type = "netprobe.discover",
                siteId,
                allowedSubnetsJson = cfg.AllowedSubnetsJson
            })
        };
        var dispatched = await commandDispatcher.DispatchAsync(cmd, ct);

        return Accepted(new
        {
            queued = true,
            commandId = dispatched.Id,
            message = "Descoberta de rede enfileirada para o probe ativo.",
            siteId,
            probeAgentId = targetAgentId,
            requestedAt = DateTime.UtcNow
        });
    }

    private static (bool Valid, string? Error) ValidateAllowedSubnets(string json, bool allowCgnat)
    {
        string[]? cidrs;
        try
        {
            cidrs = JsonSerializer.Deserialize<string[]>(json);
        }
        catch
        {
            return (false, "AllowedSubnetsJson deve ser um array JSON de CIDRs.");
        }

        if (cidrs is null)
            return (true, null);

        foreach (var raw in cidrs)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            var parts = raw.Trim().Split('/');
            if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var ip) || !int.TryParse(parts[1], out var prefix))
                return (false, $"CIDR inválido: {raw}");
            if (ip.AddressFamily != AddressFamily.InterNetwork)
                return (false, $"Apenas sub-redes IPv4 RFC1918 são permitidas: {raw}");
            if (prefix < 22 || prefix > 32)
                return (false, $"Tamanho de sub-rede inválido (máximo /22): {raw}");

            var b = ip.GetAddressBytes();
            var isRfc1918 = b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
            var isCgnat = b[0] == 100 && b[1] >= 64 && b[1] <= 127;
            if (!isRfc1918 && !(allowCgnat && isCgnat))
                return (false, $"Sub-rede fora de RFC1918 não permitida: {raw}");
        }

        return (true, null);
    }

    [HttpGet("sites/{siteId:guid}/candidates")]
    public async Task<IActionResult> ListCandidates(
        Guid siteId,
        [FromQuery] string? status = "Pending",
        CancellationToken ct = default)
    {
        var site = await db.Sites.AsNoTracking().FirstOrDefaultAsync(s => s.Id == siteId, ct);
        if (site is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.NetworkDevices, ActionType.View);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(site.ClientId))
            return Forbid();

        var query = db.NetworkDiscoveryCandidates.AsNoTracking().Where(c => c.SiteId == siteId);
        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(c => c.Status == status);

        return Ok(await query.OrderByDescending(c => c.LastSeenAt).ToListAsync(ct));
    }

    [HttpPost("candidates/{id:guid}/approve")]
    [RequirePermission(ResourceType.NetworkDevices, ActionType.Create, ScopeSource.AccessList)]
    public async Task<IActionResult> ApproveCandidate(
        Guid id,
        [FromBody] ApproveCandidateRequest request,
        CancellationToken ct = default)
    {
        var candidate = await db.NetworkDiscoveryCandidates.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (candidate is null)
            return NotFound();

        var site = await db.Sites.AsNoTracking().FirstOrDefaultAsync(s => s.Id == candidate.SiteId, ct);
        if (site is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.NetworkDevices, ActionType.Create);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(site.ClientId))
            return Forbid();

        if (request.CredentialProfileId.HasValue &&
            !await db.NetworkCredentialProfiles.AsNoTracking().AnyAsync(c => c.Id == request.CredentialProfileId.Value && c.ClientId == site.ClientId, ct))
            return BadRequest(new { error = "CredentialProfileId não pertence a este cliente." });

        var now = DateTime.UtcNow;
        var device = new NetworkDevice
        {
            Id = Guid.NewGuid(),
            ClientId = site.ClientId,
            SiteId = site.Id,
            Name = string.IsNullOrWhiteSpace(request.Name) ? (candidate.Hostname ?? candidate.IpAddress) : request.Name.Trim(),
            IpAddress = candidate.IpAddress,
            MacAddress = candidate.MacAddress,
            Category = string.IsNullOrWhiteSpace(request.Category) ? candidate.DetectedCategory : request.Category.Trim(),
            Vendor = candidate.Vendor,
            ProfileKey = string.IsNullOrWhiteSpace(request.ProfileKey) ? "icmp_tcp" : request.ProfileKey.Trim(),
            CredentialProfileId = request.CredentialProfileId ?? candidate.MatchedCredentialId,
            ParentDeviceId = request.ParentDeviceId,
            Status = NetworkDeviceStatus.Unknown,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.NetworkDevices.Add(device);

        candidate.Status = "Approved";

        Guid? assetId = null;
        if (request.CreateCmdbAsset)
        {
            var asset = new Asset
            {
                Id = Guid.NewGuid(),
                ClientId = site.ClientId,
                SiteId = site.Id,
                AssetTag = $"NET-{device.Id.ToString()[..8].ToUpperInvariant()}",
                QrToken = AssetsController.GenerateQrToken(),
                Name = device.Name,
                Category = "NetworkHardware",
                Status = "Active",
                Manufacturer = device.Vendor,
                NetworkDeviceId = device.Id,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Assets.Add(asset);
            assetId = asset.Id;
        }

        await db.SaveChangesAsync(ct);
        return Ok(new { device, assetId });
    }

    [HttpPost("candidates/{id:guid}/ignore")]
    [RequirePermission(ResourceType.NetworkDevices, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> IgnoreCandidate(Guid id, CancellationToken ct = default)
    {
        var candidate = await db.NetworkDiscoveryCandidates.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (candidate is null)
            return NotFound();

        var site = await db.Sites.AsNoTracking().FirstOrDefaultAsync(s => s.Id == candidate.SiteId, ct);
        if (site is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.NetworkDevices, ActionType.Edit);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(site.ClientId))
            return Forbid();

        candidate.Status = "Ignored";
        await db.SaveChangesAsync(ct);
        return Ok(new { id, status = "Ignored" });
    }

    // ── Dispositivos ───────────────────────────────────────────────────────

    [HttpGet("devices")]
    public async Task<IActionResult> ListDevices(
        [FromQuery] Guid? clientId = null,
        [FromQuery] Guid? siteId = null,
        [FromQuery] string? category = null,
        [FromQuery] string? status = null,
        [FromQuery] string? search = null,
        CancellationToken ct = default)
    {
        var access = await scopeContext.GetAccessAsync(ResourceType.NetworkDevices, ActionType.View);
        var query = db.NetworkDevices.AsNoTracking().Where(d => d.DeletedAt == null);
        if (!access.HasGlobalAccess)
            query = query.Where(d => access.AllowedClientIds.Contains(d.ClientId));
        if (clientId.HasValue)
            query = query.Where(d => d.ClientId == clientId.Value);
        if (siteId.HasValue)
            query = query.Where(d => d.SiteId == siteId.Value);
        if (!string.IsNullOrWhiteSpace(category))
            query = query.Where(d => d.Category == category);
        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(d => d.Status == status);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLowerInvariant();
            query = query.Where(d =>
                d.Name.ToLower().Contains(term) ||
                d.IpAddress.ToLower().Contains(term) ||
                (d.Vendor != null && d.Vendor.ToLower().Contains(term)) ||
                (d.Model != null && d.Model.ToLower().Contains(term)));
        }

        var devices = await query.OrderBy(d => d.Name).Take(500).ToListAsync(ct);
        var cIds = devices.Select(d => d.ClientId).Distinct().ToList();
        var sIds = devices.Select(d => d.SiteId).Distinct().ToList();
        var clientNames = cIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Clients.AsNoTracking().Where(c => cIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name, ct);
        var siteNames = sIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Sites.AsNoTracking().Where(s => sIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name, ct);

        return Ok(devices.Select(d => new
        {
            d.Id,
            d.ClientId,
            clientName = clientNames.GetValueOrDefault(d.ClientId),
            d.SiteId,
            siteName = siteNames.GetValueOrDefault(d.SiteId),
            d.Name,
            d.IpAddress,
            d.MacAddress,
            d.Category,
            d.Vendor,
            d.Model,
            d.SerialNumber,
            d.FirmwareVersion,
            d.ProfileKey,
            d.CredentialProfileId,
            d.ParentDeviceId,
            d.PollIntervalSeconds,
            d.IcmpEnabled,
            d.TcpPortsJson,
            d.IsEnabled,
            d.Status,
            d.LastSeenAt,
            d.LastLatencyMs,
            d.PacketLossPct,
            d.UptimeSeconds,
            d.ConsecutiveFailures,
            d.FailsBeforeAlert,
            d.SustainSamples,
            d.AutoTicketEnabled,
            d.SummaryJson,
            d.CreatedAt,
            d.UpdatedAt
        }));
    }

    [HttpGet("devices/{id:guid}")]
    public async Task<IActionResult> GetDevice(Guid id, CancellationToken ct = default)
    {
        var device = await db.NetworkDevices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id && d.DeletedAt == null, ct);
        if (device is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.NetworkDevices, ActionType.View);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(device.ClientId))
            return Forbid();

        var interfaces = await db.NetworkDeviceInterfaces.AsNoTracking()
            .Where(i => i.NetworkDeviceId == id)
            .OrderBy(i => i.IfIndex)
            .ToListAsync(ct);

        var events = await db.NetworkDeviceEvents.AsNoTracking()
            .Where(e => e.NetworkDeviceId == id)
            .OrderByDescending(e => e.CreatedAt)
            .Take(50)
            .ToListAsync(ct);

        return Ok(new { device, interfaces, events });
    }

    [HttpGet("devices/{deviceId:guid}/interfaces")]
    public async Task<IActionResult> GetDeviceInterfaces(Guid deviceId, CancellationToken ct = default)
    {
        var device = await db.NetworkDevices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deviceId && d.DeletedAt == null, ct);
        if (device is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.NetworkDevices, ActionType.View);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(device.ClientId))
            return Forbid();

        var interfaces = await db.NetworkDeviceInterfaces.AsNoTracking()
            .Where(i => i.NetworkDeviceId == deviceId)
            .OrderBy(i => i.IfIndex)
            .ToListAsync(ct);

        return Ok(interfaces);
    }

    [HttpGet("devices/{deviceId:guid}/events")]
    public async Task<IActionResult> GetDeviceEvents(
        Guid deviceId,
        [FromQuery] int limit = 100,
        CancellationToken ct = default)
    {
        var device = await db.NetworkDevices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deviceId && d.DeletedAt == null, ct);
        if (device is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.NetworkDevices, ActionType.View);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(device.ClientId))
            return Forbid();

        var events = await db.NetworkDeviceEvents.AsNoTracking()
            .Where(e => e.NetworkDeviceId == deviceId)
            .OrderByDescending(e => e.CreatedAt)
            .Take(Math.Clamp(limit, 1, 500))
            .ToListAsync(ct);

        return Ok(events);
    }

    [HttpPost("devices")]
    [RequirePermission(ResourceType.NetworkDevices, ActionType.Create, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateDevice([FromBody] UpsertNetworkDeviceRequest request, CancellationToken ct = default)
    {
        var access = await scopeContext.GetAccessAsync(ResourceType.NetworkDevices, ActionType.Create);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(request.ClientId))
            return Forbid();

        if (request.CredentialProfileId.HasValue &&
            !await db.NetworkCredentialProfiles.AsNoTracking().AnyAsync(c => c.Id == request.CredentialProfileId.Value && c.ClientId == request.ClientId, ct))
            return BadRequest(new { error = "CredentialProfileId não pertence a este cliente." });

        var now = DateTime.UtcNow;
        var device = new NetworkDevice
        {
            Id = Guid.NewGuid(),
            ClientId = request.ClientId,
            SiteId = request.SiteId,
            Name = request.Name.Trim(),
            IpAddress = request.IpAddress.Trim(),
            MacAddress = request.MacAddress?.Trim(),
            Category = request.Category,
            Vendor = request.Vendor?.Trim(),
            Model = request.Model?.Trim(),
            SerialNumber = request.SerialNumber?.Trim(),
            FirmwareVersion = request.FirmwareVersion?.Trim(),
            ProfileKey = request.ProfileKey,
            CredentialProfileId = request.CredentialProfileId,
            ParentDeviceId = request.ParentDeviceId,
            PollIntervalSeconds = Math.Clamp(request.PollIntervalSeconds, 60, 3600),
            IcmpEnabled = request.IcmpEnabled,
            TcpPortsJson = string.IsNullOrWhiteSpace(request.TcpPortsJson) ? "[]" : request.TcpPortsJson,
            IsEnabled = request.IsEnabled,
            FailsBeforeAlert = Math.Max(1, request.FailsBeforeAlert),
            SustainSamples = Math.Max(1, request.SustainSamples),
            AutoTicketEnabled = request.AutoTicketEnabled,
            Status = NetworkDeviceStatus.Unknown,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.NetworkDevices.Add(device);
        await db.SaveChangesAsync(ct);
        return CreatedAtAction(nameof(GetDevice), new { id = device.Id }, device);
    }

    [HttpPut("devices/{id:guid}")]
    [RequirePermission(ResourceType.NetworkDevices, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> UpdateDevice(Guid id, [FromBody] UpsertNetworkDeviceRequest request, CancellationToken ct = default)
    {
        var device = await db.NetworkDevices.FirstOrDefaultAsync(d => d.Id == id && d.DeletedAt == null, ct);
        if (device is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.NetworkDevices, ActionType.Edit);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(device.ClientId))
            return Forbid();

        if (request.CredentialProfileId.HasValue &&
            !await db.NetworkCredentialProfiles.AsNoTracking().AnyAsync(c => c.Id == request.CredentialProfileId.Value && c.ClientId == device.ClientId, ct))
            return BadRequest(new { error = "CredentialProfileId não pertence a este cliente." });

        device.Name = request.Name.Trim();
        device.IpAddress = request.IpAddress.Trim();
        device.MacAddress = request.MacAddress?.Trim();
        device.Category = request.Category;
        device.Vendor = request.Vendor?.Trim();
        device.Model = request.Model?.Trim();
        device.ProfileKey = request.ProfileKey;
        device.CredentialProfileId = request.CredentialProfileId;
        device.ParentDeviceId = request.ParentDeviceId;
        device.PollIntervalSeconds = Math.Clamp(request.PollIntervalSeconds, 60, 3600);
        device.IcmpEnabled = request.IcmpEnabled;
        if (!string.IsNullOrWhiteSpace(request.TcpPortsJson))
            device.TcpPortsJson = request.TcpPortsJson;
        device.IsEnabled = request.IsEnabled;
        device.FailsBeforeAlert = Math.Max(1, request.FailsBeforeAlert);
        device.SustainSamples = Math.Max(1, request.SustainSamples);
        device.AutoTicketEnabled = request.AutoTicketEnabled;
        device.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        return Ok(device);
    }

    [HttpPatch("devices/{deviceId:guid}/interfaces/{ifIndex:int}")]
    [RequirePermission(ResourceType.NetworkDevices, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> ToggleInterface(
        Guid deviceId,
        int ifIndex,
        [FromBody] ToggleInterfaceRequest request,
        CancellationToken ct = default)
    {
        var device = await db.NetworkDevices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deviceId && d.DeletedAt == null, ct);
        if (device is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.NetworkDevices, ActionType.Edit);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(device.ClientId))
            return Forbid();

        var iface = await db.NetworkDeviceInterfaces.FirstOrDefaultAsync(
            i => i.NetworkDeviceId == deviceId && i.IfIndex == ifIndex, ct);
        if (iface is null)
            return NotFound();

        iface.IsMonitored = request.IsMonitored;
        if (request.IsUplink.HasValue)
            iface.IsUplink = request.IsUplink.Value;
        iface.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        return Ok(iface);
    }

    [HttpGet("devices/{deviceId:guid}/metrics")]
    public async Task<IActionResult> GetDeviceMetrics(
        Guid deviceId,
        [FromQuery] string? metricKey = null,
        [FromQuery] int hours = 24,
        CancellationToken ct = default)
    {
        var device = await db.NetworkDevices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deviceId && d.DeletedAt == null, ct);
        if (device is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.NetworkDevices, ActionType.View);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(device.ClientId))
            return Forbid();

        var since = DateTime.UtcNow.AddHours(-Math.Clamp(hours, 1, 720));
        if (hours <= 48)
        {
            var q = db.NetworkMetricSamples.AsNoTracking()
                .Where(s => s.NetworkDeviceId == deviceId && s.CollectedAt >= since);
            if (!string.IsNullOrWhiteSpace(metricKey))
                q = q.Where(s => s.MetricKey == metricKey);
            var samples = await q.OrderBy(s => s.CollectedAt).Take(1000).ToListAsync(ct);
            return Ok(samples.Select(s => new
            {
                collectedAt = s.CollectedAt,
                metricKey = s.MetricKey,
                value = s.ValueDouble,
                interfaceIndex = s.InterfaceIndex,
                minVal = (double?)s.ValueDouble,
                maxVal = (double?)s.ValueDouble
            }));
        }

        var rq = db.NetworkMetricRollups.AsNoTracking()
            .Where(r => r.NetworkDeviceId == deviceId && r.BucketStartUtc >= since);
        if (!string.IsNullOrWhiteSpace(metricKey))
            rq = rq.Where(r => r.MetricKey == metricKey);
        var rollups = await rq.OrderBy(r => r.BucketStartUtc).Take(1000).ToListAsync(ct);
        return Ok(rollups.Select(r => new
        {
            collectedAt = r.BucketStartUtc,
            metricKey = r.MetricKey,
            value = r.AvgVal,
            interfaceIndex = r.InterfaceIndex,
            minVal = (double?)r.MinVal,
            maxVal = (double?)r.MaxVal
        }));
    }

    [HttpDelete("devices/{id:guid}")]
    [RequirePermission(ResourceType.NetworkDevices, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> DeleteDevice(Guid id, CancellationToken ct = default)
    {
        var device = await db.NetworkDevices.FirstOrDefaultAsync(d => d.Id == id && d.DeletedAt == null, ct);
        if (device is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.NetworkDevices, ActionType.Delete);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(device.ClientId))
            return Forbid();

        device.DeletedAt = DateTime.UtcNow;
        device.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return NoContent();
    }
}
