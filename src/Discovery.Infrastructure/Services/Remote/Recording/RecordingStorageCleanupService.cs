using Discovery.Core.Configuration;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Discovery.Infrastructure.Services.Remote.Recording;

/// <summary>
/// Remove objetos de gravação do storage configurado (local ou S3) e registros
/// expirados. As linhas de remote_session_recordings caem por cascata ao excluir
/// o agente, mas os arquivos ficariam órfãos — daí este serviço.
/// </summary>
public class RecordingStorageCleanupService : IRecordingStorageCleanupService
{
    private readonly DiscoveryDbContext _db;
    private readonly RemoteAccessOptions _options;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<RecordingStorageCleanupService> _logger;
    private readonly IObjectStorageProviderFactory? _storageFactory;

    public RecordingStorageCleanupService(
        DiscoveryDbContext db,
        IOptions<RemoteAccessOptions> options,
        IHttpClientFactory httpClientFactory,
        ILogger<RecordingStorageCleanupService> logger,
        IObjectStorageProviderFactory? storageFactory = null)
    {
        _db = db;
        _options = options.Value;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _storageFactory = storageFactory;
    }

    /// <summary>
    /// Valor efetivo de <c>RemoteAccessRecordingAutoDeleteExpired</c>.
    ///
    /// Lê a configuração do SERVIDOR (a herança por cliente/site é resolvida por
    /// <c>ConfigurationResolver</c> para o payload do agent, mas este serviço é
    /// global e apaga por varredura — o nível de site não tem como ser aplicado a
    /// uma varredura que atravessa todos os clientes). Default TRUE: sem a linha
    /// de configuração nada muda em relação a hoje.
    /// </summary>
    private async Task<bool> IsAutoDeleteExpiredEnabledAsync(CancellationToken ct)
    {
        try
        {
            var value = await _db.ServerConfigurations
                .AsNoTracking()
                .OrderBy(config => config.Id)
                .Select(config => (bool?)config.RemoteAccessRecordingAutoDeleteExpired)
                .FirstOrDefaultAsync(ct);

            return value ?? true;
        }
        catch (Exception ex)
        {
            // Nunca derruba a manutenção: em dúvida mantém o comportamento atual (true).
            _logger.LogWarning(ex,
                "Não foi possível ler RemoteAccessRecordingAutoDeleteExpired; assumindo true (comportamento atual).");
            return true;
        }
    }

    public async Task DeleteForAgentAsync(Guid agentId, CancellationToken ct = default)
    {
        var recordings = await (
                from recording in _db.RemoteSessionRecordings.AsNoTracking()
                join session in _db.RemoteSessions.AsNoTracking() on recording.RemoteSessionId equals session.Id
                where session.AgentId == agentId && recording.StorageUrl != null
                select recording)
            .ToListAsync(ct);

        await DeleteStorageObjectsAsync(recordings, ct);

        // WP3: os arquivos NDJSON das gravações de terminal também ficam órfãos
        // no purge do agente (as linhas caem por cascata).
        var terminalRecordings = await _db.RemoteTerminalRecordings
            .AsNoTracking()
            .Where(r => r.AgentId == agentId && r.StorageUrl != null)
            .ToListAsync(ct);

        await DeleteTerminalObjectsAsync(terminalRecordings, ct);
    }

    public async Task<int> CleanupExpiredAsync(DateTime cutoffUtc, CancellationToken ct = default)
    {
        // CFG-A: kill switch REAL de RemoteAccessRecordingAutoDeleteExpired.
        // Antes a chave RemoteAccess:Recording:Retention:AutoDeleteExpired existia
        // no appsettings e NÃO era lida por ninguém — desligar a remoção
        // automática não tinha efeito nenhum. A fonte de verdade agora é a
        // configuração do servidor (default true = comportamento atual).
        if (!await IsAutoDeleteExpiredEnabledAsync(ct))
        {
            _logger.LogInformation(
                "Remoção automática de gravações expiradas desativada " +
                "(RemoteAccessRecordingAutoDeleteExpired=false); nada foi apagado.");
            return 0;
        }

        var expired = await _db.RemoteSessionRecordings
            .Where(r => r.RetentionExpiresAt != null && r.RetentionExpiresAt < cutoffUtc)
            .ToListAsync(ct);

        // Terminal: a expiração é por linha (started/completed + Retention:DefaultDays),
        // não pelo cutoff global de MaxDays usado no vídeo.
        var nowUtc = DateTime.UtcNow;
        var expiredTerminal = await _db.RemoteTerminalRecordings
            .Where(r => r.RetentionExpiresAt != null && r.RetentionExpiresAt < nowUtc)
            .ToListAsync(ct);

        // Rede de segurança: linha que nunca foi finalizada (agent morreu antes do
        // frame de saída e a varredura não a pegou, ex.: API parada) fica com
        // RetentionExpiresAt nulo e nunca expiraria. Após DefaultDays ela é tratada
        // como expirada para não acumular arquivo/linha órfãos.
        var stuckCutoff = nowUtc.AddDays(-Math.Max(1, _options.Recording.Retention.DefaultDays));
        var stuckTerminal = await _db.RemoteTerminalRecordings
            .Where(r => r.RetentionExpiresAt == null && r.StartedAt < stuckCutoff)
            .ToListAsync(ct);

        if (stuckTerminal.Count > 0)
        {
            _logger.LogWarning(
                "Removendo {Count} gravação(ões) de terminal nunca finalizadas (mais de {Days} dias)",
                stuckTerminal.Count, _options.Recording.Retention.DefaultDays);
            expiredTerminal = expiredTerminal.Concat(stuckTerminal).ToList();
        }

        if (expired.Count == 0 && expiredTerminal.Count == 0)
            return 0;

        if (expired.Count > 0)
        {
            await DeleteStorageObjectsAsync(expired, ct);

            // Evita referência pendurada em remote_sessions.recording_id (não há FK).
            var sessionIds = expired.Select(r => r.RemoteSessionId).Distinct().ToList();
            var sessions = await _db.RemoteSessions
                .Where(s => sessionIds.Contains(s.Id) && s.RecordingId != null)
                .ToListAsync(ct);
            foreach (var session in sessions)
                session.RecordingId = null;

            _db.RemoteSessionRecordings.RemoveRange(expired);
        }

        await DeleteTerminalObjectsAsync(expiredTerminal, ct);
        if (expiredTerminal.Count > 0)
            _db.RemoteTerminalRecordings.RemoveRange(expiredTerminal);

        await _db.SaveChangesAsync(ct);
        return expired.Count + expiredTerminal.Count;
    }

