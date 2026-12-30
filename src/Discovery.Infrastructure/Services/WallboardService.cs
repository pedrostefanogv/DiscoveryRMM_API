using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Identity;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services;

public sealed partial class WallboardService(
    DiscoveryDbContext db,
    IReportExplorerService explorerService,
    IMemoryCache memoryCache,
    ILogger<WallboardService> logger)
{
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // Base32 sem 0/O/1/I/L
    private const string ClaimCachePrefix = "wallboard:pair:claim:";
    private const string DataCachePrefix = "wallboard:data:";
    private const string SeenCachePrefix = "wallboard:seen:";
    private const string SeenDbCachePrefix = "wallboard:seen:db:";
    private static readonly TimeSpan HeartbeatPersistInterval = TimeSpan.FromMinutes(5);

    private static readonly ConcurrentDictionary<string, Lazy<Task<CachedWallboardData>>> InFlight = new();
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    [GeneratedRegex(@"[a-zA-Z0-9._%+\-]+@[a-zA-Z0-9.\-]+\.[a-zA-Z]{2,}", RegexOptions.Compiled)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", RegexOptions.Compiled)]
    private static partial Regex Ipv4Regex();

    private sealed record CachedWallboardData(
        ReportExploreResponse Payload,
        DateTime GeneratedAtUtc,
        DateTime FreshUntilUtc,
        string ETag);

    // ── Public Pairing Flow ──────────────────────────────────────────────────

    public async Task<StartDisplayPairingResponse> StartPairingAsync(
        string? clientIp,
        string? userAgent,
        string publicOrigin,
        CancellationToken ct = default)
    {
        var userCode = await GenerateUniqueUserCodeAsync(ct);
        var deviceSecret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var now = DateTime.UtcNow;
        var expiresAt = now.Add(DisplayPairingCode.CodeTtl);

        var entity = new DisplayPairingCode
        {
            Id = Guid.NewGuid(),
            UserCode = userCode,
            DeviceSecretHash = Sha256Hex(deviceSecret),
            Status = DisplayPairingCode.StatusPending,
            ClientIp = Clip(clientIp, 64),
            UserAgent = Clip(userAgent, 300),
            ExpiresAt = expiresAt,
            CreatedAt = now
        };

        db.DisplayPairingCodes.Add(entity);
        await db.SaveChangesAsync(ct);

        var qrUrl = $"{publicOrigin.TrimEnd('/')}/reports/displays/pair?code={Uri.EscapeDataString(userCode)}";
        return new StartDisplayPairingResponse(entity.Id, userCode, deviceSecret, qrUrl, expiresAt, PollIntervalSeconds: 3);
    }

    public async Task<PollDisplayPairingResponse> PollPairingAsync(
        PollDisplayPairingRequest request,
        CancellationToken ct = default)
    {
        var entity = await db.DisplayPairingCodes.FirstOrDefaultAsync(p => p.Id == request.PairingId, ct);
        if (entity is null)
            return new PollDisplayPairingResponse("expired", Message: "Solicitação de pareamento não encontrada.");

        var providedHash = Sha256Hex(request.DeviceSecret ?? string.Empty);
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(entity.DeviceSecretHash),
                Encoding.UTF8.GetBytes(providedHash)))
        {
            return new PollDisplayPairingResponse("denied", Message: "Segredo do dispositivo inválido.");
        }

        if (entity.ExpiresAt <= DateTime.UtcNow && entity.Status == DisplayPairingCode.StatusPending)
        {
            entity.Status = DisplayPairingCode.StatusExpired;
            await db.SaveChangesAsync(ct);
            return new PollDisplayPairingResponse("expired", Message: "Código expirado. Gerando novo QR Code...");
        }

        if (entity.Status == DisplayPairingCode.StatusPending)
            return new PollDisplayPairingResponse("pending");

        if (entity.Status == DisplayPairingCode.StatusApproved && entity.DisplayDeviceId.HasValue)
        {
            var claimKey = ClaimCachePrefix + entity.Id.ToString("N");
            if (!memoryCache.TryGetValue(claimKey, out string? rawToken) || string.IsNullOrWhiteSpace(rawToken))
            {
                entity.Status = DisplayPairingCode.StatusExpired;
                await db.SaveChangesAsync(ct);
                return new PollDisplayPairingResponse("expired", Message: "Janela de retirada do token expirou. Gere um novo QR Code.");
            }

            // One-time claim: remove do cache e marca como consumed!
            memoryCache.Remove(claimKey);
            entity.Status = DisplayPairingCode.StatusConsumed;
            await db.SaveChangesAsync(ct);

            var device = await db.DisplayDevices.AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == entity.DisplayDeviceId.Value, ct);
            var config = device is null ? null : await BuildPublicConfigAsync(device, null, ct);

            return new PollDisplayPairingResponse("approved", rawToken, entity.DisplayDeviceId, config);
        }

        return new PollDisplayPairingResponse("expired", Message: "Código já utilizado ou expirado.");
    }

    // ── Admin / Management Flow ──────────────────────────────────────────────

    public async Task<DisplayPairingPreviewDto?> GetPairingPreviewAsync(string userCode, CancellationToken ct = default)
    {
        var normalized = NormalizeUserCode(userCode);
        var entity = await db.DisplayPairingCodes.AsNoTracking()
            .FirstOrDefaultAsync(p => p.UserCode == normalized && p.Status == DisplayPairingCode.StatusPending, ct);

        if (entity is null || entity.ExpiresAt <= DateTime.UtcNow)
            return null;

        return new DisplayPairingPreviewDto(
            entity.Id,
            entity.UserCode,
            entity.Status,
            entity.ClientIp,
            entity.UserAgent,
            entity.ExpiresAt,
            entity.CreatedAt);
    }

    public async Task<DisplayDeviceDto> ApprovePairingAsync(
        ApproveDisplayPairingRequest request,
        ReportScopeResolution scope,
        Guid userId,
        CancellationToken ct = default)
    {
        if (!scope.Allowed)
            throw new UnauthorizedAccessException(scope.Error ?? "Acesso negado.");

        var normalized = NormalizeUserCode(request.UserCode);
        var pairing = await db.DisplayPairingCodes
            .FirstOrDefaultAsync(p => p.UserCode == normalized && p.Status == DisplayPairingCode.StatusPending, ct)
            ?? throw new KeyNotFoundException("Código de pareamento inválido ou já utilizado.");

        if (pairing.ExpiresAt <= DateTime.UtcNow)
        {
            pairing.Status = DisplayPairingCode.StatusExpired;
            await db.SaveChangesAsync(ct);
            throw new InvalidOperationException("Código de pareamento expirado.");
        }

        var validDays = Math.Clamp(request.ValidDays <= 0 ? DisplayDevice.DefaultValidDays : request.ValidDays, 1, DisplayDevice.MaxValidDays);
        var refresh = Math.Clamp(request.RefreshIntervalSeconds, DisplayDevice.MinRefreshSeconds, DisplayDevice.MaxRefreshSeconds);
        var theme = string.Equals(request.Theme, DisplayDevice.ThemeLight, StringComparison.OrdinalIgnoreCase)
            ? DisplayDevice.ThemeLight
            : DisplayDevice.ThemeDarkNoc;

        var playlist = (request.Playlist ?? [])
            .Select(p => new DisplayPlaylistItemDto(
                p.ExplorerId,
                Math.Clamp(p.DurationSeconds <= 0 ? 60 : p.DurationSeconds, 15, 600),
                string.IsNullOrWhiteSpace(p.TitleOverride) ? null : p.TitleOverride.Trim()))
            .ToList();

        var primaryExplorerId = request.PrimaryExplorerId ?? playlist.FirstOrDefault()?.ExplorerId;
        var rawToken = "dtv_" + Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var now = DateTime.UtcNow;
        var (expMode, offlineMins, expiresAt) = NormalizeExpirationPolicy(
            request.ExpirationMode, request.ValidDays, request.OfflineRevokeMinutes, now);

        var snapshot = new DisplayScopeSnapshotDto(
            scope.IsGlobal,
            scope.IsGlobal ? request.ClientId : scope.ClientId,
            scope.IsGlobal ? request.SiteId : scope.SiteId,
            scope.AllowedClientIds);

        var device = new DisplayDevice
        {
            Id = Guid.NewGuid(),
            Name = string.IsNullOrWhiteSpace(request.Name) ? "TV Wallboard" : request.Name.Trim(),
            LocationLabel = string.IsNullOrWhiteSpace(request.LocationLabel) ? null : request.LocationLabel.Trim(),
            TokenHash = Sha256Hex(rawToken),
            TokenPrefix = rawToken[..Math.Min(12, rawToken.Length)],
            Status = DisplayDevice.StatusActive,
            ExpirationMode = expMode,
            OfflineRevokeMinutes = offlineMins,
            AuthorizedByUserId = userId,
            AuthorizedScopeJson = JsonSerializer.Serialize(snapshot, JsonOpts),
            ClientId = snapshot.ClientId,
            SiteId = snapshot.SiteId,
            PrimaryExplorerId = primaryExplorerId,
            PlaylistJson = JsonSerializer.Serialize(playlist, JsonOpts),
            RefreshIntervalSeconds = refresh,
            Theme = theme,
            MaskSensitiveFields = request.MaskSensitiveFields,
            ConfigVersion = 1,
            ExpiresAt = expiresAt,
            LastPairedAt = now,
            LastIp = pairing.ClientIp,
            UserAgent = pairing.UserAgent,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.DisplayDevices.Add(device);
        pairing.Status = DisplayPairingCode.StatusApproved;
        pairing.DisplayDeviceId = device.Id;
        pairing.ApprovedByUserId = userId;
        pairing.ApprovedAt = now;
        await db.SaveChangesAsync(ct);

        // One-time claim em memória (TTL 120s) — nunca salva token em texto puro no Postgres
        memoryCache.Set(ClaimCachePrefix + pairing.Id.ToString("N"), rawToken, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(120),
            Size = 1
        });

        var dtos = await MapDeviceDtosAsync([device], ct);
        return dtos[0];
    }

    public async Task<IReadOnlyList<DisplayDeviceDto>> ListAsync(
        Guid? clientId,
        ReportScopeResolution scope,
        bool includeArchived = false,
        CancellationToken ct = default)
    {
        var q = db.DisplayDevices.AsQueryable();
        if (!includeArchived)
            q = q.Where(d => d.ArchivedAt == null);

        if (!scope.IsGlobal)
        {
            if (scope.ClientId.HasValue)
                q = q.Where(d => d.ClientId == scope.ClientId.Value);
            else if (scope.AllowedClientIds.Count > 0)
                q = q.Where(d => d.ClientId.HasValue && scope.AllowedClientIds.Contains(d.ClientId.Value));
            else
                return [];
        }

        if (clientId.HasValue)
            q = q.Where(d => d.ClientId == clientId.Value);

        var items = await q.OrderByDescending(d => d.UpdatedAt).ToListAsync(ct);
        var now = DateTime.UtcNow;
        var changed = false;

        foreach (var d in items)
        {
            // Lê lastSeen mais recente em cache (evita write amplification no Postgres)
            if (memoryCache.TryGetValue(SeenCachePrefix + d.Id.ToString("N"), out DateTime seenAt)
                && (!d.LastSeenAt.HasValue || seenAt > d.LastSeenAt.Value))
            {
                d.LastSeenAt = seenAt;
            }

            if (EvaluateExpiration(d, now))
                changed = true;
        }

        if (changed)
            await db.SaveChangesAsync(ct);

        return await MapDeviceDtosAsync(items, ct);
    }

    private static bool CanManageDevice(DisplayDevice device, ReportScopeResolution scope)
    {
        if (scope.IsGlobal) return true;
        return device.ClientId.HasValue && scope.AllowedClientIds.Contains(device.ClientId.Value);
    }

    public async Task<DisplayDeviceDto?> UpdateAsync(
        Guid id,
        UpdateDisplayDeviceRequest request,
        ReportScopeResolution scope,
        Guid userId,
        CancellationToken ct = default)
    {
        var device = await db.DisplayDevices.FirstOrDefaultAsync(d => d.Id == id && d.ArchivedAt == null, ct);
        if (device is null || !CanManageDevice(device, scope)) return null;

        if (!string.IsNullOrWhiteSpace(request.Name))
            device.Name = request.Name.Trim();
        if (request.LocationLabel is not null)
            device.LocationLabel = string.IsNullOrWhiteSpace(request.LocationLabel) ? null : request.LocationLabel.Trim();

        // Hardening multi-tenant: não-globais não podem zerar ClientId nem mover para cliente fora de AllowedClientIds
        if (request.ClientId.HasValue)
        {
            if (!scope.IsGlobal && !scope.AllowedClientIds.Contains(request.ClientId.Value))
                throw new UnauthorizedAccessException("Cliente fora do escopo autorizado.");

            if (request.ClientId.Value != device.ClientId)
            {
                device.ClientId = request.ClientId.Value;
                device.SiteId = request.SiteId;
            }
            else if (request.SiteId.HasValue)
            {
                device.SiteId = request.SiteId;
            }
        }
        else if (scope.IsGlobal)
        {
            device.ClientId = null;
            device.SiteId = null;
        }
        else if (request.SiteId.HasValue)
        {
            device.SiteId = request.SiteId;
        }

        if (device.SiteId.HasValue && device.ClientId.HasValue)
        {
            var siteBelongsToClient = await db.Sites.AsNoTracking()
                .AnyAsync(s => s.Id == device.SiteId.Value && s.ClientId == device.ClientId.Value, ct);
            if (!siteBelongsToClient)
                throw new InvalidOperationException("O site selecionado não pertence ao cliente informado.");
        }

        if (request.PrimaryExplorerId.HasValue)
            device.PrimaryExplorerId = request.PrimaryExplorerId.Value;
        if (request.Playlist is not null)
        {
            var normalized = request.Playlist.Select(p => new DisplayPlaylistItemDto(
                p.ExplorerId,
                Math.Clamp(p.DurationSeconds <= 0 ? 60 : p.DurationSeconds, 15, 600),
                string.IsNullOrWhiteSpace(p.TitleOverride) ? null : p.TitleOverride.Trim())).ToList();
            device.PlaylistJson = JsonSerializer.Serialize(normalized, JsonOpts);
        }
        if (request.RefreshIntervalSeconds.HasValue)
            device.RefreshIntervalSeconds = Math.Clamp(request.RefreshIntervalSeconds.Value, DisplayDevice.MinRefreshSeconds, DisplayDevice.MaxRefreshSeconds);
        if (!string.IsNullOrWhiteSpace(request.Theme))
            device.Theme = string.Equals(request.Theme, DisplayDevice.ThemeLight, StringComparison.OrdinalIgnoreCase)
                ? DisplayDevice.ThemeLight
                : DisplayDevice.ThemeDarkNoc;
        if (request.MaskSensitiveFields.HasValue)
            device.MaskSensitiveFields = request.MaskSensitiveFields.Value;

        if (!string.IsNullOrWhiteSpace(request.ExpirationMode) || request.OfflineRevokeMinutes.HasValue)
        {
            var now = DateTime.UtcNow;
            var targetMode = string.IsNullOrWhiteSpace(request.ExpirationMode)
                ? device.ExpirationMode
                : request.ExpirationMode;
            var (expMode, offlineMins, expiresAt) = NormalizeExpirationPolicy(
                targetMode, DisplayDevice.DefaultValidDays, request.OfflineRevokeMinutes ?? device.OfflineRevokeMinutes, now);
            device.ExpirationMode = expMode;
            device.OfflineRevokeMinutes = offlineMins;
            if (expMode == DisplayDevice.ExpirationModeOfflineTimeout)
                device.ExpiresAt = expiresAt;
        }

        var snapshot = new DisplayScopeSnapshotDto(
            scope.IsGlobal,
            device.ClientId,
            device.SiteId,
            scope.AllowedClientIds);
        device.AuthorizedByUserId = userId;
        device.AuthorizedScopeJson = JsonSerializer.Serialize(snapshot, JsonOpts);
        device.ConfigVersion++;
        device.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        var dtos = await MapDeviceDtosAsync([device], ct);
        return dtos[0];
    }

    public async Task<DisplayDeviceDto?> RenewAsync(
        Guid id,
        RenewDisplayRequest request,
        ReportScopeResolution scope,
        Guid userId,
        CancellationToken ct = default)
    {
        var device = await db.DisplayDevices.FirstOrDefaultAsync(d => d.Id == id && d.ArchivedAt == null, ct);
        if (device is null || !CanManageDevice(device, scope)) return null;

        var now = DateTime.UtcNow;
        var mode = string.IsNullOrWhiteSpace(request.ExpirationMode) ? device.ExpirationMode : request.ExpirationMode;
        var (expMode, offlineMins, expiresAt) = NormalizeExpirationPolicy(
            mode, request.ValidDays, request.OfflineRevokeMinutes ?? device.OfflineRevokeMinutes, now);

        device.ExpirationMode = expMode;
        device.OfflineRevokeMinutes = offlineMins;
        device.ExpiresAt = expiresAt;
        device.AuthorizedByUserId = userId;
        if (device.Status == DisplayDevice.StatusExpired)
            device.Status = DisplayDevice.StatusActive;
        device.ConfigVersion++;
        device.UpdatedAt = now;

        await db.SaveChangesAsync(ct);
        var dtos = await MapDeviceDtosAsync([device], ct);
        return dtos[0];
    }

    public async Task<DisplayDeviceDto?> RepairAsync(
        Guid id,
        RepairDisplayRequest request,
        ReportScopeResolution scope,
        Guid userId,
        CancellationToken ct = default)
    {
        var device = await db.DisplayDevices.FirstOrDefaultAsync(d => d.Id == id && d.ArchivedAt == null, ct);
        if (device is null || !CanManageDevice(device, scope)) return null;

        var normalized = NormalizeUserCode(request.UserCode);
        var pairing = await db.DisplayPairingCodes
            .FirstOrDefaultAsync(p => p.UserCode == normalized && p.Status == DisplayPairingCode.StatusPending, ct)
            ?? throw new KeyNotFoundException("Código de pareamento inválido ou já utilizado.");

        var now = DateTime.UtcNow;
        if (pairing.ExpiresAt <= now)
        {
            pairing.Status = DisplayPairingCode.StatusExpired;
            await db.SaveChangesAsync(ct);
            throw new InvalidOperationException("Código de pareamento expirado.");
        }

        var mode = string.IsNullOrWhiteSpace(request.ExpirationMode) ? device.ExpirationMode : request.ExpirationMode;
        var (expMode, offlineMins, expiresAt) = NormalizeExpirationPolicy(
            mode,
            request.ValidDays ?? DisplayDevice.DefaultValidDays,
            request.OfflineRevokeMinutes ?? device.OfflineRevokeMinutes,
            now);

        var rawToken = "dtv_" + Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var snapshot = new DisplayScopeSnapshotDto(
            scope.IsGlobal,
            device.ClientId,
            device.SiteId,
            scope.AllowedClientIds);

        // Rotaciona token e reativa o mesmo registro preservando painel/playlist/tema/PII
        device.TokenHash = Sha256Hex(rawToken);
        device.TokenPrefix = rawToken[..Math.Min(12, rawToken.Length)];
        device.Status = DisplayDevice.StatusActive;
        device.RevokedAt = null;
        device.RevokedByUserId = null;
        device.RevokeReason = null;
        device.ExpirationMode = expMode;
        device.OfflineRevokeMinutes = offlineMins;
        device.ExpiresAt = expiresAt;
        device.AuthorizedByUserId = userId;
        device.AuthorizedScopeJson = JsonSerializer.Serialize(snapshot, JsonOpts);
        device.LastPairedAt = now;
        device.LastSeenAt = now;
        if (!string.IsNullOrWhiteSpace(pairing.ClientIp) && !string.Equals(pairing.ClientIp, device.LastIp, StringComparison.OrdinalIgnoreCase))
        {
            device.LastIp = pairing.ClientIp;
            device.LastIpChangedAt = now;
        }
        else if (!string.IsNullOrWhiteSpace(pairing.ClientIp))
        {
            device.LastIp = pairing.ClientIp;
        }
        if (!string.IsNullOrWhiteSpace(pairing.UserAgent))
            device.UserAgent = pairing.UserAgent;
        device.ConfigVersion++;
        device.UpdatedAt = now;

        pairing.Status = DisplayPairingCode.StatusApproved;
        pairing.DisplayDeviceId = device.Id;
        pairing.ApprovedByUserId = userId;
        pairing.ApprovedAt = now;

        await db.SaveChangesAsync(ct);

        memoryCache.Set(ClaimCachePrefix + pairing.Id.ToString("N"), rawToken, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(120),
            Size = 1
        });
        memoryCache.Set(SeenCachePrefix + device.Id.ToString("N"), now, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15),
            Size = 1
        });

        var dtos = await MapDeviceDtosAsync([device], ct);
        return dtos[0];
    }

    public async Task<bool> RevokeAsync(Guid id, Guid revokedByUserId, ReportScopeResolution scope, CancellationToken ct = default)
    {
        var device = await db.DisplayDevices.FirstOrDefaultAsync(d => d.Id == id && d.ArchivedAt == null, ct);
        if (device is null || !CanManageDevice(device, scope)) return false;

        device.Status = DisplayDevice.StatusRevoked;
        device.RevokeReason = DisplayDevice.RevokeReasonManual;
        device.RevokedAt = DateTime.UtcNow;
        device.RevokedByUserId = revokedByUserId;
        device.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> ArchiveAsync(Guid id, ReportScopeResolution scope, CancellationToken ct = default)
    {
        var device = await db.DisplayDevices.FirstOrDefaultAsync(d => d.Id == id && d.ArchivedAt == null, ct);
        if (device is null || !CanManageDevice(device, scope)) return false;

        if (string.Equals(device.Status, DisplayDevice.StatusActive, StringComparison.OrdinalIgnoreCase) && device.ExpiresAt > DateTime.UtcNow)
            throw new InvalidOperationException("Revogue a TV antes de arquivá-la.");

        device.ArchivedAt = DateTime.UtcNow;
        device.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }

    // ── Public Authenticated TV Endpoints (/api/v1/displays/me*) ─────────────

    public async Task<DisplayPublicConfigDto> BuildPublicConfigAsync(DisplayDevice device, string? clientIp = null, CancellationToken ct = default)
    {
        await TouchHeartbeatAsync(device, clientIp, ct);
        var playlistItems = DeserializePlaylist(device.PlaylistJson);
        var ids = playlistItems.Select(p => p.ExplorerId).ToList();
        if (device.PrimaryExplorerId.HasValue && !ids.Contains(device.PrimaryExplorerId.Value))
            ids.Add(device.PrimaryExplorerId.Value);

        var titles = ids.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.ReportExplorers.AsNoTracking()
                .Where(e => ids.Contains(e.Id))
                .ToDictionaryAsync(e => e.Id, e => e.Name, ct);

        var publicPlaylist = playlistItems.Select(p => new DisplayPublicPlaylistEntryDto(
            p.ExplorerId,
            !string.IsNullOrWhiteSpace(p.TitleOverride) ? p.TitleOverride! : (titles.GetValueOrDefault(p.ExplorerId) ?? "Painel"),
            p.DurationSeconds)).ToList();

        return new DisplayPublicConfigDto(
            device.Id,
            device.Name,
            device.LocationLabel,
            device.Theme,
            device.RefreshIntervalSeconds,
            device.MaskSensitiveFields,
            device.ConfigVersion,
            device.ExpiresAt,
            device.ClientId,
            device.SiteId,
            device.PrimaryExplorerId,
            publicPlaylist);
    }

    public async Task<(ReportExploreResponse Payload, string ETag, bool CacheHit)> GetDisplayDataAsync(
        DisplayDevice device,
        Guid explorerId,
        string? clientIp = null,
        CancellationToken ct = default)
    {
        await TouchHeartbeatAsync(device, clientIp, ct);

        // Verifica se explorerId está explicitamente vinculado à TV
        var playlist = DeserializePlaylist(device.PlaylistJson);
        var isAllowed = device.PrimaryExplorerId == explorerId || playlist.Any(p => p.ExplorerId == explorerId);
        if (!isAllowed)
            throw new UnauthorizedAccessException("Este painel não está vinculado a este dispositivo.");

        var explorer = await db.ReportExplorers.AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == explorerId && !e.IsArchived, ct)
            ?? throw new KeyNotFoundException("Painel não encontrado.");

        var snapshot = JsonSerializer.Deserialize<DisplayScopeSnapshotDto>(device.AuthorizedScopeJson, JsonOpts)
            ?? new DisplayScopeSnapshotDto(false, device.ClientId, device.SiteId, []);

        var effectiveScope = new ReportScopeResolution(
            Allowed: true,
            IsGlobal: snapshot.IsGlobal,
            ClientId: device.ClientId ?? snapshot.ClientId,
            SiteId: device.SiteId ?? snapshot.SiteId,
            AllowedClientIds: snapshot.AllowedClientIds ?? [],
            Error: null);

        var scopeHash = Sha256Hex($"{effectiveScope.IsGlobal}|{effectiveScope.ClientId}|{effectiveScope.SiteId}|{string.Join(",", effectiveScope.AllowedClientIds.OrderBy(x => x))}");
        var cacheKey = $"{DataCachePrefix}{explorer.Id:N}:{explorer.UpdatedAt.Ticks}:{scopeHash}:{(device.MaskSensitiveFields ? "m1" : "m0")}";

        if (memoryCache.TryGetValue(cacheKey, out CachedWallboardData? cached) && cached is not null && DateTime.UtcNow < cached.FreshUntilUtc)
        {
            return (cached.Payload, cached.ETag, true);
        }

        // Single-flight coalescing: se N TVs baterem juntas no mesmo painel/escopo, só 1 query roda no PostgreSQL!
        var lazy = InFlight.GetOrAdd(cacheKey, _ => new Lazy<Task<CachedWallboardData>>(async () =>
        {
            try
            {
                var req = BuildExploreRequestFromExplorer(explorer, effectiveScope);
                var data = await explorerService.ExploreAsync(req, effectiveScope, device.AuthorizedByUserId, CancellationToken.None);
                var finalPayload = device.MaskSensitiveFields ? MaskSensitivePayload(data) : data;
                var now = DateTime.UtcNow;
                var freshTtl = TimeSpan.FromSeconds(Math.Clamp(device.RefreshIntervalSeconds - 5, 15, 120));
                var entry = new CachedWallboardData(finalPayload, now, now.Add(freshTtl), $"\"{cacheKey}:{now.Ticks}\"");

                memoryCache.Set(cacheKey, entry, new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = freshTtl.Add(TimeSpan.FromMinutes(2)),
                    Size = 1
                });

                return entry;
            }
            finally
            {
                InFlight.TryRemove(cacheKey, out Lazy<Task<CachedWallboardData>>? _);
            }
        }));

        try
        {
            var result = await lazy.Value;
            return (result.Payload, result.ETag, false);
        }
        catch (Exception ex) when (cached is not null)
        {
            logger.LogWarning(ex, "Falha ao atualizar wallboard {ExplorerId}; retornando cache stale.", explorerId);
            return (cached.Payload, cached.ETag, true);
        }
    }

    public async Task TouchHeartbeatAsync(DisplayDevice device, string? clientIp, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var seenKey = SeenCachePrefix + device.Id.ToString("N");
        memoryCache.Set(seenKey, now, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15),
            Size = 1
        });

        var normalizedIp = Clip(clientIp, 64);
        var ipChanged = !string.IsNullOrWhiteSpace(normalizedIp) &&
                        !string.Equals(normalizedIp, device.LastIp, StringComparison.OrdinalIgnoreCase);

        var dbKey = SeenDbCachePrefix + device.Id.ToString("N");
        var shouldFlush = ipChanged || !memoryCache.TryGetValue(dbKey, out _);
        if (!shouldFlush) return;

        memoryCache.Set(dbKey, now, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = HeartbeatPersistInterval,
            Size = 1
        });

        try
        {
            var entity = await db.DisplayDevices.FirstOrDefaultAsync(d => d.Id == device.Id, ct);
            if (entity is null) return;

            entity.LastSeenAt = now;
            if (ipChanged)
            {
                entity.LastIp = normalizedIp;
                entity.LastIpChangedAt = now;
            }
            else if (string.IsNullOrWhiteSpace(entity.LastIp) && !string.IsNullOrWhiteSpace(normalizedIp))
            {
                entity.LastIp = normalizedIp;
            }

            // No modo offline_timeout deslizante, renova o teto de 30d enquanto a TV está online
            if (string.Equals(entity.ExpirationMode, DisplayDevice.ExpirationModeOfflineTimeout, StringComparison.OrdinalIgnoreCase))
            {
                var slidingExpiry = now.AddDays(DisplayDevice.MaxValidDays);
                if (slidingExpiry > entity.ExpiresAt)
                    entity.ExpiresAt = slidingExpiry;
            }

            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Falha não bloqueante ao persistir heartbeat da TV {DisplayId}.", device.Id);
        }
    }

    internal static (string ExpirationMode, int? OfflineRevokeMinutes, DateTime ExpiresAt) NormalizeExpirationPolicy(
        string? rawMode,
        int validDays,
        int? offlineRevokeMinutes,
        DateTime nowUtc)
    {
        if (string.Equals(rawMode, DisplayDevice.ExpirationModeOfflineTimeout, StringComparison.OrdinalIgnoreCase))
        {
            var mins = Math.Clamp(
                offlineRevokeMinutes ?? DisplayDevice.DefaultOfflineRevokeMinutes,
                DisplayDevice.MinOfflineRevokeMinutes,
                DisplayDevice.MaxOfflineRevokeMinutes);
            return (DisplayDevice.ExpirationModeOfflineTimeout, mins, nowUtc.AddDays(DisplayDevice.MaxValidDays));
        }

        var days = Math.Clamp(validDays <= 0 ? DisplayDevice.DefaultValidDays : validDays, 1, DisplayDevice.MaxValidDays);
        return (DisplayDevice.ExpirationModeFixedDays, null, nowUtc.AddDays(days));
    }

    internal static bool EvaluateExpiration(DisplayDevice device, DateTime nowUtc)
    {
        if (!string.Equals(device.Status, DisplayDevice.StatusActive, StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.Equals(device.ExpirationMode, DisplayDevice.ExpirationModeOfflineTimeout, StringComparison.OrdinalIgnoreCase)
            && device.OfflineRevokeMinutes.HasValue)
        {
            var reference = device.LastSeenAt ?? device.LastPairedAt ?? device.CreatedAt;
            if (nowUtc - reference > TimeSpan.FromMinutes(device.OfflineRevokeMinutes.Value))
            {
                device.Status = DisplayDevice.StatusRevoked;
                device.RevokedAt = nowUtc;
                device.RevokeReason = DisplayDevice.RevokeReasonOfflineTimeout;
                device.UpdatedAt = nowUtc;
                return true;
            }
        }

        if (device.ExpiresAt <= nowUtc)
        {
            device.Status = DisplayDevice.StatusExpired;
            device.UpdatedAt = nowUtc;
            return true;
        }

        return false;
    }

    private static readonly HashSet<string> ForbiddenWallboardFilterKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "clientId", "client_id", "siteId", "site_id", "allRows", "all_rows", "limit"
    };

    private static ReportExploreRequest BuildExploreRequestFromExplorer(ReportExplorer explorer, ReportScopeResolution scope)
    {
        var primaryDataset = ReportDatasetType.Agents;
        List<ReportExploreDataSourceDto>? dataSources = null;
        Dictionary<string, object?>? filters = null;
        DateTime? dateFrom = null;
        DateTime? dateTo = null;
        string? sortBy = null;
        bool? sortDesc = null;

        try
        {
            using var qDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(explorer.QueryDefinitionJson) ? "{}" : explorer.QueryDefinitionJson);
            var root = qDoc.RootElement;

            if (root.TryGetProperty("dataSources", out var dsArr) && dsArr.ValueKind == JsonValueKind.Array && dsArr.GetArrayLength() > 0)
            {
                dataSources = [];
                foreach (var item in dsArr.EnumerateArray().Take(3))
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var dsType = ParseDatasetType(item.TryGetProperty("datasetType", out var dt) ? dt : default);
                    var alias = item.TryGetProperty("alias", out var al) && al.ValueKind == JsonValueKind.String
                        ? al.GetString() ?? $"src{dataSources.Count + 1}"
                        : (dataSources.Count == 0 ? "base" : $"src{dataSources.Count + 1}");
                    var joinType = item.TryGetProperty("joinType", out var jt) && jt.ValueKind == JsonValueKind.String ? jt.GetString() : null;
                    string? joinKey = null;
                    if (item.TryGetProperty("joinKey", out var jk) && jk.ValueKind == JsonValueKind.String)
                        joinKey = jk.GetString();
                    else if (item.TryGetProperty("joinSourceKey", out var jsk) && jsk.ValueKind == JsonValueKind.String)
                        joinKey = jsk.GetString();

                    Dictionary<string, string>? joinOn = null;
                    if (item.TryGetProperty("joinOn", out var jo) && jo.ValueKind == JsonValueKind.Object)
                    {
                        joinOn = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var prop in jo.EnumerateObject())
                        {
                            if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                                joinOn[prop.Name] = prop.Value.GetString()!;
                        }
                    }
                    else if (item.TryGetProperty("joinTargetKey", out var jtk) && jtk.ValueKind == JsonValueKind.String &&
                             !string.IsNullOrWhiteSpace(jtk.GetString()) && !string.IsNullOrWhiteSpace(joinKey))
                    {
                        joinOn = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            [jtk.GetString()!] = joinKey
                        };
                    }

                    dataSources.Add(new ReportExploreDataSourceDto
                    {
                        Alias = alias,
                        DatasetType = dsType,
                        JoinType = joinType,
                        JoinKey = joinKey,
                        JoinOn = joinOn
                    });
                }

                if (dataSources.Count > 0)
                    primaryDataset = dataSources[0].DatasetType;
            }
            else if (root.TryGetProperty("datasetType", out var dtRoot))
            {
                primaryDataset = ParseDatasetType(dtRoot);
            }

            // Filtros salvos (suporta array [{ field, value }] do frontend ou dicionário { key: value })
            if (root.TryGetProperty("filters", out var fEl))
            {
                var parsedFilters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                if (fEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in fEl.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        if (!item.TryGetProperty("field", out var fName) || fName.ValueKind != JsonValueKind.String) continue;
                        var key = fName.GetString()?.Trim();
                        if (string.IsNullOrWhiteSpace(key) || ForbiddenWallboardFilterKeys.Contains(key)) continue;
                        if (item.TryGetProperty("value", out var fVal))
                            parsedFilters[key] = ExtractJsonScalar(fVal);
                    }
                }
                else if (fEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in fEl.EnumerateObject())
                    {
                        if (ForbiddenWallboardFilterKeys.Contains(prop.Name)) continue;
                        parsedFilters[prop.Name] = ExtractJsonScalar(prop.Value);
                    }
                }

                if (parsedFilters.Count > 0)
                    filters = parsedFilters;
            }

            // Janela temporal salva (dateWindow.preset = 7d|30d|90d|custom)
            if (root.TryGetProperty("dateWindow", out var dwEl) && dwEl.ValueKind == JsonValueKind.Object)
            {
                var preset = dwEl.TryGetProperty("preset", out var pr) && pr.ValueKind == JsonValueKind.String
                    ? pr.GetString()?.Trim().ToLowerInvariant()
                    : null;
                if (preset == "custom")
                {
                    if (dwEl.TryGetProperty("from", out var fr) && fr.ValueKind == JsonValueKind.String && DateTime.TryParse(fr.GetString(), out var parsedFrom))
                        dateFrom = DateTime.SpecifyKind(parsedFrom.ToUniversalTime(), DateTimeKind.Utc);
                    if (dwEl.TryGetProperty("to", out var toEl) && toEl.ValueKind == JsonValueKind.String && DateTime.TryParse(toEl.GetString(), out var parsedTo))
                        dateTo = DateTime.SpecifyKind(parsedTo.ToUniversalTime(), DateTimeKind.Utc);
                }
                else if (preset is "7d" or "30d" or "90d")
                {
                    var days = preset == "7d" ? 7 : preset == "90d" ? 90 : 30;
                    dateTo = DateTime.UtcNow;
                    dateFrom = dateTo.Value.AddDays(-days);
                }
            }

            // Ordenação salva
            if (root.TryGetProperty("orderBy", out var ordEl) && ordEl.ValueKind == JsonValueKind.Object)
            {
                if (ordEl.TryGetProperty("field", out var ofEl) && ofEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ofEl.GetString()))
                {
                    sortBy = ofEl.GetString();
                    if (ordEl.TryGetProperty("direction", out var dirEl) && dirEl.ValueKind == JsonValueKind.String)
                        sortDesc = string.Equals(dirEl.GetString(), "desc", StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        catch { /* fallback seguro */ }

        var widgets = ParseSavedWidgets(explorer.WidgetsJson);

        return new ReportExploreRequest
        {
            DatasetType = primaryDataset,
            DataSources = dataSources is { Count: > 0 } ? dataSources : null,
            Filters = filters,
            ClientId = scope.ClientId,
            SiteId = scope.SiteId,
            DateFrom = dateFrom,
            DateTo = dateTo,
            SortBy = sortBy,
            SortDesc = sortDesc,
            Limit = 100,
            Widgets = widgets
        };
    }

    /// <summary>
    /// Lê widgets_json aceitando tanto o formato salvo pelo frontend
    /// (groupByField, timeBucket, limitGroups, unit, tone, thresholds, colorMode, seriesField, columns)
    /// quanto o formato canônico do backend (groupBy, dateBucket, limit, options).
    /// </summary>
    public static List<ReportExploreWidgetSpec> ParseSavedWidgets(string? widgetsJson)
    {
        var result = new List<ReportExploreWidgetSpec>();
        if (string.IsNullOrWhiteSpace(widgetsJson))
            return result;

        try
        {
            using var doc = JsonDocument.Parse(widgetsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return result;

            var idx = 0;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;

                var id = GetPropString(el, "id") ?? $"w-{idx + 1}";
                var type = GetPropString(el, "type") ?? "kpi";
                var title = GetPropString(el, "title") ?? id;

                ReportDatasetType? datasetType = null;
                if (el.TryGetProperty("datasetType", out var dtEl) && dtEl.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                    datasetType = ParseDatasetType(dtEl);

                var groupBy = GetPropString(el, "groupBy") ?? GetPropString(el, "groupByField");
                var dateBucket = GetPropString(el, "dateBucket") ?? GetPropString(el, "timeBucket");
                var metricField = GetPropString(el, "metricField");
                var aggregation = GetPropString(el, "aggregation");

                int? limit = GetPropInt(el, "limit") ?? GetPropInt(el, "limitGroups");
                int? colSpan = GetPropInt(el, "colSpan");
                int? rowSpan = GetPropInt(el, "rowSpan");
                int? order = GetPropInt(el, "order") ?? idx;
                bool? sortDesc = el.TryGetProperty("sortDesc", out var sdEl) && sdEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? sdEl.GetBoolean()
                    : null;

                Dictionary<string, object?>? filters = null;
                if (el.TryGetProperty("filters", out var fEl) && fEl.ValueKind == JsonValueKind.Object)
                {
                    var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    foreach (var prop in fEl.EnumerateObject())
                    {
                        if (ForbiddenWallboardFilterKeys.Contains(prop.Name)) continue;
                        dict[prop.Name] = ExtractJsonScalar(prop.Value);
                    }
                    if (dict.Count > 0) filters = dict;
                }

                var options = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                if (el.TryGetProperty("options", out var optEl) && optEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in optEl.EnumerateObject())
                        options[prop.Name] = ExtractOptionValue(prop.Value);
                }

                // Copia metadados visuais do formato frontend para Options (unificado)
                foreach (var key in new[] { "unit", "tone", "seriesField", "colorMode", "crossFilterField" })
                {
                    var strVal = GetPropString(el, key);
                    if (!string.IsNullOrWhiteSpace(strVal) && !options.ContainsKey(key))
                        options[key] = strVal;
                }

                foreach (var boolKey in new[] { "showValues", "showPercentages" })
                {
                    if (el.TryGetProperty(boolKey, out var bEl) && bEl.ValueKind is JsonValueKind.True or JsonValueKind.False && !options.ContainsKey(boolKey))
                        options[boolKey] = bEl.GetBoolean();
                }

                if (el.TryGetProperty("thresholds", out var thEl) && thEl.ValueKind == JsonValueKind.Object && !options.ContainsKey("thresholds"))
                    options["thresholds"] = ExtractOptionValue(thEl);

                if (el.TryGetProperty("columns", out var colsEl) && colsEl.ValueKind == JsonValueKind.Array && !options.ContainsKey("columns"))
                    options["columns"] = ExtractOptionValue(colsEl);

                result.Add(new ReportExploreWidgetSpec
                {
                    Id = id,
                    Type = type,
                    Title = title,
                    DatasetType = datasetType,
                    GroupBy = groupBy,
                    DateBucket = dateBucket,
                    MetricField = metricField,
                    Aggregation = aggregation,
                    Limit = limit,
                    SortDesc = sortDesc,
                    ColSpan = colSpan,
                    RowSpan = rowSpan,
                    Order = order,
                    Filters = filters,
                    Options = options.Count > 0 ? options : null
                });
                idx++;
            }
        }
        catch
        {
            // Retorna o que foi possível ler com segurança
        }

        return result;
    }

    private static string? GetPropString(JsonElement el, string name)
        => el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static int? GetPropInt(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var prop)) return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var i)) return i;
        return null;
    }

    private static object? ExtractOptionValue(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt64(out var l) ? l : el.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Array => el.EnumerateArray().Select(ExtractOptionValue).ToList(),
        JsonValueKind.Object => el.EnumerateObject().ToDictionary(p => p.Name, p => ExtractOptionValue(p.Value), StringComparer.OrdinalIgnoreCase),
        _ => null
    };

    private static object? ExtractJsonScalar(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt64(out var l) ? l : el.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Array => el.EnumerateArray().Select(ExtractJsonScalar).Where(v => v is not null).ToList(),
        _ => null
    };

    private static ReportDatasetType ParseDatasetType(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var num) && Enum.IsDefined(typeof(ReportDatasetType), num))
            return (ReportDatasetType)num;
        if (el.ValueKind == JsonValueKind.String && Enum.TryParse<ReportDatasetType>(el.GetString(), true, out var parsed))
            return parsed;
        return ReportDatasetType.Agents;
    }

    public static ReportExploreResponse MaskSensitivePayload(ReportExploreResponse data)
    {
        if (data.Rows.Count == 0) return data;

        var maskedRows = data.Rows.Select(row =>
        {
            var copy = new Dictionary<string, object?>(row.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in row)
            {
                if (v is string s && !string.IsNullOrWhiteSpace(s))
                {
                    if (k.Contains("email", StringComparison.OrdinalIgnoreCase))
                        copy[k] = MaskEmail(s);
                    else if (k.Contains("phone", StringComparison.OrdinalIgnoreCase) || k.Contains("telefone", StringComparison.OrdinalIgnoreCase))
                        copy[k] = MaskPhone(s);
                    else if (k.Contains("ip", StringComparison.OrdinalIgnoreCase) && Ipv4Regex().IsMatch(s))
                        copy[k] = Ipv4Regex().Replace(s, m =>
                        {
                            var parts = m.Value.Split('.');
                            return parts.Length == 4 ? $"***.***.{parts[2]}.{parts[3]}" : "***.***.***.***";
                        });
                    else if (EmailRegex().IsMatch(s))
                        copy[k] = EmailRegex().Replace(s, m => MaskEmail(m.Value));
                    else
                        copy[k] = s;
                }
                else
                {
                    copy[k] = v;
                }
            }
            return (IReadOnlyDictionary<string, object?>)copy;
        }).ToList();

        return data with { Rows = maskedRows };
    }

    private static string MaskEmail(string email)
    {
        var at = email.IndexOf('@');
        if (at <= 1) return "***" + (at >= 0 ? email[at..] : "");
        return $"{email[0]}***{email[at..]}";
    }

    private static string MaskPhone(string phone)
        => phone.Length <= 4 ? "****" : new string('*', Math.Max(4, phone.Length - 4)) + phone[^4..];

    private async Task<string> GenerateUniqueUserCodeAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var chars = new char[8];
            for (var i = 0; i < 8; i++)
                chars[i] = CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)];
            var code = $"{new string(chars, 0, 4)}-{new string(chars, 4, 4)}";
            var exists = await db.DisplayPairingCodes.AnyAsync(
                p => p.UserCode == code && p.Status == DisplayPairingCode.StatusPending, ct);
            if (!exists) return code;
        }
        throw new InvalidOperationException("Não foi possível gerar um código de pareamento único.");
    }

    private async Task<List<DisplayDeviceDto>> MapDeviceDtosAsync(IReadOnlyList<DisplayDevice> devices, CancellationToken ct)
    {
        if (devices.Count == 0) return [];

        var explorerIds = devices
            .Where(d => d.PrimaryExplorerId.HasValue)
            .Select(d => d.PrimaryExplorerId!.Value)
            .Distinct()
            .ToList();
        var clientIds = devices
            .Where(d => d.ClientId.HasValue)
            .Select(d => d.ClientId!.Value)
            .Distinct()
            .ToList();
        var siteIds = devices
            .Where(d => d.SiteId.HasValue)
            .Select(d => d.SiteId!.Value)
            .Distinct()
            .ToList();
        var userIds = devices
            .SelectMany(d => d.RevokedByUserId.HasValue ? new[] { d.AuthorizedByUserId, d.RevokedByUserId.Value } : new[] { d.AuthorizedByUserId })
            .Distinct()
            .ToList();

        var explorerNames = explorerIds.Count == 0 || db.Model.FindEntityType(typeof(ReportExplorer)) is null
            ? new Dictionary<Guid, string>()
            : await db.ReportExplorers.AsNoTracking()
                .Where(e => explorerIds.Contains(e.Id))
                .ToDictionaryAsync(e => e.Id, e => e.Name, ct);

        var clientNames = clientIds.Count == 0 || db.Model.FindEntityType(typeof(Client)) is null
            ? new Dictionary<Guid, string>()
            : await db.Clients.AsNoTracking()
                .Where(c => clientIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, c => c.Name, ct);

        var siteNames = siteIds.Count == 0 || db.Model.FindEntityType(typeof(Site)) is null
            ? new Dictionary<Guid, string>()
            : await db.Sites.AsNoTracking()
                .Where(s => siteIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, s => s.Name, ct);

        var userNames = userIds.Count == 0 || db.Model.FindEntityType(typeof(User)) is null
            ? new Dictionary<Guid, string>()
            : await db.Users.AsNoTracking()
                .Where(u => userIds.Contains(u.Id))
                .Select(u => new { u.Id, Name = !string.IsNullOrWhiteSpace(u.FullName) ? u.FullName : u.Login })
                .ToDictionaryAsync(u => u.Id, u => u.Name, ct);

        var now = DateTime.UtcNow;
        return devices.Select(d =>
        {
            var effectiveStatus = d.Status;
            if (string.Equals(d.Status, DisplayDevice.StatusActive, StringComparison.OrdinalIgnoreCase) && d.ExpiresAt <= now)
                effectiveStatus = DisplayDevice.StatusExpired;

            return new DisplayDeviceDto(
                d.Id,
                d.Name,
                d.LocationLabel,
                d.TokenPrefix,
                d.Status,
                effectiveStatus,
                d.ExpirationMode,
                d.OfflineRevokeMinutes,
                d.RevokeReason,
                d.AuthorizedByUserId,
                userNames.GetValueOrDefault(d.AuthorizedByUserId),
                d.RevokedByUserId,
                d.RevokedByUserId.HasValue ? userNames.GetValueOrDefault(d.RevokedByUserId.Value) : null,
                d.ClientId,
                d.ClientId.HasValue ? clientNames.GetValueOrDefault(d.ClientId.Value) : null,
                d.SiteId,
                d.SiteId.HasValue ? siteNames.GetValueOrDefault(d.SiteId.Value) : null,
                d.PrimaryExplorerId,
                d.PrimaryExplorerId.HasValue ? explorerNames.GetValueOrDefault(d.PrimaryExplorerId.Value) : null,
                DeserializePlaylist(d.PlaylistJson),
                d.RefreshIntervalSeconds,
                d.Theme,
                d.MaskSensitiveFields,
                d.ConfigVersion,
                d.ExpiresAt,
                d.LastSeenAt,
                d.LastPairedAt,
                d.LastIpChangedAt,
                d.LastIp,
                d.UserAgent,
                d.CreatedAt,
                d.UpdatedAt,
                d.RevokedAt,
                d.ArchivedAt);
        }).ToList();
    }

    private static List<DisplayPlaylistItemDto> DeserializePlaylist(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<DisplayPlaylistItemDto>>(
                string.IsNullOrWhiteSpace(json) ? "[]" : json, JsonOpts) ?? [];
        }
        catch { return []; }
    }

    private static string NormalizeUserCode(string? raw)
    {
        var cleaned = new string((raw ?? string.Empty).ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
        return cleaned.Length == 8 ? $"{cleaned[..4]}-{cleaned[4..]}" : (raw ?? string.Empty).Trim().ToUpperInvariant();
    }

    private static string Sha256Hex(string input)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string? Clip(string? value, int maxLen)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim()[..Math.Min(value.Trim().Length, maxLen)];
}
