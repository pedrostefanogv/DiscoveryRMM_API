using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Repositories;

public class AppPackageRepository : IAppPackageRepository
{
    private readonly DiscoveryDbContext _db;

    public AppPackageRepository(DiscoveryDbContext db)
    {
        _db = db;
    }

    public async Task<AppPackage?> GetByInstallationTypeAndPackageIdAsync(
        AppInstallationType installationType,
        string packageId,
        bool includeDeleted = false,
        CancellationToken cancellationToken = default)
    {
        // Match EXATO de propósito: este lookup é usado no upsert de pacote
        // custom para achar o estado anterior e apagar o instalador/ícone
        // antigos do storage. Se casasse sem case, salvar "Foxit_Editor" quando
        // existe "foxit_editor" apagaria o arquivo do outro registro e criaria
        // uma linha duplicada. Quem precisa tolerar caixa usa o lookup em lote
        // (GetByInstallationTypeAndPackageIdsAsync).
        var normalized = NormalizePackageId(packageId, installationType);
        return await _db.AppPackages
            .AsNoTracking()
            .Where(x => x.InstallationType == installationType && x.PackageId == normalized)
            .Where(x => includeDeleted || !x.IsDeleted)
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AppPackage>> GetByInstallationTypeAndPackageIdsAsync(
        AppInstallationType installationType,
        IReadOnlyCollection<string> packageIds,
        CancellationToken cancellationToken = default)
    {
        var normalized = packageIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => NormalizePackageId(id, installationType))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (normalized.Count == 0)
            return [];

        // Custom compara sem case (o ID é digitado com o caso que o operador
        // quiser); Winget/Chocolatey são gravados em lowercase e usam igualdade
        // simples — `lower()` na coluna inutilizaria o índice único
        // (installation_type, package_id).
        var query = _db.AppPackages.AsNoTracking();
        var filtered = installationType == AppInstallationType.Custom
            ? FilterCustomByPackageIds(query, normalized.Select(id => id.ToLowerInvariant()).ToList())
            : FilterByPackageIds(query, installationType, normalized);

        return await filtered.ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Filtro por lista com igualdade EXATA (Winget/Chocolatey, já gravados em
    /// lowercase). Separado e público para o teste de tradução conferir o SQL.
    /// </summary>
    public static IQueryable<AppPackage> FilterByPackageIds(
        IQueryable<AppPackage> query,
        AppInstallationType installationType,
        IReadOnlyCollection<string> packageIds)
        // Pacotes na lixeira (is_deleted) não contam como catálogo: regras que
        // apontam para eles são marcadas como órfãs na listagem de aprovações.
        => query.Where(x => x.InstallationType == installationType && !x.IsDeleted && packageIds.Contains(x.PackageId));

    /// <summary>Filtro por lista IGNORANDO caixa (pacotes Custom).</summary>
    public static IQueryable<AppPackage> FilterCustomByPackageIds(
        IQueryable<AppPackage> query,
        IReadOnlyCollection<string> loweredPackageIds)
        => query.Where(x => x.InstallationType == AppInstallationType.Custom && !x.IsDeleted && loweredPackageIds.Contains(x.PackageId.ToLower()));

    public async Task<(IReadOnlyList<AppPackage> Items, int TotalCount)> SearchPageAsync(
        AppInstallationType installationType,
        string? search,
        string? architecture,
        string? cursor,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var query = ApplyFilters(_db.AppPackages.AsNoTracking(), installationType, search, architecture);

        if (CursorPaginationHelper.TryDecodeNameCursor(cursor, out var cursorName, out var cursorId))
        {
            query = CursorPaginationHelper.ApplyNameCursor(query, cursorName, cursorId,
                x => x.Name, x => x.Id);
        }

        var items = await query
            .OrderBy(x => x.Name)
            .ThenBy(x => x.Id)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);

        var total = await ApplyFilters(_db.AppPackages.AsNoTracking(), installationType, search, architecture)
            .CountAsync(cancellationToken);

        return (items, total);
    }

    private static IQueryable<AppPackage> ApplyFilters(
        IQueryable<AppPackage> query,
        AppInstallationType installationType,
        string? search,
        string? architecture)
    {
        query = query.Where(x => x.InstallationType == installationType && !x.IsDeleted);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            var pattern = $"%{term}%";
            query = query.Where(x =>
                EF.Functions.ILike(x.PackageId, pattern) ||
                EF.Functions.ILike(x.Name, pattern) ||
                (x.Publisher != null && EF.Functions.ILike(x.Publisher, pattern)) ||
                (x.Description != null && EF.Functions.ILike(x.Description, pattern)));
        }

        if (installationType == AppInstallationType.Winget && !string.IsNullOrWhiteSpace(architecture))
        {
            // metadata_json is mapped as jsonb, so string functions like lower()/contains can fail in PostgreSQL.
            // For now, ignore architecture at SQL level to avoid breaking catalog queries.
            _ = architecture;
        }

        return query;
    }

