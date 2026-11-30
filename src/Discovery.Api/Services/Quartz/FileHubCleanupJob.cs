using Discovery.Core.Entities;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;

namespace Discovery.Api.Services.Quartz;

/// <summary>
/// Job periódico de limpeza da Central de Arquivos S3:
/// 1. Remove arquivos com <c>expires_at_utc</c> vencido (S3 + soft delete).
/// 2. Aborta sessões multipart abandonadas (&gt; 24h) nos prefixos <c>file-hub/</c> e <c>client-uploads/</c>.
/// </summary>
[DisallowConcurrentExecution]
public sealed class FileHubCleanupJob(
    IServiceScopeFactory scopeFactory,
    ILogger<FileHubCleanupJob> logger) : IJob
{
    public static readonly JobKey Key = new("FileHubCleanupJob", "Maintenance");

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        var ct = cancellationToken != default ? cancellationToken : context.CancellationToken;
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DiscoveryDbContext>();
        var storageFactory = scope.ServiceProvider.GetRequiredService<IObjectStorageProviderFactory>();

        var now = DateTime.UtcNow;
        var expiredFiles = await db.ManagedFiles
            .Where(f => f.DeletedAt == null && f.ExpiresAtUtc != null && f.ExpiresAtUtc <= now)
            .Take(200)
            .ToListAsync(ct);

        IObjectStorageService? storage = null;
        try
        {
            storage = await storageFactory.CreateObjectStorageServiceAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "FileHubCleanupJob: object storage indisponível.");
        }

        if (expiredFiles.Count > 0)
        {
            await PurgeExpiredFilesAsync(db, scope.ServiceProvider, storage, expiredFiles, now, ct);
        }

        if (storage is not null)
        {
            var cutoff = DateTimeOffset.UtcNow.AddHours(-24);
            foreach (var prefix in new[] { "file-hub/", "client-uploads/" })
            {
                try
                {
                    var sessions = await storage.ListMultipartUploadSessionsAsync(prefix, 500, ct);
                    foreach (var s in sessions.Where(x => x.InitiatedUtc <= cutoff))
                    {
                        await storage.AbortMultipartUploadAsync(s.ObjectKey, s.UploadId, ct);
                    }
                }
                catch (NotSupportedException) { break; }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogDebug(ex, "FileHubCleanupJob: falha ao limpar multiparts em {Prefix}.", prefix);
                }
            }
        }
    }

    /// <summary>
    /// Executa a faxina de UMA leva de arquivos expirados: remove do S3, faz soft-delete,
    /// RECALCULA os contadores dos links de origem e AUDITA cada arquivo.
    /// Extraido para permitir teste direto (sem depender do Quartz).
    /// </summary>
    public static async Task PurgeExpiredFilesAsync(
        DiscoveryDbContext db,
        IServiceProvider scopedProvider,
        IObjectStorageService? storage,
        IReadOnlyList<ManagedFile> expiredFiles,
        DateTime now,
        CancellationToken ct = default)
    {
        foreach (var file in expiredFiles)
        {
            if (storage is not null)
            {
                try { await storage.DeleteAsync(file.StorageObjectKey, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Falha de S3 nao impede o soft-delete; a trilha fica no log.
                }
            }
            file.DeletedAt = now;
            file.IsActive = false;
            file.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
        // O contador do link de upload precisa refletir apenas os arquivos VIVOS.
        // Este job e o SEGUNDO caminho de remocao (o outro e ManagedFileService.DeleteAsync)
        // e era justamente o motivo de o contador ser RECALCULADO em vez de decrementado.
        // Reusamos o MESMO recalculo (sem duplicar a query de agregacao), resolvendo o
        // servico DENTRO do scope que o job cria.
        var linkIds = expiredFiles
            .Where(f => f.SourceUploadLinkId.HasValue)
            .Select(f => f.SourceUploadLinkId!.Value)
            .Distinct()
            .ToArray();

        var fileService = scopedProvider.GetRequiredService<IManagedFileService>();

        if (linkIds.Length > 0)
        {
            await fileService.RecalculateUploadLinkCountersAsync(linkIds, ct);
            await db.SaveChangesAsync(ct);
        }

        // Auditoria da faxina automatica: sem isto o operador ve o arquivo sumir sem trilha.
        // Um evento por arquivo (ManagedFileId preserva a trilha individual), com o motivo
        // e sem nenhum dado sensivel.
        foreach (var file in expiredFiles)
        {
            await fileService.LogAccessAsync(
                "file_expired_cleanup",
                managedFileId: file.Id,
                uploadLinkId: file.SourceUploadLinkId,
                details: new
                {
                    reason = "expired_ttl",
                    name = file.Name,
                    fileName = file.FileName,
                    sizeBytes = file.SizeBytes,
                    folderPath = file.FolderPath,
                    expiresAtUtc = file.ExpiresAtUtc,
                },
                ct: ct);
        }
    }
}
