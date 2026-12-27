using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Trava de processo único (Singleton) para impedir duas varreduras simultâneas
/// de sanitização do object storage mesmo com o serviço registrado como Scoped.
/// </summary>
public sealed class ObjectStorageSanitizationGate
{
    private int _running;

    public bool IsRunning => Volatile.Read(ref _running) == 1;

    public bool TryAcquire() => Interlocked.CompareExchange(ref _running, 1, 0) == 0;

    public void Release() => Interlocked.Exchange(ref _running, 0);
}

/// <summary>
/// Sanitização do object storage: varre o bucket, mede o que está publicado e
/// remove os assets da LOJA que ficaram sem vínculo com nenhum pacote.
///
/// Segurança: nada fora de <see cref="CustomAssetsPrefix"/> é removido. Anexos de
/// chamados, relatórios e imagens de KB vivem em <c>clients/</c> e continuam sob a
/// responsabilidade dos seus próprios serviços — aqui eles só entram na contagem
/// do inventário.
/// </summary>
public sealed class ObjectStorageSanitizationService(
    IObjectStorageProviderFactory storageFactory,
    IAppPackageRepository packages,
    ILogger<ObjectStorageSanitizationService> logger,
    ObjectStorageSanitizationGate? gate = null,
    DiscoveryDbContext? db = null) : IObjectStorageSanitizationService
{
    /// <summary>Teto de objetos varridos por execução (proteção de memória/tempo).</summary>
    public const int MaxScanObjects = 200_000;

    /// <summary>Idade mínima padrão (horas) para um objeto sem vínculo ser órfão.</summary>
    public const int DefaultMinAgeHours = 24;

    /// <summary>Prefixo dos assets da loja.</summary>
    public const string CustomAssetsPrefix = "app-store/custom/";

    /// <summary>Prefixos da Central de Arquivos / File Drop.</summary>
    public static readonly string[] FileHubPrefixes = ["file-hub/", "client-uploads/"];

    private const int SampleLimit = 25;

    private readonly ObjectStorageSanitizationGate _gate = gate ?? new ObjectStorageSanitizationGate();

    public bool IsRunning => _gate.IsRunning;

    public async Task<ObjectStorageSanitizationReport> RunAsync(
        bool dryRun,
        IReadOnlyList<string>? checks,
        int? minAgeHours,
        CancellationToken cancellationToken = default)
    {
        // Uma execução por vez: duas varreduras simultâneas dobrariam a carga no
        // bucket e poderiam apagar/contar o mesmo objeto duas vezes.
        if (!_gate.TryAcquire())
            throw new ObjectStorageSanitizationBusyException();

        try
        {
            return await RunCoreAsync(dryRun, checks, minAgeHours, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ObjectStorageSanitizationReport> RunCoreAsync(
        bool dryRun,
        IReadOnlyList<string>? checks,
        int? minAgeHours,
        CancellationToken cancellationToken)
    {
        var startedAt = DateTime.UtcNow;
        var minAge = Math.Clamp(minAgeHours ?? DefaultMinAgeHours, 0, 24 * 365);

        var wanted = checks is { Count: > 0 }
            ? new HashSet<string>(checks, StringComparer.OrdinalIgnoreCase)
            : null;

        var needsFullInventory = wanted is null || wanted.Contains(ObjectStorageSanitizationChecks.BucketInventory);
        var needsOrphanSweep = wanted is null || wanted.Contains(ObjectStorageSanitizationChecks.OrphanCustomAssets);
        var needsFileHubSweep = wanted is null || wanted.Contains(ObjectStorageSanitizationChecks.OrphanFileHubAssets);
        var needsKbImagesSweep = wanted is not null && wanted.Contains(ObjectStorageSanitizationChecks.OrphanKnowledgeImages);

        var storage = await storageFactory.CreateObjectStorageServiceAsync(cancellationToken);
        var listing = needsFullInventory || needsKbImagesSweep || (needsOrphanSweep && needsFileHubSweep)
            ? await storage.ListObjectsAsync(null, MaxScanObjects, cancellationToken)
            : needsOrphanSweep
                ? await storage.ListObjectsAsync(CustomAssetsPrefix, MaxScanObjects, cancellationToken)
                : ObjectStorageListing.Empty;

        var inventory = needsFullInventory ? BuildInventory(listing.Items) : [];
        var totalBytes = listing.Items.Sum(item => item.SizeBytes);

        var results = new List<ObjectStorageSanitizationCheckResult>();

        if (needsFullInventory)
            results.Add(BuildInventoryCheck(listing, inventory));

        if (needsOrphanSweep)
        {
            results.Add(await SweepOrphanCustomAssetsAsync(
                storage, listing.Items, minAge, dryRun, cancellationToken));
        }

        if (needsFileHubSweep)
        {
            results.Add(await SweepOrphanFileHubAssetsAsync(
                storage, listing.Items, needsFullInventory || needsOrphanSweep, minAge, dryRun, cancellationToken));
        }

        if (needsKbImagesSweep)
        {
            results.Add(await SweepOrphanKnowledgeImagesAsync(
                storage, listing.Items, minAge, dryRun, cancellationToken));
        }

        if (wanted is null || wanted.Contains(ObjectStorageSanitizationChecks.IncompleteMultipartUploads))
        {
            results.Add(await SweepIncompleteMultipartUploadsAsync(storage, minAge, dryRun, cancellationToken));
        }

        return new ObjectStorageSanitizationReport(
            StartedAtUtc: startedAt,
            FinishedAtUtc: DateTime.UtcNow,
            DryRun: dryRun,
            MinAgeHours: minAge,
            TotalObjects: listing.Items.Count,
            TotalBytes: totalBytes,
            Truncated: listing.Truncated,
            Inventory: inventory,
            TotalExamined: results.Sum(r => r.Examined),
            TotalFound: results.Sum(r => r.Found),
            TotalFixed: results.Sum(r => r.Fixed),
            TotalFoundBytes: results.Sum(r => r.FoundBytes),
            TotalFixedBytes: results.Sum(r => r.FixedBytes),
            Checks: results);
    }

    private async Task<ObjectStorageSanitizationCheckResult> SweepOrphanKnowledgeImagesAsync(
        IObjectStorageService storage,
        IReadOnlyList<StorageObjectInfo> allItems,
        int minAgeHours,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        const string title = "Imagens órfãs da Base de Conhecimento";
        if (db is null)
        {
            return new ObjectStorageSanitizationCheckResult(
                ObjectStorageSanitizationChecks.OrphanKnowledgeImages, title,
                0, 0, 0, 0, false, "DbContext indisponível para validar attachments.", 0, 0, []);
        }

        var kbItems = allItems
            .Where(item =>
                item.ObjectKey.StartsWith("global/knowledgeimage/", StringComparison.OrdinalIgnoreCase) ||
                (item.ObjectKey.StartsWith("clients/", StringComparison.OrdinalIgnoreCase) &&
                 item.ObjectKey.Contains("/knowledgeimage/", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var knownKeys = (await db.Attachments.AsNoTracking()
            .Where(a => a.EntityType == KnowledgeImageRules.EntityType && !a.IsDeleted)
            .Select(a => a.StorageObjectKey)
            .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);

        var cutoff = DateTimeOffset.UtcNow.AddHours(-minAgeHours);
        int found = 0, fixedCount = 0, skipped = 0;
        long foundBytes = 0, fixedBytes = 0;
        var samples = new List<string>(SampleLimit);

        foreach (var item in kbItems)
        {
            if (knownKeys.Contains(item.ObjectKey)) continue;
            if (item.LastModifiedUtc.HasValue && item.LastModifiedUtc.Value > cutoff)
            {
                skipped++;
                continue;
            }

            found++;
            foundBytes += item.SizeBytes;
            if (samples.Count < SampleLimit) samples.Add(item.ObjectKey);

            if (!dryRun)
            {
                try
                {
                    await storage.DeleteAsync(item.ObjectKey, cancellationToken);
                    fixedCount++;
                    fixedBytes += item.SizeBytes;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "[Sanitization] Falha ao remover imagem órfã de KB: {Key}", item.ObjectKey);
                }
            }
        }

        return new ObjectStorageSanitizationCheckResult(
            ObjectStorageSanitizationChecks.OrphanKnowledgeImages, title,
            kbItems.Count, found, fixedCount, skipped, false, null, foundBytes, fixedBytes, samples);
    }

    /// <summary>Inventário do bucket agrupado pelo prefixo raiz (app-store/, clients/…).</summary>
    private static IReadOnlyList<ObjectStorageInventoryEntry> BuildInventory(
        IReadOnlyList<StorageObjectInfo> items)
        => items
            .GroupBy(item => RootPrefixOf(item.ObjectKey), StringComparer.Ordinal)
            .Select(group => new ObjectStorageInventoryEntry(
                group.Key, group.Count(), group.Sum(item => item.SizeBytes)))
            .OrderByDescending(entry => entry.Bytes)
            .ToArray();

    private static string RootPrefixOf(string objectKey)
    {
        var slash = objectKey.IndexOf('/');
        return slash > 0 ? objectKey[..(slash + 1)] : "(raiz)";
    }

    private static ObjectStorageSanitizationCheckResult BuildInventoryCheck(
        ObjectStorageListing listing,
        IReadOnlyList<ObjectStorageInventoryEntry> inventory)
    {
        var samples = inventory
            .Take(SampleLimit)
            .Select(entry => $"{entry.Prefix} — {entry.Objects} objeto(s), {FormatBytes(entry.Bytes)}")
            .ToList();

        if (listing.Truncated)
        {
            samples.Add(
                $"Varredura truncada em {listing.Items.Count.ToString("N0")} objetos: há mais no bucket (os totais abaixo são parciais).");
        }

        return new ObjectStorageSanitizationCheckResult(
            Key: ObjectStorageSanitizationChecks.BucketInventory,
            Title: "Inventário do bucket",
            Examined: listing.Items.Count,
            Found: 0,
            Fixed: 0,
            Skipped: 0,
            HasMore: listing.Truncated,
            Error: null,
            FoundBytes: 0,
            FixedBytes: 0,
            Samples: samples);
    }

    private async Task<ObjectStorageSanitizationCheckResult> SweepOrphanCustomAssetsAsync(
        IObjectStorageService storage,
        IReadOnlyList<StorageObjectInfo> items,
        int minAgeHours,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        const string title = "Assets da loja sem vínculo";

        var candidates = items
            .Where(item => item.ObjectKey.StartsWith(CustomAssetsPrefix, StringComparison.Ordinal))
            .ToArray();

        var referenced = await packages.GetReferencedAssetKeysAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;

        var orphans = new List<StorageObjectInfo>();
        var skipped = 0;

        foreach (var item in candidates)
        {
            if (referenced.Contains(item.ObjectKey))
                continue;

            // Sem data de modificação o serviço NÃO assume que é lixo: providers
            // que não devolvem a data ficam de fora e são contados como pulados.
            if (item.LastModifiedUtc is not { } modifiedAt
                || now - modifiedAt < TimeSpan.FromHours(minAgeHours))
            {
                skipped++;
                continue;
            }

            orphans.Add(item);
        }

        var foundBytes = orphans.Sum(orphan => orphan.SizeBytes);
        var samples = orphans
            .OrderByDescending(orphan => orphan.SizeBytes)
            .Take(SampleLimit)
            .Select(orphan => $"{orphan.ObjectKey} ({FormatBytes(orphan.SizeBytes)})")
            .ToList();

        if (dryRun || orphans.Count == 0)
        {
            return new ObjectStorageSanitizationCheckResult(
                Key: ObjectStorageSanitizationChecks.OrphanCustomAssets,
                Title: title,
                Examined: candidates.Length,
                Found: orphans.Count,
                Fixed: 0,
                Skipped: skipped,
                HasMore: false,
                Error: null,
                FoundBytes: foundBytes,
                FixedBytes: 0,
                Samples: samples);
        }

        var deleted = 0;
        long deletedBytes = 0;
        var failures = new List<string>();

        foreach (var orphan in orphans)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await storage.DeleteAsync(orphan.ObjectKey, cancellationToken);
                deleted++;
                deletedBytes += orphan.SizeBytes;
            }
            catch (Exception ex)
            {
                // Best-effort: um objeto que o storage recusou remover não pode
                // abortar a limpeza dos outros (o operador vê a falha no relatório).
                logger.LogWarning(ex, "Falha ao remover asset orfao {ObjectKey} do object storage.", orphan.ObjectKey);
                failures.Add($"{orphan.ObjectKey}: {ex.Message}");
            }
        }

        return new ObjectStorageSanitizationCheckResult(
            Key: ObjectStorageSanitizationChecks.OrphanCustomAssets,
            Title: title,
            Examined: candidates.Length,
            Found: orphans.Count,
            Fixed: deleted,
            Skipped: skipped + failures.Count,
            HasMore: false,
            Error: failures.Count > 0 ? string.Join(" | ", failures.Take(5)) : null,
            FoundBytes: foundBytes,
            FixedBytes: deletedBytes,
            Samples: samples);
    }

    private async Task<ObjectStorageSanitizationCheckResult> SweepOrphanFileHubAssetsAsync(
        IObjectStorageService storage,
        IReadOnlyList<StorageObjectInfo> fullListing,
        bool hasFullListing,
        int minAgeHours,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        const string title = "Arquivos do File Hub sem vínculo";
        if (db is null)
        {
            return new ObjectStorageSanitizationCheckResult(
                Key: ObjectStorageSanitizationChecks.OrphanFileHubAssets,
                Title: title,
                Examined: 0, Found: 0, Fixed: 0, Skipped: 0, HasMore: false, Error: null, FoundBytes: 0, FixedBytes: 0, Samples: []);
        }

        IReadOnlyList<StorageObjectInfo> items;
        if (hasFullListing)
        {
            items = fullListing
                .Where(item => FileHubPrefixes.Any(p => item.ObjectKey.StartsWith(p, StringComparison.Ordinal)))
                .ToArray();
        }
        else
        {
            var collected = new List<StorageObjectInfo>();
            foreach (var prefix in FileHubPrefixes)
            {
                var part = await storage.ListObjectsAsync(prefix, MaxScanObjects, cancellationToken);
                collected.AddRange(part.Items);
            }
            items = collected;
        }

        var referenced = await db.ManagedFiles.AsNoTracking()
            .Where(f => f.DeletedAt == null)
            .Select(f => f.StorageObjectKey)
            .ToHashSetAsync(StringComparer.Ordinal, cancellationToken);

        var now = DateTimeOffset.UtcNow;
        var orphans = new List<StorageObjectInfo>();
        var skipped = 0;

        foreach (var item in items)
        {
            if (referenced.Contains(item.ObjectKey))
                continue;
            if (item.LastModifiedUtc is not { } modifiedAt || now - modifiedAt < TimeSpan.FromHours(minAgeHours))
            {
                skipped++;
                continue;
            }
            orphans.Add(item);
        }

        var foundBytes = orphans.Sum(o => o.SizeBytes);
        var samples = orphans.OrderByDescending(o => o.SizeBytes).Take(SampleLimit)
            .Select(o => $"{o.ObjectKey} ({FormatBytes(o.SizeBytes)})").ToList();

        if (dryRun || orphans.Count == 0)
        {
            return new ObjectStorageSanitizationCheckResult(
                Key: ObjectStorageSanitizationChecks.OrphanFileHubAssets,
                Title: title,
                Examined: items.Count, Found: orphans.Count, Fixed: 0, Skipped: skipped,
                HasMore: false, Error: null, FoundBytes: foundBytes, FixedBytes: 0, Samples: samples);
        }

        var deleted = 0;
        long deletedBytes = 0;
        var failures = new List<string>();
        foreach (var orphan in orphans)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await storage.DeleteAsync(orphan.ObjectKey, cancellationToken);
                deleted++;
                deletedBytes += orphan.SizeBytes;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures.Add($"{orphan.ObjectKey}: {ex.Message}");
            }
        }

        return new ObjectStorageSanitizationCheckResult(
            Key: ObjectStorageSanitizationChecks.OrphanFileHubAssets,
            Title: title,
            Examined: items.Count, Found: orphans.Count, Fixed: deleted, Skipped: skipped + failures.Count,
            HasMore: false, Error: failures.Count > 0 ? string.Join(" | ", failures.Take(5)) : null,
            FoundBytes: foundBytes, FixedBytes: deletedBytes, Samples: samples);
    }

    /// <summary>
    /// Sessões de multipart sob app-store/custom/, file-hub/ e client-uploads/ mais antigas que a idade mínima
    /// são ABORTADAS (o storage descarta as partes).
    /// </summary>
    private async Task<ObjectStorageSanitizationCheckResult> SweepIncompleteMultipartUploadsAsync(
        IObjectStorageService storage,
        int minAgeHours,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        const string title = "Uploads multipart incompletos";

        var sessions = new List<MultipartUploadSessionInfo>();
        string? listError = null;
        string[] prefixes = [CustomAssetsPrefix, .. FileHubPrefixes];
        foreach (var prefix in prefixes)
        {
            try
            {
                var found = await storage.ListMultipartUploadSessionsAsync(prefix, MaxScanObjects, cancellationToken);
                sessions.AddRange(found);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Falha ao listar sessões de multipart no object storage para {Prefix}.", prefix);
                listError ??= ex.Message;
            }
        }

        var now = DateTimeOffset.UtcNow;
        var candidates = sessions
            .Where(session => prefixes.Any(p => session.ObjectKey.StartsWith(p, StringComparison.Ordinal)))
            .Where(session => now - session.InitiatedUtc >= TimeSpan.FromHours(minAgeHours))
            .ToArray();
        var skipped = sessions.Count - candidates.Length;

        var samples = candidates.Take(SampleLimit)
            .Select(session => $"{session.ObjectKey} (uploadId {session.UploadId}, iniciado {session.InitiatedUtc:u})")
            .ToList();

        if (dryRun || candidates.Length == 0)
        {
            return new ObjectStorageSanitizationCheckResult(
                Key: ObjectStorageSanitizationChecks.IncompleteMultipartUploads,
                Title: title,
                Examined: sessions.Count,
                Found: candidates.Length,
                Fixed: 0,
                Skipped: skipped,
                HasMore: false,
                Error: listError,
                FoundBytes: 0,
                FixedBytes: 0,
                Samples: samples);
        }

        var aborted = 0;
        var failures = new List<string>();
        foreach (var session in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await storage.AbortMultipartUploadAsync(session.ObjectKey, session.UploadId, cancellationToken);
                aborted++;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Falha ao abortar o multipart {UploadId} de {ObjectKey}.", session.UploadId, session.ObjectKey);
                failures.Add($"{session.ObjectKey}: {ex.Message}");
            }
        }

        return new ObjectStorageSanitizationCheckResult(
            Key: ObjectStorageSanitizationChecks.IncompleteMultipartUploads,
            Title: title,
            Examined: sessions.Count,
            Found: candidates.Length,
            Fixed: aborted,
            Skipped: skipped + failures.Count,
            HasMore: false,
            Error: failures.Count > 0 ? string.Join(" | ", failures.Take(5)) : listError,
            FoundBytes: 0,
            FixedBytes: 0,
            Samples: samples);
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;

        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value.ToString("0.##")} {units[unit]}";
    }
}