    public async Task<IReadOnlyList<AppPackage>> GetAllByInstallationTypeAsync(
        AppInstallationType installationType,
        CancellationToken cancellationToken = default)
    {
        return await _db.AppPackages
            .AsNoTracking()
            .Where(x => x.InstallationType == installationType && !x.IsDeleted)
            .OrderBy(x => x.PackageId)
            .ToListAsync(cancellationToken);
    }

    public async Task<(IReadOnlyList<AppPackage> Items, int TotalCount)> GetSliceByInstallationTypeAsync(
        AppInstallationType installationType,
        int skip,
        int take,
        CancellationToken cancellationToken = default)
    {
        var query = _db.AppPackages
            .AsNoTracking()
            .Where(x => x.InstallationType == installationType && !x.IsDeleted);

        var total = await query.CountAsync(cancellationToken);
        if (total == 0 || take <= 0)
            return ([], total);

        var safeSkip = Math.Clamp(skip, 0, total);
        var items = await query
            .OrderBy(x => x.PackageId)
            .ThenBy(x => x.Name)
            .ThenBy(x => x.Id)
            .Skip(safeSkip)
            .Take(take)
            .ToListAsync(cancellationToken);

        return (items, total);
    }

    public async Task<int> BulkUpsertAsync(
        IReadOnlyList<AppPackage> packages,
        AppInstallationType installationType,
        CancellationToken cancellationToken = default,
        bool preventDowngrade = false)
    {
        if (packages.Count == 0)
            return 0;

        var now = DateTime.UtcNow;
        var upserted = 0;

        foreach (var batch in packages.Chunk(200))
        {
            var normalizedIds = batch
                .Select(x => NormalizePackageId(x.PackageId, installationType))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var existing = await _db.AppPackages
                .Where(x => x.InstallationType == installationType && normalizedIds.Contains(x.PackageId))
                .ToDictionaryAsync(x => x.PackageId, StringComparer.OrdinalIgnoreCase, cancellationToken);

            foreach (var incoming in batch)
            {
                var normalizedId = NormalizePackageId(incoming.PackageId, installationType);
                if (string.IsNullOrWhiteSpace(normalizedId))
                    continue;

                upserted++;
                if (existing.TryGetValue(normalizedId, out var current))
                {
                    // Anti-downgrade (fonte manifests do winget-pkgs): commits fora de ordem são normais no git;
                    // nunca rebaixar a Version — metadata (nome/descrição/switches) continua sendo atualizada.
                    var versionDowngraded = preventDowngrade
                        && Services.WingetVersionComparer.Compare(incoming.Version, current.Version) < 0;

                    current.Name = incoming.Name;
                    current.Publisher = incoming.Publisher;
                    if (!versionDowngraded)
                        current.Version = incoming.Version;
                    current.Description = incoming.Description;
                    current.IconUrl = incoming.IconUrl;
                    current.SiteUrl = incoming.SiteUrl;
                    current.InstallCommand = incoming.InstallCommand;
                    current.MetadataJson = incoming.MetadataJson;
                    current.FileObjectKey = incoming.FileObjectKey;
                    current.FileBucket = incoming.FileBucket;
                    current.FilePublicUrl = incoming.FilePublicUrl;
                    current.FileContentType = incoming.FileContentType;
                    current.FileSizeBytes = incoming.FileSizeBytes;
                    current.FileChecksum = incoming.FileChecksum;
                    current.SourceGeneratedAt = incoming.SourceGeneratedAt;
                    current.LastUpdated = incoming.LastUpdated;
                    current.SyncedAt = now;
                    current.UpdatedAt = now;
                }
                else
                {
                    _db.AppPackages.Add(new AppPackage
                    {
                        Id = incoming.Id == Guid.Empty ? IdGenerator.NewId() : incoming.Id,
                        InstallationType = installationType,
                        PackageId = normalizedId,
                        Name = incoming.Name,
                        Publisher = incoming.Publisher,
                        Version = incoming.Version,
                        Description = incoming.Description,
                        IconUrl = incoming.IconUrl,
                        SiteUrl = incoming.SiteUrl,
                        InstallCommand = incoming.InstallCommand,
                        MetadataJson = incoming.MetadataJson,
                        FileObjectKey = incoming.FileObjectKey,
                        FileBucket = incoming.FileBucket,
                        FilePublicUrl = incoming.FilePublicUrl,
                        FileContentType = incoming.FileContentType,
                        FileSizeBytes = incoming.FileSizeBytes,
                        FileChecksum = incoming.FileChecksum,
                        SourceGeneratedAt = incoming.SourceGeneratedAt,
                        LastUpdated = incoming.LastUpdated,
                        SyncedAt = now,
                        CreatedAt = now,
                        UpdatedAt = now
                    });
                }
            }

            await _db.SaveChangesAsync(cancellationToken);
        }

        return upserted;
    }