    /// <summary>
    /// Remove o NDJSON da gravação de terminal do(s) storage(s) onde ele está.
    /// Com StorageProvider=S3 o objeto do bucket também sai (a cópia local pode
    /// continuar existindo com KeepLocalCopyAfterUpload=true). Objeto
    /// inexistente no S3 é tolerado: retenção e purge precisam ser idempotentes.
    /// </summary>
    private async Task DeleteTerminalObjectsAsync(
        IReadOnlyList<RemoteTerminalRecording> recordings,
        CancellationToken ct)
    {
        foreach (var recording in recordings)
        {
            try
            {
                var fullPath = TerminalRecordingStoragePaths.ResolveFullPath(
                    _options,
                    recording.RemoteSessionId,
                    recording.StorageUrl);

                if (File.Exists(fullPath))
                {
                    File.Delete(fullPath);
                    _logger.LogInformation("NDJSON de gravação de terminal removido: {Path}", fullPath);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Falha ao remover o NDJSON da gravação de terminal {RecordingId}", recording.Id);
            }

            if (recording.StorageProvider != RecordingStorageProvider.S3)
                continue;

            try
            {
                if (string.IsNullOrWhiteSpace(_options.Recording.S3.AccessKey)
                    && _storageFactory is not null
                    && (await _storageFactory.ValidateConfigurationAsync()).Count == 0)
                {
                    var centralStorage = await _storageFactory.CreateObjectStorageServiceAsync(ct);
                    await centralStorage.DeleteAsync(
                        $"recordings/{TerminalRecordingS3Storage.BuildKey(recording.RemoteSessionId)}",
                        ct);
                }
                else
                {
                    var storage = new TerminalRecordingS3Storage(_options, _logger, _httpClientFactory);
                    await storage.DeleteAsync(
                        TerminalRecordingS3Storage.BuildKey(recording.RemoteSessionId),
                        ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Falha ao remover o NDJSON da gravação de terminal {RecordingId} do S3", recording.Id);
            }
        }
    }

    private async Task DeleteStorageObjectsAsync(IReadOnlyList<RemoteSessionRecording> recordings, CancellationToken ct)
    {
        foreach (var recording in recordings)
        {
            try
            {
                await DeleteStorageObjectAsync(recording, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Falha ao remover a gravação {RecordingId} do storage", recording.Id);
            }
        }
    }

    private async Task DeleteStorageObjectAsync(RemoteSessionRecording recording, CancellationToken ct)
    {
        var target = recording.StorageUrl?.Trim();
        if (string.IsNullOrWhiteSpace(target))
            return;

        if (recording.StorageProvider == RecordingStorageProvider.S3)
        {
            if (!target.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(_options.Recording.S3.AccessKey)
                && _storageFactory is not null
                && (await _storageFactory.ValidateConfigurationAsync()).Count == 0)
            {
                var centralStorage = await _storageFactory.CreateObjectStorageServiceAsync(ct);
                await centralStorage.DeleteAsync(target.TrimStart('/'), ct);
                _logger.LogInformation("Gravação S3 removida via storage central: {Key}", target);
                return;
            }

            var url = target.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? target
                : S3RecordingStorage.BuildRequestUrl(_options.Recording.S3, "DELETE", target);

            using var response = await _httpClientFactory.CreateClient("S3Recording").DeleteAsync(url, ct);
            if (response.IsSuccessStatusCode)
                _logger.LogInformation("Gravação S3 removida: {Url}", url);
            else
                _logger.LogWarning("Storage S3 respondeu {Status} ao remover a gravação {RecordingId}", (int)response.StatusCode, recording.Id);
            return;
        }

        var relative = target.StartsWith("http", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(target, UriKind.Absolute, out var uri)
            ? uri.AbsolutePath.TrimStart('/')
            : target.TrimStart('/');

        var fullPath = Path.Combine(_options.Recording.Local.BasePath, relative);
        if (File.Exists(fullPath))
        {
            File.Delete(fullPath);
            _logger.LogInformation("Gravação local removida: {Path}", fullPath);
        }
    }
}