    public async Task<AppPackage> UpsertCustomAsync(AppPackage package, CancellationToken cancellationToken = default)
    {
        var normalizedPackageId = NormalizePackageId(package.PackageId, AppInstallationType.Custom);
        var now = DateTime.UtcNow;

        var current = await _db.AppPackages
            .SingleOrDefaultAsync(
                x => x.InstallationType == AppInstallationType.Custom && x.PackageId == normalizedPackageId,
                cancellationToken);

        if (current is null)
        {
            package.Id = package.Id == Guid.Empty ? IdGenerator.NewId() : package.Id;
            package.InstallationType = AppInstallationType.Custom;
            package.PackageId = normalizedPackageId;
            package.SyncedAt = now;
            package.CreatedAt = now;
            package.UpdatedAt = now;
            _db.AppPackages.Add(package);
            await _db.SaveChangesAsync(cancellationToken);
            return package;
        }

        current.Name = package.Name;
        current.Publisher = package.Publisher;
        current.Version = package.Version;
        current.Description = package.Description;
        // IconUrl: quando o icone esta no object storage, a URL publica e derivada
        // pela API (endpoint anonimo /custom/{id}/icon). Um request que nao manda
        // IconUrl (ex.: edicao que so muda metadados) nao pode zerar essa derivacao
        // enquanto a chave existir — senao o catalogo fica sem icone mesmo com o
        // objeto publicado no storage. O IconObjectKey tambem e preservado abaixo.
        var iconObjectKeyAfterSave = string.IsNullOrWhiteSpace(package.IconObjectKey)
            ? current.IconObjectKey
            : package.IconObjectKey;
        // Ícone armazenado tem prioridade quando o request não traz URL: limpar a
        // URL externa volta para o endpoint que serve o arquivo do storage (antes
        // ficava travado na última URL externa, sem como desfazer).
        current.IconUrl = string.IsNullOrWhiteSpace(package.IconUrl) && !string.IsNullOrWhiteSpace(iconObjectKeyAfterSave)
            ? $"/api/v1/app-store/custom/{Uri.EscapeDataString(current.PackageId)}/icon"
            : package.IconUrl;
        // SiteUrl/MetadataJson não são gerenciados pelo editor de pacote custom:
        // preservar quando o request não os traz evita que um "Salvar alterações"
        // de título/descrição apague tags/categoria/silent command (MetadataJson)
        // e a home page do pacote.
        current.SiteUrl = string.IsNullOrWhiteSpace(package.SiteUrl) ? current.SiteUrl : package.SiteUrl;
        current.MetadataJson = string.IsNullOrWhiteSpace(package.MetadataJson) ? current.MetadataJson : package.MetadataJson;

        current.InstallCommand = package.InstallCommand;
        current.UninstallCommand = package.UninstallCommand;
        current.InstallCommandKind = package.InstallCommandKind;
        current.UninstallCommandKind = package.UninstallCommandKind;
        current.DetectionMode = package.DetectionMode;
        current.InventorySoftwareId = package.InventorySoftwareId;
        current.DetectionName = package.DetectionName;
        current.DetectionPublisher = package.DetectionPublisher;
        current.DetectionMinVersion = package.DetectionMinVersion;
        current.DetectionCommand = package.DetectionCommand;
        current.ExtractZip = package.ExtractZip;

        // Edicao parcial: campos de arquivo/icone so sao sobrescritos quando o
        // request traz valor novo — assim editar metadados nao apaga o instalador
        // ja enviado ao storage.
        current.FileObjectKey = string.IsNullOrWhiteSpace(package.FileObjectKey) ? current.FileObjectKey : package.FileObjectKey;
        current.FileBucket = string.IsNullOrWhiteSpace(package.FileBucket) ? current.FileBucket : package.FileBucket;
        current.FilePublicUrl = string.IsNullOrWhiteSpace(package.FilePublicUrl) ? current.FilePublicUrl : package.FilePublicUrl;
        current.FileContentType = string.IsNullOrWhiteSpace(package.FileContentType) ? current.FileContentType : package.FileContentType;
        current.FileName = string.IsNullOrWhiteSpace(package.FileName) ? current.FileName : package.FileName;
        current.FileSizeBytes = package.FileSizeBytes is null or <= 0 ? current.FileSizeBytes : package.FileSizeBytes;
        current.FileChecksum = string.IsNullOrWhiteSpace(package.FileChecksum) ? current.FileChecksum : package.FileChecksum;
        current.IconObjectKey = iconObjectKeyAfterSave;

        current.LastUpdated = package.LastUpdated;
        current.UpdatedAt = now;
        current.SyncedAt = now;

        // Recriação: salvar um pacote que estava na lixeira o traz de volta ao
        // catálogo (as aprovações órfãs já foram descartadas pelo service — D5).
        if (current.IsDeleted)
        {
            current.IsDeleted = false;
            current.DeletedAt = null;
            current.DeletedBy = null;
            current.DeleteReason = null;
            current.PurgeFailedAt = null;
            current.PurgeError = null;
        }

        await _db.SaveChangesAsync(cancellationToken);
        return current;
    }

    public async Task<IReadOnlySet<string>> GetReferencedAssetKeysAsync(CancellationToken cancellationToken = default)
    {
        // Uma única consulta: a sanitização compara isto com os milhares de
        // objetos do bucket (um SELECT por objeto seria inviável).
        var keys = await _db.AppPackages.AsNoTracking()
            .Where(package => package.FileObjectKey != null || package.IconObjectKey != null)
            .Select(package => new { package.FileObjectKey, package.IconObjectKey })
            .ToListAsync(cancellationToken);

        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (!string.IsNullOrWhiteSpace(key.FileObjectKey))
                referenced.Add(key.FileObjectKey);

            if (!string.IsNullOrWhiteSpace(key.IconObjectKey))
                referenced.Add(key.IconObjectKey);
        }

        return referenced;
    }

    public Task<bool> IsAssetObjectKeyReferencedAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(objectKey))
            return Task.FromResult(false);

        var key = objectKey.Trim();
        // Ícone também é um asset publicado: checá-lo evita que a limpeza apague
        // uma imagem em uso.
        return _db.AppPackages.AnyAsync(
            p => p.FileObjectKey == key || p.IconObjectKey == key,
            cancellationToken);
    }

    public async Task<bool> DeleteCustomAsync(string packageId, CancellationToken cancellationToken = default)
    {
        var normalizedPackageId = NormalizePackageId(packageId, AppInstallationType.Custom);
        var current = await _db.AppPackages.SingleOrDefaultAsync(
            x => x.InstallationType == AppInstallationType.Custom && x.PackageId == normalizedPackageId,
            cancellationToken);

        if (current is null)
            return false;

        _db.AppPackages.Remove(current);
        await _db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<AppPackage?> SoftDeleteCustomAsync(
        string packageId,
        string? deletedBy,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        var normalizedPackageId = NormalizePackageId(packageId, AppInstallationType.Custom);
        var current = await _db.AppPackages.SingleOrDefaultAsync(
            x => x.InstallationType == AppInstallationType.Custom && x.PackageId == normalizedPackageId,
            cancellationToken);

        if (current is null || current.IsDeleted)
            return null;

        var snapshot = new AppPackage
        {
            Id = current.Id,
            InstallationType = current.InstallationType,
            PackageId = current.PackageId,
            FileObjectKey = current.FileObjectKey,
            IconObjectKey = current.IconObjectKey
        };

        current.IsDeleted = true;
        current.DeletedAt = DateTime.UtcNow;
        current.DeletedBy = deletedBy;
        current.DeleteReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        // Um restore limpa tudo: falha de purge anterior não pode sobreviver ao novo ciclo.
        current.PurgeFailedAt = null;
        current.PurgeError = null;
        current.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(cancellationToken);
        return snapshot;
    }

    public async Task<bool> RestoreCustomAsync(string packageId, CancellationToken cancellationToken = default)
    {
        var normalizedPackageId = NormalizePackageId(packageId, AppInstallationType.Custom);
        var current = await _db.AppPackages.SingleOrDefaultAsync(
            x => x.InstallationType == AppInstallationType.Custom && x.PackageId == normalizedPackageId,
            cancellationToken);

        if (current is null || !current.IsDeleted)
            return false;

        current.IsDeleted = false;
        current.DeletedAt = null;
        current.DeletedBy = null;
        current.DeleteReason = null;
        current.PurgeFailedAt = null;
        current.PurgeError = null;
        current.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<(IReadOnlyList<AppPackage> Items, bool HasMore)> ListCustomTrashAsync(
        string? search,
        string? cursor,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var query = _db.AppPackages
            .AsNoTracking()
            .Where(x => x.InstallationType == AppInstallationType.Custom && x.IsDeleted);

        if (!string.IsNullOrWhiteSpace(search))
        {
            // Busca PORTÁVEL (ToLower().Contains traduz tanto no Npgsql quanto no
            // provider InMemory dos testes; EF.Functions.ILike é exclusivo do Postgres).
            var term = search.Trim().ToLowerInvariant();
            query = query.Where(x =>
                x.PackageId.ToLower().Contains(term) ||
                x.Name.ToLower().Contains(term) ||
                (x.Publisher != null && x.Publisher.ToLower().Contains(term)) ||
                (x.Description != null && x.Description.ToLower().Contains(term)));
        }

        if (CursorPaginationHelper.TryDecodeNameCursor(cursor, out var cursorName, out var cursorId))
        {
            query = CursorPaginationHelper.ApplyNameCursor(query, cursorName, cursorId,
                x => x.Name, x => x.Id);
        }

        var items = await query
            .OrderBy(x => x.Name)
            .ThenBy(x => x.Id)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);

        var hasMore = items.Count > limit;
        var page = hasMore ? items.Take(limit).ToList() : items;
        return (page, hasMore);
    }

    public async Task SetPurgeFailureAsync(string packageId, string error, CancellationToken cancellationToken = default)
    {
        var normalizedPackageId = NormalizePackageId(packageId, AppInstallationType.Custom);
        var current = await _db.AppPackages.SingleOrDefaultAsync(
            x => x.InstallationType == AppInstallationType.Custom && x.PackageId == normalizedPackageId,
            cancellationToken);

        if (current is null)
            return;

        current.PurgeFailedAt = DateTime.UtcNow;
        current.PurgeError = error.Length > 2000 ? error[..2000] : error;
        current.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<AppPackage?> ClearCustomFileAsync(string packageId, CancellationToken cancellationToken = default)
    {
        var normalizedPackageId = NormalizePackageId(packageId, AppInstallationType.Custom);
        var current = await _db.AppPackages.SingleOrDefaultAsync(
            x => x.InstallationType == AppInstallationType.Custom && x.PackageId == normalizedPackageId,
            cancellationToken);

        if (current is null)
            return null;

        // Snapshot do estado ANTERIOR: o handler precisa da object key para apagar
        // o objeto no storage depois que a linha deixa de referencia-lo.
        var previous = new AppPackage
        {
            Id = current.Id,
            InstallationType = current.InstallationType,
            PackageId = current.PackageId,
            FileObjectKey = current.FileObjectKey,
            FileBucket = current.FileBucket,
            FilePublicUrl = current.FilePublicUrl,
            FileContentType = current.FileContentType,
            FileSizeBytes = current.FileSizeBytes,
            FileChecksum = current.FileChecksum,
            FileName = current.FileName
        };

        current.FileObjectKey = null;
        current.FileBucket = null;
        current.FilePublicUrl = null;
        current.FileContentType = null;
        current.FileSizeBytes = null;
        current.FileChecksum = null;
        current.FileName = null;
        current.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(cancellationToken);
        return previous;
    }

    public async Task<AppPackage?> ClearCustomIconAsync(string packageId, CancellationToken cancellationToken = default)
    {
        var normalizedPackageId = NormalizePackageId(packageId, AppInstallationType.Custom);
        var current = await _db.AppPackages.SingleOrDefaultAsync(
            x => x.InstallationType == AppInstallationType.Custom && x.PackageId == normalizedPackageId,
            cancellationToken);

        if (current is null)
            return null;

        // Snapshot do estado ANTERIOR: o handler precisa da object key para apagar
        // o objeto no storage depois que a linha deixa de referenciá-lo.
        var previous = new AppPackage
        {
            Id = current.Id,
            InstallationType = current.InstallationType,
            PackageId = current.PackageId,
            IconObjectKey = current.IconObjectKey,
            IconUrl = current.IconUrl
        };

        // IconUrl também sai: quando o ícone veio do storage ela é a URL interna
        // derivada (/custom/{id}/icon) e ficaria apontando para um objeto apagado.
        current.IconObjectKey = null;
        current.IconUrl = null;
        current.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(cancellationToken);
        return previous;
    }

    private static string NormalizePackageId(string packageId, AppInstallationType installationType)
    {
        var normalized = packageId.Trim();
        return installationType == AppInstallationType.Winget || installationType == AppInstallationType.Chocolatey
            ? normalized.ToLowerInvariant()
            : normalized;
    }
}
